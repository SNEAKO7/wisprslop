namespace WisprBack.Tests;

public class VoiceRulesTests
{
    private static readonly string[] Notepad = ["Text editor", "File", "Edit", "View", "Settings", "Add new tab"];

    private static string? Act(string said, params string[] controls)
    {
        var i = VoiceRules.Match(said, controls);
        return i is null ? null : $"{i.Action}|{i.Target}|{i.Text}";
    }

    [Theory]
    [InlineData("Select all the text.", "key||ctrl+a")]
    [InlineData("Copy that.", "key||ctrl+c")]
    [InlineData("Can you paste it please?", "key||ctrl+v")]
    [InlineData("Hit enter.", "key||enter")]
    [InlineData("Save this", "key||ctrl+s")]
    [InlineData("New tab", "key||ctrl+t")]
    [InlineData("Press control shift T", "key||ctrl+shift+t")]
    [InlineData("press alt f4", "key||alt+f4")]
    [InlineData("Take a screenshot", "key||win+shift+s")]
    [InlineData("Turn the volume down.", "system|volume_down|")]
    [InlineData("Lock my PC", "system|lock|")]
    [InlineData("Minimise this", "system|minimize|")]
    [InlineData("Open Chrome.", "open|chrome|")]
    [InlineData("Launch the Spotify app", "open|spotify|")]
    [InlineData("Switch to Slack", "switch|slack|")]
    [InlineData("Search for flights to Goa", "search||flights to goa")]
    [InlineData("Read the screen to me", "read||")]
    [InlineData("Describe the screen for Claude", "describe|screen|")]
    [InlineData("Describe this screenshot", "describe|clipboard|")]
    [InlineData("Convert the copied image to text", "describe|clipboard|")]
    [InlineData("Click settings", "click|5|")]
    [InlineData("Click on the Add new tab button", "click|6|")]
    public void Everyday_commands_need_no_model(string said, string expected) =>
        Assert.Equal(expected, Act(said, Notepad));

    [Fact]
    public void Typing_keeps_the_words_as_spoken() =>
        Assert.Equal("type||Hello Priya, see you at 5.", Act("Type Hello Priya, see you at 5.", Notepad));

    [Theory]
    [InlineData("type hello in the search box")]   // needs the box: the model reads the screen
    [InlineData("click the purple thing")]          // nothing on screen by that name
    [InlineData("what's the weather on mars")]
    public void Unknown_or_screen_dependent_commands_go_to_the_model(string said) =>
        Assert.Null(Act(said, Notepad));

    [Theory]
    [InlineData("click the purple thing", "Text editor", false)]
    [InlineData("press the blue send arrow", "Send", true)]
    [InlineData("open the settings menu", "Settings", true)]
    public void A_model_click_must_name_the_control(string said, string name, bool ok) =>
        Assert.Equal(ok, VoiceRules.Mentions(said, name));

    [Theory]
    [InlineData("Go to youtube.com", "navigate|youtube.com|")]
    [InlineData("open YouTube.com.", "navigate|youtube.com|")]
    [InlineData("visit github dot com", "navigate|github.com|")]
    [InlineData("open github dot com slash anthropics", "navigate|github.com/anthropics|")]
    [InlineData("go to https://github.com/anthropics", "navigate|https://github.com/anthropics|")]
    [InlineData("Navigate to docs.python.org", "navigate|docs.python.org|")]
    [InlineData("open youtube in Comet", "navigate|youtube.com|comet")]
    [InlineData("go to youtube on chrome", "navigate|youtube.com|chrome")]
    [InlineData("open google docs in Microsoft Edge", "navigate|docs.google.com|edge")]
    [InlineData("open the youtube website", "navigate|youtube.com|")]
    [InlineData("go to gmail", "navigate|mail.google.com|")]
    [InlineData("open whatsapp web", "navigate|web.whatsapp.com|")]
    [InlineData("visit claude", "navigate|claude.ai|")]               // "visit" means the site even for an app name
    [InlineData("Open Spotify", "open|spotify|")]
    [InlineData("open notepad", "open|notepad|")]
    [InlineData("open whatsapp", "open|whatsapp|")]                  // a common app too: the app
    [InlineData("open google chrome", "open|google chrome|")]
    [InlineData("open notes.txt", "open|notes.txt|")]                // a file name, not a site
    [InlineData("open file explorer", "open|file explorer|")]
    [InlineData("open the settings app", "open|settings|")]
    public void Sites_navigate_and_apps_open(string said, string expected) =>
        Assert.Equal(expected, Act(said, Notepad));

    [Theory]
    [InlineData("go to settings")]          // no such site: what it was before
    [InlineData("go to claude")]            // the app or the site: the model decides
    [InlineData("open the bbc website")]    // a site, but not one the rules know
    public void Unknown_sites_go_to_the_model(string said) =>
        Assert.Null(Act(said, Notepad));

    [Theory]
    [InlineData("scroll down a bit", "key||pagedown")]
    [InlineData("Scroll to the top.", "key||ctrl+home")]
    [InlineData("scroll to the bottom", "key||ctrl+end")]
    [InlineData("go to tab 3", "key||ctrl+3")]
    [InlineData("switch to the second tab", "key||ctrl+2")]
    [InlineData("tab five", "key||ctrl+5")]
    [InlineData("go to the last tab", "key||ctrl+9")]
    [InlineData("go to the next tab", "key||ctrl+tab")]
    [InlineData("zoom in", "key||ctrl+plus")]
    [InlineData("Zoom out.", "key||ctrl+minus")]
    [InlineData("press control minus", "key||ctrl+minus")]
    [InlineData("reset zoom", "key||ctrl+0")]
    [InlineData("go to the address bar", "key||ctrl+l")]
    [InlineData("press the down arrow", "key||down")]
    [InlineData("press shift tab", "key||shift+tab")]
    [InlineData("press backspace", "key||backspace")]
    [InlineData("press page down", "key||pagedown")]
    [InlineData("press control plus s", "key||ctrl+s")]
    [InlineData("press the escape key", "key||esc")]
    [InlineData("delete that", "key||del")]
    [InlineData("Play.", "system|play_pause|")]
    [InlineData("Pause the music", "system|play_pause|")]
    [InlineData("next song", "system|next_track|")]
    [InlineData("skip this song", "system|next_track|")]
    [InlineData("previous track", "system|prev_track|")]
    [InlineData("turn it up", "system|volume_up|")]
    public void More_everyday_commands_need_no_model(string said, string expected) =>
        Assert.Equal(expected, Act(said, Notepad));

    [Theory]
    [InlineData("press the blue send arrow")]   // not a key, not on screen
    [InlineData("hit the like button")]
    public void Not_keys_go_to_the_model(string said) =>
        Assert.Null(Act(said, Notepad));

    [Theory]
    [InlineData("Open Comet and go to youtube.com", "Open Comet | go to youtube.com")]
    [InlineData("open notepad then type hello world", "open notepad | type hello world")]
    [InlineData("go to github.com, click sign in", "go to github.com | click sign in")]
    [InlineData("open chrome and search for cheap flights and then click the first result",
        "open chrome | search for cheap flights | click the first result")]
    [InlineData("Open Comet. Go to YouTube.com.", "Open Comet. | Go to YouTube.com.")]
    [InlineData("select all and copy", "select all | copy")]
    [InlineData("type salt and pepper", "type salt and pepper")]
    [InlineData("search for rock and roll", "search for rock and roll")]
    [InlineData("type open the door and close it", "type open the door and close it")]   // all of it is the text
    [InlineData("Type hello, then press enter.", "Type hello | press enter.")]           // "then" ends the text
    [InlineData("type hello world and press enter", "type hello world | press enter")]   // so does a closing key
    [InlineData("search for cats and click the first one", "search for cats | click the first one")]   // a query ends at "and click..."
    [InlineData("google weather in Mumbai and open the first result", "google weather in Mumbai | open the first result")]
    [InlineData("look up lofi beats and play the first video", "look up lofi beats | play the first video")]
    [InlineData("search for cats and dogs", "search for cats and dogs")]
    [InlineData("search for click and collect", "search for click and collect")]
    [InlineData("search for rock and play", "search for rock and play")]                  // "play" with nothing after: query
    [InlineData("type cats and click the first one", "type cats and click the first one")] // typed text: only "then" ends it
    [InlineData("click Save and Close", "click Save and Close")]       // "close" alone is no step: a button name
    [InlineData("click Terms and Conditions", "click Terms and Conditions")]
    [InlineData("open chrome", "open chrome")]
    [InlineData("  ", "")]
    public void Compound_commands_split_into_steps(string said, string expected) =>
        Assert.Equal(expected, string.Join(" | ", VoiceRules.Split(said)));

    [Theory]
    [InlineData("", true)]
    [InlineData("Um.", true)]
    [InlineData("Okay, so", true)]
    [InlineData("Thank you.", true)]
    [InlineData("Hmm, yeah.", true)]
    [InlineData("banana", true)]
    [InlineData("Copy.", false)]
    [InlineData("mute", false)]
    [InlineData("Screenshot!", false)]
    [InlineData("undo", false)]
    [InlineData("Save", false)]
    [InlineData("refresh", false)]
    [InlineData("Play", false)]
    [InlineData("um, paste", false)]
    [InlineData("what's the weather on mars", false)]   // words enough for the model to try
    public void Noise_is_not_a_command(string said, bool noise) =>
        Assert.Equal(noise, VoiceRules.IsNoise(said));

    [Theory]
    [InlineData("chrome", "Google Chrome", 70)]
    [InlineData("notepad", "Notepad", 100)]
    [InlineData("vs code", "Visual Studio Code", 50)]
    [InlineData("spotify", "Notepad", 0)]
    public void Names_match_by_score(string want, string name, int score) =>
        Assert.Equal(score, VoiceRules.Score(want, name));
}
