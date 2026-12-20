using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using WisprBack.Core;

namespace WisprSlop.TalkBack;

/// <summary>
/// Goal mode for voice control: when one action only started what was said ("play bollywood hits on Spotify" opened
/// Spotify), the local model sees the new screen, the goal and the steps already done, and picks the next action, or
/// "done". The see-act loop is the idea of OpenSky (github.com/Abhishek764/opensky) and Freefall
/// (github.com/walidboulanouar/freefall), both MIT; here it runs on the same small local model and screen text.
/// </summary>
public sealed partial class SpokenRewriter
{
    private const string GoalRules =
        """

        Now you work toward a GOAL in steps. You get the screen, the goal, and the steps already done. Pick the ONE next action.
        done: the goal is reached, or the next step would send, post, buy, pay or delete something the user must check first. text = a few words saying what is ready.
        Never repeat a step that is already done. Never click a control the goal does not need. If nothing on screen helps, answer none.
        """;

    private static readonly (string Goal, string Done, string Screen, string Answer)[] GoalExamples =
    [
        ("play bollywood hits on spotify", "1. open Spotify", "Window: Spotify (Spotify)\n1 button \"Home\"\n2 edit \"What do you want to play?\"\n3 listitem \"Liked Songs\"\n4 listitem \"Bollywood Hits\"",
         """{"action":"click","target":"4","text":""}"""),
        ("play bollywood hits on spotify", "1. open Spotify\n2. click \"Bollywood Hits\"", "Window: Bollywood Hits (Spotify)\n1 button \"Home\"\n2 button \"Play Bollywood Hits\"\n3 button \"Pause\"",
         """{"action":"done","target":"","text":"Playing Bollywood Hits"}"""),
        ("write a shopping list in notepad: milk, eggs, bread", "1. open Notepad", "Window: Untitled - Notepad (Notepad)\n1 menuitem \"File\"\n2 document \"Text editor\" (cursor here)",
         """{"action":"type","target":"2","text":"milk, eggs, bread"}"""),
        ("email priya that I'll be late", "1. open mail.google.com\n2. click \"Compose\"\n3. type \"priya\" in \"To recipients\"\n4. type \"I'll be late\" in \"Message Body\"",
         "Window: Inbox - Gmail (chrome)\n1 edit \"To recipients\"\n2 edit \"Subject\"\n3 edit \"Message Body\"\n4 button \"Send\"",
         """{"action":"done","target":"","text":"Email ready, check it and press Send"}"""),
    ];

    private static JsonArray GoalMessages(string goal, string done, string screen)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = CommandPrompt + GoalRules } };
        foreach (var (g, d, scr, a) in GoalExamples)
        {
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = $"{scr}\nGoal: {g}\nDone so far:\n{d}\nNext action?" });
            messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = a });
        }
        messages.Add(new JsonObject { ["role"] = "user", ["content"] = $"{screen}\nGoal: {goal}\nDone so far:\n{done}\nNext action?" });
        return messages;
    }

    /// <summary>
    /// The next action toward <paramref name="goal"/> as JSON (action, target, text), "done" included, or null when the
    /// model is missing or not ready in time. <paramref name="done"/> lists the steps taken, one per line. Never throws.
    /// </summary>
    public async Task<string?> ChooseNextAsync(string goal, string done, string screen, TimeSpan limit, CancellationToken ct = default)
    {
        goal = (goal ?? "").Trim();
        if (_disposed || goal.Length == 0 || !Available) return null;
        screen = FitScreen(screen ?? "");

        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        Interlocked.Increment(ref _inFlight);
        try
        {
            if (!await EnsureStarted().WaitAsync(cts.Token).ConfigureAwait(false)) return null;
            while (BusySafe()) await Task.Delay(50, cts.Token).ConfigureAwait(false);

            var body = new JsonObject
            {
                ["messages"] = GoalMessages(goal, done, screen), ["temperature"] = 0, ["top_k"] = 1, ["max_tokens"] = 120, ["cache_prompt"] = true,
                ["response_format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject { ["schema"] = CommandSchemaFor(screen, goal: true) },
                },
            };
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync($"http://127.0.0.1:{_port}/v1/chat/completions", content, cts.Token).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"llama-server answered {(int)resp.StatusCode}: {Short(json)}");
            var answer = JsonNode.Parse(json)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "";
            Log.Info($"Goal step chosen in {sw.ElapsedMilliseconds} ms: {Short(answer)}");
            return answer;
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested) Log.Info($"Goal step skipped: model not ready within {limit.TotalSeconds:0.#} s");
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("Goal step failed", ex);
            return null;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
            Touch();
        }
    }
}
