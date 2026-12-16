using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WisprBack.Core;

namespace WisprSlop.TalkBack;

/// <summary>
/// The prompt translator (slop-translator) on the same local model: turns a rough, dictated prompt into the
/// clear request it was trying to be, plus a few better words, so Claude spends no tokens on it.
/// </summary>
public sealed partial class SpokenRewriter
{
    private const string TranslatorPrompt =
        """
        You rewrite a rough, dictated request into the clear prompt it was trying to be.
        Speech-to-text mishears tech words: fix them ("get hub" is GitHub, "cube CTL" is kubectl, "pie test" is pytest).
        Keep EVERY separate ask and its meaning. When there are two or more asks, number them: 1. 2. 3.
        Drop swearing, filler and repeats. Never add new asks, never answer the request, never reuse the examples.
        Answer in exactly two lines:
        Translated: <the request in plain, short sentences>
        Better words: "<phrase copied from their text>" → <precise expert term> · ... (at most 3; write none if nothing is vague)
        """;

    private static readonly (string In, string Out)[] TranslatorExamples =
    [
        ("ok so the button on the settings page does nothing when you click it, can you fix that, and also um make the save thing remember stuff after I restart the app",
            "Translated: 1. Fix the settings-page button that does nothing when clicked. 2. Make saved settings persist across app restarts.\n" +
            "Better words: \"does nothing when you click it\" → click handler not firing · \"remember stuff after I restart\" → persist state across restarts"),
        ("Why the fuck is the glass still the same? It's fucking white background. I told you I needed fully glass. I even gave the 21st Dev link to you.",
            "Translated: Why is the pill still white? I asked for clear liquid glass like the 21st.dev link.\n" +
            "Better words: \"fully glass\" → clear liquid glass · \"white background\" → white fill"),
        ("can you like check the get hub actions thing and the cube CTL logs for that pod that keeps crashing over and over",
            "Translated: Check the GitHub Actions run and the kubectl logs of the pod that keeps restarting.\n" +
            "Better words: \"get hub\" → GitHub · \"cube CTL\" → kubectl · \"keeps crashing over and over\" → CrashLoopBackOff"),
    ];

    /// <summary>
    /// "Translated: …" and, when any survive the checks, "Better words: …" for <paramref name="prompt"/>; null when the
    /// model is not installed, not ready within <paramref name="limit"/>, or its answer fails a check. Never throws.
    /// </summary>
    public async Task<string?> TranslatePromptAsync(string prompt, TimeSpan limit, CancellationToken ct = default)
    {
        var input = (prompt ?? "").Trim();
        if (_disposed || input.Length == 0 || !Available) return null;

        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        Interlocked.Increment(ref _inFlight);
        try
        {
            if (!await EnsureStarted().WaitAsync(cts.Token).ConfigureAwait(false)) return null;
            while (BusySafe()) await Task.Delay(50, cts.Token).ConfigureAwait(false);

            var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = TranslatorPrompt } };
            foreach (var (i, o) in TranslatorExamples)
            {
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = i });
                messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = o });
            }
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = input });
            var body = new JsonObject
            {
                ["messages"] = messages, ["temperature"] = 0, ["top_k"] = 1, ["max_tokens"] = 220, ["cache_prompt"] = true,
            };
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync($"http://127.0.0.1:{_port}/v1/chat/completions", content, cts.Token).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"llama-server answered {(int)resp.StatusCode}: {Short(json)}");
            var raw = JsonNode.Parse(json)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "";

            var result = ParseTranslation(raw, input);
            Log.Info(result is null
                ? $"Prompt translation rejected after {sw.ElapsedMilliseconds} ms: \"{Short(raw)}\""
                : $"Prompt translated in {sw.ElapsedMilliseconds} ms");
            return result;
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested) Log.Info($"Prompt translation skipped: model not ready within {limit.TotalSeconds:0.#} s");
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("Prompt translation failed", ex);
            return null;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
            Touch();
        }
    }

    /// <summary>The two display lines, keeping only better words that quote the prompt and actually change something.</summary>
    internal static string? ParseTranslation(string raw, string input)
    {
        raw = ThinkBlock().Replace(raw, " ");
        string? translated = null, better = null;
        foreach (var line in raw.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (translated is null && line.StartsWith("Translated:", StringComparison.OrdinalIgnoreCase)) translated = line[11..].Trim();
            else if (better is null && line.StartsWith("Better words:", StringComparison.OrdinalIgnoreCase)) better = line[13..].Trim();
        }
        if (string.IsNullOrWhiteSpace(translated)) return null;
        // A small model sometimes answers with one of its examples instead of the prompt.
        foreach (var (_, o) in TranslatorExamples)
            if (o.Contains(translated, StringComparison.OrdinalIgnoreCase)) return null;

        var kept = new List<string>();
        foreach (Match m in BetterWord().Matches(better ?? ""))
        {
            var said = m.Groups[1].Value.Trim();
            var term = m.Groups[2].Value.Trim().TrimEnd('.', ',');
            if (said.Length == 0 || term.Length == 0 || kept.Count == 3) continue;
            if (!input.Contains(said, StringComparison.OrdinalIgnoreCase)) continue;        // must quote the prompt
            if (string.Equals(said, term, StringComparison.OrdinalIgnoreCase)) continue;     // no change
            if (input.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;          // they already said it
            kept.Add($"\"{said}\" → {term}");
        }
        return "Translated: " + translated + (kept.Count > 0 ? "\nBetter words: " + string.Join(" · ", kept) : "");
    }

    [GeneratedRegex("[\"“]([^\"”]{1,80})[\"”]\\s*(?:→|->)\\s*([^·\\n]+)")]
    private static partial Regex BetterWord();
}
