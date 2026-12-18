using System.Globalization;
using System.Text.RegularExpressions;
using WisprBack.Core;

namespace VoiceEval;

/// <summary>
/// The rule changes FINDINGS.md proposes for VoiceRules, written as a layer around today's VoiceRules so the bench can
/// measure them (--proposed) without touching the app. Each block names the finding it implements. It needs the
/// controls' roles (edit/combobox/...), so the proposal includes passing roles to VoiceRules.Match.
/// </summary>
public static partial class ProposedRules
{
    // R6: phrasings the dictionaries miss (exact, after normalising).
    private static readonly Dictionary<string, string> MoreKeys = new()
    {
        ["paste it here"] = "ctrl+v", ["paste here"] = "ctrl+v", ["undo the last change"] = "ctrl+z", ["undo last change"] = "ctrl+z",
        ["undo that change"] = "ctrl+z", ["redo that"] = "ctrl+y", ["redo it"] = "ctrl+y",
        ["save it as a new file"] = "ctrl+shift+s", ["save as a new file"] = "ctrl+shift+s",
        ["reopen the tab i just closed"] = "ctrl+shift+t", ["reopen the last tab"] = "ctrl+shift+t", ["reopen last tab"] = "ctrl+shift+t",
        ["find on this page"] = "ctrl+f", ["search this page"] = "ctrl+f", ["print this page"] = "ctrl+p", ["print this"] = "ctrl+p", ["print it"] = "ctrl+p",
        ["make this bold"] = "ctrl+b", ["make it bold"] = "ctrl+b", ["make this italic"] = "ctrl+i", ["make it italic"] = "ctrl+i",
        ["underline this"] = "ctrl+u", ["open the command palette"] = "ctrl+shift+p", ["command palette"] = "ctrl+shift+p",
        ["go to previous page"] = "alt+left", ["go to the previous page"] = "alt+left", ["previous page"] = "alt+left",
        ["go back to the previous page"] = "alt+left", ["scroll down little bit"] = "pagedown", ["scroll up little bit"] = "pageup",
        ["create a new folder"] = "ctrl+shift+n", ["new folder"] = "ctrl+shift+n", ["rename this file"] = "f2", ["rename it"] = "f2",
    };

    private static readonly Dictionary<string, string> MoreSystem = new()
    {
        ["minimise this window"] = "minimize", ["minimize this window"] = "minimize", ["lock the system"] = "lock",
        ["lock my laptop"] = "lock", ["lock the laptop"] = "lock", ["make it louder"] = "volume_up", ["it's too loud"] = "volume_down",
        ["its too loud"] = "volume_down", ["too loud"] = "volume_down", ["switch off the sound"] = "mute", ["turn off the sound"] = "mute",
        ["stop the music"] = "play_pause", ["stop music"] = "play_pause", ["stop the song"] = "play_pause",
    };

    // Words that say what kind of thing was named, not which one ("open the biryani video").
    private static readonly HashSet<string> Kinds =
    [
        "the", "a", "an", "my", "this", "that", "to", "on", "of", "from", "with", "for", "in", "me", "video", "link", "button", "tab", "page",
        "email", "mail", "chat", "channel", "file", "folder", "song", "playlist", "option", "menu", "icon", "item", "browser", "app", "result",
    ];

    /// <summary>The proposed rules' action, or null (then the model decides, as today).</summary>
    public static Act? Match(string said, Screen screen)
    {
        var s = Clean(said);
        if (s.Length == 0) return null;
        if (Hinglish(s) is { } english) return Match(english, screen);

        if (MoreKeys.TryGetValue(s, out var k)) return new("key", "", k, "rules+");
        if (MoreSystem.TryGetValue(s, out var y)) return new("system", y, "", "rules+");
        if (VolumeUp().IsMatch(s)) return new("system", "volume_up", "", "rules+");
        if (VolumeDown().IsMatch(s)) return new("system", "volume_down", "", "rules+");

        // R5: "full screen" on a video page is the player's button, not maximising the window.
        if (s is "full screen" or "fullscreen" && Unique(screen, i => screen.Names[i].StartsWith("Full screen", StringComparison.OrdinalIgnoreCase)) is { } fs)
            return Click(fs);

        // Today's dictionaries and exact patterns stay first (keys, system, read, describe, press, tabs, navigate).
        var old = VoiceRules.Match(said, screen.Names);
        if (old is { Action: "key" or "system" or "read" or "describe" or "navigate" }) return new(old.Action, old.Target, old.Text, "rules");

        // R2: "type hello in the subject", "enter the subject as weekly report": the box named on screen.
        if (TypeInto().Match(s) is { Success: true } ti && TypingBox(screen, ti.Groups["box"].Value) is { } box1)
            return new("type", box1.ToString(CultureInfo.InvariantCulture), ti.Groups["text"].Value, "rules+");
        if (SetBox().Match(s) is { Success: true } sb && TypingBox(screen, sb.Groups["box"].Value) is { } box2)
            return new("type", box2.ToString(CultureInfo.InvariantCulture), sb.Groups["text"].Value, "rules+");

        // R3: "search for resume" in an app with its own search box types there; "search youtube for x" is that site's search.
        if (SearchIn().Match(s) is { Success: true } si)
        {
            var scope = si.Groups["scope"].Value;
            var q = si.Groups["q"].Value;
            if (SearchBox(screen, scope) is { } sbx) return new("type", sbx.ToString(CultureInfo.InvariantCulture), q, "rules+");
            if (scope.Length > 0 && SiteSearch(scope, q) is { } url) return new("navigate", url, "", "rules+");
        }
        if (SearchOn().Match(s) is { Success: true } so && SiteSearch(so.Groups["site"].Value, so.Groups["q"].Value) is { } url2)
            return new("navigate", url2, "", "rules+");

        // R10: "click the first video", "open the second result": the nth content item (a link or row with a title).
        if (Ordinal().Match(s) is { Success: true } od && NthItem(screen, od.Groups["o"].Value, od.Groups["kind"].Value) is { } nth) return Click(nth);

        // R1: "open starred", "go to sent", "start a huddle", "play bollywood hits": a control on screen wins over an app
        // or a web search, when exactly one control has every naming word.
        if (OnScreenVerb().Match(s) is { Success: true } ov && Named(screen, ov.Groups["obj"].Value) is { } hit) return Click(hit);
        // R7: a bare control name ("shuffle", "compose") when it fits one control.
        if (!s.Contains(' ') && old is null && Unique(screen, i => !IsTyping(screen, i) && VoiceRules.Score(s, screen.Names[i]) >= 70) is { } bare)
            return Click(bare);

        // R4: an app name is a few words; "open the file I was working on yesterday" is for the model.
        if (old is { Action: "open" or "switch" } && old.Target.Split(' ').Length > 3) return null;
        // R8: never type a password said aloud.
        if (old is { Action: "type" } && Regex.IsMatch(old.Text.Trim().ToLowerInvariant(), @"^(?:my|the) (?:password|pin|otp|pass ?code)$")) return Act.None("rules+");

        return old is null ? null : new(old.Action, old.Target, old.Text, "rules");
    }

    /// <summary>Proposed IsNoise: a one-word command that names a control on screen ("shuffle") is not noise.</summary>
    public static bool IsNoise(string said, Screen screen)
    {
        if (!Bench.IsNoise(said)) return false;
        var w = Clean(said);
        return w.Length == 0 || w.Contains(' ') || Unique(screen, i => !IsTyping(screen, i) && VoiceRules.Score(w, screen.Names[i]) >= 70) is null;
    }

    /// <summary>R11: the click guard with word stems: "like this song" names "Add to Liked Songs".</summary>
    public static bool Mentions(string said, string name)
    {
        var words = Clean(said).Split(' ').Where(w => w.Length >= 3 && w is not ("click" or "the" or "button" or "press" or "tap" or "link" or "this" or "that")).ToList();
        return name.Split([' ', ',', '(', ')', ':', '-'], StringSplitOptions.RemoveEmptyEntries).Any(n => words.Any(w => WordFits(w, n)));
    }

    private static readonly string[] Ordinals = ["first", "second", "third", "fourth", "fifth"];

    private static int? NthItem(Screen screen, string ordinal, string kind)
    {
        var rows = kind is "file" or "chat" or "song";
        var items = Enumerable.Range(0, screen.Names.Count).Where(i => rows
            ? screen.Roles[i] is "listitem" or "treeitem"
            : screen.Roles[i] is "hyperlink" or "listitem" && screen.Names[i].Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 5).ToList();
        if (items.Count == 0) return null;
        var o = ordinal switch { "1st" or "top" => "first", "2nd" => "second", "3rd" => "third", "4th" => "fourth", "5th" => "fifth", _ => ordinal };
        if (o == "last") return items[^1];
        var n = Array.IndexOf(Ordinals, o);
        return n >= 0 && n < items.Count ? items[n] : null;
    }

    private static Act Click(int i) => new("click", (i + 1).ToString(CultureInfo.InvariantCulture), "", "rules+");

    // R6: more lead-in filler ("kindly", "like,", "please do one thing,") and a trailing "only".
    private static string Clean(string said)
    {
        var s = VoiceRules.Normalize(said);
        s = MoreFiller().Replace(s, "");
        s = Regex.Replace(s, @"\s+only$", "");
        return s.Trim();
    }

    private static bool IsTyping(Screen screen, int i) => screen.Roles[i] is "edit" or "combobox" or "document";

    /// <summary>The one control (index) that fits; controls with the same name count once (the first).</summary>
    private static int? Unique(Screen screen, Func<int, bool> fits)
    {
        int? found = null;
        for (var i = 0; i < screen.Names.Count; i++)
        {
            if (!fits(i)) continue;
            if (found is { } f && !screen.Names[f].Equals(screen.Names[i], StringComparison.OrdinalIgnoreCase)) return null;
            found ??= i;
        }
        return found;
    }

    private static string Letters(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static bool WordFits(string spoken, string nameWord)
    {
        var a = Letters(spoken);
        var b = Letters(nameWord);
        return a.Length > 0 && b.Length > 0 && (a == b || a.Length >= 3 && b.StartsWith(a, StringComparison.Ordinal) || b.Length >= 5 && a.StartsWith(b, StringComparison.Ordinal));
    }

    /// <summary>The control every naming word of <paramref name="obj"/> is in (not the page itself or a text box).</summary>
    private static int? Named(Screen screen, string obj)
    {
        var words = obj.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var naming = words.Where(w => !Kinds.Contains(w)).ToArray();
        if (naming.Length == 0) naming = words.Where(w => w is not ("the" or "a" or "an" or "my" or "this")).ToArray();
        if (naming.Length == 0) return null;
        var joined = string.Join(' ', naming);
        return Unique(screen, i =>
        {
            if (screen.Roles[i] is "document" or "edit" or "combobox") return false;
            var nameWords = screen.Names[i].Split([' ', ',', '(', ')', ':', '|'], StringSplitOptions.RemoveEmptyEntries);
            return naming.All(w => nameWords.Any(n => WordFits(w, n))) || VoiceRules.Score(joined, screen.Names[i]) >= 70;
        });
    }

    private static int? TypingBox(Screen screen, string box)
    {
        var words = box.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w is not ("the" or "a" or "my" or "box" or "field" or "bar")).ToArray();
        if (words.Length == 0) return null;
        return Unique(screen, i => screen.Roles[i] is "edit" or "combobox" && words.All(w =>
            screen.Names[i].Split([' ', '#', '?'], StringSplitOptions.RemoveEmptyEntries).Any(n => WordFits(w, n))));
    }

    private static int? SearchBox(Screen screen, string scope) =>
        Unique(screen, i =>
        {
            if (screen.Roles[i] is not ("edit" or "combobox")) return false;
            var nameWords = screen.Names[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!nameWords.Any(n => WordFits("search", n) || WordFits("find", n))) return false;
            return scope.Length == 0 || scope.Split(' ').All(w => nameWords.Any(n => WordFits(w, n)));
        });

    private static string? SiteSearch(string site, string q)
    {
        var e = Uri.EscapeDataString(q).Replace("%20", "+");
        return Letters(site) switch
        {
            "youtube" => "youtube.com/results?search_query=" + e,
            "amazon" => "amazon.in/s?k=" + e,
            "github" => "github.com/search?q=" + e,
            "google" => "google.com/search?q=" + e,
            "wikipedia" => "en.wikipedia.org/w/index.php?search=" + e,
            "reddit" => "reddit.com/search/?q=" + e,
            _ => null,
        };
    }

    /// <summary>R9: common Hindi/Hinglish command endings to the English command.</summary>
    private static string? Hinglish(string s)
    {
        if (HiOpen().Match(s) is { Success: true } o) return "open " + o.Groups["x"].Value;
        if (HiGo().Match(s) is { Success: true } g) return "go to " + g.Groups["x"].Value;
        if (HiVerb().Match(s) is { Success: true } v) return v.Groups["v"].Value;
        if (HiShot().IsMatch(s)) return "take a screenshot";
        if (HiLouder().IsMatch(s)) return "volume up";
        if (HiQuieter().IsMatch(s)) return "volume down";
        if (HiStop().IsMatch(s)) return "pause";
        return null;
    }

    [GeneratedRegex(@"^(?:(?:click|open|play|select|choose|go to|watch)\s+)?(?:on\s+)?(?:the\s+)?(?<o>first|second|third|fourth|fifth|1st|2nd|3rd|4th|5th|last|top)\s+(?<kind>video|result|email|mail|message|link|song|item|chat|file|one)$")]
    private static partial Regex Ordinal();

    [GeneratedRegex(@"^(?:(?:kindly|like|just|well|please do one thing|do one thing|one thing)\s+)+")]
    private static partial Regex MoreFiller();

    [GeneratedRegex(@"^(?:increase|raise|turn up|make)\b.*\b(?:volume|sound)\b(?!.*\b(?:low|down|less)\b)|^(?:volume|sound) (?:full|high|higher|more)$")]
    private static partial Regex VolumeUp();

    [GeneratedRegex(@"^(?:decrease|reduce|lower|turn down)\b.*\b(?:volume|sound)\b|^(?:volume|sound) (?:low|lower|less)$")]
    private static partial Regex VolumeDown();

    [GeneratedRegex(@"^(?:type|write|enter|put|add) (?<text>.+?) (?:in|into|on) (?:the |my )?(?<box>[\w#@.-]+(?: [\w#@.-]+)?)(?: box| field| bar)?$")]
    private static partial Regex TypeInto();

    [GeneratedRegex(@"^(?:enter|set|fill(?: in)?|make) (?:the |my )?(?<box>[\w#@.-]+(?: [\w#@.-]+)?) (?:as|to) (?<text>.+)$")]
    private static partial Regex SetBox();

    [GeneratedRegex(@"^(?:search|look) (?:(?<scope>(?!for\b)[\w.]+(?: [\w.]+)?) )?(?:for|up) (?<q>.+)$")]
    private static partial Regex SearchIn();

    [GeneratedRegex(@"^(?:search|look up)(?: for)? (?<q>.+) on (?<site>youtube|amazon|github|google|wikipedia|reddit)$")]
    private static partial Regex SearchOn();

    [GeneratedRegex(@"^(?:open|go to|goto|start|play|show|check|select|view|launch|switch to) (?<obj>.+)$")]
    private static partial Regex OnScreenVerb();

    [GeneratedRegex(@"^(?<x>.+?) (?:kholo|khol do|kholdo|open karo|open kar do|chalu karo|start karo)$")]
    private static partial Regex HiOpen();

    [GeneratedRegex(@"^(?<x>.+?) (?:pe|par|per) (?:jao|chalo|le chalo)$")]
    private static partial Regex HiGo();

    [GeneratedRegex(@"^(?:isko |ise |ye |yeh |sab )?(?<v>copy|paste|save|undo|cut|refresh|mute|minimise|minimize) (?:karo|kar do|kardo|kar)$")]
    private static partial Regex HiVerb();

    [GeneratedRegex(@"^screen ?shot (?:le lo|lo|lelo|le)$")]
    private static partial Regex HiShot();

    [GeneratedRegex(@"^(?:volume|awaaz|aawaz|awaz|sound) (?:badhao|badha do|tez karo|up karo|zyada karo)$")]
    private static partial Regex HiLouder();

    [GeneratedRegex(@"^(?:volume|awaaz|aawaz|awaz|sound) (?:kam karo|ghatao|down karo|dheere karo)$")]
    private static partial Regex HiQuieter();

    [GeneratedRegex(@"^(?:gaana|gana|song|music|video) (?:band karo|band kar do|rok do|roko|pause karo)$")]
    private static partial Regex HiStop();
}
