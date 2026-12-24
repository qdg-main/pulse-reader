using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using PulseReader.TextPreparation;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace PulseReader.Speech;

internal sealed class KokoroSpeechService :
    IConfigurableKokoroSpeechService,
    IPlaybackNavigationSpeechService, IAsyncDisposable
{
    internal const string DefaultVoice = KokoroSpeechSettings.DefaultVoice;
    internal const int RapidBackWindowMilliseconds = 750;

    private readonly Lock _stateLock = new();
    private readonly Lock _playbackMutationLock = new();
    private readonly KokoroModelStore _modelStore;
    private readonly IContextualPronunciationProcessor? _contextualPronunciation;
    private KokoroSpeechSettings _settings;
    private VoiceSelection? _cachedVoiceSelection;
    private KokoroVoice? _cachedVoice;
    private CancellationTokenSource? _requestCancellation;
    private readonly SharedInitialization<KokoroTTS> _engineLoad;
    private KokoroTTS? _engine;
    private KokoroPlaybackSession? _currentSession;
    private KokoroPlaybackPlan? _currentPlan;
    private bool _buildingPlan;
    private int _lastBackTargetUnitIndex = -1;
    private long _lastBackTimestamp;
    private SpeechPlaybackState _state;
    private bool _disposed;

    public KokoroSpeechService(
        KokoroModelStore? modelStore = null,
        KokoroSpeechSettings? settings = null,
        IContextualPronunciationProcessor? contextualPronunciation = null)
    {
        _modelStore = modelStore ?? new KokoroModelStore();
        _engineLoad = new(LoadEngineAsync);
        _settings = settings ?? KokoroSpeechSettings.Default;
        _contextualPronunciation = contextualPronunciation;
        _contextualPronunciation?.SetEnabled(_settings.ContextualPronunciationEnabled);
    }

    public ContextualPronunciationAvailability ContextualPronunciationAvailability =>
        _contextualPronunciation?.Availability
        ?? new ContextualPronunciationAvailability(
            false,
            string.Empty,
            "The optional contextual-pronunciation service is unavailable.");

    public PlaybackOutcome LastOutcome { get; private set; }

    public SpeechPlaybackState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public event EventHandler? SpeakingStateChanged;

    public void UpdateSettings(KokoroSpeechSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!KokoroSpeechSettings.IsValid(
                settings.VoiceName,
                settings.Speed,
                settings.Volume,
                settings.SecondaryVoiceName,
                settings.PrimaryVoiceWeight))
        {
            throw new ArgumentException("The Kokoro speech settings are invalid.", nameof(settings));
        }

        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (VoiceSelection.From(_settings) != VoiceSelection.From(settings))
            {
                _cachedVoiceSelection = null;
                _cachedVoice = null;
            }

            _settings = settings;
        }

        _contextualPronunciation?.SetEnabled(settings.ContextualPronunciationEnabled);
    }

    public Task<SpeechStartResult> TrySpeakAsync(string text) => TrySpeakAsync(new SpeechRequest(text));

    public async Task<SpeechStartResult> TrySpeakAsync(SpeechRequest request)
    {
        CancellationTokenSource requestCancellation;
        CancellationToken requestToken;
        KokoroSpeechSettings settings;
        KokoroPlaybackSession? session = null;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return SpeechStartResult.Failure("Kokoro speech synthesis is unavailable.");
            }

            if (_state != SpeechPlaybackState.Idle)
            {
                return SpeechStartResult.Failure("Kokoro speech synthesis is already active.");
            }

            LastOutcome = PlaybackOutcome.Unknown;
            _state = SpeechPlaybackState.Preparing;
            _currentSession = null;
            ResetBackSequenceLocked();
            _requestCancellation = new CancellationTokenSource();
            requestCancellation = _requestCancellation;
            requestToken = requestCancellation.Token;
            settings = _settings;
        }

        SpeakingStateChanged?.Invoke(this, EventArgs.Empty);

        try
        {
            var (prepared, contextualTargets) = await Task.Run(() =>
            {
                var document = request.Prepare();
                requestToken.ThrowIfCancellationRequested();
                var targets = settings.ContextualPronunciationEnabled && _contextualPronunciation is not null
                    ? ContextualPronunciationRules.FindTargets(document)
                    : Array.Empty<ContextualPronunciationTarget>();
                return (document, targets);
            }, requestToken);
            var contextualProgress = contextualTargets.Count > 0
                ? StartContextualProgress(prepared, requestToken) : null;

            var engineTask = _engineLoad.GetAsync(requestToken);
            var voiceTask = Task.Run(
                () => ResolveVoice(settings),
                requestToken);
            var engine = await engineTask;
            var voice = await voiceTask;
            var pipeline = CreatePipelineConfig(settings.Speed);
            var builder = new KokoroPlanBuilder(prepared, voice, pipeline, contextualTargets, contextualProgress);
            var opening = await builder.NextAsync(requestToken);
            requestToken.ThrowIfCancellationRequested();
            var segments = new List<KokoroPlaybackSegment>(opening);
            var plan = new KokoroPlaybackPlan(segments, builder.NavigationCount);
            session = new KokoroPlaybackSession(engine, voice, opening, pipeline, settings.Volume / 100f,
                segmentsComplete: builder.Complete);
            if (!TryActivateSession(session, plan, requestCancellation, !builder.Complete))
                return SpeechStartResult.CanceledResult;

            if (!builder.Complete)
                _ = AppendBatchesAsync(builder, segments, session, requestToken);

            return SpeechStartResult.Success();
        }
        catch (OperationCanceledException)
        {
            session?.Dispose();
            CompleteRequest(requestCancellation, PlaybackOutcome.Cancelled);
            return SpeechStartResult.CanceledResult;
        }
        catch (Exception exception) when (exception is HttpRequestException
                                          or TimeoutException
                                          or InvalidDataException
                                          or IOException
                                          or UnauthorizedAccessException
                                          or InvalidOperationException
                                          or NotSupportedException
                                          or TypeInitializationException
                                          or DllNotFoundException
                                          or BadImageFormatException
                                          or IndexOutOfRangeException
                                          or ArgumentException)
        {
            session?.Dispose();
            CompleteRequest(requestCancellation, PlaybackOutcome.Failed);
            return SpeechStartResult.Failure(
                "Kokoro could not initialize or synthesize the selected text.");
        }
    }

    private bool TryActivateSession(
        KokoroPlaybackSession session,
        KokoroPlaybackPlan plan,
        CancellationTokenSource requestCancellation,
        bool buildingPlan)
    {
        session.StateChanged += OnSessionStateChanged;
        session.PlaybackFailed += OnSessionPlaybackFailed;
        session.NavigationUnitChanged += OnSessionNavigationUnitChanged;

        lock (_stateLock)
        {
            if (!ReferenceEquals(_requestCancellation, requestCancellation)
                || requestCancellation.IsCancellationRequested)
            {
                session.StateChanged -= OnSessionStateChanged;
                session.PlaybackFailed -= OnSessionPlaybackFailed;
                session.NavigationUnitChanged -= OnSessionNavigationUnitChanged;
                session.Dispose();
                return false;
            }

            _currentSession = session;
            _currentPlan = plan;
            _buildingPlan = buildingPlan;
        }

        session.Start();
        return true;
    }

    private ChannelReader<ContextualPronunciationProgress> StartContextualProgress(
        PreparedDocument document,
        CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<ContextualPronunciationProgress>(
            new BoundedChannelOptions(4)
            {
                SingleReader = true,
                SingleWriter = true
            });
        _ = Task.Run(() => ProduceContextualProgressAsync(document, channel.Writer, cancellationToken));
        return channel.Reader;
    }

    private async Task ProduceContextualProgressAsync(
        PreparedDocument document,
        ChannelWriter<ContextualPronunciationProgress> writer,
        CancellationToken cancellationToken)
    {
        var latestDocument = document;
        try
        {
            await _contextualPronunciation!.ApplyProgressivelyAsync(
                document,
                (progress, token) =>
                {
                    latestDocument = progress.Document;
                    return writer.WriteAsync(progress, token);
                },
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception)
        {
            // If the channel is full the reader can still finish from the
            // last cumulative update once the channel closes.
            if (!cancellationToken.IsCancellationRequested)
                writer.TryWrite(new ContextualPronunciationProgress(latestDocument, -1, true));
        }
        finally { writer.TryComplete(); }
    }

    private async Task AppendBatchesAsync(KokoroPlanBuilder builder, List<KokoroPlaybackSegment> segments,
        KokoroPlaybackSession session, CancellationToken token)
    {
        try
        {
            while (!builder.Complete)
            {
                var batch = await builder.NextAsync(token).ConfigureAwait(false);
                lock (_playbackMutationLock)
                {
                    lock (_stateLock)
                    {
                        if (token.IsCancellationRequested || !ReferenceEquals(session, _currentSession)) return;
                        segments.AddRange(batch);
                        _currentPlan = new KokoroPlaybackPlan(segments, builder.NavigationCount);
                        _buildingPlan = !builder.Complete;
                    }
                    if (!session.TryAppendSegments(batch, markComplete: builder.Complete)) return;
                }
                SpeakingStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            // Once playback has begun a backend retry would repeat the opening.
            // End only the session whose preparation failed.
            session.FailPreparation();
        }
    }

    internal static KokoroVoice CreateVoice(KokoroSpeechSettings settings)
    {
        var primary = KokoroVoiceStore.GetVoice(settings.VoiceName);
        if (!settings.BlendEnabled || settings.PrimaryVoiceWeight == 100)
        {
            return primary;
        }

        var secondary = KokoroVoiceStore.GetVoice(settings.SecondaryVoiceName);
        if (settings.PrimaryVoiceWeight == 0)
        {
            return secondary;
        }

        if (string.Equals(primary.Name, secondary.Name, StringComparison.OrdinalIgnoreCase))
        {
            return primary;
        }

        return primary.MixWith(
            secondary,
            settings.PrimaryVoiceWeight,
            settings.SecondaryVoiceWeight);
    }

    internal static KokoroTTSPipelineConfig CreatePipelineConfig(float speed) =>
        new() { Speed = speed };

    internal static IReadOnlyList<KokoroPlaybackSegment> CreatePlaybackSegments(
        string text,
        KokoroVoice voice,
        KokoroTTSPipelineConfig pipeline) =>
        CreatePlaybackPlan(text, voice, pipeline).Segments;

    internal static KokoroPlaybackPlan CreatePlaybackPlan(
        string text,
        KokoroVoice voice,
        KokoroTTSPipelineConfig pipeline)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(voice);
        ArgumentNullException.ThrowIfNull(pipeline);

        var prepared = SpokenTextFormatter.Format(ReadingUnitAnalyzer.Prepare(text));
        return CreatePlaybackPlan(prepared, voice, pipeline);
    }

    internal static KokoroPlaybackPlan CreatePlaybackPlan(
        PreparedDocument prepared,
        KokoroVoice voice,
        KokoroTTSPipelineConfig pipeline)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(voice);
        ArgumentNullException.ThrowIfNull(pipeline);

        var plan = TokenizeChunks(prepared.BuildNavigableSpeechChunks(), voice, pipeline, 0, CancellationToken.None);
        if (plan.Segments.Count == 0)
            throw new InvalidOperationException("Kokoro preparation produced no speakable text.");
        return new KokoroPlaybackPlan(plan.Segments, plan.NextIndex);
    }

    internal static (IReadOnlyList<KokoroPlaybackSegment> Segments, int NextIndex) TokenizeChunks(
        IReadOnlyList<PreparedNavigableSpeechChunk> chunks, KokoroVoice voice, KokoroTTSPipelineConfig pipeline,
        int navigationUnitIndex, CancellationToken token)
    {
        var segments = new List<KokoroPlaybackSegment>();
        foreach (var chunk in chunks)
        {
            token.ThrowIfCancellationRequested();
            var chunkText = RemoveUnsupportedTokenizerSymbols(chunk.Text).Trim();
            if (chunkText.Length == 0)
            {
                continue;
            }

            var tokens = Tokenizer.Tokenize(
                chunkText,
                voice.GetLangCode(),
                pipeline.PreprocessText);
            var chunkSegments = pipeline.SegmentationFunc(tokens);
            var chunkCues = new List<(int UnitIndex, int TokenOffset)>();
            foreach (var unit in chunk.Units)
            {
                token.ThrowIfCancellationRequested();
                if (unit.SpokenLength == 0) continue;
                var prefix = RemoveUnsupportedTokenizerSymbols(
                    chunk.Text[..Math.Clamp(unit.SpokenStart, 0, chunk.Text.Length)]).Trim();
                var prefixTokens = prefix.Length == 0
                    ? Array.Empty<int>()
                    : Tokenizer.Tokenize(
                        prefix,
                        voice.GetLangCode(),
                        pipeline.PreprocessText);
                var tokenOffset = navigationUnitIndex == 0
                    ? 0
                    : CommonPrefixLength(prefixTokens, tokens);
                if (tokenOffset < tokens.Length)
                {
                    chunkCues.Add((navigationUnitIndex, tokenOffset));
                    navigationUnitIndex++;
                }
            }

            var chunkTokenOffset = 0;
            for (var index = 0; index < chunkSegments.Count; index++)
            {
                var pauseAfterSeconds = index == chunkSegments.Count - 1
                    ? chunk.PauseAfterMilliseconds / 1000f
                    : 0f;
                var segmentTokens = chunkSegments[index];
                var segmentEnd = chunkTokenOffset + segmentTokens.Length;
                var cues = chunkCues
                    .Where(cue => cue.TokenOffset >= chunkTokenOffset
                                  && (cue.TokenOffset < segmentEnd
                                      || index == chunkSegments.Count - 1))
                    .Select(cue => new KokoroNavigationCue(
                        cue.UnitIndex,
                        Math.Clamp(cue.TokenOffset - chunkTokenOffset, 0, segmentTokens.Length)))
                    .ToArray();
                segments.Add(
                    new KokoroPlaybackSegment(
                        segmentTokens,
                        pauseAfterSeconds,
                        cues));
                chunkTokenOffset = segmentEnd;
            }
        }

        return (segments, navigationUnitIndex);
    }

    private static int CommonPrefixLength(IReadOnlyList<int> left, IReadOnlyList<int> right)
    {
        var length = Math.Min(left.Count, right.Count);
        var index = 0;
        while (index < length && left[index] == right[index])
        {
            index++;
        }

        return index;
    }

    internal static string RemoveUnsupportedTokenizerSymbols(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var sanitized = new StringBuilder(text.Length);
        var removedSymbol = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value > char.MaxValue
                || Rune.GetUnicodeCategory(rune) == UnicodeCategory.OtherSymbol
                || rune.Value is 0x200D or 0x20E3 or 0xFE0F)
            {
                removedSymbol = true;
                continue;
            }

            if (removedSymbol
                && sanitized.Length > 0
                && char.IsLetterOrDigit(sanitized[^1])
                && Rune.IsLetterOrDigit(rune))
            {
                sanitized.Append(' ');
            }

            removedSymbol = false;
            sanitized.Append(rune);
        }

        return sanitized.ToString();
    }

    private KokoroVoice ResolveVoice(KokoroSpeechSettings settings)
    {
        var selection = VoiceSelection.From(settings);
        lock (_stateLock)
        {
            if (_cachedVoiceSelection == selection && _cachedVoice is not null)
            {
                return _cachedVoice;
            }
        }

        var voice = CreateVoice(settings);
        lock (_stateLock)
        {
            if (!_disposed && VoiceSelection.From(_settings) == selection)
            {
                _cachedVoiceSelection = selection;
                _cachedVoice = voice;
            }
        }

        return voice;
    }

    public void Stop()
    {
        CancellationTokenSource? requestCancellation;
        KokoroPlaybackSession? session;
        var stateChanged = false;

        lock (_stateLock)
        {
            requestCancellation = _requestCancellation;
            _requestCancellation = null;
            session = _currentSession;
            _currentSession = null;
            ClearPlaybackPlanLocked();

            if (_state != SpeechPlaybackState.Idle)
            {
                LastOutcome = PlaybackOutcome.Stopped;
                _state = SpeechPlaybackState.Idle;
                stateChanged = true;
            }
        }

        requestCancellation?.Cancel();
        requestCancellation?.Dispose();

        if (session is not null)
        {
            session.StateChanged -= OnSessionStateChanged;
            session.PlaybackFailed -= OnSessionPlaybackFailed;
            session.NavigationUnitChanged -= OnSessionNavigationUnitChanged;
            session.Dispose();
        }

        if (stateChanged)
        {
            SpeakingStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsSpeaking => State != SpeechPlaybackState.Idle;

    public bool TryPause()
    {
        KokoroPlaybackSession? session;
        lock (_stateLock)
        {
            session = _currentSession;
        }

        return session?.TryPause() == true;
    }

    public bool TryResume()
    {
        KokoroPlaybackSession? session;
        lock (_stateLock)
        {
            session = _currentSession;
        }

        return session?.TryResume() == true;
    }

    public PlaybackNavigationState NavigationState
    {
        get
        {
            lock (_stateLock)
            {
                if (_currentPlan is null || _currentSession is null || _state == SpeechPlaybackState.Idle)
                {
                    return PlaybackNavigationState.Unavailable;
                }

                return new PlaybackNavigationState(
                    _currentPlan.UnitCount > 0,
                    _currentSession.CurrentNavigationUnitIndex,
                    _currentPlan.UnitCount);
            }
        }
    }

    public bool TryRestartCurrentUnit()
    {
        var timestamp = Stopwatch.GetTimestamp();
        int targetUnitIndex;

        lock (_stateLock)
        {
            if (_currentPlan is null || _currentSession is null || _state == SpeechPlaybackState.Idle)
            {
                return false;
            }

            var withinRapidBackWindow = _lastBackTargetUnitIndex >= 0
                && Stopwatch.GetElapsedTime(_lastBackTimestamp, timestamp).TotalMilliseconds
                    <= RapidBackWindowMilliseconds;
            targetUnitIndex = withinRapidBackWindow
                ? Math.Max(0, _lastBackTargetUnitIndex - 1)
                : _currentSession.CurrentNavigationUnitIndex;
        }

        return TryRestartAtUnit(targetUnitIndex, timestamp);
    }

    public bool TryRestartFromBeginning()
    {
        lock (_stateLock)
        {
            ResetBackSequenceLocked();
        }

        return TryRestartAtUnit(0);
    }

    public bool TryMoveToNextUnit()
    {
        var state = NavigationState;
        lock (_stateLock)
        {
            ResetBackSequenceLocked();
        }

        return state.CanMoveNext && TryRestartAtUnit(state.CurrentUnitIndex + 1);
    }

    private bool TryRestartAtUnit(int unitIndex, long? backTimestamp = null)
    {
        lock (_playbackMutationLock)
        {
            KokoroPlaybackSession session;
            IReadOnlyList<KokoroPlaybackSegment> segments;
            var segmentsComplete = true;

            lock (_stateLock)
            {
                if (_disposed
                    || _currentPlan is null
                    || _currentSession is null
                    || _engine is null
                    || _state == SpeechPlaybackState.Idle)
                {
                    return false;
                }

                segments = _currentPlan.CreateSegmentsFromUnit(unitIndex);
                segmentsComplete = !_buildingPlan;

                if (segments.Count == 0)
                {
                    return false;
                }

                session = _currentSession;
            }

            if (!session.TryRestart(
                    segments,
                    unitIndex,
                    pauseOnStart: false,
                    segmentsComplete))
            {
                return false;
            }

            lock (_stateLock)
            {
                if (!ReferenceEquals(_currentSession, session))
                {
                    return false;
                }

                if (backTimestamp.HasValue)
                {
                    _lastBackTargetUnitIndex = unitIndex;
                    _lastBackTimestamp = backTimestamp.Value;
                }
            }

            return true;
        }
    }

    private async Task<KokoroTTS> LoadEngineAsync(CancellationToken cancellationToken)
    {
        var modelPath = await _modelStore.GetModelPathAsync(cancellationToken);
        var engine = await Task.Run(() => new KokoroTTS(modelPath), cancellationToken);

        lock (_stateLock)
        {
            if (_disposed)
            {
                engine.Dispose();
                throw new ObjectDisposedException(nameof(KokoroSpeechService));
            }

            _engine = engine;
        }

        return engine;
    }

    private void OnSessionStateChanged(object? sender, EventArgs eventArgs)
    {
        if (sender is not KokoroPlaybackSession session)
        {
            return;
        }

        CancellationTokenSource? requestCancellation = null;
        var completed = false;

        lock (_stateLock)
        {
            if (!ReferenceEquals(_currentSession, session))
            {
                return;
            }

            _state = session.State;
            if (_state == SpeechPlaybackState.Idle)
            {
                LastOutcome = session.Outcome;
                completed = true;
                _currentSession = null;
                ClearPlaybackPlanLocked();
                requestCancellation = _requestCancellation;
                _requestCancellation = null;
            }
        }

        // A failed output can end a session while the bounded contextual
        // producer is waiting for space. Unblock it before releasing the token.
        requestCancellation?.Cancel();
        requestCancellation?.Dispose();
        if (completed)
        {
            session.StateChanged -= OnSessionStateChanged;
            session.PlaybackFailed -= OnSessionPlaybackFailed;
            session.NavigationUnitChanged -= OnSessionNavigationUnitChanged;
            session.Dispose();
        }

        SpeakingStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnSessionPlaybackFailed(object? sender, EventArgs eventArgs)
    {
        if (sender is not KokoroPlaybackSession session)
        {
            return;
        }

        lock (_stateLock)
        {
            if (!ReferenceEquals(_currentSession, session))
            {
                return;
            }
        }

        session.Stop();
    }

    private void OnSessionNavigationUnitChanged(object? sender, EventArgs eventArgs)
    {
        lock (_stateLock)
        {
            if (!ReferenceEquals(_currentSession, sender))
            {
                return;
            }
        }

        SpeakingStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CompleteRequest(CancellationTokenSource requestCancellation, PlaybackOutcome outcome)
    {
        var stateChanged = false;

        lock (_stateLock)
        {
            if (!ReferenceEquals(_requestCancellation, requestCancellation))
            {
                return;
            }

            LastOutcome = outcome;
            _requestCancellation = null;
            _currentSession = null;
            ClearPlaybackPlanLocked();

            if (_state != SpeechPlaybackState.Idle)
            {
                _state = SpeechPlaybackState.Idle;
                stateChanged = true;
            }
        }

        requestCancellation.Cancel();
        requestCancellation.Dispose();

        if (stateChanged)
        {
            SpeakingStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ClearPlaybackPlanLocked()
    {
        _currentPlan = null;
        _buildingPlan = false;
        ResetBackSequenceLocked();
    }

    private void ResetBackSequenceLocked()
    {
        _lastBackTargetUnitIndex = -1;
        _lastBackTimestamp = 0;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        Stop();
        if (_contextualPronunciation is IAsyncDisposable processor)
            await processor.DisposeAsync();
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        _engineLoad.Dispose();
        _contextualPronunciation?.Dispose();

        // KokoroSharp cannot interrupt an ONNX inference step. Its worker thread is
        // background-only, so process teardown safely releases the CPU model without
        // disposing the ONNX session underneath a step that may still be finishing.
    }

    private readonly record struct VoiceSelection(
        string PrimaryVoiceName,
        bool BlendEnabled,
        string SecondaryVoiceName,
        int PrimaryVoiceWeight)
    {
        public static VoiceSelection From(KokoroSpeechSettings settings) =>
            new(
                settings.VoiceName,
                settings.BlendEnabled,
                settings.SecondaryVoiceName,
                settings.PrimaryVoiceWeight);
    }
}
