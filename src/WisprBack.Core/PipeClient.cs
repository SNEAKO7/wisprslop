using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace WisprBack.Core;

/// <summary>
/// Talks to the tray app over the named pipe \\.\pipe\wispr-back: one JSON line in, optionally one line back.
/// Fails fast and silently when the app is not running, so hooks never slow Claude down.
/// </summary>
public static class PipeClient
{
    public static bool AppRunning()
    {
        if (!Mutex.TryOpenExisting(Paths.AppMutexName, out var m)) return false;
        m.Dispose();
        return true;
    }

    public static string? Send(string cmd, IReadOnlyDictionary<string, string>? args = null, string? rawEvent = null,
        bool waitForReply = false, int connectTimeoutMs = 60)
    {
        if (!AppRunning()) return null;
        try
        {
            using var pipe = new NamedPipeClientStream(".", Paths.PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(connectTimeoutMs);

            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("cmd", cmd);
                if (args is not null)
                    foreach (var (k, v) in args) w.WriteString(k, v);
                if (rawEvent is not null)
                {
                    w.WritePropertyName("event");
                    w.WriteRawValue(rawEvent, skipInputValidation: false);
                }
                w.WriteEndObject();
            }
            ms.WriteByte((byte)'\n');
            pipe.Write(ms.GetBuffer(), 0, (int)ms.Length);
            pipe.Flush();

            if (!waitForReply) return "";
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            var reply = new StringBuilder();
            string? line;
            while ((line = reader.ReadLine()) is not null) reply.AppendLine(line);
            return reply.ToString().TrimEnd();
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
