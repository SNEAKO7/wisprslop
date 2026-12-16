using System.Text;
using System.Text.RegularExpressions;

namespace WisprBack.Core;

/// <summary>
/// A compact, plain-text account of what every Claude session did since a given time: what was asked,
/// how each ended, what still needs you. Claude reads it (catch-up skill) and briefs you from it.
/// </summary>
public static partial class Digest
{
    public static string Build(IEnumerable<HookEvent> events, DateTimeOffset since, DateTimeOffset now, int maxChars = 14000)
    {
        var board = new SessionBoard();
        var prompts = new Dictionary<string, List<(DateTimeOffset Ts, string Text)>>();
        var subagents = new Dictionary<string, List<string>>();

        foreach (var e in events.Where(e => e.Ts >= since).OrderBy(e => e.Ts))
        {
            var s = board.Apply(e);
            if (e.IsHumanPrompt)
            {
                if (!prompts.TryGetValue(s.Id, out var list)) prompts[s.Id] = list = [];
                list.Add((e.Ts, e.Prompt));
            }
            if (e.Event == "SubagentStop" && e.Reply.Length > 0)
            {
                if (!subagents.TryGetValue(s.Id, out var list)) subagents[s.Id] = list = [];
                list.Add($"{(e.AgentType.Length > 0 ? e.AgentType : "subagent")}: {Flatten(e.Reply, 160)}");
            }
        }

        var sessions = board.All
            .Where(s => s.Prompts > 0 || s.Replies > 0 || s.State is SessionState.NeedsYou or SessionState.Error)
            .OrderBy(s => s.State switch { SessionState.NeedsYou => 0, SessionState.Error => 1, SessionState.Working => 2, _ => 3 })
            .ThenByDescending(s => s.LastActivity)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"Claude sessions active since {since.LocalDateTime:yyyy-MM-dd HH:mm} (now {now.LocalDateTime:HH:mm}): {sessions.Count}.");
        sb.AppendLine("State is as of the last hook event; 'working' means no Stop event has arrived since the last prompt.");
        sb.AppendLine();

        foreach (var s in sessions)
        {
            var block = new StringBuilder();
            block.AppendLine($"## {s.Label} [{s.State.ToString().ToLowerInvariant()} since {s.StateSince.LocalDateTime:HH:mm}]");
            if (s.Cwd.Length > 0) block.AppendLine($"folder: {s.Cwd}");
            block.AppendLine($"session: {s.Id}  prompts: {s.Prompts}  replies: {s.Replies}  subagents finished: {s.SubagentsFinished}");
            if (s.State == SessionState.NeedsYou) block.AppendLine($"NEEDS YOU: {Flatten(s.NeedsYouMessage, 300)}");
            if (s.State == SessionState.Error) block.AppendLine($"ERROR: {Flatten(s.LastError, 300)}");

            if (prompts.TryGetValue(s.Id, out var asked))
            {
                block.AppendLine("asked:");
                foreach (var (ts, text) in asked.TakeLast(5))
                    block.AppendLine($"- {ts.LocalDateTime:HH:mm} {Flatten(text, 240)}");
            }
            if (s.LastReply.Length > 0)
                block.AppendLine($"last reply ({s.LastReplyAt.LocalDateTime:HH:mm}): {Flatten(s.LastReply, 900)}");
            if (subagents.TryGetValue(s.Id, out var subs))
                foreach (var line in subs.TakeLast(3)) block.AppendLine($"- {line}");
            block.AppendLine();

            if (sb.Length + block.Length > maxChars)
            {
                sb.AppendLine($"(Stopped here: {sessions.Count - sessions.IndexOf(s)} more sessions did not fit.)");
                break;
            }
            sb.Append(block);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>"2h", "30m", "1d", "today", or an ISO time.</summary>
    public static DateTimeOffset ParseSince(string? value, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(value)) return now.AddHours(-24);
        var v = value.Trim().ToLowerInvariant();
        if (v == "today") return new DateTimeOffset(now.LocalDateTime.Date, now.Offset);
        var m = SpanRe().Match(v);
        if (m.Success)
        {
            var n = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            return m.Groups[2].Value switch
            {
                "m" => now.AddMinutes(-n),
                "h" => now.AddHours(-n),
                _ => now.AddDays(-n),
            };
        }
        return DateTimeOffset.TryParse(value, out var t) ? t : now.AddHours(-24);
    }

    /// <summary>One line, no markdown noise, capped.</summary>
    private static string Flatten(string s, int max)
    {
        var t = FenceRe().Replace(s, " [code] ");
        t = SpaceRe().Replace(t, " ").Trim();
        return t.Length <= max ? t : t[..max] + " …";
    }

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)\s*([mhd])$")]
    private static partial Regex SpanRe();

    [GeneratedRegex(@"```[\s\S]*?(```|$)")]
    private static partial Regex FenceRe();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRe();
}
