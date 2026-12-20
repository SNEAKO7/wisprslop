using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WisprBack.Core;

namespace WisprSlop.TalkBack;

/// <summary>
/// The prompt translator (slop-translator) on the same local model: reads the intent behind a rough, dictated prompt
/// and rewrites it as a senior developer would, so Claude spends no tokens on it. The method is pstack's
/// in-your-own-words (state the goal and the problem), sharpen (the precise ask and a check that proves it worked)
/// and reframe (expert terms), cut down to what a 2B model follows reliably. pstack: github.com/cursor/plugins, MIT.
/// </summary>
public sealed partial class SpokenRewriter
{
    private const string TranslatorPrompt =
        """
        You are a senior software engineer. A developer dictated a rough request for an AI coding agent. Rewrite it as the clear, developer-ready prompt a senior engineer would send.
        1. Fix speech-to-text mistakes in tech words ("get hub" is GitHub, "cube CTL" is kubectl, "pie test" is pytest, "slog" is slop).
        2. In your own words, state their intent: what they want to be true afterwards, and the problem behind it.
        3. Keep EVERY ask and only their asks, in their order, with the same meaning. A question stays a question. Never split one ask into steps, and never invent steps, settings, tools or reasons they did not say. Number the asks only when there are two or more.
        4. Use precise engineering terms. Keep names, numbers and quoted text exactly.
        5. Say how anyone could check it worked.
        Drop swearing, filler and repeats. Never answer the request. The examples only show the format: never take words, topics or details from them. A short request gets a short rewrite.
        Reply in exactly these four lines:
        Intent: <one sentence>
        Translated: <the prompt>
        Done when: <one or two checks anyone can run or see>
        Better words: "<phrase copied from their text>" → <precise term> · ... (only real engineering terms, like debounce, idempotent, race condition; at most 3; write none if there is no such term)
        """;

    private static readonly (string In, string Out)[] TranslatorExamples =
    [
        ("ok so the button on the settings page does nothing when you click it, can you fix that, and also um make the save thing remember stuff after I restart the app",
            "Intent: Settings should apply and survive a restart; today the button does nothing and changes are lost.\n" +
            "Translated: 1. Fix the Settings page button whose click handler does nothing. 2. Persist saved settings to disk so they survive an app restart.\n" +
            "Done when: Clicking the button applies the change, and a changed setting is still set after restarting the app.\n" +
            "Better words: \"does nothing when you click it\" → click handler not firing · \"remember stuff after I restart\" → persist state across restarts"),
        ("bro whats going on with the deploy, is it done yet? also the login page looks kinda broken on my phone",
            "Intent: Know whether the deploy finished, and fix the login page on mobile.\n" +
            "Translated: 1. What is the status of the deploy; has it finished? 2. Fix the login page layout, which breaks on mobile screens.\n" +
            "Done when: The deploy status is reported, and the login page renders correctly in a 375 px wide viewport.\n" +
            "Better words: \"looks kinda broken on my phone\" → responsive layout bug"),
        ("can you like check the get hub actions thing and the cube CTL logs for that pod that keeps crashing over and over",
            "Intent: Find out why a pod keeps crashing.\n" +
            "Translated: 1. Check the latest GitHub Actions run for failures. 2. Read the kubectl logs, including --previous, of the pod stuck restarting and find the root cause.\n" +
            "Done when: The cause of the restarts is named, with the log line that shows it.\n" +
            "Better words: \"get hub\" → GitHub · \"cube CTL\" → kubectl · \"keeps crashing over and over\" → CrashLoopBackOff"),
    ];

    private static readonly string[] Labels = ["Intent:", "Translated:", "Done when:", "Better words:"];

    // Declared before ExampleWords: static fields initialise in this order.
    private static readonly HashSet<string> StopWords =
    [
        "this", "that", "with", "from", "have", "what", "when", "they", "them", "then", "than", "your", "into", "about", "there",
        "their", "which", "would", "could", "should", "also", "just", "like", "make", "sure", "want", "need", "does", "done",
        "will", "been", "were", "each", "other", "only", "same", "some", "more", "most", "very", "really", "thing", "things",
        "stuff", "kind", "kinda", "okay", "please",
    ];

    /// <summary>Words of the examples, to catch an answer that copies them instead of the prompt.</summary>
    private static readonly HashSet<string> ExampleWords =
        TranslatorExamples.SelectMany(e => ContentWords(e.In).Concat(ContentWords(StripLabels(e.Out)))).ToHashSet();

    /// <summary>
    /// "Intent / Translated / Done when / Better words" lines for <paramref name="prompt"/>; null when the model is not
    /// installed, not ready within <paramref name="limit"/>, or its answer fails a check. Never throws.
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

            // "Request:" marks the text to rewrite, so a short prompt is not read as a continuation of the examples.
            var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = TranslatorPrompt } };
            foreach (var (i, o) in TranslatorExamples)
            {
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = "Request:\n" + i });
                messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = o });
            }
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = "Request:\n" + input });
            var body = new JsonObject
            {
                ["messages"] = messages, ["temperature"] = 0, ["top_k"] = 1, ["max_tokens"] = Math.Clamp(input.Length / 3, 300, 900), // long selected text needs room ["cache_prompt"] = true,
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

    /// <summary>
    /// The display lines, or null when there is no rewrite or it borrows from the examples instead of the prompt.
    /// Better words survive only when they quote the prompt (two words or more), name a short term and change something.
    /// </summary>
    internal static string? ParseTranslation(string raw, string input)
    {
        raw = ThinkBlock().Replace(raw, " ");
        var fields = new Dictionary<string, string>();
        string? current = null;
        foreach (var line in raw.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var label = Labels.FirstOrDefault(l => line.StartsWith(l, StringComparison.OrdinalIgnoreCase));
            if (label is not null)
            {
                current = fields.ContainsKey(label) ? null : label; // a repeated field is ignored
                if (current is not null) fields[current] = line[label.Length..].Trim();
            }
            else if (current is not null && current != "Better words:")
                fields[current] += " " + line;                      // a numbered list the model put on new lines
        }
        if (!fields.TryGetValue("Translated:", out var translated) || string.IsNullOrWhiteSpace(translated)) return null;

        // A small model sometimes rewrites one of its examples instead of the prompt.
        var said = ContentWords(input);
        var mine = ContentWords(fields.GetValueOrDefault("Intent:", "") + " " + translated);
        if (mine.Count(w => ExampleWords.Contains(w) && !said.Contains(w)) >= 5) return null;

        var kept = new List<string>();
        foreach (Match m in BetterWord().Matches(fields.GetValueOrDefault("Better words:", "")))
        {
            var phrase = m.Groups[1].Value.Trim();
            var term = m.Groups[2].Value.Trim().TrimEnd('.', ',');
            if (kept.Count == 3 || term.Length == 0) continue;
            if (WordCount(phrase) < 2 || WordCount(term) > 6) continue;                    // a phrase, and a term not a sentence
            if (!input.Contains(phrase, StringComparison.OrdinalIgnoreCase)) continue;     // must quote the prompt
            if (string.Equals(phrase, term, StringComparison.OrdinalIgnoreCase)) continue; // no change
            if (input.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;        // they already said it
            kept.Add($"\"{phrase}\" → {term}");
        }

        var sb = new StringBuilder();
        if (fields.TryGetValue("Intent:", out var intent) && intent.Length > 0) sb.Append("Intent: ").Append(intent).Append('\n');
        sb.Append("Translated: ").Append(translated);
        if (fields.TryGetValue("Done when:", out var done) && done.Length > 0) sb.Append("\nDone when: ").Append(done);
        if (kept.Count > 0) sb.Append("\nBetter words: ").Append(string.Join(" · ", kept));
        return sb.ToString();
    }

    private static string StripLabels(string s)
    {
        foreach (var l in Labels) s = s.Replace(l, " ", StringComparison.OrdinalIgnoreCase);
        return s;
    }

    private static HashSet<string> ContentWords(string s) =>
        ContentWord().Matches(s.ToLowerInvariant()).Select(m => m.Value).Where(w => w.Length >= 4 && !StopWords.Contains(w)).ToHashSet();

    [GeneratedRegex(@"[a-z][a-z0-9'-]+")]
    private static partial Regex ContentWord();

    [GeneratedRegex("[\"“]([^\"”]{1,80})[\"”]\\s*(?:→|->)\\s*([^·\\n]+)")]
    private static partial Regex BetterWord();
}
