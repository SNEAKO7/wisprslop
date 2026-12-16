using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WisprBack.Core;

/// <summary>
/// Turns a markdown reply into text that sounds right when read aloud: no code, tables read row by row,
/// file paths cut to the file name, ids and hashes dropped, symbols and units said as words.
/// </summary>
public static partial class SpeechText
{
    public static string ForSpeech(string markdown, int maxWords = 0, Lang? langHint = null)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        var lang = langHint ?? LanguageDetect.Detect(markdown);

        var text = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        text = DropTranslatorLines(text);
        text = DropSources(text);
        text = HtmlCommentRe().Replace(text, " ");
        text = ReplaceFences(text, lang);
        text = HtmlTagRe().Replace(text, " ");

        var units = new List<string>();
        var para = new StringBuilder();
        void Flush()
        {
            if (para.Length > 0) units.Add(para.ToString());
            para.Clear();
        }

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || RuleRe().IsMatch(line)) { Flush(); continue; }

            if (line.StartsWith('|'))
            {
                Flush();
                var table = new List<string>();
                while (i < lines.Length && lines[i].Trim().StartsWith('|')) table.Add(lines[i++].Trim());
                i--;
                units.AddRange(TableToSentences(table, lang));
                continue;
            }

            if (line.StartsWith(CueMark))
            {
                Flush();
                units.Add(line[CueMark.Length..]);
                continue;
            }

            var heading = HeadingRe().Match(line);
            if (heading.Success) { Flush(); units.Add(heading.Groups[1].Value); continue; }

            var bullet = BulletRe().Match(line);
            if (bullet.Success) { Flush(); units.Add(bullet.Groups[1].Value); continue; }

            if (line.StartsWith('>')) line = line.TrimStart('>', ' ');
            if (para.Length > 0) para.Append(' ');
            para.Append(line);
        }
        Flush();

        var sentences = new List<string>();
        string? previous = null;
        foreach (var u in units)
        {
            var s = EndSentence(Inline(u, lang));
            if (s.Length == 0 || s == previous) continue; // drops repeated cues for back-to-back snippets
            sentences.Add(s);
            previous = s;
        }

        var result = string.Join(' ', sentences);
        return maxWords > 0 ? Cap(result, maxWords, lang) : result;
    }

    /// <summary>The first sentence that says something (headings like "Summary." are skipped).</summary>
    public static string FirstSentence(string markdown, int maxWords = 30, Lang? langHint = null)
    {
        var spoken = ForSpeech(markdown, 0, langHint);
        foreach (var s in Sentences(spoken))
        {
            var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length < 3) continue;
            return words.Length <= maxWords ? s : string.Join(' ', words.Take(maxWords)).TrimEnd(',', ';', ':') + ".";
        }
        return Sentences(spoken).FirstOrDefault() ?? "";
    }

    /// <summary>
    /// The opening of a reply, for a spoken summary: its first one or two sentences that say something, at most
    /// <paramref name="maxWords"/> words. Headings (also bold-only lines), code, tables, block quotes, link-only lines
    /// and the translator's "Translated:" / "Better words:" lines are skipped.
    /// </summary>
    public static string Lead(string markdown, int maxWords = 45, Lang? langHint = null)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        var lang = langHint ?? LanguageDetect.Detect(markdown);

        var text = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        text = DropTranslatorLines(text);
        text = DropSources(text);
        text = HtmlCommentRe().Replace(text, " ");
        text = FenceRe().Replace(text, "\n\n");
        var prose = new StringBuilder();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var skip = HeadingRe().IsMatch(line) || BoldLineRe().IsMatch(line) || line.StartsWith('|') || line.StartsWith('>') || LinkOnlyRe().IsMatch(line);
            prose.Append(skip ? "" : line).Append('\n');
        }

        var spoken = ForSpeech(prose.ToString(), 0, lang);
        var picked = new List<string>();
        var words = 0;
        foreach (var s in Sentences(spoken))
        {
            var w = WordCount(s);
            if (w < 3) continue; // "Done." or a leftover label says nothing on its own
            if (picked.Count > 0 && words + w > maxWords) break;
            picked.Add(w <= maxWords ? s : string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(maxWords)).TrimEnd(',', ';', ':') + (HasDevanagari(s) ? "।" : "."));
            words += Math.Min(w, maxWords);
            if (picked.Count == 2) break;
        }
        return picked.Count > 0 ? string.Join(' ', picked) : Sentences(spoken).FirstOrDefault() ?? "";
    }

    public static IEnumerable<string> Sentences(string text) =>
        SentenceSplitRe().Split(text).Select(s => s.Trim()).Where(s => s.Length > 0);

    /// <summary>
    /// Pieces for the voice: one or two sentences each, so the first one plays while the next is made.
    /// Very short sentences are joined, very long ones split at a comma.
    /// </summary>
    public static List<string> ChunksForSynthesis(string text, int targetWords = 28, int maxWords = 45)
    {
        var chunks = new List<string>();
        var cur = new StringBuilder();
        var curWords = 0;
        foreach (var sentence in Sentences(text))
        {
            foreach (var piece in SplitLong(sentence, maxWords))
            {
                var w = WordCount(piece);
                if (curWords > 0 && curWords + w > targetWords)
                {
                    chunks.Add(cur.ToString());
                    cur.Clear();
                    curWords = 0;
                }
                if (cur.Length > 0) cur.Append(' ');
                cur.Append(piece);
                curWords += w;
                // Ship the first chunk early so speech starts fast.
                if (chunks.Count == 0 && curWords >= 6)
                {
                    chunks.Add(cur.ToString());
                    cur.Clear();
                    curWords = 0;
                }
            }
        }
        if (cur.Length > 0) chunks.Add(cur.ToString());
        return chunks;
    }

    public static bool HasDevanagari(string s) => s.Any(c => c is >= '\u0900' and <= '\u097F');

    public static string RestOnScreen(Lang lang) => lang switch
    {
        Lang.Hinglish => "Baaki screen pe hai.",
        Lang.Hindi => "बाकी स्क्रीन पर है।",
        _ => "The rest is on screen.",
    };

    // ----- block level -----

    private const string CueMark = "\u0001cue:";

    private static string DropTranslatorLines(string text)
    {
        var kept = text.Split('\n').Where(l => !TranslatorLineRe().IsMatch(l));
        return string.Join('\n', kept);
    }

    private static string DropSources(string text)
    {
        var m = SourcesRe().Match(text);
        return m.Success ? text[..m.Index] : text;
    }

    private static string ReplaceFences(string text, Lang lang) =>
        FenceRe().Replace(text, m =>
        {
            var name = CodeName(m.Groups[1].Value);
            var cue = lang switch
            {
                Lang.Hinglish => $"Screen pe ek {name} snippet hai.",
                Lang.Hindi => $"स्क्रीन पर एक {name} स्निपेट है।",
                _ => $"There's a {name} snippet on screen.",
            };
            return "\n\n" + CueMark + cue + "\n\n";
        });

    private static string CodeName(string info) => info.Trim().ToLowerInvariant() switch
    {
        "powershell" or "ps" or "ps1" or "pwsh" => "PowerShell",
        "bash" or "sh" or "shell" or "zsh" or "console" or "terminal" => "shell",
        "cmd" or "bat" or "batch" => "command prompt",
        "json" or "jsonc" or "jsonl" => "JSON",
        "yaml" or "yml" => "YAML",
        "csharp" or "cs" or "c#" => "C sharp",
        "python" or "py" => "Python",
        "javascript" or "js" or "jsx" => "JavaScript",
        "typescript" or "ts" or "tsx" => "TypeScript",
        "sql" => "SQL",
        "html" or "xml" or "xaml" => info.Trim().ToUpperInvariant(),
        "diff" or "patch" => "diff",
        "" or "text" or "txt" or "plaintext" => "code",
        var other => other.Length <= 12 && other.All(char.IsLetterOrDigit) ? other : "code",
    };

    private static IEnumerable<string> TableToSentences(List<string> lines, Lang lang)
    {
        var rows = lines
            .Select(l => l.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray())
            .Where(cells => !cells.All(c => TableSepRe().IsMatch(c)))
            .ToList();
        if (rows.Count == 0) yield break;

        var header = rows[0];
        var body = rows.Skip(1).ToList();
        if (body.Count == 0)
        {
            yield return string.Join(", ", header.Where(c => c.Length > 0));
            yield break;
        }

        const int maxRows = 6;
        foreach (var cells in body.Take(maxRows))
        {
            var first = cells.Length > 0 ? cells[0] : "";
            var rest = new List<string>();
            for (var j = 1; j < cells.Length; j++)
            {
                if (cells[j].Length == 0) continue;
                var h = j < header.Length ? header[j] : "";
                rest.Add(h.Length > 0 ? $"{h} {cells[j]}" : cells[j]);
            }
            yield return rest.Count > 0 ? $"{first}: {string.Join(", ", rest)}" : first;
        }
        if (body.Count > maxRows)
        {
            var more = body.Count - maxRows;
            yield return lang switch
            {
                Lang.Hinglish => $"Aur {more} rows screen pe hain",
                Lang.Hindi => $"और {more} पंक्तियाँ स्क्रीन पर हैं",
                _ => $"And {more} more rows on screen",
            };
        }
    }

    // ----- inline -----

    private static string Inline(string s, Lang lang)
    {
        s = ImageRe().Replace(s, "$1");
        s = LinkRe().Replace(s, "$1");
        s = InlineCodeRe().Replace(s, m => InlineCode(m.Groups[1].Value, lang));
        s = UrlRe().Replace(s, m => Host(m.Value));
        s = PathRe().Replace(s, m => PathToName(m.Value));
        s = UuidRe().Replace(s, " ");
        s = HexIdRe().Replace(s, m => m.Value.Any(char.IsAsciiDigit) && m.Value.Any(char.IsAsciiLetter) ? " " : m.Value);
        s = LongIdRe().Replace(s, m => m.Value.Any(char.IsAsciiDigit) ? " " : m.Value);

        s = BoldRe().Replace(s, "$1");
        s = UnderBoldRe().Replace(s, "$1");
        s = StrikeRe().Replace(s, "$1");
        s = ItalicStarRe().Replace(s, "$1");
        s = ItalicUnderRe().Replace(s, "$1");

        s = Abbreviations(s);
        s = KeyComboRe().Replace(s, m => m.Value.Replace("+", " "));
        s = CtrlRe().Replace(s, "Control");
        s = EscRe().Replace(s, "Escape");

        s = s.Replace("→", " to ").Replace("->", " to ").Replace("=>", " to ").Replace("⇒", " to ")
             .Replace("←", " from ").Replace("<-", " from ")
             .Replace("≥", " at least ").Replace(">=", " at least ").Replace("≤", " at most ").Replace("<=", " at most ")
             .Replace("≈", " about ").Replace("±", " plus or minus ").Replace("×", " times ")
             .Replace("&", " and ").Replace("…", "...");
        s = AboutRe().Replace(s, "about $1");
        s = IssueRe().Replace(s, "number $1");
        s = MentionRe().Replace(s, "$1");
        s = EqualsRe().Replace(s, " equals ");

        s = ThousandsRe().Replace(s, "$1$2");
        s = ThousandsRe().Replace(s, "$1$2");
        s = UnitRe().Replace(s, m => m.Groups[1].Value + " " + UnitWord(m.Groups[2].Value));
        s = PercentRe().Replace(s, "$1 percent");
        s = TimeRe().Replace(s, m => NumberWords.Time(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)));
        s = FractionRe().Replace(s, "$1 out of $2");
        s = SlashWordsRe().Replace(s, "$1 or $2");
        s = PlusRe().Replace(s, " plus ");
        if (lang == Lang.Hindi) s = NumberRe().Replace(s, m => NumberWords.Number(m.Value));

        s = FileDotRe().Replace(s, " dot ");
        s = CamelRe().Replace(s, " ");
        s = AcronymCamelRe().Replace(s, " ");
        s = SnakeRe().Replace(s, " ");
        s = KebabRe().Replace(s, " ");

        s = s.Replace("—", ", ").Replace("–", ", ").Replace(" - ", ", ");
        s = s.Replace("(", ", ").Replace(")", ", ").Replace("[", " ").Replace("]", " ").Replace("{", " ").Replace("}", " ");
        s = s.Replace("“", "").Replace("”", "").Replace("\"", "").Replace("‘", "'").Replace("’", "'");
        s = s.Replace("|", ", ");
        s = LeftoverSymbolsRe().Replace(s, " ");
        s = DropEmoji(s);

        s = SpacesRe().Replace(s, " ").Trim();
        s = SpaceBeforePunctRe().Replace(s, "$1");
        s = RepeatedCommaRe().Replace(s, ",");
        s = CommaBeforeStopRe().Replace(s, "$1");
        s = StopBeforeCommaRe().Replace(s, "$1");
        return s.Trim(' ', ',', ';', ':');
    }

    private static string InlineCode(string code, Lang lang)
    {
        var c = code.Trim();
        // Inside backticks a single token with a slash is a path or "owner/repo": say its last part.
        if (!c.Contains(' ') && c.IndexOfAny(['/', '\\']) > 0 && !c.StartsWith("http"))
        {
            var line = LineSuffixRe().Match(c);
            var bare = (line.Success ? c[..line.Index] : c).TrimEnd('/', '\\');
            c = bare[(bare.LastIndexOfAny(['/', '\\']) + 1)..] + (line.Success ? " line " + line.Groups[1].Value : "");
        }
        else if (PathRe().IsMatch(c)) c = PathRe().Replace(c, m => PathToName(m.Value));
        if (WordCount(c) <= 8 && c.Length <= 60) return c;
        return lang switch
        {
            Lang.Hinglish => "screen wala command",
            Lang.Hindi => "स्क्रीन वाला कमांड",
            _ => "the command on screen",
        };
    }

    private static string Host(string url)
    {
        if (!Uri.TryCreate(url.TrimEnd('.', ',', ')', ';', ':'), UriKind.Absolute, out var u)) return " a link ";
        var host = u.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? u.Host[4..] : u.Host;
        return " " + host.Replace(".", " dot ") + " ";
    }

    /// <summary>
    /// "src/WisprBack/Core/SpeechText.cs:42" → "SpeechText.cs line 42". Only real-looking paths count:
    /// a drive or home prefix, two or more separators, or one separator before a file extension.
    /// "and/or" and "TCP/IP" stay as they are.
    /// </summary>
    private static string PathToName(string path)
    {
        var p = path.TrimEnd('.', ',', ';', ':', ')');
        var tail = path[p.Length..];
        var line = "";
        var lm = LineSuffixRe().Match(p);
        if (lm.Success)
        {
            line = " line " + lm.Groups[1].Value;
            p = p[..lm.Index];
        }

        var seps = p.Count(c => c is '/' or '\\');
        var rooted = DriveRe().IsMatch(p) || p.StartsWith("~/") || p.StartsWith("./") || p.StartsWith("../") || p.StartsWith('/') || p.StartsWith('\\');
        var name = p.TrimEnd('/', '\\');
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        var hasExt = ExtRe().IsMatch(name);
        if (!(rooted || seps >= 2 || (seps == 1 && hasExt))) return path;
        return name.Length == 0 ? path : name + line + tail;
    }

    private static string Abbreviations(string s)
    {
        s = EgRe().Replace(s, "for example");
        s = IeRe().Replace(s, "that is");
        s = EtcRe().Replace(s, "and so on");
        s = VsRe().Replace(s, "versus");
        s = WithRe().Replace(s, "with ");
        return s;
    }

    private static string UnitWord(string unit) => unit switch
    {
        "ms" => "milliseconds",
        "s" or "sec" or "secs" => "seconds",
        "min" or "mins" => "minutes",
        "h" or "hr" or "hrs" => "hours",
        "KB" or "kB" or "KiB" => "kilobytes",
        "MB" or "MiB" => "megabytes",
        "GB" or "GiB" => "gigabytes",
        "TB" or "TiB" => "terabytes",
        "Hz" => "hertz",
        "kHz" => "kilohertz",
        "MHz" => "megahertz",
        "GHz" => "gigahertz",
        "fps" => "frames per second",
        "x" => "times",
        "k" or "K" => "thousand",
        _ => unit,
    };

    private static string DropEmoji(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsSurrogate(c)) continue; // emoji and other astral symbols
            if (c is '\uFE0F' or '\u200D' or '\u20E3') continue;
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.OtherSymbol) { sb.Append(' '); continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string EndSentence(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return s;
        var last = s[^1];
        if (last is '.' or '!' or '?' or '।') return s;
        if (last is ':' or ';' or ',') s = s[..^1].TrimEnd();
        return s.Length == 0 ? s : s + (HasDevanagari(s) ? "।" : ".");
    }

    private static string Cap(string text, int maxWords, Lang lang)
    {
        if (WordCount(text) <= maxWords) return text;
        var sb = new StringBuilder();
        var words = 0;
        foreach (var s in Sentences(text))
        {
            var w = WordCount(s);
            if (words > 0 && words + w > maxWords) break;
            if (w > maxWords)
            {
                // One sentence longer than the whole budget: cut it at a word boundary.
                sb.Append(string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(maxWords)));
                break;
            }
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(s);
            words += w;
            if (words >= maxWords) break;
        }
        return sb.Append(' ').Append(RestOnScreen(lang)).ToString();
    }

    private static IEnumerable<string> SplitLong(string sentence, int maxWords)
    {
        if (WordCount(sentence) <= maxWords) { yield return sentence; yield break; }
        var parts = sentence.Split(", ");
        var cur = new StringBuilder();
        foreach (var part in parts)
        {
            if (cur.Length > 0 && WordCount(cur.ToString()) + WordCount(part) > maxWords)
            {
                yield return cur.ToString().TrimEnd(',') + ",";
                cur.Clear();
            }
            if (cur.Length > 0) cur.Append(", ");
            cur.Append(part);
        }
        if (cur.Length > 0) yield return cur.ToString();
    }

    public static int WordCount(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    // ----- patterns -----

    [GeneratedRegex(@"^\s*(\*\*|__)?\s*(Translated|Better words)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex TranslatorLineRe();

    [GeneratedRegex(@"(?im)^\s*(#{1,6}\s*|\*\*)?Sources\s*:?\**\s*$|(?im)^\s*Sources\s*:\s*(\n|$)")]
    private static partial Regex SourcesRe();

    [GeneratedRegex(@"<!--[\s\S]*?-->")]
    private static partial Regex HtmlCommentRe();

    [GeneratedRegex(@"```[ \t]*([^\n`]*)\n[\s\S]*?(```|$)")]
    private static partial Regex FenceRe();

    [GeneratedRegex(@"</?[A-Za-z][A-Za-z0-9-]*(\s[^<>]*)?/?>")]
    private static partial Regex HtmlTagRe();

    [GeneratedRegex(@"^(\*\s*\*\s*\*[\s*]*|-\s*-\s*-[\s-]*|_\s*_\s*_[\s_]*)$")]
    private static partial Regex RuleRe();

    [GeneratedRegex(@"^#{1,6}\s+(.*?)\s*#*$")]
    private static partial Regex HeadingRe();

    [GeneratedRegex(@"^(?:[-*+•]|\d{1,3}[.)])\s+(.*)$")]
    private static partial Regex BulletRe();

    [GeneratedRegex(@"^(\*\*|__)[^*_]+(\*\*|__):?$")]
    private static partial Regex BoldLineRe();

    [GeneratedRegex(@"^(?:[-*+•]\s+)?(?:!?\[[^\]]*\]\([^)]*\)|<?https?://\S+?>?)[\s.,;:]*$")]
    private static partial Regex LinkOnlyRe();

    [GeneratedRegex(@"^\s*:?-{2,}:?\s*$")]
    private static partial Regex TableSepRe();

    [GeneratedRegex(@"!\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex ImageRe();

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)")]
    private static partial Regex LinkRe();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex InlineCodeRe();

    [GeneratedRegex(@"https?://[^\s)\]>""']+")]
    private static partial Regex UrlRe();

    [GeneratedRegex(@"(?<![\w@])(?:[A-Za-z]:[\\/]|~/|\.{1,2}/|[\\/])?(?:[\w.@%+~-]+[\\/])+[\w.@%+~-]*(?::\d+(?::\d+)?)?")]
    private static partial Regex PathRe();

    [GeneratedRegex(@":(\d+)(?::\d+)?$")]
    private static partial Regex LineSuffixRe();

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")]
    private static partial Regex DriveRe();

    [GeneratedRegex(@"\.[A-Za-z0-9]{1,8}$")]
    private static partial Regex ExtRe();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex UuidRe();

    [GeneratedRegex(@"\b[0-9a-f]{7,40}\b")]
    private static partial Regex HexIdRe();

    [GeneratedRegex(@"\b[A-Za-z0-9_-]{25,}\b")]
    private static partial Regex LongIdRe();

    [GeneratedRegex(@"\*\*(.+?)\*\*")]
    private static partial Regex BoldRe();

    [GeneratedRegex(@"(?<!\w)__(.+?)__(?!\w)")]
    private static partial Regex UnderBoldRe();

    [GeneratedRegex(@"~~(.+?)~~")]
    private static partial Regex StrikeRe();

    [GeneratedRegex(@"(?<![\w*])\*(?!\s)(.+?)(?<!\s)\*(?![\w*])")]
    private static partial Regex ItalicStarRe();

    [GeneratedRegex(@"(?<![\w_])_(?!\s)(.+?)(?<!\s)_(?![\w_])")]
    private static partial Regex ItalicUnderRe();

    [GeneratedRegex(@"\b(?:Ctrl|Control|Alt|Shift|Win|Windows|Cmd|Command|Esc|Escape|Space|Enter|Tab|F\d{1,2}|[A-Z0-9])(?:\s*\+\s*(?:Ctrl|Control|Alt|Shift|Win|Windows|Cmd|Command|Esc|Escape|Space|Enter|Tab|Del|Delete|F\d{1,2}|[A-Z0-9]))+\b")]
    private static partial Regex KeyComboRe();

    [GeneratedRegex(@"\bCtrl\b")]
    private static partial Regex CtrlRe();

    [GeneratedRegex(@"\bEsc\b")]
    private static partial Regex EscRe();

    [GeneratedRegex(@"~\s?(\d)")]
    private static partial Regex AboutRe();

    [GeneratedRegex(@"(?<!\w)#(\d+)\b")]
    private static partial Regex IssueRe();

    [GeneratedRegex(@"(?<![\w.])@([A-Za-z][\w-]*)")]
    private static partial Regex MentionRe();

    [GeneratedRegex(@"\s=\s")]
    private static partial Regex EqualsRe();

    [GeneratedRegex(@"(\d),(\d{3})\b")]
    private static partial Regex ThousandsRe();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s?(ms|secs?|s|mins?|hrs?|h|KiB|MiB|GiB|TiB|KB|kB|MB|GB|TB|kHz|MHz|GHz|Hz|fps|x|k|K)\b(?![/.]\w)")]
    private static partial Regex UnitRe();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s?%")]
    private static partial Regex PercentRe();

    [GeneratedRegex(@"\b([01]?\d|2[0-3]):([0-5]\d)\b(?!:)")]
    private static partial Regex TimeRe();

    [GeneratedRegex(@"\b(\d+)/(\d+)\b")]
    private static partial Regex FractionRe();

    [GeneratedRegex(@"\b([A-Za-z]{2,})/([A-Za-z]{2,})\b")]
    private static partial Regex SlashWordsRe();

    [GeneratedRegex(@"(?<=\w)\s*\+\s*(?=\w)")]
    private static partial Regex PlusRe();

    [GeneratedRegex(@"\d+(?:\.\d+)?")]
    private static partial Regex NumberRe();

    [GeneratedRegex(@"(?<=[A-Za-z0-9])\.(?=(?:cs|py|md|json|jsonl|ps1|psm1|ts|tsx|js|jsx|mjs|txt|yml|yaml|toml|xml|xaml|html|css|sh|exe|dll|csproj|sln|wav|onnx|bin|log|ini|cfg|config|lock|zip|bz2|gz|tar|png|jpg|svg|pdf|bat|cmd|go|rs|java|kt|swift|sql|env)\b)")]
    private static partial Regex FileDotRe();

    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z])")]
    private static partial Regex CamelRe();

    [GeneratedRegex(@"(?<=[A-Z])(?=[A-Z][a-z]{2,})")]
    private static partial Regex AcronymCamelRe();

    [GeneratedRegex(@"(?<=[A-Za-z0-9])_+(?=[A-Za-z0-9])")]
    private static partial Regex SnakeRe();

    [GeneratedRegex(@"(?<=[A-Za-z])-(?=[A-Za-z])")]
    private static partial Regex KebabRe();

    [GeneratedRegex(@"[*_`~^\\<>]")]
    private static partial Regex LeftoverSymbolsRe();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacesRe();

    [GeneratedRegex(@"\s+([,.;:!?।])")]
    private static partial Regex SpaceBeforePunctRe();

    [GeneratedRegex(@",(\s*,)+")]
    private static partial Regex RepeatedCommaRe();

    [GeneratedRegex(@",\s*([.!?;:।])")]
    private static partial Regex CommaBeforeStopRe();

    [GeneratedRegex(@"([.!?।])\s*,")]
    private static partial Regex StopBeforeCommaRe();

    [GeneratedRegex(@"(?<=[.!?।])\s+")]
    private static partial Regex SentenceSplitRe();

    [GeneratedRegex(@"\be\.g\.,?", RegexOptions.IgnoreCase)]
    private static partial Regex EgRe();

    [GeneratedRegex(@"\bi\.e\.,?", RegexOptions.IgnoreCase)]
    private static partial Regex IeRe();

    [GeneratedRegex(@"\betc\.", RegexOptions.IgnoreCase)]
    private static partial Regex EtcRe();

    [GeneratedRegex(@"\bvs\.?(?=\s)", RegexOptions.IgnoreCase)]
    private static partial Regex VsRe();

    [GeneratedRegex(@"\bw/\s?")]
    private static partial Regex WithRe();
}
