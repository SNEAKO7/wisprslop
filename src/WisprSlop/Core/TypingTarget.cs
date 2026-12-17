using System.Windows.Automation;

namespace WisprSlop.Core;

/// <summary>
/// Remembers the last text box you were in, in any app, so dictation can go back to it when nothing you could type
/// into has the focus (you clicked the desktop, a file list, a button, or the page around the box).
/// It listens to Windows' focus events (UI Automation); nothing is polled.
/// </summary>
public static class TypingTarget
{
    private static AutomationElement? _box;
    private static IntPtr _window;
    private static string _title = "";
    private static bool _started;

    /// <summary>Starts listening. Call once; the listener lives as long as the app.</summary>
    public static void Start()
    {
        if (_started) return;
        _started = true;
        // Registered off the UI thread: UI Automation events must not be handled on the WPF thread.
        Task.Run(() =>
        {
            try { Automation.AddAutomationFocusChangedEventHandler(OnFocus); }
            catch (Exception ex) { Log.Error("Couldn't watch the focus for the last text box", ex); }
        });
    }

    public static void Stop()
    {
        if (!_started) return;
        try { Automation.RemoveAutomationFocusChangedEventHandler(OnFocus); } catch { }
    }

    private static void OnFocus(object? sender, AutomationFocusChangedEventArgs e)
    {
        try
        {
            if (sender is not AutomationElement el || el.Current.ProcessId == Environment.ProcessId) return;
            if (!IsTextBox(el) || el.Current.IsPassword) return;
            var window = Native.GetForegroundWindow();
            _box = el;
            _window = window;
            _title = Desktop.Title(window);
        }
        catch
        {
            // The element vanished while we looked at it: keep the previous box.
        }
    }

    /// <summary>A place you can type: an editable value, or a text surface without one (editors, terminals).</summary>
    private static bool IsTextBox(AutomationElement el)
    {
        if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var v)) return !((ValuePattern)v).Current.IsReadOnly;
        var type = el.Current.ControlType;
        return (type == ControlType.Edit || type == ControlType.Document)
               && el.Current.IsKeyboardFocusable && el.TryGetCurrentPattern(TextPattern.Pattern, out _);
    }

    // Focus on one of these clearly isn't a place to type. Anything else (panes, terminals, custom controls) is left
    // alone, so dictation never jumps away from an app that takes typing in its own way.
    private static readonly HashSet<ControlType> NotForTyping =
    [
        ControlType.Button, ControlType.List, ControlType.ListItem, ControlType.Tree, ControlType.TreeItem,
        ControlType.Menu, ControlType.MenuItem, ControlType.MenuBar, ControlType.TabItem, ControlType.Hyperlink,
        ControlType.Image, ControlType.CheckBox, ControlType.RadioButton, ControlType.ToolBar, ControlType.TitleBar,
        ControlType.ScrollBar, ControlType.SplitButton, ControlType.DataItem, ControlType.Header, ControlType.HeaderItem,
    ];

    /// <summary>
    /// When the focus is on something you can't type into, puts it back in the last text box (bringing its window to
    /// the front). Call off the UI thread. Returns that window's title when it moved the focus, else null.
    /// </summary>
    public static string? Restore()
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is not null && focused.Current.ProcessId != Environment.ProcessId)
            {
                if (IsTextBox(focused)) return null;
                var type = focused.Current.ControlType;
                var readOnlyPage = type == ControlType.Document; // a web page or a chat transcript, not its box
                if (!NotForTyping.Contains(type) && !readOnlyPage) return null;
            }

            var box = _box;
            var window = _window;
            if (box is null || !Native.IsWindow(window)) return null;
            if (Native.GetForegroundWindow() != window) Desktop.BringToFront(window);
            box.SetFocus();
            Thread.Sleep(60); // let the app move its caret before the paste
            Log.Info($"Nothing to type into had the focus; typing into the last text box, in “{_title}”");
            return _title;
        }
        catch (Exception ex)
        {
            Log.Info($"Couldn't go back to the last text box: {ex.Message}");
            return null;
        }
    }
}
