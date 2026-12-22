using WisprBack.Core;
using Xunit;

namespace WisprBack.Tests;

public class HeldTextTests
{
    [Theory]
    [InlineData(null, "Hello there. ", "Hello there.")]
    [InlineData("", "Hello.", "Hello.")]
    [InlineData("First bit. ", " Second bit.", "First bit. Second bit.")]
    public void More_words_go_after_the_ones_held(string? held, string said, string all) =>
        Assert.Equal(all, HeldText.Append(held, said));

    [Theory]
    [InlineData("Hi Sam, call me at five. Thanks", "call me at five.", true)]
    [InlineData("call me\u00a0at\r\nfive.", "call me at five.", true)] // web boxes use hard spaces
    [InlineData("call me at six.", "call me at five.", false)]
    [InlineData("", "call me at five.", false)]
    [InlineData(null, "call me at five.", false)]
    [InlineData("anything", " ", false)]
    public void Finds_the_held_words_in_a_box(string? box, string held, bool there) =>
        Assert.Equal(there, HeldText.IsIn(box, held));
}
