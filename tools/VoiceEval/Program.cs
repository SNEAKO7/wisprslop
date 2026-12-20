using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using WisprBack.Core;
using WisprSlop.TalkBack;

namespace VoiceEval;

/// <summary>
/// Scores voice control offline on corpus.json: VoiceRules alone, the local model alone, and the app's pipeline
/// (noise check, split into steps, rules, then the model, then the click guard). Usage:
///   dotnet run --project tools/VoiceEval -c Release [-- --rules-only] [--candidate] [--only cat-or-id-prefix] [--goals]
/// --candidate runs the model with the prompt in Candidate.cs on a llama-server this bench starts itself.
/// </summary>
public static class Program
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string ServerExe = Path.Combine(Home, ".wispr-back", "llama.cpp", "llama-server.exe");
    private static readonly string ModelPath = Path.Combine(Home, ".wispr-back", "models", "qwen3.5-2b", "Qwen3.5-2B-Q4_K_M.gguf");

    public static async Task<int> Main(string[] args)
    {
        // The library logs to %WISPRBACK_HOME%\log.txt: keep the bench's lines out of the app's own log.
        Environment.SetEnvironmentVariable("WISPRBACK_HOME", Path.Combine(AppContext.BaseDirectory, "home"));
        Console.OutputEncoding = Encoding.UTF8;

        var rulesOnly = args.Contains("--rules-only");
        var candidate = args.Contains("--candidate");
        var only = args.SkipWhile(a => a != "--only").Skip(1).FirstOrDefault();
        var dir = FindBenchDir();
        var (screens, cases) = Corpus.Load(Path.Combine(dir, "corpus.json"));
        if (only is not null) cases = cases.Where(c => c.Cat == only || c.Id.StartsWith(only, StringComparison.Ordinal)).ToList();

        IModel? model = null;
        try
        {
            if (!rulesOnly)
            {
                if (!await WaitForGpuAsync()) return 2;
                model = candidate ? await CandidateModel.StartAsync(ServerExe, ModelPath) : new AppModel(new SpokenRewriter(ServerExe, ModelPath));
                var sw = Stopwatch.StartNew();
                var warm = await model.ChooseAsync("open chrome", screens["desktop"].Text);
                Console.WriteLine($"Model ready in {sw.ElapsedMilliseconds} ms ({model.Name}); warm-up answer: {warm ?? "(none)"}");
                if (warm is null) { Console.WriteLine("The model gave no answer: is llama-server able to start? Stopping."); return 3; }
            }

            if (args.Contains("--goals"))
            {
                if (model is not AppModel app) { Console.WriteLine("--goals runs the app's own model path: leave out --candidate and --rules-only."); return 2; }
                var goals = await GoalBench.RunAsync(app.Rewriter, screens, dir);
                Console.WriteLine();
                Console.WriteLine(goals);
                File.WriteAllText(Path.Combine(dir, "results-goals.txt"), goals);
                return 0;
            }

            var proposed = args.Contains("--proposed");
            var bench = new Bench(screens, model, proposed);
            var results = new List<CaseResult>();
            foreach (var c in cases) results.Add(await bench.RunAsync(c));

            var mode = (rulesOnly ? "rules" : candidate ? "candidate" : "baseline") + (proposed ? "+proposed" : "");
            var report = Report.Build(results, bench.Latencies, mode, model is not null);
            Console.WriteLine(report);
            File.WriteAllText(Path.Combine(dir, $"results-{mode}.txt"), report);
            File.WriteAllText(Path.Combine(dir, $"results-{mode}.json"), JsonSerializer.Serialize(bench.Calls, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        finally
        {
            model?.Dispose(); // stops the llama-server this bench started
        }
    }

    private static string FindBenchDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "corpus.json")) && File.Exists(Path.Combine(d.FullName, "VoiceEval.csproj"))) return d.FullName;
        return AppContext.BaseDirectory;
    }

    /// <summary>Other llama-server instances may hold the 4 GB GPU: wait (up to 10 min) for 1.5 GB free before loading.</summary>
    private static async Task<bool> WaitForGpuAsync()
    {
        var until = DateTime.UtcNow.AddMinutes(10);
        while (true)
        {
            var free = FreeGpuMiB();
            if (free is null) { Console.WriteLine("nvidia-smi not readable; starting anyway"); return true; }
            if (free >= 1500) { Console.WriteLine($"GPU: {free} MiB free"); return true; }
            if (DateTime.UtcNow > until) { Console.WriteLine($"GPU: only {free} MiB free after 10 min; not starting the model"); return false; }
            Console.WriteLine($"GPU: {free} MiB free, waiting for 1500…");
            await Task.Delay(TimeSpan.FromSeconds(20));
        }
    }

    private static int? FreeGpuMiB()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=memory.free --format=csv,noheader,nounits")
                { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            var line = p.StandardOutput.ReadToEnd().Split('\n')[0].Trim();
            p.WaitForExit(5000);
            return int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
        }
        catch
        {
            return null;
        }
    }
}

public interface IModel : IDisposable
{
    string Name { get; }

    /// <summary>The model's raw JSON answer, or null.</summary>
    Task<string?> ChooseAsync(string said, string screen);
}

/// <summary>The app's own path: SpokenRewriter.ChooseActionAsync with its prompt, examples and schema.</summary>
public sealed class AppModel(SpokenRewriter rewriter) : IModel
{
    public SpokenRewriter Rewriter => rewriter;
    public string Name => "SpokenRewriter.ChooseActionAsync";
    public Task<string?> ChooseAsync(string said, string screen) => rewriter.ChooseActionAsync(said, screen, TimeSpan.FromSeconds(60));
    public void Dispose() => rewriter.Dispose();
}

public sealed record ModelCall(string Said, string Screen, string? Raw, long Ms);

public sealed record StepResult(Step Step, Act? Rules, Act? Model, Act Pipeline, bool RulesOk, bool ModelOk, bool PipelineOk);

public sealed record CaseResult(Case Case, IReadOnlyList<string> SplitGot, bool SplitOk, bool Noise, IReadOnlyList<StepResult> Steps,
    IReadOnlyList<Act> PipelineActs, bool RulesOk, bool RulesWrong, bool ModelOk, bool PipelineOk, int ModelCallsInPipeline);

/// <summary>Runs one case three ways. VoiceRules.Split and IsNoise are found by reflection, so the bench builds whether they exist or not.</summary>
public sealed class Bench(Dictionary<string, Screen> screens, IModel? model, bool proposed = false)
{
    private static readonly MethodInfo? SplitMethod = typeof(VoiceRules).GetMethod("Split", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
    private static readonly MethodInfo? NoiseMethod = typeof(VoiceRules).GetMethod("IsNoise", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);

    private readonly Dictionary<string, (string? Raw, long Ms)> _cache = new();
    public List<long> Latencies { get; } = [];
    public List<ModelCall> Calls { get; } = [];

    public static bool HasSplit => SplitMethod is not null;
    public static bool HasNoise => NoiseMethod is not null;

    public static IReadOnlyList<string> Split(string said) =>
        SplitMethod is null ? [said] : ((IEnumerable<string>)SplitMethod.Invoke(null, [said])!).ToList();

    public static bool IsNoise(string said) => NoiseMethod is not null && (bool)NoiseMethod.Invoke(null, [said])!;

    public async Task<CaseResult> RunAsync(Case c)
    {
        var expected = c.AllSteps;
        var first = screens[expected[0].Screen];
        var noise = Noise(c.Said, first);
        // Assumed app flow: steps that are only filler ("Um, open notepad." → "Um" | "open notepad.") are dropped.
        var split = Split(c.Said).Where(s => !Noise(s, first)).ToList();
        if (split.Count == 0) split = [c.Said];
        var splitOk = c.IsChain ? split.Count == expected.Length && split.Zip(expected).All(p => Same(p.First, p.Second.Said)) : split.Count == 1;

        var steps = new List<StepResult>();
        var calls = 0;
        foreach (var s in expected)
        {
            var screen = screens[s.Screen];
            // A one-step command is judged on the step Split gave ("Um, open notepad." → "open notepad.").
            var step = !c.IsChain && split.Count == 1 ? split[0] : s.Said;
            var rule = Rules(step, screen);
            var modelAct = model is null ? null : await ModelAsync(s.Said, screen);
            var pipe = rule ?? (model is null ? Act.None("null") : Guard(step == s.Said ? modelAct! : await ModelAsync(step, screen), step, screen));
            steps.Add(new StepResult(s, rule, modelAct, pipe,
                Spec.AnyOk(rule, s.Expect) || rule is null && s.Expect.Contains("none"),
                Spec.AnyOk(modelAct, s.Expect),
                Spec.AnyOk(pipe, s.Expect)));
        }

        // The pipeline as the app runs it: noise → nothing; else each step Split gives, with the screen expected at that point.
        var pipeline = new List<Act>();
        bool pipelineOk;
        if (noise)
        {
            pipeline.Add(Act.None("noise"));
            pipelineOk = expected.Length == 1 && expected[0].Expect.Contains("none");
        }
        else if (!splitOk)
        {
            // Wrong steps: judge what the first step would do on the first screen, and fail the case.
            var screen = screens[expected[0].Screen];
            foreach (var part in split)
            {
                var r = Rules(part, screen);
                if (r is null && model is not null) calls++;
                pipeline.Add(r ?? (model is null ? Act.None("null") : Guard((await ModelAsync(part, screen))!, part, screen)));
            }
            pipelineOk = false;
        }
        else
        {
            pipeline.AddRange(steps.Select(s => s.Pipeline));
            calls = steps.Count(s => s.Rules is null);
            pipelineOk = steps.All(s => s.PipelineOk);
        }

        var rulesOk = (noise ? expected.Length == 1 && expected[0].Expect.Contains("none") : splitOk && steps.All(s => s.RulesOk));
        var rulesWrong = !noise && steps.Any(s => s.Rules is not null && !s.RulesOk) || noise && !rulesOk;
        return new CaseResult(c, split, splitOk, noise, steps, pipeline, rulesOk, rulesWrong,
            model is not null && steps.All(s => s.ModelOk), pipelineOk, model is null ? 0 : calls);
    }

    private static bool Same(string a, string b) => Spec.Words(a).TrimEnd('.') == Spec.Words(b).TrimEnd('.');

    private bool Noise(string said, Screen screen) => proposed ? ProposedRules.IsNoise(said, screen) : IsNoise(said);

    private Act? Rules(string said, Screen screen) =>
        Recipe(said, screen) ?? (proposed ? ProposedRules.Match(said, screen)
        : VoiceRules.Match(said, screen.Names) is { } r ? new Act(r.Action, r.Target, r.Text, "rules") : null);

    /// <summary>App.DecideAsync's recipes, before the rules: the first action, a pick turned into its click on this screen.</summary>
    private static Act? Recipe(string said, Screen screen)
    {
        var title = screen.Text.Split('\n')[0];
        title = title.StartsWith("Window: ", StringComparison.Ordinal) ? title[8..] : title;
        var cut = title.LastIndexOf(" (", StringComparison.Ordinal);
        if (cut > 0) title = title[..cut];
        var controls = screen.Roles.Zip(screen.Names).ToList();
        if (Recipes.Plan(said, Recipes.SiteOf(title), screen.App, controls) is not { Count: > 0 } plan) return null;
        var first = plan[0];
        if (first.Action != "pick") return new Act(first.Action, first.Target, first.Text, "recipe");
        return ListPick.Choose(controls, first.Target, first.Text, new Random(1)) is { } n
            ? new Act("click", n.ToString(CultureInfo.InvariantCulture), "", "recipe")
            : Act.None("recipe-nothing-to-pick");
    }

    /// <summary>App.RunCommandAsync's check: a model click must name the control, and a number off the list clicks nothing.</summary>
    private Act Guard(Act a, string said, Screen screen)
    {
        if (a.Action != "click") return a;
        if (!int.TryParse(a.Target, out var n) || n < 1 || n > screen.Names.Count) return Act.None("bad-number:" + a.Target);
        var named = proposed ? ProposedRules.Mentions(said, screen.Names[n - 1]) : VoiceRules.Mentions(said, screen.Names[n - 1]);
        return named ? a : Act.None($"guard:{n} {screen.Names[n - 1]}");
    }

    private async Task<Act> ModelAsync(string said, Screen screen)
    {
        var key = said + "\n" + screen.Text;
        if (!_cache.TryGetValue(key, out var hit))
        {
            var sw = Stopwatch.StartNew();
            var raw = await model!.ChooseAsync(said, screen.Text);
            hit = (raw, sw.ElapsedMilliseconds);
            _cache[key] = hit;
            Latencies.Add(hit.Ms);
            Calls.Add(new ModelCall(said, screen.Name, raw, hit.Ms));
            Console.Write('.');
        }
        return Act.Parse(hit.Raw, "model") ?? Act.None("model-null");
    }
}
