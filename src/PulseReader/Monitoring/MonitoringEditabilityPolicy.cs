namespace PulseReader.Monitoring;

internal static class MonitoringEditabilityPolicy
{
    // Missing metadata cannot establish read-only content. Only the cached
    // properties of the confirmed subtree are needed, never a document range.
    internal static bool IsEditable(CachedCodexTranscriptNode node) =>
        node.Password || node.Type == 50004 || node.Role is "textbox" or "searchbox"
        || node.ValueAvailable is null || node.ValueAvailable == true && node.ValueReadOnly != true
        || node.AriaProperties.Contains("readonly=false", StringComparison.OrdinalIgnoreCase);

    internal static bool? Boolean(object? value) => value switch
    {
        bool boolean => boolean,
        int number when number is 0 or 1 => number != 0,
        _ => null
    };
}
