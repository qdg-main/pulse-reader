using System.Diagnostics;
using PulseReader.Monitoring;
using PulseReader.Setup;
using PulseReader.Speech;

internal static class LivePlaybackChecks
{
    // One controlled sentence per line. Only exact matches may reach Kokoro.
    internal static async Task CheckPlaybackAsync(IntPtr window, string corpusFile, bool requireReturn,
        Func<IntPtr, string> inspect)
    {
        var expected = File.ReadAllLines(corpusFile).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        if (expected.Length == 0) throw new ArgumentException("Provide a nonempty test corpus.");
        var originalView = inspect(window);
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
        if (!startup.Started || session.IsContextSuspended) throw new InvalidOperationException("Monitoring did not attach.");
        Console.WriteLine($"READY: silent Kokoro, {expected.Length} expected sentences.");
        var deadline = watch.Elapsed + TimeSpan.FromSeconds(100);
        while (watch.Elapsed < deadline && !failure.Task.IsCompleted && Volatile.Read(ref completed) < expected.Length)
            await Task.Delay(100);
        if (!failure.Task.IsCompleted) await Task.WhenAny(failure.Task, Task.Delay(4500));
        diagnostics?.RecordDetached();
        if (failure.Task.IsCompleted) throw new InvalidOperationException(await failure.Task);
        if (requireReturn && (resumed != 2 || session.IsContextSuspended || inspect(window) != originalView))
            throw new InvalidOperationException("The two transitions did not return to the original test thread.");
        if (published != expected.Length || started != published || completed != started
            || !session.HasCompletedResponse || queue.State.PendingItemCount != 0 || queue.State.IsSpeaking)
            throw new InvalidOperationException($"Incomplete playback: published={published}, started={started}, completed={completed}, final={session.HasCompletedResponse}.");
        Console.WriteLine($"PASS: {completed} exact sentences published and played once in order with no trailing content.");
    }
}
