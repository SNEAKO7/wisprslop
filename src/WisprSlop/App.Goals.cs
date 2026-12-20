using WisprSlop.Core;

namespace WisprSlop;

/// <summary>
/// Goal mode for voice control: after a step that only started what was said, look at the screen again, let the local
/// model pick the next move (or say it is done), do it, and repeat, a few steps at most. Esc stops it between steps, and
/// anything that sends, buys or deletes still waits for a confirming tap. The loop follows OpenSky's and Freefall's
/// see-act loops (both MIT), with their "stuck" check: the same move twice in a row ends it.
/// </summary>
public partial class App
{
    private const int MaxGoalSteps = 6;

    /// <summary>Esc held or tapped since the last check: the user wants the run to stop.</summary>
    private static bool StopPressed() => (Native.GetAsyncKeyState(Native.VK_ESCAPE) & 0x8001) != 0;

    /// <summary>
    /// A "pick" (first / random / latest video...) as a click on the screen in front. A page that was just opened may
    /// still be filling in its list, so it looks again a few times before giving up.
    /// </summary>
    private static async Task<(VoiceAction? Click, UiScreen Screen)> PickAsync(VoiceAction pick, UiScreen screen)
    {
        for (var tries = 0; ; tries++)
        {
            var controls = screen.Controls.Select(c => (c.Role, c.Name)).ToList();
            if (WisprBack.Core.ListPick.Choose(controls, pick.Target, pick.Text) is { } n)
                return (new VoiceAction("click", n.ToString(System.Globalization.CultureInfo.InvariantCulture), ""), screen);
            if (tries >= 6 || StopPressed()) return (null, screen);
            await Task.Delay(400);
            screen = await Task.Run(Desktop.Read);
        }
    }

    /// <summary>The steps after the first toward <paramref name="goal"/>, decided by the local model on each new screen.</summary>
    /// <param name="done">What was done so far, in words, one entry per step; the loop adds to it.</param>
    private async Task<string> PursueAsync(string goal, List<string> done, string label)
    {
        var line = "";
        string? last = null;
        for (var step = 0; step < MaxGoalSteps; step++)
        {
            if (StopPressed()) return Show("Stopped");
            var screen = await Task.Run(Desktop.Read);
            _pill!.ShowMessage($"{label}Step {done.Count + 1} · thinking…", ms: 0);
            VoiceAction? act;
            _modelBusy = true;
            try
            {
                var steps = string.Join("\n", done.Select((d, i) => $"{i + 1}. {d}"));
                act = VoiceAction.Parse(await _talk!.ChooseNextAsync(goal, steps, screen.Describe()));
            }
            finally
            {
                _modelBusy = false;
            }
            if (act is null) return Show(label + "Couldn't work out the next step");
            if (act.Action == "done") return Show(label + Goals.DoneLine(act.Text), 3500);
            if (act.Action == "none") return Show(label + (act.Text.Length > 0 ? $"I got stuck: {act.Text}" : "I got stuck here"), 3500);

            // A click next to the right control, or typing into the wrong box: steer it by the goal's own words.
            var steered = WisprBack.Core.GoalCheck.Steer(goal, done, screen.Controls.Select(c => (c.Role, c.Name)).ToList(),
                new WisprBack.Core.VoiceIntent(act.Action, act.Target, act.Text));
            act = new VoiceAction(steered.Action, steered.Target, steered.Text);
            var said = Goals.Describe(act, screen);
            if (done.Contains(said)) return Show(label + Goals.DoneLine(""), 3500); // already did that: nothing left
            if (said == last) return Show(label + "I was going in circles, so I stopped", 3500);
            last = said;
            Log.Info($"Goal “{goal}” step {done.Count + 1} in {screen.App}: {act}");
            if (Desktop.Risk(act, screen) is { } question)
            {
                _pending = (act, screen, [goal], 0, DateTime.UtcNow.AddSeconds(8));
                return Show(label + question + " Tap Ctrl+Shift+Space to do it", 8000);
            }

            var before = Native.GetForegroundWindow();
            line = await DoActionAsync(act, screen, $"{label}Step {done.Count + 1} · ");
            Remember(goal, act, screen, line);
            done.Add(said);
            if (Failed(line)) return line;
            if (!await Desktop.SettleAsync(act, before, TimeSpan.FromSeconds(10)))
                return Show(label + "It didn't finish loading, so I stopped", 4000);
            if (act.Action is "click" or "key" or "type") await Task.Delay(600); // the page reacts to a click or a key
        }
        return Show(label + $"I stopped after {MaxGoalSteps} steps · say what's next", 4000);
    }
}

/// <summary>Steps in words, for the model's "done so far" list and the stuck check.</summary>
internal static class Goals
{
    /// <summary>The pill's line when a goal is done. Goal mode never sends, buys or deletes, so a model line claiming
    /// it did ("Message sent") would be untrue: then it says what is waiting for the user instead.</summary>
    public static string DoneLine(string said)
    {
        if (said.Length == 0) return "Done";
        return System.Text.RegularExpressions.Regex.IsMatch(said, @"\b(sent|send|bought|paid|deleted|posted|ordered|submitted|published)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            ? "Ready · check it, then send it yourself"
            : said;
    }

    public static string Describe(VoiceAction a, UiScreen s)
    {
        string Name(string target) =>
            int.TryParse(target, out var id) && id >= 1 && id <= s.Controls.Count ? s.Controls[id - 1].Name : target;
        return a.Action switch
        {
            "click" => $"click \"{Name(a.Target)}\"",
            "type" => a.Target.Length > 0 ? $"type \"{a.Text}\" in \"{Name(a.Target)}\"" : $"type \"{a.Text}\"",
            "open" or "switch" => $"{a.Action} {a.Target}",
            "navigate" => $"open {a.Target}",
            "key" => $"press {a.Text}",
            "search" => $"search {a.Text}",
            "system" => a.Target.Replace('_', ' '),
            _ => a.Action,
        };
    }
}
