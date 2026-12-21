using System.Text.RegularExpressions;

namespace WisprBack.Core;

/// <summary>
/// "Write for me" (hold Ctrl + Alt and talk): shapes the text read off the window in front so the small local model gets
/// the part that matters, and cleans the model's answer so only the text to type is left.
/// </summary>
public static partial class WindowContext
{
    /// <summary>
    /// The window's text for the model: blank and junk lines (lone symbols, OCR specks) dropped, spaces collapsed, and at
    /// most <paramref name="maxChars"/> characters kept from the END, since the newest messages of a chat or mail thread
    /// sit at the bottom. Cut at a line start so no half line is left at the top. "" when nothing useful is left.
    /// </summary>
    public static string Trim(string? windowText, int maxChars = 2400)
    {
        if (string.IsNullOrWhiteSpace(windowText)) return "";
        var lines = windowText.Replace("\r", "").Split('\n')
            .Select(l => Spaces().Replace(l, " ").Trim())
            .Where(l => l.Count(char.IsLetterOrDigit) >= 2)
            .ToList();
        var kept = new List<string>();
        var length = 0;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i].Length > maxChars ? lines[i][^maxChars..] : lines[i];
            if (length + line.Length + 1 > maxChars) break;
            kept.Add(line);
            length += line.Length + 1;
        }
        kept.Reverse();
        return string.Join("\n", kept);
    }

    /// <summary>
    /// Only the text to type: no think block, no "Here's your reply:" opener, no label line, no wrapping quotes or code
    /// fence. Null when nothing is left, or when the model just repeated the request back.
    /// </summary>
    public static string? CleanReply(string? raw, string request)
    {
        if (raw is null) return null;
        var text = Think().Replace(raw, " ").Trim();
        text = Fence().Replace(text, "$1").Trim();
        text = Opener().Replace(text, "").Trim();
        if (text.Length >= 2 && (text[0], text[^1]) is ('"', '"') or ('“', '”')) text = text[1..^1].Trim();
        // "Best, [Your Name]": a sign-off with a blank to fill is dropped; any other blank means the text isn't ready.
        text = string.Join("\n", text.Split('\n').Where(l => !SignOff().IsMatch(l.Trim()))).Trim();
        if (Placeholder().IsMatch(text)) return null;
        if (text.Length == 0) return null;
        if (string.Equals(Normal(text), Normal(request), StringComparison.OrdinalIgnoreCase)) return null;
        return text;
    }

    /// <summary>
    /// Whether the window may be read for an app, from the setting ("ask", "always" or "never") and the apps you already
    /// said yes to. Null means: ask first.
    /// </summary>
    public static bool? MayRead(string? setting, string app, IEnumerable<string> allowedApps)
    {
        switch ((setting ?? "ask").Trim().ToLowerInvariant())
        {
            case "never": return false;
            case "always": return true;
        }
        return allowedApps.Any(a => string.Equals(a, app, StringComparison.OrdinalIgnoreCase)) ? true : null;
    }

    /// <summary>
    /// What a yes to "read this window?" covers: the app (its process name), or for a browser the site in its title,
    /// so a yes for Gmail is not a yes for every web page. "Inbox (3) - me@x.com - Gmail - Google Chrome" is "Gmail".
    /// </summary>
    public static string PermissionKey(string app, string title, bool isBrowser, string site = "")
    {
        if (!isBrowser) return app;
        if (site.Length > 0) return site;
        var parts = title.Split(" - ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count < 2) return app; // only the browser's own name
        return $"{app}: {parts[^2]}";    // the part before the browser's name: the site
    }

    /// <summary>
    /// The words in a request that point at a person without naming them ("the new guy", "him", "the sender"), or null.
    /// The small model often misses who that is, so it is asked that alone first (see <see cref="NameIn"/>).
    /// </summary>
    public static string? PersonReference(string said)
    {
        var m = PersonWords().Match(said);
        return m.Success ? m.Value.Trim() : null;
    }

    /// <summary>
    /// The name the model gave for that person, when it really is in the window text (as a whole word); else null.
    /// Keeps the model from making up a name.
    /// </summary>
    public static string? NameIn(string? answer, string window)
    {
        if (answer is null) return null;
        var name = Think().Replace(answer, " ").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "";
        name = name.Trim().Trim('"', '“', '”', '\'', '.', ',', '!', ':', '*').Trim();
        if (name.Length < 2 || name.Length > 40 || name.Split(' ').Length > 4) return null;
        if (name.Equals("none", StringComparison.OrdinalIgnoreCase) || name.Equals("unknown", StringComparison.OrdinalIgnoreCase)) return null;
        if (!name.Any(char.IsUpper)) return null; // a name, not "the new guy"
        return Regex.IsMatch(window, @"(?<![\p{L}\p{N}])" + Regex.Escape(name) + @"(?![\p{L}\p{N}])") ? name : null;
    }

    /// <summary>
    /// True when a reply mostly retells the window: eight or more words in a row taken from it. A reply that quotes a
    /// short bit (a name, a file, a date) is fine.
    /// </summary>
    public static bool CopiesWindow(string reply, string window)
    {
        var said = Normal(reply).ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var seen = " " + Normal(window).ToLowerInvariant() + " ";
        for (var i = 0; i + 8 <= said.Length; i++)
            if (seen.Contains(" " + string.Join(' ', said, i, 8) + " ", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// "The new guy" is someone a message is about, not who wrote it: true when <paramref name="name"/> only appears in
    /// the window as a line's author ("Priya: ...") and the reference is about someone new.
    /// </summary>
    public static bool OnlyAuthor(string name, string reference, string window)
    {
        if (!reference.Contains("new", StringComparison.OrdinalIgnoreCase)) return false;
        var lines = window.Split('\n');
        var asAuthor = lines.Any(l => l.TrimStart().StartsWith(name + ":", StringComparison.Ordinal));
        var inText = lines.Any(l =>
        {
            var t = l.TrimStart();
            if (t.StartsWith(name + ":", StringComparison.Ordinal)) t = t[(name.Length + 1)..];
            return Regex.IsMatch(t, @"(?<![\p{L}\p{N}])" + Regex.Escape(name) + @"(?![\p{L}\p{N}])");
        });
        return asAuthor && !inText;
    }

    private static string Normal(string s) => Words().Replace(s, " ").Trim();

    [GeneratedRegex(@"\b(?:(?:the|this|that|our) (?:new |other |last )?(?:guy|girl|person|man|woman|hire|joiner|member|colleague|teammate|intern|sender|recruiter|customer|client)|him|her|he|she|them)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PersonWords();

    [GeneratedRegex(@"\[(?:your|insert|name|recipient|date|time|company)[^\]]{0,30}\]", RegexOptions.IgnoreCase)]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^(?:(?:best|regards|best regards|thanks|cheers|sincerely|kind regards)[,!]?\s*)?\[[^\]]{1,30}\]\.?$", RegexOptions.IgnoreCase)]
    private static partial Regex SignOff();

    [GeneratedRegex(@"[ \t\u00A0]+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"<think>[\s\S]*?(</think>|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Think();

    [GeneratedRegex(@"^```[a-z]*\s*\n?([\s\S]*?)\n?```$")]
    private static partial Regex Fence();

    [GeneratedRegex(@"^(?:(?:sure|okay|ok|of course|certainly)[,!.]?\s*)?(?:here(?:'s| is)[^\n:]{0,60}:|(?:reply|message|email|text|answer|draft)\s*:)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex Opener();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex Words();
}
