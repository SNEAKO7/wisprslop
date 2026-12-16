using System.Text;

namespace WisprBack.Core;

public enum SessionState { Idle, Working, Finished, NeedsYou, Error, Ended }

public sealed class SessionInfo
{
    public string Id { get; init; } = "";
    public string Label { get; set; } = "Claude";
    public string Cwd { get; set; } = "";
    public string Title { get; set; } = "";
    public SessionState State { get; set; } = SessionState.Idle;
    public DateTimeOffset StateSince { get; set; }
    public DateTimeOffset LastActivity { get; set; }
    public DateTimeOffset LastHumanPrompt { get; set; }
    public bool LastPromptAutomated { get; set; }
    public string LastPrompt { get; set; } = "";
    public Lang Lang { get; set; } = Lang.English;
    public string LastReply { get; set; } = "";
    public DateTimeOffset LastReplyAt { get; set; }
    public string NeedsYouMessage { get; set; } = "";
    public string LastError { get; set; } = "";
    public int Prompts { get; set; }
    public int Replies { get; set; }
    public int SubagentsFinished { get; set; }
    public string LastSpokenReplyKey { get; set; } = "";
}

/// <summary>
/// What every Claude session is doing, rebuilt from hook events. Single-threaded: callers serialize access.
/// </summary>
public sealed class SessionBoard
{
    private readonly Dictionary<string, SessionInfo> _sessions = new();

    public IReadOnlyCollection<SessionInfo> All => _sessions.Values;

    public SessionInfo? Get(string id) => _sessions.GetValueOrDefault(id);

    public SessionInfo Apply(HookEvent e)
    {
        var id = e.SessionId.Length > 0 ? e.SessionId : "unknown";
        if (!_sessions.TryGetValue(id, out var s))
        {
            s = new SessionInfo { Id = id, StateSince = e.Ts };
            _sessions[id] = s;
        }

        if (e.Cwd.Length > 0) s.Cwd = e.Cwd;
        if (e.Title.Length > 0) s.Title = e.Title;
        if (e.Label.Length > 0) s.Label = e.Label;
        else if (s.Label == "Claude" && s.Cwd.Length > 0) s.Label = SessionLabel.For(s.Cwd, s.Title);
        s.LastActivity = e.Ts;

        switch (e.Event)
        {
            case "SessionStart":
                if (s.State == SessionState.Ended) Set(s, SessionState.Idle, e.Ts);
                break;
            case "UserPromptSubmit":
                Set(s, SessionState.Working, e.Ts);
                s.NeedsYouMessage = "";
                s.LastPromptAutomated = e.Automated;
                if (!e.Automated)
                {
                    s.LastHumanPrompt = e.Ts;
                    s.LastPrompt = e.Prompt;
                    s.Lang = LanguageDetect.Detect(e.Prompt);
                    s.Prompts++;
                }
                break;
            case "Stop":
                Set(s, SessionState.Finished, e.Ts);
                s.NeedsYouMessage = "";
                if (e.Reply.Length > 0)
                {
                    s.LastReply = e.Reply;
                    s.LastReplyAt = e.Ts;
                    s.Replies++;
                }
                break;
            case "StopFailure":
                Set(s, SessionState.Error, e.Ts);
                s.LastError = e.Error.Length > 0 ? e.Error : "unknown error";
                break;
            case "Notification" when Narrator.IsNeedsYou(e.NotificationType):
                Set(s, SessionState.NeedsYou, e.Ts);
                s.NeedsYouMessage = e.Message;
                break;
            case "SubagentStop":
                s.SubagentsFinished++;
                break;
            case "SessionEnd":
                Set(s, SessionState.Ended, e.Ts);
                break;
        }
        return s;
    }

    private static void Set(SessionInfo s, SessionState state, DateTimeOffset ts)
    {
        if (s.State != state) s.StateSince = ts;
        s.State = state;
    }

    /// <summary>The session you last typed or dictated into. Its replies are read in full.</summary>
    public SessionInfo? Foreground =>
        _sessions.Values.Where(s => s.LastHumanPrompt > DateTimeOffset.MinValue).MaxBy(s => s.LastHumanPrompt);

    /// <summary>Language of the most recent human prompt anywhere, for status lines.</summary>
    public Lang CurrentLang => Foreground?.Lang ?? Lang.English;

    /// <summary>Spoken status of every session active in the last 12 hours, most urgent first.</summary>
    public string StatusSpeech(DateTimeOffset now, Lang lang)
    {
        var recent = _sessions.Values
            .Where(s => s.State != SessionState.Ended && now - s.LastActivity < TimeSpan.FromHours(12))
            .OrderBy(s => Rank(s.State))
            .ThenByDescending(s => s.LastActivity)
            .ToList();

        if (recent.Count == 0)
            return lang switch
            {
                Lang.Hinglish => "Abhi koi session nahi chal raha.",
                Lang.Hindi => "अभी कोई सेशन नहीं चल रहा।",
                _ => "Nothing is running right now.",
            };

        var sb = new StringBuilder();
        sb.Append(lang switch
        {
            Lang.Hinglish => recent.Count == 1 ? "Ek session hai. " : $"{recent.Count} sessions hain. ",
            Lang.Hindi => recent.Count == 1 ? "एक सेशन है। " : $"{recent.Count} सेशन हैं। ",
            _ => recent.Count == 1 ? "One session. " : $"{recent.Count} sessions. ",
        });

        foreach (var s in recent.Take(8))
        {
            var label = Spoken(s.Label);
            var ago = Ago(now - s.StateSince, lang);
            var line = s.State switch
            {
                SessionState.NeedsYou => lang switch
                {
                    Lang.Hinglish => $"{label} ko tumhara input chahiye: {Short(s.NeedsYouMessage)}",
                    Lang.Hindi => $"{label} को आपका जवाब चाहिए: {Short(s.NeedsYouMessage)}",
                    _ => $"{label} needs you: {Short(s.NeedsYouMessage)}",
                },
                SessionState.Error => lang switch
                {
                    Lang.Hinglish => $"{label} mein error aaya, {ago}",
                    Lang.Hindi => $"{label} में एरर आया, {ago}",
                    _ => $"{label} hit an error {ago}",
                },
                SessionState.Working => lang switch
                {
                    Lang.Hinglish => $"{label} pe kaam chal raha hai, {ago} se",
                    Lang.Hindi => $"{label} पर काम चल रहा है, {ago} से",
                    _ => $"{label} is working, started {ago}",
                },
                SessionState.Finished => lang switch
                {
                    Lang.Hinglish => $"{label} {ago} khatam hua: {SpeechText.FirstSentence(s.LastReply, 20, lang)}",
                    Lang.Hindi => $"{label} {ago} पूरा हुआ: {SpeechText.FirstSentence(s.LastReply, 20, lang)}",
                    _ => $"{label} finished {ago}: {SpeechText.FirstSentence(s.LastReply, 20, lang)}",
                },
                _ => lang switch
                {
                    Lang.Hinglish => $"{label} idle hai",
                    Lang.Hindi => $"{label} खाली है",
                    _ => $"{label} is idle",
                },
            };
            line = line.TrimEnd(' ', ':', '.');
            sb.Append(line).Append(lang == Lang.Hindi ? "। " : ". ");
        }
        if (recent.Count > 8)
            sb.Append(lang == Lang.English ? $"And {recent.Count - 8} more." : $"Aur {recent.Count - 8} aur.");
        return sb.ToString().Trim();
    }

    private static int Rank(SessionState s) => s switch
    {
        SessionState.NeedsYou => 0,
        SessionState.Error => 1,
        SessionState.Working => 2,
        SessionState.Finished => 3,
        _ => 4,
    };

    /// <summary>"wispr-back" → "wispr back", so the voice says it as words.</summary>
    public static string Spoken(string label) => label.Replace('-', ' ').Replace('_', ' ').Trim();

    private static string Short(string message)
    {
        var spoken = SpeechText.ForSpeech(message);
        var words = spoken.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length <= 20 ? spoken : string.Join(' ', words.Take(20));
    }

    public static string Ago(TimeSpan t, Lang lang)
    {
        var minutes = (int)Math.Round(t.TotalMinutes);
        if (lang == Lang.English)
        {
            if (minutes < 1) return "just now";
            if (minutes < 60) return minutes == 1 ? "a minute ago" : $"{minutes} minutes ago";
            var hours = (int)Math.Round(t.TotalHours);
            return hours == 1 ? "an hour ago" : $"{hours} hours ago";
        }
        if (lang == Lang.Hinglish)
        {
            if (minutes < 1) return "abhi abhi";
            if (minutes < 60) return $"{minutes} minute pehle";
            return $"{(int)Math.Round(t.TotalHours)} ghante pehle";
        }
        if (minutes < 1) return "अभी अभी";
        if (minutes < 60) return $"{NumberWords.Integer(minutes)} मिनट पहले";
        return $"{NumberWords.Integer((int)Math.Round(t.TotalHours))} घंटे पहले";
    }
}
