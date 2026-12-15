using System.IO;
using System.Net.Http;

namespace WisprSlop.Core;

/// <summary>Finds the Whisper model on disk, downloading it once on first run.</summary>
public static class ModelStore
{
    private const string BaseUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/";

    public static string ModelsDir { get; } = Path.Combine(AppSettings.Dir, "models");

    public static string PathFor(string model) => Path.Combine(ModelsDir, $"ggml-{model}.bin");

    public static bool IsPresent(string model) => File.Exists(PathFor(model));

    /// <summary>
    /// Downloads the model if missing. Writes to a .part file and renames on success,
    /// so an interrupted download never leaves a truncated model that would crash whisper.cpp.
    /// </summary>
    public static async Task<string> EnsureAsync(string model, IProgress<double>? progress, CancellationToken ct)
    {
        var target = PathFor(model);
        if (File.Exists(target)) return target;

        Directory.CreateDirectory(ModelsDir);
        var part = target + ".part";

        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WisprSlop/1.0");

        using var resp = await http.GetAsync(BaseUrl + $"ggml-{model}.bin",
            HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var total = resp.Content.Headers.ContentLength ?? -1L;
        await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
        {
            var buffer = new byte[1 << 20];
            long done = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                if (total > 0) progress?.Report((double)done / total);
            }
        }

        File.Move(part, target, overwrite: true);
        return target;
    }
}
