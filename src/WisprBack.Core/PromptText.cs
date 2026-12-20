namespace WisprBack.Core;

/// <summary>Shapes the local model's prompt rewrite for pasting into a chat box.</summary>
public static class PromptText
{
    private static readonly HashSet<string> StopWords =
    [
        "this", "that", "with", "from", "have", "what", "when", "they", "them", "then", "than", "your", "into", "about", "there",
        "their", "which", "would", "could", "should", "also", "just", "like", "make", "sure", "want", "need", "does", "done",
        "will", "been", "were", "each", "other", "only", "same", "some", "more", "most", "very", "really", "thing", "things",
        "stuff", "kind", "kinda", "okay", "please", "intent", "translated", "better", "words",
    ];

    /// <summary>
    /// True when a rewrite retells one of the prompt's built-in examples instead of the request: it uses five or more of
    /// that example's words that the request never said. A request that is itself about the example's subject (it shares
    /// 40% of its words) may use them: "the save button does nothing" should come out like the example about a dead button.
    /// </summary>
    public static bool CopiesExample(string rewrite, string request, IEnumerable<(string In, string Out)> examples)
    {
        var said = ContentWords(request);
        var mine = ContentWords(rewrite);
        mine.ExceptWith(said);
        foreach (var (asked, answer) in examples)
        {
            var subject = ContentWords(asked);
            if (subject.Count(said.Contains) >= 0.4 * subject.Count) continue;
            subject.UnionWith(ContentWords(answer));
            if (mine.Count(subject.Contains) >= 5) return true;
        }
        return false;
    }

    private static HashSet<string> ContentWords(string s) =>
        System.Text.RegularExpressions.Regex.Matches(s.ToLowerInvariant(), "[a-z][a-z0-9'-]+")
            .Select(m => m.Value).Where(w => w.Length >= 4 && !StopWords.Contains(w)).ToHashSet();

    /// <summary>
    /// "1. a 2. b 3. c" on one line becomes one ask per line. Only a list that starts at "1. " and counts up is split,
    /// so a "2." inside an ask (a version, a price) stays where it is. Anything else is returned trimmed.
    /// </summary>
    public static string NumberedLines(string asks)
    {
        asks = (asks ?? "").Trim();
        if (!asks.StartsWith("1. ", StringComparison.Ordinal)) return asks;
        var sb = new System.Text.StringBuilder();
        var from = 0;
        for (var n = 2; ; n++)
        {
            var at = asks.IndexOf($" {n}. ", from + 3, StringComparison.Ordinal);
            if (at < 0) break;
            sb.Append(asks[from..at].TrimEnd()).Append('\n');
            from = at + 1;
        }
        return sb.Append(asks[from..].Trim()).ToString();
    }
}
