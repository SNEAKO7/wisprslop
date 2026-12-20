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

    [Fact]
    public void HandlesEmptyText() => Assert.Equal("", PromptText.NumberedLines(""));
}
