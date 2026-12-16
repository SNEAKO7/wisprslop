namespace WisprBack.Tests;

public class TranscriptRecapTests
{
    // Shapes copied from real Claude desktop transcripts (one JSON object per line).
    private static string Prompt(string text) =>
        $$$"""{"parentUuid":"p","isSidechain":false,"type":"user","message":{"role":"user","content":"{{{text}}}"},"uuid":"u"}""";

    private static string PromptParts(string text) =>
        $$$"""{"isSidechain":false,"type":"user","message":{"role":"user","content":[{"type":"text","text":"{{{text}}}"}]}}""";

    private static string ToolResult() =>
        """{"isSidechain":false,"type":"user","message":{"role":"user","content":[{"tool_use_id":"toolu_1","type":"tool_result","content":"ok"}]}}""";

    private static string Meta() =>
        """{"isSidechain":false,"isMeta":true,"type":"user","message":{"role":"user","content":"Base directory for this skill: ..."}}""";

    private static string WrapUp(string recap, bool sidechain = false) =>
        $$$"""{"isSidechain":{{{(sidechain ? "true" : "false")}}},"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"toolu_1","name":"mcp__ccd_turn__wrap_up","input":{"recap":"{{{recap}}}"}}]}}""";

    private static string Text(string text) =>
        $$$"""{"isSidechain":false,"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"{{{text}}}"}]}}""";

    private static string Queued(string prompt) =>
        $$$"""{"isSidechain":false,"type":"attachment","attachment":{"type":"queued_command","prompt":"{{{prompt}}}"}}""";

    private static string Jsonl(params string[] lines) => string.Join("\n", lines) + "\n";

    [Fact]
    public void Takes_the_recap_of_the_current_turn()
    {
        var t = Jsonl(Prompt("old ask"), WrapUp("Old recap."), Text("old reply"),
                      Prompt("fix the cache"), ToolResult(), WrapUp("The cache is fixed and tests pass."), ToolResult(), Text("Done, details below."));
        Assert.Equal("The cache is fixed and tests pass.", TranscriptRecap.FromJsonl(t));
    }

    [Fact]
    public void A_recap_from_an_older_turn_is_ignored()
    {
        var t = Jsonl(Prompt("first"), WrapUp("First turn recap."), Text("first reply"), Prompt("second"), ToolResult(), Text("second reply"));
        Assert.Equal("", TranscriptRecap.FromJsonl(t));
    }

    [Fact]
    public void Prompts_with_content_parts_and_queued_messages_start_a_new_turn()
    {
        Assert.Equal("", TranscriptRecap.FromJsonl(Jsonl(Prompt("a"), WrapUp("Recap."), PromptParts("b"))));
        Assert.Equal("", TranscriptRecap.FromJsonl(Jsonl(Prompt("a"), WrapUp("Recap."), Queued("also do b"))));
        Assert.Equal("Later.", TranscriptRecap.FromJsonl(Jsonl(Prompt("a"), Queued("also do b"), WrapUp("Later."))));
    }

    [Fact]
    public void Tool_results_meta_lines_and_subagents_do_not_change_the_turn()
    {
        var t = Jsonl(Prompt("go"), WrapUp("Main recap."), ToolResult(), Meta(), WrapUp("Subagent recap.", sidechain: true), Text("Done."));
        Assert.Equal("Main recap.", TranscriptRecap.FromJsonl(t));
    }

    [Fact]
    public void The_last_wrap_up_of_the_turn_wins()
    {
        Assert.Equal("Second.", TranscriptRecap.FromJsonl(Jsonl(Prompt("go"), WrapUp("First."), WrapUp("Second."))));
    }

    [Fact]
    public void Malformed_lines_are_skipped()
    {
        var t = "{\"type\":\"user\",\"message\":{broken\n" + Jsonl(Prompt("go"), "not json at all \"user\"", WrapUp("Still found."), "{\"type\":\"user\"");
        Assert.Equal("Still found.", TranscriptRecap.FromJsonl(t));
    }

    [Fact]
    public void No_recap_gives_empty()
    {
        Assert.Equal("", TranscriptRecap.FromJsonl(Jsonl(Prompt("go"), ToolResult(), Text("Done."))));
        Assert.Equal("", TranscriptRecap.FromJsonl(""));
    }

    [Fact]
    public void Read_uses_the_tail_of_the_file_and_never_throws()
    {
        var path = Path.Combine(Path.GetTempPath(), $"wback-recap-{Guid.NewGuid():N}.jsonl");
        try
        {
            var filler = Text(new string('x', 4000));
            File.WriteAllText(path, Jsonl(Prompt("go"), filler, filler, WrapUp("Tail recap."), ToolResult()));
            // The tail starts in the middle of a filler line: that cut line is dropped, the rest is read.
            Assert.Equal("Tail recap.", TranscriptRecap.Read(path, 2000, TimeSpan.FromSeconds(5)));
            Assert.Equal("Tail recap.", TranscriptRecap.Read(path));
        }
        finally
        {
            File.Delete(path);
        }
        Assert.Equal("", TranscriptRecap.Read(path));
        Assert.Equal("", TranscriptRecap.Read(""));
    }
}

public class SummaryTests
{
    private const string Long =
        "Translated: Make talk back shorter.\n" +
        "Better words: Summarise replies.\n\n" +
        "## What changed\n\n" +
        "**Files**\n\n" +
        "| File | Change |\n|---|---|\n| Narrator.cs | summary |\n\n" +
        "> Quoted note that should be skipped.\n\n" +
        "[TalkBack.cs](src/TalkBack.cs)\n\n" +
        "```csharp\nvar x = 1;\n```\n\n" +
        "Talk back now says a short summary of each reply. The full text is one shortcut away when you want it. " +
        "A third sentence that the lead should not reach because it stops after two.\n\n" +
        "- More detail in a bullet that is long enough to push this reply well past the summary limit of forty five words.\n" +
        "- And another bullet with even more words so that the reply is clearly long and needs a summary.\n";

    [Fact]
    public void Lead_skips_translator_lines_headings_tables_quotes_links_and_code()
    {
        var lead = SpeechText.Lead(Long, 45, Lang.English);
        Assert.Equal("Talk back now says a short summary of each reply. The full text is one shortcut away when you want it.", lead);
    }

    [Fact]
    public void Lead_caps_a_long_first_sentence()
    {
        var sentence = string.Join(' ', Enumerable.Repeat("word", 60)) + ".";
        var lead = SpeechText.Lead(sentence, 10, Lang.English);
        Assert.Equal(10, SpeechText.WordCount(lead));
        Assert.EndsWith(".", lead);
    }

    [Fact]
    public void Short_replies_are_said_whole()
    {
        var asked = false;
        var (text, _) = Narrator.Summary("Done. The build passes.", () => { asked = true; return "Recap."; }, 45);
        Assert.Equal("Done. The build passes.", text);
        Assert.False(asked); // the transcript is not read for a short reply
    }

    [Fact]
    public void Long_replies_use_the_recap_when_there_is_one()
    {
        var (text, lang) = Narrator.Summary(Long, () => "Talk back now summarises replies. Ctrl+Alt+D reads the full text.", 45);
        Assert.Equal("Talk back now summarises replies. Control Alt D reads the full text.", text);
        Assert.Equal(Lang.English, lang);
    }

    [Fact]
    public void Long_replies_without_a_recap_use_the_lead()
    {
        var (text, _) = Narrator.Summary(Long, () => "", 45);
        Assert.StartsWith("Talk back now says a short summary", text);
        Assert.DoesNotContain("third sentence", text);
        Assert.DoesNotContain("Translated", text);
    }

    [Fact]
    public void Hinglish_recap_is_spoken_as_hinglish()
    {
        var (_, lang) = Narrator.Summary(Long, () => "Bhai build ab theek hai, aur saare test pass ho gaye hain.", 45);
        Assert.Equal(Lang.Hinglish, lang);
    }
}

public class ReplyModeTests
{
    private readonly SessionBoard _board = new();
    private readonly Settings _st = new();

    private static readonly string LongReply =
        "It was the cache. " + string.Join(' ', Enumerable.Range(1, 30).Select(i => $"Sentence number {i} explains one more detail of the fix."));

    private Utterance? Reply(string reply, Func<string, string> recap)
    {
        var prompt = new HookEvent { Event = "UserPromptSubmit", SessionId = "a", Label = "engine", Prompt = "why is it slow" };
        _board.Apply(prompt);
        var stop = new HookEvent { Event = "Stop", SessionId = "a", Label = "engine", Reply = reply, TranscriptPath = "C:\\t.jsonl" };
        _board.Apply(stop);
        return Narrator.Decide(stop, _board, _st, recap);
    }

    [Fact]
    public void Summary_mode_is_the_default_and_speaks_the_recap()
    {
        Assert.Equal("summary", _st.ReplyMode);
        string? askedFor = null;
        var u = Reply(LongReply, p => { askedFor = p; return "The cache was stale, so I fixed it and the tests pass."; });
        Assert.NotNull(u);
        Assert.Equal("C:\\t.jsonl", askedFor);
        Assert.Equal("The cache was stale, so I fixed it and the tests pass.", u!.Text);
        Assert.Equal("reply", u.Kind);
        Assert.Equal(LongReply, u.Full);
    }

    [Fact]
    public void Full_mode_reads_the_whole_reply()
    {
        _st.ReplyMode = "full";
        var u = Reply(LongReply, _ => throw new InvalidOperationException("full mode must not read the transcript"));
        Assert.NotNull(u);
        Assert.Contains("Sentence number 30", u!.Text);
        Assert.Equal(LongReply, u.Full);
    }

    [Fact]
    public void Summary_mode_without_a_recap_says_the_opening()
    {
        var u = Reply(LongReply, _ => "");
        Assert.NotNull(u);
        Assert.Equal("It was the cache. Sentence number 1 explains one more detail of the fix.", u!.Text);
    }
}
