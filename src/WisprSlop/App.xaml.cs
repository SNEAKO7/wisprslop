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
    private TalkBackEngine? _talk;
    private readonly CancellationTokenSource _shutdown = new();

    private bool _ready;
    private volatile bool _processing; // also read by the talk-back voice thread
    private string _lastText = string.Empty;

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
        _pill.CancelClicked += () => { _hook?.ResetToIdle(); CancelRecording(); };
        _pill.StopClicked += () => { _hook?.ResetToIdle(); _ = FinishAsync(); };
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
                Dispatcher.BeginInvoke(DispatcherPriority.Send, () => OnHotkey(action)));
            _hook.Start();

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

    private void OnHotkey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.StartPushToTalk:
                BeginRecording(handsFree: false);
                break;
            case HotkeyAction.EnterHandsFree:
                if (_audio.IsRecording) _pill!.ShowRecording(handsFree: true);
                else BeginRecording(handsFree: true);
                break;
            case HotkeyAction.Stop:
                _ = FinishAsync();
                break;
            case HotkeyAction.Cancel:
                CancelRecording();
                break;
        }
    }

    private bool BeginRecording(bool handsFree)
    {
        if (!_ready)
        {
            _pill!.ShowMessage("Still loading the speech model…", ms: 1600);
            return false;
        }
        if (_processing || _audio.IsRecording) return false;

        try
        {
            _talk?.StopCurrent(); // dictating cuts the voice; anything queued waits until you finish
            _audio.Start();
            _pill!.ShowRecording(handsFree);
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

    private void CancelRecording()
    {
        if (_audio.IsRecording) _audio.Stop();
        if (!_processing) _pill!.ShowIdle();
    }

    private async Task FinishAsync()
    {
        if (!_audio.IsRecording) return;
        _processing = true;
        _pill!.ShowProcessing();

        // People let go of the keys right as the last word ends; keep listening a moment
        // so its final consonant is not clipped.
        await Task.Delay(120);
        var samples = _audio.Stop();

        try
        {
            var sw = Stopwatch.StartNew();
            var raw = await _transcriber.TranscribeAsync(samples, _shutdown.Token);
            var text = TextTidy.Clean(raw, _settings.TidyText);
            var seconds = samples.Length / (double)AudioCapture.SampleRate;
            Log.Info($"Transcribed {seconds:F1}s of audio in {sw.ElapsedMilliseconds} ms ({text.Length} chars)");

            if (text.Length == 0)
            {
                _pill.ShowMessage("Didn't catch that", ms: 1300);
                return;
            }

            _lastText = text;
            _pill.ShowIdle();
            await TextInjector.InsertAsync(_settings.AppendSpace ? text + " " : text, _settings);
            // A dictated prompt is often sent next: load the local model now so its translation is quick.
            if (text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 6) _talk?.WarmModel();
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
                DictationActive = () => _audio.IsRecording || _processing,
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
            _pill!.TalkLevelSource = () => _talk.Level;
            _pill.CaptionSource = () => _talk.Caption;
            _pill.TalkClicked += () => _talk.StopAll();
            _tray!.AddSubmenu(_talk.BuildMenu());
            _tray.AddAtTop(_talk.BuildTranslatorToggle());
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
        _audio.Dispose();
        _talk?.Dispose();
        _tray?.Dispose();
        _transcriber.Dispose();
        _singleInstance?.ReleaseMutex();
        Shutdown();
    }
}
