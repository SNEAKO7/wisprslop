using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WisprBack.Core;

namespace WisprSlop.TalkBack;

/// <summary>
/// Serves \\.\pipe\wispr-back for the hook and the wback CLI: one JSON line per connection,
/// answered with one line when the command has something to say. Only this Windows user can connect.
/// </summary>
internal sealed class PipeServer : IDisposable
{
    private readonly Func<JsonObject, string> _handle;
    private readonly Func<JsonObject, Task<string>?>? _handleSlow;
    private readonly CancellationTokenSource _cts = new();

    /// <param name="handleSlow">Commands that take seconds (null when it does not handle the command): awaited off the
    /// UI thread, so they hold only this listener and the others keep serving hooks.</param>
    public PipeServer(Func<JsonObject, string> handle, Func<JsonObject, Task<string>?>? handleSlow = null)
    {
        _handle = handle;
        _handleSlow = handleSlow;
    }

    public void Start()
    {
        // A few listeners so parallel hook calls (subagents finishing together) never wait.
        for (var i = 0; i < 4; i++) _ = Task.Run(ListenLoop);
    }

    private async Task ListenLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(Paths.PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(_cts.Token);

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                var line = await reader.ReadLineAsync(timeout.Token);
                if (string.IsNullOrWhiteSpace(line)) continue;

                string reply;
                try
                {
                    reply = JsonNode.Parse(line) is not JsonObject msg ? ""
                        : _handleSlow?.Invoke(msg) is { } slow ? await slow
                        : _handle(msg);
                }
                catch (JsonException)
                {
                    reply = "error: bad message";
                }

                if (reply.Length > 0 && server.IsConnected)
                {
                    using var write = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    write.CancelAfter(TimeSpan.FromSeconds(3)); // a slow command may have used up the read timeout
                    var bytes = Encoding.UTF8.GetBytes(reply + "\n");
                    await server.WriteAsync(bytes, write.Token);
                    await server.FlushAsync(write.Token);
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException and not IOException) Log.Error("Pipe error", ex);
                await Task.Delay(100);
            }
        }
    }

    public void Dispose() => _cts.Cancel();
}
