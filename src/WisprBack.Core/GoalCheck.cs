namespace WisprBack.Core;

/// <summary>
/// Whether one action finished what was said, or only started it. "Open Spotify" is done once Spotify opens; "play
/// bollywood hits on Spotify" is not, so voice control looks at the screen again and takes the next step, the way
/// OpenSky's and Freefall's see-act loops do (both MIT), but only when there is something left to do.
/// </summary>
public static class GoalCheck
{
    private static readonly HashSet<string> Glue =
    [
        "open", "opens", "launch", "start", "run", "go", "goto", "to", "the", "a", "an", "app", "application", "apps", "browser",
        "website", "web", "site", "in", "on", "up", "please", "my", "me", "and", "then", "visit", "navigate", "switch", "bring",
        "show", "pull", "page", "homepage", "home", "new", "tab", "window", "with", "using", "of", "for", "it", "this", "that",
        "now", "can", "could", "would", "you", "hey", "ok", "okay", "just", "quickly", "head", "take", "over", "into", "dot", "com",
        "search", "google", "look", "find", "back", "there", "its", "is", "from", "also",
    ];

    /// <summary>True when what was said asks for more than this action does: then the next step is decided on the new screen.</summary>
    public static bool LeavesWork(string said, VoiceIntent act)
    {
        if (act.Action is not ("open" or "switch" or "navigate")) return false;
        var done = Words(act.Target + " " + act.Text + " " + SiteWords(act.Target)).ToHashSet();
        return Words(said).Any(w => !Glue.Contains(w) && !done.Contains(w) && !done.Any(d => d.Length >= 4 && (d.StartsWith(w) || w.StartsWith(d))));
    }

    /// <summary>Goal words that say what to do, not where: they name no control ("Type a message" is not who to message).</summary>
    private static readonly HashSet<string> Verbs =
    [
        "message", "messages", "write", "type", "turn", "play", "say", "tell", "send", "text", "make", "put", "set", "get", "want",
        "see", "check", "add", "create", "let", "know", "about", "that", "what", "will", "late", "please", "some",
    ];

    private static readonly HashSet<string> Clickable = new(StringComparer.OrdinalIgnoreCase)
    {
        "button", "listitem", "treeitem", "hyperlink", "tabitem", "menuitem", "row", "dataitem", "combobox", "togglebutton",
        "radiobutton", "checkbox", "splitbutton", "image",
    };

    private static readonly HashSet<string> TextBoxes = new(StringComparer.OrdinalIgnoreCase) { "edit", "document", "combobox" };

    /// <summary>Where common goals live on screen: Windows Settings pages, and the button that starts a new email.</summary>
    private static readonly (string[] Said, string Adds)[] Hints =
    [
        (["dark mode", "light mode", "dark theme", "light theme", "theme"], "personalization colors mode"),
        (["wallpaper", "background", "desktop picture"], "personalization background"),
        (["bluetooth"], "bluetooth devices"),
        (["wifi", "wi fi", "wi-fi", "internet connection", "network"], "network internet wifi"),
        (["brightness", "night light", "resolution", "screen size"], "system display"),
        (["sound", "speaker", "microphone", "audio output"], "system sound"),
        (["update windows", "windows update", "updates"], "windows update"),
        (["battery", "power mode", "battery saver"], "power battery"),
        (["notifications"], "system notifications"),
        (["email", "mail ", "write to", "send a mail", "new message"], "compose new"),
    ];

    /// <summary>
    /// Keeps a goal step on target. A small model often picks a control next to the right one; when its click (or the box
    /// it types into) shares no word with what is left of the goal while another control does, that one is meant:
    /// "message rahul" clicks "Rahul Verma" before typing, "turn on dark mode" clicks "Personalization" in Settings.
    /// Text typed into something that is not a text box goes to the cursor instead.
    /// </summary>
    /// <param name="done">The steps already done, in words: goal words they cover don't count any more.</param>
    public static VoiceIntent Steer(string goal, IReadOnlyList<string> done, IReadOnlyList<(string Role, string Name)> controls, VoiceIntent chosen)
    {
        if (chosen.Action is not ("click" or "type")) return chosen;
        var picked = int.TryParse(chosen.Target, out var n) && n >= 1 && n <= controls.Count ? n : 0;
        if (chosen.Action == "type" && picked > 0 && !TextBoxes.Contains(controls[picked - 1].Role))
            chosen = chosen with { Target = "" }; // "type into the Send button" means where the cursor is

        // "Typing" a file or item name the screen lists ("app.xaml.cs" in VS Code's file tree) means opening it.
        // Exactly, or as the start of one listed name ("invoice" for invoice_march.pdf).
        if (chosen.Action == "type" && Squash(chosen.Text) is { Length: >= 4 } t)
        {
            var named = Enumerable.Range(0, controls.Count)
                .Where(i => Clickable.Contains(controls[i].Role) && !TextBoxes.Contains(controls[i].Role) && controls[i].Role != "tabitem")
                .Where(i => Squash(controls[i].Name) == t || Squash(controls[i].Name).StartsWith(t, StringComparison.Ordinal)).ToList();
            if (named.Count == 1) return new VoiceIntent("click", (named[0] + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), "");
        }

        var g = " " + VoiceRules.Normalize(goal) + " ";
        var extra = string.Join(" ", Hints.Where(h => h.Said.Any(w => g.Contains(" " + w + " ", StringComparison.Ordinal) || g.Contains(" " + w, StringComparison.Ordinal))).Select(h => h.Adds));
        var covered = Words(string.Join(" ", done)).ToHashSet();
        if (covered.Contains("mail")) covered.Add("gmail"); // "open mail.google.com" opened Gmail
        var typed = chosen.Action == "type" ? Words(chosen.Text).ToHashSet() : [];
        var want = Words(goal + " " + extra)
            .Where(w => w.Length >= 3 && !Glue.Contains(w) && !Verbs.Contains(w) && !covered.Contains(w) && !typed.Contains(w)).Distinct().ToList();
        if (want.Count == 0) return chosen;

        // A whole word counts 2, a word that only starts the same 1 ("calls" for "call").
        int Score(int i) => Words(controls[i].Name).Distinct().Where(c => c.Length >= 3)
            .Sum(c => want.Contains(c) ? 2 : want.Any(w => c.Length >= 4 && w.Length >= 4 && (c.StartsWith(w) || w.StartsWith(c))) ? 1 : 0);
        if (picked > 0 && Score(picked - 1) > 0) return chosen;
        // Typing into a box: only a name to pick first (a person, a chat) can take its place, never another box.
        var boxOnly = chosen.Action == "type";
        var scores = new int[controls.Count];
        for (var i = 0; i < controls.Count; i++)
        {
            // Never the page itself or a browser tab: their titles repeat the goal's words without being a step.
            if (controls[i].Role is "document" or "tabitem") continue;
            if (!Clickable.Contains(controls[i].Role) && (boxOnly || !TextBoxes.Contains(controls[i].Role))) continue;
            if (boxOnly && TextBoxes.Contains(controls[i].Role)) continue;
            scores[i] = Score(i);
        }
        var top = scores.Length == 0 ? 0 : scores.Max();
        if (top == 0) return chosen;
        var tied = Enumerable.Range(0, controls.Count).Where(i => scores[i] == top).ToList();
        // One clear best; or tied ones that are one thing, where one name holds the others ("… by Andrej Karpathy" and
        // its channel link "Andrej Karpathy"): the fuller one. Otherwise there is no clearly better choice: trust the model.
        var best = tied.Count == 1 ? tied[0]
            : tied.FirstOrDefault(i => tied.All(j => j == i || Squash(controls[i].Name).Contains(Squash(controls[j].Name), StringComparison.Ordinal)), -1);
        if (best < 0) return chosen;
        var id = (best + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (chosen.Action == "type" && TextBoxes.Contains(controls[best].Role)) return chosen with { Target = id };
        if (chosen.Action == "type" && chosen.Target.Length == 0 && picked == 0) return chosen; // at the cursor, as asked
        return new VoiceIntent("click", id, "");
    }

    // "https://www.youtube.com/results?search_query=x" -> "youtube"; "maps.google.com" -> "maps google".
    private static string SiteWords(string target)
    {
        var t = target;
        if (Uri.TryCreate(t.Contains("://") ? t : "https://" + t, UriKind.Absolute, out var u)) t = u.Host + " " + Uri.UnescapeDataString(u.Query);
        return t.Replace('.', ' ').Replace("www", " ").Replace('=', ' ').Replace('&', ' ').Replace('+', ' ');
    }

    private static string Squash(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static IEnumerable<string> Words(string s) =>
        VoiceRules.Normalize(s).Replace("'s", "").Split([' ', '.', ',', '/', '-', '?', '!', ':'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(char.IsLetterOrDigit).ToArray())).Where(w => w.Length > 0);
}
