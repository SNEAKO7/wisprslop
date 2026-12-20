using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WisprSlop.TalkBack;

namespace VoiceEval;

/// <summary>
/// Goal mode's next-step choice (SpokenRewriter.ChooseNextAsync) on goals.json: each case is one point in a goal, with
/// the screen in front and the steps already done. Usage: dotnet run --project tools/VoiceEval -c Release -- --goals
/// </summary>
public static class GoalBench
{
    private sealed record GoalCase(string Id, string Goal, string[] Done, string Screen, string[] Expect);

    public static async Task<string> RunAsync(SpokenRewriter model, IReadOnlyDictionary<string, Screen> screens, string dir)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "goals.json")));
        var cases = doc.RootElement.GetProperty("cases").EnumerateArray().Select(c => new GoalCase(
            c.GetProperty("id").GetString()!, c.GetProperty("goal").GetString()!,
            c.GetProperty("done").EnumerateArray().Select(x => x.GetString()!).ToArray(), c.GetProperty("screen").GetString()!,
            c.GetProperty("expect").EnumerateArray().Select(x => x.GetString()!).ToArray())).ToList();

        var sb = new StringBuilder();
        var ok = 0;
        var ms = new List<long>();
        foreach (var c in cases)
        {
            if (!screens.TryGetValue(c.Screen, out var screen)) throw new InvalidDataException($"{c.Id}: no screen \"{c.Screen}\"");
            var done = string.Join("\n", c.Done.Select((d, i) => $"{i + 1}. {d}"));
            var sw = Stopwatch.StartNew();
            var raw = await model.ChooseNextAsync(c.Goal, done, screen.Text, TimeSpan.FromSeconds(60));
            ms.Add(sw.ElapsedMilliseconds);
            var act = Act.Parse(raw, "model") ?? Act.None("model-null");
            var pass = Spec.AnyOk(act, c.Expect);
            if (pass) ok++;
            sb.AppendLine($"{(pass ? "ok  " : "FAIL")} {c.Id} [{c.Screen}] \"{c.Goal}\" after {c.Done.Length} -> {act}   want {string.Join(" | ", c.Expect)}");
            Console.Write(pass ? '.' : 'x');
        }
        ms.Sort();
        sb.Insert(0, $"Goal mode: {ok}/{cases.Count} next steps right ({100.0 * ok / Math.Max(1, cases.Count):0}%), median {ms[ms.Count / 2]} ms, worst {ms[^1]} ms\n\n");
        return sb.ToString();
    }
}
