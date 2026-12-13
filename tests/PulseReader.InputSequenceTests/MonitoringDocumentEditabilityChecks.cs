using PulseReader.Monitoring;

internal static class MonitoringDocumentEditabilityChecks
{
    internal static void Run()
    {
        var text = new CachedCodexTranscriptNode("row", 50020, "Read only.", "", "", []);
        if (MonitoringEditabilityPolicy.IsEditable(text)
            || MonitoringEditabilityPolicy.IsEditable(text with { ValueAvailable = true, ValueReadOnly = true }))
            throw new InvalidOperationException("Known read-only elements were rejected.");
        foreach (var unsafeNode in new[]
        {
            text with { Password = true }, text with { Type = 50004 }, text with { Role = "textbox" },
            text with { Role = "searchbox" }, text with { AriaProperties = "readonly=false" },
            text with { ValueAvailable = null }, text with { ValueAvailable = true, ValueReadOnly = null },
            text with { ValueAvailable = true, ValueReadOnly = false }
        })
        {
            var feed = new GenericFeedAdapter().Observe(new("chat", 50026, "", "", "log", [unsafeNode]), "log");
            if (!MonitoringEditabilityPolicy.IsEditable(unsafeNode) || feed.Blocks.Count != 0)
                throw new InvalidOperationException("Uncertain or editable metadata escaped into the feed.");
        }
        if (MonitoringEditabilityPolicy.Boolean(new object()) is not null
            || MonitoringEditabilityPolicy.Boolean(1) != true || MonitoringEditabilityPolicy.Boolean(0) != false
            || MonitoringEditabilityPolicy.Boolean(false) != false || MonitoringEditabilityPolicy.Boolean(true) != true)
            throw new InvalidOperationException("Unsupported UIA property values were interpreted as safe.");
        Console.WriteLine("PASS: cached metadata excludes editors, passwords and uncertain controls without range reads.");
    }
}
