using UIA = Interop.UIAutomationClient;

namespace PulseReader.Monitoring;

// Discovery collects identifiers and roles only. Fetch text later, exclusively
// under the one confirmed conversation and (for echo suppression) its composer.
internal sealed record ConversationLandmarks(UIA.IUIAutomationElement Body,
    UIA.IUIAutomationElement? Composer, UIA.IUIAutomationElement? Document, bool Phoenix = false)
{
    internal static ConversationLandmarks? Find(UIA.IUIAutomation automation, UIA.IUIAutomationElement source,
        bool discord, MonitoringCaptureContext capture)
    {
        UIA.IUIAutomationCondition Id(string value) =>
            automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_AutomationIdPropertyId, value);
        UIA.IUIAutomationCondition Role(string value) =>
            automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_AriaRolePropertyId, value);
        UIA.IUIAutomationCondition Contains(int property, string text) => automation.CreatePropertyConditionEx(
            property, text, UIA.PropertyConditionFlags.PropertyConditionFlags_MatchSubstring);
        const int classes = UIA.UIA_PropertyIds.UIA_ClassNamePropertyId;
        const int properties = UIA.UIA_PropertyIds.UIA_AriaPropertiesPropertyId;
        var phoenix = discord && capture.Read("capture-discord-framework", () => source.CurrentFrameworkId) == "AccessKit";
        var markers = phoenix
            ? automation.CreateOrCondition(Role("document"), Id("chat-composer"))
            : discord
            ? automation.CreateOrCondition(Contains(classes, "scrollerInner"),
                automation.CreateOrCondition(Contains(classes, "slateTextArea"), Id("RootWebArea")))
            : Id("chat-terminal-scroll-container");
        var blocking = automation.CreateOrCondition(automation.CreateOrCondition(Role("dialog"), Role("alertdialog")),
            Contains(properties, "modal=true"));
        var visible = automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_IsOffscreenPropertyId, false);
        var request = automation.CreateCacheRequest();
        request.TreeScope = UIA.TreeScope.TreeScope_Element;
        request.TreeFilter = automation.RawViewCondition;
        foreach (var property in new[] { classes, properties, UIA.UIA_PropertyIds.UIA_ControlTypePropertyId,
            UIA.UIA_PropertyIds.UIA_AutomationIdPropertyId, UIA.UIA_PropertyIds.UIA_AriaRolePropertyId })
            request.AddProperty(property);
        var elements = capture.Read("capture-conversation-landmarks", () => source.FindAllBuildCache(
            UIA.TreeScope.TreeScope_Descendants, automation.CreateAndCondition(visible,
                automation.CreateOrCondition(markers, blocking)), request));
        if (elements.Length is 0 or > 128) return null;
        UIA.IUIAutomationElement? body = null, composer = null, document = null;
        for (var i = 0; i < elements.Length; i++)
        {
            capture.Check();
            var item = elements.GetElement(i);
            var role = item.CachedAriaRole;
            if (role is "dialog" or "alertdialog"
                || (item.CachedAriaProperties ?? "").Contains("modal=true", StringComparison.OrdinalIgnoreCase)) return null;
            var tokens = (item.CachedClassName ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool Has(string name) => tokens.Any(t => t == name || t.StartsWith(name + "_", StringComparison.Ordinal));
            if (discord && item.CachedControlType == 50004 && role == "textbox"
                && (phoenix ? item.CachedAutomationId == "chat-composer" : Has("slateTextArea")))
            {
                if (composer is not null) return null;
                composer = item;
            }
            else if (discord && item.CachedControlType == 50030 && (phoenix || item.CachedAutomationId == "RootWebArea"))
            {
                if (document is not null) return null;
                document = item;
            }
            else if (discord ? item.CachedControlType == 50008 && Has("scrollerInner")
                : item.CachedAutomationId == "chat-terminal-scroll-container")
            {
                if (body is not null) return null;
                body = item;
            }
        }
        if (!phoenix) return body is null ? null : new(body, composer, document);

        // Phoenix has separate channel, message and member lists. Only the
        // central document can own the timeline, irrespective of UI language.
        if (document is null) return null;
        var walker = automation.RawViewWalker;
        var main = capture.Read("capture-discord-main", () => walker.GetParentElement(document));
        if (main is null || capture.Read("capture-discord-main-role", () => main.CurrentAriaRole) != "main") return null;
        if (composer is not null)
        {
            var parent = capture.Read("capture-discord-editor-parent", () => walker.GetParentElement(composer));
            if (parent is null || automation.CompareElements(main, parent) == 0) return null;
        }

        // Look only through the document's layout wrapper. A formatted post
        // can itself contain lists, which must never compete with the feed.
        var list = OnlyVisibleChild(document);
        if (list?.CachedControlType == 50026 && list.CachedAriaRole == "group") list = OnlyVisibleChild(list);
        return list?.CachedControlType == 50008 && list.CachedAriaRole == "list"
            ? new(list, composer, null, Phoenix: true) : null;

        UIA.IUIAutomationElement? OnlyVisibleChild(UIA.IUIAutomationElement parent)
        {
            var children = capture.Read("capture-discord-list-child", () => parent.FindAllBuildCache(
                UIA.TreeScope.TreeScope_Children, visible, request));
            return children.Length == 1 ? children.GetElement(0) : null;
        }
    }
}
