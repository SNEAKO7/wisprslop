using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using WisprBack.Core;
using Drawing = System.Drawing;

namespace WisprSlop.Core;

/// <summary>One control of the window in front, numbered as the model sees it.</summary>
public sealed record UiControl(int Id, string Role, string Name, bool Focused, bool Password, AutomationElement Element);

/// <summary>The window in front: title, app and its visible controls, read through UI Automation (what screen readers use).</summary>
public sealed record UiScreen(IntPtr Window, string Title, string App, IReadOnlyList<UiControl> Controls)
{
    public static readonly UiScreen Empty = new(IntPtr.Zero, "", "", []);

    /// <summary>The text the model gets: "Window: title (app)" then one numbered line per control.</summary>
    public string Describe()
    {
        var sb = new StringBuilder($"Window: {Title} ({App})");
        foreach (var c in Controls)
        {
            sb.Append('\n').Append(c.Id).Append(' ').Append(c.Role).Append(" \"").Append(c.Name).Append('"');
            if (c.Focused) sb.Append(" (cursor here)");
        }
        return sb.ToString();
    }
}

/// <summary>One action the model chose: open, switch, click, type, key, search, system, read, describe or none.</summary>
public sealed record VoiceAction(string Action, string Target, string Text)
{
    public static VoiceAction? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            string Get(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            var action = Get("action");
            return action.Length == 0 ? null : new VoiceAction(action, Get("target"), Get("text"));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Voice control's hands on Windows. It reads the window in front as text through UI Automation instead of a
/// screenshot (cheap, exact, no GPU), finds apps the way the Start menu lists them, and acts through UI Automation
/// patterns, tagged key presses and Windows' built-in text recognition (OCR) for "read" and "describe".
/// </summary>
public static partial class Desktop
{
    private const int MaxControls = 50; // keeps the model's prompt small (about 400 tokens) and its pick quick

    private static readonly Condition Wanted = new AndCondition(
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
        new PropertyCondition(AutomationElement.IsEnabledProperty, true),
        new OrCondition(
            new[]
            {
                ControlType.Button, ControlType.Edit, ControlType.Hyperlink, ControlType.MenuItem, ControlType.TabItem,
                ControlType.ListItem, ControlType.CheckBox, ControlType.RadioButton, ControlType.ComboBox,
                ControlType.TreeItem, ControlType.SplitButton, ControlType.Document,
            }.Select(t => (Condition)new PropertyCondition(AutomationElement.ControlTypeProperty, t)).ToArray()));

    // ----- reading the screen -----

    /// <summary>Reads the window in front. Call off the UI thread: a busy app can take a moment to answer.</summary>
    public static UiScreen Read()
    {
        var hwnd = Native.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return UiScreen.Empty;
        var controls = new List<UiControl>();
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            var cache = new CacheRequest();
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.ControlTypeProperty);
            cache.Add(AutomationElement.HasKeyboardFocusProperty);
            cache.Add(AutomationElement.IsPasswordProperty);
            AutomationElementCollection found;
            using (cache.Activate()) found = root.FindAll(TreeScope.Descendants, Wanted); // one cross-process call for all of them

            var seen = new HashSet<string>();
            foreach (AutomationElement e in found)
            {
                var c = e.Cached;
                var typing = c.ControlType == ControlType.Edit || c.ControlType == ControlType.ComboBox || c.ControlType == ControlType.Document;
                var name = Clip(Regex.Replace(c.Name ?? "", @"\s+", " ").Trim(), 60);
                if (name.Length == 0 && !typing) continue;                           // a nameless button means nothing to the model
                if (!typing && !c.HasKeyboardFocus && !seen.Add(c.ControlType.Id + name)) continue;
                var role = c.ControlType.ProgrammaticName.Replace("ControlType.", "").ToLowerInvariant();
                controls.Add(new UiControl(controls.Count + 1, role, name, c.HasKeyboardFocus, c.IsPassword, e));
                if (controls.Count == MaxControls) break;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Reading the window in front failed", ex);
        }
        return new UiScreen(hwnd, Clip(WindowTitle(hwnd), 80), AppName(hwnd), controls);
    }

    // ----- doing it -----

    /// <summary>Whether an action can't be undone (send, delete, buy, Enter, close...): then the user confirms it first.</summary>
    public static string? Risk(VoiceAction a, UiScreen s)
    {
        if (a.Action == "click" && Find(a, s) is { } c && RiskyName().IsMatch(c.Name)) return $"Click “{c.Name}”?";
        if (a.Action == "key" && RiskyKeys().IsMatch(a.Text.Replace(" ", "").ToLowerInvariant())) return $"Press {a.Text}?";
        return null;
    }

    /// <summary>Carries out the action and returns the line for the pill. Call on the UI thread (typing pastes from it).</summary>
    /// <param name="see">Describes a PNG with the local model; null when it can't (then only the text in it is typed).</param>
    public static async Task<string> RunAsync(VoiceAction a, UiScreen s, Func<string, Task> type, Func<Stream?> clipboardImage,
        Action<string> say, Func<byte[], Task<string?>> see)
    {
        try
        {
            switch (a.Action)
            {
                case "open":
                    return await Task.Run(() => Open(a.Target));
                case "switch":
                    return await Task.Run(() => Switch(a.Target));
                case "click":
                    return Find(a, s) is { } c ? await Task.Run(() => Click(c)) : "That isn't on the screen";
                case "type":
                {
                    if (a.Text.Length == 0) return "Nothing to type";
                    var box = a.Target.Length > 0 ? Find(a, s) : null;
                    var password = await Task.Run(() =>
                    {
                        box?.Element.SetFocus();
                        return box?.Password ?? AutomationElement.FocusedElement?.Current.IsPassword ?? false;
                    });
                    if (password) return "I don't type into password boxes";
                    if (Native.GetForegroundWindow() != s.Window) return "The window changed, so I didn't type";
                    await type(a.Text);
                    return $"Typed “{Clip(a.Text, 40)}”";
                }
                case "key":
                    return PressKeys(a.Text) ? $"Pressed {a.Text}" : $"I can't press “{a.Text}”";
                case "search":
                    if (a.Text.Length == 0) return "Nothing to search for";
                    Process.Start(new ProcessStartInfo("https://www.google.com/search?q=" + Uri.EscapeDataString(a.Text)) { UseShellExecute = true });
                    return $"Searching “{Clip(a.Text, 40)}”";
                case "system":
                    return SystemAction(a.Target, s.Window);
                case "read":
                {
                    var text = await OcrAsync(CaptureWindow(s.Window));
                    if (text.Length == 0) return "No text to read there";
                    say(text);
                    return "Reading the window";
                }
                case "describe":
                {
                    var fromClipboard = a.Target.Equals("clipboard", StringComparison.OrdinalIgnoreCase);
                    var image = fromClipboard ? clipboardImage() : CaptureMonitor(s.Window);
                    if (image is null) return "No image on the clipboard";
                    var png = await Task.Run(() => ToPng(image));
                    image.Position = 0;
                    // What it shows (the local model) and the exact text in it (Windows OCR), at the same time.
                    var seen = see(png);
                    var text = await OcrAsync(image);
                    var shows = Flat(await seen ?? "");
                    if (shows.Length == 0 && text.Length == 0) return "Couldn't read anything in it";
                    var line = (fromClipboard ? "[Image, described locally] " : "[Screen, described locally] ")
                               + (shows.Length > 0 ? shows : "")
                               + (text.Length > 0 ? (shows.Length > 0 ? " | Text in it: " : "Text in it: ") + Flat(text, " | ") : "");
                    // Describing takes seconds: if another window came to the front meanwhile, never type into it.
                    if (Native.GetForegroundWindow() != s.Window)
                    {
                        System.Windows.Clipboard.SetText(Clip(line, 4000));
                        return "The window changed · copied it instead, paste with Ctrl+V";
                    }
                    // One line: a newline could send the message, or run a command in a terminal.
                    await type(Clip(line, 4000));
                    return "Typed it as text: no image tokens";
                }
                default:
                    return a.Text.Length > 0 ? $"Can't do that: {Clip(a.Text, 50)}" : "Didn't get a command";
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Voice action {a} failed", ex);
            return "That didn't work · see log.txt";
        }
    }

    private static UiControl? Find(VoiceAction a, UiScreen s) =>
        int.TryParse(a.Target, out var id) && id >= 1 && id <= s.Controls.Count ? s.Controls[id - 1] : null;

    private static string Click(UiControl c)
    {
        var e = c.Element;
        if (e.TryGetCurrentPattern(InvokePattern.Pattern, out var p)) ((InvokePattern)p).Invoke();
        else if (e.TryGetCurrentPattern(TogglePattern.Pattern, out p)) ((TogglePattern)p).Toggle();
        else if (e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out p)) ((SelectionItemPattern)p).Select();
        else if (e.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out p))
        {
            var ec = (ExpandCollapsePattern)p;
            if (ec.Current.ExpandCollapseState == ExpandCollapseState.Expanded) ec.Collapse(); else ec.Expand();
        }
        else
        {
            var r = e.Current.BoundingRectangle; // physical pixels: the app is per-monitor DPI aware
            if (r.IsEmpty) return $"Couldn't click “{c.Name}”";
            SetCursorPos((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2));
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, (UIntPtr)Native.SlopTag);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, (UIntPtr)Native.SlopTag);
        }
        return $"Clicked “{Clip(c.Name, 40)}”";
    }

    // ----- apps and windows -----

    private static List<(string Name, string Id)> _apps = [];
    private static DateTime _appsRead;

    /// <summary>Starts the best match among the apps the Start menu lists (desktop and Store apps alike).</summary>
    private static string Open(string want)
    {
        if (want.Length == 0) return "Which app?";
        var hit = BestApp(want);
        if (hit is null && DateTime.UtcNow - _appsRead > TimeSpan.FromSeconds(30))
        {
            _apps = ListApps();
            _appsRead = DateTime.UtcNow;
            hit = BestApp(want);
        }
        if (hit is { } app)
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{app.Id}") { UseShellExecute = true });
            return $"Opening {app.Name}";
        }
        try
        {
            Process.Start(new ProcessStartInfo(want) { UseShellExecute = true }); // notepad, calc, an App Paths name...
            return $"Opening {want}";
        }
        catch
        {
            return $"No app called “{Clip(want, 30)}”";
        }
    }

    private static (string Name, string Id)? BestApp(string want)
    {
        var best = _apps.Where(a => !a.Name.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase))
            .Select(a => (App: a, Score: VoiceRules.Score(want, a.Name)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).ThenBy(x => x.App.Name.Length)
            .FirstOrDefault();
        return best.Score > 0 ? best.App : null;
    }

    /// <summary>The Start menu's app list (shell:AppsFolder). Shell objects want an STA thread.</summary>
    private static List<(string Name, string Id)> ListApps()
    {
        var list = new List<(string, string)>();
        var t = new Thread(() =>
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
                foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items())
                    list.Add(((string)item.Name, (string)item.Path));
            }
            catch (Exception ex)
            {
                Log.Error("Listing apps failed", ex);
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(5000);
        return list;
    }

    /// <summary>Brings an open app to the front; opens it when it isn't running.</summary>
    private static string Switch(string want)
    {
        var best = Process.GetProcesses()
            .Where(p => p.MainWindowHandle != IntPtr.Zero && p.Id != Environment.ProcessId)
            .Select(p => (P: p, Score: Math.Max(VoiceRules.Score(want, p.ProcessName), VoiceRules.Score(want, p.MainWindowTitle))))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .FirstOrDefault();
        if (best.P is null) return Open(want);

        var h = best.P.MainWindowHandle;
        if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
        // Windows lets the process that sent the last input take the foreground: send a key that does nothing.
        Native.SendKey(Native.VK_MASK, keyUp: false);
        Native.SendKey(Native.VK_MASK, keyUp: true);
        SetForegroundWindow(h);
        return $"Switched to {Clip(best.P.MainWindowTitle.Length > 0 ? best.P.MainWindowTitle : best.P.ProcessName, 40)}";
    }

    // ----- keys and system -----

    /// <summary>Presses a chord such as "ctrl+s", "enter" or "win+shift+s" with tagged events (Wispr Slop's own hooks skip them).</summary>
    private static bool PressKeys(string chord)
    {
        var vks = new List<ushort>();
        foreach (var part in chord.ToLowerInvariant().Replace(" ", "").Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            if (KeyCode(part) is not { } vk) return false;
            vks.Add(vk);
        }
        if (vks.Count == 0) return false;
        foreach (var vk in vks) Native.SendKey(vk, keyUp: false);
        for (var i = vks.Count - 1; i >= 0; i--) Native.SendKey(vks[i], keyUp: true);
        return true;
    }

    private static ushort? KeyCode(string k) => k switch
    {
        "ctrl" or "control" => 0x11, "alt" => 0x12, "shift" => 0x10, "win" or "windows" => 0x5B,
        "enter" or "return" => 0x0D, "esc" or "escape" => 0x1B, "tab" => 0x09, "space" => 0x20,
        "backspace" => 0x08, "delete" or "del" => 0x2E, "insert" => 0x2D, "home" => 0x24, "end" => 0x23,
        "pageup" => 0x21, "pagedown" => 0x22, "up" => 0x26, "down" => 0x28, "left" => 0x25, "right" => 0x27,
        "printscreen" => 0x2C,
        _ when k.Length == 1 && char.IsAsciiLetterOrDigit(k[0]) => char.ToUpperInvariant(k[0]),
        _ when k.Length is 2 or 3 && k[0] == 'f' && int.TryParse(k[1..], out var f) && f is >= 1 and <= 12 => (ushort)(0x6F + f),
        _ => null,
    };

    private static string SystemAction(string what, IntPtr window)
    {
        switch (what)
        {
            case "volume_up": for (var i = 0; i < 5; i++) Tap(0xAF); return "Volume up";
            case "volume_down": for (var i = 0; i < 5; i++) Tap(0xAE); return "Volume down";
            case "mute": Tap(0xAD); return "Mute toggled";
            case "lock": LockWorkStation(); return "Locked";
            case "minimize": ShowWindow(window, 6); return "Minimised";
            case "maximize": ShowWindow(window, 3); return "Maximised";
            case "show_desktop": PressKeys("win+d"); return "Desktop";
            default: return $"I can't do “{what}”";
        }

        static void Tap(ushort vk)
        {
            Native.SendKey(vk, keyUp: false);
            Native.SendKey(vk, keyUp: true);
        }
    }

    // ----- text recognition (Windows OCR, on the CPU, offline) -----

    private static OcrEngine? _ocr;

    /// <summary>The text in an image, one line per line; "" when there is none. Windows OCR, no model download.</summary>
    public static async Task<string> OcrAsync(Stream image)
    {
        using (image)
        {
            _ocr ??= OcrEngine.TryCreateFromUserProfileLanguages()
                     ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"));
            if (_ocr is null) return "";
            var decoder = await BitmapDecoder.CreateAsync(image.AsRandomAccessStream());
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            var result = await _ocr.RecognizeAsync(bitmap);
            return string.Join("\n", result.Lines.Select(l => l.Text)).Trim();
        }
    }

    private static Stream CaptureWindow(IntPtr window) =>
        GetWindowRect(window, out var r) && r.Right > r.Left
            ? Capture(Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom))
            : CaptureMonitor(window);

    // The pill is excluded from screen capture, so it never shows up in these.
    private static Stream CaptureMonitor(IntPtr window) => Capture(System.Windows.Forms.Screen.FromHandle(window).Bounds);

    private static Stream Capture(Drawing.Rectangle r)
    {
        r.Intersect(System.Windows.Forms.SystemInformation.VirtualScreen);
        using var bmp = new Drawing.Bitmap(Math.Max(1, r.Width), Math.Max(1, r.Height));
        using (var g = Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(r.Location, Drawing.Point.Empty, r.Size);
        var ms = new MemoryStream();
        bmp.Save(ms, Drawing.Imaging.ImageFormat.Bmp); // no compression: fastest to write and to decode
        ms.Position = 0;
        return ms;
    }

    // ----- helpers -----

    private static string Flat(string s, string join = " ") =>
        string.Join(join, s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>The image as PNG, at most 1600 px wide (the model scales it to its token budget anyway).</summary>
    private static byte[] ToPng(Stream image)
    {
        using var src = new Drawing.Bitmap(image);
        var scale = Math.Min(1.0, 1600.0 / src.Width);
        using var bmp = scale < 1 ? new Drawing.Bitmap(src, (int)(src.Width * scale), (int)(src.Height * scale)) : new Drawing.Bitmap(src);
        using var ms = new MemoryStream();
        bmp.Save(ms, Drawing.Imaging.ImageFormat.Png);
        return ms.ToArray();
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static string WindowTitle(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetWindowTextW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string AppName(IntPtr h)
    {
        try
        {
            Native.GetWindowThreadProcessId(h, out var pid);
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch
        {
            return "";
        }
    }

    [GeneratedRegex(@"\b(send|delete|remove|discard|buy|pay|purchase|order|checkout|submit|post|publish|reply all|uninstall|format|erase|empty|sign out|log ?out|transfer|don'?t save|close)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RiskyName();

    [GeneratedRegex(@"^(ctrl\+)?enter$|alt\+f4|^ctrl\+[wq]$|shift\+del(ete)?")]
    private static partial Regex RiskyKeys();

    private const int SW_RESTORE = 9;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x02, MOUSEEVENTF_LEFTUP = 0x04;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int max);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

    [DllImport("user32.dll")]
    private static extern bool LockWorkStation();
}
