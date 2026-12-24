using System.Diagnostics;
using UIA = Interop.UIAutomationClient;

namespace PulseReader.Monitoring;

// Bind recognition to a single latch. A temporarily missing landmark in a known
// application must never give the generic reader permission to widen capture.
internal sealed class MonitoringCaptureRouter(
    CodexConversationAdapter? codex = null, LmStudioConversationAdapter? lmStudio = null,
    DiscordConversationAdapter? discord = null, T3ConversationAdapter? t3 = null)
{
    private readonly CodexConversationAdapter _codex = codex ?? new();
    private readonly LmStudioConversationAdapter _lmStudio = lmStudio ?? new();
    private readonly DiscordConversationAdapter _discord = discord ?? new();
    private readonly T3ConversationAdapter _t3 = t3 ?? new();
    private readonly GenericFeedAdapter _generic = new();
    private int? _processId;
    private string? _process;

    internal bool ProbeEditor => _discord.IsRecognized || _generic.HasFeed;

    internal WindowTextSnapshot Read(UIA.IUIAutomation automation, UIA.IUIAutomationElement source,
        WindowTextFingerprinter fingerprints, bool diagnostics, MonitoringCaptureContext capture)
    {
        var id = capture.Read("capture-process", () => source.CurrentProcessId);
        _processId ??= id;
        if (id != _processId || id <= 0) return WindowTextSnapshot.Unavailable;
        if (_process is null)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                _process = process.ProcessName.ToLowerInvariant();
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException
                or System.ComponentModel.Win32Exception) { return WindowTextSnapshot.Unavailable; }
        }

        switch (_process)
        {
            case "discord":
                return capture.Read("capture-discord-detection", () => _discord.TryRead(automation, source, fingerprints, capture))
                    ?? WindowTextSnapshot.Unavailable;
            case "lm studio":
                return capture.Read("capture-lmstudio-detection", () => _lmStudio.TryRead(automation, source, fingerprints, capture))
                    ?? WindowTextSnapshot.Unavailable;
            case "t3 code":
            case "t3 code (beta)":
                return WindowTextSnapshotReader.ReadScopedT3Snapshot(automation, source, fingerprints, _t3, capture)
                    ?? WindowTextSnapshot.Unavailable;
        }

        var transcript = WindowTextSnapshotReader.ReadScopedCodexSnapshot(
            automation, source, fingerprints, diagnostics, _codex, capture, includeDot: _process is "codex" or "chatgpt");
        if (transcript is not null) return transcript;
        if (!CanUseGeneric(_process, _codex.IsRecognized)) return WindowTextSnapshot.Unavailable;
        return _generic.Read(automation, source, capture);
    }

    internal static bool CanUseGeneric(string process, bool recognized) =>
        !recognized && process is not ("codex" or "chatgpt" or "discord" or "lm studio" or "t3 code" or "t3 code (beta)");
}
