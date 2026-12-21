using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using WisprBack.Core;

namespace WisprSlop.TalkBack;

/// <summary>
/// "Write for me" (hold Ctrl + Alt and talk): the local model writes the text you asked for, ready to type into the box
/// you are in, using the window's text (read by Windows OCR, on this PC) for names and what was said.
/// </summary>
public sealed partial class SpokenRewriter
{
    private const string WriterPrompt =
        """
        You write text for the user to put into a text box. They said what they want; write it for them, in first person, as them.
        Rules:
        1. Write ONLY the text to put in the box. No intro, no notes, no quotes around it, no options.
        2. Do what they asked and nothing more. Keep their names, numbers and facts exactly.
        3. The window text shows what is on their screen (a chat, an email, a page). Use it only to find facts they point to, like a person's name, the message they reply to, a date. Never copy it wholesale and never invent facts that are not in it or in the request.
        4. If they reply to someone, answer the newest message that fits, which is near the end of the window text.
        5. Match the place: short and casual for chat, a greeting and a sign-off for email only when it is an email. Keep it short unless they ask for long.
        6. Write in the language of the request, unless they ask for another one.
        7. If a line says who they mean, call that person by that name.
        8. Never claim they did something they didn't say (attached, sent, fixed), and never leave blanks like [Your Name].
        """;

    private const string FinderPrompt =
        """
        Read the window text and answer one question: which person does the user mean? Answer with ONLY that person's name, exactly as written in the window text. If you can't tell, answer: none
        """;

    /// <summary>
    /// The text to type for <paramref name="request"/>, or null when the model is missing, not done within
    /// <paramref name="limit"/>, or its answer is empty. <paramref name="windowText"/> may be empty (not allowed to read,
    /// or nothing readable). Never throws.
    /// </summary>
    public async Task<string?> WriteForMeAsync(string request, string windowText, string app, TimeSpan limit, CancellationToken ct = default)
    {
        var said = (request ?? "").Trim();
        if (_disposed || said.Length == 0 || !Available) return null;

        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        Interlocked.Increment(ref _inFlight);
        try
        {
            if (!await EnsureStarted().WaitAsync(cts.Token).ConfigureAwait(false)) return null;
            while (BusySafe()) await Task.Delay(50, cts.Token).ConfigureAwait(false);

            var window = WindowContext.Trim(windowText);
            // "Congrats to the new guy": the small model often misses who that is when it also has to write, so it is
            // asked that alone first, and only a name that really is on screen is used.
            string? person = null;
            if (window.Length > 0 && WindowContext.PersonReference(said) is { } who)
            {
                person = await FindPersonAsync(who, said, window, cts.Token).ConfigureAwait(false);
                Log.Info($"Write for me: “{who}” is {person ?? "not found on screen"} ({sw.ElapsedMilliseconds} ms)");
            }
            var user = new StringBuilder();
            user.Append("App: ").Append(app.Length > 0 ? app : "unknown").Append('\n');
            user.Append(window.Length > 0 ? "Window text (newest at the end):\n<<<\n" + window + "\n>>>\n" : "Window text: (not available)\n");
            if (person is not null) user.Append("They mean: ").Append(person).Append('\n');
            user.Append("They said: ").Append(said);
            // A small model sometimes retells the window instead of writing: then it gets one more try, told not to.
            var raw = await WriteOnceAsync(user.ToString(), 0.3, cts.Token).ConfigureAwait(false);
            var text = WindowContext.CleanReply(raw, said);
            if (text is not null && window.Length > 0 && WindowContext.CopiesWindow(text, window))
            {
                Log.Info($"Write for me: the answer copied the window, trying once more: \"{Short(text)}\"");
                raw = await WriteOnceAsync(user + "\nWrite your own short text. Do not repeat the window text.", 0.6, cts.Token).ConfigureAwait(false);
                text = WindowContext.CleanReply(raw, said);
                if (text is not null && WindowContext.CopiesWindow(text, window)) text = null;
            }
            Log.Info(text is null
                ? $"Write for me rejected after {sw.ElapsedMilliseconds} ms: \"{Short(raw)}\""
                : $"Write for me: {text.Length} chars in {sw.ElapsedMilliseconds} ms ({window.Length} chars of window text from {app})");
            return text;
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested) Log.Info($"Write for me skipped: model not done within {limit.TotalSeconds:0.#} s");
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("Write for me failed", ex);
            return null;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
            Touch();
        }
    }

    private async Task<string> WriteOnceAsync(string user, double temperature, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = WriterPrompt },
                new JsonObject { ["role"] = "user", ["content"] = user },
            },
            ["temperature"] = temperature, ["cache_prompt"] = true, ["max_tokens"] = 400,
        };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync($"http://127.0.0.1:{_port}/v1/chat/completions", content, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"llama-server answered {(int)resp.StatusCode}: {Short(json)}");
        return JsonNode.Parse(json)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "";
    }

    private async Task<string?> FindPersonAsync(string who, string said, string window, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = FinderPrompt },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = $"Window text (newest at the end):\n<<<\n{window}\n>>>\nThe user said: {said}\nWho is “{who}”? (The person they mean, who may not be the one who wrote a message.) Name only:",
                },
            },
            ["temperature"] = 0, ["top_k"] = 1, ["cache_prompt"] = true, ["max_tokens"] = 16,
        };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync($"http://127.0.0.1:{_port}/v1/chat/completions", content, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        var raw = JsonNode.Parse(json)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
        var name = WindowContext.NameIn(raw, window);
        return name is not null && WindowContext.OnlyAuthor(name, who, window) ? null : name;
    }
}
