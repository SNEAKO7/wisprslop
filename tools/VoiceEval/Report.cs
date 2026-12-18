using System.Globalization;
using System.Text;

namespace VoiceEval;

public static class Report
{
    public static string Build(List<CaseResult> results, List<long> latencies, string mode, bool withModel)
    {
        var sb = new StringBuilder();
        void L(string s = "") => sb.AppendLine(s);
        string Pct(int n, int of) => of == 0 ? "-" : (100.0 * n / of).ToString("0.0", CultureInfo.InvariantCulture) + "%";

        var n = results.Count;
        var steps = results.Sum(r => r.Case.AllSteps.Length);
        L();
        L($"== Voice control bench: {mode}, {DateTime.Now:yyyy-MM-dd HH:mm} ==");
        L($"Corpus: {n} commands ({results.Count(r => r.Case.IsChain)} compound), {steps} steps, {results.Select(r => r.Case.Cat).Distinct().Count()} categories");
        L($"VoiceRules.Split: {(Bench.HasSplit ? "present" : "missing (each command is one step)")}; VoiceRules.IsNoise: {(Bench.HasNoise ? "present" : "missing")}");
        L();

        int rOk = results.Count(r => r.RulesOk), rWrong = results.Count(r => r.RulesWrong);
        L($"Rules alone : {rOk}/{n} right ({Pct(rOk, n)}), {rWrong} WRONG (trusted without the model), {n - rOk - rWrong} left to the model");
        if (withModel)
        {
            int mOk = results.Count(r => r.ModelOk), pOk = results.Count(r => r.PipelineOk);
            L($"Model alone : {mOk}/{n} right ({Pct(mOk, n)})  (compound commands: every step right, given the right steps)");
            L($"Pipeline    : {pOk}/{n} right ({Pct(pOk, n)})  (noise check, split, rules, then model, then the click guard)");
            var sorted = latencies.OrderBy(x => x).ToList();
            long P(double q) => sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(q * sorted.Count) - 1)];
            L($"Model latency: {sorted.Count} calls, p50 {P(0.5)} ms, p95 {P(0.95)} ms, max {(sorted.Count > 0 ? sorted[^1] : 0)} ms, mean {(sorted.Count > 0 ? sorted.Average() : 0):0} ms");
            L($"Pipeline model calls: {results.Sum(r => r.ModelCallsInPipeline)} for {steps} steps (the rest answered by rules or the noise check)");
        }
        L();

        L(withModel ? "category      n   rules ok/wrong/to-model   model    pipeline" : "category      n   rules ok/wrong/to-model");
        foreach (var g in results.GroupBy(r => r.Case.Cat))
        {
            int gn = g.Count(), ok = g.Count(r => r.RulesOk), wrong = g.Count(r => r.RulesWrong);
            var line = $"{g.Key,-12} {gn,3}   {ok,3} / {wrong,3} / {gn - ok - wrong,3}          ";
            if (withModel) line += $"{Pct(g.Count(r => r.ModelOk), gn),7}  {Pct(g.Count(r => r.PipelineOk), gn),7}";
            L(line);
        }
        L();

        var chains = results.Where(r => r.Case.IsChain).ToList();
        var badSplit = results.Where(r => !r.SplitOk && !r.Noise).ToList();
        L($"-- Split (filler-only steps dropped): {chains.Count(r => r.SplitOk)}/{chains.Count} compound commands split right; {badSplit.Count(r => !r.Case.IsChain)} single commands split wrongly");
        foreach (var r in badSplit)
            L($"  {r.Case.Id} \"{r.Case.Said}\" -> [{string.Join(" | ", r.SplitGot)}]  want [{string.Join(" | ", r.Case.AllSteps.Select(s => s.Said))}]");
        var filler = results.Where(r => !r.Noise && Bench.Split(r.Case.Said).Count > r.SplitGot.Count).ToList();
        L($"   ({filler.Count} commands only split right because a filler step was dropped: {string.Join(", ", filler.Select(r => $"\"{string.Join(" | ", Bench.Split(r.Case.Said))}\""))})");
        L();

        L("-- Rules answered WRONG (the model never sees these):");
        foreach (var r in results.Where(r => r.RulesWrong))
        {
            if (r.Noise) { L($"  {r.Case.Id} [{r.Case.Cat}] \"{r.Case.Said}\" -> treated as noise; want {Want(r.Case.AllSteps[0])}"); continue; }
            foreach (var s in r.Steps.Where(s => s.Rules is not null && !s.RulesOk))
                L($"  {r.Case.Id} [{r.Case.Cat}] \"{s.Step.Said}\" on {s.Step.Screen} -> {s.Rules}; want {Want(s.Step)}");
        }
        L();

        if (!withModel)
        {
            L("-- Left to the model:");
            foreach (var r in results.Where(r => !r.RulesOk && !r.RulesWrong))
                L($"  {r.Case.Id} [{r.Case.Cat}] \"{r.Case.Said}\"");
            return sb.ToString();
        }

        L("-- Pipeline failures:");
        foreach (var r in results.Where(r => !r.PipelineOk))
        {
            L($"  {r.Case.Id} [{r.Case.Cat}] \"{r.Case.Said}\"{(r.Noise ? " (noise)" : "")}{(!r.SplitOk && !r.Noise ? " (split wrong)" : "")}");
            if (r.Noise || !r.SplitOk)
            {
                L($"      got {string.Join(" ; ", r.PipelineActs)}");
                continue;
            }
            foreach (var s in r.Steps.Where(s => !s.PipelineOk))
                L($"      \"{s.Step.Said}\" on {s.Step.Screen}: got {s.Pipeline}; want {Want(s.Step)}");
        }
        L();

        L("-- Model-alone failures:");
        foreach (var r in results)
        foreach (var s in r.Steps.Where(s => !s.ModelOk))
            L($"  {r.Case.Id} [{r.Case.Cat}] \"{s.Step.Said}\" on {s.Step.Screen}: {s.Model}; want {Want(s.Step)}");
        L();

        var guarded = results.SelectMany(r => r.Steps).Where(s => s.Rules is null && s.Pipeline.Source.StartsWith("guard")).ToList();
        L($"-- Click guard (Mentions): blocked {guarded.Count} model clicks; {guarded.Count(s => s.ModelOk)} of them were right (lost), {guarded.Count(s => !s.ModelOk)} wrong (saved)");
        foreach (var s in guarded.Where(s => s.ModelOk))
            L($"  lost: \"{s.Step.Said}\" -> {s.Pipeline.Source}");
        return sb.ToString();
    }

    private static string Want(Step s) => string.Join(" or ", s.Expect.Select(e => $"[{e}]"));
}
