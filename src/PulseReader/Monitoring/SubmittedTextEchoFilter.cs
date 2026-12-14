namespace PulseReader.Monitoring;

internal sealed class SubmittedTextEchoFilter
{
    internal static readonly TimeSpan CandidateLifetime = TimeSpan.FromSeconds(45);
    private const int MaximumCandidates = 24;
    private const int MaximumCombinedChanges = 16;

    private readonly WindowTextFingerprinter _fingerprinter;
    private readonly Dictionary<string, WindowTextFingerprint> _previousEditable =
        new(StringComparer.Ordinal);
    private readonly List<SubmissionCandidate> _candidates = [];
    private bool _submissionObserved;

    public SubmittedTextEchoFilter(WindowTextFingerprinter fingerprinter)
    {
        _fingerprinter = fingerprinter;
    }

    public void EstablishBaseline(WindowTextSnapshot snapshot, DateTimeOffset now)
    {
        SubmissionDetected = false;
        _submissionObserved = false;
        _previousEditable.Clear();
        foreach (var fingerprint in snapshot.EditableTextFingerprints)
        {
            _previousEditable[fingerprint.Hash] = fingerprint;
        }

        Prune(now);
    }

    public bool SubmissionDetected { get; private set; }

    public void Observe(
        IReadOnlyList<WindowTextFingerprint> fingerprints,
        DateTimeOffset now)
    {
        Prune(now);
        var current = new Dictionary<string, WindowTextFingerprint>(StringComparer.Ordinal);
        foreach (var fingerprint in fingerprints)
        {
            // Multiple editable nodes can expose the same normalized draft.
            // Track content presence, as EstablishBaseline does, rather than node count.
            current[fingerprint.Hash] = fingerprint;
        }
        foreach (var previous in _previousEditable.Values)
        {
            if (!current.ContainsKey(previous.Hash) && previous.WordCount > 0)
            {
                _submissionObserved |= current.Count == 0;
                _candidates.RemoveAll(candidate => candidate.Fingerprint.Hash == previous.Hash);
                _candidates.Add(new SubmissionCandidate(previous, now + CandidateLifetime));
            }
        }

        _previousEditable.Clear();
        foreach (var fingerprint in current.Values)
        {
            _previousEditable[fingerprint.Hash] = fingerprint;
        }

        while (_candidates.Count > MaximumCandidates)
        {
            _candidates.RemoveAt(0);
        }
    }

    public IReadOnlyList<WindowTextChange> Filter(
        WindowTextSnapshot snapshot,
        IReadOnlyList<WindowTextChange> changes,
        DateTimeOffset now)
    {
        SubmissionDetected = ConsumeSubmissionObservation();
        Observe(snapshot.EditableTextFingerprints, now);
        SubmissionDetected |= ConsumeSubmissionObservation();

        if (_candidates.Count == 0 || changes.Count == 0)
        {
            return changes;
        }

        var suppressed = new bool[changes.Count];
        for (var start = 0; start < changes.Count; start++)
        {
            if (suppressed[start])
            {
                continue;
            }

            var combinedWords = new List<string>();
            for (var end = start;
                 end < changes.Count && end < start + MaximumCombinedChanges;
                 end++)
            {
                if (snapshot.IsGenericFeed && changes[end].Key != changes[start].Key) break;
                combinedWords.AddRange(_fingerprinter.Create(changes[end].Text).WordHashes);
                var candidateIndex = _candidates.FindIndex(
                    candidate => candidate.Fingerprint.WordHashes.SequenceEqual(combinedWords));
                if (candidateIndex >= 0)
                {
                    for (var index = start; index <= end; index++)
                    {
                        suppressed[index] = true;
                    }

                    _candidates.RemoveAt(candidateIndex);
                    SubmissionDetected = true;
                    break;
                }

                if (_candidates.All(
                        candidate => !StartsWith(candidate.Fingerprint.WordHashes, combinedWords)))
                {
                    break;
                }
            }
        }

        return changes.Where((_, index) => !suppressed[index]).ToArray();
    }

    private bool ConsumeSubmissionObservation()
    {
        var observed = _submissionObserved;
        _submissionObserved = false;
        return observed;
    }

    private void Prune(DateTimeOffset now) =>
        _candidates.RemoveAll(candidate => candidate.ExpiresAt <= now);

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

    private sealed record SubmissionCandidate(
        WindowTextFingerprint Fingerprint,
        DateTimeOffset ExpiresAt);
}
