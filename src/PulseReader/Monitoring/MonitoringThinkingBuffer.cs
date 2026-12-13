namespace PulseReader.Monitoring;

internal sealed record MonitoringThinkingSnapshot(string TurnKey, string Text, bool Expanded, bool Retired);

internal sealed class MonitoringThinkingEventArgs(MonitoringThinkingSnapshot? snapshot, long contextVersion) : EventArgs
{
    public MonitoringThinkingSnapshot? Snapshot { get; } = snapshot;
    public long ContextVersion { get; } = contextVersion;
}

// Owned by the speech queue's lock. Retain the bounded snapshot at the last
// playback position so temporary clipping cannot move the cursor backwards.
internal sealed class MonitoringThinkingBuffer
{
    private string _text = "";
    private string[] _units = [];
    private string[] _atTake = [];
    private int _taken = -1;
    private bool _retry;
    private int _next;
    private bool _retired;
    public string TurnKey { get; private set; } = "";
    public long Version { get; private set; }
    public bool Enabled { get; private set; }
    public int PendingCount => Enabled ? Math.Max(0, _units.Length - _next) : 0;

    public bool Update(MonitoringThinkingSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            // An incomplete accessibility redraw is not a new turn. Suspend
            // eligibility but keep progress for when the same panel returns.
            if (Enabled) Version++;
            Enabled = false;
            return false;
        }
        if (snapshot.TurnKey != TurnKey)
        {
            Clear();
            TurnKey = snapshot.TurnKey;
        }
        _retired |= snapshot.Retired;
        var enabled = snapshot.Expanded && !_retired;
        if (Enabled != enabled) { Version++; Enabled = enabled; }
        if (_retired) { ResetProgress(); return false; }
        // Collapsed previews can stream much faster than speech. Split the
        // latest snapshot only when it becomes eligible, retaining our cursor.
        if (!enabled) return false;
        if (snapshot.Text.Length > MonitoringSpeechQueue.MaximumMonitoredQueueCharacters)
        {
            Clear();
            TurnKey = snapshot.TurnKey;
            _retired = true;
            return true;
        }
        if (_text != snapshot.Text)
        {
            var accumulator = new WindowTextAccumulator();
            accumulator.Append(new(snapshot.Text, true, true));
            var updated = accumulator.TakeCompletedUnits(flushIncomplete: false).ToArray();
            _next = ResumeIndex(updated);
            _units = updated;
            _text = snapshot.Text;
        }
        return false;
    }

    private int ResumeIndex(string[] updated)
    {
        if (_taken < 0) return 0;
        var consumed = _taken + 1;
        if (updated.AsSpan().StartsWith(_atTake.AsSpan(0, consumed)))
            return _retry ? _taken : consumed;

        // An insertion or deletion before the current sentence moves it.
        // A split or merge can instead leave just the next sentence intact.
        var current = UniquePosition(_atTake[_taken]);
        if (current >= 0) return _retry ? current : current + 1;
        if (consumed < _atTake.Length)
        {
            var unread = UniquePosition(_atTake[consumed]);
            if (unread >= 0) return unread;
        }

        // With no reliable match, leave ambiguous text silent. Preserve the
        // last known anchor in case a truncated snapshot is restored.
        return _units.Length > 0 && updated.AsSpan().StartsWith(_units) ? _next : updated.Length;

        int UniquePosition(string sentence)
        {
            var index = Array.IndexOf(updated, sentence);
            return index >= 0 && index == Array.LastIndexOf(updated, sentence)
                && Array.IndexOf(_atTake, sentence) == Array.LastIndexOf(_atTake, sentence) ? index : -1;
        }
    }

    public (string Text, int Index)? Take()
    {
        if (PendingCount == 0) return null;
        _atTake = _units;
        _taken = _next++;
        _retry = false;
        return (_units[_taken], _taken);
    }

    public void ReturnUnstarted(string key, int index)
    {
        if (key != TurnKey || index != _taken || _taken < 0) return;
        _retry = true;
        _next = ResumeIndex(_units);
    }

    public void Clear()
    {
        Version++;
        TurnKey = "";
        ResetProgress();
        Enabled = _retired = false;
    }

    private void ResetProgress()
    {
        _text = "";
        _atTake = _units = [];
        _next = 0;
        _taken = -1;
        _retry = false;
    }
}
