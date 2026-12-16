using System.Text.Json;
using System.Text.Json.Nodes;
using WisprBack.Core;

namespace WisprBack.Cli;

/// <summary>
/// Adds Wispr Back's hooks to ~/.claude/settings.json (global, so every Claude Code session, agent and
/// subagent on this PC reports to it) and removes them again. Existing hooks are kept; a backup is written first.
/// Our entries are recognised by the wback.exe path in their command.
/// </summary>
internal static class Installer
{
    // Event, run synchronously?  Only UserPromptSubmit waits, because its output (the language hint)
    // must reach Claude before the turn starts. Everything else runs in the background.
    private static readonly (string Event, bool Sync)[] Events =
    [
        ("UserPromptSubmit", true),
        ("Stop", false),
        ("StopFailure", false),
        ("Notification", false),
        ("SubagentStop", false),
        ("SessionStart", false),
        ("SessionEnd", false),
        ("Interrupt", false),
    ];

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json");

    public static int Install(bool dryRun)
    {
        var exe = Environment.ProcessPath ?? "wback.exe";
        var root = Load(out var original);
        var hooks = root["hooks"] as JsonObject ?? new JsonObject();
        root["hooks"] = hooks;

        RemoveOurs(hooks);
        foreach (var (ev, sync) in Events)
        {
            var hook = new JsonObject
            {
                ["type"] = "command",
                ["command"] = exe.Replace('\\', '/'),
                ["args"] = new JsonArray("hook"),
                ["timeout"] = sync ? 5 : 15,
            };
            if (!sync) hook["async"] = true;
            var list = hooks[ev] as JsonArray ?? new JsonArray();
            hooks[ev] = list;
            list.Add((JsonNode)new JsonObject { ["hooks"] = new JsonArray(hook) });
        }
        return Save(root, original, dryRun, "installed");
    }

    public static int Uninstall(bool dryRun)
    {
        var root = Load(out var original);
        if (root["hooks"] is JsonObject hooks)
        {
            RemoveOurs(hooks);
            if (hooks.Count == 0) root.Remove("hooks");
        }
        return Save(root, original, dryRun, "removed");
    }

    private static void RemoveOurs(JsonObject hooks)
    {
        foreach (var name in hooks.Select(p => p.Key).ToList())
        {
            if (hooks[name] is not JsonArray groups) continue;
            foreach (var group in groups.OfType<JsonObject>().ToList())
            {
                if (group["hooks"] is not JsonArray inner) continue;
                foreach (var h in inner.OfType<JsonObject>().Where(IsOurs).ToList()) inner.Remove(h);
                if (inner.Count == 0) groups.Remove(group);
            }
            if (groups.Count == 0) hooks.Remove(name);
        }
    }

    private static bool IsOurs(JsonObject h) =>
        h["command"] is JsonValue v && v.TryGetValue<string>(out var c) &&
        c.Replace('\\', '/').EndsWith("/wback.exe", StringComparison.OrdinalIgnoreCase);

    private static JsonObject Load(out string original)
    {
        original = File.Exists(SettingsPath) ? File.ReadAllText(SettingsPath) : "{}";
        var node = JsonNode.Parse(original, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return node as JsonObject ?? throw new InvalidOperationException($"{SettingsPath} is not a JSON object");
    }

    private static int Save(JsonObject root, string original, bool dryRun, string verb)
    {
        var text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        if (dryRun)
        {
            Console.WriteLine(root["hooks"]?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "(no hooks)");
            return 0;
        }
        if (text == original) { Console.WriteLine($"Hooks already {verb}; nothing changed."); return 0; }

        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var backup = SettingsPath + ".wispr-back.bak";
        File.WriteAllText(backup, original);
        var tmp = SettingsPath + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, SettingsPath, overwrite: true);
        Console.WriteLine($"Hooks {verb} in {SettingsPath} (backup: {backup}).");
        return 0;
    }
}
