namespace WisprBack.Core;

/// <summary>Shapes the local model's prompt rewrite for pasting into a chat box.</summary>
public static class PromptText
{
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
