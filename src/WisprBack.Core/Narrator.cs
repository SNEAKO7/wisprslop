namespace WisprBack.Core;

/// <summary>Lower number = said first. Within a level, older first.</summary>
public enum Priority { NeedsYou = 0, Error = 1, Reply = 2, Announce = 3, Info = 4 }

public sealed record Utterance(string Text, Priority Priority, string SessionId, string Kind, Lang Lang)
{
    public DateTimeOffset Created { get; init; } = DateTimeOffset.Now;
}

/// <summary>
/// Decides what, if anything, to say for a hook event. Rules (from the plan):
/// the session you last wrote to gets its whole reply read; other sessions get one line;
/// anything that needs you goes first; automated turns get one line; subagents stay quiet by default.
/// </summary>
public static class Narrator
{
    public static bool IsNeedsYou(string notificationType) => notificationType switch
    {
        "permission_prompt" or "agent_needs_input" or "elicitation_dialog" => true,
        _ => false,
    };

    /// <param name="e">The event, already applied to <paramref name="board"/>.</param>
    public static Utterance? Decide(HookEvent e, SessionBoard board, Settings st)
    {
        var s = board.Get(e.SessionId.Length > 0 ? e.SessionId : "unknown");
        if (s is null) return null;
        var label = SessionBoard.Spoken(s.Label);
        var lang = s.Lang;

        switch (e.Event)
        {
            case "Stop":
            {
                var reply = e.Reply.Trim();
                if (reply.Length == 0 || reply.Equals("(silence)", StringComparison.OrdinalIgnoreCase)) return null;

                // Stop can repeat for the same text (resume, compaction); say each reply once.
                var key = reply.Length + ":" + reply.GetHashCode();
                if (key == s.LastSpokenReplyKey) return null;
                s.LastSpokenReplyKey = key;

                var replyLang = LanguageDetect.Detect(reply);
                var foreground = board.Foreground?.Id == s.Id;

                if (s.LastPromptAutomated)
                {
                    if (!st.AnnounceAutomatedTurns) return null;
                    var first = SpeechText.FirstSentence(reply, 30, replyLang);
                    return first.Length == 0 ? null : new Utterance($"{label}: {first}", Priority.Announce, s.Id, "automated", replyLang);
                }

                if (foreground && st.ReadActiveReplies)
                {
                    var text = SpeechText.ForSpeech(reply, st.MaxWords, replyLang);
                    return text.Length == 0 ? null : new Utterance(text, Priority.Reply, s.Id, "reply", replyLang);
                }

                if (!st.AnnounceOtherSessions) return null;
                var line = SpeechText.FirstSentence(reply, 25, replyLang);
                if (line.Length == 0) return null;
                return new Utterance(Finished(label, line, lang), Priority.Announce, s.Id, "finished", lang);
            }

            case "StopFailure":
            {
                var err = e.Error.Replace('_', ' ');
                var text = lang switch
                {
                    Lang.Hinglish => $"{label} mein error aaya: {err}.",
                    Lang.Hindi => $"{label} में एरर आया: {err}।",
                    _ => $"{label} stopped with an error: {err}.",
                };
                return new Utterance(text, Priority.Error, s.Id, "error", lang);
            }

            case "Notification" when IsNeedsYou(e.NotificationType):
            {
                if (!st.AnnounceNeedsYou) return null;
                var msg = SpeechText.ForSpeech(e.Message.Length > 0 ? e.Message : "Claude is waiting for you", 40, lang);
                var text = lang switch
                {
                    Lang.Hinglish => $"{label} ko tumhara input chahiye. {msg}",
                    Lang.Hindi => $"{label} को आपका जवाब चाहिए। {msg}",
                    _ => $"{label} needs you. {msg}",
                };
                return new Utterance(text, Priority.NeedsYou, s.Id, "needs-you", lang);
            }

            case "SubagentStop":
            {
                if (!st.AnnounceSubagents || e.Reply.Length == 0) return null;
                var who = e.AgentType.Length > 0 ? SessionBoard.Spoken(e.AgentType) : "A subagent";
                var line = SpeechText.FirstSentence(e.Reply, 20);
                return new Utterance($"{who} agent finished: {line}", Priority.Info, s.Id, "subagent", Lang.English);
            }
        }
        return null;
    }

    private static string Finished(string label, string line, Lang lang) => lang switch
    {
        Lang.Hinglish => $"{label} ka kaam ho gaya. {line}",
        Lang.Hindi => $"{label} का काम पूरा हुआ। {line}",
        _ => $"{label} finished. {line}",
    };
}
