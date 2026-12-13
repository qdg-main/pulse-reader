using PulseReader.Speech;

namespace PulseReader.Monitoring;

internal sealed record CompletedResponseRevision(
    IReadOnlyList<string> DraftUnits, IReadOnlyList<string> FinalUnits,
    IReadOnlyList<int>? PublishedDraftIndices = null, int DraftPrefixOffset = 0, int FinalPrefixOffset = 0,
    (int DraftOffset, int Length)? EarlierOpening = null);

internal sealed class MonitoredTextEventArgs(
    string text,
    bool beginsCompletedResponse = false,
    long contextVersion = 0,
    bool isDiscreteMessage = false,
    SpeechRequest? speechRequest = null,
    CompletedResponseRevision? completedRevision = null,
    Action? playbackFinished = null,
    long playbackTurn = 0) : EventArgs
{
    public CompletedResponseRevision? CompletedRevision { get; } = completedRevision;
    public SpeechRequest? SpeechRequest { get; } = speechRequest;
    public long PlaybackTurn { get; } = playbackTurn;
    public Action? PlaybackFinished { get; } = playbackFinished;
    public bool IsDiscreteMessage { get; } = isDiscreteMessage;
    public long ContextVersion { get; } = contextVersion;
    public string Text { get; } = text;

    public bool BeginsCompletedResponse { get; } = beginsCompletedResponse;
}

internal sealed class MonitoringContextEventArgs(bool suspended) : EventArgs
{
    public bool Suspended { get; } = suspended;
}

internal sealed class MonitoringWorkerStoppedEventArgs(string reason, bool wasStarted, string stage) : EventArgs
{
    public string Reason { get; } = reason;
    public bool WasStarted { get; } = wasStarted;
    public string Stage { get; } = stage;
}
