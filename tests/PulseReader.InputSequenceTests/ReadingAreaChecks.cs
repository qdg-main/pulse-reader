using PulseReader.Monitoring;
using PulseReader.Speech;

internal static class ReadingAreaChecks
{
    public static async Task RunAsync()
    {
        static CachedCodexTranscriptNode Text(string key, string text, string role = "") =>
            new(key, 50020, text, "", role, []);
        static CachedCodexTranscriptNode Log(params CachedCodexTranscriptNode[] children) =>
            new("feed", 50026, "", "", "log", children);
        var adapter = new GenericFeedAdapter();
        var first = Text("first", "An existing message.");
        var unrelated = new[] { "complementary", "status", "toolbar", "alert", "textbox", "dialog", "search" }
            .Select(role => Text(role, "Never speak this.", role)).ToArray();
        var start = adapter.Observe(Log([first, ..unrelated]), "log");
        Require(start.Blocks.Count == 1 && start.Blocks[0].Text == first.Text, "A secondary region was included.");
        using var session = new WindowTextMonitoringSession(new IntPtr(1));
        var spoken = new List<string>();
        session.TextAvailable += (_, item) => spoken.Add(item.Text);
        var now = DateTimeOffset.UtcNow;
        var last = DateTimeOffset.MinValue;
        session.EstablishBaseline(start, now);
        void Process(WindowTextSnapshot frame)
        {
            now = now.AddSeconds(3);
            session.ProcessSnapshot(frame, now, ref last);
            session.ProcessSettled(now.AddSeconds(2.5), ref last);
        }
        var second = Text("second", "This is a new incoming sentence.");
        var updated = Log(first, second);
        Process(adapter.Observe(updated, "log"));
        Process(adapter.Observe(updated, "log"));
        Require(spoken.SequenceEqual([second.Text]), "History was spoken or new feed content was lost.");
        Process(adapter.Observe(Log(Text("older", "Historical text."), first, second), "log"));
        Require(session.IsContextSuspended, "Prepending history did not suspend.");
        Process(adapter.Observe(updated, "log"));
        Process(adapter.Observe(updated, "log"));
        Require(!session.IsContextSuspended && spoken.Count == 1, "Resume replayed history.");
        Process(adapter.Observe(Log(first, Text("second", "An unrelated replacement.")), "log"));
        Require(session.IsContextSuspended && spoken.Count == 1, "A rewritten feed escaped.");
        Require(adapter.Observe(Log(first) with { Role = "document" }, "log").Context?.ViewKey == "",
            "An ordinary document became a feed.");
        Require(adapter.Observe(Log(Text("secret", "Private.") with { Password = true }), "log").Blocks.Count == 0,
            "Password text escaped.");
        Require(adapter.Observe(Log(Text("large", new string('a', GenericFeedAdapter.MaximumCharacters + 1))), "log")
            .Context?.ViewKey == "", "Oversized capture was truncated into eligible speech.");
        foreach (var process in new[] { "codex", "chatgpt", "discord", "lm studio", "t3 code", "t3 code (beta)" })
            Require(!MonitoringCaptureRouter.CanUseGeneric(process, false), "Known application fell through to generic capture.");
        Require(!MonitoringCaptureRouter.CanUseGeneric("other", true), "Lost transcript widened a known session.");

        var clipped = new GenericFeedAdapter();
        clipped.Observe(Log(first, second with { Hidden = true }), "log");
        Require(clipped.Observe(Log(first, second), "log").Context?.ViewKey == "",
            "Revealing a previously clipped historical message looked like a new arrival.");
        var collapsed = new GenericFeedAdapter();
        var wrapper = Log(first, second with { Hidden = true }) with { Key = "row", Role = "group" };
        collapsed.Observe(Log(wrapper), "log");
        Require(collapsed.Observe(Log(wrapper with { Children = [first, second] }), "log").Context?.ViewKey == "",
            "Expanding hidden text in an old row was treated as streamed prose.");
        CheckReturningHistory();
        CheckRollingFeed();
        CheckStructuredChat();
        await CheckIndependentPostsAsync();
        await CheckLinkPlaybackAsync();
        CheckIncomingPostDuringSubmission();
        CheckLongRunningFeed();
        CheckTurnBoundary();

        var oversized = new WindowTextAccumulator();
        try
        {
            oversized.Append(new(new string('x', WindowTextSnapshotReader.MaximumCachedTranscriptCharacters + 1), true, true));
            throw new InvalidOperationException("The assembly budget was ignored.");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("assembly limit", StringComparison.Ordinal)) { }
        Require(!oversized.HasPendingText, "An oversized partial message was retained.");

        var list = new GenericFeedAdapter();
        list.Observe(Log(first), "log");
        var batch = list.Observe(Log(first, second, Text("third", "Another separate post.")), "log");
        Require(batch.Blocks.Select(b => b.ContainerKey).Distinct().Count() == 3,
            "Independent feed posts shared a provisional fragment container.");

        var startup = new MonitoringPlaybackBuffer();
        Require(startup.TryAdd(new("Pending selection."))
            && !startup.TryAdd(new(new string('x', MonitoringSpeechQueue.MaximumMonitoredQueueCharacters)))
            && !startup.TryAdd(new("No fragments after overflow.")), "Initial capture buffer did not enforce its budget.");
        startup.Clear();
        Require(startup.TryAdd(new("Fresh context.")), "Startup buffer stayed blocked after a context change.");

        var messages = new DiscordMessageTracker();
        var epoch = DateTimeOffset.FromUnixTimeMilliseconds(1420070400000L);
        messages.EstablishBaseline(new([]), epoch);
        messages.Observe(new([new("chat-messages-1-2", "New message.")]), epoch);
        Require(messages.TimeUntilReady(epoch) == TimeSpan.FromMilliseconds(700)
            && messages.TimeUntilReady(epoch.AddSeconds(1)) == TimeSpan.Zero, "Missing discrete message deadline.");
        await CheckPlaybackOutcomesAsync();
        await CheckStoppedPreparationAsync();
        Console.WriteLine("PASS: confirmed feeds, silent transitions, capture budgets, discrete deadlines and playback outcomes.");
    }

    private static void CheckReturningHistory()
    {
        static CachedCodexTranscriptNode Line(string key) => new(key, 50020, key + " message.", "", "description", []);
        static CachedCodexTranscriptNode Log(params CachedCodexTranscriptNode[] rows) =>
            new("chat", 50026, "", "", "log", rows);
        var first = Line("First");
        var old = Line("Historical");
        var other = Line("Another");
        var fresh = Line("Fresh");
        var reader = new GenericFeedAdapter();
        using var session = new WindowTextMonitoringSession(new IntPtr(1));
        var spoken = new List<string>();
        session.TextAvailable += (_, item) => spoken.Add(item.Text);
        var now = DateTimeOffset.UtcNow;
        var last = DateTimeOffset.MinValue;
        session.EstablishBaseline(reader.Observe(Log(first, old with { Hidden = true },
            other with { Hidden = true }), "log"), now);
        void Feed(params CachedCodexTranscriptNode[] rows)
        {
            now = now.AddSeconds(2);
            session.ProcessSnapshot(reader.Observe(Log(rows), "log"), now, ref last);
            session.ProcessSettled(now.AddSeconds(1), ref last);
        }
        Feed(first);
        Feed(first);
        Feed(first, old);
        Feed(first); // The reveal vanished before the stable baseline.
        Feed(first);
        Feed(first, old);
        Feed(first, old);
        Feed(first, old);
        Feed(first, old, other);
        Feed(first, old, other);
        Feed(first, old, other);
        Require(spoken.Count == 0, "Reappearing history was read after an intermediate empty frame.");
        Feed(first, old, other, fresh);
        Require(spoken.SequenceEqual([fresh.Text]), "A genuine arrival was lost after history returned.");
        Feed(first, old, other);
        Feed(first, old, other);
        Feed(first, old, other);
        Feed(first, old, other, fresh);
        Require(spoken.Count == 1, "Remounting a once-visible message replayed it.");

        var nested = new GenericFeedAdapter();
        var group = Log(first, old with { Hidden = true }) with { Key = "row", Role = "group" };
        nested.Observe(Log(group), "log");
        nested.Observe(Log(group with { Children = [first] }), "log");
        Require(nested.Observe(Log(group with { Children = [first, old] }), "log").Context?.ViewKey == "",
            "Hidden nested history was forgotten during virtualization.");
        var changed = Log(first) with { Key = "another-chat" };
        nested.Observe(changed, "log");
        Require(nested.Observe(changed with { Children = [first, old] }, "log").Blocks.Count == 2,
            "History from another conversation suppressed a new post.");
    }

    private static void CheckStructuredChat()
    {
        static CachedCodexTranscriptNode Text(string key) => new(key, 50020, key, "", "description", []);
        static CachedCodexTranscriptNode Group(string key, params CachedCodexTranscriptNode[] children) =>
            new(key, 50026, "", "", "group", children);
        static CachedCodexTranscriptNode Field(string key, string id) =>
            Group(key, Text(key + " text")) with { AutomationId = id };
        static CachedCodexTranscriptNode Row(string key) => Group(key,
            Group(key + " header", Field(key + " author", "author-name"), Text("Badge")),
            Text("Price"), Field(key, "message") with { Key = key + " body" },
            Group("actions", Text("Like")) with { Role = "button" });
        static CachedCodexTranscriptNode View(params CachedCodexTranscriptNode[] rows) =>
            Group("viewport", Group("pin", Text("Pinned promotion")), Group("offset", Group("list", rows)));

        var a = Row("First");
        var b = Row("Second");
        var c = Row("Third");
        var d = Row("Fourth");
        var reader = new GenericFeedAdapter();
        WindowTextSnapshot Read(CachedCodexTranscriptNode root) => reader.Observe(root, "structured", true, "chat");
        Require(!reader.Observe(View(a, b), "structured", true).IsGenericFeed
            && !reader.Observe(View(a, b), "structured", false, "chat").IsGenericFeed,
            "A structured group bypassed the chat or bottom check.");
        var missingAuthor = Group("anonymous", Field("promotion", "message"));
        var draft = Row("draft") with { ValueAvailable = true, ValueReadOnly = false };
        var duplicate = c with { Children = [.. c.Children, Field("another", "message")] };
        Require(!Read(View(a, missingAuthor, draft, duplicate)).IsGenericFeed
            && !Read(Group("split", View(a, b), View(c, d))).IsGenericFeed
            && !Read(View(a, b) with { Role = "dialog" }).IsGenericFeed,
            "An unconfirmed or competing structured feed was accepted.");
        var first = Read(View(a, b, missingAuthor, draft, duplicate));
        Require(first.Blocks.Select(x => x.Text).SequenceEqual(["First text", "Second text"]),
            "Metadata, an input or a malformed row leaked into a structured message.");
        Require(!Read(View(a, b, c)).IsGenericFeed, "A previously incomplete row was announced as new.");
        Read(View(a, b, c, d with { Hidden = true }));
        Require(!Read(View(a, b, c, d)).IsGenericFeed, "Hidden history resurfaced as a new message.");
        Read(View(a, b, c));
        var arrival = Row("Arrival");
        Require(Read(View(a, b, c, arrival with { Hidden = true })).Blocks.Count == 3
            && Read(View(b, c, arrival)).Blocks.Select(x => x.Text)
                .SequenceEqual(["Second text", "Third text", "Arrival text"]),
            "A newly mounted row was spoken early or lost while scrolling.");
        Require(!GenericFeedAdapter.Excluded(50026, "main", "host hide-skeleton", true)
            && GenericFeedAdapter.Excluded(50026, "main", "hide-skeleton loading-skeleton", true)
            && GenericFeedAdapter.Excluded(50026, "group", "hide-skeleton", true),
            "The chat host loading state affected actual placeholder filtering.");
    }

    private static void CheckRollingFeed()
    {
        Require(GenericFeedAdapter.IsConversationLabel("Chat messages")
            && GenericFeedAdapter.IsConversationLabel("Conversation messages")
            && !GenericFeedAdapter.IsConversationLabel("Chat notifications")
            && !GenericFeedAdapter.IsConversationLabel("Activity feed"), "Ambiguous chat label policy.");
        Require(!GenericFeedAdapter.Excluded(50026, "complementary", "sidebar", namedChat: true)
            && GenericFeedAdapter.Excluded(50026, "complementary", "")
            && GenericFeedAdapter.Excluded(50026, "group", "sidebar")
            && GenericFeedAdapter.Excluded(50026, "complementary", "notification", namedChat: true)
            && GenericFeedAdapter.Excluded(50000, "button", "", namedChat: true)
            && GenericFeedAdapter.Excluded(50026, "navigation", "", namedChat: true),
            "Only a clearly identified conversation may cross a side panel.");

        static CachedCodexTranscriptNode Line(string key) => new(key, 50020, key + " sentence.", "", "description", []);
        static CachedCodexTranscriptNode Log(params CachedCodexTranscriptNode[] rows) =>
            new("chat", 50026, "", "", "log", rows);
        var a = Line("Alpha");
        var b = Line("Bravo");
        var c = Line("Charlie");
        var d = Line("Delta");
        var e = Line("Echo");
        var f = Line("Foxtrot");
        var reader = new GenericFeedAdapter();
        using var session = new WindowTextMonitoringSession(new IntPtr(1));
        var spoken = new List<string>();
        session.TextAvailable += (_, item) => spoken.Add(item.Text);
        var now = DateTimeOffset.UtcNow;
        var last = DateTimeOffset.MinValue;
        session.EstablishBaseline(reader.Observe(Log(a, b, c), "log", true), now);
        void Feed(params CachedCodexTranscriptNode[] rows)
        {
            now = now.AddSeconds(2);
            session.ProcessSnapshot(reader.Observe(Log(rows), "log", true), now, ref last);
            session.ProcessSettled(now.AddSeconds(1), ref last);
        }
        Feed(a with { Hidden = true }, b, c, d, e);
        Feed(d, e);
        Require(!session.IsContextSuspended, "A forward roll paused before the new tail arrived.");
        Feed(d, e, f);
        Feed(d, e, f);
        Require(spoken.SequenceEqual([d.Text, e.Text, f.Text]) && !session.IsContextSuspended,
            "Rolling the viewport lost or replayed messages.");
        Feed(e, f, b);
        Require(session.IsContextSuspended && spoken.Count == 3, "A removed row returned as a new post.");

        void Reject(bool atEnd, params CachedCodexTranscriptNode[] rows)
        {
            var candidate = new GenericFeedAdapter();
            candidate.Observe(Log(a, b, c), "log", true);
            Require(candidate.Observe(Log(rows), "log", atEnd).Context?.ViewKey == "",
                "An uncertain shift was accepted as an append.");
        }
        Reject(false, b, c, d);
        Reject(true, c, d, e);
        Reject(true, a, b);
        Reject(true, b, c, a);
        Reject(true, b, c with { Text = "A different message." }, d);
        Reject(true, b, c with { Key = "recreated" }, d);
        Reject(true, d, a, b, c);

        var clipped = new GenericFeedAdapter();
        var original = a with { Text = "Opening words. " + a.Text };
        clipped.Observe(Log(original, b, c, d), "log", true);
        var shifted = clipped.Observe(Log(a, b, c, d, e), "log", true);
        Require(shifted.Blocks.Count == 5 && shifted.Blocks[0].Text == original.Text,
            "Clipping the top row changed its already captured text.");
        var controls = new GenericFeedAdapter();
        var button = new CachedCodexTranscriptNode("button", 50000, "", "", "button", [Line("Ignore")]);
        controls.Observe(Log(a, b, c, button with { Hidden = true }), "log", true);
        Require(controls.Observe(Log(a, b, c, button, d), "log", true).Blocks.Count == 4,
            "Revealing an action disrupted the chat.");

        var rolling = new GenericFeedAdapter();
        using var fastSession = new WindowTextMonitoringSession(new IntPtr(1));
        var fast = new List<string>();
        fastSession.TextAvailable += (_, item) => fast.Add(item.Text);
        fastSession.EstablishBaseline(rolling.Observe(Log(a, b, c), "log", true), now);
        var shortPost = d with { Text = "Good morning" };
        var similar = e with { Text = a.Text + " Extra words." };
        fastSession.ProcessSnapshot(rolling.Observe(Log(a, b, c, shortPost), "log", true), now, ref last);
        fastSession.ProcessSnapshot(rolling.Observe(Log(b, c, shortPost, similar, f), "log", true),
            now.AddMilliseconds(100), ref last);
        fastSession.ProcessSettled(now.AddSeconds(4), ref last);
        Require(fast.SequenceEqual([shortPost.Text, a.Text, "Extra words.", f.Text]),
            "A short message was delayed or a new post lost its opening when a similar row scrolled away.");
    }

    private static async Task CheckIndependentPostsAsync()
    {
        static CachedCodexTranscriptNode Post(string id, string text) => new(id, 50020, text, "", "description", []);
        var reader = new GenericFeedAdapter();
        WindowTextSnapshot Read(params CachedCodexTranscriptNode[] rows) =>
            reader.Observe(new("chat", 50026, "", "", "log", rows), "log", true);
        using var session = new WindowTextMonitoringSession(new IntPtr(1));
        using var speech = new WindowMonitoringChecks.ControlledSpeechService();
        using var queue = new MonitoringSpeechQueue(speech);
        queue.Pause();
        session.TextAvailable += (_, item) => MonitoringPlaybackBuffer.EnqueueMonitoredText(queue, item);
        var now = DateTimeOffset.UtcNow;
        var last = DateTimeOffset.MinValue;
        var old = Post("old", "Existing history.");
        var a = Post("a", "The blue planet has three small moons and one visible satellite.");
        var b = Post("b", a.Text);
        var c = Post("c", a.Text.TrimEnd('.') + " with a large green stripe.");
        var d = Post("d", "I agree too");
        var e = Post("e", d.Text);
        session.EstablishBaseline(Read(old), now);
        void Feed(params CachedCodexTranscriptNode[] rows)
        {
            now = now.AddMilliseconds(100);
            session.ProcessSnapshot(Read(rows), now, ref last);
        }
        Feed(old, a);
        Feed(old, a, b, c, d);
        Feed(a, b, c, d, e);
        Feed(a, b, c, d, e);
        now = now.AddSeconds(3);
        session.ProcessSettled(now, ref last);
        var f = Post("f", "Final message.");
        Feed(b, c, d, e, f);
        Require(queue.State.PendingItemCount == 6, "Distinct chat rows were dropped or replayed.");
        queue.Resume();
        foreach (var row in new[] { a, b, c, d, e, f })
        {
            Require(await speech.TakeStartedAsync() == row.Text, "A chat row was shortened or played out of order.");
            speech.Complete();
        }
        using var fp = new WindowTextFingerprinter();
        var echo = new SubmittedTextEchoFilter(fp);
        var frame = Read(b, c, d, e, f);
        echo.Observe([fp.Create("These are separate posts.")], now);
        var separate = echo.Filter(frame, [new("These are", true, true, "g"),
            new("separate posts.", true, true, "h")], now);
        Require(separate.Count == 2 && echo.Filter(frame,
            [new("These are separate posts.", true, true, "i")], now).Count == 0,
            "Echo filtering combined separate posts or read the user's own submission.");
    }

    private static async Task CheckLinkPlaybackAsync()
    {
        const string url = "https://discord.com/channels/123456789012345678/987654321012345678";
        using var speech = new WindowMonitoringChecks.ControlledSpeechService { PrepareRequests = true };
        using var queue = new MonitoringSpeechQueue(speech);
        queue.EnqueueManualSelection(url);
        Require((await speech.TakeStartedAsync()).Contains("one two three four five six seven eight nine"),
            "A deliberately selected URL lost its address during monitoring.");
        queue.EnqueueCompletedResponse(url);
        speech.Complete();
        Require(await speech.TakeStartedAsync() == "Discord link", "A queued URL was treated as a manual selection.");
        speech.Complete();

        var tracker = new DiscordMessageTracker();
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1420070400000L);
        tracker.EstablishBaseline(new([]), now);
        tracker.Observe(new([new("chat-messages-1-2", "Alice. " + url, DiscreteAuthorPrefixLength: 7)]), now);
        var post = tracker.TakeReady(now.AddSeconds(1)).Single();
        Require(post.Prepare().BuildSpokenText() == "Alice. Discord link",
            "Discord attribution or link preparation was lost.");
    }

    private static void CheckIncomingPostDuringSubmission()
    {
        using var fp = new WindowTextFingerprinter();
        var now = DateTimeOffset.UtcNow;
        var policy = new WindowTextChangePolicy(fp);
        var incoming = new WindowTextBlock("theirs", "See you", "theirs");
        var mine = new WindowTextBlock("mine", "My outgoing reply.", "mine");
        var view = new ConversationContext("generic:log:chat");
        policy.EstablishBaseline(new([], Context: view), now);
        Require(policy.Process(new([incoming], Context: view),
            [new(incoming.Text, true, true, incoming.Key, incoming.ContainerKey)], now).Count == 0,
            "Short incoming post did not wait for settlement.");
        policy.ObserveEditableFingerprints([fp.Create(mine.Text)], now);
        var accepted = policy.Process(new([incoming, mine], Context: view),
            [new(mine.Text, true, true, mine.Key, mine.ContainerKey)], now.AddMilliseconds(100));
        Require(accepted is [{ Text: "See you" }] && policy.TakeSettled(now.AddSeconds(3)).Count == 0,
            "Submitting a reply dropped a pending incoming post or spoke the outgoing message.");
    }

    private static void CheckLongRunningFeed()
    {
        var reader = new GenericFeedAdapter();
        static CachedCodexTranscriptNode Line(int id) => new(id.ToString(), 50020, $"Post {id}.", "", "description", []);
        var hidden = Line(-1) with { Hidden = true };
        WindowTextSnapshot Read(IEnumerable<int> ids, bool keepHidden = true) =>
            reader.Observe(new("chat", 50026, "", "", "log",
                keepHidden ? [hidden, .. ids.Select(Line)] : ids.Select(Line).ToArray()), "log", true);
        // Drop 250 rows at a time, retaining three anchors across each roll.
        var tracker = new WindowTextDeltaTracker();
        tracker.EstablishBaseline(Read(Enumerable.Range(0, 253)));
        for (var start = 250; start <= 42_000; start += 250)
        {
            var frame = Read(Enumerable.Range(start, 253));
            Require(frame.IsGenericFeed, $"Continuous chat suspended after {start} rows.");
            var changes = tracker.Update(frame);
            Require(changes.Count == 250 && changes[0].Key == (start + 3).ToString()
                && changes[^1].Key == (start + 252).ToString(), "History rotation lost arrivals or replayed anchors.");
        }
        Require(!Read(Enumerable.Range(42_000, 253).Append(39_999)).IsGenericFeed,
            "Rotation forgot a recently dropped row from the previous history window.");
        Require(Read(Enumerable.Range(42_000, 253)).IsGenericFeed, "The feed failed to recover after a redraw.");
        Require(!Read(Enumerable.Range(42_000, 253).Append(-1), keepHidden: false).IsGenericFeed,
            "A long-hidden row expired despite remaining mounted throughout rotation.");
    }

    private static void CheckTurnBoundary()
    {
        using var session = new WindowTextMonitoringSession(new IntPtr(1));
        var now = DateTimeOffset.UtcNow;
        var last = DateTimeOffset.MinValue;
        var spoken = new List<string>();
        session.TextAvailable += (_, item) => spoken.Add(item.Text);
        WindowTextSnapshot Frame(string id, string body)
        {
            var key = "lmstudio-message:" + id;
            return new([new(key + ":working", body, key, IsAggregate: true)],
                ResponseCycleKey: key, Context: new("lmstudio:chat"));
        }
        session.EstablishBaseline(new([], Context: new("lmstudio:chat")), now);
        session.ProcessSnapshot(Frame("first", "An incomplete thought from the previous turn"), now, ref last);
        session.ProcessSnapshot(Frame("second", "A fresh answer to the next question."), now.AddSeconds(1), ref last);
        session.ProcessSettled(now.AddSeconds(6), ref last);
        Require(spoken.SequenceEqual(["A fresh answer to the next question."]),
            "An unfinished draft crossed into the next response.");
    }

    private static async Task CheckStoppedPreparationAsync()
    {
        using var speech = new WindowMonitoringChecks.ControlledSpeechService { DelayPreparation = true };
        using var queue = new MonitoringSpeechQueue(speech);
        var result = new TaskCompletionSource<SpeechStartResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.SpeechResultProduced += (_, item) => result.TrySetResult(item.Result);
        queue.EnqueueCompletedResponse("Stop this while it is still preparing.");
        await speech.TakeStartedAsync();
        queue.StopCurrentSpeech();
        speech.FinishPreparation();
        Require((await result.Task.WaitAsync(TimeSpan.FromSeconds(2))).Canceled
            && speech.State == SpeechPlaybackState.Idle, "A late preparation revived stopped monitored speech.");
        speech.DelayPreparation = false;
        queue.EnqueueCompletedResponse("The next answer still plays.");
        Require(await speech.TakeStartedAsync() == "The next answer still plays.", "Stop broke the next read.");
        speech.Complete();
    }

    private static async Task CheckPlaybackOutcomesAsync()
    {
        using var speech = new WindowMonitoringChecks.ControlledSpeechService();
        using var queue = new MonitoringSpeechQueue(speech);
        var finished = 0;
        foreach (var outcome in new[] { PlaybackOutcome.Stopped, PlaybackOutcome.Failed,
                     PlaybackOutcome.Cancelled, PlaybackOutcome.Completed })
        {
            queue.EnqueueMonitoredText($"Message {outcome}.", playbackFinished: () => Interlocked.Increment(ref finished));
            await speech.TakeStartedAsync();
            speech.End(outcome);
        }
        // A following start proves both the idle callback and the worker continuation ran.
        queue.EnqueueMonitoredText("Final marker.");
        await speech.TakeStartedAsync();
        Require(Volatile.Read(ref finished) == 1, "Playback was credited twice or after interruption.");
        speech.Complete();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
