using WisprBack.Core;

public class WindowContextTests
{
    [Fact]
    public void KeepsTheNewestLinesAndDropsJunk()
    {
        var text = "Old message one\n\n  •  \nOld   message two\nPavan joined the channel\nWelcome Pavan!";
        Assert.Equal("Pavan joined the channel\nWelcome Pavan!", WindowContext.Trim(text, maxChars: 40));
    }

    [Fact]
    public void ShortTextIsKeptWhole() =>
        Assert.Equal("Hi Ash\nLunch tomorrow?", WindowContext.Trim("Hi   Ash\r\n|\r\nLunch tomorrow?"));

    [Fact]
    public void NothingUsefulIsEmpty() => Assert.Equal("", WindowContext.Trim(" \n • \n"));

    [Theory]
    [InlineData("Here's your reply:\nCongratulations and welcome aboard, Pavan!", "Congratulations and welcome aboard, Pavan!")]
    [InlineData("Sure! Here is the message: Thanks, see you at 5.", "Thanks, see you at 5.")]
    [InlineData("Reply: \"Thanks, see you at 5.\"", "Thanks, see you at 5.")]
    [InlineData("<think>hmm</think>\n“Sounds good to me.”", "Sounds good to me.")]
    [InlineData("```\nSounds good.\n```", "Sounds good.")]
    public void CleansTheModelsAnswer(string raw, string expected) =>
        Assert.Equal(expected, WindowContext.CleanReply(raw, "say congrats"));

    [Fact]
    public void KeepsAReplyThatMentionsHereIsLater() =>
        Assert.Equal("The file here is ready: report.pdf", WindowContext.CleanReply("The file here is ready: report.pdf", "x"));

    [Fact]
    public void EchoOfTheRequestIsNoAnswer() =>
        Assert.Null(WindowContext.CleanReply("Say congrats to him.", "say congrats to him"));

    [Fact]
    public void EmptyAnswerIsNoAnswer() => Assert.Null(WindowContext.CleanReply("<think>...</think>  ", "x"));

    [Theory]
    [InlineData("never", "Slack", false)]
    [InlineData("always", "Slack", true)]
    [InlineData("ask", "slack", true)]
    [InlineData("ask", "Gmail", null)]
    [InlineData(null, "Gmail", null)]
    public void DecidesWhetherToRead(string? setting, string app, bool? expected) =>
        Assert.Equal(expected, WindowContext.MayRead(setting, app, ["Slack"]));

    [Theory]
    [InlineData("slack", "general - Slack", false, "", "slack")]
    [InlineData("chrome", "Inbox (3) - me@x.com - Gmail - Google Chrome", true, "", "chrome: Gmail")]
    [InlineData("chrome", "Claude - Google Chrome", true, "", "chrome: Claude")]
    [InlineData("msedge", "Anything - Microsoft Edge", true, "youtube", "youtube")]
    [InlineData("chrome", "Google Chrome", true, "", "chrome")]
    public void AYesCoversAnAppOrOneSite(string app, string title, bool browser, string site, string expected) =>
        Assert.Equal(expected, WindowContext.PermissionKey(app, title, browser, site));

    [Theory]
    [InlineData("say congrats to the new guy, take his name from the chat", "the new guy")]
    [InlineData("reply to him and say thanks", "him")]
    [InlineData("tell the sender I'll call tomorrow", "the sender")]
    [InlineData("write a short message saying I'll be late", null)]
    [InlineData("thank the team for the help", null)]
    public void FindsWordsThatPointAtAPerson(string said, string? expected) =>
        Assert.Equal(expected, WindowContext.PersonReference(said));

    private const string Chat = "Priya: Hey team, Pavan joined us today as a backend engineer!\nRahul: Welcome Pavan!";

    [Theory]
    [InlineData("Pavan", "Pavan")]
    [InlineData("\"Pavan.\"", "Pavan")]
    [InlineData("<think>new guy is</think>\nPavan", "Pavan")]
    [InlineData("none", null)]
    [InlineData("Arjun", null)]          // not in the window: made up
    [InlineData("Pav", null)]            // only part of a word
    [InlineData("the new guy", null)]
    [InlineData("The new backend engineer who joined today is called", null)]
    public void TakesOnlyANameThatIsOnScreen(string answer, string? expected) =>
        Assert.Equal(expected, WindowContext.NameIn(answer, Chat));

    [Fact]
    public void ARetoldChatIsACopy() =>
        Assert.True(WindowContext.CopiesWindow("Hey team, Pavan joined us today as a backend engineer! Welcome Pavan!", Chat));

    [Fact]
    public void AReplyThatNamesSomeoneIsNoCopy() =>
        Assert.False(WindowContext.CopiesWindow("Hey Pavan, congrats on joining us today as a backend engineer!", Chat));

    [Theory]
    [InlineData("Priya", "the new guy", true)]   // she only wrote a message
    [InlineData("Pavan", "the new guy", false)]  // the message is about him
    [InlineData("Priya", "her", false)]          // "reply to her" may well mean who wrote it
    public void TheNewPersonIsNotJustWhoWrote(string name, string reference, bool expected) =>
        Assert.Equal(expected, WindowContext.OnlyAuthor(name, reference, Chat));

    [Fact]
    public void DropsABlankSignOff() =>
        Assert.Equal("Hi Arjun,\nThanks for the Q3 report!\nBest,",
            WindowContext.CleanReply("Hi Arjun,\nThanks for the Q3 report!\nBest,\n[Your Name]", "reply to him"));

    [Fact]
    public void ABlankInTheTextIsNoAnswer() =>
        Assert.Null(WindowContext.CleanReply("See you on [date] at the office.", "say see you"));
}
