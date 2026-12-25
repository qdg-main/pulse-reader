using System.Runtime.InteropServices;
using System.Globalization;
using System.Text.RegularExpressions;
using UIA = Interop.UIAutomationClient;

namespace PulseReader.Monitoring;

internal static partial class WindowTextSnapshotReader
{
    private const int MaximumEditableAncestorDepth = 32;
    private static readonly string[][] NonverbalEdgeLabels =
    [
        ["response", "complete"],
        ["context", "automatically", "compacted"],
        ["compacting", "context"],
        ["compacting", "the", "context"],
        ["compacted", "context"],
        ["compacted", "the", "context"],
        ["compressing", "context"],
        ["compressing", "the", "context"],
        ["compressed", "context"],
        ["compressed", "the", "context"]
    ];

    internal static string RemoveNonverbalEdgeLabels(string text)
    {
        var result = text.Trim();
        var completedResponse = HasNonverbalEdgeLabel(
            result,
            NonverbalEdgeLabels[0]);
        var changed = true;
        while (result.Length > 0 && changed)
        {
            changed = false;
            var words = Regex.Matches(
                result,
                @"[\p{L}\p{Nd}]+",
                RegexOptions.CultureInvariant);
            foreach (var label in NonverbalEdgeLabels)
            {
                if (WordsMatch(words, 0, label))
                {
                    result = words.Count == label.Length
                        ? string.Empty
                        : result[words[label.Length].Index..].Trim();
                    changed = true;
                    break;
                }

                var trailingStart = words.Count - label.Length;
                if (trailingStart >= 0 && WordsMatch(words, trailingStart, label))
                {
                    result = Regex.Replace(
                            result[..words[trailingStart].Index],
                            @"[\s\p{Cf}\p{Pd}:;,|]+$",
                            string.Empty,
                            RegexOptions.CultureInvariant)
                        .Trim();
                    changed = true;
                    break;
                }
            }
        }

        return completedResponse
            ? RemoveRepeatedLeadingPartialLines(result)
            : result;
    }

    private static string RemoveRepeatedLeadingPartialLines(string text)
    {
        var newline = text.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : "\n";
        var lines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .ToList();
        while (TryFindLeadingContentLines(lines, out var first, out var second))
        {
            var partial = lines[first].Trim();
            var completed = lines[second].Trim();
            if (partial.Length >= completed.Length
                || !completed.StartsWith(partial, StringComparison.OrdinalIgnoreCase)
                || char.IsLetterOrDigit(completed[partial.Length]))
            {
                break;
            }

            lines.RemoveRange(0, second);
        }

        return string.Join(newline, lines);
    }

    private static bool TryFindLeadingContentLines(
        IReadOnlyList<string> lines,
        out int first,
        out int second)
    {
        first = -1;
        second = -1;
        for (var index = 0; index < lines.Count; index++)
        {
            if (string.IsNullOrWhiteSpace(lines[index]))
            {
                continue;
            }

            if (first < 0)
            {
                first = index;
            }
            else
            {
                second = index;
                return true;
            }
        }

        return false;
    }

    private static bool WordsMatch(
        MatchCollection words,
        int start,
        IReadOnlyList<string> expected)
    {
        if (start < 0 || start + expected.Count > words.Count)
        {
            return false;
        }

        for (var index = 0; index < expected.Count; index++)
        {
            if (!words[start + index].Value.Equals(
                    expected[index],
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasNonverbalEdgeLabel(
        string text,
        IReadOnlyList<string> label)
    {
        var words = Regex.Matches(
            text,
            @"[\p{L}\p{Nd}]+",
            RegexOptions.CultureInvariant);
        return WordsMatch(words, 0, label)
               || WordsMatch(words, words.Count - label.Count, label);
    }

    public static WindowTextSnapshot Read(
        UIA.IUIAutomation automation,
        UIA.IUIAutomationElement sourceElement,
        WindowTextFingerprinter fingerprinter,
        bool includeDiagnostics = false,
        CodexConversationAdapter? codexConversation = null,
        LmStudioConversationAdapter? lmStudioConversation = null,
        DiscordConversationAdapter? discordConversation = null,
        MonitoringCaptureContext? capture = null,
        T3ConversationAdapter? t3Conversation = null)
    {
        return new MonitoringCaptureRouter(codexConversation, lmStudioConversation, discordConversation, t3Conversation)
            .Read(automation, sourceElement, fingerprinter, includeDiagnostics, capture ?? new MonitoringCaptureContext());
    }

    internal static WindowTextSnapshot? ReadScopedCodexSnapshot(UIA.IUIAutomation automation,
        UIA.IUIAutomationElement source, WindowTextFingerprinter fingerprinter,
        bool includeDiagnostics, CodexConversationAdapter adapter, MonitoringCaptureContext capture,
        bool includeDot = false)
    {
        var classes = automation.CreateOrCondition(
            automation.CreateOrCondition(
                automation.CreatePropertyConditionEx(UIA.UIA_PropertyIds.UIA_ClassNamePropertyId,
                    CodexConversationView.LegacyTranscriptPrefix, UIA.PropertyConditionFlags.PropertyConditionFlags_MatchSubstring),
                automation.CreatePropertyConditionEx(UIA.UIA_PropertyIds.UIA_ClassNamePropertyId,
                    CodexConversationView.TranscriptPrefix, UIA.PropertyConditionFlags.PropertyConditionFlags_MatchSubstring)),
            automation.CreatePropertyConditionEx(UIA.UIA_PropertyIds.UIA_ClassNamePropertyId,
                "thread-scroll-container", UIA.PropertyConditionFlags.PropertyConditionFlags_MatchSubstring));
        if (includeDot)
            classes = automation.CreateOrCondition(classes, automation.CreatePropertyConditionEx(
                UIA.UIA_PropertyIds.UIA_ClassNamePropertyId, "messages-scroll",
                UIA.PropertyConditionFlags.PropertyConditionFlags_MatchSubstring));
        var overlays = automation.CreateOrCondition(
            automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_AriaRolePropertyId, "dialog"),
            automation.CreatePropertyConditionEx(UIA.UIA_PropertyIds.UIA_AriaPropertiesPropertyId,
                "modal=true", UIA.PropertyConditionFlags.PropertyConditionFlags_MatchSubstring));
        var visible = automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_IsOffscreenPropertyId, false);
        var request = automation.CreateCacheRequest();
        request.TreeScope = UIA.TreeScope.TreeScope_Element;
        request.TreeFilter = automation.RawViewCondition;
        foreach (var property in new[] { UIA.UIA_PropertyIds.UIA_ClassNamePropertyId,
            UIA.UIA_PropertyIds.UIA_AriaRolePropertyId, UIA.UIA_PropertyIds.UIA_AriaPropertiesPropertyId,
            UIA.UIA_PropertyIds.UIA_IsOffscreenPropertyId }) request.AddProperty(property);
        if (includeDot)
        {
            request.AddProperty(UIA.UIA_PropertyIds.UIA_ScrollVerticallyScrollablePropertyId);
            request.AddProperty(UIA.UIA_PropertyIds.UIA_ScrollVerticalScrollPercentPropertyId);
        }
        // Discover only structural landmarks. In particular, do not read Name,
        // TextPattern, or editor values anywhere in a browser/sidebar panel.
        var elements = capture.Read("capture-codex-landmarks", () => source.FindAllBuildCache(
            UIA.TreeScope.TreeScope_Descendants, automation.CreateAndCondition(visible,
                automation.CreateOrCondition(classes, overlays)), request));
        var landmarks = new List<CodexCaptureLandmark<UIA.IUIAutomationElement>>();
        for (var index = 0; index < elements.Length; index++)
        {
            capture.Check();
            var element = elements.GetElement(index);
            // Match ancestor-cache identity even if this provider has no runtime ID.
            landmarks.Add(new(element, CreateKey(element, 0), element.CachedClassName ?? "",
                element.CachedAriaRole ?? "", element.CachedAriaProperties ?? "", element.CachedIsOffscreen == 0));
        }
        return CodexCaptureScope.Read(landmarks, adapter, (transcript, key) =>
        {
            if (includeDot && CodexDotTranscript.IsRoot(transcript.CachedClassName ?? ""))
            {
                var scrollable = MonitoringEditabilityPolicy.Boolean(transcript.GetCachedPropertyValue(
                    UIA.UIA_PropertyIds.UIA_ScrollVerticallyScrollablePropertyId));
                var position = transcript.GetCachedPropertyValue(
                    UIA.UIA_PropertyIds.UIA_ScrollVerticalScrollPercentPropertyId);
                if (!CodexDotTranscript.AtLiveEdge(scrollable, position))
                    return adapter.Dot.Reset();
                capture.Stage("capture-codex-dot");
                return adapter.Dot.Read(CacheCodexTranscript(automation, transcript, key, capture), key);
            }
            capture.Stage(CodexConversationView.IsTranscript(transcript.CachedClassName ?? "")
                ? "capture-codex-selected-transcript" : "capture-codex-selected-scroll");
            var tree = CacheCodexTranscript(automation, transcript, key, capture);
            adapter.IsResponseActive = capture.Read("capture-response-activity",
                () => ReadCodexResponseActivity(automation, source, capture));
            return ReadCachedCodexFrame(tree, key, fingerprinter, adapter, includeDiagnostics, capture);
        });
    }

    public static IReadOnlyList<WindowTextFingerprint>? TryReadFocusedEditableFingerprints(
        UIA.IUIAutomation automation,
        UIA.IUIAutomationElement sourceElement,
        WindowTextFingerprinter fingerprinter,
        bool discordComposerOnly = false,
        MonitoringCaptureContext? capture = null)
    {
        capture ??= new MonitoringCaptureContext();
        try
        {
            capture.Check();
            var focused = automation.GetFocusedElement();
            if (focused is null)
            {
                return null;
            }

            UIA.IUIAutomationElement? editable = null;
            var current = focused;
            var withinSource = false;
            for (var depth = 0;
                 depth < MaximumEditableAncestorDepth && current is not null;
                 depth++)
            {
                capture.Check();
                // Probe only an explicit editor. Do not inspect document ranges
                // or read unrelated inputs while walking to the source window.
                if (current.CurrentIsPassword != 0) return null;
                if (editable is null && (current.CurrentControlType == UIA.UIA_ControlTypeIds.UIA_EditControlTypeId
                    || current.CurrentAriaRole is "textbox" or "searchbox"))
                {
                    editable = current;
                }

                if (automation.CompareElements(current, sourceElement) != 0)
                {
                    withinSource = true;
                    break;
                }

                current = automation.RawViewWalker.GetParentElement(current);
            }

            if (withinSource && editable is not null && editable.CurrentIsPassword == 0)
            {
                var phoenix = discordComposerOnly && editable.CurrentFrameworkId == "AccessKit";
                if (discordComposerOnly && !phoenix && !(editable.CurrentClassName ?? "").Split(' ')
                    .Any(c => c.StartsWith("slateTextArea_", StringComparison.Ordinal))) return null;
                var focusedText = phoenix ? DiscordConversationAdapter.ReadPhoenixDraft(editable, capture)
                    : TryReadEditableText(automation, editable);
                if (focusedText?.Length >= 16384) return null;
                if (discordComposerOnly)
                {
                    if (focusedText is null) return null;
                    var draft = fingerprinter.Create(focusedText);
                    return draft.WordCount > 0 ? [draft] : [];
                }
                if (!string.IsNullOrWhiteSpace(focusedText))
                {
                    return [fingerprinter.Create(focusedText)];
                }
            }

            // Never enumerate unrelated editors elsewhere in the window.
            return null;
        }
        catch (Exception exception) when (IsElementException(exception))
        {
            return null;
        }
    }

    private static string? TryReadEditableText(
        UIA.IUIAutomation automation,
        UIA.IUIAutomationElement editable)
    {
        if (editable.GetCurrentPattern(UIA.UIA_PatternIds.UIA_ValuePatternId)
            is UIA.IUIAutomationValuePattern valuePattern
            && !string.IsNullOrWhiteSpace(valuePattern.CurrentValue))
        {
            return valuePattern.CurrentValue.Trim();
        }

        if (editable.GetCurrentPattern(UIA.UIA_PatternIds.UIA_TextPatternId)
            is UIA.IUIAutomationTextPattern textPattern)
        {
            var text = textPattern.DocumentRange.GetText(16384)?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        var condition = automation.CreatePropertyCondition(
            UIA.UIA_PropertyIds.UIA_ControlTypePropertyId,
            UIA.UIA_ControlTypeIds.UIA_TextControlTypeId);
        var descendants = editable.FindAll(UIA.TreeScope.TreeScope_Descendants, condition);
        if (descendants is null || descendants.Length > 512)
        {
            return null;
        }

        var parts = new List<string>();
        for (var index = 0; index < descendants.Length; index++)
        {
            var text = descendants.GetElement(index)?.CurrentName?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                parts.Add(text);
            }
        }

        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    private static ElementContext CreateElementContext(IReadOnlyList<InspectedElement> path,
        bool smallBounds, bool includeDiagnostics, MonitoringCaptureContext capture)
    {
        List<WindowTextDiagnosticAncestor>? ancestorList = includeDiagnostics ? [] : null;
        var ancestorKeys = new List<string>();
        var editable = false;
        var isStatus = false;
        var interactiveChrome = false;
        var accessibilityOnly = false;
        var auxiliaryChrome = false;
        var containerKey = string.Empty;
        var groupKey = string.Empty;
        var editableContainerKey = string.Empty;
        var responseContainerClass = string.Empty;
        var withinCodexThread = false;
        var withinUserMessage = false;
        var userMessageKey = string.Empty;
        var withinWorkingColumn = false;
        var paragraphKey = string.Empty;
        for (var depth = 0; depth < path.Count; depth++)
        {
            capture.Check();
            var inspected = path[depth];
            ancestorKeys.Add(inspected.Key);
            ancestorList?.Add(inspected.Diagnostic);
            var currentClass = inspected.Diagnostic.ClassName;
            if (paragraphKey.Length == 0 && (inspected.Diagnostic.AriaRole == "paragraph"
                || currentClass.Split(' ').Any(token => token.StartsWith("_Paragraph_", StringComparison.Ordinal)
                    || token.StartsWith("Paragraph-", StringComparison.Ordinal))))
                paragraphKey = inspected.Key;
            if (depth == 1) containerKey = inspected.Key;
            if (depth == 2) groupKey = inspected.Key;
            if (depth == 2) responseContainerClass = currentClass;
            withinCodexThread |= CodexConversationView.IsContainer(currentClass);
            withinUserMessage |= ContainsCssClassToken(currentClass, "bg-user-message");
            if (userMessageKey.Length == 0 && ContainsCssClassToken(currentClass, "bg-user-message"))
                userMessageKey = inspected.Key;
            withinWorkingColumn |= ContainsCssClassToken(currentClass, "group")
                && ContainsCssClassToken(currentClass, "flex-col")
                && ContainsCssClassToken(currentClass, "min-w-0");
            isStatus |= inspected.IsStatus;
            interactiveChrome |= inspected.Interactive;
            accessibilityOnly |= inspected.AccessibilityOnly;
            if (depth == 0)
            {
                accessibilityOnly |= smallBounds;
            }
            auxiliaryChrome |= inspected.Auxiliary;
            if (inspected.Editable)
            {
                editable = true;
                if (string.IsNullOrEmpty(editableContainerKey))
                {
                    editableContainerKey = inspected.Key;
                }
            }

            if (inspected.IsSource)
            {
                break;
            }
        }

        return new ElementContext(
            editable,
            isStatus,
            interactiveChrome,
            accessibilityOnly,
            auxiliaryChrome,
            containerKey,
            groupKey,
            editableContainerKey,
            IsFinalResponseContext(responseContainerClass, withinCodexThread),
            withinCodexThread,
            withinUserMessage,
            userMessageKey,
            withinWorkingColumn,
            paragraphKey,
            ancestorKeys,
            ancestorList);
    }

    // In the observed Codex accessibility tree, working updates are nested in
    // a flex-column wrapper. Only the final summary belongs directly to the
    // top-level response container. Unknown layouts retain ordinary playback.
    internal static bool IsFinalResponseContext(string containerClass, bool withinCodexThread) =>
        withinCodexThread
        && ContainsCssClassToken(containerClass, "relative")
        && ContainsCssClassToken(containerClass, "shrink-0")
        && !ContainsCssClassToken(containerClass, "flex-col");

    private static bool IsStatusElement(int type, string role) =>
        type == 50017 || string.Equals(role, "status", StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldIncludeObservedText(
        string text,
        bool editable,
        bool interactiveChrome,
        bool accessibilityOnly,
        bool auxiliaryChrome,
        bool withinCodexThread = false,
        string ariaRole = "",
        bool withinParagraph = false) =>
        !editable
        && !interactiveChrome
        && !accessibilityOnly
        && !auxiliaryChrome
        // Codex exposes its changing progress metadata as a standalone
        // description. Including it in the working aggregate makes the entire
        // response look volatile. Descriptions within real paragraphs, and
        // descriptions in other applications, remain eligible.
        && !(withinCodexThread && !withinParagraph
             && ariaRole.Equals("description", StringComparison.OrdinalIgnoreCase))
        && !IsStandaloneTimestamp(text)
        && !IsElapsedProgressLabel(text)
        && !IsNonverbalProgressLabel(text);

    internal static bool IsStandaloneTimestamp(string text) =>
        DateTime.TryParseExact(
            text.Trim(),
            ["H:mm", "HH:mm", "h:mm tt", "hh:mm tt"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces,
            out _);

    internal static bool IsElapsedProgressLabel(string text) =>
        Regex.IsMatch(
            text.Trim(),
            @"^(?:thinking|thought|worked)\s+for\s+\d+(?:\.\d+)?\s*(?:ms|s|m|h|milliseconds?|seconds?|minutes?|hours?)(?:\s+\d+(?:\.\d+)?\s*(?:ms|s|m|h|milliseconds?|seconds?|minutes?|hours?))*[.!]?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsNonverbalProgressLabel(string text) =>
        !string.IsNullOrWhiteSpace(text)
        && RemoveNonverbalEdgeLabels(text).Length == 0;

    internal static bool IsInteractiveChromeElement(int type) =>
        type is
            UIA.UIA_ControlTypeIds.UIA_ButtonControlTypeId
            or UIA.UIA_ControlTypeIds.UIA_CheckBoxControlTypeId
            or UIA.UIA_ControlTypeIds.UIA_ComboBoxControlTypeId
            or UIA.UIA_ControlTypeIds.UIA_MenuItemControlTypeId
            or UIA.UIA_ControlTypeIds.UIA_RadioButtonControlTypeId
            or UIA.UIA_ControlTypeIds.UIA_SliderControlTypeId
            or UIA.UIA_ControlTypeIds.UIA_SpinnerControlTypeId
            or UIA.UIA_ControlTypeIds.UIA_SplitButtonControlTypeId
            or UIA.UIA_ControlTypeIds.UIA_TabItemControlTypeId;

    private static bool IsAuxiliaryChromeElement(int type, string className, string role)
    {
        return IsAuxiliaryClassName(className)
               || IsNavigationRole(role)
               || type is UIA.UIA_ControlTypeIds.UIA_ToolBarControlTypeId
                   or UIA.UIA_ControlTypeIds.UIA_MenuBarControlTypeId
               || string.Equals(
                   role,
                   "progressbar",
                   StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAuxiliaryClassName(string className) =>
        className.Contains("shimmer", StringComparison.OrdinalIgnoreCase)
        || className.Contains("skeleton", StringComparison.OrdinalIgnoreCase)
        || className.Contains("spinner", StringComparison.OrdinalIgnoreCase)
        || className.Contains("activity-header", StringComparison.OrdinalIgnoreCase)
        || className.Contains("turn-diff", StringComparison.OrdinalIgnoreCase)
        || className.Contains("tool-call", StringComparison.OrdinalIgnoreCase)
        || className.Contains("tool-output", StringComparison.OrdinalIgnoreCase)
        || className.Contains("user-message", StringComparison.OrdinalIgnoreCase)
        || className.Contains("outgoing-message", StringComparison.OrdinalIgnoreCase)
        || className.Contains("message-out", StringComparison.OrdinalIgnoreCase)
        || className.Contains("message-sent", StringComparison.OrdinalIgnoreCase);

    internal static bool IsNavigationRole(string role) =>
        role.Equals("navigation", StringComparison.OrdinalIgnoreCase)
        || role.Equals("toolbar", StringComparison.OrdinalIgnoreCase)
        || role.Equals("menubar", StringComparison.OrdinalIgnoreCase)
        || role.Equals("tablist", StringComparison.OrdinalIgnoreCase);

    private static bool? ReadCodexResponseActivity(UIA.IUIAutomation automation, UIA.IUIAutomationElement source,
        MonitoringCaptureContext capture)
    {
        var buttons = source.FindAll(UIA.TreeScope.TreeScope_Descendants,
            automation.CreateAndCondition(
                automation.CreateAndCondition(
                    automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_ControlTypePropertyId, UIA.UIA_ControlTypeIds.UIA_ButtonControlTypeId),
                    automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_IsOffscreenPropertyId, false)),
                automation.CreatePropertyConditionEx(UIA.UIA_PropertyIds.UIA_ClassNamePropertyId,
                    "size-token-button-composer", UIA.PropertyConditionFlags.PropertyConditionFlags_MatchSubstring)));
        bool? active = null;
        for (var index = 0; index < buttons.Length; index++)
        {
            capture.Check();
            try
            {
                var button = buttons.GetElement(index);
                var classes = button.CurrentClassName ?? "";
                if (!ContainsCssClassToken(classes, "size-token-button-composer")) continue;
                var name = button.CurrentName;
                var primary = ContainsCssClassToken(classes, "bg-composer-primary");
                if (name == "Stop" && (primary || ContainsCssClassToken(classes, "bg-neutral-solid"))) return true;
                if (primary && name is "Start voice chat" or "Send" or "Send message" or "Submit") active = false;
            }
            catch (Exception exception) when (IsElementException(exception)) { }
        }
        return active;
    }

    internal static bool IsAccessibilityOnlyClass(string className) =>
        ContainsCssClassToken(className, "sr-only")
            || ContainsCssClassToken(className, "visually-hidden")
            || ContainsCssClassToken(className, "screen-reader-only");

    internal static bool ContainsCssClassToken(string className, string token) =>
        className.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains(token, StringComparer.OrdinalIgnoreCase);

    private sealed record ElementContext(
        bool Editable,
        bool IsStatus,
        bool InteractiveChrome,
        bool AccessibilityOnly,
        bool AuxiliaryChrome,
        string ContainerKey,
        string GroupKey,
        string EditableContainerKey,
        bool IsFinalResponseContext,
        bool WithinCodexThread,
        bool WithinUserMessage,
        string UserMessageKey,
        bool WithinWorkingColumn,
        string ParagraphKey,
        IReadOnlyList<string> AncestorKeys,
        IReadOnlyList<WindowTextDiagnosticAncestor>? Ancestors);

    private sealed record InspectedElement(string Key, WindowTextDiagnosticAncestor Diagnostic,
        bool IsStatus, bool Interactive, bool AccessibilityOnly, bool Auxiliary, bool Editable,
        bool IsSource);

    private static string CreateKey(UIA.IUIAutomationElement element, int fallbackIndex)
    {
        try
        {
            var runtimeId = element.GetRuntimeId();
            if (runtimeId is { Length: > 0 })
            {
                return string.Join('.', runtimeId);
            }
        }
        catch (Exception exception) when (IsElementException(exception))
        {
        }

        var bounds = element.CurrentBoundingRectangle;
        return string.Join(
            ':',
            element.CurrentControlType,
            element.CurrentAutomationId,
            bounds.left,
            bounds.top,
            bounds.right,
            bounds.bottom,
            fallbackIndex);
    }

    private static bool IsElementException(Exception exception) =>
        exception is ArgumentException
            or ExternalException
            or InvalidOperationException
            or NotSupportedException;
}
