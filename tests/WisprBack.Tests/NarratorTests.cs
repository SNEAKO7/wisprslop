namespace WisprBack.Tests;

public class NarratorTests
{
    private readonly SessionBoard _board = new();
    private readonly Settings _st = new();

    private Utterance? Send(string ev, string sid, string label, Action<HookEvent>? set = null)
    {
        var e = new HookEvent { Event = ev, SessionId = sid, Label = label, Cwd = "C:\\code\\" + label };
        set?.Invoke(e);
        if (ev == "UserPromptSubmit") e.Automated = HookEvent.IsAutomatedPrompt(e.Prompt);
        _board.Apply(e);
        return Narrator.Decide(e, _board, _st);
    }

    [Fact]
    public void Reads_the_whole_reply_in_the_chat_you_are_in()
    {
        Send("UserPromptSubmit", "a", "engine", e => e.Prompt = "why is it slow");
        var u = Send("Stop", "a", "engine", e => e.Reply = "It was the cache. I fixed it and the tests pass.");
        Assert.NotNull(u);
        Assert.Equal(Priority.Reply, u!.Priority);
        Assert.Contains("tests pass", u.Text);
    }

    [Fact]
    public void Other_sessions_get_one_line()
    {
        Send("UserPromptSubmit", "a", "engine", e => e.Prompt = "why is it slow");
        Send("UserPromptSubmit", "b", "indexer", e => e.Prompt = "rebuild the index");
        var u = Send("Stop", "a", "engine", e => e.Reply = "It was the cache. Second sentence here that should not be read.");
        Assert.NotNull(u);
        Assert.Equal(Priority.Announce, u!.Priority);
        Assert.StartsWith("engine finished.", u.Text);
        Assert.DoesNotContain("Second sentence", u.Text);
    }

    [Fact]
    public void Same_reply_twice_is_said_once()
    {
        Send("UserPromptSubmit", "a", "engine", e => e.Prompt = "go");
        Assert.NotNull(Send("Stop", "a", "engine", e => e.Reply = "All done here, nothing else."));
        Assert.Null(Send("Stop", "a", "engine", e => e.Reply = "All done here, nothing else."));
    }

    [Fact]
    public void Silence_token_says_nothing()
    {
        Send("UserPromptSubmit", "a", "engine", e => e.Prompt = "go");
        Assert.Null(Send("Stop", "a", "engine", e => e.Reply = "(silence)"));
    }

    [Fact]
    public void Permission_prompts_are_urgent()
    {
        var u = Send("Notification", "c", "storefront-ui", e => { e.NotificationType = "permission_prompt"; e.Message = "Claude needs your permission to use Bash"; });
        Assert.NotNull(u);
        Assert.Equal(Priority.NeedsYou, u!.Priority);
        Assert.StartsWith("storefront ui needs you.", u.Text);
    }

    [Fact]
    public void Idle_notifications_are_quiet()
    {
        Assert.Null(Send("Notification", "c", "ui", e => e.NotificationType = "idle_prompt"));
    }

    [Fact]
    public void Automated_turns_say_only_the_first_sentence()
    {
        Send("UserPromptSubmit", "a", "engine", e => e.Prompt = "<task-notification>build finished</task-notification>");
        var u = Send("Stop", "a", "engine", e => e.Reply = "The build passed on the first try. Details follow in a long paragraph.");
        Assert.NotNull(u);
        Assert.Equal("automated", u!.Kind);
        Assert.DoesNotContain("Details follow", u.Text);
    }

    [Fact]
    public void Subagents_are_quiet_by_default()
    {
        Assert.Null(Send("SubagentStop", "a", "engine", e => { e.AgentType = "Explore"; e.Reply = "Found 3 files."; }));
    }

    [Fact]
    public void Hinglish_sessions_get_hinglish_announcements()
    {
        Send("UserPromptSubmit", "a", "engine", e => e.Prompt = "bhai ye build kyun fail ho raha hai");
        Send("UserPromptSubmit", "b", "other", e => e.Prompt = "check this");
        var u = Send("Stop", "a", "engine", e => e.Reply = "Build ab theek hai, test bhi pass ho gaye.");
        Assert.NotNull(u);
        Assert.Contains("ka kaam ho gaya", u!.Text);
    }

    [Fact]
    public void Errors_are_announced()
    {
        var u = Send("StopFailure", "a", "engine", e => e.Error = "rate_limit");
        Assert.NotNull(u);
        Assert.Equal(Priority.Error, u!.Priority);
        Assert.Contains("rate limit", u.Text);
    }
}
