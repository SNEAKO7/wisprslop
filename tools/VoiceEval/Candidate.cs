using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace VoiceEval;

/// <summary>
/// A proposed prompt for SpokenRewriter.Command.cs, run on a llama-server this bench starts with the app's own flags,
/// so the proposal is measured on the same corpus before anyone changes the app. Edit Prompt/Examples/Schema here.
/// </summary>
public sealed partial class CandidateModel : IModel
{
    public const string Prompt = "PLACEHOLDER";

    public static readonly (string Said, string Screen, string Answer)[] Examples = [];

    public static JsonObject Schema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["action"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("open", "switch", "navigate", "click", "type", "key", "search", "system", "read", "describe", "none"),
            },
            ["target"] = new JsonObject { ["type"] = "string", ["maxLength"] = 80 },
            ["text"] = new JsonObject { ["type"] = "string", ["maxLength"] = 300 },
        },
        ["required"] = new JsonArray("action", "target", "text"),
    };

    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(60) };
    private readonly Process _proc;
    private readonly int _port;

    private CandidateModel(Process proc, int port)
    {
        _proc = proc;
        _port = port;
    }

    public string Name => $"candidate prompt on llama-server pid {_proc.Id}";

    public static async Task<CandidateModel> StartAsync(string serverExe, string model)
    {
        var device = FindDevice(serverExe) ?? throw new InvalidOperationException("llama.cpp found no discrete GPU");
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        var psi = new ProcessStartInfo(serverExe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(serverExe)!,
        };
        // The app's flags (SpokenRewriter.StartAsync, text only).
        foreach (var a in new[]
                 {
                     "-m", model, "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture), "-dev", device, "-ngl", "99",
                     "-c", "2048", "-np", "1", "-t", "2", "--reasoning", "off", "--cache-ram", "0", "--no-webui", "--log-colors", "off",
                 })
            psi.ArgumentList.Add(a);
        var proc = Process.Start(psi)!;
        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, _) => { };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        var me = new CandidateModel(proc, port);
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            if (proc.HasExited) { me.Dispose(); throw new InvalidOperationException($"llama-server exited ({proc.ExitCode})"); }
            try
            {
                using var r = await Http.GetAsync($"http://127.0.0.1:{port}/health");
                if (r.StatusCode == HttpStatusCode.OK) return me;
            }
            catch (HttpRequestException) { }
            await Task.Delay(200);
        }
        me.Dispose();
        throw new TimeoutException("llama-server not ready in 90 s");
    }

    public async Task<string?> ChooseAsync(string said, string screen)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = Prompt } };
        foreach (var (s, scr, a) in Examples)
        {
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = $"Command: {s}\n{scr}" });
            messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = a });
        }
        messages.Add(new JsonObject { ["role"] = "user", ["content"] = $"Command: {said.Trim()}\n{screen}" });
        var body = new JsonObject
        {
            ["messages"] = messages, ["temperature"] = 0, ["top_k"] = 1, ["max_tokens"] = 120, ["cache_prompt"] = true,
            ["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject { ["schema"] = Schema() } },
        };
        try
        {
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync($"http://127.0.0.1:{_port}/v1/chat/completions", content);
            var json = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode) { Console.WriteLine($"\nllama-server {(int)resp.StatusCode}: {json[..Math.Min(200, json.Length)]}"); return null; }
            return JsonNode.Parse(json)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\ncandidate request failed: {ex.Message}");
            return null;
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_proc.HasExited) { _proc.Kill(entireProcessTree: true); _proc.WaitForExit(5000); }
        }
        catch (Exception) { }
        _proc.Dispose();
    }

    private static string? FindDevice(string serverExe)
    {
        using var p = Process.Start(new ProcessStartInfo(serverExe, "--list-devices")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var err = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd() + "\n" + err.GetAwaiter().GetResult();
        p.WaitForExit(15000);
        foreach (Match m in DeviceLine().Matches(output))
            if (DiscreteGpu().IsMatch(m.Groups["name"].Value)) return m.Groups["dev"].Value;
        return null;
    }

    [GeneratedRegex(@"^\s*(?<dev>(?:Vulkan|CUDA|ROCm)\d+)\s*:\s*(?<name>[^(\r\n]+)", RegexOptions.Multiline)]
    private static partial Regex DeviceLine();

    [GeneratedRegex(@"NVIDIA|GeForce|RTX|Quadro|Radeon RX|Radeon Pro|Arc\(TM\) [AB]|Arc [AB]\d", RegexOptions.IgnoreCase)]
    private static partial Regex DiscreteGpu();
}
