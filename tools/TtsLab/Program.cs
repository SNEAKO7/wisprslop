// TtsLab: renders the same talk-back texts with different Supertonic settings, so they can be compared by ear,
// and measures each one (synthesis time, first audio, real-time factor, stalls, pauses, pitch movement).
//
// Usage: dotnet run -c Release -- [--only <substring>] [--threads N] [--provider cpu|cuda|directml] [--out <dir>]
// Output: samples\<text>\<nn-name>.wav, samples\results.csv, samples\results.md, samples\texts.md
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SherpaOnnx;
using WisprBack.Core;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string? only = null;
string? kokoroDir = null;
var threads = 2;
var provider = "cpu";
var outDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "samples"));
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--only": only = args[++i]; break;
        case "--threads": threads = int.Parse(args[++i]); break;
        case "--provider": provider = args[++i]; break;
        case "--out": outDir = Path.GetFullPath(args[++i]); break;
        case "--kokoro": kokoroDir = args[++i]; break;
    }
}
Directory.CreateDirectory(outDir);

var modelDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wispr-back", "models", "supertonic-3-int8");
var config = new OfflineTtsConfig();
config.Model.Supertonic.DurationPredictor = Path.Combine(modelDir, "duration_predictor.int8.onnx");
config.Model.Supertonic.TextEncoder = Path.Combine(modelDir, "text_encoder.int8.onnx");
config.Model.Supertonic.VectorEstimator = Path.Combine(modelDir, "vector_estimator.int8.onnx");
config.Model.Supertonic.Vocoder = Path.Combine(modelDir, "vocoder.int8.onnx");
config.Model.Supertonic.TtsJson = Path.Combine(modelDir, "tts.json");
config.Model.Supertonic.UnicodeIndexer = Path.Combine(modelDir, "unicode_indexer.bin");
config.Model.Supertonic.VoiceStyle = Path.Combine(modelDir, "voice.bin");
if (kokoroDir is not null)
{
    config.Model.Supertonic = new();
    config.Model.Kokoro.Model = Path.Combine(kokoroDir, "model.onnx");
    config.Model.Kokoro.Voices = Path.Combine(kokoroDir, "voices.bin");
    config.Model.Kokoro.Tokens = Path.Combine(kokoroDir, "tokens.txt");
    config.Model.Kokoro.DataDir = Path.Combine(kokoroDir, "espeak-ng-data");
    config.Model.Kokoro.DictDir = Path.Combine(kokoroDir, "dict");
    config.Model.Kokoro.Lexicon = Path.Combine(kokoroDir, "lexicon-us-en.txt");
}
config.Model.NumThreads = threads;
config.Model.Provider = provider;
config.Model.Debug = provider == "cpu" ? 0 : 1; // non-CPU: let sherpa-onnx say which providers it really has
config.MaxNumSentences = 1;

var proc = Process.GetCurrentProcess();
long MemMb() { proc.Refresh(); return proc.PrivateMemorySize64 / (1024 * 1024); }

var sw = Stopwatch.StartNew();
using var tts = new OfflineTts(config);
var loadMs = sw.ElapsedMilliseconds;
var sr = tts.SampleRate;
Console.WriteLine($"Loaded in {loadMs} ms, provider {provider}, {threads} threads, {tts.NumSpeakers} voices, {sr} Hz, {MemMb()} MB private");

// The first call after a load pays one-off costs; the app's first utterance after every (re)load sees them.
var cold = Time(() => Gen("Okay, all done.", 4, 1.05f, 10, 7, 300, 0.3f));
var warm = Time(() => Gen("Okay, all done.", 4, 1.05f, 10, 7, 300, 0.3f));
Console.WriteLine($"Same 3-word line: first call {cold} ms, second call {warm} ms");
if (provider != "cpu") return;

// ----- texts: what Claude wrote (markdown), and the same said the way a person would say it -----
var texts = new List<TextSet>
{
    new("t1-summary",
        "Fixed the stop bug in `src/WisprSlop.TalkBack/Speaker.cs`: the voice thread now checks the cancel flag before every chunk, so Esc stops speech within ~150ms. Build passes with 0 warnings and all 42/42 tests are green. Not pushed yet; waiting for your go-ahead.",
        "Okay, the stop bug's fixed. Escape now cuts the voice off almost right away. The build's clean and all 42 tests pass, but I haven't pushed it yet."),
    new("t2-numbers",
        "Updated `src/WisprSlop.TalkBack/SpokenRewriter.cs:142` and `settings.json`. First audio dropped from 1.8s to 650ms, RAM is ~390 MB, and the model is 122 MB on disk (see https://github.com/k2-fsa/sherpa-onnx).",
        "So, I changed the rewriter and the settings file. First audio went from 1.8 seconds down to 650 milliseconds. It uses about 390 megabytes of memory, and the model's 122 megabytes on disk."),
    new("t3-chat",
        "Good question! Honestly, I'd keep it simple for now. Let's ship the small fix today, and if it still feels slow tomorrow, we can look at the bigger rewrite together. Sound good?",
        "Good question. Honestly? I'd keep it simple for now. Let's ship the small fix today. And if it still feels slow tomorrow, we'll look at the bigger rewrite together. Sound good?"),
    new("t4-long",
        "Here's what changed. The voice used to wait for the whole reply before it started, which is why it felt slow. Now it says the first sentence as soon as it's ready and makes the next one while you're listening. I also moved the model load to when you send a prompt, so it's usually warm by the time the answer arrives. The one thing I couldn't fix is the first reply after a long break: the model has to load again, which takes about a second. If that bothers you, we can keep it loaded all the time, but that costs around 200 MB of memory.",
        "Here's what changed. The voice used to wait for the whole reply before it started, and that's why it felt slow. Now it says the first sentence as soon as it's ready, and makes the next one while you listen. I also load the model when you send a prompt, so it's usually warm by the time the answer comes in. The one thing I couldn't fix is the first reply after a long break. The model has to load again, and that takes about a second. If that bugs you, we can keep it loaded all the time, but it costs around 200 megabytes of memory."),
};

// ----- variants. Fixed seed 7 everywhere except where the seed itself is the variable, so differences come from settings. -----
// Current app: voice 4 (F5), speed 1.05, 10 steps, SpeechText.ChunksForSynthesis, pieces played back to back, random seed.
var cur = new Variant("01-current", Src.Written, 4, 1.05f, 10, Mode.Current, 0, 7);
var variants = new List<Variant>
{
    cur,
    cur with { Name = "01b-current-seed2", Seed = 2 },
    cur with { Name = "01c-current-seed3", Seed = 3 },
    cur with { Name = "02-steps5", Steps = 5 },
    cur with { Name = "03-steps16", Steps = 16 },
    cur with { Name = "04-steps24", Steps = 24 },
    cur with { Name = "05-steps32", Steps = 32 },
    cur with { Name = "06-speed0.95", Speed = 0.95f },
    cur with { Name = "07-speed1.00", Speed = 1.0f },
    cur with { Name = "08-speed1.15", Speed = 1.15f },
    cur with { Name = "09-voiceF1", Sid = 0 },
    cur with { Name = "10-voiceF2", Sid = 1 },
    cur with { Name = "11-voiceF3", Sid = 2 },
    cur with { Name = "12-voiceF4", Sid = 3 },
    cur with { Name = "13-chunks-sentence", Mode = Mode.Sentence },
    cur with { Name = "14-chunks-whole", Mode = Mode.Whole },
    cur with { Name = "15-chunks-firstThenRest", Mode = Mode.FirstThenRest, PauseMs = 300 },
    cur with { Name = "16-current-pause250", PauseMs = 250 },
    cur with { Name = "17-sentence-pause300", Mode = Mode.Sentence, PauseMs = 300 },
    cur with { Name = "18-spokenText", Text = Src.Spoken },
    cur with { Name = "19-spoken-steps16-speed1.0-firstThenRest", Text = Src.Spoken, Steps = 16, Speed = 1.0f, Mode = Mode.FirstThenRest, PauseMs = 300 },
    cur with { Name = "21-seamed" },
    cur with { Name = "22-seamed-steps16", Steps = 16 },
    cur with { Name = "20-spoken-steps16-speed1.0-firstThenRest-F3", Text = Src.Spoken, Steps = 16, Speed = 1.0f, Mode = Mode.FirstThenRest, PauseMs = 300, Sid = 2 },
};

if (kokoroDir is not null)
{
    // Kokoro: one pass per voice; steps don't apply. Same pieces and seams as the app now uses.
    var k = cur with { Name = "30-kokoro-heart-seamed", Sid = 3 };
    variants = [k, k with { Name = "31-kokoro-bella-seamed", Sid = 2 }, k with { Name = "32-kokoro-emma-seamed", Sid = 21 },
        k with { Name = "33-kokoro-nicole-seamed", Sid = 6 }, k with { Name = "34-kokoro-heart-spoken-seamed", Text = Src.Spoken }];
}
var rows = new List<string>();
File.Delete(Path.Combine(outDir, only is null ? "results.csv" : "results-partial.csv"));
var md = new StringBuilder();
var textLog = new StringBuilder("# Texts spoken in each sample\n\nWritten text goes through the app's own `SpeechText.ForSpeech` first, as the app does when the rewriter is off or keeps the original. Spoken text is a hand-written rewrite that follows the rewriter prompt's rules (it is not Qwen output).\n\n");
rows.Add("text,sample,voice,speed,steps,mode,pause_ms,seed,words,chunks,first_audio_ms,synth_ms,audio_s,rtf,stall_ms,heard_s,wpm,f0_median_hz,f0_sd_st,f0_p10_p90_st,voiced_pct,pauses_n,pause_mean_ms,pause_max_ms,edge_lead_ms,edge_trail_ms");
md.AppendLine($"Machine: {Environment.ProcessorCount} logical CPUs, provider {provider}, {threads} threads, model load {loadMs} ms, first call after load {cold} ms vs {warm} ms warm (3 words).\n");
md.AppendLine("| text | sample | first audio ms | synth ms | audio s | RTF | stalls ms | wpm | F0 median Hz | F0 SD st | F0 p10-p90 st | pauses (n, mean ms, max ms) | chunk edge silence lead/trail ms |");
md.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|");

foreach (var t in texts)
{
    var dir = Path.Combine(outDir, t.Id);
    Directory.CreateDirectory(dir);
    var written = SpeechText.ForSpeech(t.Markdown, 0, Lang.English);
    var spoken = SpeechText.ForSpeech(t.Spoken, 0, Lang.English);
    textLog.AppendLine($"## {t.Id}\n\nMarkdown from Claude:\n\n> {t.Markdown}\n\nWritten (after ForSpeech):\n\n> {written}\n\nSpoken rewrite:\n\n> {spoken}\n");
    textLog.AppendLine("App chunks of the written text (`ChunksForSynthesis`):\n");
    foreach (var c in SpeechText.ChunksForSynthesis(written)) textLog.AppendLine($"- {c}");
    textLog.AppendLine();

    foreach (var v in variants)
    {
        var name = $"{t.Id}/{v.Name}";
        if (only is not null && !name.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
        var text = v.Text == Src.Written ? written : spoken;
        var r = Render(text, v);
        var file = Path.Combine(dir, v.Name + ".wav");
        WriteWav(file, r.Heard, sr);

        var words = SpeechText.WordCount(text);
        var p = Pitch(r.Heard, sr);
        var (pn, pmean, pmax) = Pauses(r.Heard, sr);
        var leadMs = r.Segments.Average(s => Edge(s, sr, lead: true));
        var trailMs = r.Segments.Average(s => Edge(s, sr, lead: false));
        var speechS = r.Segments.Sum(s => s.Length) / (double)sr;
        var heardS = r.Heard.Length / (double)sr;
        var rtf = r.SynthMs / 1000.0 / speechS;
        var wpm = words / (heardS - r.StallMs / 1000.0) * 60;
        rows.Add(string.Join(',', t.Id, v.Name, v.Sid, v.Speed, v.Steps, v.Mode, v.PauseMs, v.Seed?.ToString() ?? "random", words, r.Segments.Count,
            r.FirstMs, r.SynthMs, speechS.ToString("F2"), rtf.ToString("F3"), r.StallMs, heardS.ToString("F2"), wpm.ToString("F0"),
            p.Median.ToString("F0"), p.SdSt.ToString("F2"), p.RangeSt.ToString("F2"), p.VoicedPct.ToString("F0"), pn, pmean.ToString("F0"), pmax.ToString("F0"),
            leadMs.ToString("F0"), trailMs.ToString("F0")));
        File.AppendAllText(Path.Combine(outDir, only is null ? "results.csv" : "results-partial.csv"), (rows.Count == 2 ? rows[0] + "\n" : "") + rows[^1] + "\n");
        md.AppendLine($"| {t.Id} | {v.Name} | {r.FirstMs} | {r.SynthMs} | {speechS:F2} | {rtf:F3} | {r.StallMs} | {wpm:F0} | {p.Median:F0} | {p.SdSt:F2} | {p.RangeSt:F2} | {pn}, {pmean:F0}, {pmax:F0} | {leadMs:F0} / {trailMs:F0} |");
        Console.WriteLine($"{name,-60} first {r.FirstMs,5} ms  synth {r.SynthMs,6} ms  audio {speechS,5:F2} s  RTF {rtf:F3}  stalls {r.StallMs,4} ms  F0 sd {p.SdSt:F2} st  pauses {pn}/{pmean:F0}ms");
    }
}

// Expression tags: Supertonic 3's README lists <laugh>, <breath>, <sigh>. The app's SpeechText strips anything in < >,
// so this calls the model directly to see whether the tags do anything here.
if (only is null || "tags".Contains(only, StringComparison.OrdinalIgnoreCase))
{
    var dir = Path.Combine(outDir, "t5-tags");
    Directory.CreateDirectory(dir);
    foreach (var (n, line) in new[]
    {
        ("01-no-tag", "Okay, that's done. Honestly, it took longer than I thought."),
        ("02-breath", "Okay, that's done. <breath> Honestly, it took longer than I thought."),
        ("03-laugh", "Okay, that's done. <laugh> Honestly, it took longer than I thought."),
        ("04-sigh", "Okay, that's done. <sigh> Honestly, it took longer than I thought."),
    })
    {
        var r = Render(line, cur with { Mode = Mode.Whole });
        WriteWav(Path.Combine(dir, n + ".wav"), r.Heard, sr);
        var s = r.Heard.Length / (double)sr;
        md.AppendLine($"| t5-tags | {n} | {r.FirstMs} | {r.SynthMs} | {s:F2} | | | | | | | | |");
        Console.WriteLine($"t5-tags/{n,-50} audio {s:F2} s");
    }
}

File.WriteAllText(Path.Combine(outDir, only is null ? "results.md" : "results-partial.md"), md.ToString());
if (only is null) File.WriteAllText(Path.Combine(outDir, "texts.md"), textLog.ToString());
Console.WriteLine($"Done. Peak private memory {MemMb()} MB. Samples in {outDir}");
return;

// ----- synthesis -----

long Time(Action a) { var s = Stopwatch.StartNew(); a(); return s.ElapsedMilliseconds; }

// One model call. maxLen and silence are sherpa-onnx's own Supertonic chunking inside a call (defaults 300 chars, 0.3 s).
// Returns each internal chunk with the time it became available (the callback fires once per chunk).
List<(float[] Samples, long ReadyMs)> Gen(string text, int sid, float speed, int steps, int? seed, int maxLen, float silence, Stopwatch? clock = null)
{
    var extra = new Hashtable { ["lang"] = "en", ["max_len"] = maxLen, ["silence_duration"] = silence };
    if (seed is { } s) extra["seed"] = s;
    var gen = new OfflineTtsGenerationConfig { Sid = sid, Speed = speed, SilenceScale = 0.2f, NumSteps = steps, Extra = extra };
    var parts = new List<(float[], long)>();
    clock ??= Stopwatch.StartNew();
    OfflineTtsCallbackProgressWithArg cb = (IntPtr samples, int n, float progress, IntPtr arg) =>
    {
        var copy = new float[n];
        Marshal.Copy(samples, copy, 0, n);
        parts.Add((copy, clock.ElapsedMilliseconds));
        return 1;
    };
    var audio = tts.GenerateWithConfig(text, gen, cb);
    GC.KeepAlive(cb);
    (audio as IDisposable)?.Dispose();
    return parts;
}

Result Render(string text, Variant v)
{
    // What the app would hand to the model, piece by piece.
    var calls = v.Mode switch
    {
        Mode.Current => SpeechText.ChunksForSynthesis(text),
        Mode.Sentence => SpeechText.Sentences(text).ToList(),
        Mode.Whole => [text],
        Mode.FirstThenRest => FirstThenRest(text),
        _ => throw new ArgumentOutOfRangeException(),
    };
    // Whole / FirstThenRest: one model call may return several internal chunks; their pause is the variant's pause
    // (or sherpa's 0.3 s default when the variant has none).
    var inner = v.PauseMs > 0 ? v.PauseMs / 1000f : 0.3f;
    var maxLen = v.Mode == Mode.Sentence || v.Mode == Mode.Current ? 1000 : 300;

    var clock = Stopwatch.StartNew();
    var segs = new List<(float[] Samples, long ReadyMs, bool NewCall)>();
    foreach (var c in calls)
    {
        var parts = Gen(c, v.Sid, v.Speed, v.Steps, v.Seed, maxLen, inner, clock);
        if (v.Name.Contains("seamed") && parts.Count == 1) parts[0] = (Seam(parts[0].Samples, sr, c), parts[0].ReadyMs);
        for (var i = 0; i < parts.Count; i++) segs.Add((parts[i].Samples, parts[i].ReadyMs, i == 0));
    }
    var synthMs = clock.ElapsedMilliseconds;

    // Play it out the way the app does: start when the first piece is ready, then each piece right after the one
    // before it, or later if it was not ready yet (a stall: silence the listener hears in the middle of speech).
    var heard = new List<float>();
    long stall = 0;
    double t = segs.Count > 0 ? segs[0].ReadyMs : 0; // ms on the synthesis clock when playback reaches the end
    for (var i = 0; i < segs.Count; i++)
    {
        var (samples, ready, newCall) = segs[i];
        if (i > 0)
        {
            var gapMs = newCall ? v.PauseMs : inner * 1000;
            heard.AddRange(new float[(int)(gapMs * sr / 1000)]);
            t += gapMs;
            if (ready > t)
            {
                var wait = ready - t;
                stall += (long)wait;
                heard.AddRange(new float[(int)(wait * sr / 1000)]);
                t = ready;
            }
        }
        heard.AddRange(samples);
        t += samples.Length * 1000.0 / sr;
    }
    return new Result(heard.ToArray(), segs.Select(s => s.Samples).ToList(), segs.Count > 0 ? segs[0].ReadyMs : 0, synthMs, stall);
}

// The first sentence on its own (so it starts fast), then everything else in one call (one prosody arc).
static List<string> FirstThenRest(string text)
{
    var first = SpeechText.ChunksForSynthesis(text).FirstOrDefault() ?? text;
    var rest = text.Length > first.Length ? text[first.Length..].Trim() : "";
    return rest.Length > 0 ? [first, rest] : [first];
}

// Same as Speaker.Seam in the app.
static float[] Seam(float[] samples, int rate, string text)
{
    const float Quiet = 0.012f;
    var window = rate / 100;
    int first = 0, last = samples.Length;
    while (first + window < samples.Length && Peak(samples, first, window) < Quiet) first += window;
    while (last - window > first && Peak(samples, last - window, window) < Quiet) last -= window;
    if (last <= first) return samples;
    first = Math.Max(0, first - rate * 40 / 1000);
    last = Math.Min(samples.Length, last + rate * 60 / 1000);
    var end = text.TrimEnd();
    var pauseMs = end.EndsWith('.') || end.EndsWith('!') || end.EndsWith('?') ? 320 : 160;
    var output = new float[last - first + rate * pauseMs / 1000];
    Array.Copy(samples, first, output, 0, last - first);
    return output;
    static float Peak(float[] s, int start, int count) { var m = 0f; for (var i = start; i < start + count; i++) m = Math.Max(m, Math.Abs(s[i])); return m; }
}

// ----- measurements -----

// Pitch (F0) by normalised autocorrelation on 40 ms frames every 10 ms, 70-400 Hz, after 4x decimation.
// SD and p10-p90 range are in semitones around the median: low values mean flat, monotone intonation.
static PitchStats Pitch(float[] x, int sr)
{
    const int d = 4;
    var n = x.Length / d;
    var y = new double[n];
    for (var i = 0; i < n; i++) y[i] = (x[d * i] + x[d * i + 1] + x[d * i + 2] + x[d * i + 3]) / 4.0;
    var fs = sr / (double)d;
    var win = (int)(0.04 * fs);
    var hop = (int)(0.01 * fs);
    var minLag = (int)(fs / 400);
    var maxLag = (int)(fs / 70);
    var frames = new List<(int Start, double Rms)>();
    for (var s = 0; s + win + maxLag + 1 < n; s += hop)
    {
        double e = 0;
        for (var i = 0; i < win; i++) e += y[s + i] * y[s + i];
        frames.Add((s, Math.Sqrt(e / win)));
    }
    if (frames.Count == 0) return new PitchStats(0, 0, 0, 0);
    var loud = frames.Select(f => f.Rms).OrderBy(r => r).ToArray();
    var thr = loud[(int)(loud.Length * 0.95)] * 0.1;
    var f0 = new List<double>();
    var spoken = 0;
    var r = new double[maxLag + 2];
    foreach (var (s, rms) in frames)
    {
        if (rms < thr) continue;
        spoken++;
        double e1 = 0;
        for (var i = 0; i < win; i++) e1 += y[s + i] * y[s + i];
        var best = 0.0;
        for (var lag = minLag - 1; lag <= maxLag + 1; lag++)
        {
            double num = 0, e2 = 0;
            for (var i = 0; i < win; i++) { num += y[s + i] * y[s + i + lag]; e2 += y[s + i + lag] * y[s + i + lag]; }
            r[lag] = num / Math.Sqrt(e1 * e2 + 1e-12);
            if (lag >= minLag && lag <= maxLag) best = Math.Max(best, r[lag]);
        }
        if (best < 0.6) continue; // unvoiced
        for (var lag = minLag; lag <= maxLag; lag++)
        {
            // The shortest lag that is a peak close to the best one: avoids picking an octave below.
            if (r[lag] >= 0.85 * best && r[lag] >= r[lag - 1] && r[lag] >= r[lag + 1])
            {
                var den = r[lag - 1] - 2 * r[lag] + r[lag + 1];
                var shift = Math.Abs(den) > 1e-9 ? 0.5 * (r[lag - 1] - r[lag + 1]) / den : 0;
                f0.Add(fs / (lag + shift));
                break;
            }
        }
    }
    if (f0.Count < 5) return new PitchStats(0, 0, 0, 0);
    f0.Sort();
    var median = f0[f0.Count / 2];
    var st = f0.Select(f => 12 * Math.Log2(f / median)).ToArray();
    var mean = st.Average();
    var sd = Math.Sqrt(st.Sum(v => (v - mean) * (v - mean)) / st.Length);
    var range = st[(int)(st.Length * 0.9)] - st[(int)(st.Length * 0.1)];
    return new PitchStats(median, sd, range, 100.0 * f0.Count / Math.Max(1, spoken));
}

// Silences of 100 ms or more between the first and last sound: count, mean and longest (ms).
static (int N, double Mean, double Max) Pauses(float[] x, int sr)
{
    var quiet = QuietFrames(x, sr, out var frameMs);
    int first = Array.IndexOf(quiet, false), last = Array.LastIndexOf(quiet, false);
    var runs = new List<double>();
    var len = 0;
    for (var i = Math.Max(first, 0); i <= last; i++)
    {
        if (quiet[i]) { len++; continue; }
        if (len * frameMs >= 100) runs.Add(len * frameMs);
        len = 0;
    }
    return runs.Count == 0 ? (0, 0, 0) : (runs.Count, runs.Average(), runs.Max());
}

// Silence the model left at the start (lead) or end (trail) of one piece.
static double Edge(float[] x, int sr, bool lead)
{
    var quiet = QuietFrames(x, sr, out var frameMs);
    var k = 0;
    if (lead) while (k < quiet.Length && quiet[k]) k++;
    else while (k < quiet.Length && quiet[quiet.Length - 1 - k]) k++;
    return k * frameMs;
}

static bool[] QuietFrames(float[] x, int sr, out double frameMs)
{
    var f = sr / 100; // 10 ms
    frameMs = 10;
    var n = x.Length / f;
    var rms = new double[n];
    for (var i = 0; i < n; i++)
    {
        double e = 0;
        for (var j = 0; j < f; j++) e += x[i * f + j] * x[i * f + j];
        rms[i] = Math.Sqrt(e / f);
    }
    var sorted = rms.OrderBy(v => v).ToArray();
    var thr = Math.Max(0.003, (n > 0 ? sorted[(int)(n * 0.95)] : 0) * 0.05); // about 26 dB under the loud parts
    return rms.Select(v => v < thr).ToArray();
}

static void WriteWav(string path, float[] x, int sr)
{
    using var w = new BinaryWriter(File.Create(path));
    var bytes = x.Length * 2;
    w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVE"u8);
    w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(sr); w.Write(sr * 2); w.Write((short)2); w.Write((short)16);
    w.Write("data"u8); w.Write(bytes);
    foreach (var v in x) w.Write((short)Math.Clamp(Math.Round(v * 32767), -32768, 32767));
}

enum Src { Written, Spoken }
enum Mode { Current, Sentence, Whole, FirstThenRest }
record TextSet(string Id, string Markdown, string Spoken);
record Variant(string Name, Src Text, int Sid, float Speed, int Steps, Mode Mode, int PauseMs, int? Seed);
record Result(float[] Heard, List<float[]> Segments, long FirstMs, long SynthMs, long StallMs);
record PitchStats(double Median, double SdSt, double RangeSt, double VoicedPct);
