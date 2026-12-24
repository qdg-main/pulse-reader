using static PulseReader.Monitoring.WindowTextSnapshotReader;

namespace PulseReader.Monitoring;

// Dot has a separate chat surface. Its rows can be virtualized and the user's
// Dot can be renamed. Use the incoming bubble structure, never a display name.
internal sealed class CodexDotTranscript
{
    private string _view = "";
    private string _tail = "";
    private bool _pendingBubble;
    private IReadOnlyList<WindowTextBlock> _blocks = [];

    internal static bool IsRoot(string classes) =>
        ContainsCssClassToken(classes, "messages-scroll") && ContainsCssClassToken(classes, "peer/transcript");

    internal static bool AtLiveEdge(bool? scrollable, object? position) =>
        scrollable == false || scrollable == true && position is double and >= 99.9 and <= 100;

    internal WindowTextSnapshot Reset()
    {
        _view = _tail = "";
        _pendingBubble = false;
        _blocks = [];
        return WindowTextSnapshot.Unavailable;
    }

    internal WindowTextSnapshot Read(CachedCodexTranscriptNode root, string key)
    {
        if (root.Key != key || !Stable(root) || !IsRoot(root.ClassName) || !Safe(root)
            || Child(root, "message-list") is not { } list
            || !list.ClassName.Contains("--orbit-messages-content-x", StringComparison.Ordinal)) return Reset();

        var rows = list.Children.Where(n => n.Role == "article" && Has(n, "message-row")).ToArray();
        if (rows.Length == 0 || rows.Length > GenericFeedAdapter.MaximumBlocks
            || rows.Any(n => !Stable(n)) || rows.Select(n => n.Key).Distinct().Count() != rows.Length)
            return Reset();

        var view = "codex-dot:" + key;
        var baseline = _view != view;
        var anchor = baseline ? -1 : Array.FindIndex(rows, n => n.Key == _tail);
        // Losing the last row can mean a remount, scrolling or loading history.
        // Require a fresh silent baseline before allowing another append.
        if (!baseline && anchor < 0) return Reset();
        var start = baseline ? rows.Length - 1 : _pendingBubble ? anchor : anchor + 1;
        var blocks = new List<WindowTextBlock>();
        for (var i = start; i < rows.Length; i++)
        {
            var row = rows[i];
            if (Incoming(row) is not { } text) continue;
            blocks.Add(new(row.Key, text, row.Key, blocks.Count));
        }
        // A new row can precede its bubble and action strip. Never revisit
        // existing history or reinterpret an outgoing row as an incoming one.
        var last = rows[^1];
        _pendingBubble = !baseline && start < rows.Length && Safe(last) && !Has(last, "self")
            && blocks.LastOrDefault()?.Key != last.Key
            && (last.Children.Count == 0 || AwaitingActions(last));
        if (baseline || start < rows.Length) _blocks = blocks;
        _view = view;
        _tail = last.Key;
        return new(_blocks, Context: new(view));
    }

    private static bool AwaitingActions(CachedCodexTranscriptNode row) =>
        MessageBody(row) is { } body && Child(body, "message-bubble-surface") is not null
        && !body.Children.Any(n => Has(n, "message-inline-actions--orbit"));

    private static CachedCodexTranscriptNode? MessageBody(CachedCodexTranscriptNode row)
    {
        if (!Safe(row) || Has(row, "self") || Child(row, "message-bubble-wrap") is not { } wrap
            || !wrap.Children.Any(n => n.Role == "heading" && Has(n, "sr-only")
                && !string.IsNullOrWhiteSpace(n.Text) && n.Text != "You")
            || Child(wrap, "message-content-stack") is not { } stack
            || Child(stack, "message-content") is not { } content) return null;
        return Child(content, "message-body");
    }

    private static string? Incoming(CachedCodexTranscriptNode row)
    {
        if (MessageBody(row) is not { } body
            || Child(body, "message-inline-actions--orbit") is null
            || Child(body, "message-bubble-surface") is not { } surface
            || Child(surface, "message-bubble") is not { } bubble) return null;

        var parts = new List<string>();
        foreach (var node in bubble.Children)
        {
            if (!Safe(node)) continue;
            if (node.Role == "group" && node.ClassName.StartsWith("Paragraph-", StringComparison.Ordinal))
                AddParagraph(node);
            else if (node.Role == "list" && node.ClassName.StartsWith("List-", StringComparison.Ordinal))
                foreach (var item in node.Children.Where(n => n.Role == "listitem" && Safe(n)))
                    AddParagraph(item);
        }
        return parts.Count == 0 ? null : string.Join('\n', parts);

        void AddParagraph(CachedCodexTranscriptNode paragraph)
        {
            var text = string.Concat(paragraph.Children.Select(Inline)).Trim();
            if (text.Length > 0 && ShouldIncludeObservedText(text, false, false, false, false)) parts.Add(text);
        }

        static string Inline(CachedCodexTranscriptNode node)
        {
            if (!Safe(node) || node.Type != 50020 || IsAccessibilityOnlyClass(node.ClassName)) return "";
            if (node.Role == "description" && node.Children.Count == 0) return node.Text;
            return node.Role is "strong" or "emphasis" ? string.Concat(node.Children.Select(Inline)) : "";
        }
    }

    private static bool Stable(CachedCodexTranscriptNode node) =>
        node.Key.Length != 0 && !node.Key.Contains(":cached:", StringComparison.Ordinal);

    private static bool Safe(CachedCodexTranscriptNode node) =>
        !node.Hidden && !MonitoringEditabilityPolicy.IsEditable(node)
        && node.Type is 50026 or 50020 or 50008 or 50007
        && !CodexConversationView.IsBlockingOverlay(node.Role, node.ClassName, node.AriaProperties);

    private static bool Has(CachedCodexTranscriptNode node, string token) =>
        ContainsCssClassToken(node.ClassName, token);

    private static CachedCodexTranscriptNode? Child(CachedCodexTranscriptNode parent, string token)
    {
        var matches = parent.Children.Where(c => Has(c, token)).Take(2).ToArray();
        return matches.Length == 1 && matches[0].Role == "group" && Safe(matches[0]) ? matches[0] : null;
    }
}
