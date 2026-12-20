using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
        You control a Windows PC for the user. Pick the ONE action that does what they said. You get the window in front (its title, then its controls, numbered), then their command.
        open: start an app. target = the app's name, e.g. "Google Chrome", "Notepad", "Settings".
        switch: bring an open app to the front. target = its name.
        navigate: open a website. target = its address, e.g. "youtube.com". text = the browser if they named one, e.g. "comet", "chrome", "edge", else "".
        click: click a control. target = its number from the list.
        type: type text. target = the number of the box from the list, or "" for where the cursor is. text = exactly the words to type.
        key: press keys. text = the keys: select all "ctrl+a", copy "ctrl+c", paste "ctrl+v", undo "ctrl+z", save "ctrl+s", find "ctrl+f", new tab "ctrl+t", close tab "ctrl+w", enter "enter", screenshot "win+shift+s".
        search: search the web. text = the search words.
        system: target = volume_up, volume_down, mute, play_pause, next_track, prev_track, lock, minimize, maximize or show_desktop.
        read: read the window in front aloud.
        describe: turn the screen or a copied screenshot into text for an AI chat. target = "clipboard" for a copied screenshot or image, else "screen".
        none: nothing fits. text = a few words saying why.
        Use only numbers from the list. Never add words the user did not say. text is "" except for type, key, search, navigate and none. You never describe or read anything yourself: the describe and read actions do that.
        """;

    private static readonly (string Said, string Screen, string Answer)[] CommandExamples =
    [
        ("open chrome", "Window: Inbox (Outlook)\n1 button \"New mail\"",
         """{"action":"open","target":"Google Chrome","text":""}"""),
        ("open youtube in comet", "Window: Inbox (Outlook)\n1 button \"New mail\"",
         """{"action":"navigate","target":"youtube.com","text":"comet"}"""),
        ("click sign in", "Window: GitHub - Comet (comet)\n1 hyperlink \"Sign in\"\n2 edit \"Search GitHub\"\n3 edit \"Address and search bar\"",
         """{"action":"click","target":"1","text":""}"""),
        ("type hello in the search box", "Window: YouTube - Google Chrome (chrome)\n1 combobox \"Search\"\n2 button \"Search\"\n3 edit \"Address and search bar\"",
         """{"action":"type","target":"1","text":"hello"}"""),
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

    private static readonly string[] SystemTargets =
        ["volume_up", "volume_down", "mute", "play_pause", "next_track", "prev_track", "lock", "minimize", "maximize", "show_desktop"];

    /// <summary>
    /// The answer's shape for this screen: click and type can only name a control number that is on it, system and
    /// describe only their fixed values, and text is "" where the action takes none. llama.cpp turns it into a grammar
    /// per request.
    /// </summary>
    private static JsonObject CommandSchemaFor(string screen, bool goal = false)
    {
        var ids = ControlIds().Matches(screen).Select(m => m.Groups[1].Value).Distinct().ToList();
        var anyOf = new JsonArray
        {
            Branch(["open", "switch"], Str(40), Empty()),
            Branch(["navigate"], Str(80), Str(20)),
            Branch(["type"], OneOf(["", .. ids]), Str(300)),
            Branch(["key", "search", "none"], Empty(), Str(300)),
            Branch(["system"], OneOf(SystemTargets), Empty()),
            Branch(["describe"], OneOf(["clipboard", "screen"]), Empty()),
            Branch(["read"], Empty(), Empty()),
        };
        if (ids.Count > 0) anyOf.Add(Branch(["click"], OneOf(ids), Empty()));
        if (goal) anyOf.Add(Branch(["done"], Empty(), Str(120)));
        return new JsonObject { ["anyOf"] = anyOf };

        static JsonObject Branch(string[] actions, JsonObject target, JsonObject text) => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["action"] = OneOf(actions), ["target"] = target, ["text"] = text },
            ["required"] = new JsonArray("action", "target", "text"),
            ["additionalProperties"] = false,
        };
        static JsonObject OneOf(IEnumerable<string> values) => new() { ["enum"] = new JsonArray(values.Select(v => (JsonNode?)v).ToArray()) };
        static JsonObject Str(int max) => new() { ["type"] = "string", ["maxLength"] = max };
        static JsonObject Empty() => new() { ["const"] = "" };
    }

    // The 2048-token context holds the rules and examples (~970 tokens), the screen and a 120-token answer: a 50-control
    // screen is ~520 tokens, but long names can double that. Past this, the last controls are left out (every line keeps
    // its own number, so the rest stay right).
    private const int MaxScreenChars = 3000;

    private static string FitScreen(string screen)
    {
        if (screen.Length <= MaxScreenChars) return screen;
        var cut = screen.LastIndexOf('\n', MaxScreenChars);
        return cut > 0 ? screen[..cut] : screen[..MaxScreenChars];
    }

    // "12 button "Send"" -> 12: the numbered control lines of UiScreen.Describe().
    [GeneratedRegex(@"^(\d+) ", RegexOptions.Multiline)]
    private static partial Regex ControlIds();

    /// <summary>
    /// The chat for the model, fixed part first (rules, examples), then the screen, then the command last: llama.cpp's
    /// prompt cache keeps the longest common start, so after <see cref="PrimeAsync"/> only the command's words are new.
    /// <paramref name="said"/> null: everything up to the command, for priming.
    /// </summary>
    private static JsonArray CommandMessages(string screen, string? said)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = CommandPrompt } };
        foreach (var (s, scr, a) in CommandExamples)
        {
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = $"{scr}\nCommand: {s}" });
            messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = a });
        }
        messages.Add(new JsonObject { ["role"] = "user", ["content"] = said is null ? $"{screen}\nCommand:" : $"{screen}\nCommand: {said}" });
        return messages;
    }

    /// <summary>
    /// Reads the rules, the examples and this screen into llama.cpp's prompt cache while the user is still speaking, so
    /// <see cref="ChooseActionAsync"/> on the same screen only reads the command's words (about 55 ms instead of 180+ on
    /// a 50-control screen). A no-op when the model isn't loaded; never throws. It does not wait for dictation: it is one
    /// short prefill on the GPU (about 0.3-0.4 s), no generation.
    /// </summary>
    public async Task PrimeAsync(string screen)
    {
        if (_disposed || string.IsNullOrEmpty(screen) || !Available) return;
        screen = FitScreen(screen);
        lock (_gate)
            if (!ServerUpLocked() || !_ready!.IsCompleted) return;
        Interlocked.Increment(ref _inFlight);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var server = $"http://127.0.0.1:{_port}";
            // Qwen3.5 mixes attention with recurrent layers, so llama.cpp can only reuse the cache from exactly where the
            // last request stopped (or a checkpoint about 512 tokens before that). So the prime is the chat as the command
            // will send it, cut right after "Command:", sent as a raw prompt: a chat request would end in the assistant
            // turn's opening and the command could only reuse up to that checkpoint.
            var chat = await PostJsonAsync($"{server}/apply-template", new JsonObject { ["messages"] = CommandMessages(screen, null) }, cts.Token);
            var prompt = chat?["prompt"]?.GetValue<string>() ?? "";
            var end = prompt.LastIndexOf("Command:", StringComparison.Ordinal);
            if (end < 0) return;
            await PostJsonAsync($"{server}/completion", new JsonObject
            {
                ["prompt"] = prompt[..(end + "Command:".Length)], ["n_predict"] = 0, ["cache_prompt"] = true,
            }, cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            // the command itself still works, only without the head start
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
            Touch();
        }
    }

    private static async Task<JsonNode?> PostJsonAsync(string url, JsonObject body, CancellationToken ct)
    {
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync(url, content, ct).ConfigureAwait(false);
        return JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    /// <summary>The model's action as JSON (action, target, text), or null when it is missing or not ready in time. Never throws.</summary>
    public async Task<string?> ChooseActionAsync(string command, string screen, TimeSpan limit, CancellationToken ct = default)
    {
        var said = (command ?? "").Trim();
        if (_disposed || said.Length == 0 || !Available) return null;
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
                ["messages"] = CommandMessages(screen, said), ["temperature"] = 0, ["top_k"] = 1, ["max_tokens"] = 120, ["cache_prompt"] = true,
                ["response_format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject { ["schema"] = CommandSchemaFor(screen) },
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
