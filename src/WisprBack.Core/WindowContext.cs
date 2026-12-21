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

    private static string Normal(string s) => Words().Replace(s, " ").Trim();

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
