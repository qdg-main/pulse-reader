using UIA = Interop.UIAutomationClient;

namespace PulseReader.Monitoring;

// Discovery collects identifiers and roles only. Fetch text later, exclusively
// under the one confirmed conversation and (for echo suppression) its composer.
internal sealed record ConversationLandmarks(UIA.IUIAutomationElement Body,
    UIA.IUIAutomationElement? Composer, UIA.IUIAutomationElement? Document)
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
        var markers = discord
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
            if (discord && item.CachedControlType == 50004 && role == "textbox" && Has("slateTextArea"))
            {
                if (composer is not null) return null;
                composer = item;
            }
            else if (discord && item.CachedControlType == 50030 && item.CachedAutomationId == "RootWebArea")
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
        return body is null ? null : new(body, composer, document);
    }
}
