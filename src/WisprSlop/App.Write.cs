using System.Windows;
using System.Windows.Threading;
using WisprSlop.Core;
using WindowContext = WisprBack.Core.WindowContext;
using Recipes = WisprBack.Core.Recipes;

namespace WisprSlop;

/// <summary>
/// "Write for me": hold Ctrl + Alt and say what you want ("say congrats to him, take his name from the thread"). The
/// local model writes it, using the text in the window in front (Windows OCR, on this PC) once you allowed that app or
/// site, and it is typed into the box you are in. Never presses Send; Ctrl+Z takes it back. A quick tap of Ctrl + Alt
/// is still the glass rewrite of the selected text.
/// </summary>
public partial class App
{
    private const int HoldToWriteMs = 600;    // held this long, Ctrl + Alt shows it is listening
    private const int ShortestWriteMs = 1500; // let go sooner than this after the keys went down: a slow tap, so rewrite
    private const int AskSeconds = 6;

    private DispatcherTimer? _holdTimer;
    private bool _venomHeld;
    private bool _quietMic;                       // the mic opened at key-down, before we know it is a hold
    private bool _writeHeardNothing;              // the last write-for-me recording had no request in it
    private string? _writeSpoken;                 // ...but it had words: a prompt said aloud, not a request to write
    private DateTime _venomDownAt;
    private bool _swallowVenomRelease;            // this press answered "read this window?"
    private TaskCompletionSource<bool>? _readAsk; // waiting for that answer
    private DateTime _writeStarted;
    private IntPtr _writeWindow;
    private string _writeApp = "", _writeKey = "";
    private Task<string>? _writeWindowText;       // read at key-down when the app is already allowed

    private void OnVenomKey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.StartPushToTalk:
                if (_readAsk is { } ask)
                {
                    _readAsk = null;
                    _swallowVenomRelease = true;
                    ask.TrySetResult(true);
                    return;
                }
                _venomHeld = true;
                _venomDownAt = DateTime.UtcNow;
                if (!_settings.WriteForMe) return;
                // Listen from the moment the keys go down, so the first word isn't cut off, but only show it once the
                // keys are held: a tap is the rewrite and should look exactly as before.
                if (_ready && !_processing && !_audio.IsRecording)
                {
                    try { _audio.Start(); _quietMic = true; }
                    catch (Exception ex) { Log.Error("Write for me: microphone start failed", ex); }
                }
                _holdTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(HoldToWriteMs), DispatcherPriority.Send, (_, _) => HoldReached(), Dispatcher);
                _holdTimer.Stop();
                _holdTimer.Start();
                return;

            case HotkeyAction.Stop:
                _venomHeld = false;
                _holdTimer?.Stop();
                if (_swallowVenomRelease)
                {
                    _swallowVenomRelease = false;
                    return;
                }
                DropQuietMic();
                if (WriteRecording)
                {
                    if (_writeStarted == DateTime.MinValue
                        || DateTime.UtcNow - _venomDownAt >= TimeSpan.FromMilliseconds(ShortestWriteMs))
                    {
                        _ = FinishWriteAsync();
                        return;
                    }
                    CancelRecording();
                }
                if (_settings.RewriteSelection) _ = RewriteSelectedAsync();
                return;

            case HotkeyAction.EnterHandsFree: // Space while Ctrl + Alt is held: keep listening after letting go
                _holdTimer?.Stop();
                if (_quietMic) ShowWriteRecording(handsFree: true);
                else if (WriteRecording) _pill!.ShowRecording(handsFree: true);
                else if (_settings.WriteForMe && BeginRecording(handsFree: true, Session.Write)) _writeStarted = DateTime.MinValue;
                return;

            case HotkeyAction.Cancel: // Esc, or Ctrl + Alt + another key (a shortcut of the app, AltGr typing)
                _venomHeld = false;
                _swallowVenomRelease = false;
                _holdTimer?.Stop();
                DropQuietMic();
                if (WriteRecording) CancelRecording();
                return;
        }
    }

    // A tap after all: the mic that opened at key-down is closed and what it heard thrown away, unseen.
    private void DropQuietMic()
    {
        if (!_quietMic) return;
        _quietMic = false;
        if (_audio.IsRecording) _audio.Stop();
    }

    // The keys are held: the quiet recording becomes a write-for-me session the pill shows.
    private void ShowWriteRecording(bool handsFree)
    {
        _quietMic = false;
        if (!_audio.IsRecording) return;
        _talk?.StopCurrent(); // dictating cuts the voice, as for the other shortcuts
        _session = Session.Write;
        _writeStarted = handsFree ? DateTime.MinValue : DateTime.UtcNow;
        _slimeRun++;
        _pill!.Slime = _venom ??= new UI.VenomOverlay();
        _pill!.ShowRecording(handsFree);
        Prepare(Session.Write);
    }

    /// <summary>
    /// The held Ctrl + Alt is written up; but when nothing was asked, or the writer had no usable answer (silence, a cough, Whisper's "Thank you." from
    /// room noise) and text is selected, you meant the glass rewrite: that runs instead, never the writer.
    /// </summary>
    private async Task FinishWriteAsync()
    {
        _writeHeardNothing = false;
        _writeSpoken = null;
        await FinishAsync();
        if (!_writeHeardNothing) return;
        _writeHeardNothing = false;
        var spoken = _writeSpoken;
        _writeSpoken = null;
        // You held Ctrl + Alt and said your prompt ("we're not trying to use heavy models, because..."): it goes in as
        // you said it, then the slime swallows the box and gives back the rewritten prompt, as for a typed one.
        // Text you selected wins: then what was heard (maybe room noise) is never typed over it.
        SelectedText.Selection? picked = null;
        if (_settings.RewriteSelection)
            try { picked = await Task.Run(SelectedText.Read).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { }
        if (picked is not null)
        {
            await RewriteSelectionAsync(picked);
            return;
        }
        if (spoken is not null && _settings.RewriteSelection)
        {
            var (canType, _) = await Task.Run(TypingTarget.Restore);
            if (!canType || Native.GetForegroundWindow() != _writeWindow)
            {
                Clipboard.SetText(spoken);
                Log.Info("Spoken prompt: no text box in front, copied instead");
                _pill!.ShowMessage("No text box found · your words are copied, paste them with Ctrl+V", ms: 6000);
                return;
            }
            await TextInjector.InsertAsync(spoken, _settings);
            Log.Info($"Spoken prompt: typed {spoken.Length} chars, rewriting the box");
            await Task.Delay(150); // let the app draw it before it is read back
        }
        SelectedText.Selection? selection = null;
        if (_settings.RewriteSelection)
            try { selection = await Task.Run(SelectedText.ReadOrSelectAll).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (TimeoutException) { }
        if (selection is not null) await RewriteSelectionAsync(selection);
        else if (spoken is null) _pill!.ShowMessage("Didn't catch a request · nothing was typed", ms: 2500);
        else _pill!.ShowMessage("Typed as you said it · couldn't rewrite this box", ms: 3500);
    }

    /// <summary>A request is at least two real words; "thanks", "um okay" or nothing is not one.</summary>
    private static bool NoRequest(string said) =>
        WisprBack.Core.VoiceRules.IsNoise(said) || said.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 2;

    private bool WriteRecording => _session == Session.Write && _audio.IsRecording;

    private void HoldReached()
    {
        _holdTimer?.Stop();
        if (!_venomHeld || _processing) return;
        if (_quietMic) ShowWriteRecording(handsFree: false);
        else if (!_audio.IsRecording && BeginRecording(handsFree: false, Session.Write)) _writeStarted = DateTime.UtcNow;
    }

    /// <summary>At key-down: note the window you are writing in, warm the model, and read the window if allowed.</summary>
    private void PrepareWrite()
    {
        _writeWindow = Native.GetForegroundWindow(); // the pill never takes the focus
        _writeApp = Desktop.AppName(_writeWindow);
        var title = Desktop.Title(_writeWindow);
        var browser = Desktop.IsBrowserApp(_writeApp);
        _writeKey = WindowContext.PermissionKey(_writeApp, title, browser, browser ? Recipes.SiteOf(title) : "");
        _talk?.WarmModel();
        var window = _writeWindow;
        _writeWindowText = WindowContext.MayRead(_settings.ReadWindow, _writeKey, _settings.ReadWindowApps) == true
            ? Task.Run(() => Desktop.ReadTextAsync(window))
            : null;
    }

    /// <summary>wback write "<request>": the same flow from text, on the window in front, for scripts and tests.</summary>
    private async Task<string> WriteFromTextAsync(string said)
    {
        if (!_ready || _processing || _audio.IsRecording) return "Busy · try again in a moment";
        _processing = true;
        try
        {
            PrepareWrite();
            return await WriteForMeAsync(said);
        }
        finally
        {
            _processing = false;
        }
    }

    /// <returns>The text it typed or copied, or the line the pill shows when it wrote nothing.</returns>
    private async Task<string> WriteForMeAsync(string said)
    {
        if (NoRequest(said))
        {
            Log.Info($"Write for me: no request in “{said}”, nothing written");
            _writeHeardNothing = true;
            _pill!.ShowIdle();
            return "Didn't catch a request";
        }
        if (_talk is not { RewriterAvailable: true })
        {
            _pill!.ShowMessage("The writing model isn't installed · run install.ps1", isError: true);
            return "The writing model isn't installed";
        }
        var shown = _writeKey.Contains(": ") ? _writeKey[(_writeKey.IndexOf(": ", StringComparison.Ordinal) + 2)..] : _writeKey;
        if (shown.Length == 0) shown = "this window";

        var may = WindowContext.MayRead(_settings.ReadWindow, _writeKey, _settings.ReadWindowApps);
        if (may is null)
        {
            // Asked once per app or site; a yes is remembered in settings.json (ReadWindowApps).
            var ask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _readAsk = ask;
            _pill!.ShowMessage($"Read {shown} to help write this? Tap Ctrl+Alt for yes · wait to skip", ms: 0);
            var yes = await Task.WhenAny(ask.Task, Task.Delay(TimeSpan.FromSeconds(AskSeconds))) == ask.Task;
            _readAsk = null;
            if (yes && _writeKey.Length > 0)
            {
                _settings.ReadWindowApps.Add(_writeKey);
                _settings.Save();
                Log.Info($"Write for me: may read {_writeKey} from now on");
            }
            may = yes;
        }

        var windowText = "";
        if (may == true)
        {
            _pill!.ShowMessage("Reading the screen (on this PC)…", ms: 0);
            var window = _writeWindow;
            try { windowText = await (_writeWindowText ?? Task.Run(() => Desktop.ReadTextAsync(window))).WaitAsync(TimeSpan.FromSeconds(4)); }
            catch (Exception ex) { Log.Error("Write for me: reading the window failed", ex); }
        }
        _writeWindowText = null;

        _pill!.ShowMessage("Writing with the local model…", ms: 0);
        string? text;
        _modelBusy = true;
        try { text = await _talk.WriteForMeAsync(said, windowText, shown, TimeSpan.FromSeconds(15)); }
        finally { _modelBusy = false; }
        if (text is null)
        {
            // Not a request to write (a prompt said aloud, or room noise heard as words): typed and rewritten instead.
            _writeHeardNothing = true;
            _writeSpoken = said;
            _pill.ShowMessage("Couldn't write that · nothing was typed", isError: true, ms: 3500);
            return "Couldn't write that";
        }

        _lastText = text;
        _pill.ShowIdle();
        // Writing takes seconds: never type into a window that came to the front meanwhile.
        if (Native.GetForegroundWindow() != _writeWindow)
        {
            Clipboard.SetText(text);
            Log.Info($"Write for me: the window changed, copied {text.Length} chars instead of typing");
            _pill.ShowMessage("The window changed · the text is copied, paste it with Ctrl+V", ms: 6000);
            return text;
        }
        var (canType, _) = await Task.Run(TypingTarget.Restore);
        if (!canType)
        {
            Clipboard.SetText(text);
            Log.Info($"Write for me: no text box found, copied {text.Length} chars instead of typing");
            _pill.ShowMessage("No text box found · the text is copied, paste it with Ctrl+V", ms: 6000);
            return text;
        }
        await TextInjector.InsertAsync(text, _settings);
        _pill.ShowMessage(windowText.Length > 0 ? "Written from what's on screen (local model) · Ctrl+Z takes it back" : "Written by the local model · Ctrl+Z takes it back", ms: 5000);
        Log.Info($"Write for me typed {text.Length} chars into {_writeKey} ({windowText.Length} chars of window text)");
        return text;
    }
}
