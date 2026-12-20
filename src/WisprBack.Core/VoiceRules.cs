using System.Text.RegularExpressions;

namespace WisprBack.Core;

/// <summary>A voice-control action: open, switch, navigate, click, type, key, search, system, read, describe or none.</summary>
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
        // scrolling: one key press per command ("a bit" is still a page: a key can't scroll less without repeating)
        ["scroll down a bit"] = "pagedown", ["scroll down a little"] = "pagedown", ["scroll down a little bit"] = "pagedown",
        ["scroll down a page"] = "pagedown", ["scroll a bit"] = "pagedown", ["scroll a little"] = "pagedown",
        ["scroll up a bit"] = "pageup", ["scroll up a little"] = "pageup", ["scroll up a little bit"] = "pageup", ["scroll up a page"] = "pageup",
        ["scroll to the top"] = "ctrl+home", ["scroll to top"] = "ctrl+home", ["scroll all the way up"] = "ctrl+home",
        ["scroll up to the top"] = "ctrl+home", ["go to the top of the page"] = "ctrl+home", ["back to the top"] = "ctrl+home", ["go to top"] = "ctrl+home",
        ["scroll to the bottom"] = "ctrl+end", ["scroll to bottom"] = "ctrl+end", ["scroll all the way down"] = "ctrl+end",
        ["scroll down to the bottom"] = "ctrl+end", ["go to the bottom of the page"] = "ctrl+end", ["go to bottom"] = "ctrl+end",
        // tabs and the browser
        ["go to the next tab"] = "ctrl+tab", ["switch to the next tab"] = "ctrl+tab",
        ["go to the previous tab"] = "ctrl+shift+tab", ["switch to the previous tab"] = "ctrl+shift+tab",
        ["close the current tab"] = "ctrl+w", ["close current tab"] = "ctrl+w",
        ["open a new window"] = "ctrl+n", ["open new window"] = "ctrl+n",
        ["refresh this page"] = "f5", ["reload this page"] = "f5", ["refresh page"] = "f5", ["reload page"] = "f5",
        ["go back a page"] = "alt+left", ["go back one page"] = "alt+left",
        ["address bar"] = "ctrl+l", ["go to the address bar"] = "ctrl+l", ["focus the address bar"] = "ctrl+l",
        ["select the address bar"] = "ctrl+l", ["click the address bar"] = "ctrl+l", ["click on the address bar"] = "ctrl+l",
        ["zoom in"] = "ctrl+plus", ["zoom out"] = "ctrl+minus",
        ["reset zoom"] = "ctrl+0", ["reset the zoom"] = "ctrl+0", ["zoom reset"] = "ctrl+0", ["actual size"] = "ctrl+0",
        // editing and windows
        ["delete"] = "del", ["delete that"] = "del", ["delete it"] = "del", ["delete this"] = "del", ["backspace"] = "backspace",
        ["take screenshot"] = "win+shift+s", ["take a screen shot"] = "win+shift+s", ["screen shot"] = "win+shift+s",
        ["close the app"] = "alt+f4", ["close app"] = "alt+f4",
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
        ["turn it up"] = "volume_up", ["raise the volume"] = "volume_up", ["turn it down"] = "volume_down",
        ["mute the volume"] = "mute", ["mute volume"] = "mute", ["unmute the sound"] = "mute",
        // media keys: whatever is playing (Spotify, a YouTube tab...)
        ["play"] = "play_pause", ["pause"] = "play_pause", ["resume"] = "play_pause", ["unpause"] = "play_pause",
        ["play music"] = "play_pause", ["play the music"] = "play_pause", ["pause music"] = "play_pause", ["pause the music"] = "play_pause",
        ["resume music"] = "play_pause", ["resume the music"] = "play_pause", ["pause the song"] = "play_pause",
        ["pause the video"] = "play_pause", ["play the video"] = "play_pause", ["resume the video"] = "play_pause",
        ["next song"] = "next_track", ["next track"] = "next_track", ["skip song"] = "next_track", ["skip this song"] = "next_track",
        ["skip the song"] = "next_track", ["skip track"] = "next_track", ["play the next song"] = "next_track", ["play next song"] = "next_track",
        ["previous song"] = "prev_track", ["previous track"] = "prev_track", ["play the previous song"] = "prev_track",
        ["play previous song"] = "prev_track",
    };

    /// <summary>
    /// Sites said without ".com" ("go to gmail"). App: there is a common Windows app of that name too, so a bare
    /// "open whatsapp" or "go to claude" stays the app; "visit", "the ... website" or "in chrome" still mean the site.
    /// </summary>
    private static readonly Dictionary<string, (string Url, bool App)> Sites = new()
    {
        ["youtube"] = ("youtube.com", false), ["gmail"] = ("mail.google.com", false), ["google"] = ("google.com", false),
        ["github"] = ("github.com", true), ["reddit"] = ("reddit.com", false), ["x"] = ("x.com", false), ["twitter"] = ("x.com", false),
        ["linkedin"] = ("linkedin.com", false), ["amazon"] = ("amazon.com", false), ["netflix"] = ("netflix.com", true),
        ["chatgpt"] = ("chatgpt.com", true), ["chat gpt"] = ("chatgpt.com", true), ["claude"] = ("claude.ai", true),
        ["perplexity"] = ("perplexity.ai", true), ["wikipedia"] = ("wikipedia.org", false), ["facebook"] = ("facebook.com", false),
        ["instagram"] = ("instagram.com", false), ["whatsapp"] = ("web.whatsapp.com", true), ["whatsapp web"] = ("web.whatsapp.com", false),
        ["outlook"] = ("outlook.com", true), ["google drive"] = ("drive.google.com", true), ["google docs"] = ("docs.google.com", false),
        ["google maps"] = ("maps.google.com", false), ["stack overflow"] = ("stackoverflow.com", false), ["stackoverflow"] = ("stackoverflow.com", false),
        ["hacker news"] = ("news.ycombinator.com", false),
    };

    /// <summary>One-word steps a compound command may end with ("select all and copy"); other verbs need words after them.</summary>
    private static readonly HashSet<string> OneWordSteps =
    [
        "copy", "paste", "cut", "undo", "redo", "save", "refresh", "reload", "mute", "unmute", "lock", "minimize", "minimise",
        "maximize", "maximise", "screenshot", "print", "play", "pause", "resume", "delete",
    ];

    /// <summary>Words that alone are not a command (and Whisper's usual output for silence).</summary>
    private static readonly HashSet<string> FillerWords =
    [
        "well", "um", "umm", "uh", "uhh", "er", "erm", "ah", "oh", "okay", "ok", "so", "hmm", "hm", "mm", "mhm", "yeah", "yes", "yep",
        "no", "nope", "hello", "hi", "hey", "right", "like", "alright", "thanks", "thank", "you", "for", "watching", "bye", "huh",
    ];

    private static readonly string[] TabOrdinals = ["first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth"];
    private static readonly string[] TabNumbers = ["one", "two", "three", "four", "five", "six", "seven", "eight"];

    /// <summary>
    /// Splits a compound command into its steps: "open Comet and go to youtube.com" → "open Comet", "go to youtube.com".
    /// A step ends only where the next words start a command (open, go to, click, press, type...) after a comma, a full
    /// stop, "and" or "then". After type/write/search/look up/google everything is the text, except a later
    /// "then &lt;command&gt;" or a closing "and press enter": "type salt and pepper" is one step, "type hi then press tab" two.
    /// Steps keep their casing and punctuation.
    /// </summary>
    public static IReadOnlyList<string> Split(string said)
    {
        var steps = new List<string>();
        var rest = said.Trim();
        while (rest.Length > 0)
        {
            var (end, next) = NextStep(rest);
            var step = StepLead().Replace(rest[..end], "").Trim().TrimEnd(',', ';').Trim();
            if (step.Length > 0) steps.Add(step);
            rest = rest[next..].Trim();
        }
        return steps;
    }

    /// <summary>Where the first step of s ends and the next begins; (s.Length, s.Length) when it is one step.</summary>
    private static (int End, int Next) NextStep(string s)
    {
        var start = TextStart().Match(s);
        var text = start.Success;
        var query = text && !start.Groups["type"].Success;
        foreach (Match b in Boundary().Matches(s))
        {
            if (b.Index == 0) continue;
            var after = s[(b.Index + b.Length)..];
            if (!StartsCommand(after)) continue;
            // In text to type, only "then <command>" or a closing "and press <key>" ends it; a search query also ends
            // at "and click/open/play... <something>" ("search for cats and click the first one").
            if (text && !b.Groups["then"].Success && !(PressStart().IsMatch(after) && Match(after, []) is { Action: "key" })
                && !(query && QueryEnd().IsMatch(after.ToLowerInvariant())))
                continue;
            return (s[b.Index] == '.' ? b.Index + 1 : b.Index, b.Index + b.Length);
        }
        return (s.Length, s.Length);
    }

    private static bool StartsCommand(string s)
    {
        var low = s.ToLowerInvariant();
        if (StepVerb().Match(low) is not { Success: true } m) return false;
        return low[m.Length..].Trim(' ', '.', ',', '!', '?', ';').Length > 0 || OneWordSteps.Contains(m.Groups["v"].Value);
    }

    /// <summary>
    /// True when what was said is not a command: nothing, only filler ("um", "okay", "thank you"), or one word the rules
    /// don't know. Real one-word commands (copy, undo, mute, screenshot...) are not noise.
    /// </summary>
    public static bool IsNoise(string said)
    {
        var words = NonWord().Replace(said.ToLowerInvariant(), " ").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !FillerWords.Contains(w)).ToList();
        return words.Count == 0 || words.Count == 1 && Match(said, []) is null && Match(words[0], []) is null;
    }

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

        // "press control s", "hit alt f4", "press the down arrow"
        if (PressChord().Match(s) is { Success: true } pc && Chord(pc.Groups[1].Value) is { } chord) return new("key", "", chord);

        // "go to tab 3", "switch to the second tab", "last tab"
        if (TabNumber().Match(s) is { Success: true } tn)
        {
            var n = tn.Groups["o"].Success
                ? tn.Groups["o"].Value == "last" ? 9 : Array.IndexOf(TabOrdinals, tn.Groups["o"].Value) + 1
                : int.TryParse(tn.Groups["n"].Value, out var digit) ? digit : Array.IndexOf(TabNumbers, tn.Groups["n"].Value) + 1;
            return new("key", "", "ctrl+" + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (Navigate(s, out var siteMeant) is { } nav) return nav;
        if (siteMeant) return null; // "open the bbc website": a site, but not one the rules know


        // "type hello in the search box" needs the box: the model reads the screen for that.
        if (TypeText().Match(s) is { Success: true } t && !s.Contains(" box") && !s.Contains(" field"))
            return new("type", "", SpokenText().Match(said) is { Success: true } st ? st.Groups[1].Value.Trim() : t.Groups[1].Value);

        if (Search().Match(s) is { Success: true } q && !s.Contains(" box") && !s.Contains(" field"))
            return new("search", "", q.Groups[1].Value);

        // "start a video call", "open a new chat": an action in the app in front, not an app called that.
        if (OpenApp().Match(s) is { Success: true } o)
        {
            var what = o.Groups[1].Value;
            if (!what.StartsWith("a ", StringComparison.Ordinal) && !what.StartsWith("an ", StringComparison.Ordinal)
                || what.EndsWith("browser", StringComparison.Ordinal))
                return new("open", what, "");
            // "start a video call", "start a huddle": the control of that name in the app in front.
            var thing = what[(what.IndexOf(' ') + 1)..];
            var at = 0;
            var top = 0;
            for (var i = 0; i < controls.Count; i++)
                if (Score(thing, controls[i]) is var sc && sc > top) (at, top) = (i + 1, sc);
            if (top >= 70) return new("click", at.ToString(System.Globalization.CultureInfo.InvariantCulture), "");
            return null;
        }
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


    /// <summary>
    /// "go to youtube.com", "open youtube in comet", "visit github dot com": navigate to the site (Target, a domain or URL
    /// as said) in the browser named (Text, "" for the default one). Null when it is not a site; then siteMeant says
    /// whether a site was still meant ("the bbc website", "in chrome") so no other rule should take it.
    /// </summary>
    private static VoiceIntent? Navigate(string s, out bool siteMeant)
    {
        siteMeant = false;
        if (NavigateVerb().Match(s) is not { Success: true } m) return null;
        var site = m.Groups["site"].Value;
        var browser = "";
        if (InBrowser().Match(site) is { Success: true } b)
        {
            browser = b.Groups["b"].Value;
            site = site[..b.Index];
        }
        var web = false;
        if (SitePrefix().Match(site) is { Success: true, Length: > 0 } p) (web, site) = (true, site[p.Length..]);
        if (SiteSuffix().Match(site) is { Success: true } x) (web, site) = (true, site[..x.Index]);
        site = site.StartsWith("the ", StringComparison.Ordinal) ? site[4..] : site;
        // spoken "github dot com slash anthropics" → "github.com/anthropics"
        site = Regex.Replace(site, @"\s+dot\s+", ".");
        site = Regex.Replace(site, @"\s*\bslash\b\s*", "/");
        site = Regex.Replace(site, @"\s*\.\s*(?=[a-z0-9])", ".").Trim();

        if (Url().IsMatch(site)) return new("navigate", site, browser);
        if (Sites.TryGetValue(site, out var known)
            && (!known.App || web || browser.Length > 0 || m.Groups["verb"].Value is not ("open" or "open up" or "go to" or "pull up")))
            return new("navigate", known.Url, browser);
        siteMeant = web || browser.Length > 0;
        return null;
    }

    /// <summary>"control s" → "ctrl+s", "shift tab" → "shift+tab", "down arrow" → "down"; null when a word is not a key,
    /// or for a lone letter or digit ("press a" is more likely a button).</summary>
    private static string? Chord(string words)
    {
        words = Regex.Replace(words, @"\b(?:(up|down|left|right) arrow|arrow (up|down|left|right))\b", "$1$2")
            .Replace("page up", "pageup").Replace("page down", "pagedown").Replace("back space", "backspace")
            .Replace("print screen", "printscreen").Replace("space bar", "space").Replace("spacebar", "space");
        var parts = new List<string>();
        var tokens = words.Replace("+", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i] == "plus" && i > 0 && i < tokens.Length - 1) continue; // "control plus s"
            var k = tokens[i] switch { "control" => "ctrl", "windows" => "win", "escape" => "esc", "return" => "enter", "delete" => "del", _ => tokens[i] };
            if (!KeyName().IsMatch(k)) return null;
            parts.Add(k);
        }
        if (parts.Count == 1 && parts[0].Length == 1) return null;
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

    [GeneratedRegex(@"^(?:press|hit) (?:the )?(.+?)(?: key| keys)?$")]
    private static partial Regex PressChord();

    [GeneratedRegex(@"^(?:ctrl|alt|shift|win|enter|esc|tab|space|del|home|end|backspace|insert|pageup|pagedown|up|down|left|right|printscreen|plus|minus|[a-z0-9]|f(?:[1-9]|1[0-2]))$")]
    private static partial Regex KeyName();

    [GeneratedRegex(@"^(?:(?:go|switch|jump) to |open )?(?:the )?(?:tab (?:number )?(?<n>[1-8]|one|two|three|four|five|six|seven|eight)|(?<o>first|second|third|fourth|fifth|sixth|seventh|eighth|last) tab)$")]
    private static partial Regex TabNumber();

    [GeneratedRegex(@"^(?<verb>go to|open up|open|visit|navigate to|browse to|take me to|head to|pull up) (?<site>.+)$")]
    private static partial Regex NavigateVerb();

    [GeneratedRegex(@"\s+(?:in|on|using|with) (?:the )?(?:google |microsoft |mozilla |perplexity )?(?<b>comet|chrome|edge|firefox|brave)(?: browser)?$")]
    private static partial Regex InBrowser();

    [GeneratedRegex(@"^(?:the )?(?:web ?site|site) ")]
    private static partial Regex SitePrefix();

    [GeneratedRegex(@"(?:'s)?\s+(?:web ?site|site|home ?page)$")]
    private static partial Regex SiteSuffix();

    // A domain with a real top-level domain (not a file name such as notes.txt or setup.exe), optionally a path.
    [GeneratedRegex(@"^(?:https?://)?(?:[a-z0-9-]+\.)+(?:com|org|net|io|ai|dev|app|co|in|uk|us|edu|gov|me|tv|gg|so|xyz|info|de|fr|ca|au|ly|fm|news|tech|cloud|page|site|blog|jp|br|es|nl)(?::\d+)?(?:/\S*)?$")]
    private static partial Regex Url();

    [GeneratedRegex(@"(?:\s*[,;]\s*|\.\s+|\s+(?=(?:and|then|after that)\s))(?:(?:and|also|(?<then>then|after that))\s+)*", RegexOptions.IgnoreCase)]
    private static partial Regex Boundary();

    [GeneratedRegex(@"^(?:please\s+)?(?<v>go to|go back|go forward|navigate to|browse to|take me to|head to|switch to|bring up|pull up|double click|right click|look up|take a screenshot|new tab|new window|open|launch|visit|click|press|tap|hit|type|write|dictate|search|google|select|copy|paste|cut|undo|redo|close|save|read|describe|turn|mute|unmute|lock|minimi[sz]e|maximi[sz]e|refresh|reload|zoom|scroll|play|pause|resume|find|reopen|next|previous|skip|show|send|print|screenshot|volume|delete)\b")]
    private static partial Regex StepVerb();

    [GeneratedRegex(@"^(?:(?:ok|okay|so|um|uh|hey|now|also|please)\s+)*(?:(?:can|could|would) you\s+)?(?:please\s+)?(?:(?<type>type|write|dictate)|search|look up|google)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TextStart();

    // A step after a search query: one of these verbs and at least one more word ("and play" alone stays in the query).
    [GeneratedRegex(@"^(?:please\s+)?(?:click|open|go to|press|hit|tap|select|play|scroll|visit)\s+\S")]
    private static partial Regex QueryEnd();

    [GeneratedRegex(@"^(?:please\s+)?(?:press|hit)\s", RegexOptions.IgnoreCase)]
    private static partial Regex PressStart();

    [GeneratedRegex(@"^(?:(?:and|then|also|after that)\s+)+", RegexOptions.IgnoreCase)]
    private static partial Regex StepLead();

    [GeneratedRegex(@"[^a-z0-9' ]+")]
    private static partial Regex NonWord();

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
