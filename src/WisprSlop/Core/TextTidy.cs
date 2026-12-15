using System.Text.RegularExpressions;

namespace WisprSlop.Core;

/// <summary>
/// Small, purely local clean-up of Whisper output. No model, no network — just the
/// fixes that are safe to apply blindly.
/// </summary>
public static partial class TextTidy
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpace();

    // Standalone filler words only; never touches "um" inside another word.
    [GeneratedRegex(@"(?<![\p{L}'])(?:u[mh]+|erm+|mm+)(?![\p{L}'])[,]?\s*", RegexOptions.IgnoreCase)]
    private static partial Regex Fillers();

    [GeneratedRegex(@"\s+([,.!?;:])")]
    private static partial Regex SpaceBeforePunct();

    public static string Clean(string raw, bool removeFillers)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        var text = raw.Trim();

        // Whisper emits bracketed annotations for non-speech, e.g. [BLANK_AUDIO], (music).
        text = Regex.Replace(text, @"^\s*[\[\(][^\]\)]{0,40}[\]\)]\s*$", string.Empty).Trim();
        if (text.Length == 0) return string.Empty;

        if (removeFillers)
            text = Fillers().Replace(text, string.Empty);

        text = MultiSpace().Replace(text, " ");
        text = SpaceBeforePunct().Replace(text, "$1").Trim();
        if (text.Length == 0) return string.Empty;

        if (char.IsLower(text[0]))
            text = char.ToUpperInvariant(text[0]) + text[1..];

        return text;
    }
}
