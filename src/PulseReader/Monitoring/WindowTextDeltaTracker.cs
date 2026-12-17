namespace PulseReader.Monitoring;

internal sealed class WindowTextDeltaTracker
{
    private IReadOnlyList<WindowTextBlock> _previous = Array.Empty<WindowTextBlock>();
    private readonly Dictionary<string, WindowTextBlock> _recentByKey = new(StringComparer.Ordinal);
    private int _rememberedCharacters;

    public void EstablishBaseline(WindowTextSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _previous = snapshot.Blocks.ToArray();
        _recentByKey.Clear();
        _rememberedCharacters = 0;
        Remember(snapshot.Blocks);
    }

    public IReadOnlyList<WindowTextChange> Update(WindowTextSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        // A quiet watchdog frame still runs the policy deadlines, but needs no
        // per-element dictionaries or recreated-block searches.
        if (_previous.SequenceEqual(snapshot.Blocks)) return [];

        // A streaming conversation can briefly expose only its opening nodes
        // during a redraw. Retain the captured high-water text for that same
        // aggregate so its restoration cannot be mistaken for a new suffix.
        // Divergent edits, final answers, and ordinary application text retain
        // their existing replacement semantics.
        snapshot = snapshot with
        {
            Blocks = snapshot.Blocks.Select(block =>
                ConversationMessageKey.IsKnown(block.Key) && block.IsAggregate && !block.IsFinalResponse
                && _recentByKey.TryGetValue(block.Key, out var remembered)
                && remembered.IsAggregate && !remembered.IsFinalResponse
                && remembered.Text.Length > block.Text.Length
                && remembered.Text.StartsWith(block.Text, StringComparison.Ordinal)
                    ? block with { Text = remembered.Text }
                    : block).ToArray()
        };

        var changes = new List<IndexedWindowTextChange>();
        var previousMatched = new bool[_previous.Count];
        var currentMatched = new bool[snapshot.Blocks.Count];
        var previousByKey = _previous
            .Select((block, index) => (block, index))
            .GroupBy(item => item.block.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().index, StringComparer.Ordinal);

        for (var currentIndex = 0; currentIndex < snapshot.Blocks.Count; currentIndex++)
        {
            var current = snapshot.Blocks[currentIndex];
            if (!previousByKey.TryGetValue(current.Key, out var previousIndex))
            {
                if (_recentByKey.TryGetValue(current.Key, out var hiddenPrevious))
                {
                    currentMatched[currentIndex] = true;
                    AddStableElementChange(hiddenPrevious, current, currentIndex, changes);
                }
                continue;
            }

            var previous = _previous[previousIndex];
            previousMatched[previousIndex] = true;
            currentMatched[currentIndex] = true;
            AddStableElementChange(previous, current, currentIndex, changes);
        }

        // Generic feeds have already proved row continuity. Matching new
        // arrivals to similar text that scrolled away can erase their opening.
        if (!snapshot.IsGenericFeed)
        {
            MatchRecreatedBlocks(snapshot, previousMatched, currentMatched, exactOnly: true, changes);
            MatchRecreatedBlocks(snapshot, previousMatched, currentMatched, exactOnly: false, changes);
            MatchExpandedAggregates(snapshot, previousMatched, currentMatched);
        }

        for (var index = 0; index < snapshot.Blocks.Count; index++)
        {
            if (!currentMatched[index])
            {
                var text = snapshot.Blocks[index].Text.Trim();
                if (text.Length > 0)
                {
                    var block = snapshot.Blocks[index];
                    changes.Add(
                        new IndexedWindowTextChange(
                            index,
                            CreateChange(block, text, isNewBlock: true)));
                }
            }
        }

        _previous = snapshot.Blocks.ToArray();
        Remember(snapshot.Blocks);
        return changes
            .OrderBy(change => change.Index)
            .ThenBy(change => change.Change.Order)
            .Select(change => change.Change)
            .ToArray();
    }

    private void Remember(IReadOnlyList<WindowTextBlock> blocks)
    {
        foreach (var block in blocks)
        {
            if (_recentByKey.Remove(block.Key, out var previous))
            {
                _rememberedCharacters -= previous.Text.Length;
            }

            _recentByKey.Add(block.Key, block);
            _rememberedCharacters += block.Text.Length;
        }

        // Virtualized UI elements can disappear for several snapshots without
        // becoming new content. Bound retained text to the monitoring session.
        while (_recentByKey.Count > 2048 || _rememberedCharacters > 1_000_000)
        {
            var oldest = _recentByKey.First();
            _rememberedCharacters -= oldest.Value.Text.Length;
            _recentByKey.Remove(oldest.Key);
        }
    }

    private void MatchRecreatedBlocks(
        WindowTextSnapshot snapshot,
        bool[] previousMatched,
        bool[] currentMatched,
        bool exactOnly,
        List<IndexedWindowTextChange> changes)
    {
        for (var currentIndex = 0; currentIndex < snapshot.Blocks.Count; currentIndex++)
        {
            if (currentMatched[currentIndex])
            {
                continue;
            }

            var current = snapshot.Blocks[currentIndex];
            for (var previousIndex = 0; previousIndex < _previous.Count; previousIndex++)
            {
                if (previousMatched[previousIndex])
                {
                    continue;
                }

                var previous = _previous[previousIndex];
                if ((ConversationMessageKey.IsKnown(previous.Key)
                     || ConversationMessageKey.IsKnown(current.Key))
                    && previous.Key != current.Key) continue;
                var matches = exactOnly
                    ? string.Equals(previous.Text, current.Text, StringComparison.Ordinal)
                    : current.Text.StartsWith(previous.Text, StringComparison.Ordinal)
                      && previous.Text.Length >= 4;
                if (!matches)
                {
                    continue;
                }

                previousMatched[previousIndex] = true;
                currentMatched[currentIndex] = true;
                if ((current.IsCompletedAggregate && !previous.IsCompletedAggregate)
                    || (current.IsFinalResponse && !previous.IsFinalResponse)
                    || (current.IsConfirmedFinalHandoff && !previous.IsConfirmedFinalHandoff))
                {
                    changes.Add(new IndexedWindowTextChange(
                        currentIndex, CreateChange(current, current.Text, isNewBlock: true)));
                    break;
                }
                if (!exactOnly)
                {
                    // Short unfinished nodes are held by the settlement filter.
                    // A replacement node must carry their opening text too;
                    // emitting only the suffix loses words never published.
                    var prefix = previous.Text.Trim();
                    if (prefix.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length <= 3
                        && !prefix.EndsWith('.') && !prefix.EndsWith('!') && !prefix.EndsWith('?'))
                    {
                        changes.Add(new IndexedWindowTextChange(
                            currentIndex,
                            CreateChange(current, current.Text, isNewBlock: true)));
                    }
                    else
                    {
                        AddExtension(previous.Text, current, currentIndex, changes);
                    }
                }

                break;
            }
        }
    }

    private void MatchExpandedAggregates(
        WindowTextSnapshot snapshot,
        bool[] previousMatched,
        bool[] currentMatched)
    {
        for (var previousIndex = 0; previousIndex < _previous.Count; previousIndex++)
        {
            var previous = _previous[previousIndex];
            if (previousMatched[previousIndex] || !previous.IsAggregate)
            {
                continue;
            }

            var matchedAny = false;
            for (var currentIndex = 0; currentIndex < snapshot.Blocks.Count; currentIndex++)
            {
                if (currentMatched[currentIndex])
                {
                    continue;
                }

                var currentText = snapshot.Blocks[currentIndex].Text.Trim();
                if (ConversationMessageKey.IsKnown(previous.Key)
                    && previous.Key != snapshot.Blocks[currentIndex].Key) continue;
                if (currentText.Split(
                        (char[]?)null,
                        StringSplitOptions.RemoveEmptyEntries).Length < 3
                    || !previous.Text.Contains(currentText, StringComparison.Ordinal))
                {
                    continue;
                }

                currentMatched[currentIndex] = true;
                matchedAny = true;
            }

            if (matchedAny)
            {
                previousMatched[previousIndex] = true;
            }
        }
    }

    private static void AddExtension(
        string previous,
        WindowTextBlock current,
        int currentIndex,
        List<IndexedWindowTextChange> changes)
    {
        if (string.Equals(previous, current.Text, StringComparison.Ordinal)
            || !current.Text.StartsWith(previous, StringComparison.Ordinal))
        {
            return;
        }

        var extension = current.Text[previous.Length..];
        if (extension.Length == 0)
        {
            return;
        }

        var startsAtBoundary = previous.Length == 0
                               || char.IsWhiteSpace(extension[0])
                               || char.IsWhiteSpace(previous[^1])
                               || previous[^1] is '.' or '!' or '?' or ':' or ';';
        changes.Add(
            new IndexedWindowTextChange(
                currentIndex,
                CreateChange(
                    current,
                    extension,
                    isNewBlock: false,
                    startsAtBoundary: startsAtBoundary)));
    }

    private static void AddStableElementChange(
        WindowTextBlock previousBlock,
        WindowTextBlock current,
        int currentIndex,
        List<IndexedWindowTextChange> changes)
    {
        if (ConversationMessageKey.IsKnown(current.Key) && current.IsFinalResponse)
        {
            if (current.Text != previousBlock.Text || (current.IsConfirmedFinalHandoff && !previousBlock.IsConfirmedFinalHandoff))
                changes.Add(new IndexedWindowTextChange(currentIndex, CreateChange(current, current.Text, isNewBlock: true)));
            return;
        }
        if ((current.IsCompletedAggregate && !previousBlock.IsCompletedAggregate)
            || (current.IsFinalResponse && !previousBlock.IsFinalResponse))
        {
            changes.Add(new IndexedWindowTextChange(
                currentIndex, CreateChange(current, current.Text, isNewBlock: true)));
            return;
        }

        var previous = previousBlock.Text;
        if (current.Text.StartsWith(previous, StringComparison.Ordinal))
        {
            AddExtension(previous, current, currentIndex, changes);
            return;
        }

        var replacement = current.Text.Trim();
        if (replacement.Length > 0
            && !previous.StartsWith(current.Text, StringComparison.Ordinal))
        {
            changes.Add(
                new IndexedWindowTextChange(
                    currentIndex,
                    CreateChange(
                        current,
                        replacement,
                        isNewBlock: true,
                        isReplacement: true)));
        }
    }

    private static WindowTextChange CreateChange(
        WindowTextBlock block,
        string text,
        bool isNewBlock,
        bool startsAtBoundary = true,
        bool isReplacement = false) =>
        new(
            text,
            isNewBlock,
            startsAtBoundary,
            block.Key,
            block.ContainerKey,
            block.Order,
            isReplacement,
            block.IsStatus,
            GroupKey: block.GroupKey,
            IsCompletedAggregate: block.IsCompletedAggregate,
            IsFinalResponse: block.IsFinalResponse,
            IsConfirmedFinalHandoff: block.IsConfirmedFinalHandoff);

    private readonly record struct IndexedWindowTextChange(
        int Index,
        WindowTextChange Change);
}
