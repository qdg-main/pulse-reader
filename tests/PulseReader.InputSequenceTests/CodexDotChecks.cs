using PulseReader.Monitoring;
using Node = PulseReader.Monitoring.CachedCodexTranscriptNode;

internal static class CodexDotChecks
{
    private const string RootClass = "messages-scroll peer/transcript outline-none";
    private const string ListClass = "message-list left-[calc(var(--orbit-messages-content-x,0)*1px)]";

    internal static void Run()
    {
        if (!CodexDotTranscript.AtLiveEdge(true, 100d) || !CodexDotTranscript.AtLiveEdge(false, null)
            || CodexDotTranscript.AtLiveEdge(true, 95d) || CodexDotTranscript.AtLiveEdge(null, 100d)
            || CodexDotTranscript.AtLiveEdge(true, null))
            throw new InvalidOperationException("Dot requires a known live edge.");
        var adapter = new CodexConversationAdapter();
        var dot = new CodexCaptureLandmark<string>("dot", "d", RootClass, "group", "", true);
        foreach (var extra in new[] { dot with { Key = "another" }, dot with { ClassName = "thread-scroll-container" },
                     dot with { ClassName = "transcriptContent-test" }, dot with { ClassName = "", Role = "dialog" } })
            if (CodexCaptureScope.Read([dot, extra], adapter, (_, _) => throw new InvalidOperationException(
                "Read ambiguous Dot view."))?.Context?.ViewKey != "")
                throw new InvalidOperationException("Ambiguous Dot view remained active.");

        var reader = adapter.Dot;
        WindowTextSnapshot Read(params Node[] rows) => reader.Read(
            Group(RootClass, Group(ListClass, rows)) with { Key = "d" }, "d");
        var old = Row("old", "Prior reply.");
        var self = Row("self", "Do not speak my own text.", self: true);
        var next = Row("next", "The blue sail is ready.");
        using var session = new WindowTextMonitoringSession(new IntPtr(1));
        var spoken = new List<string>();
        session.TextAvailable += (_, e) => spoken.Add(e.Text);
        var now = DateTimeOffset.UtcNow;
        var last = DateTimeOffset.MinValue;
        void Feed(params Node[] rows)
        {
            var snapshot = Read(rows);
            now += TimeSpan.FromSeconds(2);
            session.ProcessSnapshot(snapshot, now, ref last);
            session.ProcessSettled(now.AddSeconds(1), ref last);
        }

        var baseline = Read(old);
        if (baseline.Blocks.Single().Text != "Prior reply.") throw new InvalidOperationException("Incorrect Dot baseline.");
        session.EstablishBaseline(baseline, now);
        Feed(old, self);
        Feed(old, self, next with { Children = [] });
        Feed(old, self, Row("next", "The blue sail is ready.", actions: false));
        Feed(old, self, next);
        Feed(self, next);
        Feed(self, Row("next", "An edit of existing text."));
        Feed(next, Row("card", "Unconfirmed preview.", actions: false));
        Feed(next, Row("card", "Unconfirmed preview.", actions: false), Row("hidden", "Hidden.") with { Hidden = true });
        Feed(Row("hidden", "Hidden."), Row("final", "A second reply arrived."));
        Feed(Row("final", "A second reply arrived."));
        if (!spoken.SequenceEqual(["The blue sail is ready.", "A second reply arrived."]))
            throw new InvalidOperationException("Unexpected Dot publications: " + string.Join(" | ", spoken));
        if (Read(old).Context?.ViewKey != "" || Read(Group("message-row")).Blocks.Count != 0)
            throw new InvalidOperationException("A remounted or unrecognised row became speech.");
        foreach (var row in new[] { self, next with { Password = true }, next with { ValueAvailable = true, ValueReadOnly = false },
                     next with { Key = "d:cached:0" }, Row("u", "Unknown.", actions: false) })
        {
            reader.Reset();
            if (Read(row).Blocks.Count != 0) throw new InvalidOperationException("Non-reply Dot content was captured.");
        }
        Console.WriteLine("PASS: Dot incoming messages, delayed bubbles, self, controls, edits, remounts and ambiguous views.");
    }

    private static Node Row(string id, string text, bool self = false, bool actions = true)
    {
        var paragraph = Group("Paragraph-fixture", new Node("leaf", 50020, text, "", "description", []),
            new Node("button", 50000, "", "", "button", [new("bad", 50020, "Control", "", "description", [])]));
        var body = Group("message-body", Group("message-surface message-bubble-surface", Group("message-bubble", paragraph)),
            Group(actions ? "message-inline-actions message-inline-actions--orbit" : "preview"));
        return new(id, 50026, "", self ? "message-row self" : "message-row grouped-previous", "article",
            [Group("message-bubble-wrap", new Node("heading", 50020, "Assistant", "sr-only", "heading", []),
                Group("message-content-stack", Group("message-content", body)))]);
    }

    private static Node Group(string classes, params Node[] children) => new(classes, 50026, "", classes, "group", children);
}
