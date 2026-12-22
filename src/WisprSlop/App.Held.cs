using System.Windows;
using System.Windows.Threading;
using WisprBack.Core;
using WisprSlop.Core;
using Log = WisprSlop.Core.Log;

namespace WisprSlop;

/// <summary>
/// No text box to type into: the pill opens into a glass bubble that keeps the words, with Copy and Insert. More dictation
/// with no box is added to it. Once the words are in some box (Insert, or a paste after Copy) the bubble dissolves back
/// into the pill. The clipboard is only touched when Copy is clicked.
/// </summary>
public partial class App
{
    private enum HeldWait { None, Paste, Box }

    private string? _held;            // the words the bubble keeps
    private HeldWait _heldWait;       // copied and waiting for the paste, or waiting for a click in a text box
    private DispatcherTimer? _clicks; // looks for mouse clicks while waiting; off otherwise
    private bool _mouseDown;

    private void WireHeld()
    {
        _pill!.HeldCopyClicked += CopyHeld;
        _pill.HeldInsertClicked += () => _ = InsertHeldAsync();
        _pill.HeldCloseClicked += DropHeld;
        _pill.HeldOpened += () => WaitFor(HeldWait.None);
    }

    private void Hold(string text)
    {
        _held = _lastText = HeldText.Append(_held, text);
        WaitFor(HeldWait.None);
        Log.Info($"No text box found: the pill is holding {_held.Length} chars");
        _pill!.ShowHeld(_held);
    }

    private void DropHeld()
    {
        _held = null;
        WaitFor(HeldWait.None);
        _pill!.DissolveHeld();
    }

    private void CopyHeld()
    {
        if (_held is null) return;
        try { Clipboard.SetText(_held); }
        catch (Exception ex) // another program has the clipboard open
        {
            Log.Error("Couldn't copy the held words", ex);
            _pill!.ShowMessage("Couldn't copy · try again", isError: true, ms: 1800);
            return;
        }
        WaitFor(HeldWait.Paste);
        _pill!.ShrinkHeld("Copied · paste it anywhere with Ctrl+V");
    }

    /// <summary>
    /// Types the words into the box you are in. When there is none, the bubble makes way and they go into the next text
    /// box you click.
    /// </summary>
    private async Task InsertHeldAsync(bool clicked = false)
    {
        if (_held is not { } text || _processing || _audio.IsRecording) return;
        _processing = true;
        try
        {
            var canType = clicked || (await Task.Run(TypingTarget.Restore)).CanType;
            if (!canType)
            {
                WaitFor(HeldWait.Box);
                _pill!.ShrinkHeld("Now click the text box you want it in");
                return;
            }
            DropHeld();
            await TextInjector.InsertAsync(_settings.AppendSpace ? text + " " : text, _settings);
            Log.Info($"Typed the {text.Length} held chars");
        }
        catch (Exception ex)
        {
            Log.Error("Couldn't insert the held words", ex);
            Hold(text);
        }
        finally
        {
            _processing = false;
        }
    }

    /// <summary>A paste key was pressed. If it pasted the held words into something, the bubble is done.</summary>
    private async Task PastedAsync()
    {
        if (_held is not { } text || _heldWait != HeldWait.Paste) return;
        try { if (!HeldText.IsIn(Clipboard.GetText(), text)) return; } // something else was copied since
        catch { return; }
        var landed = await Task.Run(TypingTarget.CanTypeNow);
        if (landed && _held == text) DropHeld();
    }

    private void WaitFor(HeldWait what)
    {
        _heldWait = what;
        if (what == HeldWait.None)
        {
            _clicks?.Stop();
            return;
        }
        _clicks ??= new DispatcherTimer(TimeSpan.FromMilliseconds(30), DispatcherPriority.Input, (_, _) => LookForClick(), Dispatcher);
        _mouseDown = Native.IsDown(Native.VK_LBUTTON);
        _clicks.Start();
    }

    private void LookForClick()
    {
        var down = Native.IsDown(Native.VK_LBUTTON);
        var released = _mouseDown && !down;
        _mouseDown = down;
        if (released && !_processing && !_audio.IsRecording && !_pill!.IsMouseOver) _ = ClickedAsync();
    }

    private async Task ClickedAsync()
    {
        if (_held is not { } text) return;
        var wait = _heldWait;
        await Task.Delay(wait == HeldWait.Paste ? 400 : 150); // the app moves its focus, or pastes from its menu
        var done = await Task.Run(() => wait == HeldWait.Paste ? TypingTarget.FocusedBoxHas(text) : TypingTarget.InTextBox());
        if (!done || _held != text || _heldWait != wait) return; // a second click got here first, or you changed your mind
        if (wait == HeldWait.Paste) DropHeld();
        else await InsertHeldAsync(clicked: true);
    }
}
