using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WisprBack.Core;

/// <summary>One voice-control step that ran, as the session timeline keeps it.</summary>
/// <param name="At">When it ran.</param>
/// <param name="Said">What was said for this step.</param>
/// <param name="Act">The action that ran (a click or box is its number on the screen of that moment).</param>
/// <param name="Title">The window title before the step.</param>
/// <param name="App">The app (process name) before the step.</param>
/// <param name="TitleAfter">The window title after the step; "" when not known.</param>
/// <param name="AppAfter">The app after the step; "" when not known.</param>
/// <param name="Control">The name of the control clicked or typed into; "" when none.</param>
/// <param name="Result">The line the pill showed.</param>
public sealed record TimelineStep(DateTimeOffset At, string Said, VoiceIntent Act, string Title, string App,
    string TitleAfter, string AppAfter, string Control, string Result)
{
    /// <summary>The control used, and the one after and before it (same name again, else same role), on that screen.</summary>
    internal ControlRef Used { get; init; }
    internal ControlRef Next { get; init; }
    internal ControlRef Previous { get; init; }
}

/// <summary>A control by name: the Ordinal-th of Count controls with that name on its screen. Name null: none.</summary>
internal readonly record struct ControlRef(string? Name, int Ordinal, int Count);

/// <summary>
/// Voice control's short-term memory of this session: the last 20 steps of the last 5 minutes. It turns "do that
/// again", "undo that", "switch back", "go back to Slack" and "the next one" into an action by rules, and gives the
/// model a short "Recent:" line for everything else. Strings only; safe to call from any thread.
/// </summary>
public sealed partial class SessionTimeline
{
    private const int Capacity = 20;
    private const int MaxRecentChars = 600; // about 150 tokens
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan JustNow = TimeSpan.FromSeconds(60); // "undo that" / "go back" mean the step just done

    private static readonly HashSet<string> BrowserApps = new(
        ["comet", "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "chromium", "zen", "librewolf", "waterfox", "iexplore"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Key presses whose effect another key press takes back.</summary>
    private static readonly Dictionary<string, string> KeyUndo = new()
    {
        ["ctrl+t"] = "ctrl+w", ["ctrl+shift+t"] = "ctrl+w", ["ctrl+w"] = "ctrl+shift+t",
        ["ctrl+tab"] = "ctrl+shift+tab", ["ctrl+shift+tab"] = "ctrl+tab",
        ["alt+left"] = "alt+right", ["alt+right"] = "alt+left",
        ["ctrl+plus"] = "ctrl+minus", ["ctrl+minus"] = "ctrl+plus",
        ["pagedown"] = "pageup", ["pageup"] = "pagedown",
        ["ctrl+z"] = "ctrl+y", ["ctrl+y"] = "ctrl+z",
        ["ctrl+v"] = "ctrl+z", ["ctrl+x"] = "ctrl+z", ["del"] = "ctrl+z", ["backspace"] = "ctrl+z",
        ["ctrl+b"] = "ctrl+z", ["ctrl+i"] = "ctrl+z", ["ctrl+u"] = "ctrl+z",
    };

    private readonly object _gate = new();
    private readonly List<TimelineStep> _steps = new(Capacity + 1);
    private readonly Func<DateTimeOffset> _now;

    /// <param name="now">The clock (tests pass their own); the local time by default.</param>
    public SessionTimeline(Func<DateTimeOffset>? now = null) => _now = now ?? (() => DateTimeOffset.Now);

    /// <summary>The steps still kept, oldest first.</summary>
    public IReadOnlyList<TimelineStep> Steps
    {
        get
        {
            lock (_gate)
            {
                Prune();
                return _steps.ToArray();
            }
        }
    }

    /// <summary>
    /// Records a step after it ran. Steps with action "none" (nothing ran) are not kept.
    /// </summary>
    /// <param name="said">What was said for this step.</param>
    /// <param name="act">The action that ran.</param>
    /// <param name="title">The window title before the step.</param>
    /// <param name="app">The app (process name) before the step.</param>
    /// <param name="controls">The controls of the window before the step, in order, as (role, name): the list a click's
    /// or box's number counts in.</param>
    /// <param name="result">The line the pill showed.</param>
    /// <param name="titleAfter">The window title after the step ("" when not known).</param>
    /// <param name="appAfter">The app after the step ("" when not known; "switch back" then falls back to Alt+Tab).</param>
    public void Add(string said, VoiceIntent act, string title, string app, IReadOnlyList<(string Role, string Name)> controls,
        string result, string titleAfter, string appAfter)
    {
        if (act.Action is "" or "none") return;
        ControlRef used = default, next = default, previous = default;
        if (UsesControl(act) && int.TryParse(act.Target, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            && n >= 1 && n <= controls.Count)
        {
            used = RefAt(controls, n - 1);
            if (Neighbour(controls, n - 1, 1) is var k and >= 0) next = RefAt(controls, k);
            if (Neighbour(controls, n - 1, -1) is var p and >= 0) previous = RefAt(controls, p);
        }
        lock (_gate) // the time is taken under the lock, so the steps stay in time order
        {
            _steps.Add(new TimelineStep(_now(), said, act, title, app, titleAfter, appAfter, used.Name ?? "", result)
            {
                Used = used, Next = next, Previous = previous,
            });
            if (_steps.Count > Capacity) _steps.RemoveAt(0);
            Prune();
        }
    }

    /// <summary>
    /// The action for a command that refers to earlier steps, or null when it doesn't (or nothing earlier fits): then
    /// the rules and the model decide as usual. An action "none" means it was understood but can't be done; its Text
    /// says why. Call before <see cref="VoiceRules.Match"/>.
    /// <list type="bullet">
    /// <item>"again", "do that again", "repeat that": the last step once more; a click or box is found again by name.</item>
    /// <item>"undo that", "take that back": the step's opposite when there is one (typed text → Ctrl+Z, volume up →
    /// down, new tab → Ctrl+W, a website → Alt+Left...), else "none". Only for a step of the last minute; plain "undo"
    /// is left to the rules (Ctrl+Z).</item>
    /// <item>"go back": back to the app the last step just came from (after "open" or "switch", or in any app but a
    /// browser); else null, so the rules press Alt+Left.</item>
    /// <item>"switch back", "the previous app", "take me back": the app before the current one; Alt+Tab when the
    /// timeline can't tell.</item>
    /// <item>"go back to &lt;app&gt;": that app when it was used in this session.</item>
    /// <item>"the next one", "do the same for the next one", "the one before": the last click or typing again, on the
    /// control after (before) the one used: the same name again, else the same role.</item>
    /// </list>
    /// </summary>
    /// <param name="said">What was said (one step of a compound command).</param>
    /// <param name="controlNames">Names of the controls of the window in front now, in order.</param>
    /// <param name="app">The app in front now (process name).</param>
    public VoiceIntent? Resolve(string said, IReadOnlyList<string> controlNames, string app)
    {
        var s = Lead().Replace(VoiceRules.Normalize(said), "");
        if (s.Length == 0) return null;
        TimelineStep[] steps;
        lock (_gate)
        {
            Prune();
            steps = _steps.ToArray();
        }

        var isGoBack = s is "go back" or "back";
        if (!isGoBack && PreviousAppWords().IsMatch(s)) return SwitchBack(steps, app);
        if (steps.Length == 0) return null;
        var last = steps[^1];

        if (AgainWords().IsMatch(s)) return Again(last, controlNames, app);
        if (UndoWords().IsMatch(s)) return _now() - last.At <= JustNow ? UndoOf(last, app) : null;
        if (isGoBack) return GoBack(last, app);
        if (BackToWords().Match(s) is { Success: true } b) return BackTo(steps, b.Groups["x"].Value, app);
        if (NearbyWords().Match(s) is { Success: true } m) return NextTo(steps, m.Groups["next"].Success, controlNames, app);
        return null;
    }

    /// <summary>
    /// The last steps for the model's prompt, oldest first, at most about 150 tokens:
    /// "Recent: 14:02 opened comet; 14:02 went to youtube.com; 14:03 clicked "Sign in" in comet". "" when there are none.
    /// </summary>
    public string Recent(int max = 5)
    {
        TimelineStep[] steps;
        lock (_gate)
        {
            Prune();
            steps = _steps.TakeLast(Math.Max(0, max)).ToArray();
        }
        var parts = new List<string>();
        var length = "Recent: ".Length;
        for (var i = steps.Length - 1; i >= 0; i--)
        {
            var part = steps[i].At.ToString("HH:mm", CultureInfo.InvariantCulture) + " " + Describe(steps[i]);
            length += part.Length + 2;
            if (length > MaxRecentChars && parts.Count > 0) break;
            parts.Add(part);
        }
        if (parts.Count == 0) return "";
        parts.Reverse();
        return "Recent: " + string.Join("; ", parts);
    }

    // ----- resolving -----

    private static VoiceIntent Again(TimelineStep last, IReadOnlyList<string> names, string app)
    {
        if (!UsesControl(last.Act)) return last.Act;
        return last.Used.Name is null ? Cant("I don't know which control that was") : OnScreen(last, last.Used, names, app);
    }

    private static VoiceIntent UndoOf(TimelineStep last, string app)
    {
        var act = last.Act;
        var here = Same(Where(last), app);
        var elsewhere = Cant($"that was in {Where(last)}");
        switch (act.Action)
        {
            case "type":
                return here ? Key("ctrl+z") : elsewhere;
            case "key":
                var keys = act.Text.Replace(" ", "").ToLowerInvariant().Replace("delete", "del");
                if (!KeyUndo.TryGetValue(keys, out var undo)) return Cant($"no undo for {act.Text}");
                return here ? Key(undo) : elsewhere;
            case "navigate":
                return here && BrowserApps.Contains(app) ? Key("alt+left") : elsewhere;
            case "search":
                return here && BrowserApps.Contains(app) ? Key("ctrl+w") : elsewhere;
            case "switch":
                if (!here) return elsewhere;
                return last.App.Length > 0 && !Same(last.App, app) ? Switch(last.App, last.Title) : Cant("no app to switch back to");
            case "system":
                return act.Target switch
                {
                    "volume_up" => new("system", "volume_down", ""),
                    "volume_down" => new("system", "volume_up", ""),
                    "mute" or "play_pause" => act, // toggles
                    "show_desktop" => Key("win+d"),
                    "minimize" when last.App.Length > 0 => Switch(last.App, last.Title),
                    _ => Cant($"no undo for {act.Target.Replace('_', ' ')}"),
                };
            case "click":
                return Cant($"no undo for clicking “{Clip(last.Control)}”");
            case "open":
                return Cant($"no undo for opening {act.Target}");
            case "read" or "describe":
                return Cant("nothing to undo");
            default:
                return Cant("no undo for that");
        }
    }

    /// <summary>Plain "go back": the app the last step just came from, unless it was a page move inside a browser.</summary>
    private VoiceIntent? GoBack(TimelineStep last, string app)
    {
        if (_now() - last.At > JustNow || !Same(last.AppAfter, app) || last.App.Length == 0 || Same(last.App, app)) return null;
        return last.Act.Action is "open" or "switch" || !BrowserApps.Contains(app) ? Switch(last.App, last.Title) : null;
    }

    /// <summary>The app used before the current one, when the timeline knows where the user is; else Alt+Tab.</summary>
    private static VoiceIntent SwitchBack(TimelineStep[] steps, string app)
    {
        if (steps.Length > 0 && Same(steps[^1].AppAfter, app))
            for (var i = steps.Length - 1; i >= 0; i--)
            {
                var st = steps[i];
                if (st.AppAfter.Length > 0 && !Same(st.AppAfter, app)) return Switch(st.AppAfter, st.TitleAfter);
                if (st.App.Length > 0 && !Same(st.App, app)) return Switch(st.App, st.Title);
            }
        return Key("alt+tab");
    }

    /// <summary>"go back to slack": the newest app of this session whose name or window title fits.</summary>
    private static VoiceIntent? BackTo(TimelineStep[] steps, string want, string app)
    {
        if (NotAnApp().IsMatch(want) || Norm(want).Length < 3) return null;
        for (var i = steps.Length - 1; i >= 0; i--)
        {
            var st = steps[i];
            foreach (var (a, title) in new[] { (st.AppAfter, st.TitleAfter), (st.App, st.Title) })
            {
                if (a.Length == 0) continue;
                var fits = (!FrameHost(a) && VoiceRules.Score(want, a) >= 60) || TitleHas(title, want);
                if (fits) return Same(a, app) ? null : Switch(a, title);
            }
        }
        return null;
    }

    /// <summary>"the next one" / "the one before": the newest click or typing again, on the control after or before it.</summary>
    private static VoiceIntent? NextTo(TimelineStep[] steps, bool next, IReadOnlyList<string> names, string app)
    {
        var step = Array.FindLast(steps, st => st.Used.Name is not null);
        if (step is null) return null;
        var want = next ? step.Next : step.Previous;
        if (want.Name is null) return Cant(next ? $"nothing comes after “{Clip(step.Control)}”" : $"nothing comes before “{Clip(step.Control)}”");
        return OnScreen(step, want, names, app);
    }

    /// <summary>The step's action on the control <paramref name="want"/>, found by name on the screen now.</summary>
    private static VoiceIntent OnScreen(TimelineStep step, ControlRef want, IReadOnlyList<string> names, string app)
    {
        if (!Same(step.App, app)) return Cant($"“{Clip(want.Name!)}” was in {step.App}");
        var i = Find(names, want);
        return i < 0
            ? Cant($"“{Clip(want.Name!)}” isn't on the screen now")
            : step.Act with { Target = (i + 1).ToString(CultureInfo.InvariantCulture) };
    }

    /// <summary>
    /// Where a control is now: the Ordinal-th control of that name, when the screen has as many of that name as before
    /// (so "Reply" 2 of 3 is still "Reply" 2 of 3); -1 when it is gone or it can't be told apart.
    /// </summary>
    private static int Find(IReadOnlyList<string> names, ControlRef want)
    {
        var count = 0;
        var at = -1;
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i] != want.Name) continue;
            count++;
            if (count == want.Ordinal) at = i;
        }
        return count == want.Count ? at : -1;
    }

    /// <summary>The control after (step 1) or before (step -1) i: the same name and role again (one "Reply" per
    /// message), else the nearest one of the same role (the next link of a list); -1 when there is none.</summary>
    private static int Neighbour(IReadOnlyList<(string Role, string Name)> c, int i, int step)
    {
        for (var k = i + step; k >= 0 && k < c.Count; k += step)
            if (c[k].Name == c[i].Name && c[k].Role == c[i].Role) return k;
        for (var k = i + step; k >= 0 && k < c.Count; k += step)
            if (c[k].Role == c[i].Role && c[k].Name.Length > 0) return k;
        return -1;
    }

    private static ControlRef RefAt(IReadOnlyList<(string Role, string Name)> c, int i)
    {
        int ordinal = 0, count = 0;
        for (var k = 0; k < c.Count; k++)
        {
            if (c[k].Name != c[i].Name) continue;
            count++;
            if (k <= i) ordinal++;
        }
        return new(c[i].Name, ordinal, count);
    }

    // ----- small helpers -----

    private static bool UsesControl(VoiceIntent a) => a.Action == "click" || a.Action == "type" && a.Target.Length > 0;

    /// <summary>The app the step left the user in.</summary>
    private static string Where(TimelineStep st) => st.AppAfter.Length > 0 ? st.AppAfter : st.App;

    private static bool Same(string a, string b) => a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // Store apps (Calculator, Settings) all run in ApplicationFrameHost: their window title names them.
    private static bool FrameHost(string app) => app.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);

    private static VoiceIntent Switch(string app, string title) => new("switch", FrameHost(app) && title.Length > 0 ? title : app, "");

    private static VoiceIntent Key(string keys) => new("key", "", keys);

    private static VoiceIntent Cant(string why) => new("none", "", why);

    /// <summary>Every word said (but "the", "my") is a word of the title: "youtube" fits "Cats - YouTube - Comet",
    /// "top" doesn't fit "Laptop deals".</summary>
    private static bool TitleHas(string title, string want)
    {
        var words = NonWord().Split(title.ToLowerInvariant()).ToHashSet();
        var said = NonWord().Split(want.ToLowerInvariant()).Where(w => w.Length > 0 && w is not ("the" or "my")).ToList();
        return said.Count > 0 && said.All(words.Contains);
    }

    private static string Norm(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static string Clip(string s, int max = 30)
    {
        s = Regex.Replace(s.Replace('"', '\''), @"\s+", " ").Trim();
        return s.Length > max ? s[..(max - 1)] + "…" : s;
    }

    private static string Describe(TimelineStep st)
    {
        var a = st.Act;
        var inApp = st.App.Length > 0 ? " in " + st.App : "";
        var on = st.Control.Length > 0 ? $"\"{Clip(st.Control)}\"" : "#" + a.Target;
        return a.Action switch
        {
            "open" => "opened " + Clip(a.Target),
            "switch" => "switched to " + Clip(a.Target),
            "navigate" => "went to " + Clip(a.Target, 40) + (a.Text.Length > 0 ? " in " + a.Text : ""),
            "search" => $"searched \"{Clip(a.Text)}\"",
            "click" => $"clicked {on}{inApp}",
            "type" => $"typed \"{Clip(a.Text)}\"" + (a.Target.Length > 0 ? " into " + on : "") + inApp,
            "key" => "pressed " + a.Text,
            "system" => a.Target switch
            {
                "volume_up" => "turned the volume up",
                "volume_down" => "turned the volume down",
                "mute" => "toggled mute",
                "play_pause" => "played/paused media",
                "next_track" => "skipped to the next track",
                "prev_track" => "went to the previous track",
                "lock" => "locked the PC",
                "minimize" => "minimised " + st.App,
                "maximize" => "maximised " + st.App,
                "show_desktop" => "showed the desktop",
                _ => a.Target.Replace('_', ' '),
            },
            "read" => "read the window aloud",
            "describe" => a.Target == "clipboard" ? "described the copied image" : "described the screen",
            _ => Clip($"{a.Action} {a.Target} {a.Text}".Trim(), 40),
        };
    }

    /// <summary>Drops steps older than 5 minutes. Call under the lock.</summary>
    private void Prune()
    {
        var oldest = _now() - MaxAge;
        var n = 0;
        while (n < _steps.Count && _steps[n].At < oldest) n++;
        if (n > 0) _steps.RemoveRange(0, n);
    }

    [GeneratedRegex(@"^(?:(?:and|now|then|also|just|ok|okay|so)\s+)+")]
    private static partial Regex Lead();

    [GeneratedRegex(@"^(?:again|once more|one more time|(?:the )?same again|repeat (?:that|it|this|the last (?:one|thing|command|step|action))|(?:do|try) (?:(?:that|it|this) )?(?:again|once more|one more time)|do the same(?: thing)?(?: again)?)$")]
    private static partial Regex AgainWords();

    [GeneratedRegex(@"^(?:undo (?:that|it|this|the last (?:one|thing|command|step|action)|what you (?:just )?did)|take (?:that|it) back|reverse (?:that|it))$")]
    private static partial Regex UndoWords();

    [GeneratedRegex(@"^(?:(?:switch|go|jump|flip|take me) back(?: to (?:the )?(?:previous|last|other) (?:app|application|window|program)| to where i was)?|(?:(?:switch|go|jump) to |open |show (?:me )?)?(?:the )?(?:previous|last|other) (?:app|application|window|program))$")]
    private static partial Regex PreviousAppWords();

    [GeneratedRegex(@"^(?:switch|go|jump|flip|take me|bring me) back to (?:the )?(?<x>.+?)(?: app| application| window| program)?$")]
    private static partial Regex BackToWords();

    // Places inside a window or page, not apps: "go back to the top", "go back to the previous page".
    [GeneratedRegex(@"^(?:top|bottom|start|beginning|end|home|it|that|this|there|here|before|normal|me)$|\b(?:page|tab|song|track|top|bottom|start|beginning)\b")]
    private static partial Regex NotAnApp();

    [GeneratedRegex(@"^(?:(?:do|click|open|select|press|tap|choose|try) )?(?:(?:the )?same(?: thing)? (?:for|with|on|to) )?(?:the )?(?:(?<next>next one|one after(?: that)?)|previous one|one before(?: that)?)$")]
    private static partial Regex NearbyWords();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonWord();
}
