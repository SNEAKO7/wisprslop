using System.Windows.Automation;
using WisprBack.Core;

namespace WisprSlop.Core;

/// <summary>
/// Remembers the text box you were last in, per window, so dictation can go back to it when nothing you could type into
/// has the focus (you switched to a window without clicking its box, or clicked the desktop, a button or the page around it).
/// It listens to Windows' focus events (UI Automation); nothing is polled.
/// </summary>
public static class TypingTarget
{
    /// <param name="CanType">False when there is no text box to type into: pasting would lose the text.</param>
    /// <param name="MovedTo">Title of the window whose box got the focus, when it had to be moved.</param>
    public readonly record struct Result(bool CanType, string? MovedTo);

    private sealed record Box(AutomationElement Element, IntPtr Window, BoxInfo Info);

    private static readonly object Gate = new();
    private static readonly Dictionary<IntPtr, Box> Boxes = []; // the last box of each window
    private static Box? _last;
    private static bool _started;

    /// <summary>Starts listening. Call once; the listener lives as long as the app.</summary>
    public static void Start()
    {
        if (_started) return;
        _started = true;
        // Registered off the UI thread: UI Automation events must not be handled on the WPF thread.
        Task.Run(() =>
        {
            try
            {
                Automation.AddAutomationFocusChangedEventHandler((sender, _) => Remember(sender as AutomationElement));
                Remember(AutomationElement.FocusedElement); // the box you are in already
            }
            catch (Exception ex) { Log.Error("Couldn't watch the focus for the last text box", ex); }
        });
    }

    public static void Stop()
    {
        if (!_started) return;
        try { Automation.RemoveAllEventHandlers(); } catch { }
    }

    private static void Remember(AutomationElement? el)
    {
        try
        {
            if (el is null || el.Current.ProcessId == Environment.ProcessId) return;
            if (BoxAround(el) is not { } box || box.Current.IsPassword) return;
            var window = Native.GetForegroundWindow();
            var found = new Box(box, window, Info(box));
            lock (Gate)
            {
                foreach (var gone in Boxes.Keys.Where(w => !Native.IsWindow(w)).ToList()) Boxes.Remove(gone);
                Boxes[window] = _last = found;
            }
        }
        catch
        {
            // The element vanished while we looked at it: keep the previous box.
        }
    }

    /// <summary>The text box the focus is in. In web pages the focus can sit on a paragraph inside the editable area.</summary>
    private static AutomationElement? BoxAround(AutomationElement? el)
    {
        for (var hop = 0; el is not null && hop < 4; hop++, el = TreeWalker.ControlViewWalker.GetParent(el))
            if (SelectedText.Editable(el)) return el;
        return null;
    }

    private static BoxInfo Info(AutomationElement el)
    {
        var c = el.Current;
        var r = c.BoundingRectangle;
        return r.IsEmpty ? new BoxInfo(c.ClassName ?? "", c.Name ?? "", 0, 0, 0, 0)
            : new BoxInfo(c.ClassName ?? "", c.Name ?? "", r.X, r.Y, r.Width, r.Height);
    }

    /// <summary>
    /// Makes sure the focus is somewhere you can type. If it isn't, goes back to the last box of the window in front, else
    /// to the last box anywhere (bringing its window to the front), else to the main box of the window in front.
    /// Call off the UI thread; it never throws.
    /// </summary>
    public static Result Restore()
    {
        var why = "nothing";
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is not null && focused.Current.ProcessId != Environment.ProcessId)
            {
                if (BoxAround(focused) is not null) return new(true, null);
                var type = focused.Current.ControlType.ProgrammaticName.Replace("ControlType.", "");
                if (TypingFocus.MayTakeTyping(type, focused.Current.FrameworkId ?? "", focused.Current.ClassName ?? "")) return new(true, null);
                why = $"{type} ({focused.Current.ClassName})";
            }
        }
        catch (Exception ex)
        {
            why = $"something unreadable ({ex.Message})";
        }

        var front = Native.GetForegroundWindow();
        Box? here, last;
        lock (Gate) (here, last) = (Boxes.GetValueOrDefault(front), _last);
        if (here is not null && Focus(front, here) || last is not null && last.Window != front && Focus(last.Window, last)
            || here is null && Focus(front, null))
        {
            var title = Desktop.Title(Native.GetForegroundWindow());
            Log.Info($"The focus was on {why}; typing into the text box in “{title}”");
            return new(true, title);
        }
        Log.Info($"The focus was on {why} and no text box took it (remembered here: {here is not null}, elsewhere: {last is not null})");
        return new(false, null);
    }

    /// <summary>Whether typing goes somewhere right now, without moving the focus. Call off the UI thread; it never throws.</summary>
    public static bool CanTypeNow()
    {
        try
        {
            var el = AutomationElement.FocusedElement;
            if (el is null || el.Current.ProcessId == Environment.ProcessId) return false;
            return BoxAround(el) is not null || TypingFocus.MayTakeTyping(
                el.Current.ControlType.ProgrammaticName.Replace("ControlType.", ""), el.Current.FrameworkId ?? "", el.Current.ClassName ?? "");
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the focus is in a real text box: not a password box, and not a browser's address bar (clicked to go
    /// somewhere, not to put words in). Call off the UI thread; it never throws.
    /// </summary>
    public static bool InTextBox()
    {
        try
        {
            var el = AutomationElement.FocusedElement;
            return el is not null && el.Current.ProcessId != Environment.ProcessId
                && BoxAround(el) is { } box && !box.Current.IsPassword && !TypingFocus.IsAddressBar(Info(box));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Whether the text box you are in holds these words. Call off the UI thread; it never throws.</summary>
    public static bool FocusedBoxHas(string words)
    {
        try
        {
            var el = AutomationElement.FocusedElement;
            if (el is null || el.Current.ProcessId == Environment.ProcessId || BoxAround(el) is not { } box || box.Current.IsPassword) return false;
            var text = box.TryGetCurrentPattern(TextPattern.Pattern, out var t) ? ((TextPattern)t).DocumentRange.GetText(200_000)
                : box.TryGetCurrentPattern(ValuePattern.Pattern, out var v) ? ((ValuePattern)v).Current.Value : "";
            return HeldText.IsIn(text, words);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>When the focus is on a menu, puts it back in the text box you were in, in the same window.</summary>
    public static void LeaveMenu()
    {
        try
        {
            var type = AutomationElement.FocusedElement?.Current.ControlType;
            if (type != ControlType.MenuItem && type != ControlType.MenuBar && type != ControlType.Menu) return;
        }
        catch
        {
            return;
        }
        var front = Native.GetForegroundWindow();
        Box? box;
        lock (Gate) box = Boxes.GetValueOrDefault(front);
        if (box is not null) Focus(front, box);
    }

    /// <summary>Puts the focus in the remembered box, or in the one that replaced it. True once a text box really has it.</summary>
    private static bool Focus(IntPtr window, Box? known)
    {
        if (!Native.IsWindow(window)) return false;
        if (Native.GetForegroundWindow() != window)
        {
            Desktop.BringToFront(window);
            for (var i = 0; i < 20 && Native.GetForegroundWindow() != window; i++) Thread.Sleep(25);
            if (Native.GetForegroundWindow() != window) return false;
        }
        return Find(window, known) is { } box && TryFocus(box, window);
    }

    private static bool TryFocus(AutomationElement box, IntPtr window)
    {
        try
        {
            box.SetFocus();
            for (var i = 0; i < 16; i++)
            {
                Thread.Sleep(30); // also lets the app move its caret before the paste
                if (Native.GetForegroundWindow() == window && BoxAround(AutomationElement.FocusedElement) is not null) return true;
            }
        }
        catch
        {
            // Gone or not focusable.
        }
        return false;
    }

    /// <summary>
    /// The remembered box if it is on screen in the window, else the one that took its place: apps rebuild their box, and
    /// in an app with tabs (Notepad) the remembered one can belong to a tab that is now hidden, yet still take the focus.
    /// </summary>
    private static AutomationElement? Find(IntPtr window, Box? known)
    {
        try
        {
            var boxes = AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.IsEnabledProperty, true),
                    new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
                    new PropertyCondition(AutomationElement.IsKeyboardFocusableProperty, true),
                    new PropertyCondition(AutomationElement.IsPasswordProperty, false),
                    new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document))))
                .Cast<AutomationElement>().Where(SelectedText.Editable).ToList();
            if (known is not null && boxes.Find(b => b.Equals(known.Element)) is { } same) return same;
            var pick = TypingFocus.Pick(boxes.Select(Info).ToList(), known?.Info);
            return pick < 0 ? null : boxes[pick];
        }
        catch
        {
            return null;
        }
    }
}
