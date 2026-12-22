namespace WisprBack.Core;

/// <summary>Words the pill holds because there was no text box to type them into.</summary>
public static class HeldText
{
    /// <summary>What was just said, after what the pill is still holding.</summary>
    public static string Append(string? held, string said) =>
        string.IsNullOrWhiteSpace(held) ? said.Trim() : $"{held.TrimEnd()} {said.Trim()}";

    /// <summary>Whether the held words are in this text (a box, the clipboard). Apps change spaces and line breaks.</summary>
    public static bool IsIn(string? text, string held)
    {
        var words = Squash(held);
        return words.Length > 0 && Squash(text ?? "").Contains(words, StringComparison.Ordinal);
    }

    private static string Squash(string s) =>
        string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
