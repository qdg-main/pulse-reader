using System.Diagnostics;
using PulseReader.Monitoring;
using PulseReader.Setup;
using PulseReader.Speech;

internal static class LivePlaybackChecks
{
    // One controlled answer sentence per line. The expanded LM Studio check
    // also routes live thinking to muted Kokoro without printing its text.
    internal static async Task CheckPlaybackAsync(IntPtr window, string corpusFile, bool requireReturn,
        Func<IntPtr, string> inspect, bool dot = false, bool progress = false, bool? expandedThinking = null)
    {
        var expected = File.ReadAllLines(corpusFile).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        if (expected.Length == 0) throw new ArgumentException("Provide a nonempty test corpus.");
        var originalView = inspect(window);
        if (originalView.StartsWith("codex-dot:", StringComparison.Ordinal) != dot)
            throw new InvalidOperationException("Wrong Codex conversation type for this check.");
        // Progress corpus: several distinct working sentences, then one final.
        // The final should displace queued work while the current sentence finishes.
        if (progress && (expected.Length < 3 || expected.Distinct().Count() != expected.Length))
            throw new ArgumentException("Use distinct progress sentences and one final sentence.");
        var setup = new ModelSetupService();
        if (!setup.IsKokoroInstalled) throw new InvalidOperationException("This check needs a local Kokoro model.");
        using var diagnostics = WindowMonitoringDiagnosticLog.CreateFromArguments(
            [WindowMonitoringDiagnosticLog.PerformanceOnlyArgumentName, corpusFile + ".jsonl"]);
        using var session = new WindowTextMonitoringSession(window, diagnostics);
        using var speech = new KokoroSpeechService(new KokoroModelStore(setup),
            KokoroSpeechSettings.Default with { Volume = 0 });
        using var queue = new MonitoringSpeechQueue(speech);
        var watch = Stopwatch.StartNew();
        int published = 0, started = 0, completed = 0, resumed = 0;
        int finalPublished = 0, finalStartedAt = 0;
        int thinkingStarted = 0, thinkingEligible = 0, retired = 0;
        var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Fail(string reason) => failure.TrySetResult(reason);

        if (expandedThinking.HasValue)
            session.ThinkingChanged += (_, e) =>
            {
                var eligible = e.Snapshot is { Expanded: true, Retired: false };
                if (eligible && expandedThinking == false) Fail("Unexpected expanded panel.");
                if (Interlocked.Exchange(ref thinkingEligible, eligible ? 1 : 0) == 1
                    && e.Snapshot is { Retired: true })
                {
                    Interlocked.Exchange(ref retired, 1);
                    Console.WriteLine($"Panel retired at {watch.ElapsedMilliseconds} ms, pending={queue.State.PendingItemCount}.");
                }
                queue.UpdateThinking(e.Snapshot);
            };

        session.TextAvailable += (_, item) =>
        {
            if (requireReturn && Volatile.Read(ref resumed) < 2)
            {
                Fail("Published before both conversation changes settled.");
                return;
            }
            // T3 can stream the answer before the turn closes. A revision
            // reconciles the existing queue without publishing it a second time.
            if (progress && item.CompletedRevision is { } revision
                && revision.DraftUnits.SequenceEqual(expected) && revision.FinalUnits.SequenceEqual(expected.TakeLast(1)))
            {
                Console.WriteLine($"Final reconciled at {watch.ElapsedMilliseconds} ms.");
                MonitoringPlaybackBuffer.EnqueueMonitoredText(queue, item);
                return;
            }
            var index = Interlocked.Increment(ref published) - 1;
            if (item.CompletedRevision is not null || index >= expected.Length || item.Text != expected[index])
            {
                Fail($"Unexpected publication at {index}, length {item.Text.Length}, corpus index {Array.IndexOf(expected, item.Text)}.");
                return;
            }
            Console.WriteLine($"Published {index} at {watch.ElapsedMilliseconds} ms, final start={item.BeginsCompletedResponse}.");
            if (progress)
            {
                if (item.BeginsCompletedResponse && index != expected.Length - 1)
                    Fail("Unexpected working/final boundary.");
                if (index == expected.Length - 1)
                {
                    Volatile.Write(ref finalPublished, 1);
                    if (Volatile.Read(ref started) <= Volatile.Read(ref completed))
                        Fail("The final did not overlap a playing progress sentence.");
                }
            }
            MonitoringPlaybackBuffer.EnqueueMonitoredText(queue, item);
        };
        session.ContextChanged += (_, e) =>
        {
            queue.SetContextSuspended(e.Suspended);
            if (!requireReturn || Volatile.Read(ref published) != 0) Fail("Unexpected conversation change.");
            if (!e.Suspended) Console.WriteLine($"Stable view {Interlocked.Increment(ref resumed)}.");
        };
        session.WorkerStopped += (_, e) => Fail($"Worker exited: {e.Reason} at {e.Stage}.");
        queue.StateChanged += (_, _) => diagnostics?.RecordQueueState(queue.State);
        queue.QueueCapacityReached += (_, _) => Fail("Queue overflow.");
        queue.SpeechResultProduced += (_, item) =>
        {
            if (item.Kind == MonitoringSpeechItemKind.Thinking)
            {
                if (expandedThinking != true || Volatile.Read(ref thinkingEligible) == 0
                    || Volatile.Read(ref published) != 0 || !item.Result.Started)
                    Fail("Ineligible thinking playback.");
                Console.WriteLine($"Thinking start {Interlocked.Increment(ref thinkingStarted)} at {watch.ElapsedMilliseconds} ms.");
                return;
            }
            var index = Interlocked.Increment(ref started) - 1;
            if (expandedThinking.HasValue && index == 0)
                Console.WriteLine($"Answer playback started at {watch.ElapsedMilliseconds} ms.");
            if (progress)
            {
                Console.WriteLine($"Speech start {Array.IndexOf(expected, item.Text)} at {watch.ElapsedMilliseconds} ms.");
                if (Volatile.Read(ref finalPublished) != 0)
                {
                    if (item.Text != expected[^1] || index == 0 || index >= expected.Length - 1
                        || Volatile.Read(ref completed) != index || !item.Result.Started
                        || Interlocked.CompareExchange(ref finalStartedAt, index + 1, 0) != 0)
                        Fail("Expected the current update to finish and the final to bypass the backlog.");
                    return;
                }
            }
            if (!item.Result.Started || index >= expected.Length || item.Text != expected[index])
                Fail($"Speech request {index} was rejected, reordered or repeated.");
        };
        speech.SpeakingStateChanged += (_, _) =>
        {
            if (speech.State != SpeechPlaybackState.Idle) return;
            if (speech.LastOutcome != PlaybackOutcome.Completed) Fail($"Playback ended with {speech.LastOutcome}.");
            else Console.WriteLine($"Completed {Interlocked.Increment(ref completed)} at {watch.ElapsedMilliseconds} ms.");
        };
        diagnostics?.RecordAttached(window);
        var startup = await session.StartAsync(CancellationToken.None);
        if (!startup.Started || session.IsContextSuspended) throw new InvalidOperationException("Monitoring did not attach.");
        Console.WriteLine($"READY: silent Kokoro, {expected.Length} expected sentences.");
        var deadline = watch.Elapsed + TimeSpan.FromSeconds(Math.Max(100, expected.Length * 6));
        while (watch.Elapsed < deadline && !failure.Task.IsCompleted
            && (progress ? Volatile.Read(ref finalStartedAt) == 0 || Volatile.Read(ref completed) < Volatile.Read(ref finalStartedAt)
                : Volatile.Read(ref completed) < expected.Length + Volatile.Read(ref thinkingStarted)))
            await Task.Delay(100);
        if (!failure.Task.IsCompleted) await Task.WhenAny(failure.Task, Task.Delay(4500));
        diagnostics?.RecordDetached();
        if (failure.Task.IsCompleted) throw new InvalidOperationException(await failure.Task);
        if (requireReturn && (resumed != 2 || session.IsContextSuspended || inspect(window) != originalView))
            throw new InvalidOperationException("The two transitions did not return to the original test thread.");
        if (published != expected.Length || (progress ? finalStartedAt == 0 || started != finalStartedAt : started != published)
            || completed != started + thinkingStarted || (!dot && !session.HasCompletedResponse)
            || (expandedThinking == true && (thinkingStarted == 0 || retired == 0))
            || queue.State.PendingItemCount != 0 || queue.State.IsSpeaking)
            throw new InvalidOperationException($"Incomplete playback: published={published}, started={started}, completed={completed}, final={session.HasCompletedResponse}.");
        Console.WriteLine($"PASS: {published} expected sentences published, {started} played once in order, {published - started} superseded, {thinkingStarted} thinking units.");
    }
}
