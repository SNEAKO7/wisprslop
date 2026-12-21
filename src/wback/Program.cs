using System.Text;
using System.Text.Json.Nodes;
using WisprBack.Core;
using WisprBack.Cli;

Console.OutputEncoding = new UTF8Encoding(false);

// Claude runs hooks with stdin redirected. "wback" with no arguments and piped input is a hook call,
// so the hook command works even where a Claude version ignores the "args" field.
if (args.Length == 0 && Console.IsInputRedirected) return Hook.Run();
if (args.Length == 0) return Usage();

var rest = args.Skip(1).ToArray();
switch (args[0].ToLowerInvariant())
{
    case "hook": return Hook.Run();
    case "say": return Say(rest);
    case "stop": return Simple("stop");
    case "mute": return Simple("mute");
    case "unmute": return Simple("unmute");
    case "repeat": return Simple("repeat");
    case "details": return Simple("details");
    case "translate": return Translate(rest);
    case "do": return Do(rest);
    case "write": return Write(rest);
    case "ping": return Simple("ping");
    case "status": return Status(rest);
    case "digest": return DigestCmd(rest);
    case "install": return Installer.Install(rest.Contains("--dry-run"));
    case "uninstall": return Installer.Uninstall(rest.Contains("--dry-run"));
    case "speech": return Speech(rest);
    case "detect": Console.WriteLine(LanguageDetect.Detect(ReadArgOrStdin(rest))); return 0;
    case "version": case "--version": Console.WriteLine("wback 0.1.0"); return 0;
    default: return Usage();
}

static int Usage()
{
    Console.WriteLine("""
        wback - Wispr Slop's talk-back from the terminal (talks to the Wispr Slop tray app)

        Usage:
          wback say <text> [--force]     Speak text now (--force speaks even when muted)
          wback stop                     Stop speaking
          wback repeat                   Say the last thing again (the summary)
          wback details                  Read the full reply behind the last summary
          wback translate <text|->       Rewrite a rough prompt clearly with the local model
          wback do <command>             Voice control from text: "open notepad", "click save"... on the window in front
          wback write <request>          Write for me from text: writes it, using the window in front, and types it there
          wback status [--speak]         What every Claude session is doing
          wback mute | unmute
          wback ping                     Check the tray app is running
          wback digest [--since 2h|30m|1d|today] [--max-chars N]
                                         Plain-text account of recent sessions (used by the catch-up skill)
          wback install [--dry-run]      Add the talk-back hooks to ~/.claude/settings.json
          wback uninstall [--dry-run]    Remove them again
          wback speech <text|->          Show how a reply would be read aloud
          wback detect <text|->          Show the detected language
          wback hook                     (Claude hook entry point; reads the event from stdin)
        """);
    return 0;
}

static int Say(string[] a)
{
    var force = a.Contains("--force");
    var text = string.Join(' ', a.Where(x => x != "--force"));
    if (text == "-" || text.Length == 0) text = Console.In.ReadToEnd();
    var reply = PipeClient.Send("say", new Dictionary<string, string> { ["text"] = text, ["force"] = force ? "1" : "0" }, waitForReply: true, connectTimeoutMs: 1000);
    return Report(reply);
}

// Prints the local model's translation of a prompt (argument or stdin); exit 1 when there is none.
static int Translate(string[] a)
{
    var reply = PipeClient.Send("translate", new Dictionary<string, string> { ["text"] = ReadArgOrStdin(a) }, waitForReply: true, connectTimeoutMs: 1000);
    if (string.IsNullOrWhiteSpace(reply)) return 1;
    Console.WriteLine(reply);
    return 0;
}

static int Do(string[] a)
{
    var reply = PipeClient.Send("do", new Dictionary<string, string> { ["text"] = ReadArgOrStdin(a) }, waitForReply: true, connectTimeoutMs: 1000);
    if (string.IsNullOrWhiteSpace(reply)) return 1;
    Console.WriteLine(reply.Trim());
    return 0;
}

static int Write(string[] a)
{
    var reply = PipeClient.Send("write", new Dictionary<string, string> { ["text"] = ReadArgOrStdin(a) }, waitForReply: true, connectTimeoutMs: 1000);
    if (string.IsNullOrWhiteSpace(reply)) return 1;
    Console.WriteLine(reply.Trim());
    return 0;
}

static int Simple(string cmd) => Report(PipeClient.Send(cmd, waitForReply: true, connectTimeoutMs: 1000));

static int Status(string[] a)
{
    var reply = PipeClient.Send("status", new Dictionary<string, string> { ["speak"] = a.Contains("--speak") ? "1" : "0" }, waitForReply: true, connectTimeoutMs: 1000);
    if (reply is null)
    {
        // App not running: build the status from today's event log instead.
        var board = new SessionBoard();
        foreach (var e in EventLog.ReadSince(DateTimeOffset.Now.AddHours(-12))) board.Apply(e);
        Console.WriteLine(board.StatusSpeech(DateTimeOffset.Now, Lang.English));
        return 0;
    }
    Console.WriteLine(reply);
    return 0;
}

static int DigestCmd(string[] a)
{
    string? since = null;
    var max = 14000;
    for (var i = 0; i < a.Length; i++)
    {
        if (a[i] == "--since" && i + 1 < a.Length) since = a[++i];
        else if (a[i] == "--max-chars" && i + 1 < a.Length && int.TryParse(a[++i], out var m)) max = m;
    }
    var now = DateTimeOffset.Now;
    var from = Digest.ParseSince(since, now);
    Console.WriteLine(Digest.Build(EventLog.ReadSince(from), from, now, max));
    return 0;
}

static int Speech(string[] a)
{
    var text = ReadArgOrStdin(a);
    var spoken = SpeechText.ForSpeech(text, 0);
    Console.WriteLine(spoken);
    Console.WriteLine();
    Console.WriteLine($"[language: {LanguageDetect.Detect(text)}; chunks: {SpeechText.ChunksForSynthesis(spoken).Count}]");
    return 0;
}

static string ReadArgOrStdin(string[] a)
{
    if (a.Length == 0 || a[0] == "-") return Console.In.ReadToEnd();
    return File.Exists(a[0]) ? File.ReadAllText(a[0]) : string.Join(' ', a);
}

static int Report(string? reply)
{
    if (reply is null)
    {
        Console.Error.WriteLine("Wispr Slop is not running. Start it from the Start menu (Wispr Slop).");
        return 1;
    }
    if (reply.Length > 0) Console.WriteLine(reply);
    return 0;
}
