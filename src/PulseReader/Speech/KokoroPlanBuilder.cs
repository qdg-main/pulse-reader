using System.Threading.Channels;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using PulseReader.TextPreparation;

namespace PulseReader.Speech;

// A single producer advances through the formatted document. Source units
// include silent rows, so navigation indices advance independently.
internal sealed class KokoroPlanBuilder
{
    private const int BatchCharacters = 900;
    private const int BatchUnits = 12;
    private const int OpeningCharacters = 110;
    private const int OpeningUnits = 3;
    private readonly KokoroVoice _voice;
    private readonly KokoroTTSPipelineConfig _pipeline;
    private readonly ChannelReader<ContextualPronunciationProgress>? _progress;
    private readonly IReadOnlyList<ContextualPronunciationTarget> _targets;
    private PreparedDocument _document;
    private readonly int _end;
    private int _next;
    private int _target;
    private int _resolvedEnd;
    public int NavigationCount { get; private set; }
    public bool Complete => _next >= _end;

    internal KokoroPlanBuilder(PreparedDocument document, KokoroVoice voice, KokoroTTSPipelineConfig pipeline,
        IReadOnlyList<ContextualPronunciationTarget> targets,
        ChannelReader<ContextualPronunciationProgress>? progress)
    {
        _document = document;
        _voice = voice;
        _pipeline = pipeline;
        _targets = targets;
        _progress = progress;
        _end = document.Units.Count;
        // A trailing divider or emoji must not leave the last audible
        // segment waiting for a batch that can never produce audio.
        while (_end > 0 && string.IsNullOrWhiteSpace(
            KokoroSpeechService.RemoveUnsupportedTokenizerSymbols(document.Units[_end - 1].SpokenText)))
            _end--;
        _resolvedEnd = progress is null || targets.Count == 0 ? _end : targets[0].UnitIndex;
    }

    internal async Task<IReadOnlyList<KokoroPlaybackSegment>> NextAsync(CancellationToken token)
    {
        while (!Complete)
        {
            token.ThrowIfCancellationRequested();
            while (_next >= _resolvedEnd)
            {
                // Progress documents are cumulative. A failed optional
                // classifier closes the channel, leaving deterministic text
                // available for every unresolved unit.
                if (!await _progress!.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    _resolvedEnd = _end;
                    break;
                }
                if (!_progress.TryRead(out var update)) continue;
                _document = update.Document;
                while (_target < _targets.Count && _targets[_target].UnitIndex <= update.ResolvedUnitIndex)
                    _target++;
                _resolvedEnd = update.IsFinal || _target == _targets.Count ? _end : _targets[_target].UnitIndex;
            }

            var opening = NavigationCount == 0 && (_end > BatchUnits || _document.OriginalText.Length > BatchCharacters);
            var limit = opening ? OpeningCharacters : BatchCharacters;
            var stop = Math.Min(Math.Min(_end, _resolvedEnd), _next + (opening ? OpeningUnits : BatchUnits));
            var start = _next;
            var length = 0;
            while (_next < stop)
            {
                length += _document.Units[_next].SpokenText.Length;
                if (_next > start && length > limit) break;
                _next++;
            }
            var batch = await Task.Run(() => KokoroSpeechService.TokenizeChunks(
                _document.BuildNavigableSpeechChunks(start, _next), _voice, _pipeline, NavigationCount, token),
                token).ConfigureAwait(false);
            NavigationCount = batch.NextIndex;
            if (batch.Segments.Count > 0) return batch.Segments;
        }
        throw new InvalidOperationException("Kokoro preparation produced no speakable text.");
    }
}
