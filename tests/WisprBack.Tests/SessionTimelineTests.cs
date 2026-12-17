namespace WisprBack.Tests;

public class SessionTimelineTests
{
    private static readonly (string Role, string Name)[] Inbox =
    [
        ("button", "New mail"), ("listitem", "Mail from Priya"), ("listitem", "Mail from Sam"),
        ("listitem", "Mail from Bank"), ("button", "Reply"), ("button", "Delete"),
    ];

    private static readonly string[] InboxNames = Inbox.Select(c => c.Name).ToArray();

    // One "Reply" per thread: the same name three times.
    private static readonly (string Role, string Name)[] Threads =
    [
        ("hyperlink", "Thread A"), ("button", "Reply"), ("hyperlink", "Thread B"), ("button", "Reply"),
        ("hyperlink", "Thread C"), ("button", "Reply"),
    ];

    private static readonly string[] ThreadNames = Threads.Select(c => c.Name).ToArray();

    private DateTimeOffset _now = new(2026, 12, 17, 14, 2, 0, TimeSpan.Zero);
    private readonly SessionTimeline _t;

    public SessionTimelineTests() => _t = new SessionTimeline(() => _now);

    private static string? Show(VoiceIntent? i) => i is null ? null : $"{i.Action}|{i.Target}|{i.Text}";

    /// <summary>A step that ran in <paramref name="app"/> and left the user in <paramref name="after"/> (default: the same app).</summary>
    private void Did(string said, string action, string target = "", string text = "", string app = "notepad", string after = "",
        string title = "", string titleAfter = "", (string, string)[]? controls = null)
    {
        after = after.Length > 0 ? after : app;
        _t.Add(said, new VoiceIntent(action, target, text), title.Length > 0 ? title : app + " window", app, controls ?? [], "ok",
            titleAfter.Length > 0 ? titleAfter : after + " window", after);
    }

    private void Clicked(int number, string app, (string Role, string Name)[] screen) =>
        _t.Add($"click {number}", new VoiceIntent("click", number.ToString(System.Globalization.CultureInfo.InvariantCulture), ""),
            app + " window", app, screen, "ok", app + " window", app);

    private string? Say(string said, string app = "notepad", params string[] controls) => Show(_t.Resolve(said, controls, app));

    // ----- the log -----

    [Fact]
    public void Records_what_happened()
    {
        _t.Add("click mail from sam", new VoiceIntent("click", "3", ""), "Inbox - Outlook", "outlook", Inbox,
            "Clicked “Mail from Sam”", "Mail from Sam - Outlook", "outlook");
        var s = Assert.Single(_t.Steps);
        Assert.Equal(_now, s.At);
        Assert.Equal("click mail from sam", s.Said);
        Assert.Equal(new VoiceIntent("click", "3", ""), s.Act);
        Assert.Equal(("Inbox - Outlook", "outlook"), (s.Title, s.App));
        Assert.Equal(("Mail from Sam - Outlook", "outlook"), (s.TitleAfter, s.AppAfter));
        Assert.Equal("Mail from Sam", s.Control);
        Assert.Equal("Clicked “Mail from Sam”", s.Result);
    }

    [Fact]
    public void Keeps_the_last_20_steps()
    {
        for (var i = 0; i < 25; i++) Did($"step {i}", "key", text: "pagedown");
        var steps = _t.Steps;
        Assert.Equal(20, steps.Count);
        Assert.Equal("step 5", steps[0].Said);
        Assert.Equal("step 24", steps[^1].Said);
    }

    [Fact]
    public void Steps_older_than_5_minutes_drop()
    {
        Did("open chrome", "open", "chrome", app: "notepad", after: "chrome");
        _now = _now.AddMinutes(3);
        Did("volume up", "system", "volume_up", app: "chrome");
        _now = _now.AddMinutes(2).AddSeconds(1);
        Assert.Equal(["volume up"], _t.Steps.Select(s => s.Said));

        _now = _now.AddMinutes(4);
        Assert.Empty(_t.Steps);
        Assert.Equal("", _t.Recent());
        Assert.Null(Say("again", "chrome"));
    }

    [Fact]
    public void Nothing_that_did_not_run_is_kept()
    {
        Did("what's the weather", "none", text: "no idea");
        Did("", "");
        Assert.Empty(_t.Steps);
    }

    [Fact]
    public void Safe_to_use_from_many_threads()
    {
        var t = new SessionTimeline();
        Parallel.For(0, 2000, i =>
        {
            t.Add($"step {i}", new VoiceIntent("click", "2", ""), "Inbox", "outlook", Inbox, "ok", "Inbox", "outlook");
            _ = t.Recent();
            _ = t.Resolve(i % 2 == 0 ? "again" : "the next one", InboxNames, "outlook");
            _ = t.Steps;
        });
        Assert.Equal(20, t.Steps.Count);
        Assert.Equal("click|2|", Show(t.Resolve("again", InboxNames, "outlook")));
    }

    // ----- again -----

    [Theory]
    [InlineData("again")]
    [InlineData("Do that again.")]
    [InlineData("do it again please")]
    [InlineData("Can you do that again?")]
    [InlineData("Repeat that")]
    [InlineData("one more time")]
    [InlineData("once more")]
    [InlineData("and again")]
    [InlineData("try again")]
    [InlineData("do the same thing")]
    public void Again_repeats_the_last_step(string said)
    {
        Did("open notepad", "open", "notepad", app: "chrome", after: "notepad");
        Did("volume up", "system", "volume_up");
        Assert.Equal("system|volume_up|", Say(said));
    }

    [Fact]
    public void Again_finds_the_control_by_name_not_number()
    {
        Clicked(3, "outlook", Inbox); // Mail from Sam
        // A new mail came in at the top: Sam's is number 4 now.
        Assert.Equal("click|4|", Say("do that again", "outlook",
            "New mail", "Mail from Ana", "Mail from Priya", "Mail from Sam", "Mail from Bank", "Reply", "Delete"));
    }

    [Fact]
    public void Again_says_so_when_the_control_is_gone()
    {
        Clicked(3, "outlook", Inbox);
        Assert.Equal("none||“Mail from Sam” isn't on the screen now", Say("again", "outlook", "New mail", "Reply"));
    }

    [Fact]
    public void Again_wont_click_in_another_app()
    {
        Clicked(3, "outlook", Inbox);
        Assert.Equal("none||“Mail from Sam” was in outlook", Say("again", "chrome", InboxNames));
    }

    [Fact]
    public void Again_wont_click_a_control_it_never_knew()
    {
        Clicked(9, "outlook", Inbox); // only 6 controls: the number was wrong
        Assert.Equal("none||I don't know which control that was", Say("again", "outlook", InboxNames));
    }

    [Fact]
    public void Again_retypes_the_same_text()
    {
        Did("type hello priya", "type", text: "Hello Priya");
        Assert.Equal("type||Hello Priya", Say("again"));
    }

    [Fact]
    public void A_repeated_name_is_found_by_its_place_among_the_same_names()
    {
        Clicked(4, "chrome", Threads); // the second "Reply"
        Assert.Equal("click|4|", Say("again", "chrome", ThreadNames));
        // Only two "Reply" buttons now: which one was it? Don't guess.
        Assert.Equal("none||“Reply” isn't on the screen now", Say("again", "chrome", "Thread A", "Reply", "Thread B", "Reply"));
    }

    // ----- undo -----

    [Theory]
    [InlineData("type", "", "Hello", "key||ctrl+z")]
    [InlineData("key", "", "ctrl+t", "key||ctrl+w")]
    [InlineData("key", "", "ctrl+w", "key||ctrl+shift+t")]
    [InlineData("key", "", "ctrl+v", "key||ctrl+z")]
    [InlineData("key", "", "pagedown", "key||pageup")]
    [InlineData("key", "", "alt+left", "key||alt+right")]
    [InlineData("key", "", "ctrl+z", "key||ctrl+y")]
    [InlineData("key", "", "Ctrl + Plus", "key||ctrl+minus")]
    [InlineData("system", "volume_up", "", "system|volume_down|")]
    [InlineData("system", "volume_down", "", "system|volume_up|")]
    [InlineData("system", "mute", "", "system|mute|")]
    [InlineData("system", "play_pause", "", "system|play_pause|")]
    [InlineData("system", "show_desktop", "", "key||win+d")]
    [InlineData("navigate", "youtube.com", "", "key||alt+left")]
    [InlineData("search", "", "flights to goa", "key||ctrl+w")]
    public void Undo_that_does_the_opposite(string action, string target, string text, string expected)
    {
        Did("something", action, target, text, app: "chrome");
        Assert.Equal(expected, Say("undo that", "chrome"));
    }

    [Theory]
    [InlineData("click", "2", "", "none||no undo for clicking “Mail from Priya”")]
    [InlineData("open", "spotify", "", "none||no undo for opening spotify")]
    [InlineData("key", "", "enter", "none||no undo for enter")]
    [InlineData("key", "", "ctrl+c", "none||no undo for ctrl+c")]
    [InlineData("system", "lock", "", "none||no undo for lock")]
    [InlineData("read", "", "", "none||nothing to undo")]
    [InlineData("describe", "screen", "", "none||nothing to undo")]
    public void Undo_that_says_when_it_cant(string action, string target, string text, string expected)
    {
        _t.Add("something", new VoiceIntent(action, target, text), "Inbox", "outlook", Inbox, "ok", "Inbox", "outlook");
        Assert.Equal(expected, Say("undo that", "outlook", InboxNames));
    }

    [Theory]
    [InlineData("undo that")]
    [InlineData("Undo it.")]
    [InlineData("undo the last command")]
    [InlineData("undo what you just did")]
    [InlineData("take that back")]
    [InlineData("now undo that")]
    public void Undo_phrases(string said)
    {
        Did("volume up", "system", "volume_up");
        Assert.Equal("system|volume_down|", Say(said));
    }

    [Fact]
    public void Plain_undo_stays_ctrl_z_from_the_rules()
    {
        Did("volume up", "system", "volume_up");
        Assert.Null(Say("undo"));
        Assert.Null(Say("Undo."));
    }

    [Fact]
    public void Undo_that_only_means_a_step_of_the_last_minute()
    {
        Did("volume up", "system", "volume_up");
        _now = _now.AddSeconds(61);
        Assert.Null(Say("undo that")); // the rules press Ctrl+Z
    }

    [Fact]
    public void Undo_that_with_nothing_done_is_left_to_the_rules() => Assert.Null(Say("undo that"));

    [Fact]
    public void Undo_wont_press_keys_in_another_app()
    {
        Did("type hello", "type", text: "Hello", app: "notepad");
        Assert.Equal("none||that was in notepad", Say("undo that", "chrome"));
    }

    [Fact]
    public void Undo_a_website_needs_its_browser_in_front()
    {
        Did("go to youtube.com", "navigate", "youtube.com", app: "notepad", after: "chrome");
        Assert.Equal("key||alt+left", Say("undo that", "chrome"));
        Assert.Equal("none||that was in chrome", Say("undo that", "notepad"));
    }

    [Fact]
    public void Undo_a_switch_switches_back()
    {
        Did("switch to slack", "switch", "slack", app: "code", after: "slack");
        Assert.Equal("switch|code|", Say("undo that", "slack"));
    }

    [Fact]
    public void Undo_minimise_brings_the_window_back()
    {
        Did("minimise", "system", "minimize", app: "notepad", after: "explorer");
        Assert.Equal("switch|notepad|", Say("undo that", "explorer"));
    }

    [Fact]
    public void Undo_twice_undoes_the_undo()
    {
        Did("new tab", "key", text: "ctrl+t", app: "chrome");
        var undo = _t.Resolve("undo that", [], "chrome")!;
        Assert.Equal("key||ctrl+w", Show(undo));
        _t.Add("undo that", undo, "chrome window", "chrome", [], "ok", "chrome window", "chrome");
        Assert.Equal("key||ctrl+shift+t", Say("undo that", "chrome"));
    }

    // ----- go back / switch back -----

    [Fact]
    public void Go_back_in_a_browser_is_the_page_back_from_the_rules()
    {
        Did("open chrome", "open", "chrome", app: "notepad", after: "chrome");
        Did("go to youtube.com", "navigate", "youtube.com", app: "chrome");
        Assert.Null(Say("go back", "chrome"));
    }

    [Fact]
    public void Go_back_right_after_opening_an_app_returns_to_the_one_before()
    {
        Did("open chrome", "open", "chrome", app: "notepad", after: "chrome");
        Assert.Equal("switch|notepad|", Say("go back", "chrome"));

        Did("open notepad", "open", "notepad", app: "chrome", after: "notepad");
        Assert.Equal("switch|chrome|", Say("Go back.", "notepad"));
    }

    [Fact]
    public void Go_back_inside_one_app_is_left_to_the_rules()
    {
        Did("click documents", "click", "1", app: "explorer", controls: [("listitem", "Documents")]);
        Assert.Null(Say("go back", "explorer")); // Alt+Left: the folder before
    }

    [Fact]
    public void Go_back_long_after_is_left_to_the_rules()
    {
        Did("open notepad", "open", "notepad", app: "chrome", after: "notepad");
        _now = _now.AddMinutes(2);
        Assert.Null(Say("go back", "notepad"));
    }

    [Fact]
    public void Go_back_with_nothing_done_is_left_to_the_rules() => Assert.Null(Say("go back", "chrome"));

    [Theory]
    [InlineData("switch back")]
    [InlineData("Switch back.")]
    [InlineData("go back to the previous app")]
    [InlineData("the previous app")]
    [InlineData("previous window")]
    [InlineData("switch to the last window")]
    [InlineData("take me back")]
    [InlineData("go back to where I was")]
    public void Switch_back_goes_to_the_app_before(string said)
    {
        Did("open chrome", "open", "chrome", app: "notepad", after: "chrome");
        Did("go to youtube.com", "navigate", "youtube.com", app: "chrome");
        Assert.Equal("switch|notepad|", Say(said, "chrome"));
    }

    [Fact]
    public void Switch_back_twice_toggles()
    {
        Did("open chrome", "open", "chrome", app: "notepad", after: "chrome");
        var back = _t.Resolve("switch back", [], "chrome")!;
        Assert.Equal("switch|notepad|", Show(back));
        _t.Add("switch back", back, "chrome window", "chrome", [], "ok", "notepad window", "notepad");
        Assert.Equal("switch|chrome|", Say("switch back", "notepad"));
    }

    [Fact]
    public void Switch_back_presses_alt_tab_when_the_timeline_cant_tell()
    {
        Assert.Equal("key||alt+tab", Say("switch back", "chrome")); // nothing done yet
        Did("open chrome", "open", "chrome", app: "notepad", after: "chrome");
        Assert.Equal("key||alt+tab", Say("switch back", "winword")); // the user moved on by hand
        Did("click", "click", "1", app: "chrome", controls: [("button", "Home")]);
        Assert.Equal("switch|notepad|", Say("switch back", "chrome"));
    }

    [Fact]
    public void Switch_back_to_a_store_app_uses_its_window_title()
    {
        _t.Add("open notepad", new VoiceIntent("open", "notepad", ""), "Calculator", "ApplicationFrameHost", [], "ok",
            "Untitled - Notepad", "notepad");
        Assert.Equal("switch|Calculator|", Say("switch back", "notepad"));
    }

    [Fact]
    public void Go_back_to_an_app_used_this_session()
    {
        Did("open slack", "open", "slack", app: "outlook", after: "slack", titleAfter: "general - Slack");
        Did("open chrome", "open", "chrome", app: "slack", after: "chrome");
        Assert.Equal("switch|outlook|", Say("go back to outlook", "chrome"));
        Assert.Equal("switch|slack|", Say("switch back to the Slack app", "chrome"));
        Assert.Equal("switch|outlook|", Say("take me back to Outlook please", "chrome"));
    }

    [Fact]
    public void Go_back_to_a_site_seen_in_another_window()
    {
        Did("open notepad", "open", "notepad", app: "comet", title: "Funny cats - YouTube - Comet", after: "notepad");
        Assert.Equal("switch|comet|", Say("go back to YouTube", "notepad"));
    }

    [Theory]
    [InlineData("go back to the top")]            // a place on the page ("Laptop deals on top brands" is in the title)
    [InlineData("go back to the previous page")]
    [InlineData("go back to slack")]              // never used this session: the model decides
    [InlineData("go back to notepad")]            // already there
    [InlineData("go back to it")]
    public void Go_back_to_anything_else_is_left_alone(string said)
    {
        Did("open notepad", "open", "notepad", app: "chrome", title: "Laptop deals on top brands - Chrome", after: "notepad");
        Assert.Null(Say(said, "notepad"));
    }

    // ----- the next one / the one before -----

    [Theory]
    [InlineData("the next one")]
    [InlineData("Next one.")]
    [InlineData("do the same for the next one")]
    [InlineData("same for the next one")]
    [InlineData("now the next one")]
    [InlineData("click the next one")]
    [InlineData("the one after that")]
    public void The_next_one_clicks_the_next_item_of_the_same_kind(string said)
    {
        Clicked(2, "outlook", Inbox); // Mail from Priya
        Assert.Equal("click|3|", Say(said, "outlook", InboxNames));
    }

    [Theory]
    [InlineData("the one before")]
    [InlineData("the previous one")]
    [InlineData("do the same for the previous one")]
    [InlineData("the one before that")]
    public void The_one_before_clicks_the_item_before(string said)
    {
        Clicked(3, "outlook", Inbox); // Mail from Sam
        Assert.Equal("click|2|", Say(said, "outlook", InboxNames));
    }

    [Fact]
    public void The_next_one_walks_down_a_list()
    {
        Clicked(2, "outlook", Inbox);
        var next = _t.Resolve("the next one", InboxNames, "outlook")!;
        Assert.Equal("click|3|", Show(next));
        _t.Add("the next one", next, "Inbox", "outlook", Inbox, "ok", "Inbox", "outlook");
        Assert.Equal("click|4|", Say("the next one", "outlook", InboxNames));
        Assert.Equal("click|2|", Say("the one before", "outlook", InboxNames));
    }

    [Fact]
    public void The_next_one_is_found_by_name_on_the_screen_now()
    {
        Clicked(2, "outlook", Inbox);
        Assert.Equal("click|1|", Say("the next one", "outlook", "Mail from Sam", "Mail from Bank"));
        Assert.Equal("none||“Mail from Sam” isn't on the screen now", Say("the next one", "outlook", "Reading pane"));
    }

    [Fact]
    public void The_next_one_after_a_repeated_name_is_that_name_again()
    {
        Clicked(2, "chrome", Threads); // the first "Reply"
        Assert.Equal("click|4|", Say("do the same for the next one", "chrome", ThreadNames));
        Assert.Equal("none||nothing comes before “Reply”", Say("the one before", "chrome", ThreadNames));
    }

    [Fact]
    public void There_is_no_next_one_after_the_last_item()
    {
        Clicked(4, "outlook", Inbox); // Mail from Bank, the last mail
        Assert.Equal("none||nothing comes after “Mail from Bank”", Say("the next one", "outlook", InboxNames));
    }

    [Fact]
    public void The_next_one_looks_past_scrolling()
    {
        Clicked(2, "outlook", Inbox);
        Did("scroll down", "key", text: "pagedown", app: "outlook");
        Assert.Equal("click|3|", Say("the next one", "outlook", InboxNames));
    }

    [Fact]
    public void The_next_one_stays_in_its_app()
    {
        Clicked(2, "outlook", Inbox);
        Assert.Equal("none||“Mail from Sam” was in outlook", Say("the next one", "chrome", InboxNames));
    }

    [Fact]
    public void The_next_one_needs_an_earlier_click()
    {
        Did("volume up", "system", "volume_up");
        Assert.Null(Say("the next one"));
    }

    [Fact]
    public void The_next_box_gets_the_same_text()
    {
        (string, string)[] form = [("edit", "First name"), ("edit", "Last name"), ("button", "Submit")];
        _t.Add("type sam into first name", new VoiceIntent("type", "1", "Sam"), "Form", "chrome", form, "ok", "Form", "chrome");
        Assert.Equal("type|2|Sam", Say("do the same for the next one", "chrome", "First name", "Last name", "Submit"));
    }

    // ----- everything else is left to the rules and the model -----

    [Theory]
    [InlineData("copy")]
    [InlineData("undo")]
    [InlineData("mute")]
    [InlineData("screenshot")]
    [InlineData("paste")]
    [InlineData("go back a page")]
    [InlineData("go forward")]
    [InlineData("next song")]
    [InlineData("next tab")]
    [InlineData("previous tab")]
    [InlineData("switch windows")]
    [InlineData("switch to slack")]
    [InlineData("open chrome")]
    [InlineData("click next")]
    [InlineData("next")]
    [InlineData("repeat")]
    [InlineData("go to the top")]
    [InlineData("scroll down")]
    [InlineData("type do that again")]
    [InlineData("search for the next one")]
    [InlineData("um")]
    [InlineData("")]
    public void Everyday_commands_are_left_to_the_rules(string said)
    {
        Did("open chrome", "open", "chrome", app: "notepad", after: "chrome");
        Clicked(2, "chrome", Inbox);
        Assert.Null(Say(said, "chrome", InboxNames));
    }

    // ----- the model's "Recent:" line -----

    [Fact]
    public void Recent_is_a_short_line_for_the_model()
    {
        _now = new DateTimeOffset(2026, 12, 17, 14, 2, 5, TimeSpan.Zero);
        Did("open comet", "open", "comet", app: "explorer", after: "comet");
        _now = _now.AddSeconds(20);
        Did("go to youtube.com", "navigate", "youtube.com", app: "comet");
        _now = _now.AddSeconds(40);
        Clicked(2, "comet", [("button", "Guide"), ("button", "Sign in")]);
        Assert.Equal("Recent: 14:02 opened comet; 14:02 went to youtube.com; 14:03 clicked \"Sign in\" in comet", _t.Recent());
    }

    [Fact]
    public void Recent_shows_the_last_few_oldest_first()
    {
        for (var i = 1; i <= 8; i++) Did($"type note {i}", "type", text: $"note {i}");
        Assert.Equal("Recent: 14:02 typed \"note 7\" in notepad; 14:02 typed \"note 8\" in notepad", _t.Recent(2));
        Assert.Equal(5, _t.Recent().Split("; ").Length);
    }

    [Fact]
    public void Recent_is_empty_with_nothing_done()
    {
        Assert.Equal("", _t.Recent());
        Did("volume up", "system", "volume_up");
        Assert.Equal("", _t.Recent(0));
    }

    [Fact]
    public void Recent_describes_each_kind_of_step()
    {
        Did("search", "search", text: "flights to goa");
        Did("new tab", "key", text: "ctrl+t");
        Did("mute", "system", "mute");
        Did("switch to slack", "switch", "slack");
        Did("describe this screenshot", "describe", "clipboard");
        Assert.Equal("Recent: 14:02 searched \"flights to goa\"; 14:02 pressed ctrl+t; 14:02 toggled mute; "
                     + "14:02 switched to slack; 14:02 described the copied image", _t.Recent());
    }

    [Fact]
    public void Recent_keeps_names_short_and_on_one_line()
    {
        Clicked(1, "notepad", [("button", "Say \"hi\"\nnow")]);
        Did("type", "type", text: "The quick brown fox jumps over the lazy dog");
        Assert.Equal("Recent: 14:02 clicked \"Say 'hi' now\" in notepad; 14:02 typed \"The quick brown fox jumps ove…\" in notepad",
            _t.Recent());
    }

    [Fact]
    public void Recent_stays_under_about_150_tokens()
    {
        for (var i = 0; i < 20; i++) Did("type", "type", text: new string('x', 200) + i, app: "a-very-long-process-name-for-testing");
        var line = _t.Recent(20);
        Assert.True(line.Length <= 600, line);
        Assert.EndsWith("in a-very-long-process-name-for-testing", line);
    }
}
