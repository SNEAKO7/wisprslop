using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WisprBack.Core;

/// <summary>
/// Claude desktop ends a turn by calling its wrap_up tool with a 2-3 sentence recap for the user. That recap is the
/// best short summary of a reply, so talk back reads it from the session transcript (a JSONL file) when it exists.
/// Only a recap from the current turn counts: one written after the last prompt in the file.
/// </summary>
public static class TranscriptRecap
{
    public const string WrapUpTool = "mcp__ccd_turn__wrap_up";
    public const int TailBytes = 512 * 1024;

    /// <summary>The current turn's recap from the end of a transcript file, or "". Never throws.</summary>
    public static string Read(string path) => Read(path, TailBytes, TimeSpan.FromMilliseconds(300));

    public static string Read(string path, int tailBytes, TimeSpan budget)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            if (!File.Exists(path)) return "";
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, fs.Length - tailBytes);
            fs.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[fs.Length - start];
            var read = fs.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            if (start > 0)
            {
                // The first line is probably cut: start at the next whole one.
                var nl = text.IndexOf('\n');
                text = nl < 0 ? "" : text[(nl + 1)..];
            }
            return FromJsonl(text, budget);
        }
        catch (Exception ex)
        {
            Log.Error($"Could not read the recap from {path}", ex);
            return "";
        }
    }

    /// <summary>
    /// The recap of the last wrap_up after the last prompt in <paramref name="jsonl"/>, or "".
    /// Prompts are user lines that are not tool results or meta text, and messages queued while Claude worked
    /// (Claude may answer those after its wrap_up, so a recap before one is stale).
    /// Lines that are not JSON, and subagent (sidechain) lines, are skipped. Gives up with "" after <paramref name="budget"/>.
    /// </summary>
    public static string FromJsonl(string jsonl, TimeSpan budget = default)
    {
        var sw = Stopwatch.StartNew();
        var recap = "";
        foreach (var raw in jsonl.Split('\n'))
        {
            if (budget > TimeSpan.Zero && sw.Elapsed > budget) return "";
            var line = raw.Trim();
            // Cheap filter: only these lines can start a turn or hold a recap.
            if (line.Length == 0 || !(line.Contains("\"user\"") || line.Contains("queued_command") || line.Contains(WrapUpTool))) continue;

            JsonObject? o;
            try { o = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException) { continue; }
            if (o is null || o["isSidechain"] is JsonValue side && side.TryGetValue<bool>(out var isSide) && isSide) continue;

            switch (Str(o, "type"))
            {
                case "user" when IsPrompt(o):
                    recap = "";
                    break;
                case "attachment" when o["attachment"] is JsonObject a && Str(a, "type") == "queued_command":
                    recap = "";
                    break;
                case "assistant" when o["message"] is JsonObject m && m["content"] is JsonArray content:
                    foreach (var item in content)
                    {
                        if (item is JsonObject t && Str(t, "type") == "tool_use" && Str(t, "name") == WrapUpTool
                            && t["input"] is JsonObject input && Str(input, "recap").Trim() is { Length: > 0 } r)
                            recap = r;
                    }
                    break;
            }
        }
        return recap;
    }

    private static bool IsPrompt(JsonObject o)
    {
        if (o["isMeta"] is JsonValue meta && meta.TryGetValue<bool>(out var isMeta) && isMeta) return false;
        if (o["message"] is not JsonObject m) return false;
        return m["content"] switch
        {
            JsonValue v => v.TryGetValue<string>(out var s) && s.Trim().Length > 0,
            // Text and images are a prompt; a tool's result, even with notes attached, is not.
            JsonArray parts => parts.Count > 0 && !parts.Any(p => p is JsonObject po && Str(po, "type") == "tool_result"),
            _ => false,
        };
    }

    private static string Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
}
