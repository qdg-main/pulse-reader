namespace PulseReader.Monitoring;

internal sealed class ConsolidatedTextFilter
{
    private static readonly TimeSpan StateLifetime = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan CrossContainerLifetime = TimeSpan.FromSeconds(5);
    private const int MinimumCrossContainerWords = 3;
    private const int MaximumContainers = 64;

    private readonly WindowTextFingerprinter _fingerprinter;
    private readonly Dictionary<string, ContainerState> _states = new(StringComparer.Ordinal);

    public ConsolidatedTextFilter(WindowTextFingerprinter fingerprinter)
    {
        _fingerprinter = fingerprinter;
    }

    public IReadOnlyList<WindowTextChange> Filter(
        IReadOnlyList<WindowTextChange> changes,
        DateTimeOffset now)
    {
        Prune(now);
        var ready = new List<WindowTextChange>();
        foreach (var change in changes)
        {
            if (string.IsNullOrEmpty(change.ContainerKey) || change.IsReplacement)
            {
                ready.Add(change);
                continue;
            }

            var tokens = _fingerprinter.Tokenize(change.Text);
            var wordHashes = _fingerprinter.Create(change.Text).WordHashes;
            var nearDuplicateState = change.IsNewBlock && change.IsProvisional
                ? _states
                    .Where(pair => !string.Equals(
                                       pair.Key,
                                       change.ContainerKey,
                                       StringComparison.Ordinal)
                                   && now - pair.Value.LastChangedAt
                                   <= CrossContainerLifetime
                                   && AreNearDuplicates(
                                       wordHashes,
                                       pair.Value.WordHashes))
                    .OrderByDescending(pair => pair.Value.WordHashes.Count)
                    .Select(pair => pair.Value)
                    .FirstOrDefault()
                : null;
            if (nearDuplicateState is not null)
            {
                _states[change.ContainerKey] = new ContainerState(wordHashes.ToList(), now);
                continue;
            }

            var crossContainerMatch = change.IsNewBlock
                ? _states
                    .Where(pair => !string.Equals(
                                       pair.Key,
                                       change.ContainerKey,
                                       StringComparison.Ordinal)
                                   && now - pair.Value.LastChangedAt
                                   <= CrossContainerLifetime)
                    .Select(pair => new
                    {
                        State = pair.Value,
                        MatchedWordCount = FindRedrawPrefix(
                            wordHashes,
                            pair.Value.WordHashes)
                    })
                    .Where(match => match.MatchedWordCount >= MinimumCrossContainerWords)
                    .OrderByDescending(match => match.MatchedWordCount)
                    .FirstOrDefault()
                : null;
            if (crossContainerMatch is not null)
            {
                var matchedWordCount = crossContainerMatch.MatchedWordCount;
                _states[change.ContainerKey] = new ContainerState(wordHashes.ToList(), now);
                if (wordHashes.Count == matchedWordCount)
                {
                    continue;
                }

                var suffixStart = tokens[matchedWordCount].Start;
                var suffix = change.Text[suffixStart..].TrimStart();
                if (suffix.Length > 0)
                {
                    ready.Add(
                        change with
                        {
                            Text = suffix,
                            IsNewBlock = false,
                            StartsAtBoundary = true
                        });
                }

                continue;
            }

            if (!_states.TryGetValue(change.ContainerKey, out var state))
            {
                _states[change.ContainerKey] = new ContainerState(
                    wordHashes.ToList(),
                    now);
                ready.Add(change);
                continue;
            }

            if (change.IsNewBlock && StartsWith(wordHashes, state.WordHashes))
            {
                if (wordHashes.Count == state.WordHashes.Count)
                {
                    state.LastChangedAt = now;
                    continue;
                }

                var suffixStart = tokens[state.WordHashes.Count].Start;
                var suffix = change.Text[suffixStart..].TrimStart();
                state.WordHashes = wordHashes.ToList();
                state.LastChangedAt = now;
                if (suffix.Length > 0)
                {
                    ready.Add(change with { Text = suffix });
                }

                continue;
            }

            if (change.IsNewBlock && StartsWith(state.WordHashes, wordHashes))
            {
                state.LastChangedAt = now;
                continue;
            }

            state.WordHashes.AddRange(wordHashes);
            state.LastChangedAt = now;
            if (state.WordHashes.Count > 2048)
            {
                state.WordHashes.RemoveRange(0, state.WordHashes.Count - 2048);
            }

            ready.Add(change);
        }

        while (_states.Count > MaximumContainers)
        {
            var oldest = _states.MinBy(pair => pair.Value.LastChangedAt);
            _states.Remove(oldest.Key);
        }

        return ready;
    }

    private static int FindRedrawPrefix(
        IReadOnlyList<string> current,
        IReadOnlyList<string> previous)
    {
        var maximumLeadingMarkers = Math.Min(
            2,
            Math.Max(0, previous.Count - MinimumCrossContainerWords));
        for (var previousStart = 0;
             previousStart <= maximumLeadingMarkers;
             previousStart++)
        {
            var overlap = previous.Count - previousStart;
            if (overlap < MinimumCrossContainerWords || current.Count < overlap)
            {
                continue;
            }

            var matches = true;
            for (var index = 0; index < overlap; index++)
            {
                if (!string.Equals(
                        current[index],
                        previous[previousStart + index],
                        StringComparison.Ordinal))
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return overlap;
            }
        }

        return 0;
    }

    private static bool AreNearDuplicates(
        IReadOnlyList<string> left,
        IReadOnlyList<string> right)
    {
        var shortest = Math.Min(left.Count, right.Count);
        if (shortest < 6 || Math.Abs(left.Count - right.Count) > 2)
        {
            return false;
        }

        var prefix = 0;
        while (prefix < shortest
               && string.Equals(left[prefix], right[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < shortest - prefix
               && string.Equals(
                   left[left.Count - suffix - 1],
                   right[right.Count - suffix - 1],
                   StringComparison.Ordinal))
        {
            suffix++;
        }

        return prefix + suffix >= shortest - 2;
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var pair in _states.ToArray())
        {
            if (now - pair.Value.LastChangedAt >= StateLifetime)
            {
                _states.Remove(pair.Key);
            }
        }
    }

    private static bool StartsWith(
        IReadOnlyList<string> value,
        IReadOnlyList<string> prefix)
    {
        if (prefix.Count > value.Count)
        {
            return false;
        }

        for (var index = 0; index < prefix.Count; index++)
        {
            if (!string.Equals(value[index], prefix[index], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private sealed class ContainerState(
        List<string> wordHashes,
        DateTimeOffset lastChangedAt)
    {
        public List<string> WordHashes { get; set; } = wordHashes;

        public DateTimeOffset LastChangedAt { get; set; } = lastChangedAt;
    }
}
