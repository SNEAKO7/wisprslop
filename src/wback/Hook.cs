using System.Text;
using System.Text.Json.Nodes;
using WisprBack.Core;

namespace WisprBack.Cli;

/// <summary>
/// The hook entry point. Claude Code starts it for each event with the event JSON on stdin.
/// It logs the event, tells the tray app (if running), and for prompts written in Hindi or Hinglish
/// prints one line of context asking Claude to answer in the same language. Always exits 0:
/// a broken voice app must never block or fail a Claude turn.
/// </summary>
internal static class Hook
{
    public static int Run()
    {
        try
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            var json = stdin.ReadToEnd();
            var e = HookEvent.FromClaude(json);
            if (e is null) return 0;
            e.Label = SessionLabel.For(e.Cwd, e.Title);

            // Language mirroring first: Claude is waiting on this process for UserPromptSubmit.
            if (e.IsHumanPrompt)
            {
                var settings = Settings.Load();
                if (settings.MirrorLanguage && LanguageDetect.ReplyInstruction(LanguageDetect.Detect(e.Prompt)) is { } instruction)
                {
                    var output = new JsonObject
                    {
                        ["hookSpecificOutput"] = new JsonObject
                        {
                            ["hookEventName"] = "UserPromptSubmit",
                            ["additionalContext"] = instruction,
                        },
                    };
                    Console.Out.Write(output.ToJsonString());
                    Console.Out.Flush();
                }
            }

            try { EventLog.Append(e); }
            catch (Exception ex) { Log.Error("Event log append failed", ex); }

            PipeClient.Send("hook", rawEvent: e.ToLogLine(maxText: 60000));
        }
        catch (Exception ex)
        {
            Log.Error("Hook failed", ex);
        }
        return 0;
    }
}
