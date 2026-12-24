using System.Diagnostics;
using System.Threading.Channels;
using KokoroSharp.Processing;
using PulseReader.Speech;
using PulseReader.TextPreparation;

internal static class LongSelectionChecks
{
    internal static async Task CheckBatchesAsync()
    {
        var voice = KokoroSpeechService.CreateVoice(KokoroSpeechSettings.Default);
        var pipeline = KokoroSpeechService.CreatePipelineConfig(1);
        var text = string.Join(' ', Enumerable.Range(1, 48)
            .Select(i => $"The next train leaves from platform {i}."));
        var document = new SpeechRequest(text).Prepare();
        var builder = new KokoroPlanBuilder(document, voice, pipeline, [], null);
        var segments = new List<KokoroPlaybackSegment>(await builder.NextAsync(default).ConfigureAwait(false));
        Require(!builder.Complete && builder.NavigationCount is > 0 and <= 3,
            "Playback waited for the entire selection.");
        while (!builder.Complete) segments.AddRange(await builder.NextAsync(default).ConfigureAwait(false));
        var plan = new KokoroPlaybackPlan(segments, builder.NavigationCount);
        var expected = KokoroSpeechService.CreatePlaybackPlan(document, voice, pipeline);
        static IEnumerable<int> Content(KokoroPlaybackPlan p) =>
            p.Segments.SelectMany(segment => segment.Tokens).Where(token => token != Tokenizer.Vocab[' ']);
        Require(Content(plan).SequenceEqual(Content(expected)), "Batching lost, repeated or reordered speech tokens.");
        Require(plan.UnitCount == 48 && segments.SelectMany(segment => segment.Cues)
            .Select(cue => cue.UnitIndex).SequenceEqual(Enumerable.Range(0, 48)), "Navigation indices changed across batches.");
        foreach (var i in Enumerable.Range(0, plan.UnitCount))
            Require(plan.CreateSegmentsFromUnit(i).First().Cues.First() == new KokoroNavigationCue(i, 0),
                "A reading unit cannot be restarted.");

        var context = new SpeechRequest("Opening sentence. The old pipe contains lead. The end.").Prepare();
        var targets = ContextualPronunciationRules.FindTargets(context);
        var channel = Channel.CreateUnbounded<ContextualPronunciationProgress>();
        var pending = new KokoroPlanBuilder(context, voice, pipeline, targets, channel.Reader);
        await pending.NextAsync(default).ConfigureAwait(false);
        Require(pending.NavigationCount == 1 && !pending.Complete, "An unresolved unit entered the opening.");
        using var cancel = new CancellationTokenSource();
        var waiting = pending.NextAsync(cancel.Token);
        Require(!waiting.IsCompleted, "A pending pronunciation was bypassed.");
        cancel.Cancel();
        try { await waiting.ConfigureAwait(false); throw new InvalidOperationException("Pending work survived cancellation."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        channel.Writer.Complete();
        await pending.NextAsync(default).ConfigureAwait(false);
        Require(pending.Complete && pending.NavigationCount == 3, "An incomplete classifier stream lost its fallback tail.");

        var mixed = new SpeechRequest("The pipe contains lead. Wait... Now wind the clock.\n\n" +
            "Follow [these steps](https://discord.com/channels/123456789/987654321).\n\n😀").Prepare();
        var words = ContextualPronunciationRules.FindTargets(mixed);
        Require(words.Count == 2 && words[0].UnitIndex == 0, "Expected two contextual reading units.");
        var updates = Channel.CreateUnbounded<ContextualPronunciationProgress>();
        var delayed = new KokoroPlanBuilder(mixed, voice, pipeline, words, updates.Reader);
        var opening = delayed.NextAsync(default);
        Require(!opening.IsCompleted, "An ambiguous opening started before pronunciation was ready.");
        var resolved = ContextualPronunciationRules.ApplyLabels(mixed, words, words.Select(w => w.Rule.PhonemeLabel).ToArray());
        updates.Writer.TryWrite(new(resolved, words[0].UnitIndex, false));
        var prefix = await opening.ConfigureAwait(false);
        Require(!delayed.Complete && delayed.NavigationCount == words[1].UnitIndex
            && prefix.Last().MinimumTrailingPauseSeconds > 0, "The prefix lost its pause or crossed a pending target.");
        updates.Writer.TryWrite(new(resolved, words[1].UnitIndex, true));
        var suffix = await delayed.NextAsync(default).ConfigureAwait(false);
        Require(delayed.Complete && suffix[0].Cues.First().UnitIndex == words[1].UnitIndex
            && delayed.NavigationCount == mixed.Units.Count - 1, "The tail lost its navigation offset or waited on silent text.");
    }

    internal static async Task RunAsync()
    {
        var store = new KokoroModelStore();
        if (!File.Exists(store.ModelPath)) throw new InvalidOperationException("Requires an installed Kokoro model.");
        var settings = KokoroSpeechSettings.Default with { Volume = 0, Speed = 1.15f, ContextualPronunciationEnabled = true };
        await using var speech = new KokoroSpeechService(store, settings, new ContextualPronunciationService());
        const string paragraph = "The morning train arrived at the station just before the ticket office opened. "
            + "Several passengers were already waiting on the platform for the first departure. "
            + "The conductor checked the timetable and opened the doors.";
        foreach (var count in new[] { 1, 2, 40, 80 })
        {
            var text = string.Join("\n\n", Enumerable.Repeat(paragraph, count));
            var clock = Stopwatch.StartNew();
            var document = new SpeechRequest(text).Prepare();
            var formatMs = clock.ElapsedMilliseconds;
            var started = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(object? sender, EventArgs args)
            {
                if (speech.State == SpeechPlaybackState.Speaking) started.TrySetResult(clock.ElapsedMilliseconds);
            }
            speech.SpeakingStateChanged += Changed;
            clock.Restart();
            var result = await speech.TrySpeakAsync(text).WaitAsync(TimeSpan.FromSeconds(90));
            if (!result.Started) throw new InvalidOperationException(result.Error);
            var ready = clock.ElapsedMilliseconds;
            var first = await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            speech.SpeakingStateChanged -= Changed;
            Console.WriteLine($"chars={text.Length} units={document.Units.Count} format={formatMs}ms queued={ready}ms playback={first}ms");
            speech.Stop();
            await Task.Delay(200);
        }
        await CheckPlaybackAsync(store, settings);
    }

    private static async Task CheckPlaybackAsync(KokoroModelStore store, KokoroSpeechSettings settings)
    {
        var classifier = new KokoroSynthesisChecks.DelayedContextualProcessor();
        await using var speech = new KokoroSpeechService(store, settings, classifier);
        const string text = "First stop. Next stop. The pipe contains lead. Four. Five. Six. Seven. Eight. Nine. Ten. Eleven. Twelve. Last stop.";
        var result = await speech.TrySpeakAsync(text).WaitAsync(TimeSpan.FromSeconds(15));
        Require(result.Started, result.Error ?? "Playback did not start.");
        await classifier.Started.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => speech.State == SpeechPlaybackState.Speaking);
        Require(speech.NavigationState.UnitCount == 2 && speech.TryPause(), "The available opening could not pause.");
        classifier.Release();
        await WaitUntilAsync(() => speech.NavigationState.UnitCount == 13);
        Require(speech.State == SpeechPlaybackState.Paused && speech.TryResume(), "Appending resumed or lost paused playback.");
        Require(speech.TryMoveToNextUnit() && speech.TryRestartFromBeginning(), "Navigation across the batch failed.");
        await WaitUntilAsync(() => speech.State == SpeechPlaybackState.Idle);
        Require(speech.LastOutcome == PlaybackOutcome.Completed, "Playback did not finish normally.");

        var longText = string.Join(' ', Enumerable.Repeat("This is another complete sentence.", 1000));
        Require((await speech.TrySpeakAsync(longText)).Started, "Long playback could not start.");
        speech.Stop();
        Require((await speech.TrySpeakAsync("Only this new selection should finish.")).Started, "The next request could not start.");
        await WaitUntilAsync(() => speech.State == SpeechPlaybackState.Idle);
        Require(speech.LastOutcome == PlaybackOutcome.Completed, "Cancellation disrupted the subsequent request.");
        Console.WriteLine("PASS: muted progressive playback, pause/resume, navigation, completion, stop and immediate reuse.");
    }

    private static async Task WaitUntilAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        while (!ready()) await Task.Delay(20, timeout.Token);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
