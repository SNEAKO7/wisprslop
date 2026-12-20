namespace WisprBack.Tests;

public class RecipesTests
{
    private static string? Plan(string said, string site = "", string app = "chrome") =>
        Recipes.Plan(said, site, app) is { } steps ? string.Join(" ; ", steps.Select(s => $"{s.Action}|{s.Target}|{s.Text}")) : null;

    [Theory]
    [InlineData("open PewDiePie's random video",
        "navigate|https://www.youtube.com/results?search_query=pewdiepie| ; pick|random video|pewdiepie")]
    [InlineData("Play a random PewDiePie video.",
        "navigate|https://www.youtube.com/results?search_query=pewdiepie| ; pick|random video|pewdiepie")]
    [InlineData("play the latest MKBHD video",
        "navigate|https://www.youtube.com/results?search_query=mkbhd&sp=CAI%253D| ; pick|latest video|mkbhd")]
    [InlineData("watch the dune trailer",
        "navigate|https://www.youtube.com/results?search_query=dune+trailer| ; pick|first video|dune trailer")]
    [InlineData("play lofi beats on youtube",
        "navigate|https://www.youtube.com/results?search_query=lofi+beats| ; pick|first video|lofi beats")]
    [InlineData("put on some lofi music",
        "navigate|https://www.youtube.com/results?search_query=lofi+music| ; pick|first video|lofi music")]
    [InlineData("open a video by Andrej Karpathy",
        "navigate|https://www.youtube.com/results?search_query=andrej+karpathy| ; pick|first video|andrej karpathy")]
    [InlineData("play the second video of cooking with ranveer",
        "navigate|https://www.youtube.com/results?search_query=cooking+with+ranveer| ; pick|2 video|cooking with ranveer")]
    public void PlaysVideosOnYouTube(string said, string want) => Assert.Equal(want, Plan(said));

    [Fact]
    public void PlayOnYouTubeInFrontUsesYouTube() =>
        Assert.Equal("navigate|https://www.youtube.com/results?search_query=arijit+singh| ; pick|first video|arijit singh",
            Plan("play arijit singh", site: "youtube"));

    [Theory]
    [InlineData("play bollywood hits", "", "Spotify")]    // Spotify's own list: the rules or the model click it
    [InlineData("play bollywood hits", "", "chrome")]     // no site and no video: not a recipe
    [InlineData("play lofi music", "", "Spotify")]
    [InlineData("open settings", "", "explorer")]
    [InlineData("open chrome", "", "explorer")]
    [InlineData("open youtube", "", "chrome")]
    [InlineData("play", "", "chrome")]
    [InlineData("play bollywood hits on spotify", "", "chrome")]
    [InlineData("search for flights to goa", "", "chrome")]   // Google, through VoiceRules
    [InlineData("click the karpathy video", "youtube", "chrome")]
    public void LeavesOtherCommandsAlone(string said, string site, string app) => Assert.Null(Plan(said, site, app));

    [Theory]
    [InlineData("search amazon for wireless earbuds", "navigate|https://www.amazon.in/s?k=wireless+earbuds|")]
    [InlineData("look up black holes on wikipedia", "navigate|https://en.wikipedia.org/w/index.php?search=black+holes|")]
    [InlineData("search github for react hooks", "navigate|https://github.com/search?q=react+hooks|")]
    [InlineData("find dosa near me on google maps", "navigate|https://www.google.com/maps/search/dosa%20near%20me|")]
    [InlineData("search for lofi on spotify", "navigate|https://open.spotify.com/search/lofi|")]
    [InlineData("search reddit for mechanical keyboards", "navigate|https://www.reddit.com/search/?q=mechanical+keyboards|")]
    [InlineData("ask chatgpt why the sky is blue", "navigate|https://chatgpt.com/?q=why+the+sky+is+blue|")]
    [InlineData("ask claude to explain recursion simply", "navigate|https://claude.ai/new?q=explain+recursion+simply|")]
    [InlineData("search my email for invoice", "navigate|https://mail.google.com/mail/u/0/#search/invoice|")]
    public void SearchesSitesDirectly(string said, string want) => Assert.Equal(want, Plan(said));

    [Theory]
    [InlineData("search for lofi beats", "youtube", "navigate|https://www.youtube.com/results?search_query=lofi+beats|")]
    [InlineData("search for boat headphones", "amazon", "navigate|https://www.amazon.in/s?k=boat+headphones|")]
    public void PlainSearchStaysOnTheSiteInFront(string said, string site, string want) => Assert.Equal(want, Plan(said, site));

    [Theory]
    [InlineData("directions to the airport", "navigate|https://www.google.com/maps/dir/?api=1&destination=the%20airport|")]
    [InlineData("how do I get to Charminar", "navigate|https://www.google.com/maps/dir/?api=1&destination=charminar|")]
    [InlineData("get directions from home to office", "navigate|https://www.google.com/maps/dir/?api=1&destination=office&origin=home|")]
    [InlineData("translate good morning to hindi", "navigate|https://translate.google.com/?sl=auto&tl=hi&text=good%20morning&op=translate|")]
    public void MapsAndTranslate(string said, string want) => Assert.Equal(want, Plan(said));

    [Theory]
    [InlineData("Ask Anything - YouTube - Google Chrome", "", "youtube")]
    [InlineData("YouTube - Google Chrome", "", "youtube")]
    [InlineData("boAt Rockerz 450 : Amazon.in - Google Chrome", "", "amazon")]
    [InlineData("New Tab - Google Chrome", "", "")]
    [InlineData("whatever", "https://github.com/anthropics", "github")]
    public void KnowsTheSiteInFront(string title, string url, string want) => Assert.Equal(want, Recipes.SiteOf(title, url));

    private static readonly (string, string)[] Home =
    [
        ("hyperlink", "Home"), ("hyperlink", "Shorts"),
        ("hyperlink", "lofi hip hop radio - beats to relax/study to by Lofi Girl"),
        ("hyperlink", "Let's build GPT: from scratch, in code by Andrej Karpathy"),
    ];

    [Theory]
    [InlineData("play the karpathy video", "pick|first video|karpathy")]           // listed on screen: no search
    [InlineData("play the first video", "pick|first video|")]
    [InlineData("open a random one", "pick|random video|")]
    [InlineData("play a random karpathy video", "pick|random video|karpathy")]
    [InlineData("play the latest karpathy video",                                    // latest: always the sorted search
        "navigate|https://www.youtube.com/results?search_query=karpathy&sp=CAI%253D| ; pick|latest video|karpathy")]
    [InlineData("play the dune trailer", "navigate|https://www.youtube.com/results?search_query=dune+trailer| ; pick|first video|dune trailer")]
    public void PicksFromTheScreenWhenItCan(string said, string want) =>
        Assert.Equal(want, Recipes.Plan(said, "youtube", "chrome", Home) is { } p ? string.Join(" ; ", p.Select(x => $"{x.Action}|{x.Target}|{x.Text}")) : null);

    [Theory]
    [InlineData("play the next video", "youtube")]
    [InlineData("play the previous song", "")]
    [InlineData("play this video again", "youtube")]
    public void LeavesMediaCommandsToTheRules(string said, string site) => Assert.Null(Plan(said, site));

    [Fact]
    public void TheHeroCommandSplitsIntoThreeSteps()
    {
        var steps = VoiceRules.Split("open browser, then open YouTube and open PewDiePie's random video");
        Assert.Equal(["open browser", "open YouTube", "open PewDiePie's random video"], steps);
        Assert.NotNull(Recipes.Plan(steps[2], "youtube", "chrome"));
    }
}

public class ListPickTests
{
    // The YouTube home screen of the voice-control bench.
    private static readonly (string, string)[] YouTubeHome =
    [
        ("document", "YouTube"), ("button", "Guide"), ("hyperlink", "YouTube Home"), ("combobox", "Search"), ("button", "Search"),
        ("hyperlink", "Home"), ("hyperlink", "Shorts"), ("hyperlink", "Subscriptions"), ("hyperlink", "You"), ("hyperlink", "History"),
        ("hyperlink", "lofi hip hop radio - beats to relax/study to by Lofi Girl"),
        ("hyperlink", "Let's build GPT: from scratch, in code by Andrej Karpathy"),
        ("hyperlink", "India vs Australia 3rd ODI Highlights by Sony Sports"),
        ("hyperlink", "Lofi Girl"), ("hyperlink", "Andrej Karpathy"), ("edit", "Address and search bar"),
    ];

    private static readonly (string, string)[] PewDiePieResults =
    [
        ("combobox", "Search"), ("hyperlink", "Filters"), ("hyperlink", "PewDiePie"),
        ("hyperlink", "I bought a Mountain 12:04"), // thumbnail: same video as the next line
        ("hyperlink", "I bought a Mountain by PewDiePie 3.1M views 2 weeks ago 12 minutes, 4 seconds"),
        ("hyperlink", "PewDiePie"),
        ("hyperlink", "Minecraft Part 1 by PewDiePie 40M views 5 years ago 22 minutes"),
        ("hyperlink", "funny moments #shorts by Clips Guy 2M views 1 year ago 58 seconds"),
        ("hyperlink", "PewDiePie reacts to fan art by Fan Channel 100K views 1 month ago 9 minutes"),
        ("hyperlink", "My new setup by PewDiePie 2M views 3 weeks ago 15 minutes"),
        ("hyperlink", "Cooking pasta at home by Some Chef 1M views 2 days ago 8 minutes"),
    ];

    [Fact]
    public void FirstVideoSkipsNavigation() => Assert.Equal(11, ListPick.Choose(YouTubeHome, "first video"));

    [Fact]
    public void NumberedVideo() => Assert.Equal(12, ListPick.Choose(YouTubeHome, "2 video"));

    [Fact]
    public void HintPrefersMatchingVideos() => Assert.Equal(13, ListPick.Choose(YouTubeHome, "first video", "sony sports"));

    [Fact]
    public void RandomPicksOnlyMatchingLongVideosAndEachOnce()
    {
        var seen = new HashSet<int>();
        var rng = new Random(7);
        for (var i = 0; i < 200; i++) seen.Add(ListPick.Choose(PewDiePieResults, "random video", "pewdiepie", rng)!.Value);
        // "I bought a Mountain" (once, by its full title or its thumbnail), "Minecraft", "reacts to fan art", "My new setup";
        // never the Short, the channel link or the pasta video.
        Assert.DoesNotContain(8, seen);
        Assert.DoesNotContain(11, seen);
        Assert.DoesNotContain(3, seen);
        Assert.False(seen.Contains(4) && seen.Contains(5), "the thumbnail and title of one video are one item");
        Assert.True(seen.Count >= 4);
    }

    [Fact]
    public void NothingToPick() => Assert.Null(ListPick.Choose([("button", "OK"), ("edit", "Name")], "first video"));
}

public class GoalCheckTests
{
    [Theory]
    [InlineData("open spotify", "open", "spotify", "", false)]
    [InlineData("open chrome", "open", "Google Chrome", "", false)]
    [InlineData("open youtube in comet", "navigate", "youtube.com", "comet", false)]
    [InlineData("go to github.com", "navigate", "github.com", "", false)]
    [InlineData("open the browser", "open", "browser", "", false)]
    [InlineData("play bollywood hits on spotify", "open", "Spotify", "", true)]
    [InlineData("open gmail and write to priya", "navigate", "mail.google.com", "", true)]
    [InlineData("open notepad and write a shopping list", "open", "Notepad", "", true)]
    [InlineData("click send", "click", "3", "", false)]
    public void KnowsWhenThereIsMoreToDo(string said, string action, string target, string text, bool more) =>
        Assert.Equal(more, GoalCheck.LeavesWork(said, new VoiceIntent(action, target, text)));
}

public class GoalSteerTests
{
    private static string Steer(string goal, string[] done, (string, string)[] controls, string action, string target, string text = "")
    {
        var r = GoalCheck.Steer(goal, done, controls, new VoiceIntent(action, target, text));
        return $"{r.Action}|{r.Target}|{r.Text}";
    }

    private static readonly (string, string)[] Slack =
    [
        ("button", "Home"), ("button", "DMs"), ("button", "Activity"), ("button", "Search Acme"), ("treeitem", "general"), ("treeitem", "random"),
        ("treeitem", "dev-team"), ("treeitem", "Priya Sharma"), ("treeitem", "Rahul Verma"), ("button", "Huddle"), ("edit", "Message #general"),
    ];

    private static readonly (string, string)[] Settings =
    [
        ("button", "Back"), ("edit", "Find a setting"), ("listitem", "Home"), ("listitem", "System"), ("listitem", "Bluetooth & devices"),
        ("listitem", "Network & internet"), ("listitem", "Personalization"), ("listitem", "Apps"), ("button", "Display"),
    ];

    [Fact]
    public void SelectsWhoToMessageBeforeTyping() =>
        Assert.Equal("click|9|", Steer("open slack and message rahul good morning", ["open Slack"], Slack, "type", "11", "good morning"));

    [Fact]
    public void KeepsAChoiceThatFitsTheGoal() =>
        Assert.Equal("type|11|hello team", Steer("open slack and say hello team in general", ["open Slack"], Slack, "type", "11", "hello team"));

    [Fact]
    public void KnowsWhereDarkModeIs() =>
        Assert.Equal("click|7|", Steer("open settings and turn on dark mode", ["open Settings"], Settings, "click", "9"));

    [Fact]
    public void TypesAtTheCursorNotIntoAButton() =>
        Assert.Equal("type||milk, eggs, bread", Steer("write a shopping list in notepad: milk, eggs, bread", ["open Notepad"],
            [("tabitem", "Untitled"), ("button", "Add New Tab"), ("document", "Text editor")], "type", "2", "milk, eggs, bread"));

    [Fact]
    public void LeavesOtherActionsAlone() =>
        Assert.Equal("key||ctrl+s", Steer("save it", [], Slack, "key", "", "ctrl+s"));
}

public class OpenAppWordsTests
{
    [Fact]
    public void AVideoCallIsNotAnApp() => Assert.Null(VoiceRules.Match("start a video call", ["Chats"]));

    [Fact]
    public void ABrowserStillOpens() => Assert.Equal("open", VoiceRules.Match("open a browser", [])?.Action);

    [Fact]
    public void FileNamesTypedAreOpenedFromTheList() =>
        Assert.Equal("click|1|", GoalCheck.Steer("open vs code and open app.xaml.cs", ["open Visual Studio Code"],
            [("treeitem", "App.xaml.cs"), ("edit", "Editor content")], new VoiceIntent("type", "2", "app.xaml.cs")) is var r ? $"{r.Action}|{r.Target}|{r.Text}" : "");
}

public class GoalSteerSafetyTests
{
    private static readonly (string, string)[] Amazon =
    [
        ("document", "boAt Rockerz 450 Bluetooth Headphones : Amazon.in"), ("combobox", "Search Amazon.in"), ("button", "Go"),
        ("hyperlink", "Cart"), ("hyperlink", "Visit the boAt Store"), ("button", "Add to Cart"), ("button", "Buy Now"),
    ];

    [Fact]
    public void NeverClicksThePageItselfOrGuessesOnATie() =>
        Assert.Equal("click|6|", GoalCheck.Steer("open amazon and buy the boat headphones", ["open amazon.in"], Amazon,
            new VoiceIntent("click", "6", "")) is var r ? $"{r.Action}|{r.Target}|{r.Text}" : "");

    [Fact]
    public void StartAVideoCallClicksIt() =>
        Assert.Equal("click|2|", VoiceRules.Match("start a video call", ["Chats", "Video call", "Voice call"]) is { } i ? $"{i.Action}|{i.Target}|{i.Text}" : "");

    [Fact]
    public void TypedNameStartsOneListedFile() =>
        Assert.Equal("click|2|", GoalCheck.Steer("open file explorer and open the invoice", ["open File Explorer"],
            [("edit", "Search Downloads"), ("listitem", "invoice_march.pdf"), ("listitem", "setup.exe")],
            new VoiceIntent("type", "1", "invoice")) is var r ? $"{r.Action}|{r.Target}|{r.Text}" : "");
}
