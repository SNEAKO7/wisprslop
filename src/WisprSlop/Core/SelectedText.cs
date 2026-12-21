using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace WisprSlop.Core;

/// <summary>
/// The text selected in the box you are typing in, read through Windows' accessibility interface (UI Automation, what
/// screen readers use). Nothing is pressed and the clipboard is not touched, so checking costs nothing when there is
/// no selection. Only editable boxes count, never a password box, and never a selection on a page you can't type into.
/// </summary>
public static class SelectedText
{
    /// <summary>Shortest selection that is rewritten; a word or two selected is more likely a dictation fix.</summary>
    private const int MinChars = 12;
    private const int MinWords = 3;
    private const int MaxChars = 6000;

    /// <param name="Text">The selected text.</param>
    /// <param name="Lines">Where it is on screen (device pixels): one box per line, clipped to the box's visible part.</param>
    /// <param name="Window">The window in front when it was read.</param>
    /// <param name="Box">The visible part of the text box.</param>
    public sealed record Selection(string Text, IReadOnlyList<Rect> Lines, IntPtr Window, Rect Box)
    {
        /// <summary>About where <paramref name="text"/> will be once it replaces the selection.</summary>
        public Rect RoomFor(string text)
        {
            var first = Lines[0];
            var line = Math.Min(first.Height, 60);
            var width = Math.Max(Box.Width, first.Width);
            var letter = Math.Clamp(Lines.Sum(l => l.Width) / Math.Max(1, Text.Length), 4, 30);
            var rows = text.Split('\n').Sum(l => Math.Max(1, (int)Math.Ceiling(l.Length * letter / width))) + 1;
            var room = new Rect(Box.IsEmpty ? first.X : Box.X, first.Y, width, rows * line * 1.3);
            // A chat box grows upwards when the text doesn't fit it.
            var over = room.Height - Box.Height;
            if (!Box.IsEmpty && over > 0) room = new Rect(room.X, Box.Y - over, room.Width, Box.Height + over);
            return room;
        }
    }

    /// <summary>
    /// The selection in the focused text box, or null with the reason in the log. Letting go
    /// of Alt moves the focus to the menu bar in some apps (Notepad); then it goes back to the box first. Call off the UI thread; it never throws.
    /// </summary>
    public static Selection? Read()
    {
        var why = "";
        for (var i = 0; i < 6; i++)
        {
            if (i > 0) Thread.Sleep(100);
            if (ReadOnce(out why) is { } selection) return selection;
            if (i == 0) TypingTarget.LeaveMenu();
        }
        Log.Info($"No selection to rewrite: {why}");
        return null;
    }

    /// <summary>
    /// The selection, or when nothing is selected, the whole text of the box you are typing in, selected so the rewrite
    /// replaces all of it (you typed a prompt and tapped Ctrl + Alt without selecting it). Null with the reason in the log.
    /// Call off the UI thread; it never throws.
    /// </summary>
    public static Selection? ReadOrSelectAll()
    {
        var why = "";
        for (var i = 0; i < 2; i++)
        {
            if (i > 0) Thread.Sleep(80);
            if (ReadOnce(out why) is { } selection) return selection;
            if (i == 0) TypingTarget.LeaveMenu();
        }
        if (!SelectWhole(out var reason))
        {
            Log.Info($"No text to rewrite: {why}; {reason}");
            return null;
        }
        return Read();
    }

    /// <summary>Selects all the text of the focused box when nothing is selected in it and it holds a prompt.</summary>
    private static bool SelectWhole(out string why)
    {
        why = "";
        try
        {
            if (FocusedText() is not { } found)
            {
                why = "no text box has the focus";
                return false;
            }
            var selected = string.Concat(found.Pattern.GetSelection().Select(r => r.GetText(MaxChars + 1))).Trim();
            if (selected.Length > 0)
            {
                why = "a few words are selected, so that selection is what you meant"; // too short, but respect it
                return false;
            }
            var all = found.Pattern.DocumentRange;
            var text = all.GetText(MaxChars + 1).Trim();
            if (text.Length < MinChars || text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length < MinWords)
            {
                why = $"the box holds {text.Length} characters, too little to rewrite";
                return false;
            }
            if (text.Length > MaxChars)
            {
                why = "the box holds too much text; select the part to rewrite";
                return false;
            }
            try { all.Select(); } catch { /* some apps refuse; Ctrl+A below */ }
            Thread.Sleep(40);
            var now = string.Concat(found.Pattern.GetSelection().Select(r => r.GetText(MaxChars + 1))).Trim();
            if (Squash(now) != Squash(text))
            {
                // The app ignores UI Automation's select: Ctrl + A, tagged so our own shortcuts don't react to it.
                Native.SendKey(Native.VK_CONTROL, keyUp: false);
                Native.SendKey(0x41, keyUp: false);
                Native.SendKey(0x41, keyUp: true);
                Native.SendKey(Native.VK_CONTROL, keyUp: true);
                Thread.Sleep(60);
            }
            Log.Info($"Nothing was selected: rewriting the whole box ({text.Length} characters)");
            return true;
        }
        catch (Exception ex)
        {
            why = ex.Message;
            return false;
        }
    }

    private static Selection? ReadOnce(out string why)
    {
        why = "";
        try
        {
            if (FocusedText() is not { } found)
            {
                var f = AutomationElement.FocusedElement?.Current;
                why = $"the focus is on {f?.ControlType.ProgrammaticName ?? "nothing"} ({f?.ClassName}), not a text box";
                return null;
            }
            var (box, pattern) = found;
            var text = new System.Text.StringBuilder();
            var lines = new List<Rect>();
            foreach (var range in pattern.GetSelection())
            {
                if (text.Length > 0) text.Append('\n');
                text.Append(range.GetText(MaxChars + 1));
                foreach (var r in range.GetBoundingRectangles())
                    if (!r.IsEmpty && r.Width > 0 && r.Height > 0) lines.Add(r);
            }

            var s = text.ToString().Trim();
            why = $"{s.Length} characters selected";
            if (s.Length < MinChars || s.Length > MaxChars) return null;
            if (s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length < MinWords) return null;
            why = "the selected text isn't on screen";

            // Lines scrolled out of view have no rectangle; the part on screen is what the glass covers.
            var visible = box.Current.BoundingRectangle;
            if (!visible.IsEmpty) lines = lines.Select(r => Rect.Intersect(r, visible)).ToList();
            lines.RemoveAll(r => r.IsEmpty || r.Width < 2 || r.Height < 4);
            if (lines.Count == 0) lines.Add(visible); // the app doesn't say where the text is: look for it in the whole box
            if (lines[0].IsEmpty || lines[0].Height < 4) return null;
            return new Selection(s, lines, Native.GetForegroundWindow(), visible);
        }
        catch (Exception ex)
        {
            why = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// True when the same text is still selected in the same window, so pasting replaces exactly it. The menu bar can take
    /// the focus just after the selection was first read (Alt again), so this leaves it first too.
    /// </summary>
    public static bool StillSelected(Selection before)
    {
        if (Native.GetForegroundWindow() != before.Window) return false;
        TypingTarget.LeaveMenu();
        try
        {
            if (FocusedText() is not { } found) return false;
            var now = string.Join('\n', found.Pattern.GetSelection().Select(r => r.GetText(MaxChars + 1)));
            return Squash(now) == Squash(before.Text);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Where the just pasted <paramref name="text"/> is, one box per line, once the app has drawn it and it has stopped
    /// moving. Empty when the app doesn't say. Call off the UI thread; it never throws.
    /// </summary>
    public static IReadOnlyList<Rect> Locate(string text)
    {
        var parts = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<Rect> last = [];
        for (var i = 0; i < 14; i++)
        {
            Thread.Sleep(40);
            try
            {
                if (FocusedText() is not { } found) continue;
                var range = found.Pattern.DocumentRange.FindText(parts[0], false, false);
                var end = found.Pattern.DocumentRange.FindText(parts[^1], true, false);
                if (range is null || end is null) continue;
                range.MoveEndpointByRange(TextPatternRangeEndpoint.End, end, TextPatternRangeEndpoint.End);
                var visible = found.Box.Current.BoundingRectangle;
                var lines = range.GetBoundingRectangles().Select(r => Rect.Intersect(r, visible)).Where(r => !r.IsEmpty && r.Width > 2 && r.Height > 4).ToList();
                if (lines.Count > 0 && lines.SequenceEqual(last)) return lines;
                last = lines;
            }
            catch
            {
                // The app is rebuilding its box: look again.
            }
        }
        return last;
    }

    /// <summary>The focused editable box (or the nearest of its parents) that can report a selection.</summary>
    private static (AutomationElement Box, TextPattern Pattern)? FocusedText()
    {
        var el = AutomationElement.FocusedElement;
        if (el is null || el.Current.ProcessId == Environment.ProcessId || el.Current.IsPassword) return null;

        // In browsers the focus can sit on a paragraph inside the editable area; the area itself has the pattern.
        var walker = TreeWalker.ControlViewWalker;
        for (var hop = 0; el is not null && hop < 4; hop++, el = walker.GetParent(el))
        {
            if (!el.TryGetCurrentPattern(TextPattern.Pattern, out var p)) continue;
            var pattern = (TextPattern)p;
            if (pattern.SupportedTextSelection != SupportedTextSelection.None && Editable(el)) return (el, pattern);
        }
        return null;
    }

    /// <summary>A box you can type into: an editable value, or an edit/document surface that takes the keyboard.</summary>
    internal static bool Editable(AutomationElement el)
    {
        if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var v)) return !((ValuePattern)v).Current.IsReadOnly;
        var type = el.Current.ControlType;
        if (type != ControlType.Edit && type != ControlType.Document) return false;
        if (!el.Current.IsKeyboardFocusable) return false;
        // A whole web page is a read-only Document; its editable boxes are Edit controls (or Documents with a value).
        return type == ControlType.Edit || !IsWebPage(el);
    }

    private static bool IsWebPage(AutomationElement el)
    {
        var cls = el.Current.ClassName ?? "";
        return cls.StartsWith("Chrome_RenderWidgetHost", StringComparison.Ordinal)
               || el.Current.FrameworkId is "Chrome" && el.Current.ControlType == ControlType.Document;
    }

    private static string Squash(string s) =>
        string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
