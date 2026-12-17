using System.Text.RegularExpressions;

namespace WisprBack.Core;

/// <summary>A voice-control action: open, switch, click, type, key, search, system, read, describe or none.</summary>
public sealed record VoiceIntent(string Action, string Target, string Text);

/// <summary>
/// Voice control's fast path: everyday commands ("open chrome", "copy that", "volume up", "click send") are matched
/// by rules in well under a millisecond and always mean the same thing. Only what these miss goes to the local model,
/// which is slower and, at 2B parameters, less sure.
/// </summary>
public static partial class VoiceRules
{
    private static readonly Dictionary<string, string> Keys = new()
    {
        ["select all"] = "ctrl+a", ["select everything"] = "ctrl+a", ["select all the text"] = "ctrl+a",
        ["copy"] = "ctrl+c", ["copy that"] = "ctrl+c", ["copy this"] = "ctrl+c", ["copy it"] = "ctrl+c",
        ["cut"] = "ctrl+x", ["cut that"] = "ctrl+x", ["cut this"] = "ctrl+x",
        ["paste"] = "ctrl+v", ["paste it"] = "ctrl+v", ["paste that"] = "ctrl+v",
        ["undo"] = "ctrl+z", ["undo that"] = "ctrl+z", ["redo"] = "ctrl+y",
        ["save"] = "ctrl+s", ["save this"] = "ctrl+s", ["save it"] = "ctrl+s", ["save the file"] = "ctrl+s", ["save as"] = "ctrl+shift+s",
        ["find"] = "ctrl+f", ["find on page"] = "ctrl+f", ["find in page"] = "ctrl+f",
        ["new tab"] = "ctrl+t", ["open a new tab"] = "ctrl+t", ["open new tab"] = "ctrl+t",
        ["close tab"] = "ctrl+w", ["close this tab"] = "ctrl+w", ["close the tab"] = "ctrl+w",
        ["reopen tab"] = "ctrl+shift+t", ["reopen the tab"] = "ctrl+shift+t", ["reopen closed tab"] = "ctrl+shift+t",
        ["next tab"] = "ctrl+tab", ["previous tab"] = "ctrl+shift+tab", ["new window"] = "ctrl+n",
        ["refresh"] = "f5", ["reload"] = "f5", ["refresh the page"] = "f5", ["reload the page"] = "f5",
        ["go back"] = "alt+left", ["back"] = "alt+left", ["go forward"] = "alt+right", ["forward"] = "alt+right",
        ["print"] = "ctrl+p", ["bold"] = "ctrl+b", ["italic"] = "ctrl+i", ["underline"] = "ctrl+u",
        ["enter"] = "enter", ["hit enter"] = "enter", ["press enter"] = "enter", ["send it"] = "enter", ["send"] = "enter",
        ["escape"] = "esc", ["press escape"] = "esc", ["hit escape"] = "esc",
        ["scroll down"] = "pagedown", ["page down"] = "pagedown", ["scroll up"] = "pageup", ["page up"] = "pageup",
        ["go to the top"] = "ctrl+home", ["go to the bottom"] = "ctrl+end",
        ["switch window"] = "alt+tab", ["switch windows"] = "alt+tab", ["alt tab"] = "alt+tab",
        ["close window"] = "alt+f4", ["close this window"] = "alt+f4", ["close the window"] = "alt+f4", ["close this app"] = "alt+f4",
        ["take a screenshot"] = "win+shift+s", ["screenshot"] = "win+shift+s", ["snip"] = "win+shift+s",
        ["task view"] = "win+tab", ["open start"] = "win", ["start menu"] = "win",
    };

    private static readonly Dictionary<string, string> SystemActions = new()
    {
        ["volume up"] = "volume_up", ["turn the volume up"] = "volume_up", ["turn up the volume"] = "volume_up",
        ["louder"] = "volume_up", ["increase the volume"] = "volume_up", ["increase volume"] = "volume_up",
        ["volume down"] = "volume_down", ["turn the volume down"] = "volume_down", ["turn down the volume"] = "volume_down",
        ["quieter"] = "volume_down", ["lower the volume"] = "volume_down", ["decrease the volume"] = "volume_down",
        ["mute"] = "mute", ["unmute"] = "mute", ["mute the sound"] = "mute", ["mute sound"] = "mute",
        ["lock"] = "lock", ["lock the pc"] = "lock", ["lock my pc"] = "lock", ["lock the computer"] = "lock",
        ["lock the screen"] = "lock", ["lock my computer"] = "lock", ["lock screen"] = "lock",
        ["minimize"] = "minimize", ["minimise"] = "minimize", ["minimize this"] = "minimize", ["minimise this"] = "minimize",
        ["minimize the window"] = "minimize", ["minimise the window"] = "minimize",
        ["maximize"] = "maximize", ["maximise"] = "maximize", ["maximize this"] = "maximize", ["maximise this"] = "maximize",
        ["maximize the window"] = "maximize", ["maximise the window"] = "maximize", ["full screen"] = "maximize",
        ["show desktop"] = "show_desktop", ["show the desktop"] = "show_desktop", ["go to desktop"] = "show_desktop",
    };

    /// <summary>The action for a command, or null when the rules don't know it (the local model then decides).</summary>
    /// <param name="controls">Names of the controls of the window in front, in order; a click or a box is their 1-based number.</param>
    public static VoiceIntent? Match(string said, IReadOnlyList<string> controls)
    {
        var s = Normalize(said);
        if (s.Length == 0) return null;

        if (Keys.TryGetValue(s, out var keys)) return new("key", "", keys);
        if (SystemActions.TryGetValue(s, out var sys)) return new("system", sys, "");

        if (Describe().Match(s) is { Success: true } d)
            return new("describe", ImageWord().IsMatch(d.Value) ? "clipboard" : "screen", "");
        if (ReadAloud().IsMatch(s)) return new("read", "", "");

        // "press control s", "hit alt f4"
        if (PressChord().Match(s) is { Success: true } pc && Chord(pc.Groups[1].Value) is { } chord) return new("key", "", chord);

        // "type hello in the search box" needs the box: the model reads the screen for that.
        if (TypeText().Match(s) is { Success: true } t && !s.Contains(" box") && !s.Contains(" field"))
            return new("type", "", SpokenText().Match(said) is { Success: true } st ? st.Groups[1].Value.Trim() : t.Groups[1].Value);

        if (Search().Match(s) is { Success: true } q && !s.Contains(" box") && !s.Contains(" field"))
            return new("search", "", q.Groups[1].Value);

        if (OpenApp().Match(s) is { Success: true } o) return new("open", o.Groups[1].Value, "");
        if (SwitchTo().Match(s) is { Success: true } w) return new("switch", w.Groups[1].Value, "");

        if (ClickName().Match(s) is { Success: true } c)
        {
            var want = c.Groups[1].Value;
            var best = 0;
            var bestScore = 0;
            for (var i = 0; i < controls.Count; i++)
            {
                var score = Score(want, controls[i]);
                if (score > bestScore) (best, bestScore) = (i + 1, score);
            }
            if (bestScore >= 70) return new("click", best.ToString(System.Globalization.CultureInfo.InvariantCulture), "");
        }
        return null;
    }

    /// <summary>
    /// Whether a command names a control: they share a word of 3+ letters. The model must not click something the user
    /// never named ("click the purple thing" picks nothing rather than the first box it sees).
    /// </summary>
    public static bool Mentions(string said, string name)
    {
        var words = Normalize(said).Split(' ').Where(w => w.Length >= 3 && w is not ("click" or "the" or "button" or "press" or "tap" or "link")).Select(Norm).ToHashSet();
        return name.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Norm).Any(words.Contains);
    }

    /// <summary>How well a spoken name fits a name on screen or an app name: 100 exact, 80 starts with, 70 contains,
    /// 60 the name is inside what was said, 50 initials ("vs code" for Visual Studio Code); 0 no match.</summary>
    public static int Score(string want, string name)
    {
        var w = Norm(want);
        var n = Norm(name);
        if (w.Length == 0 || n.Length == 0) return 0;
        if (n == w) return 100;
        if (n.StartsWith(w, StringComparison.Ordinal)) return 80;
        if (n.Contains(w, StringComparison.Ordinal)) return 70;
        if (n.Length >= 3 && w.Contains(n, StringComparison.Ordinal)) return 60;
        return InitialsMatch(want, name) ? 50 : 0;
    }

    /// <summary>Each spoken word is either the next word of the name or the initials of the next few ("vs code").</summary>
    private static bool InitialsMatch(string want, string name)
    {
        var n = name.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var j = 0;
        var usedInitials = false;
        foreach (var word in want.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (j < n.Length && Norm(n[j]) == Norm(word)) { j++; continue; }
            var k = 0;
            while (k < word.Length && j + k < n.Length && n[j + k][0] == word[k]) k++;
            if (k < 2 || k != word.Length) return false;
            j += k;
            usedInitials = true;
        }
        return usedInitials;
    }

    private static string Norm(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Lower case, no end punctuation, without "hey", "please", "can you", "for me".</summary>
    public static string Normalize(string said)
    {
        var s = said.ToLowerInvariant().Trim().TrimEnd('.', '!', '?', ',').Replace(",", "");
        s = Filler().Replace(s, "");
        s = TrailingFiller().Replace(s, "");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }


    /// <summary>"control s" → "ctrl+s"; null when a word is not a key.</summary>
    private static string? Chord(string words)
    {
        var parts = new List<string>();
        foreach (var w in words.Replace("+", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var k = w switch { "control" => "ctrl", "windows" => "win", "escape" => "esc", "return" => "enter", "delete" => "del", _ => w };
            if (!KeyName().IsMatch(k)) return null;
            parts.Add(k);
        }
        return parts.Count == 0 ? null : string.Join("+", parts);
    }

    [GeneratedRegex(@"^(?:(?:hey|ok|okay|so|um|uh)\s+)*(?:please\s+)?(?:(?:can|could|would) you\s+)?(?:please\s+)?")]
    private static partial Regex Filler();

    [GeneratedRegex(@"\s+(?:please|for me|now|right now)$")]
    private static partial Regex TrailingFiller();

    [GeneratedRegex(@"\b(?:describe|convert)\b.*\b(?:screen|screenshot|image|picture|clipboard|text)\b|\b(?:screen|screenshot|image) (?:as|to|into) text\b")]
    private static partial Regex Describe();

    [GeneratedRegex(@"\b(?:screenshot|image|picture|clipboard|copied|photo)\b")]
    private static partial Regex ImageWord();

    [GeneratedRegex(@"^read (?:out )?(?:this|the|my|that|it)?\s*(?:screen|window|page|text|it|that|this)?\s*(?:out|aloud|out loud|to me)?$")]
    private static partial Regex ReadAloud();

    [GeneratedRegex(@"^(?:press|hit) ((?:(?:ctrl|control|alt|shift|win|windows)\s*\+?\s*)+[a-z0-9]+|f\d{1,2}|tab|escape|delete|home|end)$")]
    private static partial Regex PressChord();

    [GeneratedRegex(@"^(?:ctrl|alt|shift|win|enter|esc|tab|space|del|home|end|[a-z0-9]|f\d{1,2})$")]
    private static partial Regex KeyName();

    [GeneratedRegex(@"^(?:type|write|dictate) (.+)$")]
    private static partial Regex TypeText();

    [GeneratedRegex(@"\b(?:type|write|dictate)\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SpokenText();

    [GeneratedRegex(@"^(?:search(?: the web| google| online)? for|google|look up|search) (.+)$")]
    private static partial Regex Search();

    [GeneratedRegex(@"^(?:open|launch|start|run) (?:the |up )?(?:app )?(.+?)(?: app| application)?$")]
    private static partial Regex OpenApp();

    [GeneratedRegex(@"^(?:switch to|bring up|go to the|show me) (?:the )?(.+?)(?: app| window)?$")]
    private static partial Regex SwitchTo();

    [GeneratedRegex(@"^(?:click|press|tap|hit|select|choose) (?:on )?(?:the )?(.+?)(?: button| link| tab| option| menu| icon)?$")]
    private static partial Regex ClickName();
}
