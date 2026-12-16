using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WisprBack.Core;

/// <summary>
/// One Claude Code hook event, reduced to the fields Wispr Back uses.
/// Parsed from the JSON Claude writes to a hook's stdin, and stored one per line in the event log.
/// </summary>
public sealed class HookEvent
{
    public string Event { get; set; } = "";
    public DateTimeOffset Ts { get; set; } = DateTimeOffset.Now;
    public string SessionId { get; set; } = "";
    public string Cwd { get; set; } = "";
    public string TranscriptPath { get; set; } = "";
    public string Title { get; set; } = "";
    public string Label { get; set; } = "";
    public string Prompt { get; set; } = "";
    public string Reply { get; set; } = "";
    public string NotificationType { get; set; } = "";
    public string Message { get; set; } = "";
    public string Error { get; set; } = "";
    public string AgentType { get; set; } = "";
    public string AgentId { get; set; } = "";
    public string Source { get; set; } = "";
    public string Reason { get; set; } = "";

    /// <summary>A prompt Claude Code injected (task notification, scheduled run), not typed or dictated.</summary>
    public bool Automated { get; set; }

    public bool IsHumanPrompt => Event == "UserPromptSubmit" && !Automated;

    /// <summary>Parses the JSON Claude Code sends to a hook. Returns null for anything that is not a hook payload.</summary>
    public static HookEvent? FromClaude(string json)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
        if (o is null) return null;

        var e = new HookEvent
        {
            Event = Str(o, "hook_event_name"),
            SessionId = Str(o, "session_id"),
            Cwd = Str(o, "cwd"),
            TranscriptPath = Str(o, "transcript_path"),
            Title = Str(o, "session_title"),
            Prompt = Str(o, "prompt"),
            Reply = Str(o, "last_assistant_message"),
            NotificationType = Str(o, "notification_type"),
            Message = Str(o, "message"),
            Error = Str(o, "error"),
            AgentType = Str(o, "agent_type"),
            AgentId = Str(o, "agent_id"),
            Source = Str(o, "source"),
            Reason = Str(o, "reason"),
        };
        if (e.Event.Length == 0) return null;
        if (e.Message.Length == 0 && e.Event == "Notification") e.Message = Str(o, "title");
        e.Automated = e.Event == "UserPromptSubmit" && IsAutomatedPrompt(e.Prompt);
        return e;
    }

    /// <summary>
    /// Claude Code also fires UserPromptSubmit for prompts it writes itself: task notifications,
    /// side-session reports, scheduled runs. Those all arrive wrapped in a tag such as &lt;task-notification&gt;.
    /// </summary>
    public static bool IsAutomatedPrompt(string prompt)
    {
        var p = prompt.TrimStart();
        return p.Length > 1 && p[0] == '<' && (char.IsLetter(p[1]) || p[1] == '!');
    }

    public string ToLogLine(int maxText = 4000)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("ts", Ts.ToString("o"));
            w.WriteString("ev", Event);
            Put(w, "sid", SessionId);
            Put(w, "cwd", Cwd);
            Put(w, "tp", TranscriptPath);
            Put(w, "title", Title);
            Put(w, "label", Label);
            Put(w, "prompt", Cap(Prompt, maxText));
            Put(w, "reply", Cap(Reply, maxText));
            Put(w, "ntype", NotificationType);
            Put(w, "msg", Cap(Message, 1000));
            Put(w, "err", Cap(Error, 1000));
            Put(w, "agent", AgentType);
            Put(w, "aid", AgentId);
            Put(w, "src", Source);
            Put(w, "reason", Reason);
            if (Automated) w.WriteBoolean("auto", true);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static HookEvent? FromLogLine(string line)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { return null; }
        if (o is null) return null;

        var e = new HookEvent
        {
            Event = Str(o, "ev"),
            SessionId = Str(o, "sid"),
            Cwd = Str(o, "cwd"),
            TranscriptPath = Str(o, "tp"),
            Title = Str(o, "title"),
            Label = Str(o, "label"),
            Prompt = Str(o, "prompt"),
            Reply = Str(o, "reply"),
            NotificationType = Str(o, "ntype"),
            Message = Str(o, "msg"),
            Error = Str(o, "err"),
            AgentType = Str(o, "agent"),
            AgentId = Str(o, "aid"),
            Source = Str(o, "src"),
            Reason = Str(o, "reason"),
            Automated = o["auto"] is JsonValue v && v.TryGetValue<bool>(out var b) && b,
        };
        if (!DateTimeOffset.TryParse(Str(o, "ts"), out var ts)) return null;
        e.Ts = ts;
        return e.Event.Length == 0 ? null : e;
    }

    private static string Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static void Put(Utf8JsonWriter w, string key, string value)
    {
        if (value.Length > 0) w.WriteString(key, value);
    }

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max] + " …";
}
