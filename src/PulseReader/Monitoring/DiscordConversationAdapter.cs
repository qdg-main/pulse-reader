using System.Diagnostics;
using UIA = Interop.UIAutomationClient;

namespace PulseReader.Monitoring;

internal sealed record DiscordTextNode(int Type, string Id, string Role, string ClassName,
    string Text, IReadOnlyList<DiscordTextNode> Children, bool Hidden = false, string DocumentUrl = "",
    bool Phoenix = false);

internal sealed class DiscordConversationAdapter
{
    private bool? _recognized;
    private readonly DiscordAuthorMemory _authors = new();
    public bool IsRecognized => _recognized is true;

    public WindowTextSnapshot? TryRead(UIA.IUIAutomation automation, UIA.IUIAutomationElement source,
        WindowTextFingerprinter? fingerprinter = null, MonitoringCaptureContext? capture = null)
    {
        var frame = Capture(automation, source, capture);
        return frame is null ? null : ReadFrame(frame, _authors, fingerprinter);
    }

    internal static WindowTextSnapshot ReadFrame(DiscordTextNode frame, DiscordAuthorMemory? authors = null,
        WindowTextFingerprinter? fingerprinter = null)
    {
        var nodes = Descendants(frame).ToArray();
        if (nodes.Any(n => !n.Hidden && n.Role is "dialog" or "alertdialog")) return Unavailable();
        var candidates = frame.Phoenix ? frame.Children : nodes;
        var lists = candidates.Where(n => !n.Hidden && n.Type == 50008
            && (frame.Phoenix ? n.Role == "list" : HasClass(n, "scrollerInner"))).ToArray();
        if (lists.Length != 1) return Unavailable();
        var rows = new Dictionary<string, MessageRow?>(StringComparer.Ordinal);
        string? channel = null;
        foreach (var row in lists[0].Children)
        {
            if (row.Type != 50007) continue;
            // Chromium identifies the list item. Phoenix identifies its
            // direct article instead. Never search inside quoted messages.
            var unique = TryUnique(row.Children, static n => n.Role == "article", out var article);
            if (frame.Phoenix && !unique) return Unavailable();
            var key = frame.Phoenix ? article?.Id ?? "" : row.Id;
            if (!TryMessageId(key, out var owner, out var id)) continue;
            channel ??= owner;
            if (channel != owner) return Unavailable();
            // A redraw can briefly expose two versions of the same post.
            // Keep the ID but neither version's body or author.
            var parsed = unique && article is not null ? ParseArticle(article, id, frame.Phoenix) : null;
            if (!rows.TryAdd(key, parsed)) rows[key] = null;
        }
        // Empty lists have no message IDs yet. The document's actual route
        // supplies identity before the first arrival; sidebar labels do not.
        if (channel is null)
        {
            if (frame.Phoenix) return Unavailable();
            var channels = nodes.Where(n => !n.Hidden && n.Type == 50030 && n.Id == "RootWebArea")
                .Select(n => ChannelFromRoute(n.DocumentUrl)).Where(c => c.Length > 0)
                .Distinct(StringComparer.Ordinal).ToArray();
            if (channels.Length != 1) return Unavailable();
            channel = channels[0];
        }
        authors ??= new();
        authors.SetChannel(channel);
        foreach (var row in rows.Values)
            if (row is { Author.Length: > 0 }) authors.Remember(row.Label, row.Author);
        var blocks = new List<WindowTextBlock>(rows.Count);
        var previousAuthor = "";
        foreach (var (key, row) in rows)
        {
            var text = "";
            var authorPrefixLength = 0;
            WindowTextFingerprint? bodyFingerprint = null;
            if (row is not null)
            {
                var author = row.Author;
                // Discord omits the username only for continuations of the
                // preceding message group. Reply labels can differ from the
                // group's header label, so prefer that structural relationship.
                if (author.Length == 0 && row.Continuation) author = previousAuthor;
                if (author.Length == 0) author = authors.Resolve(row.Label);
                previousAuthor = author;
                var content = row.Body is null ? "" : ReadBody(row.Body).Trim();
                if (content.Length > 0) bodyFingerprint = fingerprinter?.Create(content);
                if (author.Length > 0 && content.Length > 0)
                {
                    var prefix = author.TrimEnd('.', '!', '?') + ". ";
                    authorPrefixLength = prefix.Length;
                    text = prefix + content;
                }
            }
            else previousAuthor = "";
            // Empty bodies still carry identity: attachments and own posts must
            // not become new speech when edited or when metadata changes later.
            blocks.Add(new(key, text, Order: blocks.Count, DiscreteBodyFingerprint: bodyFingerprint,
                DiscreteAuthorPrefixLength: authorPrefixLength));
        }
        // Only the observed message composer, never search, nickname editing,
        // or unrelated editable controls. Null means unavailable, [] means empty.
        var composers = candidates.Where(n => !n.Hidden && n.Type == 50004 && n.Role == "textbox"
            && (frame.Phoenix ? n.Id == "chat-composer" : HasClass(n, "slateTextArea"))).ToArray();
        IReadOnlyList<WindowTextFingerprint>? drafts = null;
        if (composers.Length == 1 && fingerprinter is not null)
        {
            var draft = fingerprinter.Create(frame.Phoenix ? composers[0].Text
                : string.Concat(composers[0].Children.Select(ReadBody)));
            drafts = draft.WordCount > 0 ? [draft] : [];
        }
        return new(blocks, EditableFingerprints: drafts, Context: new("discord:" + channel), IsDiscreteFeed: true);
    }

    internal static bool TryMessageId(string key, out string channel, out ulong id)
    {
        channel = "";
        id = 0;
        var parts = key.Split('-');
        if (parts.Length != 4 || parts[0] != "chat" || parts[1] != "messages"
            || !ulong.TryParse(parts[2], out _) || !ulong.TryParse(parts[3], out id)) return false;
        channel = parts[2];
        return true;
    }

    private static string ChannelFromRoute(string route)
    {
        if (!Uri.TryCreate(route, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.Host is not ("discord.com" or "canary.discord.com" or "ptb.discord.com")) return "";
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 && parts[0] == "channels"
            && (parts[1] == "@me" || ulong.TryParse(parts[1], out _))
            && ulong.TryParse(parts[2], out _) ? parts[2] : "";
    }

    private sealed record MessageRow(string Author, string Label, bool Continuation, DiscordTextNode? Body);

    private static MessageRow? ParseArticle(DiscordTextNode article, ulong id, bool phoenix)
    {
        // Only the current post's direct body qualifies. Quoted originals have
        // their own content IDs inside a separate reply preview.
        var contentId = "message-content-" + id;
        if (!TryUnique(article.Children, n => n.Id == contentId, out var body)) return null;
        if (phoenix)
        {
            // Badge buttons follow the name. Reply previews and reactions
            // can contain their own buttons outside this heading.
            if (!TryUnique(article.Children, n => n.Role == "heading", out var heading)) return null;
            var label = AuthorLabel(article.Text);
            if (heading is null) return new("", label, false, body);
            if (heading.Children.FirstOrDefault() is not { Type: 50000, Children: [{ Type: 50020 } text] } button
                || string.IsNullOrWhiteSpace(button.Text) || text.Text != button.Text
                || !heading.Text.StartsWith(button.Text, StringComparison.Ordinal)) return null;
            return new(button.Text.Trim(), label, false, body);
        }
        var usernameId = "message-username-" + id;
        if (!TryUnique(Descendants(article), n => n.Id == usernameId, out var header)) return null;
        var author = "";
        if (header is not null)
        {
            if (!TryUnique(Descendants(header), static n => n.Type == 50000 && HasClass(n, "username"),
                out var name)) return null;
            author = name?.Text.Trim() ?? "";
        }
        return new(author, AuthorLabel(article.Text), header is null && !HasClass(article, "groupStart"), body);
    }

    // A missing header or body is normal for grouped posts and attachments.
    // Multiple candidates mean the row is ambiguous until the next capture.
    private static bool TryUnique(IEnumerable<DiscordTextNode> nodes, Func<DiscordTextNode, bool> matches,
        out DiscordTextNode? result)
    {
        result = null;
        foreach (var node in nodes)
        {
            if (!matches(node)) continue;
            if (result is not null) return false;
            result = node;
        }
        return true;
    }

    private static string AuthorLabel(string label)
    {
        // This is a lookup key only, NEVER speech. Consecutive posts inherit
        // the header's combined accessibility label, including arbitrary badges.
        var end = label.IndexOf(" , ", StringComparison.Ordinal);
        if (end < 1) return "";
        return label[..end].Trim();
    }

    private static string ReadBody(DiscordTextNode node)
    {
        if (node.Type == 50004 || node.Role == "time" || HasClass(node, "hiddenVisually")
            || HasClass(node, "edited") || HasClass(node, "spoilerHidden")) return "";
        // Channel links combine the icon's accessible name (e.g. "Text"),
        // an invisible separator and the visible channel label. Keep the
        // label alone, including any formatting within the name.
        if (node.Type == 50005 && HasClass(node, "channelMention"))
        {
            if (node.Children.Count == 0) return node.Text.StartsWith('#') ? node.Text : "";
            return string.Concat(node.Children.Where(c => !(c.Type == 50020 && c.Text.Length == 1
                && char.GetUnicodeCategory(c.Text[0]) == System.Globalization.UnicodeCategory.Format))
                .Select(ReadBody));
        }
        // Inline mentions can expose only a button/link's accessible name,
        // with no Text children. Read that name once, not both it and its children.
        if (HasClass(node, "mention") && node.Text.Length > 0) return node.Text;
        if (node.Type == 50000 && !HasClass(node, "mention")) return "";
        if (node.Type == 50006) return ""; // decorative/emoji images, not attachment descriptions
        if (node.Type == 50020 && node.Children.Count == 0) return node.Text;
        // Text leaves retain punctuation and inline spacing. Adding a space per
        // node would break links, code, and formatted words.
        return string.Concat(node.Children.Select(ReadBody));
    }

    private static bool HasClass(DiscordTextNode node, string token) => node.ClassName
        .Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(c => c == token || c.StartsWith(token + "_", StringComparison.Ordinal));
    private static WindowTextSnapshot Unavailable() => new([], Context: new(""), IsDiscreteFeed: true);

    internal DiscordTextNode? Capture(UIA.IUIAutomation automation, UIA.IUIAutomationElement source, MonitoringCaptureContext? capture = null)
    {
        _recognized ??= IsDiscordProcess(source.CurrentProcessId);
        if (!IsRecognized) return null;
        capture ??= new MonitoringCaptureContext();
        var scope = ConversationLandmarks.Find(automation, source, discord: true, capture);
        if (scope is null) return new(0, "", "", "", "", []);
        var request = automation.CreateCacheRequest();
        request.TreeScope = UIA.TreeScope.TreeScope_Subtree;
        request.TreeFilter = automation.RawViewCondition;
        request.AutomationElementMode = UIA.AutomationElementMode.AutomationElementMode_None;
        foreach (var property in new[] { UIA.UIA_PropertyIds.UIA_ControlTypePropertyId,
            UIA.UIA_PropertyIds.UIA_NamePropertyId, UIA.UIA_PropertyIds.UIA_AutomationIdPropertyId,
            UIA.UIA_PropertyIds.UIA_AriaRolePropertyId, UIA.UIA_PropertyIds.UIA_ClassNamePropertyId,
            UIA.UIA_PropertyIds.UIA_IsOffscreenPropertyId, UIA.UIA_PropertyIds.UIA_IsPasswordPropertyId })
            request.AddProperty(property);
        var count = 0;
        var characters = 0;
        var children = new List<DiscordTextNode>
        {
            Read(capture.Read("capture-discord-list", () => scope.Body.BuildUpdatedCache(request)), 0, false)
        };
        if (scope.Phoenix && scope.Composer is { } phoenixEditor)
        {
            if (ReadPhoenixDraft(phoenixEditor, capture) is { } draft)
                children.Add(new(50004, "chat-composer", "textbox", "", draft, []));
        }
        else if (scope.Composer is { } editor)
            children.Add(Read(capture.Read("capture-discord-composer", () => editor.BuildUpdatedCache(request)), 0, false));
        if (scope.Document is { } document && !children[0].Children.Any(row => TryMessageId(row.Id, out _, out _)))
        {
            var url = capture.Read("capture-discord-route",
                () => document.GetCurrentPropertyValue(UIA.UIA_PropertyIds.UIA_ValueValuePropertyId)) as string;
            children.Add(new(50030, "RootWebArea", "", "", "", [], DocumentUrl: url ?? ""));
        }
        return new(0, "", "", "", "", children, Phoenix: scope.Phoenix);

        DiscordTextNode Read(UIA.IUIAutomationElement element, int depth, bool inConversation)
        {
            capture.Check();
            if (++count > 20000 || depth > 80)
                throw new InvalidOperationException("Discord's accessibility tree exceeded the capture budget.");
            var type = element.CachedControlType;
            var id = element.CachedAutomationId ?? "";
            var role = element.CachedAriaRole ?? "";
            var name = element.CachedName ?? "";
            var password = element.CachedIsPassword != 0;
            var classes = element.CachedClassName ?? "";
            var composer = type == 50004 && role == "textbox"
                && classes.Split(' ').Any(c => c.StartsWith("slateTextArea_", StringComparison.Ordinal));
            inConversation |= id.StartsWith("chat-messages-", StringComparison.Ordinal)
                || composer;
            var text = inConversation && !password && type != 50004 ? name : "";
            characters += text.Length;
            if (characters > 1_000_000) throw new InvalidOperationException("Discord's message text exceeded the capture budget.");
            var children = new List<DiscordTextNode>();
            if (!password && (type != 50004 || composer))
            {
                var cached = element.GetCachedChildren();
                for (var i = 0; cached is not null && i < cached.Length; i++)
                    children.Add(Read(cached.GetElement(i), depth + 1, inConversation));
            }
            return new(type, id, role, classes, text, children,
                element.CachedIsOffscreen != 0 || password);
        }
    }

    internal static string? ReadPhoenixDraft(UIA.IUIAutomationElement editor, MonitoringCaptureContext capture)
    {
        // The edit's name is a placeholder, not the draft. A missing value
        // is distinct from an empty value following submission.
        if (editor.CurrentControlType != 50004 || editor.CurrentAutomationId != "chat-composer"
            || editor.CurrentIsPassword != 0 || editor.CurrentIsOffscreen != 0) return null;
        var value = capture.Read("capture-discord-draft",
            () => editor.GetCurrentPropertyValue(UIA.UIA_PropertyIds.UIA_ValueValuePropertyId));
        return value is string { Length: < 16384 } draft ? draft : null;
    }

    internal static IEnumerable<DiscordTextNode> Descendants(DiscordTextNode node)
    {
        yield return node;
        foreach (var child in node.Children)
            foreach (var nested in Descendants(child)) yield return nested;
    }

    private static bool IsDiscordProcess(int id)
    {
        try { using var process = Process.GetProcessById(id); return process.ProcessName.Equals("Discord", StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}

// Keep clean names across message-list virtualization, but never across channels.
// Ambiguous decorated labels are withheld instead of attributing to the wrong author.
internal sealed class DiscordAuthorMemory
{
    private string _channel = "";
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    public void SetChannel(string channel)
    {
        if (_channel == channel) return;
        _channel = channel;
        _names.Clear();
    }
    public void Remember(string label, string name)
    {
        if (label.Length == 0) return;
        if (_names.TryGetValue(label, out var previous))
        {
            if (previous != name) _names[label] = "";
            return;
        }
        if (_names.Count >= 256) _names.Remove(_names.Keys.First());
        _names[label] = name;
    }
    public string Resolve(string label) => _names.GetValueOrDefault(label, "");
}
