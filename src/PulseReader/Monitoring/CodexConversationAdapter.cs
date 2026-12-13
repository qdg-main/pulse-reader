namespace PulseReader.Monitoring;

internal enum CodexTextPartKind
{
    UserBoundary, AssistantBoundary, UserText, Content, WorkingContent, FinalAnnouncement, ActiveAssistant, CollapsedAssistantHistory
}

internal sealed record CodexTextPart(CodexTextPartKind Kind, string Text, int Order = 0, string ParagraphKey = "",
    string UserMessageKey = "", string AssistantGroupKey = "", bool IsWorkingBoundary = false, string BoundaryKey = "",
    bool IsDirectAnswerHeading = false);

internal sealed class CodexConversationAdapter() : StreamingConversationAssembler("codex-message")
{
    internal CodexDotTranscript Dot { get; } = new();
    public bool IsRecognized { get; set; }
}
