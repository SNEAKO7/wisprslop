using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using WisprSlop.Core;
using WisprSlop.UI;
using TalkBackEngine = WisprSlop.TalkBack.TalkBack;

namespace WisprSlop;

/// <summary>
/// Wires the pieces together: hotkey → microphone → Whisper → paste into the focused app.
/// Lives in the tray; the pill is the only window.
/// </summary>
public partial class App : Application
{
    private Mutex? _singleInstance;
    private AppSettings _settings = new();
    private PillWindow? _pill;
    private TrayIcon? _tray;
    private readonly AudioCapture _audio = new();
    private readonly Transcriber _transcriber = new();
    private HotkeyHook? _hook;
    private HotkeyHook? _rewriteHook; // Ctrl + Win: dictate a prompt, type the Slop translator's version of it
    private HotkeyHook? _commandHook; // Ctrl + Shift + Space: voice control
    private HotkeyHook? _venomHook;   // Ctrl + Alt: tapped, rewrite the selected text under the glass; held, write for me
    private TalkBackEngine? _talk;
    private VenomOverlay? _venom;      // the glass that covers selected text while it is rewritten
    private readonly CancellationTokenSource _shutdown = new();

    private bool _ready;
    private volatile bool _processing; // also read by the talk-back voice thread
    private volatile bool _modelBusy;  // the local model is working on the dictation (the GPU is free for it)
    private Session _session;          // which shortcut started this recording

    private enum Session { Dictate, Rewrite, Command, Venom, Write }

    // A voice action that can't be undone waits here until a tap of Ctrl + Shift + Space confirms it; the steps of the
    // command after it run once it is done.
    private (VoiceAction Act, UiScreen Screen, IReadOnlyList<string> Steps, int Step, DateTime Until)? _pending;
    // Voice control reads the window in front when the shortcut goes down, so it is ready (and in the model's cache)
    // by the time the words are.
    private Task<UiScreen>? _keyDownScreen;
    // The last steps voice control ran, for "do that again", "undo that", "switch back", "the next one".
    private readonly WisprBack.Core.SessionTimeline _timeline = new();
    private bool _confirming;
    private string _lastText = string.Empty;
    private int _slimeRun; // counts what the slime is used for, so the end of an old run leaves a new one alone

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // On a restart, wait for the old instance to let go instead of exiting.
        _singleInstance = new Mutex(false, "WisprSlop.SingleInstance");
        bool owned;
        try { owned = _singleInstance.WaitOne(e.Args.Contains("--restart") ? 5000 : 0); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
        {
            _singleInstance = null;
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("Unhandled UI exception", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error("Unhandled exception", args.ExceptionObject as Exception);

        _settings = AppSettings.Load();
        _settings.Save(); // writes defaults on first run so the file is there to edit

        _pill = new PillWindow { LevelSource = () => _audio.Level };
        _pill.Configure(_settings.HotkeyLabel(), _settings.ShowIdleBar);
        _pill.IdleClicked += () =>
        {
            if (BeginRecording(handsFree: true)) _hook?.SetHandsFree();
        };
        _pill.CancelClicked += () => { ResetHooks(); CancelRecording(); };
        _pill.StopClicked += () => { ResetHooks(); _ = FinishAsync(); };
        _pill.Show();
        _pill.ShowIdle();

        _tray = new TrayIcon(_settings, () => _lastText, ApplySettings, Quit);
        _pill.MenuRequested += () => _tray.ShowMenu();
        StartTalkBack();

        Log.Info("Starting Wispr Slop");
        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            var model = _settings.Model;
            if (!ModelStore.IsPresent(model))
            {
                _pill!.ShowMessage("Downloading speech model…", ms: 0);
                var progress = new Progress<double>(p =>
                    _pill.ShowMessage($"Downloading speech model {p:P0}", ms: 0));
                await ModelStore.EnsureAsync(model, progress, _shutdown.Token);
            }

            _pill!.ShowMessage("Loading speech model…", ms: 0);
            var path = ModelStore.PathFor(model);
            var sw = Stopwatch.StartNew();
            await Task.Run(() => _transcriber.Load(path, _settings));
            Log.Info($"Model {model} loaded on {_transcriber.Backend} in {sw.ElapsedMilliseconds} ms");

            _hook = new HotkeyHook(_settings, action =>
                Dispatcher.BeginInvoke(DispatcherPriority.Send, () => OnHotkey(action, Session.Dictate)));
            _hook.Start();
            TypingTarget.Start(); // remembers the last text box, for dictation when nothing typeable has the focus

            // Ctrl + Win dictates a prompt and types the Slop translator's developer-ready version of it. Its hook goes in
            // second so it sees keys first: Space while Ctrl + Win is held switches it to hands-free, as for dictation.
            if (string.IsNullOrEmpty(_settings.HotkeyKey))
                Log.Info("Ctrl + Win rewrite off: the dictation shortcut is modifiers only and could be Ctrl + Win itself");
            else
            {
                var rewriteCombo = new AppSettings { HotkeyCtrl = true, HotkeyWin = true, HotkeyAlt = false, HotkeyShift = false, HotkeyKey = "" };
                _rewriteHook = new HotkeyHook(rewriteCombo, action =>
                    Dispatcher.BeginInvoke(DispatcherPriority.Send, () => OnHotkey(action, Session.Rewrite)));
                _rewriteHook.Start();
            }

            // Ctrl + Shift + Space: say a command and the local model does it. Its hook goes in last so it sees keys first.
            var commandCombo = new AppSettings { HotkeyCtrl = true, HotkeyWin = false, HotkeyAlt = false, HotkeyShift = true, HotkeyKey = "Space" };
            if (commandCombo.HotkeyLabel() == _settings.HotkeyLabel())
                Log.Info("Voice control shortcut off: dictation already uses Ctrl + Shift + Space");
            else
            {
                _commandHook = new HotkeyHook(commandCombo, action =>
                    Dispatcher.BeginInvoke(DispatcherPriority.Send, () => OnHotkey(action, Session.Command)));
                _commandHook.Start();
            }

            // Ctrl + Alt, tapped with text selected: the glass rewrite. Held while you talk: write for me (App.Write.cs).
            // Ctrl + Alt + any key still reaches the app.
            if (_settings.RewriteSelection || _settings.WriteForMe)
            {
                var venomCombo = new AppSettings { HotkeyCtrl = true, HotkeyWin = false, HotkeyAlt = true, HotkeyShift = false, HotkeyKey = "" };
                if (venomCombo.HotkeyLabel() == _settings.HotkeyLabel())
                    Log.Info("Rewrite shortcut off: dictation already uses Ctrl + Alt");
                else
                {
                    _venomHook = new HotkeyHook(venomCombo, action =>
                        Dispatcher.BeginInvoke(DispatcherPriority.Send, () => OnHotkey(action, Session.Venom))) { ReleaseFires = true };
                    _venomHook.Start();
                }
            }

            _ready = true;
            _tray!.SetStatus($"Ready · {_transcriber.Backend} · {model}");
            _pill.ShowMessage($"Ready · hold {_settings.HotkeyLabel()} to dictate", ms: 2600);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            Log.Error("Startup failed", ex);
            _tray?.SetStatus("Error — see log.txt");
            _pill?.ShowMessage("Couldn't start — see log.txt", isError: true, ms: 0);
        }
    }

    private void OnHotkey(HotkeyAction action, Session kind)
    {
        if (kind == Session.Venom)
        {
            OnVenomKey(action);
            return;
        }
        if (kind == Session.Command && ConfirmTap(action)) return;
        switch (action)
        {
            case HotkeyAction.StartPushToTalk:
                BeginRecording(handsFree: false, kind);
                break;
            case HotkeyAction.EnterHandsFree:
                if (_audio.IsRecording) _pill!.ShowRecording(handsFree: true);
                else BeginRecording(handsFree: true, kind);
                break;
            case HotkeyAction.Stop:
                _ = FinishAsync();
                break;
            case HotkeyAction.Cancel:
                CancelRecording();
                break;
        }
    }

    private void ResetHooks()
    {
        _hook?.ResetToIdle();
        _rewriteHook?.ResetToIdle();
        _commandHook?.ResetToIdle();
    }

    /// <summary>
    /// A press of Ctrl + Shift + Space while a risky action waits confirms it, on release, instead of recording.
    /// Returns true when it handled the key.
    /// </summary>
    private bool ConfirmTap(HotkeyAction action)
    {
        if (action == HotkeyAction.StartPushToTalk && _pending is { } p)
        {
            _pending = null;
            if (DateTime.UtcNow > p.Until) return false; // too late: this press starts a new command
            _confirming = true;
            _ = ConfirmedAsync(p.Act, p.Screen, p.Steps, p.Step);
            return true;
        }
        if (_confirming && action is HotkeyAction.Stop or HotkeyAction.Cancel or HotkeyAction.EnterHandsFree)
        {
            _confirming = false;
            return true;
        }
        return false;
    }

    private bool BeginRecording(bool handsFree, Session kind = Session.Dictate)
    {
        if (!_ready)
        {
            _pill!.ShowMessage("Still loading the speech model…", ms: 1600);
            return false;
        }
        if (_processing)
        {
            Log.Info("Dictation key ignored: the last dictation is still being typed");
            return false;
        }
        if (_audio.IsRecording) return false;

        try
        {
            _talk?.StopCurrent(); // dictating cuts the voice; anything queued waits until you finish
            _audio.Start();
            _session = kind;
            _slimeRun++;
            _pill!.Slime = _venom ??= new VenomOverlay(); // ready by the time you stop talking
            _pill!.ShowRecording(handsFree);
            Prepare(kind);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Microphone start failed", ex);
            _hook?.ResetToIdle();
            _pill!.ShowMessage("Microphone unavailable", isError: true);
            return false;
        }
    }

    /// <summary>
    /// Work that can start while the user is still speaking: the local model starts loading for the shortcuts that may
    /// need it, and voice control reads the window in front and puts it in the model's cache, so after the key is let go
    /// only the command's words are new.
    /// </summary>
    private void Prepare(Session kind)
    {
        _keyDownScreen = null;
        if (_talk is null) return;
        if (kind == Session.Rewrite && _talk.TranslatorOn) _talk.WarmModel();
        if (kind == Session.Write) PrepareWrite();
        if (kind != Session.Command || !_talk.VoiceControlOn) return;
        _talk.WarmModel();
        var talk = _talk;
        _keyDownScreen = Task.Run(Desktop.Read);
        _ = _keyDownScreen.ContinueWith(t => talk.PrimeAsync(t.Result.Describe()), TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    private void CancelRecording()
    {
        if (_audio.IsRecording) _audio.Stop();
        if (!_processing) _pill!.ShowIdle();
    }

    private async Task FinishAsync()
    {
        if (!_audio.IsRecording) return;
        _processing = true;
        var kind = _session;
        // Dictated words go in at the caret, so that is where the slime waits for them.
        var place = kind is Session.Dictate or Session.Rewrite && _pill!.Slime is not null ? Task.Run(SelectedText.CaretPlace) : null;
        _pill!.ShowProcessing(place is null ? null : SpotAsync(place));

        // People let go of the keys right as the last word ends; keep listening a moment
        // so its final consonant is not clipped.
        await Task.Delay(120);
        var samples = _audio.Stop();
        // Voice control read the window in front when the key went down (the pill never takes the focus).
        var screen = kind == Session.Command ? _keyDownScreen ?? Task.Run(Desktop.Read) : null;

        try
        {
            var sw = Stopwatch.StartNew();
            var raw = await _transcriber.TranscribeAsync(samples, _shutdown.Token);
            var text = TextTidy.Clean(raw, _settings.TidyText);
            var seconds = samples.Length / (double)AudioCapture.SampleRate;
            Log.Info($"Transcribed {seconds:F1}s of audio in {sw.ElapsedMilliseconds} ms ({text.Length} chars)");

            if (text.Length == 0)
            {
                if (kind == Session.Write) _writeHeardNothing = true; // a held Ctrl + Alt with nothing said: the rewrite
                else _pill.ShowMessage("Didn't catch that", ms: 1300);
                return;
            }

            if (kind == Session.Command)
            {
                await RunCommandAsync(text, screen!);
                return;
            }
            if (kind == Session.Write)
            {
                await WriteForMeAsync(text);
                return;
            }

            var note = "";
            if (kind == Session.Rewrite) (text, note) = await RewriteAsync(text);

            _lastText = text;
            if (_venom is not { Away: true }) _pill.ShowIdle();
            // Focus on the desktop, a list, a button or the page around a box: type into the last text box instead.
            var (canType, into) = await Task.Run(TypingTarget.Restore);
            if (!canType)
            {
                Clipboard.SetText(text);
                _pill.ShowMessage("No text box found · your words are copied, paste them with Ctrl+V", ms: 6000);
                return;
            }
            // The slime hides the words until it is over them, unless you went to another window meanwhile.
            var at = _venom is { Away: true } && into is null && place is { IsCompletedSuccessfully: true, Result: { } p }
                     && p.Window == Native.GetForegroundWindow() ? p : null;
            if (at is not null) await _venom!.HoldStillAsync(at.RoomFor(text));
            await TextInjector.InsertAsync(_settings.AppendSpace ? text + " " : text, _settings);
            if (note.Length == 0 && into is not null) note = $"Typed into {(into.Length > 40 ? into[..39] + "…" : into)}";
            _ = RevealAsync(text, at, note, into is null ? 6000 : 1800); // not waited for: you can dictate again right away
        }
        catch (OperationCanceledException)
        {
            _pill.ShowIdle();
        }
        catch (Exception ex)
        {
            Log.Error("Transcription failed", ex);
            _pill.ShowMessage("Transcription failed — see log.txt", isError: true);
        }
        finally
        {
            _processing = false;
        }
    }

    private static async Task<Rect?> SpotAsync(Task<SelectedText.Place?> place)
    {
        var sw = Stopwatch.StartNew();
        var spot = (await place)?.Caret;
        Log.Info(spot is { } r ? $"Words go in at {r.X:0},{r.Y:0} (found in {sw.ElapsedMilliseconds} ms)"
            : $"{Desktop.AppName(Native.GetForegroundWindow())} doesn't say where its caret is ({sw.ElapsedMilliseconds} ms): the slime stays at the pill");
        return spot;
    }

    /// <summary>
    /// The words are in: the slime swells out over them and flows home into the pill, which then shows
    /// <paramref name="note"/>, if any. Stops where it is when something newer took the pill or the slime.
    /// </summary>
    private async Task RevealAsync(string text, SelectedText.Place? at, string note, int noteMs)
    {
        var run = ++_slimeRun;
        try
        {
            if (at is not null)
            {
                var lines = await Task.Run(() => SelectedText.LocateTyped(text));
                if (run != _slimeRun) return;
                await _venom!.RegrowAsync(lines.Count > 0 ? lines : [at.RoomFor(text)]);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Showing the typed words failed", ex);
        }
        if (run != _slimeRun) return;
        if (note.Length > 0) _pill!.ShowMessage(note, ms: noteMs);
        else if (_pill!.IsWaiting) _pill.ShowIdle();
    }

    /// <summary>
    /// Ctrl + Win: the Slop translator's developer-ready version of what was said, written by the local model (no Claude
    /// tokens), with its better-words line as the note. What was said is typed instead, with a note saying why, when the
    /// translator is switched off or has no usable answer.
    /// </summary>
    private async Task<(string Text, string Note)> RewriteAsync(string said)
    {
        if (_talk is null || !_talk.TranslatorOn)
            return (said, _talk is null ? "Slop translator isn't running · typed as said" : "Slop translator is off · typed as said");

        if (_venom is not { Away: true }) _pill!.ShowMessage("Rewriting with the local model…", ms: 0); // else the slime shows it, where the text will be
        _modelBusy = true; // the local model waits while dictation is active
        try
        {
            return await _talk.RewritePromptAsync(said) is { } r
                ? (r.Prompt, r.BetterWords)
                : (said, "Couldn't rewrite that · typed as said");
        }
        finally
        {
            _modelBusy = false;
        }
    }

    /// <summary>
    /// Ctrl + Alt let go (with no other key): rewrite the selected text. The selection is read through UI Automation, so
    /// no keys are pressed and the clipboard is untouched.
    /// </summary>
    private async Task RewriteSelectedAsync()
    {
        if (!_ready || _processing || _audio.IsRecording) return;
        if (_talk is not { RewriterAvailable: true })
        {
            _pill!.ShowMessage("The rewrite model isn't installed · run install.ps1", isError: true);
            return;
        }
        SelectedText.Selection? selection;
        try { selection = await Task.Run(SelectedText.ReadOrSelectAll).WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) // a hung app
        {
            Log.Info("No selection to rewrite: the app in front didn't answer in time");
            selection = null;
        }
        if (selection is null)
        {
            _pill!.ShowMessage("Click in the box with your text (3 words or more), then tap Ctrl+Alt", ms: 3000);
            return;
        }
        await RewriteSelectionAsync(selection);
    }

    /// <summary>
    /// Covers the selected text with the glass, which swallows it, has the local model rewrite it as a senior developer's
    /// prompt, pastes the prompt over the selection and lets the glass out over it, then pulls the glass back. Never presses Enter. On failure or
    /// after 10 s the text stays as it was; if the selection changed meanwhile, the prompt goes to the clipboard.
    /// Ctrl+Z in the app brings the original back (the paste is one step).
    /// </summary>
    private async Task RewriteSelectionAsync(SelectedText.Selection selection)
    {
        _slimeRun++;
        _processing = true;
        _modelBusy = true; // the model has the GPU; dictation isn't running
        var home = _pill!.CentreOnScreen();
        string note;
        var error = false;
        var covered = selection.Lines; // what the glass gives back: the old text unless the new one took its place
        try
        {
            _talk!.WarmModel();
            _pill.Slime = _venom ??= new VenomOverlay();
            var sw = Stopwatch.StartNew();
            var rewrite = _talk.RewriteTypedAsync(selection.Text, TimeSpan.FromSeconds(10));
            await _pill.GiveWayAsync();
            await _venom.CoverAsync(home, selection.Lines);
            await _venom.AbsorbAsync();
            var result = await rewrite;
            Log.Info($"Selection rewrite: {selection.Text.Length} chars -> {(result is null ? "none" : result.Value.Prompt.Length + " chars")} in {sw.ElapsedMilliseconds} ms");

            if (result is not { } r)
            {
                note = "Couldn't rewrite that · your text is unchanged";
                error = true;
            }
            else if (!await Task.Run(() => SelectedText.StillSelected(selection)))
            {
                Clipboard.SetText(r.Prompt);
                note = "Your selection changed · the new prompt is copied, paste it with Ctrl+V";
            }
            else
            {
                _lastText = r.Prompt;
                var room = selection.RoomFor(r.Prompt);
                await _venom.HoldStillAsync(room);
                await TextInjector.InsertAsync(r.Prompt, _settings);
                var lines = await Task.Run(() => SelectedText.Locate(r.Prompt)); // waits until the app has drawn it
                if (lines.Count == 0) Log.Info("Couldn't find the new text on screen; the glass covers where it should be");
                covered = lines.Count > 0 ? lines : [room];
                note = r.BetterWords.Length > 0 ? r.BetterWords : "Rewritten · Ctrl+Z brings your text back";
            }
            await _venom.RegrowAsync(covered);
        }
        catch (Exception ex)
        {
            Log.Error("Selection rewrite failed", ex);
            note = "Couldn't rewrite that · your text is unchanged";
            error = true;
        }
        finally
        {
            _modelBusy = false;
            _processing = false;
        }
        _pill.ShowMessage(note, isError: error, ms: error ? 3500 : 6000);
    }

    /// <summary>
    /// Ctrl + Shift + Space: the local model picks one action for what was said, given the window in front as text,
    /// and Wispr Slop does it. Actions that can't be undone wait for a confirming tap. No Claude tokens.
    /// </summary>
    /// <returns>The line the pill shows at the end (wback do prints it).</returns>
    private async Task<string> RunCommandAsync(string said, Task<UiScreen> screenTask)
    {
        if (_talk is null || !_talk.VoiceControlOn) return Show(_talk is null ? "Voice control isn't running" : "Voice control is off");
        _pill!.ShowMessage($"“{(said.Length > 40 ? said[..39] + "…" : said)}”", ms: 0);

        UiScreen screen;
        try { screen = await screenTask.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch { screen = UiScreen.Empty; } // a hung app: decide on the command alone

        StopPressed(); // forget an Esc from before this command: from here on Esc stops it
        // "Open Comet and go to youtube.com" is two steps: each one decided on the screen as it is by then.
        var steps = WisprBack.Core.VoiceRules.Split(said);
        return await RunStepsAsync(steps.Count > 0 ? steps : [said], 0, screen);
    }

    private async Task<string> RunStepsAsync(IReadOnlyList<string> steps, int from, UiScreen? screen)
    {
        var line = "";
        for (var i = from; i < steps.Count; i++)
        {
            var label = steps.Count > 1 ? $"{i + 1}/{steps.Count} · " : "";
            screen ??= await Task.Run(Desktop.Read);
            var (acts, why, byModel) = await DecideAsync(steps[i], screen);
            if (acts is null) return Show(label + why);
            var done = new List<string>();
            for (var j = 0; j < acts.Count; j++)
            {
                if (StopPressed()) return Show("Stopped");
                var act = acts[j];
                var picked = act.Action == "pick"; // opening a video or a result needs no confirming, whatever its title says
                if (picked)
                {
                    (var click, screen) = await PickAsync(act, screen);
                    if (click is null) return Show(label + "I couldn't find one to pick");
                    act = click;
                }
                Log.Info($"Voice control: “{steps[i]}” in {screen.App} ({screen.Controls.Count} controls) -> {act}");
                if (!picked && Desktop.Risk(act, screen) is { } question)
                {
                    _pending = (act, screen, steps, i, DateTime.UtcNow.AddSeconds(8));
                    return Show(label + question + " Tap Ctrl+Shift+Space to do it", 8000);
                }
                var before = Native.GetForegroundWindow();
                line = await DoActionAsync(act, screen, label);
                Remember(steps[i], act, screen, line);
                done.Add(Goals.Describe(act, screen));
                var more = j + 1 < acts.Count || i + 1 < steps.Count
                           || byModel && WisprBack.Core.GoalCheck.LeavesWork(steps[i], new WisprBack.Core.VoiceIntent(act.Action, act.Target, act.Text));
                if (!more) break;
                if (Failed(line)) return line; // the next step would act on the wrong screen
                if (!await Desktop.SettleAsync(act, before, TimeSpan.FromSeconds(10)))
                    return Show(label + "It didn't finish loading, so I stopped", 4000);
                screen = await Task.Run(Desktop.Read); // look again before the next move
            }
            // "Play bollywood hits on Spotify" opened Spotify: keep going toward the goal on the new screen.
            if (byModel && acts.Count == 1 && !Failed(line)
                && WisprBack.Core.GoalCheck.LeavesWork(steps[i], new WisprBack.Core.VoiceIntent(acts[0].Action, acts[0].Target, acts[0].Text)))
            {
                line = await PursueAsync(steps[i], done, label);
                if (Failed(line) || _pending is not null) return line;
            }
            if (i + 1 == steps.Count) break;
            screen = null; // read the screen again for the next step
        }
        return line;
    }

    /// <summary>The actions for one step: a rule at once, a recipe for a whole goal, else nothing for noise, else the
    /// local model. byModel: the model chose it (then goal mode may take more steps).</summary>
    private async Task<(IReadOnlyList<VoiceAction>? Acts, string Why, bool ByModel)> DecideAsync(string step, UiScreen screen)
    {
        var names = screen.Controls.Select(c => c.Name).ToList();
        // "Again", "undo that", "switch back", "the next one": earlier steps of this session say what to do.
        if (_timeline.Resolve(step, names, screen.App) is { } earlier)
            return earlier.Action == "none"
                ? (null, earlier.Text.Length > 0 ? earlier.Text : "Nothing to go back to", false)
                : ([new VoiceAction(earlier.Action, earlier.Target, earlier.Text)], "", false);
        // "Play a random PewDiePie video", "search amazon for earbuds": straight to the site's results, then pick.
        if (WisprBack.Core.Recipes.Plan(step, WisprBack.Core.Recipes.SiteOf(screen.Title), screen.App,
                screen.Controls.Select(c => (c.Role, c.Name)).ToList()) is { } plan)
            return (plan.Select(p => new VoiceAction(p.Action, p.Target, p.Text)).ToList(), "", false);
        if (WisprBack.Core.VoiceRules.Match(step, names) is { } rule)
            return ([new VoiceAction(rule.Action, rule.Target, rule.Text)], "", false);
        if (WisprBack.Core.VoiceRules.IsNoise(step)) return (null, "Didn't get a command", false);
        VoiceAction? act;
        _modelBusy = true;
        try { act = VoiceAction.Parse(await _talk!.ChooseActionAsync(step, screen.Describe())); }
        finally { _modelBusy = false; }
        if (act is null) return (null, "Couldn't work that out", false);
        if (act.Action == "none") return (null, "Didn't get a command", false);
        if (act.Action == "click" && int.TryParse(act.Target, out var n) && n >= 1 && n <= screen.Controls.Count
            && !WisprBack.Core.VoiceRules.Mentions(step, screen.Controls[n - 1].Name))
            return (null, "I can't find that on the screen", false);
        return ([act], "", true);
    }

    // Result lines of Desktop.RunAsync that mean the step didn't happen.
    private static bool Failed(string line) =>
        new[] { "No ", "Couldn't", "I can't", "I don't", "Which", "The window changed", "Nothing", "That didn't", "That isn't", "Can't", "Didn't" }
            .Any(p => line.StartsWith(p, StringComparison.Ordinal));

    // A step that ran goes in the session timeline, with the window it left in front.
    private void Remember(string said, VoiceAction act, UiScreen screen, string line)
    {
        if (Failed(line)) return;
        var front = Native.GetForegroundWindow();
        _timeline.Add(said, new WisprBack.Core.VoiceIntent(act.Action, act.Target, act.Text), screen.Title, screen.App,
            screen.Controls.Select(c => (c.Role, c.Name)).ToList(), line, Desktop.Title(front), Desktop.AppName(front));
    }

    /// <summary>A confirmed risky step, then the rest of its command.</summary>
    private async Task ConfirmedAsync(VoiceAction act, UiScreen screen, IReadOnlyList<string> steps, int step)
    {
        var before = Native.GetForegroundWindow();
        var line = await DoActionAsync(act, screen);
        Remember(steps[step], act, screen, line);
        if (step + 1 >= steps.Count || Failed(line)) return;
        if (await Desktop.SettleAsync(act, before, TimeSpan.FromSeconds(10))) await RunStepsAsync(steps, step + 1, null);
    }

    private async Task<string> DoActionAsync(VoiceAction act, UiScreen screen, string label = "")
    {
        if (act.Action == "describe") _pill!.ShowMessage("Looking at it…", ms: 0);
        _modelBusy = true; // "describe" uses the local model while this command is still processing
        try
        {
            var line = await Desktop.RunAsync(act, screen,
                text => TextInjector.InsertAsync(text, _settings), ClipboardImage, text => _talk?.Say(text),
                png => _talk?.DescribeImageAsync(png) ?? Task.FromResult<string?>(null));
            Show(label + line);
            return line; // without the step label, so the caller can tell a failed step
        }
        finally
        {
            _modelBusy = false;
        }
    }

    private string Show(string line, int ms = 2500)
    {
        _pill!.ShowMessage(line, ms: ms);
        return line;
    }

    /// <summary>The image on the clipboard as a BMP stream, or null (voice control's "describe this screenshot").</summary>
    private static System.IO.Stream? ClipboardImage()
    {
        if (!Clipboard.ContainsImage() || Clipboard.GetImage() is not { } image) return null;
        var encoder = new System.Windows.Media.Imaging.BmpBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
        var ms = new System.IO.MemoryStream();
        encoder.Save(ms);
        ms.Position = 0;
        return ms;
    }

    /// <summary>
    /// Talk back: reads Claude's replies aloud (fed by the wback hook over a named pipe) and shows
    /// the words as they are spoken in the pill. Dictation always wins over the voice.
    /// </summary>
    private void StartTalkBack()
    {
        try
        {
            _talk = new TalkBackEngine(Dispatcher)
            {
                DictationActive = () => _audio.IsRecording || (_processing && !_modelBusy),
            };
            _talk.SpeakingChanged += speaking =>
            {
                if (speaking && !_audio.IsRecording && !_processing) _pill!.ShowTalking();
                else if (!speaking) _pill!.StopTalking();
            };
            _talk.Notice += text =>
            {
                if (!_audio.IsRecording && !_processing) _pill!.ShowMessage(text, ms: 1600);
            };
            // wback do "<command>": voice control from text, for scripts and tests. Same flow as Ctrl + Shift + Space.
            _talk.RunCommand = said => Dispatcher.InvokeAsync(() => RunCommandAsync(said, Task.Run(Desktop.Read))).Task.Unwrap();
            // wback write "<request>": write for me from text, into the window in front. Same flow as holding Ctrl + Alt.
            _talk.RunWrite = said => Dispatcher.InvokeAsync(() => WriteFromTextAsync(said)).Task.Unwrap();
            _pill!.TalkLevelSource = () => _talk.Level;
            _pill.CaptionSource = () => _talk.Caption;
            _pill.TalkClicked += () => _talk.StopAll();
            _tray!.AddSubmenu(_talk.BuildMenu());
            _tray.AddAtTop(_talk.BuildTranslatorToggle());
            _tray.AddAtTop(_talk.BuildVoiceControlToggle());
            _talk.Start();
        }
        catch (Exception ex)
        {
            Log.Error("Talk back failed to start", ex);
        }
    }

    private void ApplySettings()
    {
        _settings.Save();
        _pill?.Configure(_settings.HotkeyLabel(), _settings.ShowIdleBar);
    }

    private void Quit()
    {
        _shutdown.Cancel();
        _hook?.Dispose();
        _rewriteHook?.Dispose();
        _commandHook?.Dispose();
        _venomHook?.Dispose();
        TypingTarget.Stop();
        _audio.Dispose();
        _talk?.Dispose();
        _venom?.Dispose();
        _tray?.Dispose();
        _transcriber.Dispose();
        _singleInstance?.ReleaseMutex();
        Shutdown();
    }
}
