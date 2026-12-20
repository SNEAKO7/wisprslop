using System.Text.RegularExpressions;

namespace WisprBack.Core;

/// <summary>
/// Voice control's know-how for whole goals, no model needed: "play a random PewDiePie video" becomes "open YouTube's
/// results for pewdiepie" then "pick a random video there"; "search amazon for earbuds" opens Amazon's own results page.
/// Going straight to a site's search address is faster and far surer than typing into its search box, and it works the
/// same in every browser. A goal these don't know goes to the rules, then the local model, as before.
/// Ideas from OpenSky (github.com/Abhishek764/opensky, MIT) and Freefall (github.com/walidboulanouar/freefall, MIT):
/// fixed fast paths for everyday commands before any model turn.
/// </summary>
public static partial class Recipes
{
    /// <summary>A site that can be searched by address: its spoken names and its search page ({q} = the words).</summary>
    private sealed record SearchSite(string Key, string[] Names, string Template);

    private static readonly SearchSite[] SearchSites =
    [
        new("youtube", ["youtube", "you tube", "yt"], "https://www.youtube.com/results?search_query={q}"),
        new("google", ["google", "the web", "the internet", "online"], "https://www.google.com/search?q={q}"),
        new("images", ["google images", "images"], "https://www.google.com/search?tbm=isch&q={q}"),
        new("maps", ["google maps", "maps", "the map"], "https://www.google.com/maps/search/{q}"),
        new("wikipedia", ["wikipedia", "wiki"], "https://en.wikipedia.org/w/index.php?search={q}"),
        new("amazon", ["amazon", "amazon india"], "https://www.amazon.in/s?k={q}"),
        new("flipkart", ["flipkart"], "https://www.flipkart.com/search?q={q}"),
        new("github", ["github", "git hub"], "https://github.com/search?q={q}"),
        new("reddit", ["reddit"], "https://www.reddit.com/search/?q={q}"),
        new("spotify", ["spotify"], "https://open.spotify.com/search/{q}"),
        new("stackoverflow", ["stack overflow", "stackoverflow"], "https://stackoverflow.com/search?q={q}"),
        new("x", ["twitter", "x"], "https://x.com/search?q={q}"),
        new("linkedin", ["linkedin", "linked in"], "https://www.linkedin.com/search/results/all/?keywords={q}"),
        new("imdb", ["imdb"], "https://www.imdb.com/find/?q={q}"),
        new("netflix", ["netflix"], "https://www.netflix.com/search?q={q}"),
        new("duckduckgo", ["duckduckgo", "duck duck go"], "https://duckduckgo.com/?q={q}"),
        new("bing", ["bing"], "https://www.bing.com/search?q={q}"),
        new("gmail", ["gmail", "my email", "my mail", "my inbox"], "https://mail.google.com/mail/u/0/#search/{q}"),
        new("drive", ["google drive", "drive", "my drive"], "https://drive.google.com/drive/search?q={q}"),
        new("chatgpt", ["chatgpt", "chat gpt"], "https://chatgpt.com/?q={q}"),
        new("claude", ["claude"], "https://claude.ai/new?q={q}"),
        new("perplexity", ["perplexity"], "https://www.perplexity.ai/search?q={q}"),
        new("hackernews", ["hacker news"], "https://hn.algolia.com/?q={q}"),
    ];

    /// <summary>Hosts whose own search a plain "search for X" uses while that site is in front.</summary>
    private static readonly (string Host, string Key)[] SiteHosts =
    [
        ("youtube.com", "youtube"), ("amazon.", "amazon"), ("flipkart.com", "flipkart"), ("github.com", "github"),
        ("reddit.com", "reddit"), ("wikipedia.org", "wikipedia"), ("stackoverflow.com", "stackoverflow"),
        ("open.spotify.com", "spotify"), ("imdb.com", "imdb"), ("netflix.com", "netflix"), ("x.com", "x"),
    ];

    /// <summary>Window titles that give away the site in front ("… - YouTube - Google Chrome").</summary>
    private static readonly (string TitlePart, string Key)[] SiteTitles =
    [
        (" - YouTube", "youtube"), ("YouTube - ", "youtube"), ("Amazon.in", "amazon"), ("Amazon.com", "amazon"),
        ("Flipkart", "flipkart"), ("GitHub", "github"), ("Reddit", "reddit"), ("Wikipedia", "wikipedia"),
        ("Stack Overflow", "stackoverflow"), ("IMDb", "imdb"), ("Netflix", "netflix"),
    ];

    private static readonly Dictionary<string, string> Languages = new()
    {
        ["english"] = "en", ["hindi"] = "hi", ["spanish"] = "es", ["french"] = "fr", ["german"] = "de", ["italian"] = "it",
        ["portuguese"] = "pt", ["japanese"] = "ja", ["korean"] = "ko", ["chinese"] = "zh-CN", ["arabic"] = "ar",
        ["russian"] = "ru", ["tamil"] = "ta", ["telugu"] = "te", ["kannada"] = "kn", ["malayalam"] = "ml",
        ["marathi"] = "mr", ["bengali"] = "bn", ["gujarati"] = "gu", ["punjabi"] = "pa", ["urdu"] = "ur", ["dutch"] = "nl",
        ["turkish"] = "tr", ["indonesian"] = "id", ["thai"] = "th", ["vietnamese"] = "vi",
    };

    /// <summary>
    /// The site in front, from its window title or address ("youtube", "amazon"...), or "" when it is none of the known ones.
    /// </summary>
    public static string SiteOf(string title, string url = "")
    {
        foreach (var (host, key) in SiteHosts)
            if (url.Contains(host, StringComparison.OrdinalIgnoreCase)) return key;
        foreach (var (part, key) in SiteTitles)
            if (title.Contains(part, StringComparison.Ordinal)) return key;
        return "";
    }

    /// <summary>
    /// The actions that reach a goal, or null when no recipe knows it. Each is a navigate (Target = address) or a pick
    /// (Target = which and what, e.g. "random video"; Text = words the item should match, e.g. "pewdiepie").
    /// </summary>
    /// <param name="site">The site in front (<see cref="SiteOf"/>), so "search for cats" on YouTube searches YouTube.</param>
    /// <param name="app">The app in front (its process name), so "play X" in Spotify stays with Spotify's own controls.</param>
    /// <param name="controls">The screen's controls (role, name): a video already listed there is picked from it.</param>
    public static IReadOnlyList<VoiceIntent>? Plan(string said, string site = "", string app = "",
        IReadOnlyList<(string Role, string Name)>? controls = null)
    {
        var s = VoiceRules.Normalize(said);
        if (s.Length == 0) return null;
        return Ask(s) ?? Directions(s) ?? Translate(s) ?? Play(s, site, app, controls ?? []) ?? SearchOn(s, site);
    }

    /// <summary>"ask chatgpt why the sky is blue", "ask claude to explain recursion": opens the chat with the question.</summary>
    private static IReadOnlyList<VoiceIntent>? Ask(string s)
    {
        if (AskBot().Match(s) is not { Success: true } m) return null;
        var q = m.Groups["q"].Value.Trim();
        var key = Find(m.Groups["bot"].Value)!.Key;
        return q.Length == 0 ? null : [Go(key, q)];
    }

    /// <summary>"directions to the airport", "how do I get to Charminar", "navigate to MG Road on maps".</summary>
    private static IReadOnlyList<VoiceIntent>? Directions(string s)
    {
        if (DirectionsTo().Match(s) is not { Success: true } m) return null;
        var to = m.Groups["to"].Value.Trim();
        var from = m.Groups["from"].Success ? m.Groups["from"].Value.Trim() : "";
        if (to.Length == 0) return null;
        var url = "https://www.google.com/maps/dir/?api=1&destination=" + Uri.EscapeDataString(to)
                  + (from.Length > 0 ? "&origin=" + Uri.EscapeDataString(from) : "");
        return [new VoiceIntent("navigate", url, "")];
    }

    /// <summary>"translate good morning to hindi": Google Translate with the text and the language.</summary>
    private static IReadOnlyList<VoiceIntent>? Translate(string s)
    {
        if (TranslateTo().Match(s) is not { Success: true } m) return null;
        if (!Languages.TryGetValue(m.Groups["lang"].Value, out var code)) return null;
        var text = m.Groups["text"].Value.Trim().Trim('"', '\'');
        if (text.Length == 0) return null;
        return [new VoiceIntent("navigate", $"https://translate.google.com/?sl=auto&tl={code}&text={Uri.EscapeDataString(text)}&op=translate", "")];
    }

    /// <summary>
    /// "play a random PewDiePie video", "open PewDiePie's latest video on youtube", "watch the dune trailer",
    /// "put on some lofi music": YouTube's results for the words, then the video to pick.
    /// </summary>
    private static IReadOnlyList<VoiceIntent>? Play(string s, string site, string app, IReadOnlyList<(string Role, string Name)> controls)
    {
        if (PlayVerb().Match(s) is not { Success: true } verb) return null;
        var rest = s[verb.Length..].Trim();
        var on = "";
        if (OnSite().Match(rest) is { Success: true } o && Find(o.Groups["site"].Value) is { } named)
        {
            on = named.Key;
            rest = rest[..o.Index].Trim();
        }
        if (on.Length > 0 && on != "youtube") return null; // "play X on spotify": the app or the model, not YouTube

        var which = "";
        if (Which().Match(rest) is { Success: true } w)
        {
            which = w.Groups[1].Value switch
            {
                "newest" or "most recent" or "latest" => "latest",
                "any" or "random" or "some random" => "random",
                "second" => "2", "third" => "3", "fourth" => "4", "fifth" => "5",
                _ => "first",
            };
            rest = (rest[..w.Index] + " " + rest[(w.Index + w.Length)..]).Trim();
        }
        var kind = "";
        if (Kind().Match(rest) is { Success: true } k)
        {
            kind = k.Groups[1].Value;
            rest = (rest[..k.Index] + " " + rest[(k.Index + k.Length)..]).Trim();
        }
        var q = Clean(rest);
        var videoKind = kind is "video" or "videos" or "vid" or "vids" or "clip" or "clips";
        // "play the first video", "open a random one": from the list on screen.
        if ((q.Length == 0 || q is "one" or "ones") && which.Length > 0 && (videoKind || kind.Length == 0))
            return [new VoiceIntent("pick", which + (videoKind || site == "youtube" ? " video" : " item"), "")];
        // "play the next video", "play this song": media keys and the rules, not a search.
        if (q.Length == 0 || NotAQuery().IsMatch(q)) return null;

        var verbWord = verb.Groups["v"].Value;
        var plays = verbWord is "play" or "watch" or "listen to" or "put on";
        var videoWord = kind is "video" or "videos" or "vid" or "vids" or "clip" or "clips";
        if (kind.Length > 0 && !videoWord) q += " " + kind; // "the dune trailer", "lofi music": the word helps the search
        // YouTube when it says so, when it names a video (or a song, which YouTube plays for free), or when YouTube is
        // already in front and the verb is play/watch. Not for a bare "play bollywood hits" in Spotify, or "open settings".
        var spotifyInFront = app.Equals("spotify", StringComparison.OrdinalIgnoreCase);
        var youtube = on == "youtube"
                      || !spotifyInFront && (videoWord || kind.Length > 0 && (plays || kind is "trailer" or "trailers" or "tutorial" or "vlog"))
                      || plays && site == "youtube";
        if (!youtube) return null;

        if (which.Length == 0) which = "first";
        // Already listed on screen ("play the karpathy video" on YouTube's home page): pick it there.
        if (which is not "latest" && ListPick.Choose(controls, which + " video", q, strict: true) is not null)
            return [new VoiceIntent("pick", which + " video", q)];
        var url = Url("youtube", q) + (which == "latest" ? "&sp=CAI%253D" : ""); // sp=CAI%3D: newest first
        return [new VoiceIntent("navigate", url, ""), new VoiceIntent("pick", which + " video", q)];
    }

    /// <summary>
    /// "search amazon for wireless earbuds", "look up black holes on wikipedia", "find react hooks on github", and a plain
    /// "search for lofi beats" while YouTube (or another known site) is in front.
    /// </summary>
    private static IReadOnlyList<VoiceIntent>? SearchOn(string s, string site)
    {
        if (SearchSiteFor().Match(s) is { Success: true } a && Find(a.Groups["site"].Value) is { Key: not "google" } first)
            return Words(a.Groups["q"].Value) is { Length: > 0 } q1 ? [Go(first.Key, q1)] : null;
        if (SearchVerb().Match(s) is not { Success: true } m) return null;
        var rest = s[m.Length..].Trim();
        if (OnSite().Match(rest) is { Success: true } o && Find(o.Groups["site"].Value) is { Key: not "google" } named)
            return Words(rest[..o.Index]) is { Length: > 0 } q2 ? [Go(named.Key, q2)] : null;
        // A plain search stays with the site in front, else it is not a recipe (VoiceRules searches Google).
        if (site.Length > 0 && m.Groups["v"].Value.StartsWith("search", StringComparison.Ordinal) && Find(site) is { } here)
            return Words(rest) is { Length: > 0 } q3 ? [Go(here.Key, q3)] : null;
        return null;
    }

    private static VoiceIntent Go(string key, string q) => new("navigate", Url(key, q), "");

    private static string Url(string key, string q)
    {
        var site = SearchSites.First(x => x.Key == key);
        var inPath = !site.Template.Contains("={q}", StringComparison.Ordinal); // a path keeps %20, a query uses +
        var words = Uri.EscapeDataString(q);
        return site.Template.Replace("{q}", inPath ? words : words.Replace("%20", "+"), StringComparison.Ordinal);
    }

    private static SearchSite? Find(string name)
    {
        var n = name.Trim().ToLowerInvariant();
        if (n.StartsWith("the ", StringComparison.Ordinal) && n != "the web" && n != "the internet" && n != "the map") n = n[4..];
        return SearchSites.FirstOrDefault(x => x.Key == n || x.Names.Contains(n));
    }

    private static string Words(string q) => q.Trim().Trim('"', '\'').Trim();

    /// <summary>Words left after the verb, the site and "random/latest/video": "pewdiepie's" → "pewdiepie", "by mkbhd" → "mkbhd".</summary>
    private static string Clean(string rest)
    {
        var q = Regex.Replace(rest, @"(?<=\w)'s\b", "");
        q = Regex.Replace(q, @"^(?:(?:me|us|a|an|some|the|of|from|by|video|videos)\b\s*)+", "");
        q = Regex.Replace(q, @"(?:\s+(?:from|by|of|on|please|for me|channel))+$", "");
        q = Regex.Replace(q, @"\s+(?:from|by)\s+", " ");
        return Regex.Replace(q, @"\s+", " ").Trim();
    }

    private const string SiteNames =
        "youtube|you tube|yt|google images|google maps|google drive|google|the web|the internet|online|images|maps|the map|wikipedia|wiki|"
        + "amazon india|amazon|flipkart|github|git hub|reddit|spotify|stack overflow|stackoverflow|twitter|x|linkedin|linked in|imdb|netflix|"
        + "duckduckgo|duck duck go|bing|gmail|my email|my mail|my inbox|drive|my drive|chatgpt|chat gpt|claude|perplexity|hacker news";

    [GeneratedRegex(@"^ask (?:the )?(?<bot>chatgpt|chat gpt|claude|perplexity)(?: to| about| for)?\s+(?<q>.+)$")]
    private static partial Regex AskBot();

    [GeneratedRegex(@"^(?:(?:get|show me|give me|find)\s+)?(?:the\s+)?(?:directions?|route|the way|way)\s+(?:from\s+(?<from>.+?)\s+)?to\s+(?<to>.+?)(?:\s+(?:on|in|using)\s+(?:google\s+)?maps)?$|^how (?:do|can) i (?:get|go) to\s+(?<to>.+?)(?:\s+from\s+(?<from>.+?))?$|^navigate (?:me )?to\s+(?<to>.+?)\s+(?:on|in|using)\s+(?:google\s+)?maps$")]
    private static partial Regex DirectionsTo();

    [GeneratedRegex(@"^translate\s+(?<text>.+?)\s+(?:in)?to\s+(?<lang>[a-z]+)$")]
    private static partial Regex TranslateTo();

    [GeneratedRegex(@"^(?<v>play|watch|listen to|put on|open|show me|pull up|find|bring up)\s+")]
    private static partial Regex PlayVerb();

    [GeneratedRegex(@"\s+(?:on|in|from|using)\s+(?<site>" + SiteNames + @")$")]
    private static partial Regex OnSite();

    [GeneratedRegex(@"\b(some random|random|any|latest|newest|most recent|first|top|second|third|fourth|fifth)\b")]
    private static partial Regex Which();

    [GeneratedRegex(@"\b(videos?(?! (?:call|chat|meeting))|vids?|clips?|trailers?|songs?|music video|music|tracks?|album|playlist|podcast|episode|tutorial|vlog)\b")]
    private static partial Regex Kind();

    [GeneratedRegex(@"^(?:search|look up|look for|find|search for)\s+(?:on\s+)?(?<site>" + SiteNames + @")\s+for\s+(?<q>.+)$")]
    private static partial Regex SearchSiteFor();

    [GeneratedRegex(@"^(?:(?:the|this|that|it|next|previous|last|same|again|one|more|other|another)\s*)+$")]
    private static partial Regex NotAQuery();

    [GeneratedRegex(@"^(?<v>search for|search|look up|look for|find)\s+")]
    private static partial Regex SearchVerb();
}
