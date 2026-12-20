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

    // "https://www.youtube.com/results?search_query=x" -> "youtube"; "maps.google.com" -> "maps google".
    private static string SiteWords(string target)
    {
        var t = target;
        if (Uri.TryCreate(t.Contains("://") ? t : "https://" + t, UriKind.Absolute, out var u)) t = u.Host + " " + Uri.UnescapeDataString(u.Query);
        return t.Replace('.', ' ').Replace("www", " ").Replace('=', ' ').Replace('&', ' ').Replace('+', ' ');
    }

    private static IEnumerable<string> Words(string s) =>
        VoiceRules.Normalize(s).Replace("'s", "").Split([' ', '.', ',', '/', '-', '?', '!', ':'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(char.IsLetterOrDigit).ToArray())).Where(w => w.Length > 0);
}
