namespace PulseReader.Monitoring;

internal sealed class WindowTextChangePolicy
{
    private readonly WindowTextFingerprinter _fingerprinter;
    private readonly SubmittedTextEchoFilter _echoFilter;
    private VolatileTextChangeFilter _volatileFilter = new();
    private ProvisionalTextChangeFilter _provisionalFilter;
    private ConsolidatedTextFilter _consolidatedFilter;
    private string _responseCycleKey = "";
    private bool _genericFeed;
    private readonly CodexFinalResponseGate _codexFinalGate = new();
    private readonly CodexThoughtSettlementFilter? _codexThoughtSettlement;

    public WindowTextChangePolicy(WindowTextFingerprinter fingerprinter, bool settleCodexThoughts = false)
    {
        _fingerprinter = fingerprinter;
        _echoFilter = new SubmittedTextEchoFilter(fingerprinter);
        _provisionalFilter = new ProvisionalTextChangeFilter(fingerprinter);
        _consolidatedFilter = new ConsolidatedTextFilter(fingerprinter);
        if (settleCodexThoughts) _codexThoughtSettlement = new CodexThoughtSettlementFilter(fingerprinter);
    }

    public void EstablishBaseline(WindowTextSnapshot snapshot, DateTimeOffset now)
    {
        _responseCycleKey = snapshot.ResponseCycleKey;
        _echoFilter.EstablishBaseline(snapshot, now);
        _codexFinalGate.EstablishBaseline(snapshot);
        _codexThoughtSettlement?.EstablishBaseline(snapshot, now);
    }

    internal bool StartsNewResponse(WindowTextSnapshot snapshot) =>
        snapshot.ResponseCycleKey.Length > 0 && snapshot.ResponseCycleKey != _responseCycleKey;

    public bool ResponseCycleStarted { get; private set; }

    public void ObserveEditableFingerprints(
        IReadOnlyList<WindowTextFingerprint> fingerprints,
        DateTimeOffset now) =>
        _echoFilter.Observe(fingerprints, now);

    public IReadOnlyList<WindowTextChange> Process(
        WindowTextSnapshot snapshot,
        IReadOnlyList<WindowTextChange> changes,
        DateTimeOffset now)
    {
        ResponseCycleStarted = false;
        _genericFeed = snapshot.IsGenericFeed;
        var coalesced = CoalesceContentGroups(CoalesceSiblingFragments(changes));
        var withoutEcho = _echoFilter.Filter(snapshot, coalesced, now);
        if (_genericFeed)
        {
            // Submitting a post must not reset another speaker's pending
            // message. The adapter already validated all row identities.
            return _volatileFilter.Filter(withoutEcho, snapshot.Blocks.Select(block => block.Key)
                .ToHashSet(StringComparer.Ordinal), now, snapshot.Blocks.LastOrDefault()?.Key);
        }
        var suppressedEchoChanges = coalesced.Except(withoutEcho).ToArray();
        // In a recognized conversation the turn identity is authoritative.
        // Editable nodes can disappear/reappear during layout changes, after
        // the actual submission. Treating that as another turn loses a final
        // response waiting in the settlement gate. Unkeyed streams retain
        // the editable-submission heuristic.
        ResponseCycleStarted = snapshot.ResponseCycleKey.Length == 0 && _echoFilter.SubmissionDetected;
        if (StartsNewResponse(snapshot))
        {
            ResponseCycleStarted = true;
            _responseCycleKey = snapshot.ResponseCycleKey;
        }
        if (ResponseCycleStarted)
        {
            _codexFinalGate.Reset();
            _codexThoughtSettlement?.Reset();
        }
        _codexThoughtSettlement?.SuppressEchoChanges(snapshot, suppressedEchoChanges);
        withoutEcho = _codexFinalGate.Observe(withoutEcho, now);
        var completed = withoutEcho.Where(change => change.IsFinalResponse).ToArray();
        if (ResponseCycleStarted || completed.Length > 0)
        {
            _volatileFilter = new VolatileTextChangeFilter();
            _provisionalFilter = new ProvisionalTextChangeFilter(_fingerprinter);
            _consolidatedFilter = new ConsolidatedTextFilter(_fingerprinter);
        }
        if (completed.Length > 0)
        {
            _codexThoughtSettlement?.Reset();
            // Completion must reach the speech queue even when the final text
            // matches its draft. Pending draft fragments are now superseded.
            return completed;
        }
        if (_codexThoughtSettlement is not null)
            withoutEcho = _codexThoughtSettlement.Filter(snapshot, withoutEcho, now);
        var currentKeys = snapshot.Blocks.Select(block => block.Key).ToHashSet(StringComparer.Ordinal);
        currentKeys.UnionWith(
            withoutEcho
                .Where(change => !string.IsNullOrEmpty(change.Key))
                .Select(change => change.Key));
        var withoutVolatile = _volatileFilter.Filter(withoutEcho, currentKeys, now);
        var withoutProvisional = _provisionalFilter.Filter(withoutVolatile, now);
        var withoutAggregateDuplicates = RemoveAggregateStatusDuplicates(
            withoutProvisional,
            _fingerprinter);
        return RemoveCoveredFragments(_consolidatedFilter.Filter(withoutAggregateDuplicates, now));
    }

    internal IReadOnlyList<WindowTextChange> ConfirmPendingFinal() => _codexFinalGate.ConfirmPending();

    internal bool HasPendingFinal => _codexFinalGate.HasPending;

    public IReadOnlyList<WindowTextChange> TakeSettled(DateTimeOffset now)
    {
        if (_genericFeed) return _volatileFilter.TakeSettled(now);
        var final = _codexFinalGate.TakeReady(now);
        if (final.Count > 0)
        {
            _codexThoughtSettlement?.Reset();
            _volatileFilter = new VolatileTextChangeFilter();
            _provisionalFilter = new ProvisionalTextChangeFilter(_fingerprinter);
            _consolidatedFilter = new ConsolidatedTextFilter(_fingerprinter);
            return final;
        }
        var settled = _volatileFilter.TakeSettled(now)
            .Concat(_provisionalFilter.TakeSettled(now))
            .Concat(_codexThoughtSettlement?.TakeReady(now) ?? [])
            .ToArray();
        return RemoveCoveredFragments(_consolidatedFilter.Filter(settled, now));
    }

    internal IReadOnlyList<WindowTextChange> RemoveCoveredFragments(IReadOnlyList<WindowTextChange> changes)
    {
        var words = changes.Select(change => _fingerprinter.Create(change.Text).WordHashes).ToArray();
        return changes.Where((change, index) => !changes.Where((other, otherIndex) =>
            otherIndex != index
            && !string.IsNullOrEmpty(change.GroupKey)
            && change.GroupKey == other.GroupKey
            && (!change.IsNewBlock || change.IsProvisional || other.IsProvisional)
            && words[index].Count >= 8
            && words[otherIndex].Count > words[index].Count
            && words[otherIndex].Count - words[index].Count <= 2
            && FindSequence(words[otherIndex], words[index]) >= 0).Any()).ToArray();
    }

    public TimeSpan? TimeUntilNextSettlement(DateTimeOffset now)
    {
        var waits = new[]
        {
            _volatileFilter.TimeUntilNextSettlement(now),
            _provisionalFilter.TimeUntilNextSettlement(now),
            _codexFinalGate.TimeUntilReady(now),
            _codexThoughtSettlement?.TimeUntilNextSettlement(now)
        }.OfType<TimeSpan>().ToArray();
        return waits.Length == 0 ? null : waits.Min();
    }

    internal static IReadOnlyList<WindowTextChange> CoalesceSiblingFragments(
        IReadOnlyList<WindowTextChange> changes)
    {
        if (changes.Count < 2)
        {
            return changes;
        }

        var result = new List<WindowTextChange>();
        for (var index = 0; index < changes.Count; index++)
        {
            var first = changes[index];
            if (!CanCoalesce(first))
            {
                result.Add(first);
                continue;
            }

            var text = first.Text.Trim();
            var lastOrder = first.Order;
            var end = index;
            while (end + 1 < changes.Count)
            {
                var next = changes[end + 1];
                if (!CanCoalesce(next)
                    || !string.Equals(
                        first.ContainerKey,
                        next.ContainerKey,
                        StringComparison.Ordinal)
                    || next.Order < lastOrder)
                {
                    break;
                }

                text = Join(text, next.Text.Trim());
                lastOrder = next.Order;
                end++;
            }

            result.Add(first with { Text = text, IsProvisional = end > index });
            index = end;
        }

        return result;
    }

    internal static IReadOnlyList<WindowTextChange> CoalesceContentGroups(
        IReadOnlyList<WindowTextChange> changes)
    {
        if (changes.Count < 2)
        {
            return changes;
        }

        var result = new List<WindowTextChange>();
        for (var index = 0; index < changes.Count; index++)
        {
            var first = changes[index];
            if (!CanCoalesceContentGroup(first))
            {
                result.Add(first);
                continue;
            }

            var text = first.Text.Trim();
            var provisional = first.IsProvisional;
            var lastOrder = first.Order;
            var previousContainer = first.ContainerKey;
            var end = index;
            while (end + 1 < changes.Count)
            {
                var next = changes[end + 1];
                if (!CanCoalesceContentGroup(next)
                    || !string.Equals(first.GroupKey, next.GroupKey, StringComparison.Ordinal)
                    || next.Order < lastOrder)
                {
                    break;
                }

                text = string.Equals(previousContainer, next.ContainerKey, StringComparison.Ordinal)
                    ? Join(text, next.Text.Trim())
                    : string.Concat(text, Environment.NewLine, next.Text.Trim());
                provisional |= next.IsProvisional;
                previousContainer = next.ContainerKey;
                lastOrder = next.Order;
                end++;
            }

            result.Add(
                first with
                {
                    Text = text,
                    ContainerKey = first.GroupKey,
                    IsProvisional = provisional
                });
            index = end;
        }

        return result;
    }

    private static bool CanCoalesceContentGroup(WindowTextChange change) =>
        change.IsNewBlock
        && !change.IsCompletedAggregate
        && !change.IsReplacement
        && !change.IsStatus
        && !string.IsNullOrEmpty(change.GroupKey);

    private static bool CanCoalesce(WindowTextChange change) =>
        change.IsNewBlock
        && !change.IsCompletedAggregate
        && !change.IsReplacement
        && !change.IsStatus
        && !string.IsNullOrEmpty(change.ContainerKey);

    internal static string Join(string left, string right)
    {
        if (left.Length == 0)
        {
            return right;
        }

        if (right.Length == 0)
        {
            return left;
        }

        return right[0] is '.' or ',' or '!' or '?' or ':' or ';' or ')' or ']' or '}'
            ? left + right
            : $"{left} {right}";
    }

    internal static IReadOnlyList<WindowTextChange> RemoveAggregateStatusDuplicates(
        IReadOnlyList<WindowTextChange> changes,
        WindowTextFingerprinter fingerprinter)
    {
        if (changes.Count < 2)
        {
            return changes;
        }

        var fingerprints = changes
            .Select(change => fingerprinter.Create(change.Text).WordHashes)
            .ToArray();
        var suppressed = new bool[changes.Count];
        for (var candidateIndex = 0; candidateIndex < changes.Count; candidateIndex++)
        {
            if (!changes[candidateIndex].IsStatus
                || fingerprints[candidateIndex].Count < 8)
            {
                continue;
            }

            var covered = new bool[fingerprints[candidateIndex].Count];
            for (var otherIndex = 0; otherIndex < changes.Count; otherIndex++)
            {
                if (otherIndex == candidateIndex
                    || changes[otherIndex].IsStatus
                    || fingerprints[otherIndex].Count < 3)
                {
                    continue;
                }

                var matchAt = FindSequence(
                    fingerprints[candidateIndex],
                    fingerprints[otherIndex]);
                if (matchAt < 0)
                {
                    continue;
                }

                for (var word = matchAt;
                     word < matchAt + fingerprints[otherIndex].Count;
                     word++)
                {
                    covered[word] = true;
                }
            }

            if (covered.Count(value => value)
                >= Math.Ceiling(fingerprints[candidateIndex].Count * 0.6))
            {
                suppressed[candidateIndex] = true;
            }
        }

        return changes.Where((_, index) => !suppressed[index]).ToArray();
    }

    internal static int FindSequence(
        IReadOnlyList<string> value,
        IReadOnlyList<string> sequence)
    {
        if (sequence.Count == 0 || sequence.Count > value.Count)
        {
            return -1;
        }

        for (var start = 0; start <= value.Count - sequence.Count; start++)
        {
            var matches = true;
            for (var offset = 0; offset < sequence.Count; offset++)
            {
                if (!string.Equals(
                        value[start + offset],
                        sequence[offset],
                        StringComparison.Ordinal))
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return start;
            }
        }

        return -1;
    }
}
