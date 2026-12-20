using System.Text.RegularExpressions;

namespace WisprBack.Core;

/// <summary>
/// "The first one", "a random one", "the latest": picks an item from a list on screen (search results, videos) by the
/// controls' roles and names alone, the way screen readers list them. No model: this is exact and instant.
/// </summary>
public static partial class ListPick
{
    /// <summary>Links on every YouTube page that are not videos.</summary>
    private static readonly HashSet<string> NotItems = new(StringComparer.OrdinalIgnoreCase)
    {
        "Home", "Shorts", "Subscriptions", "You", "History", "Library", "Explore", "Trending", "Music", "Gaming", "News",
        "Sports", "Learning", "Settings", "Help", "Send feedback", "YouTube Home", "Skip navigation", "Images", "Maps",
        "Videos", "Next", "Previous", "Sign in", "About", "Press", "Copyright", "Contact us", "Creators", "Advertise",
        "Developers", "Terms", "Privacy", "Policy & Safety", "How YouTube works", "Test new features", "Your videos",
        "Watch later", "Liked videos", "Playlists", "Downloads", "Your channel", "Filters", "Go to Google Home",
    };

    /// <summary>
    /// The 1-based number of the item to pick, or null when the screen has none.
    /// </summary>
    /// <param name="controls">The screen's controls in order (role, name), as UiScreen lists them.</param>
    /// <param name="what">Which and what: "first video", "random video", "latest video", "2 video", "first result".</param>
    /// <param name="hint">Words the item should match ("pewdiepie"); items that match come first when there are any.</param>
    /// <param name="strict">Only items that match the hint: null when none does.</param>
    public static int? Choose(IReadOnlyList<(string Role, string Name)> controls, string what, string hint = "", Random? random = null,
        bool strict = false)
    {
        var parts = what.Trim().ToLowerInvariant().Split(' ', 2);
        var which = parts[0];
        var video = parts.Length > 1 && parts[1].StartsWith("video", StringComparison.Ordinal);

        var items = new List<int>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < controls.Count; i++)
        {
            var (role, name) = controls[i];
            if (!IsItem(role, name, video)) continue;
            if (seen.Add(Key(name))) items.Add(i + 1); // a thumbnail and its title are often two links with one name
        }
        if (items.Count == 0) return null;

        // Prefer real videos to Shorts for a video, and the items naming the hint ("pewdiepie") when any do.
        if (video && items.Where(i => !IsShort(controls[i - 1].Name)).ToList() is { Count: > 0 } longForm) items = longForm;
        var words = HintWords(hint);
        if (words.Count > 0 && items.Where(i => Names(controls[i - 1].Name, words)).ToList() is { Count: > 0 } named) items = named;
        else if (strict) return null;

        if (which == "random")
        {
            // Among the first dozen: further down are usually loosely related ones.
            var pool = items.Take(12).ToList();
            return pool[(random ?? Random.Shared).Next(pool.Count)];
        }
        if (int.TryParse(which, out var n) && n >= 1) return items[Math.Min(n, items.Count) - 1];
        return items[0]; // first, top, latest (the page is already sorted newest first)
    }

    private static bool IsItem(string role, string name, bool video)
    {
        if (!role.Equals("hyperlink", StringComparison.OrdinalIgnoreCase) && !role.Equals("listitem", StringComparison.OrdinalIgnoreCase)
            && !role.Equals("dataitem", StringComparison.OrdinalIgnoreCase))
            return false;
        var n = name.Trim();
        if (n.Length < 12 || NotItems.Contains(n) || n.StartsWith('#') || n.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return false;
        if (Duration().IsMatch(n) && n.Length < 12) return false;
        var words = n.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (!video) return words >= 2;
        // A video's link: a title of several words, often "… by Channel 1.2M views 3 years ago 12 minutes".
        return words >= 3 || VideoDetails().IsMatch(n);
    }

    private static bool IsShort(string name) => name.Contains("#shorts", StringComparison.OrdinalIgnoreCase)
                                                || name.EndsWith(" - play Short", StringComparison.OrdinalIgnoreCase);

    private static bool Names(string name, IReadOnlyCollection<string> words)
    {
        var n = Squash(name);
        return words.All(w => n.Contains(w, StringComparison.Ordinal));
    }

    private static List<string> HintWords(string hint) =>
        hint.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 3 && w is not ("the" or "and" or "video" or "videos" or "music" or "song" or "songs" or "trailer"))
            .Select(Squash).Where(w => w.Length > 0).Take(3).ToList();

    private static string Squash(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static string Key(string name) => Squash(VideoDetails().Replace(name, ""));

    [GeneratedRegex(@"\b\d+(?:[.,]\d+)?[KMB]? views\b|\b\d+ (?:seconds?|minutes?|hours?|days?|weeks?|months?|years?) ago\b|\b\d+ (?:minutes?|seconds?|hours?)(?:, \d+ seconds?)?$", RegexOptions.IgnoreCase)]
    private static partial Regex VideoDetails();

    [GeneratedRegex(@"^\d{1,2}(?::\d{2}){1,2}$")]
    private static partial Regex Duration();
}
