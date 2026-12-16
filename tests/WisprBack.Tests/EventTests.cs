namespace WisprBack.Tests;

public class EventTests
{
    [Fact]
    public void Parses_a_claude_stop_event()
    {
        var e = HookEvent.FromClaude("""{"session_id":"s1","hook_event_name":"Stop","cwd":"C:\\code\\x","last_assistant_message":"Done."}""");
        Assert.NotNull(e);
        Assert.Equal("Stop", e!.Event);
        Assert.Equal("s1", e.SessionId);
        Assert.Equal("Done.", e.Reply);
    }

    [Theory]
    [InlineData("<task-notification>x</task-notification>", true)]
    [InlineData("<system-reminder>y", true)]
    [InlineData("< not a tag", false)]
    [InlineData("fix the build", false)]
    [InlineData("5 < 6 right?", false)]
    public void Spots_automated_prompts(string prompt, bool automated) => Assert.Equal(automated, HookEvent.IsAutomatedPrompt(prompt));

    [Fact]
    public void Log_line_round_trips()
    {
        var e = new HookEvent { Event = "Notification", SessionId = "s2", Cwd = "C:\\a b\\c", Label = "c", NotificationType = "permission_prompt", Message = "Need \"quotes\" and ünïcode हिंदी" };
        var back = HookEvent.FromLogLine(e.ToLogLine());
        Assert.NotNull(back);
        Assert.Equal(e.Message, back!.Message);
        Assert.Equal(e.Cwd, back.Cwd);
        Assert.Equal(e.NotificationType, back.NotificationType);
    }

    [Fact]
    public void Log_line_trims_long_text()
    {
        var e = new HookEvent { Event = "Stop", SessionId = "s", Reply = new string('x', 10_000) };
        Assert.True(HookEvent.FromLogLine(e.ToLogLine(500))!.Reply.Length <= 520);
    }

    [Fact]
    public void Status_puts_sessions_that_need_you_first()
    {
        var board = new SessionBoard();
        var now = DateTimeOffset.Now;
        board.Apply(new HookEvent { Event = "UserPromptSubmit", SessionId = "a", Label = "engine", Prompt = "go", Ts = now });
        board.Apply(new HookEvent { Event = "Notification", SessionId = "b", Label = "storefront-ui", NotificationType = "permission_prompt", Message = "Allow Bash?", Ts = now });
        var s = board.StatusSpeech(now, Lang.English);
        Assert.True(s.IndexOf("storefront ui needs you", StringComparison.Ordinal) < s.IndexOf("engine", StringComparison.Ordinal), s);
    }

    [Fact]
    public void Digest_lists_needs_you_and_prompts()
    {
        var now = DateTimeOffset.Now;
        var events = new[]
        {
            new HookEvent { Event = "UserPromptSubmit", SessionId = "a", Label = "engine", Prompt = "make the engine faster", Ts = now.AddMinutes(-30) },
            new HookEvent { Event = "Stop", SessionId = "a", Label = "engine", Reply = "Cache added, 2x faster.", Ts = now.AddMinutes(-20) },
            new HookEvent { Event = "Notification", SessionId = "b", Label = "ui", NotificationType = "permission_prompt", Message = "Allow npm?", Ts = now.AddMinutes(-5) },
            new HookEvent { Event = "Stop", SessionId = "old", Label = "old", Reply = "ancient", Ts = now.AddDays(-2) },
        };
        var d = Digest.Build(events, now.AddHours(-2), now);
        Assert.Contains("NEEDS YOU", d);
        Assert.Contains("make the engine faster", d);
        Assert.Contains("Cache added", d);
        Assert.DoesNotContain("ancient", d);
        Assert.True(d.IndexOf("ui", StringComparison.Ordinal) < d.IndexOf("engine", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("2h", 120)]
    [InlineData("30m", 30)]
    [InlineData("1d", 1440)]
    public void Parses_since(string value, int minutes)
    {
        var now = new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.FromHours(5.5));
        Assert.Equal(now.AddMinutes(-minutes), Digest.ParseSince(value, now));
    }

    [Theory]
    [InlineData(0, "zero")]
    [InlineData(42, "forty two")]
    [InlineData(2340, "two thousand three hundred forty")]
    public void Numbers_in_words(long n, string words) => Assert.Equal(words, NumberWords.Integer(n));
}
