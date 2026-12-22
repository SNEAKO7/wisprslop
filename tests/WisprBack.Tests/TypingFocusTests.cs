using WisprBack.Core;
using Xunit;

namespace WisprBack.Tests;

public class TypingFocusTests
{
    private static readonly BoxInfo Chat = new("tiptap ProseMirror", "Write your prompt", 400, 800, 700, 40);
    private static readonly BoxInfo Address = new("OmniboxViewViews", "Address and search bar", 100, 40, 1200, 60);

    [Theory]
    [InlineData("Group", "Chrome", false)]   // the page around Claude's box: text went nowhere
    [InlineData("Document", "Chrome", false)]
    [InlineData("Button", "Chrome", false)]
    [InlineData("Button", "Win32", false)]
    [InlineData("ListItem", "DirectUI", false)]
    [InlineData("Text", "XAML", true)]       // Windows Terminal
    [InlineData("Pane", "Win32", true)]
    public void Focus_that_is_not_a_text_box(string type, string framework, bool may) =>
        Assert.Equal(may, TypingFocus.MayTakeTyping(type, framework));

    [Theory]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    [InlineData("Shell_TrayWnd")]
    public void The_desktop_and_the_taskbar_take_no_typing(string className) =>
        Assert.False(TypingFocus.MayTakeTyping("Pane", "Win32", className));

    [Fact]
    public void Knows_an_address_bar()
    {
        Assert.True(TypingFocus.IsAddressBar(Address));
        Assert.True(TypingFocus.IsAddressBar(new("", "Search with Google or enter address", 0, 0, 900, 30))); // Firefox
        Assert.False(TypingFocus.IsAddressBar(Chat));
        Assert.False(TypingFocus.IsAddressBar(new("", "Address line 1", 0, 0, 300, 30)));
        Assert.False(TypingFocus.IsAddressBar(new("", "Search", 0, 0, 300, 30)));
    }

    [Fact]
    public void Finds_the_rebuilt_box_again()
    {
        var rebuilt = Chat with { Y = 500, Name = "Reply" };
        Assert.Equal(1, TypingFocus.Pick([new("notes", "Notes", 0, 0, 2000, 900), rebuilt], Chat));
    }

    [Fact]
    public void Of_two_alike_takes_the_same_name_then_the_nearest()
    {
        var far = Chat with { X = 2000 };
        Assert.Equal(1, TypingFocus.Pick([far, Chat with { X = 410 }], Chat));
        Assert.Equal(0, TypingFocus.Pick([far, Chat with { X = 410, Name = "Edit message" }], Chat));
    }

    [Fact]
    public void Without_a_remembered_box_skips_address_and_search_boxes()
    {
        Assert.Equal(1, TypingFocus.Pick([Address, Chat], null));
        Assert.Equal(-1, TypingFocus.Pick([Address], null));
        Assert.Equal(-1, TypingFocus.Pick([], null));
    }

    [Fact]
    public void Goes_back_to_the_address_bar_when_that_was_the_last_box() =>
        Assert.Equal(0, TypingFocus.Pick([Address, Chat], Address));
}
