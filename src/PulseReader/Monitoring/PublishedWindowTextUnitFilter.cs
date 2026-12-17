namespace PulseReader.Monitoring;

internal sealed class PublishedWindowTextUnitFilter
{
    private static readonly TimeSpan DuplicateLifetime = TimeSpan.FromSeconds(2);
    private const int MinimumWords = 3;
    private const int MaximumRecentUnits = 64;
    private const int MaximumResponseCycleUnits = 512;

    private readonly WindowTextFingerprinter _fingerprinter;
    private readonly Dictionary<string, DateTimeOffset> _lastPublishedAt =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _publishedWords = new(StringComparer.Ordinal);
    private bool _responseCycleActive;

    public PublishedWindowTextUnitFilter(WindowTextFingerprinter fingerprinter)
    {
        _fingerprinter = fingerprinter;
    }

    public void StartResponseCycle()
    {
        _responseCycleActive = true;
        _lastPublishedAt.Clear();
        _publishedWords.Clear();
    }

    public IReadOnlyList<string> Filter(
        IReadOnlyList<string> units,
        DateTimeOffset now)
    {
        if (units.Count == 0)
        {
            return units;
        }

        foreach (var expired in _responseCycleActive
                     ? Array.Empty<string>()
                     : _lastPublishedAt
                         .Where(pair => now - pair.Value > DuplicateLifetime)
                         .Select(pair => pair.Key)
                         .ToArray())
        {
            _lastPublishedAt.Remove(expired);
            _publishedWords.Remove(expired);
        }

        var rememberedBeforeThisBatch = new HashSet<string>(
            _lastPublishedAt.Keys,
            StringComparer.Ordinal);
        var ready = new List<string>(units.Count);
        var observed = new List<string>(units.Count);
        foreach (var unit in units)
        {
            var fingerprint = _fingerprinter.Create(unit);
            if (fingerprint.WordCount == 0)
            {
                continue;
            }

            var trimmed = unit.Trim();
            if (_responseCycleActive
                && fingerprint.WordCount >= 8
                && char.IsLower(trimmed[0])
                && _publishedWords.Values.Any(previous =>
                    previous.Count > fingerprint.WordCount
                    && previous.Count - fingerprint.WordCount <= 2
                    && WindowTextChangePolicy.FindSequence(previous, fingerprint.WordHashes)
                       == previous.Count - fingerprint.WordCount))
            {
                continue;
            }
            if (_responseCycleActive
                && fingerprint.WordCount == 1
                && trimmed.Length <= 2
                && trimmed.All(char.IsLower))
            {
                continue;
            }

            var minimumWords = _responseCycleActive ? 2 : MinimumWords;
            if (fingerprint.WordCount < minimumWords)
            {
                ready.Add(unit);
                continue;
            }

            observed.Add(fingerprint.Hash);
            _publishedWords[fingerprint.Hash] = fingerprint.WordHashes;
            if (!rememberedBeforeThisBatch.Contains(fingerprint.Hash))
            {
                ready.Add(unit);
            }
        }

        foreach (var hash in observed)
        {
            _lastPublishedAt[hash] = now;
        }

        var maximumRememberedUnits = _responseCycleActive
            ? MaximumResponseCycleUnits
            : MaximumRecentUnits;
        if (_lastPublishedAt.Count > maximumRememberedUnits)
        {
            foreach (var excess in _lastPublishedAt
                         .OrderByDescending(pair => pair.Value)
                         .Skip(maximumRememberedUnits)
                         .Select(pair => pair.Key)
                         .ToArray())
            {
                _lastPublishedAt.Remove(excess);
                _publishedWords.Remove(excess);
            }
        }

        return ready;
    }
}
