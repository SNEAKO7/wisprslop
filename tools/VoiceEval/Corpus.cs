using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VoiceEval;

/// <summary>One action, as VoiceRules or the model gives it. Source: rules, model, noise, guard, split, null.</summary>
public sealed record Act(string Action, string Target, string Text, string Source)
{
    public override string ToString() =>
        $"{Action}{(Target.Length > 0 ? $" t=\"{Target}\"" : "")}{(Text.Length > 0 ? $" x=\"{Text}\"" : "")} [{Source}]";

    public static Act None(string source) => new("none", "", "", source);

    /// <summary>Like VoiceAction.Parse in the app: null when the JSON has no action.</summary>
    public static Act? Parse(string? json, string source)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            string Get(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            var action = Get("action");
            return action.Length == 0 ? null : new Act(action, Get("target"), Get("text"), source);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>A synthetic window, in the exact text form UiScreen.Describe gives the model.</summary>
public sealed class Screen
{
    public required string Name { get; init; }
    public required string Text { get; init; }
    public required IReadOnlyList<string> Names { get; init; }
    public required IReadOnlyList<string> Roles { get; init; }
    public required string App { get; init; }
}

public sealed record Step(string Said, string Screen, string[] Expect);

public sealed record Case(string Id, string Cat, string Said, string? Screen, string[]? Expect, Step[]? Steps)
{
    public bool IsChain => Steps is { Length: > 0 };

    /// <summary>The steps to judge: the chain's, or the case itself as one step.</summary>
    public Step[] AllSteps => Steps ?? [new Step(Said, Screen!, Expect!)];
}

public static class Corpus
{
    public static (Dictionary<string, Screen> Screens, List<Case> Cases) Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var screens = new Dictionary<string, Screen>();
        foreach (var p in doc.RootElement.GetProperty("screens").EnumerateObject())
        {
            var title = p.Value.GetProperty("title").GetString()!;
            var app = p.Value.GetProperty("app").GetString()!;
            var sb = new StringBuilder($"Window: {title} ({app})");
            var names = new List<string>();
            var roles = new List<string>();
            var i = 0;
            foreach (var c in p.Value.GetProperty("controls").EnumerateArray())
            {
                var parts = c.GetString()!.Split('|');
                names.Add(parts[1]);
                roles.Add(parts[0]);
                sb.Append('\n').Append(++i).Append(' ').Append(parts[0]).Append(" \"").Append(parts[1]).Append('"');
                if (parts.Length > 2 && parts[2] == "*") sb.Append(" (cursor here)");
            }
            screens[p.Name] = new Screen { Name = p.Name, Text = sb.ToString(), Names = names, Roles = roles, App = app };
        }

        var cases = new List<Case>();
        foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            string[]? Strings(JsonElement e, string name) =>
                e.TryGetProperty(name, out var v) ? v.EnumerateArray().Select(x => x.GetString()!).ToArray() : null;
            Step[]? steps = c.TryGetProperty("steps", out var st)
                ? st.EnumerateArray().Select(s => new Step(s.GetProperty("said").GetString()!, s.GetProperty("screen").GetString()!, Strings(s, "expect")!)).ToArray()
                : null;
            cases.Add(new Case(c.GetProperty("id").GetString()!, c.GetProperty("cat").GetString()!, c.GetProperty("said").GetString()!,
                c.TryGetProperty("screen", out var sc) ? sc.GetString() : null, Strings(c, "expect"), steps));
        }

        foreach (var c in cases)
        foreach (var s in c.AllSteps)
        {
            if (!screens.ContainsKey(s.Screen)) throw new InvalidDataException($"{c.Id}: no screen \"{s.Screen}\"");
            foreach (var e in s.Expect) _ = Spec.Parse(e);
        }
        return (screens, cases);
    }
}

/// <summary>One acceptable answer: "action; t=alt1||alt2; x=alt1||alt2". Omitted target or text = anything.</summary>
public sealed record Spec(string Action, string[]? T, string[]? X)
{
    public static Spec Parse(string s)
    {
        var parts = s.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string[]? t = null, x = null;
        foreach (var p in parts.Skip(1))
        {
            if (p.StartsWith("t=")) t = p[2..].Split("||");
            else if (p.StartsWith("x=")) x = p[2..].Split("||");
            else throw new FormatException($"bad expectation part \"{p}\" in \"{s}\"");
        }
        return new Spec(parts[0], t, x);
    }

    public static bool AnyOk(Act? a, IEnumerable<string> specs) => a is not null && specs.Any(s => Parse(s).Ok(a));

    public bool Ok(Act a)
    {
        if (!a.Action.Equals(Action, StringComparison.OrdinalIgnoreCase)) return false;
        if (Action == "none") return true;
        if (T is not null && !T.Any(alt => TargetOk(a.Target, alt))) return false;
        if (X is not null && !X.Any(alt => TextOk(a.Text, alt))) return false;
        return true;
    }

    private bool TargetOk(string actual, string alt) => Action switch
    {
        "open" or "switch" => AppEq(actual, alt),
        "navigate" => alt.EndsWith('*') ? Url(actual).StartsWith(Url(alt[..^1]), StringComparison.Ordinal) : Url(actual) == Url(alt),
        _ => actual.Trim().Equals(alt.Trim(), StringComparison.OrdinalIgnoreCase),
    };

    private bool TextOk(string actual, string alt)
    {
        if (alt.StartsWith('~')) return Words(actual).Contains(Words(alt[1..]), StringComparison.Ordinal);
        return Action == "key" ? Chord(actual) == Chord(alt) : Words(actual) == Words(alt);
    }

    private static string Letters(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>"Google Chrome" fits "chrome"; "vs code" fits "code". Desktop.Open finds apps by a similar fuzzy score.</summary>
    private static bool AppEq(string actual, string alt)
    {
        var a = Letters(actual);
        var b = Letters(alt);
        return a.Length > 0 && (a == b || b.Length >= 4 && a.Contains(b) || a.Length >= 4 && b.Contains(a));
    }

    /// <summary>Like Desktop.ToUrl, without the scheme and "www.": a bare word gets ".com", words with spaces are a search.</summary>
    public static string Url(string target)
    {
        var t = target.Trim().Trim('"', '\'', '<', '>').TrimEnd('.', '/').ToLowerInvariant();
        if (t.Contains(' ')) return "search:" + t;
        t = Regex.Replace(t, "^[a-z]+://", "");
        if (t.StartsWith("www.")) t = t[4..];
        if (!t.Contains('.') && !t.StartsWith("localhost")) t += ".com";
        return t.TrimEnd('/');
    }

    private static readonly string[] Modifiers = ["ctrl", "alt", "shift", "win"];

    /// <summary>"Control + Shift + T" → "ctrl+shift+t", modifiers in a fixed order.</summary>
    public static string Chord(string keys)
    {
        var parts = keys.ToLowerInvariant().Replace(" ", "").Split('+', StringSplitOptions.RemoveEmptyEntries)
            .Select(k => k switch
            {
                "control" => "ctrl", "escape" => "esc", "return" => "enter", "delete" => "del", "windows" => "win",
                "pgdn" or "pgdown" => "pagedown", "pgup" => "pageup", "prtsc" or "prtscn" => "printscreen", "arrowleft" => "left",
                _ => k,
            }).ToList();
        var mods = Modifiers.Where(parts.Contains);
        return string.Join("+", mods.Concat(parts.Where(p => !Modifiers.Contains(p))));
    }

    /// <summary>Lower case, no punctuation that speech doesn't carry, single spaces.</summary>
    public static string Words(string s)
    {
        s = s.ToLowerInvariant().Replace('’', '\'').Replace('“', '"').Replace('”', '"');
        s = Regex.Replace(s, @"[,!?;:""'`]|\.(?=\s|$)", "");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }
}
