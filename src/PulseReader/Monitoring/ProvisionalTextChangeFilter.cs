namespace PulseReader.Monitoring;

internal sealed class ProvisionalTextChangeFilter
{
    internal static readonly TimeSpan SettlementDelay = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan PendingLifetime = TimeSpan.FromSeconds(10);

    private readonly WindowTextFingerprinter _fingerprinter;
    private readonly Dictionary<string, PendingState> _pending = new(StringComparer.Ordinal);
    private readonly List<SequencedChange> _deferred = [];
    private long _nextSequence;

    public ProvisionalTextChangeFilter(WindowTextFingerprinter fingerprinter)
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
            var wordHashes = _fingerprinter.Create(change.Text).WordHashes;
            if (change.IsProvisional)
            {
                if (_pending.TryGetValue(change.ContainerKey, out var existing))
                {
                    var combined = existing.Change with
                    {
                        Text = WindowTextChangePolicy.Join(existing.Change.Text, change.Text)
                    };
                    _pending[change.ContainerKey] = new PendingState(
                        combined,
                        _fingerprinter.Create(combined.Text).WordHashes,
                        now,
                        existing.Sequence);
                }
                else
                {
                    _pending[change.ContainerKey] = new PendingState(
                        change,
                        wordHashes,
                        now,
                        _nextSequence++);
                }

                continue;
            }

            long? matchedSequence = null;
            foreach (var pair in _pending.ToArray())
            {
                if (pair.Value.WordHashes.Count < 3)
                {
                    continue;
                }

                var pendingInCurrent = WindowTextChangePolicy.FindSequence(
                    wordHashes,
                    pair.Value.WordHashes);
                var currentInPending = WindowTextChangePolicy.FindSequence(
                    pair.Value.WordHashes,
                    wordHashes);
                if (pendingInCurrent >= 0
                    || currentInPending >= 0
                    || IsNearCompleteRedraw(pair.Value.WordHashes, wordHashes)
                    || IsNearCompleteRedraw(wordHashes, pair.Value.WordHashes))
                {
                    matchedSequence = matchedSequence is null
                        ? pair.Value.Sequence
                        : Math.Min(matchedSequence.Value, pair.Value.Sequence);
                    _pending.Remove(pair.Key);
                }
            }

            if (_pending.Count > 0 || _deferred.Count > 0 || matchedSequence is not null)
            {
                _deferred.Add(
                    new SequencedChange(
                        matchedSequence ?? _nextSequence++,
                        change));
            }
            else
            {
                ready.Add(change);
            }
        }

        ready.AddRange(TakeSettled(now));
        return ready;
    }

    private static bool IsNearCompleteRedraw(
        IReadOnlyList<string> provisional,
        IReadOnlyList<string> completed)
    {
        if (provisional.Count < 4 || completed.Count < provisional.Count - 2)
        {
            return false;
        }

        var requiredRun = Math.Max(3, provisional.Count - 2);
        for (var provisionalStart = 0;
             provisionalStart <= provisional.Count - requiredRun;
             provisionalStart++)
        {
            for (var completedStart = 0;
                 completedStart <= completed.Count - requiredRun;
                 completedStart++)
            {
                var matches = true;
                for (var offset = 0; offset < requiredRun; offset++)
                {
                    if (!string.Equals(
                            provisional[provisionalStart + offset],
                            completed[completedStart + offset],
                            StringComparison.Ordinal))
                    {
                        matches = false;
                        break;
                    }
                }

                if (matches)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public IReadOnlyList<WindowTextChange> TakeSettled(DateTimeOffset now)
    {
        var ready = new List<WindowTextChange>();
        foreach (var pair in _pending.ToArray())
        {
            if (now - pair.Value.LastChangedAt < SettlementDelay)
            {
                continue;
            }

            _deferred.Add(
                new SequencedChange(
                    pair.Value.Sequence,
                    pair.Value.Change));
            _pending.Remove(pair.Key);
        }

        if (_pending.Count == 0 && _deferred.Count > 0)
        {
            ready.AddRange(
                _deferred
                    .OrderBy(value => value.Sequence)
                    .Select(value => value.Change));
            _deferred.Clear();
        }

        return ready;
    }

    public TimeSpan? TimeUntilNextSettlement(DateTimeOffset now)
    {
        var remaining = _pending.Values
            .Select(state => SettlementDelay - (now - state.LastChangedAt))
            .DefaultIfEmpty(TimeSpan.MaxValue)
            .Min();
        return remaining == TimeSpan.MaxValue
            ? null
            : remaining <= TimeSpan.Zero
                ? TimeSpan.Zero
                : remaining;
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var pair in _pending.ToArray())
        {
            if (now - pair.Value.LastChangedAt >= PendingLifetime)
            {
                _pending.Remove(pair.Key);
            }
        }
    }

    private sealed record PendingState(
        WindowTextChange Change,
        IReadOnlyList<string> WordHashes,
        DateTimeOffset LastChangedAt,
        long Sequence);

    private readonly record struct SequencedChange(
        long Sequence,
        WindowTextChange Change);
}
