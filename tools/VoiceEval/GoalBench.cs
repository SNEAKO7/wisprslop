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
    private sealed record GoalCase(string Id, string Goal, string[] Done, string Screen, string[] Expect, bool Fresh);

    // As Goals.Describe in the app.
    private static string Describe(Act a, IReadOnlyList<(string Role, string Name)> controls)
    {
        string Name(string t) => int.TryParse(t, out var id) && id >= 1 && id <= controls.Count ? controls[id - 1].Name : t;
        return a.Action == "click" ? $"click \"{Name(a.Target)}\""
            : a.Target.Length > 0 ? $"type \"{a.Text}\" in \"{Name(a.Target)}\"" : $"type \"{a.Text}\"";
    }

    public static async Task<string> RunAsync(SpokenRewriter model, IReadOnlyDictionary<string, Screen> screens, string dir)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "goals.json")));
        var cases = doc.RootElement.GetProperty("cases").EnumerateArray().Select(c => new GoalCase(
            c.GetProperty("id").GetString()!, c.GetProperty("goal").GetString()!,
            c.GetProperty("done").EnumerateArray().Select(x => x.GetString()!).ToArray(), c.GetProperty("screen").GetString()!,
            c.GetProperty("expect").EnumerateArray().Select(x => x.GetString()!).ToArray(),
            c.TryGetProperty("fresh", out var f) && f.GetBoolean())).ToList();

        var sb = new StringBuilder();
        var ok = 0;
        var modelOk = 0;
        int fresh = 0, freshOk = 0;
        var ms = new List<long>();
        foreach (var c in cases)
        {
            if (!screens.TryGetValue(c.Screen, out var screen)) throw new InvalidDataException($"{c.Id}: no screen \"{c.Screen}\"");
            var done = string.Join("\n", c.Done.Select((d, i) => $"{i + 1}. {d}"));
            var sw = Stopwatch.StartNew();
            var raw = await model.ChooseNextAsync(c.Goal, done, screen.Text, TimeSpan.FromSeconds(60));
            ms.Add(sw.ElapsedMilliseconds);
            var act = Act.Parse(raw, "model") ?? Act.None("model-null");
            // As App.PursueAsync: steered by the goal's words, and a step already done means the goal is done.
            var app = act;
            if (act.Action is "click" or "type")
            {
                var controls = screen.Roles.Zip(screen.Names).ToList();
                var st = WisprBack.Core.GoalCheck.Steer(c.Goal, c.Done, controls, new WisprBack.Core.VoiceIntent(act.Action, act.Target, act.Text));
                app = new Act(st.Action, st.Target, st.Text, st == new WisprBack.Core.VoiceIntent(act.Action, act.Target, act.Text) ? "model" : "steered");
                if (c.Done.Contains(Describe(app, controls))) app = new Act("done", "", "", "repeat");
            }
            var modelPass = Spec.AnyOk(act, c.Expect);
            var pass = Spec.AnyOk(app, c.Expect);
            if (modelPass) modelOk++;
            if (pass) ok++;
            if (c.Fresh) { fresh++; if (pass) freshOk++; }
            sb.AppendLine($"{(pass ? "ok  " : "FAIL")} {c.Id} [{c.Screen}] \"{c.Goal}\" after {c.Done.Length} -> {app}{(app == act ? "" : $" (model: {act})")}   want {string.Join(" | ", c.Expect)}");
            Console.Write(pass ? '.' : 'x');
        }
        ms.Sort();
        sb.Insert(0, $"Goal mode: {ok}/{cases.Count} next steps right as the app runs it ({100.0 * ok / Math.Max(1, cases.Count):0}%), "
                     + $"model alone {modelOk}/{cases.Count}; goals written after tuning (gf*): {freshOk}/{fresh}; median {ms[ms.Count / 2]} ms, worst {ms[^1]} ms\n\n");
        return sb.ToString();
    }
}
