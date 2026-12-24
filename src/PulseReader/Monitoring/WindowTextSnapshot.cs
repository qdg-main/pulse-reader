namespace PulseReader.Monitoring;

internal static class ConversationMessageKey
{
    public static bool IsKnown(string key) => key.StartsWith("codex-message:", StringComparison.Ordinal)
        || key.StartsWith("lmstudio-message:", StringComparison.Ordinal)
        || key.StartsWith("t3-message:", StringComparison.Ordinal);
}

internal sealed record WindowTextBlock(
    string Key,
    string Text,
    string ContainerKey = "",
    int Order = 0,
    bool IsStatus = false,
    string GroupKey = "",
    bool IsAggregate = false,
    bool IsCompletedAggregate = false,
    bool IsFinalResponse = false,
    WindowTextFingerprint? DiscreteBodyFingerprint = null,
    int DiscreteAuthorPrefixLength = 0,
    bool IsConfirmedFinalHandoff = false);

internal sealed record WindowTextFingerprint(
    string Hash,
    IReadOnlyList<string> WordHashes,
    int WordCount);

internal sealed record WindowTextSnapshot(
    IReadOnlyList<WindowTextBlock> Blocks,
    IReadOnlyList<WindowTextDiagnosticObservation>? Observations = null,
    IReadOnlyList<WindowTextFingerprint>? EditableFingerprints = null,
    string ResponseCycleKey = "",
    ConversationContext? Context = null,
    MonitoringThinkingSnapshot? Thinking = null,
    bool IsDiscreteFeed = false,
    string T3PromptHash = "",
    bool HasNewPrompt = false,
    bool T3StartsContinuation = false,
    bool T3CapturePaused = false,
    bool PreviousReplyConfirmed = false,
    bool T3PromptVisible = false,
    // Null uses normal deltas, zero is an unanchored redraw, and a positive
    // length is the surviving suffix of the previous working block.
    int? T3WorkingOverlap = null,
    bool T3TrimmedHistory = false)
{
    internal static WindowTextSnapshot Unavailable => new([], Context: new(""));
    internal bool IsGenericFeed => Context?.ViewKey.StartsWith("generic:", StringComparison.Ordinal) == true;

    public IReadOnlyList<WindowTextDiagnosticObservation> DiagnosticObservations { get; } =
        Observations ?? Array.Empty<WindowTextDiagnosticObservation>();

    public IReadOnlyList<WindowTextFingerprint> EditableTextFingerprints { get; } =
        EditableFingerprints ?? Array.Empty<WindowTextFingerprint>();
}

internal readonly record struct WindowTextChange(
    string Text,
    bool IsNewBlock,
    bool StartsAtBoundary,
    string Key = "",
    string ContainerKey = "",
    int Order = 0,
    bool IsReplacement = false,
    bool IsStatus = false,
    bool IsProvisional = false,
    string GroupKey = "",
    bool IsCompletedAggregate = false,
    bool IsFinalResponse = false,
    bool IsConfirmedFinalHandoff = false);
