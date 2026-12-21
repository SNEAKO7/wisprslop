using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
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

/// <summary>One action the model chose: open, switch, navigate, click, type, key, search, system, read, describe or none.</summary>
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
    public static UiScreen Read() => Read(Native.GetForegroundWindow());

    /// <summary>Reads the given window, in front or not.</summary>
    public static UiScreen Read(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return UiScreen.Empty;
        var app = AppName(hwnd);
        var controls = new List<UiControl>();
        try
        {
            var cache = new CacheRequest { TreeScope = TreeScope.Subtree, TreeFilter = Wanted };
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.ControlTypeProperty);
            cache.Add(AutomationElement.HasKeyboardFocusProperty);
            cache.Add(AutomationElement.IsPasswordProperty);
            cache.Add(AutomationElement.ClassNameProperty);
            // One cross-process call: every wanted control of the window, with its properties and where it sits in the tree.
            var root = AutomationElement.FromHandle(hwnd).GetUpdatedCache(cache);

            // In a browser the page comes first (its links, buttons and boxes are what people mean), then the browser's
            // own controls (address bar, tabs), which keep up to 10 places. Other apps: screen-reader order, as before.
            var page = new List<AutomationElement>();
            var rest = new List<AutomationElement>();
            Collect(root, false, IsBrowser(app), page, rest);
            var onPage = Accept(page, inPage: true);
            var around = Accept(rest, inPage: false);
            var picked = Fit(onPage, MaxControls - Math.Min(10, around.Count));
            picked.AddRange(Fit(around, MaxControls - picked.Count));
            foreach (var c in picked)
                controls.Add(new UiControl(controls.Count + 1, c.Role, c.Name, c.Focused, c.Password, c.E));
        }
        catch (Exception ex)
        {
            Log.Error("Reading the window in front failed", ex);
        }
        return new UiScreen(hwnd, Clip(WindowTitle(hwnd), 80), app, controls);
    }

    private readonly record struct Seen(AutomationElement E, string Role, string Name, bool Focused, bool Password, bool Typing);

    /// <summary>The cached tree in reading order, split into the web page's controls and everything else.</summary>
    private static void Collect(AutomationElement parent, bool inPage, bool browser, List<AutomationElement> page, List<AutomationElement> rest)
    {
        foreach (AutomationElement e in parent.CachedChildren)
        {
            var isPage = IsPage(e);
            var here = inPage || browser && isPage;
            // Chromium's own views (WebView, ContentsWebView, LocationIconView...) call themselves documents too: not controls.
            if (!browser || isPage || e.Cached.ControlType != ControlType.Document) (here ? page : rest).Add(e);
            Collect(e, here, browser, page, rest);
        }
    }

    // A browser's web page is a Document; Chromium also calls its views one ("WebView", "LocationIconView").
    private static bool IsPage(AutomationElement e) =>
        e.Cached.ControlType == ControlType.Document && !(e.Cached.ClassName ?? "").EndsWith("View", StringComparison.Ordinal);

    private static List<Seen> Accept(List<AutomationElement> found, bool inPage)
    {
        var list = new List<Seen>();
        var seen = new Dictionary<string, int>();
        foreach (var e in found)
        {
            var c = e.Cached;
            var typing = c.ControlType == ControlType.Edit || c.ControlType == ControlType.ComboBox || c.ControlType == ControlType.Document;
            var name = Clip(Regex.Replace(c.Name ?? "", @"\s+", " ").Trim(), 60);
            if (name.Length == 0 && !typing) continue;                           // a nameless button means nothing to the model
            var role = c.ControlType.ProgrammaticName.Replace("ControlType.", "").ToLowerInvariant();
            var item = new Seen(e, role, name, c.HasKeyboardFocus, c.IsPassword, typing);
            if (!typing && !c.HasKeyboardFocus)
            {
                // On a page a list row and the link inside it carry the same name: keep one, the link (it clicks).
                var key = inPage ? name : role + name;
                if (seen.TryGetValue(key, out var at))
                {
                    if (list[at].Role is "listitem" or "treeitem" && role is "hyperlink" or "button") list[at] = item;
                    continue;
                }
                seen[key] = list.Count;
            }
            list.Add(item);
        }
        return list;
    }

    /// <summary>At most <paramref name="cap"/>: every box you can type in, the one with the cursor and the tabs first, then
    /// the rest in reading order; the result stays in reading order.</summary>
    private static List<Seen> Fit(List<Seen> list, int cap)
    {
        if (list.Count <= cap) return list;
        var keep = new bool[list.Count];
        var n = 0;
        for (var i = 0; i < list.Count && n < cap; i++)
            if (list[i].Typing || list[i].Focused || list[i].Role == "tabitem") { keep[i] = true; n++; }
        for (var i = 0; i < list.Count && n < cap; i++)
            if (!keep[i]) { keep[i] = true; n++; }
        return list.Where((_, i) => keep[i]).ToList();
    }

    // ----- doing it -----

    /// <summary>Whether an action can't be undone (send, delete, buy, Enter, close...): then the user confirms it first.</summary>
    public static string? Risk(VoiceAction a, UiScreen s)
    {
        if (a.Action == "click" && Find(a, s) is { } c && RiskyName().IsMatch(c.Name)) return $"Click “{c.Name}”?";
        var keys = a.Text.Replace(" ", "").ToLowerInvariant();
        if (a.Action == "key" && RiskyKeys().IsMatch(keys)) return $"Press {a.Text}?";
        // Delete in a file window removes the selected files (in a text box it only removes letters, which undo brings back).
        if (a.Action == "key" && keys is "del" or "delete" && s.App.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            return "Delete the selected files?";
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
                case "navigate":
                    return await NavigateAsync(a, type);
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
        if (BrowserWord().IsMatch(want.Trim())) return OpenBrowser();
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

    /// <summary>"Open the browser": the browser already open comes to the front, else the default one starts.</summary>
    private static string OpenBrowser()
    {
        var open = Process.GetProcesses()
            .Where(p => p.MainWindowHandle != IntPtr.Zero && BrowserApps.Contains(p.ProcessName))
            .OrderByDescending(p => p.MainWindowHandle == Native.GetForegroundWindow())
            .FirstOrDefault();
        if (open is not null)
        {
            BringToFront(open.MainWindowHandle);
            return $"Switched to {Browsers.FirstOrDefault(b => b.Process.Equals(open.ProcessName, StringComparison.OrdinalIgnoreCase))?.Name ?? open.ProcessName}";
        }
        if (DefaultBrowserExe() is { } exe)
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            return $"Opening {Browsers.FirstOrDefault(b => b.Exe.Equals(Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase))?.Name ?? "the browser"}";
        }
        Process.Start(new ProcessStartInfo("https://www.google.com") { UseShellExecute = true });
        return "Opening the browser";
    }

    /// <summary>The program Windows opens web links with (Settings, Default apps), or null when it can't tell.</summary>
    private static string? DefaultBrowserExe()
    {
        try
        {
            using var choice = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            if (choice?.GetValue("ProgId") is not string progId) return null;
            using var cmd = Registry.ClassesRoot.OpenSubKey(progId + @"\shell\open\command");
            var exe = (cmd?.GetValue("") as string)?.Split('"', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            return exe is not null && File.Exists(exe) ? exe : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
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

        BringToFront(best.P.MainWindowHandle);
        return $"Switched to {Clip(best.P.MainWindowTitle.Length > 0 ? best.P.MainWindowTitle : best.P.ProcessName, 40)}";
    }

    // The open window that best matches an app name (by process or title), other than the given one.
    private static IntPtr WindowFor(string want, IntPtr except) =>
        Process.GetProcesses()
            .Where(p => p.MainWindowHandle != IntPtr.Zero && p.MainWindowHandle != except && p.Id != Environment.ProcessId)
            .Select(p => (H: p.MainWindowHandle, Score: Math.Max(VoiceRules.Score(want, p.ProcessName), VoiceRules.Score(want, p.MainWindowTitle))))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Select(x => x.H)
            .FirstOrDefault();

    /// <summary>
    /// After open, switch or navigate: waits, at most <paramref name="max"/>, until the new window is in front and its
    /// controls have stopped changing (navigate: until the new page's address and title are there). Chained commands
    /// call it between steps, then Read() again. True when it settled; other actions return true at once.
    /// </summary>
    public static async Task<bool> SettleAsync(VoiceAction done, IntPtr windowBefore, TimeSpan max)
    {
        if (done.Action is not ("open" or "switch" or "navigate")) return true;
        var start = DateTime.UtcNow;
        var page = done.Action == "navigate";
        var browser = done.Action == "open" && BrowserWord().IsMatch(done.Target.Trim()); // may already have been in front
        var site = page && ToUrl(done.Target) is { } u ? Site(u) : "";
        var from = _navigatedFrom;
        var nudged = false;
        string? last = null;
        DateTime changed = start, frontSince = start;
        DateTime? readySince = null;
        IntPtr was = IntPtr.Zero;
        await Task.Delay(page ? 300 : 100);
        while (DateTime.UtcNow - start < max)
        {
            var now = DateTime.UtcNow;
            var fg = Native.GetForegroundWindow();
            var front = fg != IntPtr.Zero && (page || browser ? IsBrowser(AppName(fg)) : fg != windowBefore || done.Action == "switch");
            if (!front && done.Action == "open" && !nudged && now - start > max / 2)
            {
                // Windows sometimes keeps a newly started app behind: bring its window forward.
                nudged = true;
                if (await Task.Run(() => WindowFor(done.Target, windowBefore)) is var w && w != IntPtr.Zero) BringToFront(w);
            }
            if (front)
            {
                if (fg != was)
                {
                    was = fg;
                    frontSince = now;
                    last = null;
                    readySince = null;
                }
                try
                {
                    var (count, url, title) = await Task.Run(() => Look(fg));
                    var ready = page
                        ? url.Length > 0 && title.Length > 0
                          && (site.Length > 0 && url.Contains(site, StringComparison.OrdinalIgnoreCase)
                              || (fg == from.Window ? url != from.Url : fg != windowBefore))
                        : count > 3 || count > 0 && now - frontSince >= TimeSpan.FromSeconds(1.5); // more than the caption buttons
                    var sig = $"{count}|{url}|{title}";
                    if (sig != last) (last, changed) = (sig, now);
                    readySince = ready ? readySince ?? now : null;
                    // Ready, and either nothing changed for half a second or it has been ready a while (busy pages never sit still).
                    if (ready && (now - changed >= TimeSpan.FromMilliseconds(500) || now - readySince >= TimeSpan.FromSeconds(1.5)))
                        return true;
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException)
                {
                    // the window is still being built, or went away: look again
                }
            }
            else
            {
                was = IntPtr.Zero;
            }
            await Task.Delay(200);
        }
        return false;
    }

    // ----- websites -----

    private sealed record Browser(string Name, string Process, string Exe, string Folder, string[] Words);

    // Folder: where it installs under %LOCALAPPDATA% or Program Files.
    private static readonly Browser[] Browsers =
    [
        new("Comet", "comet", "comet.exe", @"Perplexity\Comet\Application", ["comet", "perplexity"]),
        new("Chrome", "chrome", "chrome.exe", @"Google\Chrome\Application", ["chrome", "google"]),
        new("Edge", "msedge", "msedge.exe", @"Microsoft\Edge\Application", ["edge", "msedge"]),
        new("Firefox", "firefox", "firefox.exe", "Mozilla Firefox", ["firefox", "mozilla"]),
        new("Brave", "brave", "brave.exe", @"BraveSoftware\Brave-Browser\Application", ["brave"]),
        new("Opera", "opera", "opera.exe", @"Programs\Opera", ["opera"]),
        new("Vivaldi", "vivaldi", "vivaldi.exe", @"Vivaldi\Application", ["vivaldi"]),
        new("Arc", "arc", "arc.exe", "", ["arc"]),
    ];

    private static readonly HashSet<string> BrowserApps = new(
        Browsers.Select(b => b.Process).Concat(["chromium", "zen", "librewolf", "waterfox", "iexplore"]), StringComparer.OrdinalIgnoreCase);

    private static bool IsBrowser(string app) => BrowserApps.Contains(app);

    /// <summary>Whether the app (its process name) is a web browser.</summary>
    public static bool IsBrowserApp(string app) => IsBrowser(app);

    /// <summary>All the text you can see in a window, one line per line (Windows OCR, on this PC); "" when none.</summary>
    public static Task<string> ReadTextAsync(IntPtr window) => OcrAsync(CaptureWindow(window));

    // The page before the last navigate (its window and address), so SettleAsync can tell when the new one is there.
    private static (IntPtr Window, string Url) _navigatedFrom;

    /// <summary>
    /// Opens a website: in the browser named (its window brought to the front, or started with the address), else in the
    /// browser in front, else in the default browser. In an open window it goes through the address bar like a person.
    /// </summary>
    private static async Task<string> NavigateAsync(VoiceAction a, Func<string, Task> type)
    {
        if (ToUrl(a.Target) is not { } url) return "Which website?";
        var site = Site(url);
        var b = KnownBrowser(a.Text);
        var says = b is null ? $"Opening {site}" : $"Opening {site} in {b.Name}";
        _navigatedFrom = (IntPtr.Zero, "");

        var front = Native.GetForegroundWindow();
        var frontApp = AppName(front);
        var window = b is null ? (IsBrowser(frontApp) ? front : IntPtr.Zero)
            : frontApp.Equals(b.Process, StringComparison.OrdinalIgnoreCase) ? front : await Task.Run(() => WindowOf(b.Process));
        if (window != IntPtr.Zero)
        {
            if (window != front)
            {
                BringToFront(window);
                for (var i = 0; i < 20 && Native.GetForegroundWindow() != window; i++) await Task.Delay(50);
            }
            if (Native.GetForegroundWindow() == window)
            {
                _navigatedFrom = (window, await Task.Run(() =>
                {
                    try { return Look(window).Url; }
                    catch (Exception ex) when (ex is ElementNotAvailableException or COMException) { return ""; }
                }));
                PressKeys("ctrl+l"); // the address bar, its text selected
                await Task.Delay(120);
                if (Native.GetForegroundWindow() != window) return "The window changed, so I didn't type";
                await type(url);
                await Task.Delay(80);
                PressKeys("delete"); // drops an address the browser may have filled in after it
                PressKeys("enter");
                return says;
            }
        }
        // Not open, or it wouldn't come forward: hand the address to the browser itself (a running one opens a new tab).
        if (b is not null && await Task.Run(() => Launch(b, url))) return says;
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        return b is null ? says : $"Couldn't start {b.Name} · opening {site} in the default browser";
    }

    /// <summary>"youtube.com", "x.org/path" or "https://…" as an http(s) address; a bare word gets ".com", words with spaces
    /// become a web search. Null when there is nothing to open.</summary>
    private static string? ToUrl(string target)
    {
        var t = target.Trim().Trim('"', '\'', '<', '>').TrimEnd('.', '/');
        if (t.Length == 0) return null;
        if (t.Contains(' ')) return "https://www.google.com/search?q=" + Uri.EscapeDataString(t);
        if (!t.Contains("://"))
            t = t.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || t.StartsWith("127.") ? "http://" + t
                : "https://" + (t.Contains('.') ? t : t + ".com");
        return Uri.TryCreate(t, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.AbsoluteUri : null;
    }

    // "https://www.youtube.com/" -> "youtube.com", for the pill and for spotting the page once it is there.
    private static string Site(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? (u.Host.StartsWith("www.") ? u.Host[4..] : u.Host) : url;

    private static Browser? KnownBrowser(string said)
    {
        var words = said.ToLowerInvariant().Split([' ', '-', '.', ','], StringSplitOptions.RemoveEmptyEntries);
        return Browsers.FirstOrDefault(b => b.Words.Any(words.Contains));
    }

    private static IntPtr WindowOf(string process)
    {
        var found = IntPtr.Zero;
        foreach (var p in Process.GetProcessesByName(process))
        {
            if (found == IntPtr.Zero) found = p.MainWindowHandle;
            p.Dispose();
        }
        return found;
    }

    /// <summary>Starts the browser with the address. Windows finds it through App Paths; else the Start menu's browser
    /// list or its usual folder.</summary>
    private static bool Launch(Browser b, string url)
    {
        var arg = "\"" + url + "\"";
        try
        {
            Process.Start(new ProcessStartInfo(b.Exe, arg) { UseShellExecute = true });
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // not registered under App Paths
        }
        if (Installed(b) is not { } exe) return false;
        Process.Start(new ProcessStartInfo(exe, arg) { UseShellExecute = true });
        return true;
    }

    private static string? Installed(Browser b)
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            // The browsers Windows offers under Default apps.
            using var list = hive.OpenSubKey(@"SOFTWARE\Clients\StartMenuInternet");
            foreach (var name in list?.GetSubKeyNames() ?? [])
            {
                using var cmd = list!.OpenSubKey(name + @"\shell\open\command");
                var exe = (cmd?.GetValue("") as string)?.Split('"', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (exe is not null && File.Exists(exe)
                    && (name.Contains(b.Name, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(exe).Equals(b.Exe, StringComparison.OrdinalIgnoreCase)))
                    return exe;
            }
        }
        if (b.Folder.Length == 0) return null;
        return new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(f => Path.Combine(Environment.GetFolderPath(f), b.Folder, b.Exe))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>What a window shows right now: how many controls, and in a browser the page's address and title.</summary>
    private static (int Count, string Url, string Title) Look(IntPtr h)
    {
        var cache = new CacheRequest { TreeScope = TreeScope.Subtree, TreeFilter = Wanted, AutomationElementMode = AutomationElementMode.None };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.NameProperty);
        cache.Add(ValuePattern.ValueProperty);
        var count = 0;
        string url = "", title = "";
        Walk(AutomationElement.FromHandle(h).GetUpdatedCache(cache));
        return (count, url, title);

        void Walk(AutomationElement parent)
        {
            foreach (AutomationElement e in parent.CachedChildren)
            {
                count++;
                if (url.Length == 0 && IsPage(e) && e.GetCachedPropertyValue(ValuePattern.ValueProperty) is string v && v.Contains("://"))
                    (url, title) = (v, e.Cached.Name ?? "");
                Walk(e);
            }
        }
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
        "pageup" or "pgup" => 0x21, "pagedown" or "pgdn" => 0x22, "up" => 0x26, "down" => 0x28, "left" => 0x25, "right" => 0x27,
        "printscreen" => 0x2C, "plus" or "equals" or "=" => 0xBB, "minus" or "-" => 0xBD, "comma" or "," => 0xBC,
        "period" or "dot" or "." => 0xBE, "slash" or "/" => 0xBF,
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
            case "play_pause": Tap(0xB3); return "Play/pause";
            case "next_track": Tap(0xB0); return "Next track";
            case "prev_track": Tap(0xB1); return "Previous track";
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

    /// <summary>Brings a window to the front (restoring it when minimised).</summary>
    public static void BringToFront(IntPtr h)
    {
        if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
        // Windows lets the process that sent the last input take the foreground: send a key that does nothing.
        Native.SendKey(Native.VK_MASK, keyUp: false);
        Native.SendKey(Native.VK_MASK, keyUp: true);
        SetForegroundWindow(h);
    }

    public static string Title(IntPtr h) => WindowTitle(h);

    private static string WindowTitle(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetWindowTextW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string AppName(IntPtr h)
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

    [GeneratedRegex(@"^(?:the |a |my |your |default |web |internet |the default |the web |a web |my web )*(?:browser|web browser|internet)$", RegexOptions.IgnoreCase)]
    private static partial Regex BrowserWord();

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
