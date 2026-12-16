using System.Text.RegularExpressions;

namespace WisprBack.Core;

public enum Lang { English, Hinglish, Hindi }

/// <summary>
/// Tells English, Hindi (Devanagari) and Hinglish (Hindi written in Roman letters) apart,
/// so replies and the voice can follow the language you wrote in. Pure string work, microseconds.
/// </summary>
public static partial class LanguageDetect
{
    // Common Hindi words as people type them in Roman script. Words that are also everyday English
    // ("to", "the", "do", "main", "hi", "me", "so", "us", "par") are left out on purpose.
    private static readonly HashSet<string> Markers = new(StringComparer.OrdinalIgnoreCase)
    {
        "hai", "hain", "ho", "hoga", "hogi", "honge", "tha", "thi", "nahi", "nahin", "nhi", "na", "mat",
        "kya", "kyu", "kyun", "kyon", "kaise", "kaisa", "kaisi", "kab", "kahan", "kidhar", "kaun", "kitna", "kitni",
        "karo", "karna", "karni", "karne", "karta", "karti", "karte", "kar", "kiya", "kiye", "kari", "karega", "karegi",
        "ka", "ki", "ke", "ko", "se", "pe", "mein", "mai", "mera", "meri", "mere", "mujhe", "mujhko", "humko", "hum", "hame", "hume",
        "tum", "tumhe", "tumhara", "tumhari", "tera", "teri", "tere", "aap", "aapka", "aapki", "apna", "apni", "apne",
        "yeh", "ye", "woh", "wo", "voh", "vo", "isko", "usko", "iska", "uska", "inka", "unka", "yahan", "wahan",
        "bhi", "aur", "lekin", "magar", "toh", "agar", "jab", "phir", "fir", "abhi", "kal", "aaj", "ab",
        "accha", "acha", "achha", "theek", "thik", "sahi", "bas", "bhai", "yaar", "yar", "matlab", "samjha", "samjhao",
        "bata", "batao", "bolo", "bol", "dekho", "dekh", "chahiye", "chaiye", "sakta", "sakti", "sakte",
        "raha", "rahi", "rahe", "gaya", "gayi", "gaye", "hota", "hoti", "hote", "hua", "hui", "hue",
        "wala", "wali", "wale", "kuch", "kuchh", "sab", "sabko", "koi", "jo", "jaise", "waise", "zyada", "jyada", "kam",
        "chalo", "chal", "karde", "kardo", "dena", "dedo", "lena", "lelo", "hoon", "hun", "hu", "tujhe", "kaam",
    };

    public static Lang Detect(string text)
    {
        var t = StripCode(text);
        int letters = 0, devanagari = 0;
        foreach (var c in t)
        {
            if (c is >= '\u0900' and <= '\u097F') { devanagari++; letters++; }
            else if (char.IsLetter(c)) letters++;
        }
        if (letters == 0) return Lang.English;
        if (devanagari >= 3 && devanagari >= letters * 0.3) return Lang.Hindi;

        var words = WordRe().Matches(t).Select(m => m.Value).ToList();
        if (words.Count == 0) return Lang.English;
        var hits = words.Count(Markers.Contains);
        var ratio = hits / (double)words.Count;
        if (hits >= 2 && ratio >= 0.18) return Lang.Hinglish;
        if (words.Count <= 3 && hits >= 1 && ratio >= 0.5) return Lang.Hinglish;
        return Lang.English;
    }

    /// <summary>The one-line instruction added to Claude's context when you write in Hindi or Hinglish.</summary>
    public static string? ReplyInstruction(Lang lang) => lang switch
    {
        Lang.Hinglish =>
            "The user wrote in Hinglish (Hindi typed in Roman letters, WhatsApp style). Reply in the same casual " +
            "Hinglish, in Roman script, not Devanagari. Keep code, commands, file names, error messages and technical " +
            "terms in English.",
        Lang.Hindi =>
            "The user wrote in Hindi (Devanagari). Reply in simple, everyday Hindi in Devanagari script. Keep code, " +
            "commands, file names, error messages and technical terms in English.",
        _ => null,
    };

    /// <summary>Code, inline code, URLs and paths say nothing about the language you speak.</summary>
    private static string StripCode(string text)
    {
        var t = FenceRe().Replace(text, " ");
        t = InlineCodeRe().Replace(t, " ");
        t = UrlRe().Replace(t, " ");
        return PathRe().Replace(t, " ");
    }

    [GeneratedRegex(@"[A-Za-z]+")]
    private static partial Regex WordRe();

    [GeneratedRegex(@"```[\s\S]*?(```|$)")]
    private static partial Regex FenceRe();

    [GeneratedRegex(@"`[^`\n]*`")]
    private static partial Regex InlineCodeRe();

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex UrlRe();

    [GeneratedRegex(@"\S*[\\/]\S*")]
    private static partial Regex PathRe();
}
