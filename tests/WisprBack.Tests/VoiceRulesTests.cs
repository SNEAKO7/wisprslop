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
    [InlineData("chrome", "Google Chrome", 70)]
    [InlineData("notepad", "Notepad", 100)]
    [InlineData("vs code", "Visual Studio Code", 50)]
    [InlineData("spotify", "Notepad", 0)]
    public void Names_match_by_score(string want, string name, int score) =>
        Assert.Equal(score, VoiceRules.Score(want, name));
}
