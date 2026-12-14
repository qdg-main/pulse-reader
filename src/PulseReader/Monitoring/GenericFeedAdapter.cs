using UIA = Interop.UIAutomationClient;

namespace PulseReader.Monitoring;

// Automatic speech requires a positively identified feed. A visible document,
// a changing label or a large central panel alone is insufficient evidence.
internal sealed class GenericFeedAdapter
{
    internal const int MaximumBlocks = 512;
    internal const int MaximumCharacters = 100_000;
    private const int MaximumHistoryKeys = 20_000;
    private WindowTextSnapshot? _previous;
    private readonly Dictionary<string, LinkedListNode<string>> _hidden = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _history = new();
    private string _historyView = "";
    internal bool HasFeed => _previous is not null;

    internal WindowTextSnapshot Read(UIA.IUIAutomation automation, UIA.IUIAutomationElement source,
        MonitoringCaptureContext capture)
    {
        var candidate = Locate();
        if (candidate is null) return Suspend();
        var (element, key, kind, atEnd, scope) = candidate.Value;
        var tree = WindowTextSnapshotReader.CacheCodexTranscript(automation, element, key, capture);
        // A modal, another pane or a changed route can appear during a provider call.
        var confirmed = Locate();
        if (confirmed is null || confirmed.Value.Key != key || confirmed.Value.Kind != kind
            || confirmed.Value.Scope != scope || tree.Key != key) return Suspend();
        return Observe(tree, kind, atEnd && confirmed.Value.AtEnd, scope);

        (UIA.IUIAutomationElement Element, string Key, string Kind, bool AtEnd, string Scope)? Locate()
        {
            UIA.IUIAutomationCondition Role(string role) =>
                automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_AriaRolePropertyId, role);
            UIA.IUIAutomationCondition Named(string name) =>
                automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_NamePropertyId, name);
            var nativeList = automation.CreateAndCondition(automation.CreatePropertyCondition(
                UIA.UIA_PropertyIds.UIA_ControlTypePropertyId, UIA.UIA_ControlTypeIds.UIA_ListControlTypeId),
                automation.CreateOrCondition(Named("Chat messages"), Named("Conversation messages")));
            var candidates = automation.CreateAndCondition(automation.ControlViewCondition,
                automation.CreateOrCondition(nativeList, automation.CreateOrCondition(Role("log"), Role("feed"))));
            var modal = automation.CreateOrCondition(automation.CreateOrCondition(Role("dialog"), Role("alertdialog")),
                automation.CreatePropertyConditionEx(UIA.UIA_PropertyIds.UIA_AriaPropertiesPropertyId,
                    "modal=true", UIA.PropertyConditionFlags.PropertyConditionFlags_MatchSubstring));
            var visible = automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_IsOffscreenPropertyId, false);
            // A semantic group may be absent from the control view. Search
            // the raw view for landmarks only, without collecting page text.
            var structured = automation.CreateAndCondition(Role("group"), automation.CreatePropertyCondition(
                UIA.UIA_PropertyIds.UIA_AutomationIdPropertyId, "chat-messages"));
            var request = automation.CreateCacheRequest();
            request.TreeFilter = automation.RawViewCondition;
            request.TreeScope = UIA.TreeScope.TreeScope_Element;
            var markers = capture.Read("capture-feed-landmarks", () => source.FindAllBuildCache(
                UIA.TreeScope.TreeScope_Descendants, automation.CreateAndCondition(visible,
                    automation.CreateOrCondition(automation.CreateOrCondition(candidates, structured), modal)), request));
            if (markers.Length != 1) return null;
            var item = markers.GetElement(0);
            var role = item.CurrentAriaRole ?? "";
            if (role is "dialog" or "alertdialog" || IsModal(item.CurrentAriaProperties)) return null;
            var kind = role is "log" or "feed" ? role :
                role == "group" && item.CurrentAutomationId == "chat-messages" ? "structured" : "messages";
            var scope = "";
            if (kind == "structured")
            {
                if (item.CurrentControlType != 50026 || item.GetRuntimeId() is not { Length: > 0 } id) return null;
                scope = string.Join('.', id);
                var scrollable = automation.CreatePropertyCondition(
                    UIA.UIA_PropertyIds.UIA_ScrollVerticallyScrollablePropertyId, true);
                var panes = capture.Read("capture-chat-viewports", () => item.FindAllBuildCache(
                    UIA.TreeScope.TreeScope_Descendants, automation.CreateAndCondition(visible,
                        automation.CreateAndCondition(Role("group"), scrollable)), request));
                UIA.IUIAutomationElement? viewport = null;
                for (var i = 0; i < panes.Length; i++)
                {
                    capture.Check();
                    var pane = panes.GetElement(i);
                    if (pane.GetCurrentPattern(UIA.UIA_PatternIds.UIA_ScrollPatternId)
                        is not UIA.IUIAutomationScrollPattern { CurrentVerticalScrollPercent: >= 99.9 and <= 100 }) continue;
                    if (viewport is not null) return null;
                    viewport = pane;
                }
                if (viewport is null) return null;
                item = viewport;
            }
            if (kind == "messages" && (item.CurrentControlType != 50008
                || item.CurrentName is not ("Chat messages" or "Conversation messages"))) return null;
            var runtime = item.GetRuntimeId();
            if (runtime is not { Length: > 0 }) return null;
            var walker = automation.RawViewWalker;
            var current = item;
            var documents = 0;
            var namedChat = kind is "messages" or "structured";
            var inScope = kind != "structured";
            var atEnd = false;
            for (var depth = 0; depth < 32 && current is not null; depth++)
            {
                capture.Check();
                if (automation.CompareElements(current, source) != 0)
                    return inScope ? (item, string.Join('.', runtime), kind, atEnd, scope) : null;
                var currentRole = current.CurrentAriaRole ?? "";
                var type = current.CurrentControlType;
                if (!inScope && currentRole == "group" && current.CurrentAutomationId == "chat-messages"
                    && current.GetRuntimeId() is { Length: > 0 } parentId && string.Join('.', parentId) == scope)
                    inScope = true;
                // Only a conversation label on the feed or its enclosing
                // group can authorize crossing a side-panel boundary. Never
                // use window titles, sibling controls or individual messages.
                if (!namedChat && documents == 0 && (depth == 0 || currentRole is "group" or "region" or "complementary"))
                    namedChat = IsConversationLabel(current.CurrentName);
                if (current.CurrentIsOffscreen != 0 || current.CurrentIsPassword != 0
                    || Excluded(type, currentRole, current.CurrentClassName ?? "", namedChat)
                    || IsModal(current.CurrentAriaProperties)) return null;
                // An explicitly scoped chat can live in an embedded document
                // (page, frame and frame document). Never read those documents.
                if (type == 50030 && (!inScope || ++documents > (kind == "structured" ? 3 : 1))) return null;
                // A log often delegates scrolling to its enclosing viewport.
                // Do not mistake the page's own scrollbar for the chat's.
                if (!atEnd && documents == 0 && (depth == 0 || currentRole is "group" or "region")
                    && current.GetCurrentPattern(UIA.UIA_PatternIds.UIA_ScrollPatternId)
                        is UIA.IUIAutomationScrollPattern scroll && scroll.CurrentVerticallyScrollable != 0)
                {
                    if (scroll.CurrentVerticalScrollPercent is not (>= 99.9 and <= 100)) return null;
                    atEnd = true;
                }
                current = walker.GetParentElement(current);
            }
            return null;
        }
    }

    private static bool IsModal(string? properties) =>
        properties?.Contains("modal=true", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsConversationLabel(string? name) =>
        string.Equals(name, "Chat messages", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Conversation messages", StringComparison.OrdinalIgnoreCase);

    internal static bool Excluded(int type, string role, string classes, bool namedChat = false) =>
        type is 50000 or 50004 or 50021 or 50017
        || role is "status" or "alert" or "banner" or "contentinfo"
            or "dialog" or "alertdialog" or "textbox" or "search" or "searchbox" or "progressbar"
            or "menu" or "menubar" or "tooltip" or "time" or "button" or "heading"
        || WindowTextSnapshotReader.IsInteractiveChromeElement(type)
        || WindowTextSnapshotReader.IsAccessibilityOnlyClass(classes)
        || WindowTextSnapshotReader.IsNavigationRole(role)
        || IsAuxiliary(classes, namedChat && role == "main")
        || !namedChat && (role == "complementary" || classes.Contains("sidebar", StringComparison.OrdinalIgnoreCase))
        || classes.Contains("notification", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuxiliary(string classes, bool chatHost)
    {
        // A host can explicitly hide its loading skeleton. Keep checking
        // every other token, including real placeholders on the same host.
        if (!chatHost) return WindowTextSnapshotReader.IsAuxiliaryClassName(classes);
        return classes.Split(' ').Any(token => !token.Equals("hide-skeleton", StringComparison.OrdinalIgnoreCase)
            && WindowTextSnapshotReader.IsAuxiliaryClassName(token));
    }

    private static bool UnsafeNode(CachedCodexTranscriptNode node) =>
        node.Hidden || MonitoringEditabilityPolicy.IsEditable(node)
        || IsModal(node.AriaProperties) || Excluded(node.Type, node.Role, node.ClassName);

    // Unlike a log, a group can contain unrelated prose. Require a single
    // list of sibling rows with distinct author and message fields. Pass
    // only the body through the normal visibility and history checks.
    private static CachedCodexTranscriptNode? StructuredRows(CachedCodexTranscriptNode viewport)
    {
        CachedCodexTranscriptNode? list = null;
        var ambiguous = false;
        Visit(viewport);
        return ambiguous ? null : list;

        (int Authors, int Bodies, CachedCodexTranscriptNode? BodyNode) Visit(CachedCodexTranscriptNode node)
        {
            if (ambiguous || node is not { Type: 50026, Role: "group" } || UnsafeNode(node)) return default;
            if (node.AutomationId == "author-name") return (Body(node).Length > 0 ? 1 : 0, 0, null);
            if (node.AutomationId == "message") return (0, 1, node);

            var authors = 0;
            var bodies = 0;
            CachedCodexTranscriptNode? body = null;
            Dictionary<int, CachedCodexTranscriptNode>? pairs = null;
            for (var i = 0; i < node.Children.Count; i++)
            {
                var child = node.Children[i];
                var fields = Visit(child);
                authors += fields.Authors;
                bodies += fields.Bodies;
                body ??= fields.BodyNode;
                if (fields is (1, 1, { } message) && node.Children.Count >= 2)
                    (pairs ??= [])[i] = child with { Children = [message] };
            }
            if (pairs is { Count: >= 2 })
            {
                if (list is not null || node.Key.Length == 0 || node.Key.Contains(":cached:", StringComparison.Ordinal))
                    ambiguous = true;
                // Keep identities of hidden and unconfirmed rows, never their text.
                else list = node with { Children = node.Children.Select((row, i) =>
                    pairs.TryGetValue(i, out var pair) ? pair : row with { Hidden = true, Children = [] }).ToArray() };
            }
            return (authors, bodies, body);
        }
    }

    private void RememberHidden(string key)
    {
        // Keep the last confirmed window as the baseline during rotation.
        // Refresh still-mounted hidden rows so old, unmounted identities
        // expire first. A busy chat must never exhaust its history budget.
        if (_hidden.TryGetValue(key, out var existing))
        {
            _history.Remove(existing);
            _history.AddLast(existing);
            return;
        }
        if (_hidden.Count == MaximumHistoryKeys)
        {
            _hidden.Remove(_history.First!.Value);
            _history.RemoveFirst();
        }
        _hidden.Add(key, _history.AddLast(key));
    }

    private WindowTextSnapshot Suspend()
    {
        // The provider may temporarily unmount a whole row or even the list.
        // Keep identities only, so returning to the same view stays quiet.
        if (_previous is not null)
            foreach (var block in _previous.Blocks) RememberHidden(block.Key);
        _previous = null;
        return WindowTextSnapshot.Unavailable;
    }

    internal WindowTextSnapshot Observe(CachedCodexTranscriptNode root, string kind, bool atEnd = false,
        string scope = "")
    {
        if (UnsafeNode(root) || root.Key.Length == 0) return Suspend();
        if (kind == "structured")
        {
            if (!atEnd || scope.Length == 0 || StructuredRows(root) is not { } rows) return Suspend();
            root = rows with { Key = $"{scope}/{root.Key}/{rows.Key}" };
        }
        else if (kind is not ("log" or "feed" or "messages")
            || (kind == "messages" ? root.Type != 50008 : root.Role != kind)) return Suspend();

        var view = "generic:" + kind + ":" + root.Key;
        if (_historyView != view)
        {
            _historyView = view;
            _hidden.Clear();
            _history.Clear();
            _previous = null;
        }
        var blocks = new List<WindowTextBlock>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var revealed = false;
        void TrackVisibility(CachedCodexTranscriptNode node)
        {
            if (node.Hidden)
            {
                RememberHidden(node.Key);
                return;
            }
            // Revealing controls or decorative images cannot add speech.
            if (UnsafeNode(node) || node.Type is 50006 or 50030) return;
            // Only a silent baseline can consume the remembered key. During
            // a redraw the row may disappear again before that baseline.
            if (_previous is null)
            {
                if (_hidden.Remove(node.Key, out var entry)) _history.Remove(entry);
            }
            else revealed |= _hidden.ContainsKey(node.Key);
            foreach (var child in node.Children) TrackVisibility(child);
        }
        var characters = 0;
        // Some chats mount arrivals below the viewport before sliding them
        // into view. Remember the entire initial history, then defer unseen
        // trailing rows until they actually enter the confirmed list.
        var end = root.Children.Count;
        if (kind == "structured" && _previous is not null)
            while (end > 0 && root.Children[end - 1].Hidden) end--;
        for (var index = 0; index < end; index++)
        {
            var row = root.Children[index];
            revealed = false;
            TrackVisibility(row);
            if (row.Hidden || kind == "feed" && row.Role != "article"
                || kind == "messages" && row.Type != 50007) continue;
            var text = Body(row);
            if (text.Length == 0) continue;
            // Controls and clipped decorations can reappear without adding
            // speech. Only newly exposed prose needs a silent baseline.
            if (revealed && _previous?.Blocks.Any(b => b.Key == row.Key && b.Text == text) != true)
                return Suspend();
            characters += text.Length;
            if (blocks.Count >= MaximumBlocks || characters > MaximumCharacters
                || row.Key.Length == 0 || row.Key.Contains(":cached:", StringComparison.Ordinal)
                || !keys.Add(row.Key)) return Suspend();
            // Each row is a separate message. Sharing a container key across
            // the list would merge unrelated posts before draft suppression.
            blocks.Add(new(row.Key, text, row.Key, blocks.Count));
        }

        var snapshot = new WindowTextSnapshot(blocks, Context: new(view));
        var previous = _previous;
        if (previous?.Context?.ViewKey != view) return _previous = snapshot;
        var before = previous.Blocks;
        if (before.Count == 0)
        {
            if (blocks.Count > 1) return Suspend();
            return _previous = snapshot;
        }
        if (blocks.Count == 0) return Suspend();
        var drop = 0;
        while (drop < before.Count && before[drop].Key != blocks[0].Key) drop++;
        var overlap = before.Count - drop;
        if (drop > 0)
        {
            // A forward roll must retain the suffix of the old window. Some
            // providers remove the head a frame before appending the tail.
            if (!atEnd || overlap < 2) return Suspend();
            for (var i = 0; i < drop; i++)
            {
                if (keys.Contains(before[i].Key)) return Suspend();
                RememberHidden(before[i].Key);
            }
        }
        if (blocks.Count < overlap) return Suspend();
        for (var i = 0; i < overlap; i++)
        {
            var old = before[drop + i];
            if (old.Key != blocks[i].Key) return Suspend();
            if (old.Text == blocks[i].Text) continue;
            // The top line can be partially clipped. Retain its known text
            // without emitting a change if two other rows still anchor it.
            if (atEnd && i == 0 && overlap >= 3 && old.Text.EndsWith(blocks[i].Text, StringComparison.Ordinal))
            {
                blocks[i] = old with { Order = 0 };
                continue;
            }
            // Only a stationary window may extend its last sentence.
            if (drop != 0 || i != overlap - 1 || !blocks[i].Text.StartsWith(old.Text, StringComparison.Ordinal))
                return Suspend();
        }
        return _previous = snapshot;
    }

    private static string Body(CachedCodexTranscriptNode node)
    {
        if (UnsafeNode(node) || node.Type == 50030 || node.Role is "log" or "feed") return "";
        // Never use a parent's aggregate name when it contains controls or drafts.
        if (node.Children.Count > 0)
            return string.Join(' ', node.Children.Select(Body).Where(text => text.Length > 0));
        if (node.Type is not (50020 or 50007)) return "";
        var text = WindowTextSnapshotReader.RemoveNonverbalEdgeLabels(node.Text.Trim());
        return text.Length > 0 && WindowTextSnapshotReader.ShouldIncludeObservedText(
            text, false, false, false, false) ? text : "";
    }
}
