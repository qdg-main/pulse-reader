using PulseReader.Configuration;

namespace PulseReader.Speech;

internal sealed class SpeechServiceController : ISpeechService, IAsyncDisposable
{
    internal const string KokoroFallbackWarning =
        "Kokoro was unavailable, so Pulse Reader used the Windows speech voice for this selection.";

    private readonly Lock _stateLock = new();
    private readonly IConfigurableKokoroSpeechService? _kokoroSpeech;
    private readonly ISpeechService _windowsSpeech;
    private SpeechBackend _backend;
    private bool _disposed;
    private long _generation;
    public PlaybackOutcome LastOutcome { get; private set; }

    public SpeechServiceController(
        SpeechBackend backend,
        KokoroSpeechSettings kokoroSettings,
        WindowsSpeechSettings windowsSettings,
        ISpeechService windowsSpeech,
        IConfigurableKokoroSpeechService? kokoroSpeech = null)
    {
        _backend = backend;
        _windowsSpeech = windowsSpeech;
        _kokoroSpeech = kokoroSpeech;
        _kokoroSpeech?.UpdateSettings(kokoroSettings);
        (_windowsSpeech as IConfigurableWindowsSpeechService)?.UpdateSettings(windowsSettings);

        _windowsSpeech.SpeakingStateChanged += OnSpeakingStateChanged;
        if (_kokoroSpeech is not null)
        {
            _kokoroSpeech.SpeakingStateChanged += OnSpeakingStateChanged;
        }
    }

    public SpeechPlaybackState State
    {
        get
        {
            var kokoroState = _kokoroSpeech?.State ?? SpeechPlaybackState.Idle;
            return kokoroState != SpeechPlaybackState.Idle
                ? kokoroState
                : _windowsSpeech.State;
        }
    }

    public bool IsSpeaking => State != SpeechPlaybackState.Idle;

    public SpeechBackend Backend
    {
        get
        {
            lock (_stateLock)
            {
                return _backend;
            }
        }
    }

    public event EventHandler? SpeakingStateChanged;

    public IReadOnlyList<WindowsVoiceDescriptor> WindowsVoices =>
        (_windowsSpeech as IConfigurableWindowsSpeechService)?.Voices
        ?? Array.Empty<WindowsVoiceDescriptor>();

    public ContextualPronunciationAvailability ContextualPronunciationAvailability =>
        _kokoroSpeech?.ContextualPronunciationAvailability
        ?? new ContextualPronunciationAvailability(
            false,
            string.Empty,
            "The optional contextual-pronunciation service is unavailable.");

    public void UpdateSettings(
        SpeechBackend backend,
        KokoroSpeechSettings kokoroSettings,
        WindowsSpeechSettings windowsSettings)
    {
        ArgumentNullException.ThrowIfNull(kokoroSettings);
        ArgumentNullException.ThrowIfNull(windowsSettings);

        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _backend = backend;
            _kokoroSpeech?.UpdateSettings(kokoroSettings);
            (_windowsSpeech as IConfigurableWindowsSpeechService)?.UpdateSettings(windowsSettings);
        }
    }

    public Task<SpeechStartResult> TrySpeakAsync(string text) => TrySpeakAsync(new SpeechRequest(text));

    public async Task<SpeechStartResult> TrySpeakAsync(SpeechRequest request)
    {
        long generation;
        SpeechBackend backend;
        lock (_stateLock)
        {
            if (_disposed) return SpeechStartResult.Failure("Speech synthesis is unavailable.");
            if (IsSpeaking) return SpeechStartResult.Failure("Speech synthesis is already active.");
            generation = ++_generation;
            backend = _backend;
            LastOutcome = PlaybackOutcome.Unknown;
        }

        if (backend == SpeechBackend.Windows)
            return await TryBackendAsync(_windowsSpeech, request);

        if (_kokoroSpeech is not null)
        {
            var primary = await TryBackendAsync(_kokoroSpeech, request);
            if (primary.Started || primary.Canceled) return primary;
        }

        Task<SpeechStartResult> fallback;
        lock (_stateLock)
        {
            if (_disposed || generation != _generation) return SpeechStartResult.CanceledResult;
            fallback = TryBackendAsync(_windowsSpeech, request);
        }
        var result = await fallback;
        return result.Started ? SpeechStartResult.Success(KokoroFallbackWarning) : result;
    }

    private static async Task<SpeechStartResult> TryBackendAsync(ISpeechService backend, SpeechRequest request)
    {
        try { return await backend.TrySpeakAsync(request); }
        catch (OperationCanceledException) { return SpeechStartResult.CanceledResult; }
        catch (Exception exception) when (exception is InvalidOperationException or IOException
            or NotSupportedException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            return SpeechStartResult.Failure("The speech backend failed unexpectedly.");
        }
    }

    public Task<SpeechStartResult> TryPreviewAsync(string text)
    {
        SpeechBackend backend;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return Task.FromResult(SpeechStartResult.Failure("Speech synthesis is unavailable."));
            }

            backend = _backend;
        }

        return backend == SpeechBackend.Kokoro
            ? _kokoroSpeech?.TrySpeakAsync(text)
                ?? Task.FromResult(SpeechStartResult.Failure("Kokoro speech synthesis is unavailable."))
            : _windowsSpeech.TrySpeakAsync(text);
    }

    public void Stop()
    {
        lock (_stateLock) _generation++;
        _kokoroSpeech?.Stop();
        _windowsSpeech.Stop();
    }

    public bool TryPause() =>
        (_kokoroSpeech?.TryPause() ?? false) || _windowsSpeech.TryPause();

    public bool TryResume() =>
        (_kokoroSpeech?.TryResume() ?? false) || _windowsSpeech.TryResume();

    public PlaybackNavigationState NavigationState =>
        _kokoroSpeech?.State != SpeechPlaybackState.Idle
            && _kokoroSpeech is IPlaybackNavigationSpeechService navigation
                ? navigation.NavigationState
                : PlaybackNavigationState.Unavailable;

    public bool TryRestartCurrentUnit() =>
        _kokoroSpeech?.State != SpeechPlaybackState.Idle
        && _kokoroSpeech is IPlaybackNavigationSpeechService navigation
        && navigation.TryRestartCurrentUnit();

    public bool TryRestartFromBeginning() =>
        _kokoroSpeech?.State != SpeechPlaybackState.Idle
        && _kokoroSpeech is IPlaybackNavigationSpeechService navigation
        && navigation.TryRestartFromBeginning();

    public bool TryMoveToNextUnit() =>
        _kokoroSpeech?.State != SpeechPlaybackState.Idle
        && _kokoroSpeech is IPlaybackNavigationSpeechService navigation
        && navigation.TryMoveToNextUnit();

    private void OnSpeakingStateChanged(object? sender, EventArgs eventArgs)
    {
        if (sender is ISpeechService backend)
            LastOutcome = backend.State == SpeechPlaybackState.Idle ? backend.LastOutcome : PlaybackOutcome.Unknown;
        SpeakingStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        Stop();
        if (_kokoroSpeech is IAsyncDisposable kokoro) await kokoro.DisposeAsync();
        Dispose();
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _windowsSpeech.SpeakingStateChanged -= OnSpeakingStateChanged;
        if (_kokoroSpeech is not null)
        {
            _kokoroSpeech.SpeakingStateChanged -= OnSpeakingStateChanged;
        }

        Stop();
        _kokoroSpeech?.Dispose();
        _windowsSpeech.Dispose();
    }
}
