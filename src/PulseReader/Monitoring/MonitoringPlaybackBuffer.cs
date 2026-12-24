namespace PulseReader.Monitoring;

// Capture starts before the hold is released. Store only a bounded amount of
// speech while we wait for clipboard restoration and the explicit selection.
internal sealed class MonitoringPlaybackBuffer
{
    private readonly List<MonitoredTextEventArgs> _items = [];
    private int _characters;
    private bool _overflow;

    internal void Clear()
    {
        _items.Clear();
        _characters = 0;
        _overflow = false;
    }

    internal bool TryAdd(MonitoredTextEventArgs item)
    {
        if (_overflow) return false;
        long size = item.Text.Length;
        if (item.CompletedRevision is { } revision)
            size += revision.DraftUnits.Sum(unit => (long)unit.Length) + revision.FinalUnits.Sum(unit => (long)unit.Length);
        if (_characters + size > MonitoringSpeechQueue.MaximumMonitoredQueueCharacters || _items.Count >= 2048)
        {
            _overflow = true;
            return false;
        }
        _characters += (int)size;
        _items.Add(item);
        return true;
    }

    internal void Drain(MonitoringSpeechQueue queue, long contextVersion)
    {
        foreach (var item in _items)
            if (item.ContextVersion == contextVersion) EnqueueMonitoredText(queue, item);
        Clear();
    }

    internal static void EnqueueMonitoredText(
        MonitoringSpeechQueue queue,
        MonitoredTextEventArgs eventArgs)
    {
        if (eventArgs.CompletedRevision is { } revision)
        {
            queue.ReconcileCompletedResponse(revision.DraftUnits, revision.FinalUnits, revision.PublishedDraftIndices,
                revision.DraftPrefixOffset, revision.FinalPrefixOffset, revision.EarlierOpening, eventArgs.PlaybackTurn);
        }
        else if (eventArgs.BeginsCompletedResponse)
        {
            queue.EnqueueCompletedResponse(eventArgs.Text, eventArgs.PlaybackTurn);
        }
        else
        {
            queue.EnqueueMonitoredText(eventArgs.Text, eventArgs.IsDiscreteMessage, eventArgs.SpeechRequest,
                eventArgs.PlaybackFinished, eventArgs.PlaybackTurn);
        }
    }
}
