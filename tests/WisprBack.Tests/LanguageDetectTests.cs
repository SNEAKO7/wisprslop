namespace WisprBack.Tests;

public class LanguageDetectTests
{
    [Theory]
    [InlineData("can you fix the build", Lang.English)]
    [InlineData("open the main tab and do it", Lang.English)]
    [InlineData("push the fix to main", Lang.English)]
    [InlineData("so do me a favour and check the logs", Lang.English)]
    [InlineData("bhai ye kya hua, build kyun fail ho raha hai", Lang.Hinglish)]
    [InlineData("accha theek hai", Lang.Hinglish)]
    [InlineData("kal karte hain", Lang.Hinglish)]
    [InlineData("yaar ye deploy wala kaam abhi kar de", Lang.Hinglish)]
    [InlineData("बिल्ड क्यों फेल हो रहा है?", Lang.Hindi)]
    [InlineData("मुझे बताओ क्या हुआ", Lang.Hindi)]
    public void Detects(string text, Lang expected) => Assert.Equal(expected, LanguageDetect.Detect(text));

    [Fact]
    public void Code_and_paths_do_not_count()
    {
        Assert.Equal(Lang.English, LanguageDetect.Detect("check `hai kya` in /src/kya/hai.cs and https://example.com/bhai"));
    }

    [Fact]
    public void English_needs_no_instruction()
    {
        Assert.Null(LanguageDetect.ReplyInstruction(Lang.English));
        Assert.NotNull(LanguageDetect.ReplyInstruction(Lang.Hinglish));
        Assert.NotNull(LanguageDetect.ReplyInstruction(Lang.Hindi));
    }
}
