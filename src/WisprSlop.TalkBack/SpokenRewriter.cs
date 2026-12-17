using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WisprBack.Core;

namespace WisprSlop.TalkBack;

/// <summary>
/// Natural speech: rewrites a short written summary (Claude's recap, or a reply's opening) into what a colleague would
/// say out loud, with a small local model (Qwen3.5-2B, Apache-2.0). The model runs in llama.cpp's llama-server, a child
/// process on 127.0.0.1 using the discrete GPU through Vulkan. It starts on first use or on <see cref="Warm"/> and is
/// killed after <see cref="IdleUnload"/> without requests, so nothing is loaded, running or polling while idle; a Windows
/// job object kills it with this process too.
/// Anything that goes wrong (no model, no GPU, a timeout, an output that fails a check) gives back the input unchanged
/// and logs why. <see cref="RewriteAsync"/> never throws and returns within <see cref="Timeout"/>. Thread-safe.
/// </summary>
public sealed partial class SpokenRewriter : IDisposable
{
    public const string ModelFolder = "qwen3.5-2b";
    public const string ModelFile = "Qwen3.5-2B-Q4_K_M.gguf";
    public const string ServerFolder = "llama.cpp";

    private const int ContextTokens = 2048; // the translator prompt is ~750 tokens + the request + a 300-token answer
    private const int VisionContextTokens = 4096; // a screenshot (at most 1024 image tokens) + the prompt + the answer
    private const int MaxTokens = 80;

    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    private readonly string _serverExe;
    private readonly string _model;
    private readonly string _vision;
    private readonly string? _deviceOverride;
    private readonly object _gate = new();
    private Process? _proc;
    private Task<bool>? _ready;
    private bool _readyVision; // _ready's server has the image reader
    private int _port;
    private Timer? _idleTimer;
    private int _inFlight;
    private long _lastUseTicks = DateTime.UtcNow.Ticks;
    private int _opener;
    private bool _disposed;
    private DateTime _retryAfter;
    private bool _missingLogged;
    private string? _device;
    private bool _deviceChecked;
    private IntPtr _job;

    /// <param name="serverExe">llama-server.exe; default %USERPROFILE%\.wispr-back\llama.cpp\llama-server.exe.</param>
    /// <param name="modelPath">The GGUF model; default %USERPROFILE%\.wispr-back\models\qwen3.5-2b\Qwen3.5-2B-Q4_K_M.gguf.</param>
    /// <param name="device">A llama.cpp device name such as "Vulkan1"; default: the first NVIDIA/AMD/Intel Arc GPU found.</param>
    public SpokenRewriter(string? serverExe = null, string? modelPath = null, string? device = null)
    {
        _serverExe = serverExe ?? Path.Combine(Paths.Dir, ServerFolder, "llama-server.exe");
        _model = modelPath ?? Path.Combine(Paths.ModelsDir, ModelFolder, ModelFile);
        _vision = Path.Combine(Path.GetDirectoryName(_model)!, VisionFile);
        _deviceOverride = device;
    }

    /// <summary>The runtime and the model are installed. (Whether a usable GPU exists is found out on first start.)</summary>
    public bool Available => File.Exists(_serverExe) && File.Exists(_model);

    /// <summary>The model is loaded (the server process is running).</summary>
    public bool IsLoaded { get { lock (_gate) return _proc is { HasExited: false }; } }

    /// <summary>
    /// True while dictation records or transcribes. Loading and a rewrite wait while it is true (within the time limits),
    /// and a rewrite already generating is cancelled when it turns true, so Whisper keeps the GPU to itself (running both
    /// at once doubled Whisper's time in tests). Polled every 50 ms during a rewrite: keep it cheap and thread-safe.
    /// </summary>
    public Func<bool> GpuBusy { get; set; } = () => false;

    /// <summary>Longest a rewrite may take, start-up included; after that the input is used as it is.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The server is stopped (VRAM and RAM freed) after this long without a request.</summary>
    public TimeSpan IdleUnload { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>Summaries shorter than this many words are said as they are.</summary>
    public int MinWords { get; set; } = 12;

    /// <summary>
    /// Starts loading the model (text-only) in the background; a cheap no-op when it is loaded or loading, not installed,
    /// or after a failed start (no discrete GPU) within the retry wait. Call when the user sends a prompt or presses a
    /// shortcut that will need the model. Unlike a request, it does not wait for dictation before loading, so the load
    /// overlaps with speaking and transcribing; only the warm-up generation waits for dictation to end.
    /// </summary>
    public void Warm()
    {
        if (_disposed || !Available) return;
        Touch();
        lock (_gate)
        {
            if (_disposed || DateTime.UtcNow < _retryAfter || ServerUpLocked()) return;
            StartLocked(vision: false, waitForDictation: false);
        }
    }

    /// <summary>
    /// The summary as natural speech in <paramref name="lang"/>, or <paramref name="summary"/> unchanged when the rewrite
    /// is skipped or fails. Hindi (Devanagari) is passed through: the 2B model invented and swapped facts in Hindi tests.
    /// </summary>
    public async Task<string> RewriteAsync(string summary, Lang lang, CancellationToken ct = default)
    {
        var input = (summary ?? "").Trim();
        if (_disposed || WordCount(input) < MinWords || lang == Lang.Hindi) return summary ?? "";
        if (!Available)
        {
            if (!_missingLogged) Log.Info($"Natural speech off: model or llama-server not installed ({_model}, {_serverExe})");
            _missingLogged = true;
            return summary!;
        }

        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);
        Interlocked.Increment(ref _inFlight);
        var stage = "starting the model";
        try
        {
            if (!await EnsureStarted().WaitAsync(cts.Token).ConfigureAwait(false))
            {
                Log.Info("Natural speech skipped: the model did not start");
                return summary!;
            }
            stage = "waiting for dictation";
            while (BusySafe()) await Task.Delay(50, cts.Token).ConfigureAwait(false);

            stage = "generating";
            var cleanInput = lang == Lang.English ? DanglingWord().Replace(input, "") : input;
            var opener = Opener(lang);
            // Running next to Whisper doubled its time in tests, so dictation starting mid-rewrite cancels the rewrite.
            using var gen = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var watch = Task.Run(async () =>
            {
                while (!gen.IsCancellationRequested)
                {
                    if (BusySafe()) { stage = "generating (dictation started)"; gen.Cancel(); return; }
                    await Task.Delay(50).ConfigureAwait(false);
                }
            });
            string raw, finish;
            try { (raw, finish) = await CompleteAsync(cleanInput, lang, opener, gen.Token).ConfigureAwait(false); }
            finally
            {
                gen.Cancel();
                await watch.ConfigureAwait(false);
            }
            var text = Clean(raw.StartsWith(opener, StringComparison.Ordinal) ? raw : opener + " " + raw.TrimStart());
            if (Reject(text, finish, input, lang) is { } why)
            {
                Log.Info($"Natural speech kept the original ({why}) after {sw.ElapsedMilliseconds} ms: \"{Short(text)}\"");
                return summary!;
            }
            Log.Info($"Natural speech: {WordCount(input)} -> {WordCount(text)} words in {sw.ElapsedMilliseconds} ms");
            return text;
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested) Log.Info($"Natural speech gave up while {stage} ({sw.ElapsedMilliseconds} ms, limit {Timeout.TotalSeconds:0.#} s); saying the original");
            return summary!;
        }
        catch (Exception ex)
        {
            Log.Error($"Natural speech failed while {stage}", ex);
            return summary!;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
            Touch();
        }
    }

    // ----- prompt -----

    private const string SystemPrompt =
        """
        You are the voice of a coding assistant. You get a short written status update. Say it out loud to the user the way a friendly coworker would tell them in person what just happened.

        Rules:
        - Keep every fact that matters: what got done, the important numbers, and anything that is not done, not built, not pushed or not tested yet.
        - Use only facts from the update. Never add opinions, praise or guesses, and never call something fast, slow, great or bad unless the update does.
        - Leave out commit hashes, file paths, code identifiers, ports and links unless they are the main point.
        - Casual spoken language with contractions (it's, isn't, we've). Full, natural sentences, never notes.
        - Start with a short opener when it fits, like "Okay," or "So,".
        - Say key combos as words: "Ctrl plus Space".
        - 1 to 3 short sentences, at most 30 words. Skip minor details, but never skip what is not done yet.
        - Speak the language named on the first line.
        - Reply with only the words to say.
        """;

    // The same examples for every language, so the server keeps the whole prefix cached between requests.
    private static readonly (Lang Lang, string In, string Out)[] Examples =
    [
        (Lang.English,
            "Fixed the login timeout in session.ts and pushed it to main as. All 112 tests pass, and the lint step is clean. The retry helper was moved into utils. The staging deploy hasn't run yet, so it isn't live.",
            "Okay, the login timeout's fixed and pushed, and all 112 tests pass. It's not on staging yet, so it isn't live."),
        (Lang.English,
            "The export API now returns CSV and JSON, and a 40 megabytes export takes 2.1 seconds instead of 9 seconds. The handler was split into two functions and the old route still works. Docs aren't updated, and nothing was deployed to 190 or checked by Akash.",
            "So, the export API does CSV and JSON now, and a big export takes 2.1 seconds instead of 9. The docs aren't updated, and nothing's deployed yet."),
        (Lang.Hinglish,
            "Database migration ho gaya hai aur 3 tables update hue hain, users, orders, invoices. Indexes bhi dobara ban gaye hain. Backup db.bak mein save hai. Production pe abhi deploy nahi kiya.",
            "Haan, migration ho gaya aur teen tables update ho gayi, backup bhi save hai. Bas production pe abhi deploy nahi kiya."),
        (Lang.Hindi,
            "डेटाबेस माइग्रेशन हो गया है और 3 टेबल अपडेट हुई हैं, users, orders, invoices। बैकअप db.bak में सेव है। प्रोडक्शन पर अभी डिप्लॉय नहीं किया।",
            "हाँ, डेटाबेस माइग्रेशन हो गया और तीन टेबल अपडेट हो गईं। बैकअप भी सेव है, बस प्रोडक्शन पर अभी डिप्लॉय नहीं किया।"),
    ];

    private static string LanguageLine(Lang lang) => lang switch
    {
        Lang.Hinglish => "Language: Hinglish (Hindi in English letters, never Devanagari)",
        Lang.Hindi => "Language: Hindi (Devanagari script; keep English names in English letters)",
        _ => "Language: English",
    };

    // The answer is started with a neutral opener, rotating so it doesn't always begin the same way. It also pins the
    // language: a Hinglish answer that starts "Haan," stays in Roman letters.
    private string Opener(Lang lang)
    {
        string[] options = lang switch
        {
            Lang.Hinglish => ["Haan,", "Toh,", "Achha,"],
            _ => ["Okay,", "So,", "Alright,"],
        };
        return options[(Interlocked.Increment(ref _opener) & int.MaxValue) % options.Length];
    }

    private static JsonArray Messages(string input, Lang lang, string? opener)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = SystemPrompt } };
        foreach (var (l, i, o) in Examples)
        {
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = LanguageLine(l) + "\n" + i });
            messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = o });
        }
        messages.Add(new JsonObject { ["role"] = "user", ["content"] = LanguageLine(lang) + "\n" + input });
        if (opener is not null) messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = opener });
        return messages;
    }

    private async Task<(string Text, string Finish)> CompleteAsync(string input, Lang lang, string? opener, CancellationToken ct, int maxTokens = MaxTokens)
    {
        var body = new JsonObject
        {
            ["messages"] = Messages(input, lang, opener),
            ["temperature"] = 0,
            ["top_k"] = 1,
            ["max_tokens"] = maxTokens,
            ["cache_prompt"] = true,
        };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync($"http://127.0.0.1:{_port}/v1/chat/completions", content, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"llama-server answered {(int)resp.StatusCode}: {Short(json)}");
        var choice = JsonNode.Parse(json)?["choices"]?[0];
        return (choice?["message"]?["content"]?.GetValue<string>() ?? "", choice?["finish_reason"]?.GetValue<string>() ?? "");
    }

    // ----- guard rails -----

    /// <summary>Quotes, markdown, emoji and "Here's ...:" preambles out; one line.</summary>
    internal static string Clean(string s)
    {
        s = ThinkBlock().Replace(s, " ");
        s = Preamble().Replace(s.Trim(), "");
        s = Markdown().Replace(s, "");
        var sb = new StringBuilder(s.Length);
        foreach (var r in s.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(r);
            if (cat is UnicodeCategory.OtherSymbol or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse) continue;
            sb.Append(r.ToString());
        }
        s = Spaces().Replace(sb.ToString(), " ").Trim();
        return s.Trim('"', '\'', '“', '”', '‘', '’', '«', '»', '`', ' ');
    }

    /// <summary>Why <paramref name="output"/> can't be spoken in place of <paramref name="input"/>, or null when it can.</summary>
    internal static string? Reject(string output, string finish, string input, Lang lang)
    {
        if (output.Length == 0) return "empty";
        if (finish == "length") return "cut off";
        int inWords = WordCount(input), outWords = WordCount(output);
        if (outWords > Math.Max(8, inWords * 3 / 2)) return $"too long ({outWords} words for {inWords})";
        if (outWords < Math.Max(4, inWords * 3 / 10)) return $"too short ({outWords} words for {inWords})";
        if (output.Contains("Language:", StringComparison.OrdinalIgnoreCase)) return "echoed the prompt";
        var known = DigitRuns(input);
        var said = DigitRuns(output);
        foreach (var d in said)
            if (!known.Contains(d)) return $"number {d} is not in the summary";
        // The model drops facts more often than it invents them; these catch the drops seen in tests.
        if (said.Count * 2 < known.Count) return $"dropped numbers ({said.Count} of {known.Count} kept)";
        int inNeg = Negations().Count(input), outNeg = Negations().Count(output);
        if (outNeg < inNeg) return $"dropped something not done yet ({outNeg} of {inNeg} negatives kept)";
        foreach (Match m in Opinion().Matches(output))
            if (!Regex.IsMatch(input, $@"\b{m.Value}\b", RegexOptions.IgnoreCase)) return $"added \"{m.Value}\"";
        var sentences = output.Split(['.', '!', '?'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (sentences.Length != sentences.Distinct(StringComparer.OrdinalIgnoreCase).Count()) return "repeated a sentence";
        if (SpeechText.HasDevanagari(output)) return "Devanagari in a Roman-script answer";
        return null;
    }

    private static HashSet<string> DigitRuns(string s)
    {
        var set = new HashSet<string>();
        foreach (Match m in Digits().Matches(s))
        {
            var ascii = new StringBuilder(m.Length);
            foreach (var c in m.Value) ascii.Append(c is >= '०' and <= '९' ? (char)('0' + (c - '०')) : c);
            set.Add(ascii.ToString().TrimStart('0') is { Length: > 0 } t ? t : "0");
        }
        return set;
    }

    private static int WordCount(string s) => s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static string Short(string s) => s.Length <= 160 ? s : s[..160] + "…";

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline)]
    private static partial Regex ThinkBlock();

    [GeneratedRegex(@"^(?:(?:here(?:'|’)?s|here is|sure|spoken(?: version)?|output|answer|rewrite|rewritten)\b[^:\n]{0,60}:\s*)", RegexOptions.IgnoreCase)]
    private static partial Regex Preamble();

    [GeneratedRegex(@"\*\*|__|`|^#+\s*|(?<=^|\n)\s*(?:[-*•]|\d+\.)\s+", RegexOptions.Multiline)]
    private static partial Regex Markdown();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"[0-9०-९]+")]
    private static partial Regex Digits();

    // English and Hinglish negatives ("isn't", "nothing", "untested", "nahi").
    [GeneratedRegex(@"\b(?:not|no|nothing|never|none|nor|\w+n['’]t|cannot|un\w+ed|nahi|nahin)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Negations();

    // Judgements a summary rarely makes and the model likes to add ("blazing fast", "super smooth").
    [GeneratedRegex(@"\b(?:blazing|super|great|awesome|amazing|perfect(?:ly)?|excellent|fantastic|impressive|nice|smooth(?:ly)?|fast|faster|quick(?:ly)?|slow|huge|easy|easily|lightning)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Opinion();

    // SpeechText drops hashes and ids but leaves the word before them: "pushed as." → "pushed." (English only).
    [GeneratedRegex(@"\s+(?:as|named|called|at)(?=[.;:,!?](?:\s|$))", RegexOptions.IgnoreCase)]
    private static partial Regex DanglingWord();

    // ----- server lifecycle -----

    private bool BusySafe()
    {
        try { return GpuBusy(); }
        catch { return false; }
    }

    private void Touch()
    {
        Interlocked.Exchange(ref _lastUseTicks, DateTime.UtcNow.Ticks);
        lock (_gate)
        {
            if (_proc is null || _disposed) return;
            _idleTimer ??= new Timer(_ => IdleCheck());
            _idleTimer.Change(IdleUnload, System.Threading.Timeout.InfiniteTimeSpan); // one-shot, re-armed on each use
        }
    }

    private void IdleCheck()
    {
        var idle = DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastUseTicks), DateTimeKind.Utc);
        lock (_gate)
        {
            if (_proc is null) return;
            if (Volatile.Read(ref _inFlight) > 0 || idle < IdleUnload - TimeSpan.FromSeconds(1))
            {
                _idleTimer?.Change(Volatile.Read(ref _inFlight) > 0 ? TimeSpan.FromSeconds(10) : IdleUnload - idle, System.Threading.Timeout.InfiniteTimeSpan);
                return;
            }
            StopLocked();
        }
        Log.Info("Natural speech model unloaded after idle time");
    }

    /// <summary>The running (or loading) server, started text-only when none is; any server answers text requests.</summary>
    private Task<bool> EnsureStarted()
    {
        lock (_gate)
        {
            if (_disposed || DateTime.UtcNow < _retryAfter) return Task.FromResult(false);
            if (ServerUpLocked()) return _ready!;
            return StartLocked(vision: false);
        }
    }

    // _ready is loading, or finished loading and its process still runs.
    private bool ServerUpLocked() =>
        _ready is not null && (!_ready.IsCompleted || (_ready.Result && _proc is { HasExited: false }));

    // Call under _gate. Replaces any server with a new one; vision adds the image reader and a bigger context.
    private Task<bool> StartLocked(bool vision, bool waitForDictation = true)
    {
        StopLocked();
        _readyVision = vision;
        var ready = Task.Run(() => StartAsync(vision, waitForDictation));
        _ready = ready;
        // After a failed start (crash, no GPU), wait a while before trying again instead of on every reply.
        ready.ContinueWith(t => { if (!t.Result) lock (_gate) _retryAfter = DateTime.UtcNow.AddMinutes(2); }, TaskScheduler.Default);
        return ready;
    }

    private async Task<bool> StartAsync(bool vision, bool waitForDictation)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            // Loading moves ~1.3 GB to the GPU; a request doesn't do it while Whisper is transcribing. Warm() does, so
            // the load overlaps with dictation, and waits only before the warm-up generation below.
            var waitUntil = DateTime.UtcNow.AddSeconds(30);
            while (waitForDictation && BusySafe() && DateTime.UtcNow < waitUntil) await Task.Delay(100).ConfigureAwait(false);

            var device = FindDevice();
            if (device is null) return false;

            var port = FreePort();
            var psi = new ProcessStartInfo(_serverExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(_serverExe)!,
            };
            // With the image reader: room for one screenshot (at most 1024 image tokens) plus the prompt and answer.
            var context = vision ? VisionContextTokens : ContextTokens;
            foreach (var a in new[]
                     {
                         "-m", _model, "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture),
                         "-dev", device, "-ngl", "99", "-c", context.ToString(CultureInfo.InvariantCulture),
                         "-np", "1", "-t", "2", "--reasoning", "off", "--cache-ram", "0", "--no-webui", "--log-colors", "off",
                     })
                psi.ArgumentList.Add(a);
            if (vision)
            {
                foreach (var a in new[] { "--mmproj", _vision, "--image-max-tokens", "1024" })
                    psi.ArgumentList.Add(a);
            }

            var tail = new Queue<string>();
            var proc = new Process { StartInfo = psi };
            DataReceivedEventHandler keep = (_, e) =>
            {
                if (e.Data is null) return;
                lock (tail)
                {
                    tail.Enqueue(e.Data);
                    while (tail.Count > 12) tail.Dequeue();
                }
            };
            proc.OutputDataReceived += keep;
            proc.ErrorDataReceived += keep;
            proc.Start();
            AddToJob(proc);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            lock (_gate)
            {
                if (_disposed) { Kill(proc); return false; }
                _proc = proc;
                _port = port;
            }

            // Ready when /health says so (it answers 503 while loading).
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                if (proc.HasExited)
                {
                    string last;
                    lock (tail) last = string.Join(" | ", tail);
                    Log.Error($"Natural speech model exited while loading (code {proc.ExitCode}): {Short(last)}");
                    return false;
                }
                try
                {
                    using var r = await Http.GetAsync($"http://127.0.0.1:{port}/health").WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    if (r.StatusCode == HttpStatusCode.OK) break;
                }
                catch (Exception) { }
                await Task.Delay(100).ConfigureAwait(false);
            }
            if (DateTime.UtcNow >= deadline)
            {
                Log.Error("Natural speech model did not get ready within 60 s");
                lock (_gate) StopLocked();
                return false;
            }

            // One short request so the shared prompt prefix is cached and the GPU code paths are set up before the first reply.
            // It computes on the GPU, so not next to Whisper.
            waitUntil = DateTime.UtcNow.AddSeconds(30);
            while (BusySafe() && DateTime.UtcNow < waitUntil) await Task.Delay(50).ConfigureAwait(false);
            try { await CompleteAsync("Okay.", Lang.English, null, CancellationToken.None, maxTokens: 1).WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false); }
            catch (Exception ex) { Log.Error("Natural speech warm-up request failed", ex); }

            Log.Info($"Natural speech model loaded{(vision ? " with the image reader" : "")} in {sw.ElapsedMilliseconds} ms on {device} (pid {proc.Id}, port {port})");
            Touch();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Natural speech model could not start", ex);
            lock (_gate) StopLocked();
            return false;
        }
    }

    // The first discrete GPU llama.cpp sees ("Vulkan1: NVIDIA GeForce RTX 3050 ... (3892 MiB, 3308 MiB free)").
    // Integrated GPUs and the CPU are too slow for a reply-time rewrite (12-19 tokens/s measured vs ~55 on the RTX 3050).
    private string? FindDevice()
    {
        if (_deviceOverride is not null) return _deviceOverride;
        if (_deviceChecked) return _device;
        _deviceChecked = true;
        try
        {
            var psi = new ProcessStartInfo(_serverExe, "--list-devices")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var stderr = p.StandardError.ReadToEndAsync();
            var output = p.StandardOutput.ReadToEnd() + "\n" + stderr.GetAwaiter().GetResult();
            if (!p.WaitForExit(15000)) Kill(p);
            foreach (Match m in DeviceLine().Matches(output))
            {
                if (DiscreteGpu().IsMatch(m.Groups["name"].Value))
                {
                    _device = m.Groups["dev"].Value;
                    Log.Info($"Natural speech will use {_device}: {m.Groups["name"].Value.Trim()}");
                    return _device;
                }
            }
            Log.Info("Natural speech off: no discrete GPU found by llama.cpp");
        }
        catch (Exception ex)
        {
            Log.Error("Natural speech could not list GPUs", ex);
        }
        return null;
    }

    [GeneratedRegex(@"^\s*(?<dev>(?:Vulkan|CUDA|ROCm)\d+)\s*:\s*(?<name>[^(\r\n]+)", RegexOptions.Multiline)]
    private static partial Regex DeviceLine();

    [GeneratedRegex(@"NVIDIA|GeForce|RTX|Quadro|Radeon RX|Radeon Pro|Arc\(TM\) [AB]|Arc [AB]\d", RegexOptions.IgnoreCase)]
    private static partial Regex DiscreteGpu();

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private void StopLocked()
    {
        _idleTimer?.Dispose();
        _idleTimer = null;
        if (_proc is { } p)
        {
            Kill(p);
            p.Dispose();
        }
        _proc = null;
        _ready = null;
    }

    private static void Kill(Process p)
    {
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
            }
        }
        catch (Exception) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
            if (_job != IntPtr.Zero) CloseHandle(_job);
            _job = IntPtr.Zero;
        }
    }

    // ----- job object: the server dies with this process, even on a crash -----

    private void AddToJob(Process p)
    {
        try
        {
            lock (_gate)
            {
                if (_job == IntPtr.Zero)
                {
                    var job = CreateJobObject(IntPtr.Zero, null);
                    if (job == IntPtr.Zero) return;
                    var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                    var ptr = Marshal.AllocHGlobal(size);
                    try
                    {
                        Marshal.StructureToPtr(info, ptr, false);
                        if (!SetInformationJobObject(job, 9 /* ExtendedLimitInformation */, ptr, (uint)size)) { CloseHandle(job); return; }
                    }
                    finally { Marshal.FreeHGlobal(ptr); }
                    _job = job;
                }
                if (!AssignProcessToJobObject(_job, p.Handle))
                    Log.Info($"Natural speech: could not tie llama-server to the app (error {Marshal.GetLastWin32Error()})");
            }
        }
        catch (Exception ex)
        {
            Log.Error("Natural speech: job object failed", ex);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
