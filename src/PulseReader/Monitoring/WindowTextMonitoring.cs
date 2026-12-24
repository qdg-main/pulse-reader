using System.Runtime.InteropServices;
using PulseReader.Selection;
using PulseReader.Speech;
using PulseReader.TextPreparation;
using UIA = Interop.UIAutomationClient;

namespace PulseReader.Monitoring;

internal sealed record WindowMonitoringStartResult(bool Started, string? Error)
{
    public static WindowMonitoringStartResult Success { get; } = new(true, null);

    public static WindowMonitoringStartResult Failure(string error) => new(false, error);
}

internal sealed class WindowTextMonitoringSession : IDisposable
{
    private static readonly TimeSpan ChangeDebounce = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan EditableProbeInterval = TimeSpan.FromMilliseconds(125);
    private readonly IntPtr _sourceWindow;
    private readonly MonitoringCaptureRouter _router = new();
    private readonly DiscordMessageTracker _discordMessages = new();
    private bool _isDiscreteFeed;
    private bool _isGenericFeed;
    private readonly AutoResetEvent _changeSignal = new(false);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource<WindowMonitoringStartResult> _started =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _worker;
    private WindowTextDeltaTracker _tracker = new();
    private readonly WindowTextAccumulator _accumulator = new();
    private readonly WindowTextFingerprinter _fingerprinter = new();
    private PublishedWindowTextUnitFilter _publishedUnitFilter;
    private readonly T3ResponseHistory _t3ResponseHistory = new();
    private WindowTextChangePolicy _changePolicy;
    private readonly bool _settleCodexThoughts;
    private readonly ConversationContextGuard _contextGuard = new();
    private long _contextVersion;
    private volatile bool _contextSuspended;
    private readonly WindowMonitoringDiagnosticLog? _diagnostics;
    private bool _completedResponsePublished;
    private string _completedResponseGroupKey = "";
    private bool _pendingRequiresBoundary;
    private readonly List<string> _publishedDraftUnits = [];
    private readonly List<int> _publishedDraftUnitIndices = [];
    private string _draftResponseKey = "";
    private const int MaximumDraftUnits = 512;
    private string _t3ViewKey = "";
    private long _playbackTurn;
    private string? _t3PausedResponse;
    private string _t3DraftPromptHash = "";
    private DraftPlayback? _t3DraftPlayback;
    private SuspendedT3Draft? _suspendedT3Draft;
    private bool _draftQueueInterrupted;
    private int _draftCharacters;
    private bool _draftPrefixEligible = true;
    private readonly Lock _lifetime = new();
    private bool _running;
    private bool _disposed;
    private int _editableObservationVersion;
    private string _workerStage = "worker";
    private MonitoringPerformanceDiagnostics.WorkerLease? _performanceWorker;
    private readonly Action<MonitoringCaptureContext>? _workerBodyForChecks;
    private IDisposable? _captureLease;
    private bool _startRequested;
    private volatile bool _startupAbandoned;
    private bool _sourceWindowClosed;

    public WindowTextMonitoringSession(
        IntPtr sourceWindow,
        WindowMonitoringDiagnosticLog? diagnostics = null,
        bool settleCodexThoughts = true,
        Action<MonitoringCaptureContext>? workerBodyForChecks = null)
    {
        if (sourceWindow == IntPtr.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceWindow));
        }

        _sourceWindow = sourceWindow;
        _diagnostics = diagnostics;
        _settleCodexThoughts = settleCodexThoughts;
        _workerBodyForChecks = workerBodyForChecks;
        _changePolicy = new WindowTextChangePolicy(_fingerprinter, _settleCodexThoughts);
        _publishedUnitFilter = new PublishedWindowTextUnitFilter(_fingerprinter);
        _worker = new Thread(RunUntilReleased)
        {
            IsBackground = true,
            Name = "Pulse Reader window text monitor"
        };
        _worker.SetApartmentState(ApartmentState.MTA);
    }

    public IntPtr SourceWindow => _sourceWindow;
    internal int EditableObservationVersion => Volatile.Read(ref _editableObservationVersion);
    internal long ContextVersion => Interlocked.Read(ref _contextVersion);
    internal bool IsContextSuspended => _contextSuspended;
    internal bool HasCompletedResponse => Volatile.Read(ref _completedResponsePublished);

    public event EventHandler<MonitoringContextEventArgs>? ContextChanged;
    public event EventHandler<MonitoringThinkingEventArgs>? ThinkingChanged;

    public event EventHandler<MonitoredTextEventArgs>? TextAvailable;

    public event EventHandler<MonitoringWorkerStoppedEventArgs>? WorkerStopped;

    internal bool CompleteStartup(WindowMonitoringStartResult result) =>
        !(result.Started && (_startupAbandoned || _cancellation.IsCancellationRequested)) && _started.TrySetResult(result);

    public async Task<WindowMonitoringStartResult> StartAsync(
        CancellationToken cancellationToken)
    {
        CancellationToken sessionToken;
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_startRequested) throw new InvalidOperationException("The monitoring session has already started.");
            _startRequested = true;
            sessionToken = _cancellation.Token;
        }
        using var startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionToken);
        _captureLease = await MonitoringCaptureGate.TryEnterAsync(startupCancellation.Token);
        if (_captureLease is null)
            return WindowMonitoringStartResult.Failure("The previous accessibility capture is still finishing. Wait a moment before trying again.");
        try
        {
            lock (_lifetime)
            {
                startupCancellation.Token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                _worker.Start();
                _running = true;
            }
        }
        catch { Interlocked.Exchange(ref _captureLease, null)?.Dispose(); throw; }
        try
        {
            return await _started.Task.WaitAsync(TimeSpan.FromSeconds(8), startupCancellation.Token);
        }
        catch (TimeoutException)
        {
            _startupAbandoned = true;
            lock (_lifetime)
                if (!_disposed) _cancellation.Cancel();
            var failure = WindowMonitoringStartResult.Failure("The application did not expose its text quickly enough to begin monitoring.");
            _started.TrySetResult(failure);
            return failure;
        }
        catch (OperationCanceledException) when (startupCancellation.IsCancellationRequested)
        {
            _startupAbandoned = true;
            lock (_lifetime)
                if (!_disposed) _cancellation.Cancel();
            throw;
        }
    }

    // UIA calls can outlive the caller's timeout. Only the last owner (the
    // worker or Dispose) closes the handles, regardless of provider latency.
    private void RunUntilReleased()
    {
        try { Run(); }
        finally
        {
            lock (_lifetime)
            {
                _running = false;
                if (_disposed) ReleaseHandles();
            }
        }
    }

    private void Run()
    {
        using var captureLease = _captureLease;
        using var performanceWorker = _diagnostics?.TrackWorker(_sourceWindow);
        _performanceWorker = performanceWorker;
        var capture = new MonitoringCaptureContext(_cancellation.Token, SetWorkerStage);
        if (_workerBodyForChecks is not null)
        {
            ExecuteWorker(() => _workerBodyForChecks(capture), () => { });
            return;
        }
        UIA.IUIAutomation? automation = null;
        UIA.IUIAutomationElement? sourceElement = null;
        var subscriptions = new AutomationSubscriptions();
        UIA.IUIAutomationElement? subscribedElement = null;
        ExecuteWorker(() =>
        {
            SetWorkerStage("create-automation");
            automation = CreateAutomation();
            capture.Check();
            _diagnostics?.RecordSessionStarted(_sourceWindow);
            SetWorkerStage("initial-window-element");
            sourceElement = automation.ElementFromHandle(_sourceWindow);
            capture.Check();
            if (sourceElement is null)
            {
                CompleteStartup(
                    WindowMonitoringStartResult.Failure(
                        "The selected window does not expose an accessibility surface."));
                return;
            }

            SetWorkerStage("initial-snapshot");
            subscribedElement = sourceElement;
            var baseline = _router.Read(automation, sourceElement, _fingerprinter, _diagnostics?.IncludeStructure == true, capture);
            capture.Check();
            SetWorkerStage("establish-baseline");
            EstablishBaseline(baseline, DateTimeOffset.UtcNow);
            _diagnostics?.RecordSnapshot("baseline", baseline, Array.Empty<WindowTextChange>());
            capture.Check();
            SetWorkerStage("subscribe-events");
            TrySubscribe(automation, sourceElement, subscriptions);
            CompleteStartup(WindowMonitoringStartResult.Success);

            var lastChangeAt = DateTimeOffset.MinValue;
            var nextWatchdogAt = DateTimeOffset.UtcNow + (_contextSuspended
                ? MonitoringSchedule.RecoveryInterval : MonitoringSchedule.WatchdogInterval);
            var nextEditableProbeAt = DateTimeOffset.UtcNow;
            var handles = new WaitHandle[]
            {
                _changeSignal,
                _cancellation.Token.WaitHandle
            };
            while (!_cancellation.IsCancellationRequested)
            {
                var now = DateTimeOffset.UtcNow;
                var sourceIsForeground = NativeInput.GetForegroundWindowHandle() == _sourceWindow;
                if (!sourceIsForeground) nextEditableProbeAt = now;
                var probeEnabled = !_contextSuspended && sourceIsForeground && _router.ProbeEditor;
                var flushEnabled = !_contextSuspended && _t3PausedResponse is null && !_pendingRequiresBoundary
                    && _accumulator.HasPendingText && lastChangeAt != DateTimeOffset.MinValue;
                var waitTimeout = MonitoringSchedule.NextWait(now, nextWatchdogAt,
                    probeEnabled ? nextEditableProbeAt : null,
                    flushEnabled ? lastChangeAt + WindowTextAccumulator.DefaultIdleFlushDelay : null,
                    _contextSuspended ? null : _isDiscreteFeed
                        ? _discordMessages.TimeUntilReady(now) : _changePolicy.TimeUntilNextSettlement(now));

                SetWorkerStage("wait-for-update");
                var signaled = WaitHandle.WaitAny(handles, waitTimeout);
                if (signaled == 1 || _cancellation.IsCancellationRequested)
                {
                    break;
                }

                SetWorkerStage("check-source-window");
                if (!NativeMethods.IsWindow(_sourceWindow))
                {
                    _sourceWindowClosed = true;
                    break;
                }

                if (signaled == 0)
                {
                    if (_cancellation.Token.WaitHandle.WaitOne(ChangeDebounce)) break;
                    _changeSignal.WaitOne(TimeSpan.Zero);
                }

                capture.Check();

                SetWorkerStage("refresh-window-element");
                try
                {
                    sourceElement = automation.ElementFromHandle(_sourceWindow);
                    capture.Check();
                }
                catch (Exception exception) when (IsAutomationException(exception))
                {
                    sourceElement = null;
                }
                if (sourceElement is null)
                {
                    var missingAt = DateTimeOffset.UtcNow;
                    AcceptContext(WindowTextSnapshot.Unavailable, missingAt);
                    lastChangeAt = DateTimeOffset.MinValue;
                    nextWatchdogAt = nextEditableProbeAt = missingAt + MonitoringSchedule.RecoveryInterval;
                    continue;
                }

                now = DateTimeOffset.UtcNow;
                sourceIsForeground = NativeInput.GetForegroundWindowHandle() == _sourceWindow;
                // Codex and T3 identify user bubbles structurally, so neither
                // needs a window-wide editor search, which can reach
                // an embedded browser's focused input instead of the composer.
                if (!_contextSuspended && sourceIsForeground && _router.ProbeEditor
                    && now >= nextEditableProbeAt)
                {
                    SetWorkerStage("read-focused-editable");
                    var focusedEditable = WindowTextSnapshotReader.TryReadFocusedEditableFingerprints(
                        automation,
                        sourceElement,
                        _fingerprinter,
                        discordComposerOnly: _isDiscreteFeed, capture: capture);
                    if (focusedEditable is not null)
                    {
                        if (_isDiscreteFeed && !_contextSuspended) _discordMessages.ObserveComposer(focusedEditable, now);
                        _changePolicy.ObserveEditableFingerprints(focusedEditable, now);
                        if (focusedEditable.Count > 0) Interlocked.Increment(ref _editableObservationVersion);
                    }

                    nextEditableProbeAt = now + EditableProbeInterval;
                }

                var shouldReadFullSnapshot = signaled == 0 || now >= nextWatchdogAt;
                if (!shouldReadFullSnapshot)
                {
                    SetWorkerStage("settle-text");
                    ProcessSettled(now, ref lastChangeAt);
                    continue;
                }

                WindowTextSnapshot snapshot;
                try
                {
                    SetWorkerStage("read-snapshot");
                    snapshot = _router.Read(automation, sourceElement, _fingerprinter, _diagnostics?.IncludeStructure == true, capture);
                }
                catch (Exception exception) when (IsAutomationException(exception))
                {
                    // A rebuilding provider is uncertain, not permission to
                    // continue publishing the old conversation's pending text.
                    snapshot = new WindowTextSnapshot([], Context: new(""));
                    _diagnostics?.RecordSignal($"snapshot-read-failed:{exception.GetType().Name}:{exception.HResult:X8}");
                }
                now = DateTimeOffset.UtcNow;
                SetWorkerStage("process-snapshot");
                ProcessSnapshot(snapshot, now, ref lastChangeAt, signaled == 0 ? "accessibility-event" : "watchdog");
                nextWatchdogAt = now + (_contextSuspended ? MonitoringSchedule.RecoveryInterval : MonitoringSchedule.WatchdogInterval);
            }
        }, () =>
        {
            if (automation is not null && subscribedElement is not null)
                subscriptions.RemoveFrom(automation, subscribedElement);
        });
    }

    internal void ExecuteWorker(Action run, Action cleanup)
    {
        Exception? failure = null;
        try { run(); }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            // This is the thread boundary, not a successful retry. Any managed
            // failure terminates this session and must reach the owning UI.
            failure = exception;
            TryRecordWorkerDiagnostic(() => _diagnostics?.RecordWorkerFailure(_workerStage, exception));
            CompleteStartup(
                WindowMonitoringStartResult.Failure(
                    "Pulse Reader could not monitor this application's accessibility text."));
        }
        finally
        {
            var stopStage = _workerStage;
            var started = !_startupAbandoned && _started.Task.IsCompletedSuccessfully && _started.Task.Result.Started;
            var reason = _cancellation.IsCancellationRequested ? "cancelled"
                : failure is not null ? "failure" : _sourceWindowClosed ? "source-closed"
                : !started ? "startup-failed" : "unexpected-exit";
            _contextSuspended = true;
            Interlocked.Increment(ref _contextVersion);
            TryRecordWorkerDiagnostic(() => _diagnostics?.RecordWorkerStopped(reason, stopStage, started));

            CompleteStartup(
                WindowMonitoringStartResult.Failure("Window monitoring stopped."));
            // Provider cleanup can block. Invalidate and notify first so queued
            // text cannot revive the dead session while cleanup is pending.
            try
            {
                WorkerStopped?.Invoke(this, new MonitoringWorkerStoppedEventArgs(reason, started, stopStage));
            }
            catch (Exception exception)
            {
                TryRecordWorkerDiagnostic(() => _diagnostics?.RecordWorkerFailure("notify-owner", exception));
            }
            finally
            {
                try { SetWorkerStage("cleanup"); cleanup(); }
                catch (Exception exception)
                {
                    TryRecordWorkerDiagnostic(() => _diagnostics?.RecordWorkerFailure("cleanup", exception));
                }
                finally { _fingerprinter.Dispose(); }
            }
        }
    }

    private static void TryRecordWorkerDiagnostic(Action record)
    {
        try { record(); }
        catch (Exception exception)
        {
            // A broken/closed diagnostic destination must not prevent the owner
            // from clearing a failed latch. Never emit private exception text.
            System.Diagnostics.Debug.WriteLine("Monitor diagnostic failed: " + exception.GetType().FullName);
        }
    }

    private void SetWorkerStage(string stage)
    {
        _workerStage = stage;
        _performanceWorker?.SetStage(stage);
    }

    internal void ProcessSettled(DateTimeOffset now, ref DateTimeOffset lastChangeAt)
    {
        if (_contextSuspended) return;
        if (_isDiscreteFeed)
        {
            PublishDiscordMessages(now);
            return;
        }
        var settledChanges = _changePolicy.TakeSettled(now);
        if (_t3PausedResponse is not null)
            settledChanges = settledChanges.Where(change => change.Key.EndsWith(":answer", StringComparison.Ordinal)).ToArray();
        _diagnostics?.RecordAcceptedChanges("settled", settledChanges);
        AppendChanges(settledChanges, ref lastChangeAt);
        if (_t3PausedResponse is null) FlushIfIdle(lastChangeAt);
    }

    internal void ProcessSnapshot(WindowTextSnapshot snapshot, DateTimeOffset now,
        ref DateTimeOffset lastChangeAt, string reason = "test")
    {
        if (snapshot.T3CapturePaused && (_contextSuspended || snapshot.Context?.ViewKey != _t3ViewKey))
            snapshot = new([], Context: new(""));
        if (!AcceptContext(snapshot, now))
        {
            lastChangeAt = DateTimeOffset.MinValue;
            _diagnostics?.RecordSnapshot("context-baseline-or-hold", snapshot, []);
            return;
        }
        if (snapshot.T3CapturePaused)
        {
            _t3PausedResponse = snapshot.ResponseCycleKey;
            ProcessSettled(now, ref lastChangeAt);
            _diagnostics?.RecordSnapshot("t3-capture-paused", snapshot, []);
            return;
        }
        if (_t3PausedResponse is { } previousResponse)
        {
            _t3PausedResponse = null;
            // Resuming capture can remount previously visible messages.
            // Baseline them without invalidating the active speech queue.
            // A final still settling on the same response can keep updating.
            if (snapshot.ResponseCycleKey != previousResponse || !_changePolicy.HasPendingFinal)
            {
                AppendChanges(_changePolicy.ConfirmPendingFinal(), ref lastChangeAt);
                lastChangeAt = DateTimeOffset.MinValue;
                _accumulator.Clear();
                _pendingRequiresBoundary = false;
                // A fresh capture baseline is not a fresh playback turn. Keep
                // the published final for the next handoff, or advance now
                // if the next prompt arrived while the thread was scrolled.
                if (!_completedResponsePublished || snapshot.ResponseCycleKey != previousResponse)
                {
                    if (_completedResponsePublished) _playbackTurn++;
                    ResetDraftProgress();
                    _completedResponsePublished = false;
                    _completedResponseGroupKey = "";
                }
                EstablishBaseline(snapshot, now);
                _diagnostics?.RecordSnapshot("t3-capture-resume-baseline", snapshot, []);
                return;
            }
        }
        if (snapshot.IsDiscreteFeed)
        {
            _isDiscreteFeed = true;
            _discordMessages.Observe(snapshot, now);
            _diagnostics?.RecordSnapshot(reason, snapshot, []);
            PublishDiscordMessages(now);
            return;
        }
        // Only a confirmed handoff in the same view can close an earlier
        // final. Redraws and view switches never authorize old content.
        var codex = snapshot.ResponseCycleKey.StartsWith("codex-message:", StringComparison.Ordinal);
        var newTurn = _changePolicy.StartsNewResponse(snapshot) && (codex || snapshot.HasNewPrompt);
        var handoff = snapshot.T3StartsContinuation
            || (newTurn && (snapshot.PreviousReplyConfirmed || _t3ViewKey.Length > 0));
        if (handoff)
        {
            // Hand off a pending final before the new cycle clears settlement.
            var priorFinal = _changePolicy.ConfirmPendingFinal();
            _diagnostics?.RecordAcceptedChanges(codex ? "codex-handoff"
                : _t3ViewKey.Length > 0 ? "t3-handoff" : "lmstudio-handoff", priorFinal);
            AppendChanges(priorFinal, ref lastChangeAt);
        }
        // Keep earlier completed replies even after their rows unmount.
        // A regeneration of the same prompt still replaces queued speech.
        if ((handoff || newTurn) && (_completedResponsePublished || snapshot.PreviousReplyConfirmed))
            _playbackTurn++;
        _t3ResponseHistory.ObservePrompt(snapshot);
        if (snapshot.T3WorkingOverlap is int overlap)
        {
            var working = snapshot.Blocks.FirstOrDefault(block => !block.IsFinalResponse);
            if (overlap == 0 && working is not null && snapshot.Blocks.Count == 1)
                overlap = _t3ResponseHistory.KnownRemountedPrefixLength(snapshot.ResponseCycleKey, working.Text, _fingerprinter);
            if (overlap == 0)
            {
                // There is no evidence that this replacement is live. Start
                // measuring growth here without cancelling queued playback.
                _accumulator.Clear();
                _pendingRequiresBoundary = false;
                lastChangeAt = DateTimeOffset.MinValue;
                _tracker.EstablishBaseline(snapshot);
                _changePolicy = new WindowTextChangePolicy(_fingerprinter, _settleCodexThoughts);
                _changePolicy.EstablishBaseline(snapshot, now);
                _diagnostics?.RecordSignal("t3-disjoint-baseline");
                _diagnostics?.RecordSnapshot("t3-disjoint-baseline", snapshot, []);
                return;
            }
            if (working is not null && overlap <= working.Text.Length)
            {
                // Only a suffix of the previous working text may still be
                // mounted. Compare from that point so it isn't replayed.
                _tracker.EstablishBaseline(snapshot with { Blocks = [working with { Text = working.Text[..overlap] }] });
            }
        }
        var rawChanges = _tracker.Update(snapshot);
        ThinkingChanged?.Invoke(this, new(snapshot.Thinking, ContextVersion));
        var changes = _changePolicy.Process(snapshot, rawChanges, now);
        if (_changePolicy.ResponseCycleStarted)
        {
            // Queued speech has its own lifetime, but an unfinished sentence
            // cannot be spliced onto a new response, even in the same view.
            if (ConversationMessageKey.IsKnown(snapshot.ResponseCycleKey))
            {
                _accumulator.Clear();
                _pendingRequiresBoundary = false;
                lastChangeAt = DateTimeOffset.MinValue;
            }
            if (!TryCarryT3DraftIntoFinal(snapshot, rawChanges)) ResetDraftProgress();
            _publishedUnitFilter.StartResponseCycle();
            _completedResponsePublished = false;
            _completedResponseGroupKey = "";
        }
        _diagnostics?.RecordSnapshot(reason, snapshot, rawChanges, changes);
        AppendChanges(changes, ref lastChangeAt);
        if (_t3DraftPlayback is not null && snapshot.ResponseCycleKey == _draftResponseKey
            && snapshot.T3PromptHash.Length > 0)
            _t3DraftPromptHash = snapshot.T3PromptHash;
        FlushIfIdle(lastChangeAt);
    }

    private bool TryCarryT3DraftIntoFinal(WindowTextSnapshot snapshot, IReadOnlyList<WindowTextChange> changes)
    {
        if (_t3ViewKey.Length == 0 || !_draftPrefixEligible || _completedResponsePublished
            || !_draftResponseKey.StartsWith("t3-message:", StringComparison.Ordinal)
            || !snapshot.ResponseCycleKey.StartsWith("t3-message:", StringComparison.Ordinal)
            || snapshot.HasNewPrompt || snapshot.T3StartsContinuation
            || (_t3DraftPromptHash.Length > 0 && snapshot.T3PromptHash.Length > 0 && _t3DraftPromptHash != snapshot.T3PromptHash)
            || changes.Count != 1 || !changes[0].IsFinalResponse
            || changes[0].Key != snapshot.ResponseCycleKey + ":answer")
            return false;

        var final = new WindowTextAccumulator();
        final.Append(changes[0]);
        var units = CompletedResponseAlignment.RestoreT3StreamedBoundaries(_publishedDraftUnits,
            final.TakeCompletedUnits(flushIncomplete: true));
        var offset = CompletedResponseAlignment.FindStreamedOpeningOffset(_publishedDraftUnits, units, out var finalOffset);
        // Require a substantial exact run at the start of the final. An ID
        // change alone never identifies two captures as the same response.
        if (finalOffset != 0 || units.Count < 2 || _publishedDraftUnits.Count - offset < 2
            || units[0] == units[1] || units[0] != _publishedDraftUnits[offset]
            || units[1] != _publishedDraftUnits[offset + 1]
            || _fingerprinter.Tokenize(units[0]).Count + _fingerprinter.Tokenize(units[1]).Count < 12)
            return false;

        _draftResponseKey = snapshot.ResponseCycleKey;
        _diagnostics?.RecordSignal("t3-draft-carried-to-final");
        return true;
    }

    internal void AppendChanges(
        IReadOnlyList<WindowTextChange> changes,
        ref DateTimeOffset lastChangeAt)
    {
        if (_contextSuspended) return;
        if (changes.Count == 0)
        {
            return;
        }

        var completedResponse = changes
            .LastOrDefault(change => change.IsFinalResponse);
        if (completedResponse.IsFinalResponse)
        {
            _accumulator.Clear();
            _pendingRequiresBoundary = false;
            var responseKey = ConversationMessageKey.IsKnown(completedResponse.Key)
                && completedResponse.Key.EndsWith(":answer", StringComparison.Ordinal) ? completedResponse.Key[..^7] : "";
            if (_t3ResponseHistory.IsRestoredReply(responseKey, completedResponse.Text, _fingerprinter))
            {
                _diagnostics?.RecordSignal("t3-restored-final-suppressed");
                return;
            }
            _t3ResponseHistory.ObserveLiveReply(responseKey);
            _accumulator.Append(completedResponse);
            lastChangeAt = DateTimeOffset.UtcNow;
            var finalUnits = _accumulator.TakeCompletedUnits(flushIncomplete: true);
            var sameTurn = responseKey.Length > 0 && responseKey == _draftResponseKey
                && _draftPrefixEligible && _publishedDraftUnits.Count > 0;
            if (sameTurn && responseKey.StartsWith("t3-message:", StringComparison.Ordinal))
            {
                var restored = CompletedResponseAlignment.RestoreT3StreamedBoundaries(_publishedDraftUnits, finalUnits);
                if (!ReferenceEquals(restored, finalUnits)) _diagnostics?.RecordSignal("t3-final-boundaries-restored");
                finalUnits = restored;
            }
            var commonPrefix = 0;
            var finalOffset = 0;
            var draftOffset = sameTurn ? CompletedResponseAlignment.FindStreamedOpeningOffset(_publishedDraftUnits, finalUnits, out finalOffset) : 0;
            (int DraftOffset, int Length)? earlierOpening = null;
            if (sameTurn && completedResponse.Key.StartsWith("t3-message:", StringComparison.Ordinal))
            {
                if (finalOffset > 0)
                    earlierOpening = CompletedResponseAlignment.FindEarlierFinalOpening(
                        _publishedDraftUnits, finalUnits, draftOffset, finalOffset, hasAlignedTail: true);
                else if (draftOffset == 0 && _publishedDraftUnits[0] != finalUnits.FirstOrDefault()
                    && !CompletedResponseAlignment.HasRewrittenOpening(_publishedDraftUnits, finalUnits)
                    && CompletedResponseAlignment.FindEarlierFinalOpening(_publishedDraftUnits, finalUnits,
                        _publishedDraftUnits.Count, finalUnits.Count) is { } opening)
                    draftOffset = opening.DraftOffset;
            }
            if (sameTurn)
                while (commonPrefix < Math.Min(finalUnits.Count - finalOffset, _publishedDraftUnits.Count - draftOffset)
                    && finalUnits[finalOffset + commonPrefix] == _publishedDraftUnits[draftOffset + commonPrefix]) commonPrefix++;
            var sameAnswer = sameTurn && draftOffset == 0 && finalOffset == 0 && commonPrefix == _publishedDraftUnits.Count;
            IReadOnlyList<int> publishedFinalIndices;
            if (sameTurn && _draftQueueInterrupted && _t3DraftPlayback is { } playback)
            {
                // Suspension canceled the old queue. Recover matching units
                // only when playback finished and queue the unread ones.
                var played = Enumerable.Range(0, commonPrefix)
                    .Where(index => playback.HasFinished(draftOffset + index))
                    .Select(index => finalOffset + index).ToHashSet();
                if (earlierOpening is { } earlier)
                    for (var index = 0; index < earlier.Length; index++)
                        if (playback.HasFinished(earlier.DraftOffset + index))
                            played.Add(index);

                var unread = Enumerable.Range(0, finalUnits.Count).Where(index => !played.Contains(index)).ToArray();
                _publishedUnitFilter.StartResponseCycle();
                publishedFinalIndices = Publish(unread.Select(index => finalUnits[index]).ToArray(), Publication.Final)
                    .Select(index => unread[index]).Concat(played).Order().ToArray();
                _publishedUnitFilter.Filter(finalUnits, DateTimeOffset.UtcNow);
                if (played.Count > 0) _diagnostics?.RecordSignal("t3-resumed-final-reconciled");
            }
            else if (sameAnswer)
            {
                // Keep the existing queue: this prefix includes both spoken
                // and still-queued units. Dropping the queue here would lose
                // unread sentences; publishing the whole answer would replay it.
                var prefixCount = _publishedDraftUnits.Count;
                var prefixIndices = _publishedDraftUnitIndices.ToArray();
                var appendedIndices = Publish(finalUnits.Skip(prefixCount).ToArray(), Publication.FinalContinuation);
                publishedFinalIndices = prefixIndices.Concat(appendedIndices.Select(index => prefixCount + index)).ToArray();
            }
            else if (sameTurn && (commonPrefix > 0
                || CompletedResponseAlignment.HasRewrittenOpening(_publishedDraftUnits, finalUnits)))
            {
                // A later sentence was revised. The speech queue, not this
                // capture thread, knows which prefix units are still unread.
                // Reconcile atomically so neither spoken nor queued prefix
                // units are restarted or discarded with the superseded suffix.
                var revision = new CompletedResponseRevision(_publishedDraftUnits.ToArray(), finalUnits.ToArray(),
                    _publishedDraftUnitIndices.ToArray(), draftOffset, finalOffset, earlierOpening);
                var reconciledPrefix = commonPrefix;
                if (reconciledPrefix == 0)
                {
                    reconciledPrefix = 1; // the anchored identifier rewrite
                    while (reconciledPrefix < Math.Min(finalUnits.Count, _publishedDraftUnits.Count)
                        && finalUnits[reconciledPrefix] == _publishedDraftUnits[reconciledPrefix]) reconciledPrefix++;
                }
                publishedFinalIndices = Enumerable.Range(0, finalOffset)
                    .Concat(_publishedDraftUnitIndices.Where(index => index >= draftOffset && index < draftOffset + reconciledPrefix)
                        .Select(index => index - draftOffset + finalOffset))
                    .Concat(Enumerable.Range(finalOffset + reconciledPrefix, finalUnits.Count - finalOffset - reconciledPrefix)).ToArray();
                _publishedUnitFilter.StartResponseCycle();
                _publishedUnitFilter.Filter(finalUnits, DateTimeOffset.UtcNow);
                _diagnostics?.RecordPublishedUnits(finalUnits.Take(finalOffset).Skip(earlierOpening?.Length ?? 0)
                    .Concat(finalUnits.Skip(finalOffset + commonPrefix)).ToArray());
                TextAvailable?.Invoke(this, new MonitoredTextEventArgs("", beginsCompletedResponse: true,
                    contextVersion: ContextVersion, completedRevision: revision, playbackTurn: _playbackTurn));
            }
            else
            {
                _publishedUnitFilter.StartResponseCycle();
                publishedFinalIndices = Publish(finalUnits, Publication.Final);
            }
            ResetDraftProgress();
            // Retain the latest completed body too: the quiet-period gate can
            // publish a later revision of this same answer. The cache remains
            // bounded exactly like the streamed draft and resets on new turns.
            if (responseKey.Length > 0)
            {
                _draftResponseKey = responseKey;
                RememberPublishedProgress(finalUnits, publishedFinalIndices);
                _t3ResponseHistory.Remember(responseKey, completedResponse.Text, finalUnits, _fingerprinter);
                _t3ResponseHistory.RememberPublishedUnits(responseKey, finalUnits, _fingerprinter);
            }
            _completedResponsePublished = true;
            _completedResponseGroupKey = completedResponse.GroupKey;
            return;
        }

        foreach (var change in changes)
        {
            if (_isGenericFeed && change.IsNewBlock && _accumulator.HasPendingText)
                Publish(_accumulator.TakeCompletedUnits(flushIncomplete: true));
            if (_completedResponsePublished
                && (!ConversationMessageKey.IsKnown(change.Key)
                    || change.GroupKey != _completedResponseGroupKey)) continue;
            _pendingRequiresBoundary = ConversationMessageKey.IsKnown(change.Key)
                && change.Key.EndsWith(":working", StringComparison.Ordinal);
            if (_pendingRequiresBoundary)
            {
                var responseKey = change.Key[..^8];
                if (_draftResponseKey != responseKey)
                {
                    ResetDraftProgress();
                    _draftResponseKey = responseKey;
                }
            }
            _accumulator.Append(change);
        }

        lastChangeAt = DateTimeOffset.UtcNow;
        var units = _accumulator.TakeCompletedUnits(flushIncomplete: false);
        if (changes.Count == 1 && _pendingRequiresBoundary && (changes[0].IsNewBlock || changes[0].IsReplacement))
        {
            var repeated = _t3ResponseHistory.CountRemountedOpening(_draftResponseKey, units, _fingerprinter);
            if (repeated == 0 && changes[0].IsReplacement)
                repeated = _t3ResponseHistory.CountRepeatedOpening(_draftResponseKey, units, _fingerprinter);
            if (repeated > 0)
            {
                _diagnostics?.RecordSignal("t3-historical-opening-suppressed");
                units = units.Skip(repeated).ToArray();
            }
            if (changes[0].IsReplacement)
            {
                var retained = _t3ResponseHistory.FilterRepeatedSingleWords(_draftResponseKey, units, _fingerprinter);
                if (retained.Count < units.Count) _diagnostics?.RecordSignal("t3-working-short-replay-suppressed");
                units = retained;
            }
        }
        if (_pendingRequiresBoundary && !_completedResponsePublished)
        {
            var retained = _t3ResponseHistory.FilterRemountedPassages(_draftResponseKey, units, _fingerprinter);
            if (retained.Count < units.Count) _diagnostics?.RecordSignal("t3-historical-passage-suppressed");
            units = retained;
        }
        Publish(units);
    }

    private void FlushIfIdle(DateTimeOffset lastChangeAt)
    {
        // Streaming Codex drafts may pause between words. Only sentence or
        // paragraph boundaries (or the final-answer handoff) release that tail.
        // Generic feeds retain the existing idle-fragment behavior.
        if (!_pendingRequiresBoundary && _accumulator.HasPendingText
            && lastChangeAt != DateTimeOffset.MinValue
            && DateTimeOffset.UtcNow - lastChangeAt
            >= WindowTextAccumulator.DefaultIdleFlushDelay)
        {
            Publish(_accumulator.TakeCompletedUnits(flushIncomplete: true));
        }
    }

    private void PublishDiscordMessages(DateTimeOffset now)
    {
        var before = _discordMessages.SuppressedEchoCount;
        var ready = _discordMessages.TakeReady(now);
        if (_discordMessages.SuppressedEchoCount > before)
            _diagnostics?.RecordSignal("discord-submitted-echo-suppressed");
        _diagnostics?.RecordPublishedUnits(ready.Select(request => request.DisplayText).ToArray());
        foreach (var request in ready)
            TextAvailable?.Invoke(this, new(request.DisplayText, contextVersion: ContextVersion,
                isDiscreteMessage: true, speechRequest: request));
    }

    private enum Publication { Stream, Final, FinalContinuation }

    private IReadOnlyList<int> Publish(IReadOnlyList<string> units, Publication kind = Publication.Stream)
    {
        // Generic rows are already matched by identity and checked for
        // continuity. Identical words can come from independent speakers.
        var publishableUnits = _isGenericFeed
            ? units.Where(unit => unit.Any(char.IsLetterOrDigit)).ToArray()
            : _publishedUnitFilter.Filter(units, DateTimeOffset.UtcNow);
        var publishedIndices = new List<int>(publishableUnits.Count);
        var nextPublished = 0;
        for (var index = 0; index < units.Count && nextPublished < publishableUnits.Count; index++)
        {
            if (units[index] != publishableUnits[nextPublished]) continue;
            publishedIndices.Add(index);
            nextPublished++;
        }
        if (_pendingRequiresBoundary && !_completedResponsePublished && publishableUnits.Count > 0)
        {
            _t3ResponseHistory.ObserveLiveReply(_draftResponseKey);
            _t3ResponseHistory.RememberPublishedUnits(_draftResponseKey, publishableUnits, _fingerprinter);
        }
        var draftStart = _publishedDraftUnits.Count;
        if ((_pendingRequiresBoundary || _completedResponsePublished)
            && _draftResponseKey.Length > 0 && _draftPrefixEligible)
        {
            // Completed bodies must retain their structural positions, including
            // filtered occurrences, while the queue sees only published ones.
            if (_completedResponsePublished) RememberPublishedProgress(units, publishedIndices);
            else RememberPublishedProgress(publishableUnits);
        }
        var playback = _pendingRequiresBoundary && !_completedResponsePublished && _draftPrefixEligible
            && publishableUnits.Count > 0 && _t3ViewKey.Length > 0
            && _draftResponseKey.StartsWith("t3-message:", StringComparison.Ordinal)
                ? _t3DraftPlayback ??= new DraftPlayback()
                : null;
        _diagnostics?.RecordPublishedUnits(publishableUnits);
        for (var index = 0; index < publishableUnits.Count; index++)
        {
            var draftIndex = draftStart + index;
            TextAvailable?.Invoke(
                this,
                new MonitoredTextEventArgs(
                    publishableUnits[index],
                    kind == Publication.Final && index == 0,
                    ContextVersion, isDiscreteMessage: _isGenericFeed || kind != Publication.Stream || _completedResponsePublished,
                    playbackFinished: playback is null ? null : () => playback.MarkFinished(draftIndex),
                    playbackTurn: _playbackTurn));
        }
        return publishedIndices;
    }

    private void RememberPublishedProgress(IReadOnlyList<string> units, IReadOnlyList<int>? publishedIndices = null)
    {
        var offset = _publishedDraftUnits.Count;
        foreach (var unit in units)
        {
            _draftCharacters += unit.Length;
            if (_draftCharacters > MonitoringSpeechQueue.MaximumMonitoredQueueCharacters
                || _publishedDraftUnits.Count >= MaximumDraftUnits)
            {
                _publishedDraftUnits.Clear();
                _publishedDraftUnitIndices.Clear();
                _draftPrefixEligible = false;
                break;
            }
            _publishedDraftUnits.Add(unit);
        }
        if (_draftPrefixEligible)
            _publishedDraftUnitIndices.AddRange((publishedIndices ?? Enumerable.Range(0, units.Count).ToArray())
                .Select(index => offset + index));
    }

    internal void EstablishBaseline(WindowTextSnapshot snapshot, DateTimeOffset now)
    {
        var view = snapshot.Context?.ViewKey;
        _t3ViewKey = view?.StartsWith("t3:", StringComparison.Ordinal) == true ? view : "";
        _t3ResponseHistory.EstablishBaseline(snapshot);
        foreach (var block in snapshot.Blocks.Where(block => block.IsFinalResponse && block.Key.EndsWith(":answer", StringComparison.Ordinal)))
            _t3ResponseHistory.Remember(block.Key[..^7], block.Text, [], _fingerprinter);
        _isDiscreteFeed = snapshot.IsDiscreteFeed;
        _isGenericFeed = snapshot.IsGenericFeed;
        _discordMessages.EstablishBaseline(snapshot, now);
        _tracker.EstablishBaseline(snapshot);
        _changePolicy.EstablishBaseline(snapshot, now);
        // Attaching or returning mid-turn does not trigger ResponseCycleStarted.
        // Still retain published units for that recognized response, rather than
        // letting the generic two-second duplicate window expire after a redraw.
        if (ConversationMessageKey.IsKnown(snapshot.ResponseCycleKey))
        {
            _publishedUnitFilter.StartResponseCycle();
            // Baseline text is history, even when the active thought is later
            // rewritten wholesale. Context suspension resets publication memory;
            // seed it with completed baseline units so a replacement cannot
            // replay that unchanged opening. Do not consume an unfinished tail
            // or seed other turns/final answers into working-text deduplication.
            var baseline = new WindowTextAccumulator();
            foreach (var block in snapshot.Blocks.Where(block =>
                         block.Key == snapshot.ResponseCycleKey + ":working"
                         && !block.IsFinalResponse && !block.IsStatus))
                baseline.Append(new(block.Text, true, true, block.Key, block.ContainerKey));
            var baselineUnits = baseline.TakeCompletedUnits(flushIncomplete: false);
            _publishedUnitFilter.Filter(baselineUnits, now);
            _t3ResponseHistory.RememberBaselineUnits(snapshot.ResponseCycleKey, baselineUnits, _fingerprinter);
        }
        if (_suspendedT3Draft is { } draft && draft.View == _t3ViewKey && draft.Response == snapshot.ResponseCycleKey)
        {
            _draftResponseKey = draft.Response;
            _t3DraftPromptHash = draft.PromptHash;
            _t3DraftPlayback = draft.Playback;
            _draftQueueInterrupted = true;
            RememberPublishedProgress(draft.Units);
        }
        _suspendedT3Draft = null;
        _contextGuard.EstablishBaseline(snapshot.Context);
        _contextSuspended = _contextGuard.IsSuspended;
    }

    private bool CanResumeT3Final(WindowTextSnapshot snapshot)
    {
        if (_suspendedT3Draft is not { } draft || snapshot.Context?.ViewKey != draft.View
            || snapshot.ResponseCycleKey != draft.Response || snapshot.T3StartsContinuation
            || snapshot.T3CapturePaused || snapshot.T3WorkingOverlap == 0
            || snapshot.Blocks is not [.., { IsFinalResponse: true } answer]
            || snapshot.Blocks.Take(snapshot.Blocks.Count - 1).Any(block =>
                block.IsFinalResponse || block.Key != draft.Response + ":working")
            || answer.Key != draft.Response + ":answer" || draft.Units.Length == 0)
            return false;

        // A recycled row ID alone cannot authorize reading a historical answer.
        var accumulator = new WindowTextAccumulator();
        accumulator.Append(new(answer.Text, true, true, answer.Key, answer.ContainerKey, IsFinalResponse: true));
        var units = CompletedResponseAlignment.RestoreT3StreamedBoundaries(draft.Units,
            accumulator.TakeCompletedUnits(flushIncomplete: true));
        var offset = CompletedResponseAlignment.FindStreamedOpeningOffset(draft.Units, units, out var finalOffset);
        return finalOffset == 0 && units.Count > 0 && draft.Units[offset] == units[0];
    }

    internal bool AcceptContext(WindowTextSnapshot snapshot, DateTimeOffset now)
    {
        var action = _contextGuard.Observe(snapshot.Context, now);
        if (action == ConversationContextAction.Continue) return true;
        var alreadySuspended = _contextSuspended;
        _t3PausedResponse = null;
        if (!_contextSuspended)
        {
            if (_t3ViewKey.Length > 0 && _t3DraftPlayback is { } playback && _draftPrefixEligible && !_completedResponsePublished)
                _suspendedT3Draft = new(_t3ViewKey, _draftResponseKey, _t3DraftPromptHash, _publishedDraftUnits.ToArray(), playback);
            _contextSuspended = true;
            Interlocked.Increment(ref _contextVersion);
            _diagnostics?.RecordSignal("context-suspended");
            ContextChanged?.Invoke(this, new MonitoringContextEventArgs(true));
        }
        // Invalidate even on a brief detour that never lasts long enough
        // to establish a new baseline. An unavailable view alone is uncertain.
        if (_suspendedT3Draft is { } saved
            && ((snapshot.Context?.ViewKey is { Length: > 0 } view && view != saved.View)
                || (snapshot.ResponseCycleKey.Length > 0 && snapshot.ResponseCycleKey != saved.Response)
                || (snapshot.T3PromptHash.Length > 0 && saved.PromptHash.Length > 0
                    && snapshot.T3PromptHash != saved.PromptHash)
                || snapshot.T3StartsContinuation))
            _suspendedT3Draft = null;
        if (alreadySuspended && action == ConversationContextAction.Hold) return false;

        _accumulator.Clear();
        _pendingRequiresBoundary = false;
        ResetDraftProgress();
        _tracker = new WindowTextDeltaTracker();
        _changePolicy = new WindowTextChangePolicy(_fingerprinter, _settleCodexThoughts);
        _publishedUnitFilter = new PublishedWindowTextUnitFilter(_fingerprinter);
        _completedResponsePublished = false;
        _completedResponseGroupKey = "";
        if (action == ConversationContextAction.Baseline)
        {
            // If the draft finished during the outage, baselining the answer
            // itself would mark it historical in both the tracker and final gate.
            // Let the normal settlement and finished-unit reconciliation handle it.
            var resumeFinal = CanResumeT3Final(snapshot);
            var baseline = resumeFinal
                ? snapshot with { Blocks = snapshot.Blocks.SkipLast(1).ToArray() }
                : snapshot;
            EstablishBaseline(baseline, now);
            _diagnostics?.RecordSignal("context-rebaselined");
            ContextChanged?.Invoke(this, new MonitoringContextEventArgs(false));
            if (resumeFinal) _diagnostics?.RecordSignal("t3-final-recovered-at-baseline");
            return resumeFinal;
        }
        return false;
    }

    private void ResetDraftProgress()
    {
        _publishedDraftUnits.Clear();
        _publishedDraftUnitIndices.Clear();
        _draftResponseKey = "";
        _t3DraftPromptHash = "";
        _t3DraftPlayback = null;
        _draftQueueInterrupted = false;
        _draftCharacters = 0;
        _draftPrefixEligible = true;
    }

    private sealed record SuspendedT3Draft(string View, string Response, string PromptHash, string[] Units, DraftPlayback Playback);

    private sealed class DraftPlayback
    {
        private readonly int[] _finished = new int[MaximumDraftUnits];
        public bool HasFinished(int index) => Volatile.Read(ref _finished[index]) != 0;
        public void MarkFinished(int index) => Volatile.Write(ref _finished[index], 1);
    }

    private void TrySubscribe(
        UIA.IUIAutomation automation,
        UIA.IUIAutomationElement sourceElement,
        AutomationSubscriptions subscriptions)
    {
        subscriptions.StructureChanged = new StructureChangedHandler(
            () => SignalChange("structure-changed"));
        subscriptions.PropertyChanged = new PropertyChangedHandler(
            () => SignalChange("name-changed"));
        subscriptions.AutomationEvent = new AutomationEventHandler(
            eventId => SignalChange($"automation-event-{eventId}"));

        try
        {
            _cancellation.Token.ThrowIfCancellationRequested();
            automation.AddStructureChangedEventHandler(
                sourceElement,
                UIA.TreeScope.TreeScope_Descendants,
                null!,
                subscriptions.StructureChanged);
            subscriptions.StructureRegistered = true;
        }
        catch (Exception exception) when (IsAutomationException(exception))
        {
            subscriptions.StructureChanged = null;
        }

        try
        {
            _cancellation.Token.ThrowIfCancellationRequested();
            automation.AddPropertyChangedEventHandler(
                sourceElement,
                UIA.TreeScope.TreeScope_Descendants,
                null!,
                subscriptions.PropertyChanged,
                [UIA.UIA_PropertyIds.UIA_NamePropertyId]);
            subscriptions.PropertyRegistered = true;
        }
        catch (Exception exception) when (IsAutomationException(exception))
        {
            subscriptions.PropertyChanged = null;
        }

        foreach (var eventId in new[]
                 {
                     UIA.UIA_EventIds.UIA_Text_TextChangedEventId,
                     UIA.UIA_EventIds.UIA_LiveRegionChangedEventId,
                     UIA.UIA_EventIds.UIA_AsyncContentLoadedEventId
                 })
        {
            try
            {
                _cancellation.Token.ThrowIfCancellationRequested();
                automation.AddAutomationEventHandler(
                    eventId,
                    sourceElement,
                    UIA.TreeScope.TreeScope_Descendants,
                    null!,
                    subscriptions.AutomationEvent);
                subscriptions.AutomationEventIds.Add(eventId);
            }
            catch (Exception exception) when (IsAutomationException(exception))
            {
                // The two-second watchdog still detects providers without this event.
            }
        }
    }

    private void SignalChange(string signal)
    {
        lock (_lifetime)
        {
            if (_disposed || _cancellation.IsCancellationRequested) return;
            _changeSignal.Set();
        }
        _diagnostics?.RecordSignal(signal);
    }

    private static UIA.IUIAutomation CreateAutomation()
    {
        try
        {
            return new UIA.CUIAutomation8();
        }
        catch (COMException)
        {
            return new UIA.CUIAutomation();
        }
    }

    private static bool IsAutomationException(Exception exception) =>
        exception is ArgumentException
            or ExternalException
            or IOException
            or InvalidOperationException
            or NotSupportedException
            or UnauthorizedAccessException;

    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposed) return;
            _disposed = true;
            _cancellation.Cancel();
            if (!_running) ReleaseHandles();
        }
    }

    private void ReleaseHandles()
    {
        _fingerprinter.Dispose();
        _cancellation.Dispose();
        _changeSignal.Dispose();
    }

    private sealed class AutomationSubscriptions
    {
        public StructureChangedHandler? StructureChanged { get; set; }

        public PropertyChangedHandler? PropertyChanged { get; set; }

        public AutomationEventHandler? AutomationEvent { get; set; }

        public bool StructureRegistered { get; set; }

        public bool PropertyRegistered { get; set; }

        public List<int> AutomationEventIds { get; } = [];

        public void RemoveFrom(
            UIA.IUIAutomation automation,
            UIA.IUIAutomationElement sourceElement)
        {
            // A stale handler must not prevent cleanup of the other subscriptions.
            if (StructureRegistered && StructureChanged is not null)
                Remove(() => automation.RemoveStructureChangedEventHandler(sourceElement, StructureChanged));
            if (PropertyRegistered && PropertyChanged is not null)
                Remove(() => automation.RemovePropertyChangedEventHandler(sourceElement, PropertyChanged));
            if (AutomationEvent is not null)
                foreach (var eventId in AutomationEventIds)
                    Remove(() => automation.RemoveAutomationEventHandler(eventId, sourceElement, AutomationEvent));

            static void Remove(Action unsubscribe)
            {
                try { unsubscribe(); }
                catch (Exception exception) when (IsAutomationException(exception)) { }
            }
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class StructureChangedHandler(Action signal) :
        UIA.IUIAutomationStructureChangedEventHandler
    {
        public void HandleStructureChangedEvent(
            UIA.IUIAutomationElement sender,
            UIA.StructureChangeType changeType,
            int[] runtimeId) => signal();
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class PropertyChangedHandler(Action signal) :
        UIA.IUIAutomationPropertyChangedEventHandler
    {
        public void HandlePropertyChangedEvent(
            UIA.IUIAutomationElement sender,
            int propertyId,
            object newValue) => signal();
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class AutomationEventHandler(Action<int> signal) :
        UIA.IUIAutomationEventHandler
    {
        public void HandleAutomationEvent(
            UIA.IUIAutomationElement sender,
            int eventId) => signal(eventId);
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsWindow(IntPtr windowHandle);
    }
}
