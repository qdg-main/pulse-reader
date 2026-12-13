using PulseReader.TextPreparation;

namespace PulseReader.Monitoring;

internal sealed class WindowTextAccumulator
{
    internal static readonly TimeSpan DefaultIdleFlushDelay = TimeSpan.FromMilliseconds(700);

    private string _pending = string.Empty;
    private string _pendingContainerKey = string.Empty;
    private bool _discardingPartialWord;
    private bool _pendingContainsOnlyConversationText;

    public bool HasPendingText => !string.IsNullOrWhiteSpace(_pending);

    public void Clear()
    {
        _pending = string.Empty;
        _pendingContainerKey = string.Empty;
        _discardingPartialWord = false;
        _pendingContainsOnlyConversationText = false;
    }

    public void Append(WindowTextChange change)
    {
        var value = change.Text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        // A conversation rewrite supplies the complete replacement body. The
        // unfinished tail belongs to the old body, not a prefix of this one.
        // Keep completed units in the publication filter so its unchanged
        // opening is suppressed normally rather than joined to that old tail.
        if (change.IsReplacement && !change.IsFinalResponse
            && ConversationMessageKey.IsKnown(change.Key)
            && change.Key.EndsWith(":working", StringComparison.Ordinal)
            && change.ContainerKey.Length > 0 && change.ContainerKey == _pendingContainerKey)
        {
            Clear();
        }

        if (change.IsNewBlock)
        {
            _discardingPartialWord = false;
            if (_pending.Length > 0)
            {
                var sameContainer = !string.IsNullOrEmpty(change.ContainerKey)
                                    && string.Equals(
                                        _pendingContainerKey,
                                        change.ContainerKey,
                                        StringComparison.Ordinal);
                if (sameContainer)
                {
                    if (!char.IsWhiteSpace(_pending[^1]))
                    {
                        _pending += ' ';
                    }
                }
                else if (!_pending.EndsWith('\n'))
                {
                    _pending += Environment.NewLine;
                }
            }
        }
        else if (!change.StartsAtBoundary && _pending.Length == 0)
        {
            _discardingPartialWord = true;
        }

        if (_discardingPartialWord)
        {
            var boundary = value.IndexOfAny([' ', '\t', '\r', '\n']);
            if (boundary < 0)
            {
                return;
            }

            value = value[(boundary + 1)..];
            _discardingPartialWord = false;
        }

        // Large captured bodies must still be split and echo-filtered before
        // applying the much smaller unread speech queue limit.
        if (value.Length > WindowTextSnapshotReader.MaximumCachedTranscriptCharacters - _pending.Length)
        {
            Clear();
            throw new InvalidOperationException("Unbroken monitoring text exceeded the assembly limit.");
        }
        var conversationText = ConversationMessageKey.IsKnown(change.Key);
        _pendingContainsOnlyConversationText = _pending.Length == 0
            ? conversationText : _pendingContainsOnlyConversationText && conversationText;
        _pending += value;
        if (_pendingContainsOnlyConversationText)
            _pending = StreamingTextFormatting.NormalizeInlineHyphenSpacing(_pending);
        if (!string.IsNullOrEmpty(change.ContainerKey))
        {
            _pendingContainerKey = change.ContainerKey;
        }
    }

    public IReadOnlyList<string> TakeCompletedUnits(bool flushIncomplete)
    {
        if (string.IsNullOrWhiteSpace(_pending))
        {
            _pending = string.Empty;
            _pendingContainerKey = string.Empty;
            return Array.Empty<string>();
        }

        var document = ReadingUnitAnalyzer.Prepare(_pending);
        if (document.Units.Count == 0)
        {
            return flushIncomplete
                ? DrainAllAsSingleUnit()
                : Array.Empty<string>();
        }

        var pendingEnd = _pending.Length;
        while (pendingEnd > 0 && char.IsWhiteSpace(_pending[pendingEnd - 1]))
        {
            pendingEnd--;
        }

        var ready = new List<string>();
        var consumedEnd = 0;
        foreach (var unit in document.Units)
        {
            var hasFollowingContent = unit.SourceRange.End < pendingEnd;
            var complete = flushIncomplete
                           || hasFollowingContent
                           || EndsWithSentencePunctuation(unit.OriginalText);
            if (!complete)
            {
                break;
            }

            var text = unit.OriginalText.Trim();
            if (text.Length > 0)
            {
                ready.Add(text);
            }

            consumedEnd = unit.SourceRange.End;
        }

        if (consumedEnd > 0)
        {
            _pending = _pending[consumedEnd..].TrimStart();
            if (_pending.Length == 0)
            {
                _pendingContainerKey = string.Empty;
            }
        }

        return ready;
    }

    private IReadOnlyList<string> DrainAllAsSingleUnit()
    {
        var text = _pending.Trim();
        _pending = string.Empty;
        _pendingContainerKey = string.Empty;
        return text.Length == 0 ? Array.Empty<string>() : [text];
    }

    private static bool EndsWithSentencePunctuation(string value)
    {
        var trimmed = value.TrimEnd('"', '\'', '\u2019', '\u201d', ')', ']', '}');
        return trimmed.EndsWith('.') || trimmed.EndsWith('!') || trimmed.EndsWith('?');
    }
}
