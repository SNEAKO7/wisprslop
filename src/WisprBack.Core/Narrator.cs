using System.Text.RegularExpressions;

namespace WisprBack.Core;

/// <summary>Lower number = said first. Within a level, older first.</summary>
public enum Priority { NeedsYou = 0, Error = 1, Reply = 2, Announce = 3, Info = 4 }

public sealed record Utterance(string Text, Priority Priority, string SessionId, string Kind, Lang Lang)
{
    public DateTimeOffset Created { get; init; } = DateTimeOffset.Now;

    /// <summary>The whole reply this was said for (markdown), read on request; "" when it is not about a reply.</summary>
    public string Full { get; init; } = "";
}

/// <summary>
/// Decides what, if anything, to say for a hook event. Rules (from the plan):
/// the session you last wrote to gets a short summary of its reply (or the whole reply in "full" mode, or when you asked it
/// to explain something); other sessions get one line;
/// anything that needs you goes first; automated turns get one line; subagents stay quiet by default.
/// </summary>
public static partial class Narrator
{
    public static bool IsNeedsYou(string notificationType) => notificationType switch
    {
        "permission_prompt" or "agent_needs_input" or "elicitation_dialog" => true,
        _ => false,
    };

    /// <param name="e">The event, already applied to <paramref name="board"/>.</param>
    /// <param name="readRecap">Gets Claude's recap of the turn from a transcript path; defaults to <see cref="TranscriptRecap.Read(string)"/>.</param>
    public static Utterance? Decide(HookEvent e, SessionBoard board, Settings st, Func<string, string>? readRecap = null)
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
                    return first.Length == 0 ? null : new Utterance($"{label}: {first}", Priority.Announce, s.Id, "automated", replyLang) { Full = reply };
                }

                if (foreground && st.ReadActiveReplies)
                {
                    // You asked for an explanation: read all of it, not a summary (kind "explain" is never rewritten).
                    if (AsksToExplain(s.LastPrompt))
                    {
                        var whole = SpeechText.ForSpeech(reply, 0, replyLang);
                        return whole.Length == 0 ? null : new Utterance(whole, Priority.Reply, s.Id, "explain", replyLang) { Full = reply };
                    }
                    var transcript = e.TranscriptPath;
                    var (text, textLang) = ReplyText(reply, st, () => (readRecap ?? TranscriptRecap.Read)(transcript));
                    return text.Length == 0 ? null : new Utterance(text, Priority.Reply, s.Id, "reply", textLang) { Full = reply };
                }

                if (!st.AnnounceOtherSessions) return null;
                var line = SpeechText.FirstSentence(reply, 25, replyLang);
                if (line.Length == 0) return null;
                return new Utterance(Finished(label, line, lang), Priority.Announce, s.Id, "finished", lang) { Full = reply };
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

    /// <summary>
    /// Whether a prompt asks for an explanation ("explain this to me", "walk me through it", "help me understand",
    /// "break it down", Hinglish "samjhao" / "samjha do", Hindi "समझाओ"), so its reply is read in full.
    /// "Don't explain", "no need to explain" and "no explanation" do not count.
    /// </summary>
    public static bool AsksToExplain(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        var p = prompt.ToLowerInvariant();
        return ExplainAsk().IsMatch(p) && !NoExplain().IsMatch(p);
    }

    [GeneratedRegex(@"\bexplain\b|\bexplanation\b|\bwalk me through\b|\bhelp me understand\b|\bbreak (?:it|this|that) down\b|\bsam(?:a)?jh?a|समझा")]
    private static partial Regex ExplainAsk();

    [GeneratedRegex(@"\b(?:don['’]?t|do not|no need to|without|never|skip)\s+(?:\w+\s+){0,2}explain|\bno explanation")]
    private static partial Regex NoExplain();

    public static bool SummaryMode(Settings st) => !string.Equals(st.ReplyMode?.Trim(), "full", StringComparison.OrdinalIgnoreCase);

    /// <summary>What to say for a reply in the chat you are in: the summary, or in "full" mode the whole reply.</summary>
    public static (string Text, Lang Lang) ReplyText(string reply, Settings st, Func<string> recap)
    {
        if (SummaryMode(st)) return Summary(reply, recap, st.SummaryMaxWords > 0 ? st.SummaryMaxWords : 45);
        var lang = LanguageDetect.Detect(reply);
        return (SpeechText.ForSpeech(reply, st.MaxWords, lang), lang);
    }

    /// <summary>
    /// A short spoken summary of a reply. In order: the reply itself when it is at most <paramref name="maxWords"/> spoken
    /// words; else Claude's own recap of the turn (<paramref name="recap"/>, only asked for then); else the reply's
    /// opening sentences (<see cref="SpeechText.Lead"/>). The language is detected from the text chosen.
    /// </summary>
    public static (string Text, Lang Lang) Summary(string reply, Func<string> recap, int maxWords)
    {
        var lang = LanguageDetect.Detect(reply);
        var whole = SpeechText.ForSpeech(reply, 0, lang);
        if (SpeechText.WordCount(whole) <= maxWords) return (whole, lang);

        var r = recap().Trim();
        if (r.Length > 0)
        {
            var recapLang = LanguageDetect.Detect(r);
            // Recaps are 2-3 sentences (about 25-55 words); the cap only guards against a runaway one.
            var spoken = SpeechText.ForSpeech(r, maxWords * 2, recapLang);
            if (spoken.Length > 0) return (spoken, recapLang);
        }
        return (SpeechText.Lead(reply, maxWords, lang), lang);
    }

    private static string Finished(string label, string line, Lang lang) => lang switch
    {
        Lang.Hinglish => $"{label} ka kaam ho gaya. {line}",
        Lang.Hindi => $"{label} का काम पूरा हुआ। {line}",
        _ => $"{label} finished. {line}",
    };
}
