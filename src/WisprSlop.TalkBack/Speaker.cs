using System.Collections;
using System.Diagnostics;
using System.IO;
using NAudio;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SherpaOnnx;
using WisprBack.Core;

namespace WisprSlop.TalkBack;

/// <summary>
/// The voice. One background thread takes the most urgent queued utterance, makes speech for it one or two
/// sentences at a time with Supertonic (CPU, 2 threads) and plays each piece as soon as it is ready.
/// The model loads on first use (or when you send a prompt, so it is ready by the reply) and unloads
/// after a few idle minutes. Nothing runs while there is nothing to say.
/// </summary>
internal sealed class Speaker : IDisposable
{
    public const string ModelFolder = "supertonic-3-int8";
    private const int MaxQueue = 6;
    private const int CaptionWords = 40;

    // Synthesis runs ahead of playback by at most this much audio, so memory stays small
    // (90 s of 44.1 kHz float audio is ~16 MB) and a stop wastes little work.
    private const int BufferSeconds = 90;
    private const int AheadSeconds = 25;

    private readonly object _gate = new();
    private readonly List<Utterance> _queue = [];
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private volatile bool _disposed;
    private volatile bool _warm;
    private volatile int _stopGeneration;
    private CancellationTokenSource? _currentCts;
    private OfflineTts? _tts;
    private int _loadedThreads;
    private DateTime _lastUse = DateTime.UtcNow;
    private Settings _settings;

    // Live captions. Everything below is guarded by _captionGate. _output is set only while an utterance plays and is
    // nulled before the device is disposed, so the caption reader never touches a disposed WaveOutEvent.
    private readonly object _captionGate = new();
    private readonly List<(long Start, long End, string Text)> _chunks = [];
    private WaveOutEvent? _output;
    private PaddedReader? _reader;
    private long _captionPlayed = -1;
    private string _caption = "";

    public Speaker(Settings settings)
    {
        _settings = settings;
        _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Talk back voice" };
        _thread.SetApartmentState(ApartmentState.MTA); // Core Audio calls in MicCheck want MTA
        _thread.Start();
    }

    /// <summary>
    /// Whether speech must wait (and stop if playing), and for which app. Called on the voice thread before every
    /// utterance and every ~120 ms while one plays.
    /// </summary>
    public Func<(bool Busy, string App)> MicCheck { get; set; } = () => (false, "");

    /// <summary>Raised on the voice thread when an utterance starts (non-null) or ends (null).</summary>
    public event Action<Utterance?>? CurrentChanged;

    /// <summary>Raised on the voice thread: true when an utterance's first audio starts playing, false when it ends.</summary>
    public event Action<bool>? PlayingChanged;

    /// <summary>Raised on the voice thread with the app holding the microphone, or "" when the hold ends.</summary>
    public event Action<string>? HoldChanged;

    /// <summary>Peak level of what is playing, 0..1.</summary>
    public float Level { get; private set; }

    public Utterance? Current { get; private set; }
    public Utterance? LastSpoken { get; private set; }

    /// <summary>Turns reply summaries into casual speech before they are spoken (null: read as written).</summary>
    public SpokenRewriter? Rewriter { get; set; }
    public bool IsLoaded => _tts is not null;

    /// <summary>Words of the current utterance heard so far (the last <see cref="CaptionWords"/>); "" when nothing plays.</summary>
    public string Caption
    {
        get
        {
            lock (_captionGate)
            {
                if (_output is null || _reader is null || _chunks.Count == 0) return "";
                long position;
                try { position = _output.GetPosition(); } // bytes of the IEEE float mono stream the device has played
                catch (MmException) { return _caption; }
                var played = _reader.RealAt(position);
                if (played != _captionPlayed)
                {
                    _captionPlayed = played;
                    _caption = Captions.CaptionAt(_chunks, played, CaptionWords);
                }
                return _caption;
            }
        }
    }

    public void UpdateSettings(Settings s) => _settings = s;

    public void Enqueue(Utterance u)
    {
        lock (_gate)
        {
            // A newer reply from the same session replaces one still waiting.
            if (u.Kind is "reply" or "explain") _queue.RemoveAll(x => x.SessionId == u.SessionId && x.Kind is "reply" or "explain");
            _queue.Add(u);
            while (_queue.Count > MaxQueue)
            {
                var drop = _queue.OrderByDescending(x => x.Priority).ThenBy(x => x.Created).First();
                _queue.Remove(drop);
                Log.Info($"Queue full, dropped {drop.Kind} for {drop.SessionId}");
            }
        }
        _signal.Set();
    }

    /// <summary>Load the voice now so the next reply starts without the ~0.7 s load.</summary>
    public void Warm()
    {
        _warm = true;
        _signal.Set();
    }

    public void StopAll()
    {
        lock (_gate) _queue.Clear();
        _stopGeneration++;
        _currentCts?.Cancel();
    }

    public void StopCurrent() => _currentCts?.Cancel();

    /// <summary>You wrote to this session again, or pressed Esc in it: its old reply is no longer news.</summary>
    public void StopSession(string sessionId)
    {
        lock (_gate) _queue.RemoveAll(x => x.SessionId == sessionId);
        if (Current?.SessionId == sessionId) _currentCts?.Cancel();
    }

    public int QueueLength { get { lock (_gate) return _queue.Count; } }

    private void Run()
    {
        while (!_disposed)
        {
            Utterance? next;
            lock (_gate)
            {
                next = _queue.OrderBy(x => x.Priority).ThenBy(x => x.Created).FirstOrDefault();
                if (next is not null) _queue.Remove(next);
            }

            if (next is null)
            {
                if (_warm)
                {
                    _warm = false;
                    TryLoad();
                    continue;
                }
                if (!_signal.WaitOne(TimeSpan.FromSeconds(30))) MaybeUnload();
                continue;
            }

            if (!HoldForMic()) continue;
            Speak(next);
        }
    }

    /// <summary>Waits while MicCheck says so. False when everything was stopped meanwhile.</summary>
    private bool HoldForMic()
    {
        var (busy, app) = MicCheck();
        if (!busy) return true;

        Log.Info($"Holding speech: microphone in use by {app}");
        HoldChanged?.Invoke(app);
        var generation = _stopGeneration;
        var until = DateTime.UtcNow.AddMinutes(30);
        while (busy && DateTime.UtcNow < until && !_disposed)
        {
            Thread.Sleep(400); // polls only while something is waiting to be said
            if (generation != _stopGeneration) { HoldChanged?.Invoke(""); return false; }
            (busy, _) = MicCheck();
        }
        HoldChanged?.Invoke("");
        Thread.Sleep(700); // let the tail of what you said finish before talking
        return generation == _stopGeneration;
    }

    private void Speak(Utterance u)
    {
        using var cts = new CancellationTokenSource();
        _currentCts = cts;
        Current = u;
        LastSpoken = u;
        CurrentChanged?.Invoke(u);
        var sw = Stopwatch.StartNew();
        var started = false;
        WaveOutEvent? output = null;
        try
        {
            var tts = TryLoad() ?? throw new InvalidOperationException("Voice model is not available");
            var text = u.Text;
            if (u.Kind == "reply" && _settings.NaturalSpeech && Narrator.SummaryMode(_settings) && Rewriter is { } rw)
            {
                // Say the summary the way a person would; any failure gives back the summary unchanged.
                text = SpeechText.ForSpeech(rw.RewriteAsync(u.Text, u.Lang, cts.Token).GetAwaiter().GetResult(), 0, u.Lang);
                if (cts.IsCancellationRequested) return;
                LastSpoken = u with { Text = text }; // Repeat says the same words without the model
            }
            var format = WaveFormat.CreateIeeeFloatWaveFormat(tts.SampleRate, 1);
            var buffer = new BufferedWaveProvider(format)
            {
                BufferDuration = TimeSpan.FromSeconds(BufferSeconds),
                DiscardOnBufferOverflow = true,
                ReadFully = false, // PaddedReader plays silence between pieces and keeps count of it for the captions
            };
            var reader = new PaddedReader(buffer);
            var meter = new MeteringSampleProvider(reader.ToSampleProvider(), tts.SampleRate / 25);
            meter.StreamVolume += (_, e) => Level = e.MaxSampleValues[0];

            output = new WaveOutEvent { DesiredLatency = 160, NumberOfBuffers = 3 };
            output.Init(meter); // IEEE float mono, so device positions count the same bytes as the buffer
            lock (_captionGate)
            {
                _chunks.Clear();
                _captionPlayed = -1;
                _caption = "";
                _reader = reader;
                _output = output;
            }

            long buffered = 0;
            foreach (var chunk in SpeechText.ChunksForSynthesis(text))
            {
                while (started && !cts.IsCancellationRequested && buffer.BufferedDuration.TotalSeconds > AheadSeconds)
                {
                    Thread.Sleep(150);
                    if (MicTookOver()) cts.Cancel();
                }
                if (cts.IsCancellationRequested) break;
                var samples = Synthesize(tts, chunk, cts.Token);
                if (cts.IsCancellationRequested || samples.Length == 0) continue;
                samples = Seam(samples, tts.SampleRate, chunk);

                var volume = Math.Clamp(_settings.Volume, 0f, 2f);
                if (Math.Abs(volume - 1f) > 0.001f)
                    for (var i = 0; i < samples.Length; i++) samples[i] *= volume;

                var bytes = new byte[samples.Length * sizeof(float)];
                Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
                lock (_captionGate) _chunks.Add((buffered, buffered + bytes.Length, chunk)); // listed before it can play
                buffered += bytes.Length;
                buffer.AddSamples(bytes, 0, bytes.Length);
                if (!started)
                {
                    output.Play();
                    started = true;
                    PlayingChanged?.Invoke(true);
                    Log.Info($"First audio after {sw.ElapsedMilliseconds} ms ({u.Kind}, {u.Text.Length} chars)");
                }
                if (MicTookOver()) cts.Cancel();
            }

            // Let the queued audio play out, checking for a microphone or a stop.
            while (started && !cts.IsCancellationRequested && buffer.BufferedBytes > 0)
            {
                Thread.Sleep(120);
                if (MicTookOver()) cts.Cancel();
            }
            if (started && !cts.IsCancellationRequested) Thread.Sleep(output.DesiredLatency * output.NumberOfBuffers / 2 + 120);
        }
        catch (Exception ex)
        {
            Log.Error("Speech failed", ex);
        }
        finally
        {
            lock (_captionGate)
            {
                _output = null;
                _reader = null;
                _chunks.Clear();
                _captionPlayed = -1;
                _caption = "";
            }
            output?.Dispose(); // stops the device
            Level = 0;
            if (started) PlayingChanged?.Invoke(false);
            Current = null;
            _currentCts = null;
            _lastUse = DateTime.UtcNow;
            CurrentChanged?.Invoke(null);
            if (QueueLength == 0) Trim();
        }
    }

    private bool MicTookOver()
    {
        var (busy, app) = MicCheck();
        if (busy) Log.Info($"Stopped speaking: microphone opened by {app}");
        return busy;
    }

    /// <summary>
    /// Each piece comes back with about 0.37 s of silence before it and 0.52 s after (measured), so pieces played back to
    /// back had ~0.9 s of dead air at every join: the main reason a reply sounded read out in bits. This keeps a short
    /// natural edge and ends the piece with a breath-length pause: longer after a full stop than after a comma.
    /// </summary>
    internal static float[] Seam(float[] samples, int rate, string text)
    {
        const float Quiet = 0.012f;
        var window = rate / 100; // 10 ms
        int first = 0, last = samples.Length;
        while (first + window < samples.Length && Peak(samples, first, window) < Quiet) first += window;
        while (last - window > first && Peak(samples, last - window, window) < Quiet) last -= window;
        if (last <= first) return samples;
        first = Math.Max(0, first - rate * 40 / 1000); // keep the breath before the first sound
        last = Math.Min(samples.Length, last + rate * 60 / 1000); // and the tail of the last one
        var end = text.TrimEnd();
        var pauseMs = end.EndsWith('.') || end.EndsWith('!') || end.EndsWith('?') || end.EndsWith('।') ? 320 : 160;
        var output = new float[last - first + rate * pauseMs / 1000];
        Array.Copy(samples, first, output, 0, last - first);
        return output;

        static float Peak(float[] s, int start, int count)
        {
            var max = 0f;
            for (var i = start; i < start + count; i++) max = Math.Max(max, Math.Abs(s[i]));
            return max;
        }
    }

    private float[] Synthesize(OfflineTts tts, string text, CancellationToken ct)
    {
        var gen = new OfflineTtsGenerationConfig
        {
            Sid = Math.Clamp(_settings.Voice, 0, 9),
            Speed = Math.Clamp(_settings.Speed, 0.5f, 2f),
            SilenceScale = 0.2f,
            NumSteps = Math.Clamp(_settings.Steps, 1, 16),
            // Supertonic needs the language; Devanagari pieces get the Hindi front end.
            Extra = new Hashtable { ["lang"] = SpeechText.HasDevanagari(text) ? "hi" : "en" },
        };
        OfflineTtsCallbackProgressWithArg callback = (_, _, _, _) => ct.IsCancellationRequested ? 0 : 1;
        var audio = tts.GenerateWithConfig(text, gen, callback);
        GC.KeepAlive(callback);
        var samples = audio.Samples ?? [];
        (audio as IDisposable)?.Dispose();
        return samples;
    }

    private OfflineTts? TryLoad()
    {
        if (_tts is not null && _loadedThreads == _settings.Threads) return _tts;
        Unload();
        var dir = Path.Combine(Paths.ModelsDir, ModelFolder);
        if (!File.Exists(Path.Combine(dir, "tts.json")))
        {
            Log.Error($"Voice model not found in {dir}");
            return null;
        }

        var config = new OfflineTtsConfig();
        config.Model.Supertonic.DurationPredictor = Path.Combine(dir, "duration_predictor.int8.onnx");
        config.Model.Supertonic.TextEncoder = Path.Combine(dir, "text_encoder.int8.onnx");
        config.Model.Supertonic.VectorEstimator = Path.Combine(dir, "vector_estimator.int8.onnx");
        config.Model.Supertonic.Vocoder = Path.Combine(dir, "vocoder.int8.onnx");
        config.Model.Supertonic.TtsJson = Path.Combine(dir, "tts.json");
        config.Model.Supertonic.UnicodeIndexer = Path.Combine(dir, "unicode_indexer.bin");
        config.Model.Supertonic.VoiceStyle = Path.Combine(dir, "voice.bin");
        config.Model.NumThreads = Math.Clamp(_settings.Threads, 1, 8);
        config.Model.Provider = "cpu";
        config.Model.Debug = 0;
        config.MaxNumSentences = 1;

        var sw = Stopwatch.StartNew();
        _tts = new OfflineTts(config);
        _loadedThreads = _settings.Threads;
        _lastUse = DateTime.UtcNow;
        Log.Info($"Voice loaded in {sw.ElapsedMilliseconds} ms");
        return _tts;
    }

    private void MaybeUnload()
    {
        if (_tts is null) return;
        if (DateTime.UtcNow - _lastUse < TimeSpan.FromMinutes(Math.Max(1, _settings.UnloadAfterMinutes))) return;
        Unload();
        Log.Info("Voice unloaded after idle time");
    }

    /// <summary>Give back the audio buffers once there is nothing left to say.</summary>
    private static void Trim()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect();
    }

    private void Unload()
    {
        if (_tts is null) return;
        _tts.Dispose();
        _tts = null;
        Trim();
    }

    public void Dispose()
    {
        _disposed = true;
        StopAll();
        _signal.Set();
        _thread.Join(2000);
        Unload();
    }
}
