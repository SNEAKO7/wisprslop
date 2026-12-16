using NAudio.Wave;

namespace WisprSlop.TalkBack;

/// <summary>Live captions: which words of the utterance being spoken have been heard so far.</summary>
internal static class Captions
{
    /// <summary>
    /// The words heard after <paramref name="played"/> bytes of speech: every chunk already played in full, plus the
    /// words of the chunk now playing in proportion to how far playback is through it (longer words take longer).
    /// A word shows once its share of the chunk has started. Returns the last <paramref name="maxWords"/> words.
    /// </summary>
    /// <param name="chunks">Pieces in the order they were buffered; Start/End are byte offsets of real speech (no padding).</param>
    /// <param name="played">Bytes of real speech the device has played.</param>
    public static string CaptionAt(IReadOnlyList<(long Start, long End, string Text)> chunks, long played, int maxWords)
    {
        if (chunks.Count == 0 || played <= 0 || maxWords <= 0) return "";
        played = Math.Min(played, chunks[^1].End); // never ahead of what is buffered

        var k = chunks.Count - 1;
        while (k >= 0 && chunks[k].Start >= played) k--;
        if (k < 0) return "";

        var (start, end, text) = chunks[k];
        var words = Words(text);
        var shown = played >= end ? words.Length : WordsStarted(words, (double)(played - start) / (end - start));

        // Walk back from the newest word, so only the words that will show are touched.
        var picked = new List<string>(Math.Min(maxWords, 64));
        for (var i = shown - 1; i >= 0 && picked.Count < maxWords; i--) picked.Add(words[i]);
        for (var c = k - 1; c >= 0 && picked.Count < maxWords; c--)
        {
            var earlier = Words(chunks[c].Text);
            for (var i = earlier.Length - 1; i >= 0 && picked.Count < maxWords; i--) picked.Add(earlier[i]);
        }
        picked.Reverse();
        return string.Join(' ', picked);
    }

    private static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>How many words have started when <paramref name="fraction"/> of the chunk has played, weighting words by length.</summary>
    private static int WordsStarted(string[] words, double fraction)
    {
        if (fraction <= 0) return 0;
        if (fraction >= 1) return words.Length;
        var total = 0;
        foreach (var w in words) total += w.Length + 1; // +1: the gap after each word
        var target = fraction * total;
        var before = 0;
        var n = 0;
        foreach (var w in words)
        {
            if (before >= target) break;
            n++;
            before += w.Length + 1;
        }
        return n;
    }
}

/// <summary>
/// Sits between the speech buffer and the sound device. When synthesis falls behind playback the buffer runs dry;
/// this plays silence then (so the device keeps running) and remembers where each stretch of real speech sits in the
/// stream the device plays, so a device position can be turned back into bytes of speech heard, for the captions.
/// The source must not pad by itself (BufferedWaveProvider.ReadFully = false).
/// </summary>
internal sealed class PaddedReader(IWaveProvider source) : IWaveProvider
{
    private readonly object _gate = new();
    private readonly List<(long Stream, long Real)> _runs = []; // a run of real speech starts at stream offset Stream = speech offset Real
    private long _stream;
    private long _real;
    private bool _open; // the last read ended with real speech, so the next real bytes extend the same run

    public WaveFormat WaveFormat => source.WaveFormat;

    public int Read(byte[] buffer, int offset, int count)
    {
        var n = source.Read(buffer, offset, count);
        if (n < count) Array.Clear(buffer, offset + n, count - n);
        lock (_gate)
        {
            if (n > 0 && !_open) _runs.Add((_stream, _real));
            _open = n == count;
            _stream += count;
            _real += n;
        }
        return count;
    }

    /// <summary>Bytes of real speech within the first <paramref name="streamPosition"/> bytes of the played stream.</summary>
    public long RealAt(long streamPosition)
    {
        lock (_gate)
        {
            for (var i = _runs.Count - 1; i >= 0; i--)
            {
                var (s, r) = _runs[i];
                if (s > streamPosition) continue;
                var runEnd = i + 1 < _runs.Count ? _runs[i + 1].Real : _real; // speech offsets are contiguous across runs
                return Math.Min(r + (streamPosition - s), runEnd);
            }
            return 0;
        }
    }
}
