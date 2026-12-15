using System.Diagnostics;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using WisprSlop.Core;

// wslop — Wispr Slop's engine from the terminal.
// Transcript goes to stdout; everything else goes to stderr, so `wslop listen | clip` captures only your words.

var argList = args.ToList();
if (argList.Count == 0 || argList[0] is "-h" or "--help" or "help")
{
    PrintHelp();
    return 0;
}

var command = argList[0];
argList.RemoveAt(0);

var settings = AppSettings.Load();
var verbose = Take(argList, "-v") | Take(argList, "--verbose");
var raw = Take(argList, "--raw");
if (TakeValue(argList, "--lang") is { } lang) settings.Language = lang;
var modelPath = TakeValue(argList, "--model");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    switch (command)
    {
        case "listen":
        {
            using var transcriber = await LoadAsync();
            using var audio = new AudioCapture();
            audio.Start();
            Err("Listening… press Enter to finish, Ctrl+C to cancel.");
            await WaitForEnterAsync(cts.Token);
            var samples = audio.Stop();
            await TranscribeAndPrint(transcriber, samples);
            return 0;
        }

        case "transcribe":
        {
            if (argList.Count == 0) { Err("Usage: wslop transcribe <audio-file>"); return 2; }
            var file = argList[0];
            if (!File.Exists(file)) { Err($"File not found: {file}"); return 2; }
            using var transcriber = await LoadAsync();
            await TranscribeAndPrint(transcriber, ReadAs16kMono(file));
            return 0;
        }

        default:
            Err($"Unknown command '{command}'.");
            PrintHelp();
            return 2;
    }
}
catch (OperationCanceledException)
{
    Err("Cancelled.");
    return 130;
}
catch (Exception ex)
{
    Err($"Error: {ex.Message}");
    return 1;
}

async Task<Transcriber> LoadAsync()
{
    var path = modelPath;
    if (path is null)
    {
        if (!ModelStore.IsPresent(settings.Model))
        {
            Err($"Downloading model {settings.Model} (one time)…");
            var last = -1;
            await ModelStore.EnsureAsync(settings.Model, new Progress<double>(p =>
            {
                var pct = (int)(p * 100);
                if (pct != last) { last = pct; Console.Error.Write($"\r  {pct}%"); }
            }), cts.Token);
            Console.Error.WriteLine();
        }
        path = ModelStore.PathFor(settings.Model);
    }

    var sw = Stopwatch.StartNew();
    var t = new Transcriber();
    t.Load(path, settings);
    if (verbose) Err($"Model loaded on {t.Backend} in {sw.ElapsedMilliseconds} ms ({Path.GetFileName(path)})");
    return t;
}

async Task TranscribeAndPrint(Transcriber t, float[] samples)
{
    var sw = Stopwatch.StartNew();
    var text = await t.TranscribeAsync(samples, cts.Token);
    if (!raw) text = TextTidy.Clean(text, settings.TidyText);
    if (verbose)
    {
        var secs = samples.Length / (double)AudioCapture.SampleRate;
        Err($"Transcribed {secs:F1}s of audio in {sw.ElapsedMilliseconds} ms ({secs * 1000 / Math.Max(1, sw.ElapsedMilliseconds):F1}x real time)");
    }
    if (text.Length == 0) Err("(no speech detected)");
    else Console.WriteLine(text);
}

static float[] ReadAs16kMono(string file)
{
    using var reader = new AudioFileReader(file);
    ISampleProvider sp = reader;
    if (sp.WaveFormat.Channels == 2) sp = new StereoToMonoSampleProvider(sp);
    else if (sp.WaveFormat.Channels > 2) throw new NotSupportedException("Only mono or stereo audio is supported.");
    if (sp.WaveFormat.SampleRate != AudioCapture.SampleRate)
        sp = new WdlResamplingSampleProvider(sp, AudioCapture.SampleRate);

    var all = new List<float>(AudioCapture.SampleRate * 60);
    var buf = new float[AudioCapture.SampleRate];
    int n;
    while ((n = sp.Read(buf, 0, buf.Length)) > 0)
        all.AddRange(buf.AsSpan(0, n).ToArray());
    return all.ToArray();
}

static async Task WaitForEnterAsync(CancellationToken ct)
{
    var read = Task.Run(Console.ReadLine, CancellationToken.None);
    await read.WaitAsync(ct);
}

static bool Take(List<string> a, string flag) => a.Remove(flag);

static string? TakeValue(List<string> a, string flag)
{
    var i = a.IndexOf(flag);
    if (i < 0 || i + 1 >= a.Count) return null;
    var v = a[i + 1];
    a.RemoveRange(i, 2);
    return v;
}

static void Err(string msg) => Console.Error.WriteLine(msg);

static void PrintHelp() => Console.Error.WriteLine("""
    wslop — Wispr Slop speech-to-text from the terminal (local Whisper, free, offline)

    Usage:
      wslop listen                 Record from the microphone until Enter, print the text
      wslop transcribe <file>      Transcribe an audio file (wav, mp3, m4a, ...)

    Options:
      --lang <code|auto>           Language, e.g. en, hi, es, or auto (default: from settings)
      --model <path>               Use a specific ggml model file
      --raw                        Print Whisper's output without tidying
      -v, --verbose                Show backend and timing on stderr

    Examples:
      wslop listen | clip          Dictate straight to the clipboard
      $msg = wslop listen          Capture dictation into a PowerShell variable
      git commit -m "$(wslop listen)"
    """);
