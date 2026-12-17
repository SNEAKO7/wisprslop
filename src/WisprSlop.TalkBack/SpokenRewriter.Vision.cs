using System.IO;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using WisprBack.Core;

namespace WisprSlop.TalkBack;

/// <summary>
/// Voice control's "describe this screenshot": the same local model looks at the image through its image reader
/// (mmproj-F16.gguf, beside the model) and writes what it shows, so an AI chat gets text instead of an image.
/// </summary>
public sealed partial class SpokenRewriter
{
    public const string VisionFile = "mmproj-F16.gguf";

    private const string VisionPrompt = """
        Describe this image so an AI assistant that cannot see it can work with it.
        Say what kind of image it is (app window, web page, chart, diagram, photo, error message...), what it shows,
        its layout, and anything that stands out: errors, warnings, selected items, numbers in charts, arrows in diagrams.
        It comes from a Windows PC. Only state what you can clearly see; never guess. If something is unclear, leave it out.
        Do not copy all the text; it is given separately. Plain sentences, at most 100 words.
        """;

    /// <summary>Whether the image reader is installed (the server loads it when an image is first described).</summary>
    public bool CanSee => File.Exists(_vision);

    // Image requests among _inFlight. Both counts change together under _gate for image requests, so under _gate
    // _inFlight == _visionInFlight means no text request is waiting for or using the server.
    private int _visionInFlight;

    /// <returns>The description, or null when the image reader is missing, the model is busy past the limit, or it fails.</returns>
    public async Task<string?> DescribeImageAsync(byte[] png, TimeSpan limit, CancellationToken ct = default)
    {
        if (_disposed || png.Length == 0 || !Available || !CanSee) return null;

        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        lock (_gate)
        {
            Interlocked.Increment(ref _inFlight);
            _visionInFlight++;
        }
        try
        {
            if (!await EnsureVisionAsync(cts.Token).ConfigureAwait(false)) return null;
            while (BusySafe()) await Task.Delay(50, cts.Token).ConfigureAwait(false);

            var body = new JsonObject
            {
                ["messages"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = VisionPrompt },
                            new JsonObject
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64," + Convert.ToBase64String(png) },
                            },
                        },
                    },
                },
                ["temperature"] = 0.2, ["max_tokens"] = 300,
            };
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync($"http://127.0.0.1:{_port}/v1/chat/completions", content, cts.Token).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"llama-server answered {(int)resp.StatusCode}: {Short(json)}");
            var answer = (JsonNode.Parse(json)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "").Trim();
            Log.Info($"Image described in {sw.ElapsedMilliseconds} ms ({png.Length / 1024} KB): {Short(answer)}");
            return answer.Length > 0 ? answer : null;
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested) Log.Info($"Image description skipped: not done within {limit.TotalSeconds:0.#} s");
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("Image description failed", ex);
            return null;
        }
        finally
        {
            lock (_gate)
            {
                _visionInFlight--;
                Interlocked.Decrement(ref _inFlight);
            }
            Touch();
        }
    }

    /// <summary>
    /// The server with the image reader. It starts text-only (the reader costs ~0.7 GB more VRAM), so the first image
    /// restarts it with the reader once no text request is waiting for or using it (killing the server under a running
    /// request would fail that request). Text requests that come after the switch wait for the new server, which serves
    /// them too, until the idle unload; the next start is text-only again.
    /// </summary>
    private async Task<bool> EnsureVisionAsync(CancellationToken ct)
    {
        var waitLogged = false;
        while (true)
        {
            Task<bool>? ready = null;
            Task wait;
            lock (_gate)
            {
                if (_disposed || DateTime.UtcNow < _retryAfter) return false;
                var current = _ready;
                if (current is null || !ServerUpLocked()) ready = StartLocked(vision: true);
                else if (_readyVision) ready = current;
                else if (current.IsCompleted && Volatile.Read(ref _inFlight) == _visionInFlight)
                {
                    Log.Info("Natural speech model restarting with the image reader");
                    ready = StartLocked(vision: true);
                }
                else if (!waitLogged && current.IsCompleted)
                {
                    waitLogged = true;
                    Log.Info($"Image reader waits for {Volatile.Read(ref _inFlight) - _visionInFlight} text request(s) before the model restarts with it");
                }
                // Otherwise let a text-only server that is still loading finish (killing it mid-load reads as a failed
                // start), or the text requests finish, then look again.
                wait = ready ?? (current!.IsCompleted ? Task.Delay(50, ct) : current);
            }
            if (ready is not null) return await ready.WaitAsync(ct).ConfigureAwait(false);
            await wait.WaitAsync(ct).ConfigureAwait(false);
            if (wait is Task<bool> { Result: false }) return false;
        }
    }
}
