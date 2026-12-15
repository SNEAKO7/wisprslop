using System.Text;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace WisprSlop.Core;

/// <summary>
/// Holds one Whisper model resident in memory (VRAM when CUDA is available) and turns
/// recorded audio into text. Calls are serialized: whisper.cpp contexts are not re-entrant.
/// </summary>
public sealed class Transcriber : IDisposable
{
    // Below this, a clip is treated as silence. Whisper invents phrases such as
    // "Thank you." when fed silence, so refusing quiet input is an accuracy feature.
    private const float SilenceRms = 0.0035f;
    private const float MinSpeechSeconds = 0.25f;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private WhisperFactory? _factory;
    private WhisperProcessor? _processor;

    /// <summary>Which native backend actually loaded, e.g. "Cuda" or "Cpu".</summary>
    public string Backend { get; private set; } = "not loaded";

    public bool IsLoaded => _processor is not null;

    public void Load(string modelPath, AppSettings settings)
    {
        RuntimeOptions.RuntimeLibraryOrder = settings.UseGpu
            ? [RuntimeLibrary.Cuda, RuntimeLibrary.Cpu]
            : [RuntimeLibrary.Cpu];

        _factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions
        {
            UseGpu = settings.UseGpu,
            UseFlashAttention = settings.UseGpu
        });

        var builder = _factory.CreateBuilder()
            .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 8))
            .WithNoContext()
            .WithBeamSearchSamplingStrategy(b => b.WithBeamSize(5));

        builder = settings.Language.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? builder.WithLanguageDetection()
            : builder.WithLanguage(settings.Language);

        if (settings.Vocabulary.Count > 0)
            builder = builder.WithPrompt(string.Join(", ", settings.Vocabulary) + ".");

        _processor = builder.Build();
        Backend = RuntimeOptions.LoadedLibrary?.ToString() ?? "unknown";
    }

    public async Task<string> TranscribeAsync(float[] samples, CancellationToken ct)
    {
        if (_processor is null) throw new InvalidOperationException("Model not loaded.");

        var trimmed = TrimSilence(samples);
        if (trimmed.Length < AudioCapture.SampleRate * MinSpeechSeconds) return string.Empty;
        if (Rms(trimmed) < SilenceRms) return string.Empty;

        // whisper.cpp rejects clips under ~1 s; pad short ones with silence.
        var minLen = (int)(AudioCapture.SampleRate * 1.1);
        if (trimmed.Length < minLen) Array.Resize(ref trimmed, minLen);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var sb = new StringBuilder();
            await foreach (var seg in _processor.ProcessAsync(trimmed, ct).ConfigureAwait(false))
                sb.Append(seg.Text);
            return sb.ToString().Trim();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Cuts quiet lead-in and tail, keeping a short margin so word edges are not clipped.</summary>
    private static float[] TrimSilence(float[] s)
    {
        const int window = AudioCapture.SampleRate / 50; // 20 ms
        const float gate = 0.012f;
        var margin = AudioCapture.SampleRate / 5;        // 200 ms

        int first = -1, last = -1;
        for (var i = 0; i + window <= s.Length; i += window)
        {
            float peak = 0;
            for (var j = i; j < i + window; j++)
            {
                var a = Math.Abs(s[j]);
                if (a > peak) peak = a;
            }
            if (peak < gate) continue;
            if (first < 0) first = i;
            last = i + window;
        }

        if (first < 0) return [];
        var start = Math.Max(0, first - margin);
        var end = Math.Min(s.Length, last + margin);
        return s[start..end];
    }

    private static float Rms(float[] s)
    {
        double sum = 0;
        foreach (var v in s) sum += v * v;
        return s.Length == 0 ? 0f : (float)Math.Sqrt(sum / s.Length);
    }

    public void Dispose()
    {
        _processor?.Dispose();
        _factory?.Dispose();
        _lock.Dispose();
    }
}
