public class PromptTextTests
{
    [Fact]
    public void SplitsANumberedListOntoLines() =>
        Assert.Equal("1. Fix the Settings button.\n2. Persist settings to disk.",
            PromptText.NumberedLines("1. Fix the Settings button. 2. Persist settings to disk."));

    [Fact]
    public void LeavesASingleAskAlone() =>
        Assert.Equal("Fix the login page layout on mobile.", PromptText.NumberedLines("  Fix the login page layout on mobile. "));

    [Fact]
    public void OnlySplitsNumbersThatCountUp() =>
        Assert.Equal("1. Upgrade to version 3. then rerun.\n2. Report the result.",
            PromptText.NumberedLines("1. Upgrade to version 3. then rerun. 2. Report the result."));

    private static readonly (string In, string Out)[] Examples =
    [
        ("ok so the button on the settings page does nothing when you click it, can you fix that, and also um make the save thing remember stuff after I restart the app",
            "Intent: Settings should apply and survive a restart; today the button does nothing and changes are lost.\n" +
            "Translated: 1. Fix the Settings page button whose click handler does nothing. 2. Persist saved settings to disk so they survive an app restart."),
    ];
    private const string ExampleRetold =
        "Fix the Settings page button whose click handler does nothing, and persist saved settings to disk so they survive an app restart.";

    [Fact]
    public void ARequestLikeAnExampleIsNotACopy() =>
        Assert.False(PromptText.CopiesExample(ExampleRetold,
            "ok so like the save button on the settings page doesnt do anything when i click it can u fix that and also make it remember my stuff after i restart the app", Examples));

    [Fact]
    public void RetellingAnExampleForAnotherRequestIsACopy() =>
        Assert.True(PromptText.CopiesExample(ExampleRetold, "the search box on the orders page is slow when i type fast", Examples));

    [Fact]
    public void HandlesEmptyText() => Assert.Equal("", PromptText.NumberedLines(""));
}
