namespace PulseReader.Monitoring;

internal sealed class VolatileTextChangeFilter
{
    internal static readonly TimeSpan SettlementDelay = TimeSpan.FromMilliseconds(2200);
    private static readonly TimeSpan ReplacementSequenceWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan VolatileLifetime = TimeSpan.FromSeconds(30);

    private readonly Dictionary<string, ReplacementState> _states = new(StringComparer.Ordinal);

    public IReadOnlyList<WindowTextChange> Filter(
        IReadOnlyList<WindowTextChange> changes,
        IReadOnlySet<string> currentKeys,
        DateTimeOffset now, string? feedTail = null)
    {
        Prune(now);
        var ready = new List<WindowTextChange>();
        foreach (var pair in _states.ToArray())
        {
            if (!pair.Value.Volatile && !currentKeys.Contains(pair.Key))
            {
                _states.Remove(pair.Key);
            }
            else if (feedTail is not null && pair.Key != feedTail && pair.Value.Pending is { } earlier)
            {
                // A following row closes the previous short message. Release
                // it first so a longer arrival cannot overtake it.
                ready.Add(earlier);
                _states.Remove(pair.Key);
            }
        }

        foreach (var change in changes)
        {
            if (feedTail is not null && change.Key != feedTail)
            {
                ready.Add(change);
                continue;
            }
            // Recognized conversation adapters supply stable, semantic message
            // identities. Their append-only token fragments are not volatile
            // status labels; waiting for quiet here starves continuous streams.
            if (ConversationMessageKey.IsKnown(change.Key) && !change.IsReplacement && !_states.ContainsKey(change.Key))
            {
                ready.Add(change);
                continue;
            }
            if (string.IsNullOrEmpty(change.Key))
            {
                ready.Add(change);
                continue;
            }

            if (_states.TryGetValue(change.Key, out var state))
            {
                if (state.Volatile)
                {
                    _states[change.Key] = state with { LastChangedAt = now };
                    continue;
                }

                if (change.IsReplacement
                    && now - state.LastChangedAt < ReplacementSequenceWindow)
                {
                    _states[change.Key] = state with
                    {
                        Pending = null,
                        LastChangedAt = now,
                        Volatile = true
                    };
                    continue;
                }

                if (!change.IsReplacement && state.Pending is { } pending)
                {
                    _states[change.Key] = state with
                    {
                        Pending = pending with
                        {
                            Text = pending.Text + change.Text,
                            StartsAtBoundary = pending.StartsAtBoundary
                                               || change.StartsAtBoundary
                        },
                        LastChangedAt = now
                    };
                    continue;
                }

                _states.Remove(change.Key);
            }

            if (change.IsReplacement || IsShortUnpunctuated(change.Text))
            {
                _states[change.Key] = new ReplacementState(change, now, Volatile: false);
            }
            else
            {
                ready.Add(change);
            }
        }

        ready.AddRange(TakeSettled(now));
        return ready;
    }

    public IReadOnlyList<WindowTextChange> TakeSettled(DateTimeOffset now)
    {
        var ready = new List<WindowTextChange>();
        foreach (var pair in _states.ToArray())
        {
            var state = pair.Value;
            if (!state.Volatile
                && state.Pending is { } pending
                && now - state.LastChangedAt >= SettlementDelay)
            {
                ready.Add(pending);
                _states.Remove(pair.Key);
            }
        }

        return ready;
    }

    public TimeSpan? TimeUntilNextSettlement(DateTimeOffset now)
    {
        var remaining = _states.Values
            .Where(state => !state.Volatile && state.Pending is not null)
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
        foreach (var pair in _states.ToArray())
        {
            if (pair.Value.Volatile && now - pair.Value.LastChangedAt >= VolatileLifetime)
            {
                _states.Remove(pair.Key);
            }
        }
    }

    private static bool IsShortUnpunctuated(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0
            || trimmed.EndsWith('.')
            || trimmed.EndsWith('!')
            || trimmed.EndsWith('?'))
        {
            return false;
        }

        return trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length <= 3;
    }

    private sealed record ReplacementState(
        WindowTextChange? Pending,
        DateTimeOffset LastChangedAt,
        bool Volatile);
}
