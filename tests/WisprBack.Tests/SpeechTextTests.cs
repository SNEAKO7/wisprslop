namespace WisprBack.Tests;

public class SpeechTextTests
{
    private static string Say(string md, int max = 0, Lang? lang = null) => SpeechText.ForSpeech(md, max, lang);

    [Fact]
    public void Drops_translator_lines_and_sources()
    {
        var s = Say("Translated: fix the build\nBetter words: \"thing\" → build\n\nThe build is fixed.\n\nSources:\n- https://example.com/a");
        Assert.DoesNotContain("Translated", s);
        Assert.DoesNotContain("Better words", s);
        Assert.DoesNotContain("example", s);
        Assert.Contains("The build is fixed", s);
    }

    [Fact]
    public void Code_blocks_become_a_short_cue()
    {
        var s = Say("Run this:\n\n```powershell\nGet-ChildItem -Recurse | Select-Object -First 5\n```\n\nThen you are done.");
        Assert.DoesNotContain("Get-ChildItem", s);
        Assert.Contains("Power Shell", s); // camel case is split so the voice says two words
        Assert.Contains("Then you are done", s);
    }

    [Fact]
    public void Urls_are_read_as_their_host()
    {
        var s = Say("See https://github.com/SNEAKO7/wispr-back/pull/3 for details.");
        Assert.Contains("github dot com", s);
        Assert.DoesNotContain("https", s);
        Assert.DoesNotContain("/pull/", s);
    }

    [Fact]
    public void Paths_keep_file_name_and_line()
    {
        var s = Say("The bug is in `src/WisprBack.Core/SpeechText.cs:42`.");
        Assert.Contains("line 42", s);
        Assert.Contains("dot cs", s);
        Assert.DoesNotContain("src/", s);
    }

    [Fact]
    public void Ids_are_dropped()
    {
        var s = Say("Session 3f2a9c1e-77b0-4c1a-9d2e-0a1b2c3d4e5f is done, commit 5af0f0a1b2c3.");
        Assert.DoesNotContain("3f2a9c1e", s);
        Assert.DoesNotContain("5af0f0a1b2c3", s);
        Assert.Contains("is done", s);
    }

    [Fact]
    public void Units_and_thousands_are_spoken_plainly()
    {
        var s = Say("It took 20 ms over 1,234 files.");
        Assert.Contains("20 milliseconds", s);
        Assert.Contains("1234", s);
        Assert.DoesNotContain(" ms", s);
    }

    [Fact]
    public void Long_replies_are_capped_with_a_note()
    {
        var words = string.Join(' ', Enumerable.Repeat("word", 300)) + ".";
        var s = Say(words, 50);
        Assert.True(SpeechText.WordCount(s) < 70, s);
        Assert.Contains(SpeechText.RestOnScreen(Lang.English), s);
    }

    [Fact]
    public void Big_tables_read_a_few_rows_then_count_the_rest()
    {
        var rows = string.Join('\n', Enumerable.Range(1, 9).Select(i => $"| item{i} | {i} |"));
        var s = Say("| Name | Count |\n|---|---|\n" + rows);
        Assert.Contains("3 more rows", s);
    }

    [Fact]
    public void Hindi_numbers_become_english_words()
    {
        var s = Say("कुल 2340 फ़ाइलें बदलीं।", 0, Lang.Hindi);
        Assert.DoesNotContain("2340", s);
        Assert.Contains("thousand", s);
    }

    [Fact]
    public void Chunks_start_small_and_stay_bounded()
    {
        var text = string.Join(' ', Enumerable.Repeat("This sentence has exactly seven words.", 20));
        var chunks = SpeechText.ChunksForSynthesis(text);
        Assert.True(chunks.Count > 2);
        Assert.True(SpeechText.WordCount(chunks[0]) <= 12, chunks[0]);
        Assert.All(chunks, c => Assert.True(SpeechText.WordCount(c) <= 45, c));
        Assert.Equal(SpeechText.WordCount(text), chunks.Sum(SpeechText.WordCount));
    }

    [Fact]
    public void First_sentence_skips_tiny_openers()
    {
        Assert.Equal("The index is rebuilt and all tests pass.", SpeechText.FirstSentence("Done. The index is rebuilt and all tests pass. Nothing else changed."));
    }
}
