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
    private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
    private string _historyView = "";
    internal bool HasFeed => _previous is not null;

    internal WindowTextSnapshot Read(UIA.IUIAutomation automation, UIA.IUIAutomationElement source,
        MonitoringCaptureContext capture)
    {
        var candidate = Locate();
        if (candidate is null) return Suspend();
        var (element, key, kind) = candidate.Value;
        var tree = WindowTextSnapshotReader.CacheCodexTranscript(automation, element, key, capture);
        // A modal, another pane or a changed route can appear during a provider call.
        var confirmed = Locate();
        if (confirmed is null || confirmed.Value.Key != key || confirmed.Value.Kind != kind
            || tree.Key != key) return Suspend();
        return Observe(tree, kind);

        (UIA.IUIAutomationElement Element, string Key, string Kind)? Locate()
        {
            UIA.IUIAutomationCondition Role(string role) =>
                automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_AriaRolePropertyId, role);
            UIA.IUIAutomationCondition Named(string name) =>
                automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_NamePropertyId, name);
            var nativeList = automation.CreateAndCondition(automation.CreatePropertyCondition(
                UIA.UIA_PropertyIds.UIA_ControlTypePropertyId, UIA.UIA_ControlTypeIds.UIA_ListControlTypeId),
                automation.CreateOrCondition(Named("Chat messages"), Named("Conversation messages")));
            var candidates = automation.CreateOrCondition(nativeList,
                automation.CreateOrCondition(Role("log"), Role("feed")));
            var modal = automation.CreateOrCondition(automation.CreateOrCondition(Role("dialog"), Role("alertdialog")),
                automation.CreatePropertyConditionEx(UIA.UIA_PropertyIds.UIA_AriaPropertiesPropertyId,
                    "modal=true", UIA.PropertyConditionFlags.PropertyConditionFlags_MatchSubstring));
            var visible = automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_IsOffscreenPropertyId, false);
            var markers = capture.Read("capture-feed-landmarks", () => source.FindAll(
                UIA.TreeScope.TreeScope_Descendants, automation.CreateAndCondition(visible,
                    automation.CreateOrCondition(candidates, modal))));
            if (markers.Length != 1) return null;
            var item = markers.GetElement(0);
            var role = item.CurrentAriaRole ?? "";
            if (role is "dialog" or "alertdialog" || IsModal(item.CurrentAriaProperties)) return null;
            var kind = role is "log" or "feed" ? role : "messages";
            if (kind == "messages" && (item.CurrentControlType != 50008
                || item.CurrentName is not ("Chat messages" or "Conversation messages"))) return null;
            if (item.GetCurrentPattern(UIA.UIA_PatternIds.UIA_ScrollPatternId)
                    is UIA.IUIAutomationScrollPattern scroll && scroll.CurrentVerticallyScrollable != 0
                && !(scroll.CurrentVerticalScrollPercent >= 99.9)) return null;
            var runtime = item.GetRuntimeId();
            if (runtime is not { Length: > 0 }) return null;
            var walker = automation.RawViewWalker;
            var current = item;
            var documents = 0;
            for (var depth = 0; depth < 32 && current is not null; depth++)
            {
                capture.Check();
                if (automation.CompareElements(current, source) != 0)
                    return (item, string.Join('.', runtime), kind);
                if (current.CurrentIsOffscreen != 0 || current.CurrentIsPassword != 0
                    || Excluded(current.CurrentControlType, current.CurrentAriaRole ?? "", current.CurrentClassName ?? "")
                    || IsModal(current.CurrentAriaProperties)) return null;
                if (current.CurrentControlType == 50030 && ++documents > 1) return null;
                current = walker.GetParentElement(current);
            }
            return null;
        }
    }

    private static bool IsModal(string? properties) =>
        properties?.Contains("modal=true", StringComparison.OrdinalIgnoreCase) == true;

    private static bool Excluded(int type, string role, string classes) =>
        type is 50000 or 50004 or 50021 or 50017
        || role is "status" or "alert" or "complementary" or "banner" or "contentinfo"
            or "dialog" or "alertdialog" or "textbox" or "search" or "searchbox" or "progressbar"
            or "menu" or "menubar" or "tooltip" or "time" or "button" or "heading"
        || WindowTextSnapshotReader.IsInteractiveChromeElement(type)
        || WindowTextSnapshotReader.IsAccessibilityOnlyClass(classes)
        || WindowTextSnapshotReader.IsNavigationRole(role)
        || WindowTextSnapshotReader.IsAuxiliaryClassName(classes)
        || classes.Contains("sidebar", StringComparison.OrdinalIgnoreCase)
        || classes.Contains("notification", StringComparison.OrdinalIgnoreCase);

    private static bool UnsafeNode(CachedCodexTranscriptNode node) =>
        node.Hidden || MonitoringEditabilityPolicy.IsEditable(node)
        || IsModal(node.AriaProperties) || Excluded(node.Type, node.Role, node.ClassName);

    private WindowTextSnapshot Suspend()
    {
        // The provider may temporarily unmount a whole row or even the list.
        // Keep identities only, so returning to the same view stays quiet.
        if (_previous is not null)
            foreach (var block in _previous.Blocks) _hidden.Add(block.Key);
        _previous = null;
        return WindowTextSnapshot.Unavailable;
    }

    internal WindowTextSnapshot Observe(CachedCodexTranscriptNode root, string kind)
    {
        if (kind is not ("log" or "feed" or "messages") || UnsafeNode(root) || root.Key.Length == 0
            || kind != "messages" && root.Role != kind || kind == "messages" && root.Type != 50008)
            return Suspend();

        var view = "generic:" + kind + ":" + root.Key;
        if (_historyView != view)
        {
            _historyView = view;
            _hidden.Clear();
        }
        // Do not evict an arbitrary old key and later announce it as new.
        if (_hidden.Count > MaximumHistoryKeys) return Suspend();
        var blocks = new List<WindowTextBlock>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var revealed = false;
        void TrackVisibility(CachedCodexTranscriptNode node)
        {
            if (node.Hidden)
            {
                _hidden.Add(node.Key);
                return;
            }
            // Only a silent baseline can consume the remembered key. During
            // a redraw the row may disappear again before that baseline.
            if (_previous is null) _hidden.Remove(node.Key);
            else revealed |= _hidden.Contains(node.Key);
            if (UnsafeNode(node) || node.Type == 50030) return;
            foreach (var child in node.Children) TrackVisibility(child);
        }
        var characters = 0;
        foreach (var row in root.Children)
        {
            TrackVisibility(row);
            if (row.Hidden || kind == "feed" && row.Role != "article"
                || kind == "messages" && row.Type != 50007) continue;
            var text = Body(row);
            if (text.Length == 0) continue;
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
        if (_hidden.Count > MaximumHistoryKeys) return Suspend();
        if (previous?.Context?.ViewKey != view) return _previous = snapshot;
        if (revealed) return Suspend();

        // Generic providers have no authoritative message IDs or live-edge marker.
        // Require continuity. History loads, clipping, rewrites and remounts need
        // a fresh silent baseline, even when they reuse the same container.
        var before = previous.Blocks;
        if (blocks.Count < before.Count || before.Count == 0 && blocks.Count > 1) return Suspend();
        for (var i = 0; i < before.Count; i++)
        {
            if (before[i].Key != blocks[i].Key) return Suspend();
            if (before[i].Text == blocks[i].Text) continue;
            if (i != before.Count - 1 || !blocks[i].Text.StartsWith(before[i].Text, StringComparison.Ordinal))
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
