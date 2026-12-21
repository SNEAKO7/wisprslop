using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using WisprBack.Core;
using EventLog = WisprBack.Core.EventLog;
using Forms = System.Windows.Forms;

namespace WisprSlop.TalkBack;

/// <summary>
/// Talk back: reads Claude Code's replies aloud with a local voice, inside Wispr Slop. Flow: a Claude hook (wback.exe)
/// sends each event over the pipe → the session board is updated → the narrator decides what to say → the speaker
/// says it, unless talk back is muted, you are dictating, another app uses a microphone, or you have moved on.
/// It has no window or tray icon of its own: the host shows <see cref="Level"/>, <see cref="Caption"/> and
/// <see cref="Notice"/> in its pill and puts <see cref="BuildMenu"/> in its tray menu.
/// Create, start and dispose it on the UI thread.
/// </summary>
public sealed class TalkBack : IDisposable
{
    private readonly Dispatcher _ui;
    private readonly Settings _settings;
    private readonly SessionBoard _board = new();
    private Mutex? _appMutex;
    private bool _ownsAppMutex;
    private Speaker? _speaker;
    private SpokenRewriter? _rewriter;
    private PipeServer? _pipe;
    private Hotkeys? _hotkeys;
    private FileSystemWatcher? _settingsWatcher;
    private DispatcherTimer? _reloadDebounce;
    private string _hold = "";
    private volatile bool _speaking;
    private bool _dictationCheckFailed;
    private Forms.ToolStripMenuItem? _statusItem;
    private Forms.ToolStripMenuItem? _muteItem;

    public TalkBack(Dispatcher ui)
    {
        _ui = ui;
        // Loaded here (not in Start) so the menu shows the right state whether it is built before or after Start.
        _settings = Settings.Load();
    }

    /// <summary>
    /// True while Wispr Slop records or transcribes: speech does not start, and stops, while it is true.
    /// Called on the voice thread before each utterance and every ~120 ms while one plays: keep it cheap and thread-safe.
    /// </summary>
    public Func<bool> DictationActive { get; set; } = () => false;

    /// <summary>0..1 peak level of what is playing, for the pill's bars.</summary>
    public float Level => _speaker?.Level ?? 0f;

    /// <summary>Words spoken so far in the current utterance (the last 40); "" when not speaking. Cheap to poll.</summary>
    public string Caption => _speaker?.Caption ?? "";

    /// <summary>Whether an utterance is playing (from its first audio until it ends), as last reported by <see cref="SpeakingChanged"/>.</summary>
    public bool IsSpeaking => _speaking;

    /// <summary>Raised on the UI thread: true when an utterance's audio starts, false when it ends.</summary>
    public event Action<bool>? SpeakingChanged;

    /// <summary>Raised on the UI thread with a short message for the pill, e.g. "Talk back muted".</summary>
    public event Action<string>? Notice;

    public void Start()
    {
        if (!_ui.CheckAccess())
        {
            _ui.Invoke(Start);
            return;
        }

        // Hooks check this mutex so they never wait on a pipe nobody serves.
        _appMutex = new Mutex(true, Paths.AppMutexName, out _ownsAppMutex);
        if (!_ownsAppMutex)
            Log.Info("WARNING: another app (the old Wispr Back?) already holds the talk-back mutex; starting anyway, both now serve the pipe");

        Directory.CreateDirectory(Paths.Dir);

        // Rebuild what every session was doing from the last 12 hours of events, so status works at once.
        foreach (var ev in EventLog.ReadSince(DateTimeOffset.Now.AddHours(-12))) _board.Apply(ev);

        _rewriter = new SpokenRewriter { GpuBusy = Dictating };
        _speaker = new Speaker(_settings) { MicCheck = MicCheck, Rewriter = _rewriter };
        _speaker.CurrentChanged += _ => _ui.BeginInvoke(() => RefreshStatus());
        _speaker.PlayingChanged += on => _ui.BeginInvoke(() =>
        {
            _speaking = on;
            SpeakingChanged?.Invoke(on);
        });
        _speaker.HoldChanged += app => _ui.BeginInvoke(() =>
        {
            _hold = app;
            RefreshStatus();
        });

        _hotkeys = new Hotkeys();
        var failures = new List<string>();
        void Bind(string combo, Action action) { if (_hotkeys.Register(combo, action) is { } err) failures.Add(err); }
        Bind(_settings.HotkeyStop, StopAll);
        Bind(_settings.HotkeyRepeat, Repeat);
        Bind(_settings.HotkeyStatus, () => SpeakStatus(force: true));
        Bind(_settings.HotkeyMute, ToggleMute);
        Bind(_settings.HotkeyReadSelection, () => _ = ReadSelectionAsync());
        Bind(_settings.HotkeyDetails, ReadFullReply);
        foreach (var f in failures) Log.Error("Shortcut not registered: " + f);

        _pipe = new PipeServer(msg => _ui.Invoke(() => Handle(msg)), HandleSlow);
        _pipe.Start();
        WatchSettings();

        RefreshStatus();
        Log.Info($"Talk back started (muted: {_settings.Muted}, sessions known: {_board.All.Count}, shortcut problems: {failures.Count})");
    }

    public void StopAll() => _speaker?.StopAll();

    public void StopCurrent() => _speaker?.StopCurrent();

    // Dictation always holds speech; other apps' microphones only when "stay quiet while a microphone is in use" is on.
    private (bool Busy, string App) MicCheck()
    {
        if (Dictating()) return (true, "Wispr Slop");
        return _settings.HoldWhileMicInUse ? MicMonitor.Check(_settings.IgnoreMicApps) : (false, "");
    }

    private bool Dictating()
    {
        try
        {
            return DictationActive();
        }
        catch (Exception ex)
        {
            if (!_dictationCheckFailed) Log.Error("DictationActive check failed", ex);
            _dictationCheckFailed = true;
            return false;
        }
    }

    // ----- pipe commands -----

    /// <summary>The prompt translator for <c>wback translate</c>: runs on the local model.</summary>
    private Task<string>? HandleSlow(JsonObject msg)
    {
        if (Str(msg, "cmd") == "do")
            return RunCommand is { } run ? run(Str(msg, "text")) : Task.FromResult("voice control isn't ready");
        if (Str(msg, "cmd") == "write")
            return RunWrite is { } write ? write(Str(msg, "text")) : Task.FromResult("write for me isn't ready");
        if (Str(msg, "cmd") != "translate") return null;
        if (!_settings.TranslatePrompts || _rewriter is not { } rw) return Task.FromResult(""); // switched off: no rewrite
        return Translate(rw, Str(msg, "text"));
    }

    private static async Task<string> Translate(SpokenRewriter rw, string text) =>
        await rw.TranslatePromptAsync(text, TimeSpan.FromSeconds(7)).ConfigureAwait(false) ?? "";

    /// <summary>The Slop translator switch at the top of the menu: whether Ctrl + Win rewrites what you dictate.</summary>
    public bool TranslatorOn => _settings.TranslatePrompts;

    /// <summary>
    /// Ctrl + Win: the developer-ready prompt for a dictated one ("Translated", then "Done when"), and the better-words
    /// line for the pill; null when the local model is missing, not ready in time, or its answer fails a check.
    /// </summary>
    public async Task<(string Prompt, string BetterWords)?> RewritePromptAsync(string said)
    {
        if (_rewriter is not { } rw) return null;
        // A cold start loads the model first (about 6 s measured), so this waits longer than wback translate does.
        if (await rw.TranslatePromptAsync(said, TimeSpan.FromSeconds(15)).ConfigureAwait(false) is not { } lines) return null;

        string Field(string label) =>
            lines.Split('\n').FirstOrDefault(l => l.StartsWith(label, StringComparison.Ordinal))?[label.Length..].Trim() ?? "";
        var prompt = Field("Translated:");
        if (Field("Done when:") is { Length: > 0 } done) prompt += " Done when: " + done;
        var better = Field("Better words:");
        return (prompt, better.Length > 0 ? "Better words: " + better : "");
    }

    /// <summary>
    /// Text you typed and selected, rewritten by the local model as a senior developer's prompt, for pasting over the
    /// selection: the asks (numbered on their own lines when there are several), then how to check it worked. Null when
    /// the model is missing, not done within <paramref name="limit"/>, or its answer fails a check.
    /// </summary>
    public async Task<(string Prompt, string BetterWords)?> RewriteTypedAsync(string text, TimeSpan limit)
    {
        if (_rewriter is not { } rw) return null;
        if (await rw.TranslatePromptAsync(text, limit).ConfigureAwait(false) is not { } lines) return null;

        string Field(string label) =>
            lines.Split('\n').FirstOrDefault(l => l.StartsWith(label, StringComparison.Ordinal))?[label.Length..].Trim() ?? "";
        var prompt = PromptText.NumberedLines(Field("Translated:"));
        if (prompt.Length == 0) return null;
        if (Field("Done when:") is { Length: > 0 } done) prompt += "\n\nDone when: " + done;
        var better = Field("Better words:");
        return (prompt, better.Length > 0 ? "Better words: " + better : "");
    }

    /// <summary>"Write for me": the text to type for what was said, using the window's text; null when there is none.</summary>
    public Task<string?> WriteForMeAsync(string said, string windowText, string app, TimeSpan limit) =>
        _rewriter?.WriteForMeAsync(said, windowText, app, limit) ?? Task.FromResult<string?>(null);

    /// <summary>The local model is installed, so a rewrite can run.</summary>
    public bool RewriterAvailable => _rewriter?.Available == true;

    private string Handle(JsonObject msg)
    {
        var cmd = Str(msg, "cmd");
        switch (cmd)
        {
            case "hook":
                if (msg["event"] is JsonObject evJson && HookEvent.FromLogLine(evJson.ToJsonString()) is { } ev) OnHook(ev);
                return "";
            case "say":
            {
                var force = Str(msg, "force") == "1";
                if (_settings.Muted && !force) return "muted (use --force to speak anyway)";
                var text = Str(msg, "text");
                var lang = LanguageDetect.Detect(text);
                _speaker?.Enqueue(new Utterance(SpeechText.ForSpeech(text, 0, lang), Priority.Reply, "say", "say", lang));
                return "ok";
            }
            case "stop":
                StopAll();
                return "ok";
            case "mute":
                SetMuted(true);
                return "muted";
            case "unmute":
                SetMuted(false);
                return "unmuted";
            case "repeat":
                Repeat();
                return "ok";
            case "details":
                ReadFullReply();
                return "ok";
            case "status":
            {
                var text = _board.StatusSpeech(DateTimeOffset.Now, _board.CurrentLang);
                if (Str(msg, "speak") == "1") SpeakStatus(force: true);
                return text;
            }
            case "ping":
            {
                using var me = Process.GetCurrentProcess();
                return $"ok; muted={_settings.Muted}; voice loaded={_speaker?.IsLoaded}; queue={_speaker?.QueueLength}; " +
                       $"memory={me.PrivateMemorySize64 >> 20} MB (managed {GC.GetTotalMemory(false) >> 20} MB)";
            }
            default:
                return "unknown command";
        }
    }

    private void OnHook(HookEvent ev)
    {
        var s = _board.Apply(ev);

        // You wrote again (or pressed Esc) in this session: its old reply is no longer news.
        if (ev.IsHumanPrompt)
        {
            _speaker?.StopSession(s.Id);
            if (!_settings.Muted) _speaker?.Warm(); // load the voice while Claude thinks
        }
        if (ev.Event == "Interrupt") _speaker?.StopSession(s.Id);

        // Keep the natural-speech model loaded while the chat you're in works (every hook re-arms its idle unload),
        // so a turn longer than the unload time doesn't end in a cold start past the rewrite's time limit.
        if (!_settings.Muted && _settings.NaturalSpeech && Narrator.SummaryMode(_settings)
            && ev.Event is not ("SessionEnd" or "Interrupt") && _board.Foreground?.Id == s.Id)
            _rewriter?.Warm();

        RefreshStatus();
        if (_settings.Muted) return;
        if (Narrator.Decide(ev, _board, _settings) is { } u) _speaker?.Enqueue(u);
    }

    // ----- actions -----

    private void SpeakStatus(bool force)
    {
        if (_settings.Muted && !force) return;
        var lang = _board.CurrentLang;
        _speaker?.StopAll();
        _speaker?.Enqueue(new Utterance(_board.StatusSpeech(DateTimeOffset.Now, lang), Priority.NeedsYou, "status", "status", lang));
    }

    private void Repeat()
    {
        var last = _speaker?.LastSpoken;
        if (last is null)
        {
            var fg = _board.Foreground;
            if (fg is null || fg.LastReply.Length == 0) { Notify("Nothing to repeat yet"); return; }
            var (text, lang) = Narrator.ReplyText(fg.LastReply, _settings, () => "");
            last = new Utterance(text, Priority.Reply, fg.Id, "reply", lang) { Full = fg.LastReply };
        }
        _speaker?.StopAll();
        _speaker?.Enqueue(last with { Created = DateTimeOffset.Now, Kind = "repeat" });
    }

    // Details on request: the whole reply behind what was last said (a summary or a one-line announcement),
    // else the last reply of the chat you are in.
    private void ReadFullReply()
    {
        string full, sessionId;
        if (_speaker?.LastSpoken is { Full.Length: > 0 } last) (full, sessionId) = (last.Full, last.SessionId);
        else if (_board.Foreground is { LastReply.Length: > 0 } fg) (full, sessionId) = (fg.LastReply, fg.Id);
        else { Notify("No reply to read yet"); return; }

        var lang = LanguageDetect.Detect(full);
        var text = SpeechText.ForSpeech(full, _settings.MaxWords, lang);
        if (text.Length == 0) { Notify("Nothing to read in that reply"); return; }
        _speaker?.StopAll();
        _speaker?.Enqueue(new Utterance(text, Priority.Reply, sessionId, "details", lang) { Full = full });
    }

    private void TestVoice()
    {
        var lang = _board.CurrentLang;
        var text = lang switch
        {
            Lang.Hinglish => "Haan, main Wispr Slop hoon. Claude ka jawab main padh ke sunaunga.",
            Lang.Hindi => "नमस्ते, मैं Wispr Slop हूँ। Claude के जवाब मैं पढ़कर सुनाऊँगा।",
            _ => "Hi, this is Wispr Slop. I'll read Claude's replies out loud.",
        };
        _speaker?.StopAll();
        _speaker?.Enqueue(new Utterance(text, Priority.Reply, "test", "test", lang));
    }

    private async Task ReadSelectionAsync()
    {
        var text = await SelectionReader.ReadAsync();
        if (string.IsNullOrWhiteSpace(text)) { Notify("Nothing selected"); return; }
        var lang = LanguageDetect.Detect(text);
        _speaker?.StopAll();
        _speaker?.Enqueue(new Utterance(SpeechText.ForSpeech(text, 0, lang), Priority.Reply, "selection", "selection", lang));
    }

    private void ToggleMute() => SetMuted(!_settings.Muted);

    private void SetMuted(bool muted)
    {
        _settings.Muted = muted;
        if (muted) _speaker?.StopAll();
        SaveSettings();
        SyncMute();
        Notify(muted ? "Talk back muted" : "Talk back on");
        RefreshStatus();
    }

    private void SaveSettings()
    {
        _settings.Save();
        _speaker?.UpdateSettings(_settings);
    }

    private void Notify(string message)
    {
        if (_ui.CheckAccess()) Notice?.Invoke(message);
        else _ui.BeginInvoke(() => Notice?.Invoke(message));
    }

    // ----- menu -----

    /// <summary>The prompt translator's on/off for the top of the host's menu. Call once, on the UI thread.</summary>
    public Forms.ToolStripMenuItem BuildVoiceControlToggle() =>
        Toggle("Voice control: Ctrl+Shift+Space does what you say (local AI)", () => _settings.VoiceControl, v => _settings.VoiceControl = v);

    /// <summary>Runs a voice command given as text (wback do), on the host's voice control; returns its result line.</summary>
    public Func<string, Task<string>>? RunCommand { get; set; }

    /// <summary>wback write: the app's write-for-me flow for the window in front (set by the app).</summary>
    public Func<string, Task<string>>? RunWrite { get; set; }

    /// <summary>The Voice control switch at the top of the menu.</summary>
    public bool VoiceControlOn => _settings.VoiceControl;

    /// <summary>Ctrl + Shift + Space: the local model's one action for a spoken command, as JSON; null when it has none in time.</summary>
    public Task<string?> ChooseActionAsync(string said, string screen) =>
        _rewriter?.ChooseActionAsync(said, screen, TimeSpan.FromSeconds(15)) ?? Task.FromResult<string?>(null);

    /// <summary>Goal mode: the next action toward a goal given the steps done (one per line), "done" included; null when none in time.</summary>
    public Task<string?> ChooseNextAsync(string goal, string done, string screen) =>
        _rewriter?.ChooseNextAsync(goal, done, screen, TimeSpan.FromSeconds(15)) ?? Task.FromResult<string?>(null);

    /// <summary>Starts loading the local model now (a shortcut that may need it went down); no-op when loaded.</summary>
    public void WarmModel() => _rewriter?.Warm();

    /// <summary>Puts voice control's prompt for this screen in the model's cache while the user speaks; no-op when not loaded.</summary>
    public Task PrimeAsync(string screen) => _rewriter?.PrimeAsync(screen) ?? Task.CompletedTask;

    /// <summary>What an image shows, written by the local model (voice control's "describe"); null without the image reader.</summary>
    public Task<string?> DescribeImageAsync(byte[] png) =>
        _rewriter?.DescribeImageAsync(png, TimeSpan.FromSeconds(30)) ?? Task.FromResult<string?>(null);

    /// <summary>Reads text aloud now (voice control's "read the screen"), even when replies are muted.</summary>
    public void Say(string text)
    {
        var lang = LanguageDetect.Detect(text);
        _speaker?.StopAll();
        _speaker?.Enqueue(new Utterance(SpeechText.ForSpeech(text, 0, lang), Priority.Reply, "screen", "screen", lang));
    }

    public Forms.ToolStripMenuItem BuildTranslatorToggle() =>
        Toggle("Slop translator: Ctrl+Win types a dev-ready prompt (local AI)", () => _settings.TranslatePrompts, v => _settings.TranslatePrompts = v);

    /// <summary>The "Talk back" submenu for the host's tray menu. Call once, on the UI thread.</summary>
    public Forms.ToolStripMenuItem BuildMenu()
    {
        var st = _settings;
        var root = new Forms.ToolStripMenuItem("Talk back");
        var items = root.DropDownItems;

        _statusItem = new Forms.ToolStripMenuItem("Starting…") { Enabled = false };
        items.Add(_statusItem);
        items.Add(new Forms.ToolStripMenuItem($"{st.HotkeyStop} stop · {st.HotkeyRepeat} repeat · {st.HotkeyStatus} status") { Enabled = false });
        items.Add(new Forms.ToolStripMenuItem($"{st.HotkeyDetails} full reply · {st.HotkeyReadSelection} reads selected text") { Enabled = false });
        items.Add(new Forms.ToolStripSeparator());

        _muteItem = new Forms.ToolStripMenuItem($"Mute ({st.HotkeyMute})") { Checked = st.Muted };
        _muteItem.Click += (_, _) => ToggleMute();
        items.Add(_muteItem);
        items.Add("Stop talking", null, (_, _) => StopAll());
        items.Add("Repeat last", null, (_, _) => Repeat());
        items.Add("Read the full last reply", null, (_, _) => ReadFullReply());
        items.Add("Say status of all sessions", null, (_, _) => SpeakStatus(force: true));
        items.Add("Test voice", null, (_, _) => TestVoice());
        items.Add(new Forms.ToolStripSeparator());

        items.Add(Toggle("Read replies of the chat I'm in", () => st.ReadActiveReplies, v => st.ReadActiveReplies = v));
        items.Add(Toggle($"Summarise replies (full text with {st.HotkeyDetails})", () => Narrator.SummaryMode(st), v => st.ReplyMode = v ? "summary" : "full"));
        items.Add(Toggle("Natural speech (local AI)", () => st.NaturalSpeech, v => st.NaturalSpeech = v));
        items.Add(Toggle("One line when another session finishes", () => st.AnnounceOtherSessions, v => st.AnnounceOtherSessions = v));
        items.Add(Toggle("Tell me when a session needs me", () => st.AnnounceNeedsYou, v => st.AnnounceNeedsYou = v));
        items.Add(Toggle("Announce subagents", () => st.AnnounceSubagents, v => st.AnnounceSubagents = v));
        items.Add(Toggle("Stay quiet while a microphone is in use", () => st.HoldWhileMicInUse, v => st.HoldWhileMicInUse = v));
        items.Add(Toggle("Claude answers in my language (Hindi / Hinglish)", () => st.MirrorLanguage, v => st.MirrorLanguage = v));

        var voice = new Forms.ToolStripMenuItem("Voice");
        for (var i = 0; i < 10; i++)
        {
            var id = i;
            var item = new Forms.ToolStripMenuItem(i < 5 ? $"Female {i + 1}" : $"Male {i - 4}") { Checked = st.Voice == id };
            item.Click += (_, _) =>
            {
                st.Voice = id;
                foreach (Forms.ToolStripMenuItem v in voice.DropDownItems) v.Checked = v == item;
                SaveSettings();
                TestVoice();
            };
            voice.DropDownItems.Add(item);
        }
        items.Add(voice);

        var speed = new Forms.ToolStripMenuItem("Speed");
        foreach (var s in new[] { 0.9f, 1.0f, 1.05f, 1.15f, 1.25f, 1.4f })
        {
            var value = s;
            var item = new Forms.ToolStripMenuItem($"{value:0.##}x") { Checked = Math.Abs(st.Speed - value) < 0.001 };
            item.Click += (_, _) =>
            {
                st.Speed = value;
                foreach (Forms.ToolStripMenuItem v in speed.DropDownItems) v.Checked = v == item;
                SaveSettings();
                TestVoice();
            };
            speed.DropDownItems.Add(item);
        }
        items.Add(speed);
        items.Add(new Forms.ToolStripSeparator());

        items.Add("Open talk-back settings", null, (_, _) => Open(Paths.SettingsFile, ensureSettings: true));
        items.Add("Open talk-back log", null, (_, _) => Open(Paths.LogFile));
        items.Add("Open event log folder", null, (_, _) => Open(Paths.EventsDir));

        RefreshStatus();
        return root;
    }

    private Forms.ToolStripMenuItem Toggle(string text, Func<bool> get, Action<bool> set)
    {
        var item = new Forms.ToolStripMenuItem(text) { Checked = get(), CheckOnClick = true };
        item.CheckedChanged += (_, _) => { set(item.Checked); SaveSettings(); };
        return item;
    }

    private void Open(string path, bool ensureSettings = false)
    {
        try
        {
            if (ensureSettings && !File.Exists(path)) _settings.Save();
            if (!File.Exists(path) && !Directory.Exists(path)) return;
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"Could not open {path}", ex);
        }
    }

    private void SyncMute()
    {
        if (_muteItem is not null) _muteItem.Checked = _settings.Muted;
    }

    private void RefreshStatus()
    {
        if (_statusItem is null) return;
        string text;
        if (_settings.Muted) text = "Muted";
        else if (_speaker?.Current is { } u) text = "Speaking" + (_board.Get(u.SessionId) is { } s ? ": " + s.Label : "");
        else if (_hold.Length > 0) text = $"Waiting: microphone in use by {_hold}";
        else text = "Listening for Claude";
        var working = _board.All.Count(s => s.State == SessionState.Working && DateTimeOffset.Now - s.LastActivity < TimeSpan.FromHours(6));
        if (working > 0) text += $" · {working} working";
        _statusItem.Text = text;
    }

    // Edits to settings.json (by hand or by another tool) apply without a restart.
    private void WatchSettings()
    {
        var debounce = new DispatcherTimer(DispatcherPriority.Normal, _ui) { Interval = TimeSpan.FromMilliseconds(400) };
        _reloadDebounce = debounce;
        debounce.Tick += (_, _) =>
        {
            debounce.Stop();
            var fresh = Settings.Load();
            if (fresh.Muted != _settings.Muted && fresh.Muted) _speaker?.StopAll();
            CopySettings(fresh, _settings);
            _speaker?.UpdateSettings(_settings);
            SyncMute();
            RefreshStatus();
        };
        _settingsWatcher = new FileSystemWatcher(Paths.Dir, "settings.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.FileName,
            EnableRaisingEvents = true,
        };
        FileSystemEventHandler kick = (_, _) => _ui.BeginInvoke(() => { debounce.Stop(); debounce.Start(); });
        _settingsWatcher.Changed += kick;
        _settingsWatcher.Created += kick;
    }

    private static void CopySettings(Settings from, Settings to)
    {
        foreach (var p in typeof(Settings).GetProperties().Where(p => p.CanRead && p.CanWrite))
            p.SetValue(to, p.GetValue(from));
    }

    private static string Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    /// <summary>Stops everything and gives back the pipe, shortcuts and mutex. Call on the UI thread.</summary>
    public void Dispose()
    {
        Log.Info("Talk back stopping");
        _pipe?.Dispose();
        _hotkeys?.Dispose();
        _settingsWatcher?.Dispose();
        _reloadDebounce?.Stop();
        _speaker?.Dispose();
        _rewriter?.Dispose();
        if (_appMutex is not null)
        {
            if (_ownsAppMutex)
            {
                try { _appMutex.ReleaseMutex(); }
                catch (ApplicationException) { }
            }
            _appMutex.Dispose();
        }
    }
}
