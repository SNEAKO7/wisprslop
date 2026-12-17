using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using WisprBack.Core;

namespace WisprSlop.TalkBack;

/// <summary>
/// Voice control on the same local model: picks ONE action for a spoken command, given the window in front as text
/// (its title and the controls Windows' accessibility interface lists, the way screen readers see it). Text instead of
/// screenshots keeps it fast and exact on a small model; llama.cpp holds the answer to a JSON schema, so the model
/// cannot ramble or name an action that does not exist.
/// </summary>
public sealed partial class SpokenRewriter
{
    private const string CommandPrompt =
        """
        You control a Windows PC for the user. Pick the ONE action that does what they said. Below the command is the window in front: its title, then its controls, numbered.
        open: start an app. target = the app's name, e.g. "Google Chrome", "Notepad", "Settings".
        switch: bring an open app to the front. target = its name.
        click: click a control. target = its number from the list.
        type: type text. target = the number of the box from the list, or "" for where the cursor is. text = exactly the words to type.
        key: press keys. text = the keys: select all "ctrl+a", copy "ctrl+c", paste "ctrl+v", undo "ctrl+z", save "ctrl+s", find "ctrl+f", new tab "ctrl+t", close tab "ctrl+w", enter "enter", screenshot "win+shift+s".
        search: search the web. text = the search words.
        system: target = volume_up, volume_down, mute, lock, minimize, maximize or show_desktop.
        read: read the window in front aloud.
        describe: turn the screen or a copied screenshot into text for an AI chat. target = "clipboard" for a copied screenshot or image, else "screen".
        none: nothing fits. text = a few words saying why.
        Use only numbers from the list. Never add words the user did not say. text is "" except for type, key, search and none. You never describe or read anything yourself: the describe and read actions do that.
        """;

    private static readonly (string Said, string Screen, string Answer)[] CommandExamples =
    [
        ("open chrome", "Window: Inbox (Outlook)\n1 button \"New mail\"",
         """{"action":"open","target":"Google Chrome","text":""}"""),
        ("click send", "Window: Chat (Slack)\n1 edit \"Message\" (cursor here)\n2 button \"Send\"\n3 button \"Attach\"",
         """{"action":"click","target":"2","text":""}"""),
        ("search for flights to Goa in the search box", "Window: Travel (Google Chrome)\n1 edit \"Search\"\n2 button \"Go\"",
         """{"action":"type","target":"1","text":"flights to Goa"}"""),
        ("turn the volume down", "Window: Spotify (Spotify)",
         """{"action":"system","target":"volume_down","text":""}"""),
        ("save this", "Window: notes.txt (Notepad)\n1 edit \"Text editor\" (cursor here)",
         """{"action":"key","target":"","text":"ctrl+s"}"""),
        ("describe this screenshot for claude", "Window: Claude (Claude)\n1 edit \"Reply\" (cursor here)",
         """{"action":"describe","target":"clipboard","text":""}"""),
        ("select everything", "Window: report.docx (Word)\n1 document \"Page 1\" (cursor here)\n2 button \"Bold\"",
         """{"action":"key","target":"","text":"ctrl+a"}"""),
        ("hit enter", "Window: Chat (WhatsApp)\n1 edit \"Type a message\" (cursor here)",
         """{"action":"key","target":"","text":"enter"}"""),
    ];

    private static readonly JsonObject CommandSchema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["action"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("open", "switch", "click", "type", "key", "search", "system", "read", "describe", "none"),
            },
            ["target"] = new JsonObject { ["type"] = "string", ["maxLength"] = 40 },
            ["text"] = new JsonObject { ["type"] = "string", ["maxLength"] = 300 },
        },
        ["required"] = new JsonArray("action", "target", "text"),
    };

    /// <summary>The model's action as JSON (action, target, text), or null when it is missing or not ready in time. Never throws.</summary>
    public async Task<string?> ChooseActionAsync(string command, string screen, TimeSpan limit, CancellationToken ct = default)
    {
        var said = (command ?? "").Trim();
        if (_disposed || said.Length == 0 || !Available) return null;

        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        Interlocked.Increment(ref _inFlight);
        try
        {
            if (!await EnsureStarted().WaitAsync(cts.Token).ConfigureAwait(false)) return null;
            while (BusySafe()) await Task.Delay(50, cts.Token).ConfigureAwait(false);

            var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = CommandPrompt } };
            foreach (var (s, scr, a) in CommandExamples)
            {
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = $"Command: {s}\n{scr}" });
                messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = a });
            }
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = $"Command: {said}\n{screen}" });
            var body = new JsonObject
            {
                ["messages"] = messages, ["temperature"] = 0, ["top_k"] = 1, ["max_tokens"] = 120, ["cache_prompt"] = true,
                ["response_format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject { ["schema"] = CommandSchema.DeepClone() },
                },
            };
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync($"http://127.0.0.1:{_port}/v1/chat/completions", content, cts.Token).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"llama-server answered {(int)resp.StatusCode}: {Short(json)}");
            var answer = JsonNode.Parse(json)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "";
            Log.Info($"Voice command chosen in {sw.ElapsedMilliseconds} ms: {Short(answer)}");
            return answer;
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested) Log.Info($"Voice command skipped: model not ready within {limit.TotalSeconds:0.#} s");
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("Voice command failed", ex);
            return null;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
            Touch();
        }
    }
}
