using System.Diagnostics;
using PulseReader.Monitoring;
using PulseReader.Setup;
using PulseReader.Speech;
using UIA = Interop.UIAutomationClient;

internal static class T3LiveCaptureChecks
{
    // One controlled sentence per line. Only exact matches may reach Kokoro.
    internal static async Task CheckPlaybackAsync(IntPtr window, string corpusFile, bool requireReturn)
    {
        var expected = File.ReadAllLines(corpusFile).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        if (expected.Length == 0) throw new ArgumentException("Provide a nonempty test corpus.");
        var originalView = Inspect(window);
        var setup = new ModelSetupService();
        if (!setup.IsKokoroInstalled) throw new InvalidOperationException("This check needs a local Kokoro model.");
        using var diagnostics = WindowMonitoringDiagnosticLog.CreateFromArguments(
            [WindowMonitoringDiagnosticLog.PerformanceOnlyArgumentName, corpusFile + ".jsonl"]);
        using var session = new WindowTextMonitoringSession(window, diagnostics);
        using var speech = new KokoroSpeechService(new KokoroModelStore(setup),
            KokoroSpeechSettings.Default with { Volume = 0 });
        using var queue = new MonitoringSpeechQueue(speech);
        var watch = Stopwatch.StartNew();
        int published = 0, started = 0, completed = 0, resumed = 0;
        var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Fail(string reason) => failure.TrySetResult(reason);

        session.TextAvailable += (_, item) =>
        {
            if (requireReturn && Volatile.Read(ref resumed) < 2)
            {
                Fail("Published before both conversation changes settled.");
                return;
            }
            var index = Interlocked.Increment(ref published) - 1;
            if (item.CompletedRevision is not null || index >= expected.Length || item.Text != expected[index])
            {
                Fail($"Unexpected publication at {index}, length {item.Text.Length}, corpus index {Array.IndexOf(expected, item.Text)}.");
                return;
            }
            Console.WriteLine($"Published {index} at {watch.ElapsedMilliseconds} ms, final start={item.BeginsCompletedResponse}.");
            MonitoringPlaybackBuffer.EnqueueMonitoredText(queue, item);
        };
        session.ContextChanged += (_, e) =>
        {
            queue.SetContextSuspended(e.Suspended);
            if (!requireReturn || Volatile.Read(ref published) != 0) Fail("Unexpected conversation change.");
            if (!e.Suspended) Console.WriteLine($"Stable view {Interlocked.Increment(ref resumed)}.");
        };
        session.WorkerStopped += (_, e) => Fail($"Worker exited: {e.Reason} at {e.Stage}.");
        queue.StateChanged += (_, _) => diagnostics?.RecordQueueState(queue.State);
        queue.QueueCapacityReached += (_, _) => Fail("Queue overflow.");
        queue.SpeechResultProduced += (_, item) =>
        {
            var index = Interlocked.Increment(ref started) - 1;
            if (!item.Result.Started || index >= expected.Length || item.Text != expected[index])
                Fail($"Speech request {index} was rejected, reordered or repeated.");
        };
        speech.SpeakingStateChanged += (_, _) =>
        {
            if (speech.State != SpeechPlaybackState.Idle) return;
            if (speech.LastOutcome != PlaybackOutcome.Completed) Fail($"Playback ended with {speech.LastOutcome}.");
            else Console.WriteLine($"Completed {Interlocked.Increment(ref completed)} at {watch.ElapsedMilliseconds} ms.");
        };
        diagnostics?.RecordAttached(window);
        var startup = await session.StartAsync(CancellationToken.None);
        if (!startup.Started || session.IsContextSuspended) throw new InvalidOperationException("T3 did not attach.");
        Console.WriteLine($"READY: silent Kokoro, {expected.Length} expected sentences.");
        var deadline = watch.Elapsed + TimeSpan.FromSeconds(100);
        while (watch.Elapsed < deadline && !failure.Task.IsCompleted && Volatile.Read(ref completed) < expected.Length)
            await Task.Delay(100);
        if (!failure.Task.IsCompleted) await Task.WhenAny(failure.Task, Task.Delay(4500));
        diagnostics?.RecordDetached();
        if (failure.Task.IsCompleted) throw new InvalidOperationException(await failure.Task);
        if (requireReturn && (resumed != 2 || session.IsContextSuspended || Inspect(window) != originalView))
            throw new InvalidOperationException("The two transitions did not return to the original test thread.");
        if (published != expected.Length || started != published || completed != started
            || !session.HasCompletedResponse || queue.State.PendingItemCount != 0 || queue.State.IsSpeaking)
            throw new InvalidOperationException($"Incomplete playback: published={published}, started={started}, completed={completed}, final={session.HasCompletedResponse}.");
        Console.WriteLine($"PASS: {completed} exact sentences published and played once in order with no trailing content.");
    }

    internal static string Inspect(IntPtr window)
    {
        var automation = (UIA.IUIAutomation)new UIA.CUIAutomation8();
        var source = automation.ElementFromHandle(window);
        var markers = automation.FindT3ScrollMarkers(source);
        var adapter = new T3ConversationAdapter();
        var watch = Stopwatch.StartNew();
        var stages = new HashSet<string>(StringComparer.Ordinal);
        using var fingerprints = new WindowTextFingerprinter();
        var snapshot = WindowTextSnapshotReader.Read(automation, source, fingerprints,
            capture: new MonitoringCaptureContext(reportStage: stage => stages.Add(stage)), t3Conversation: adapter);
        if (!adapter.IsRecognized || snapshot.Context?.ViewKey.StartsWith("t3:", StringComparison.Ordinal) != true
            || snapshot.Blocks.Count == 0)
            throw new InvalidOperationException("The T3 chat at the live edge did not expose a readable assistant reply. Stages: "
                + string.Join(", ", stages) + ". " + markers);
        Console.WriteLine($"PASS: live T3 transcript; {snapshot.Blocks.Count} blocks, "
            + $"{snapshot.Blocks.Sum(block => block.Text.Length)} characters, "
            + $"final={snapshot.Blocks.Any(block => block.IsFinalResponse)}; {watch.ElapsedMilliseconds} ms. {markers}");
        return snapshot.Context.ViewKey;
    }

    private static string FindT3ScrollMarkers(this UIA.IUIAutomation automation, UIA.IUIAutomationElement source)
    {
        const int cls = UIA.UIA_PropertyIds.UIA_ClassNamePropertyId;
        const int scroll = UIA.UIA_PropertyIds.UIA_ScrollVerticalScrollPercentPropertyId;
        var contains = UIA.PropertyConditionFlags.PropertyConditionFlags_MatchSubstring;
        var classes = automation.CreateOrCondition(
            automation.CreatePropertyConditionEx(cls, "messages-timeline-scroll", contains),
            automation.CreatePropertyConditionEx(cls, "chat-scroll-to-bottom", contains));
        var button = automation.CreateAndCondition(
            automation.CreatePropertyCondition(UIA.UIA_PropertyIds.UIA_ControlTypePropertyId, 50000),
            automation.CreatePropertyConditionEx(UIA.UIA_PropertyIds.UIA_NamePropertyId, "Scroll to end", contains));
        var request = automation.CreateCacheRequest();
        request.TreeFilter = automation.RawViewCondition;
        request.TreeScope = UIA.TreeScope.TreeScope_Element;
        request.AddProperty(cls);
        request.AddProperty(scroll);
        request.AddProperty(UIA.UIA_PropertyIds.UIA_IsOffscreenPropertyId);
        request.AddProperty(UIA.UIA_PropertyIds.UIA_ControlTypePropertyId);
        var matches = source.FindAllBuildCache(UIA.TreeScope.TreeScope_Descendants,
            automation.CreateOrCondition(classes, button), request);
        var result = new List<string>();
        for (var i = 0; i < matches.Length; i++)
        {
            var marker = matches.GetElement(i);
            var tag = marker.CachedControlType == 50000 ? "end-button" :
                marker.CachedClassName.Contains("chat-scroll-to-bottom") ? "end-container" : "timeline";
            result.Add($"{tag}:visible={marker.CachedIsOffscreen == 0}, percent={marker.GetCachedPropertyValue(scroll)}");
        }
        return string.Join("; ", result);
    }
}
