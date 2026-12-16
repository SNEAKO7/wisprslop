using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using WisprBack.Core;

namespace WisprSlop.TalkBack;

/// <summary>
/// Is any other app recording from a microphone right now? Asks Windows' audio engine for active capture
/// sessions on every enabled input device. Covers calls and voice chat. Our own process is skipped, and that
/// process is now Wispr Slop itself, so its dictation reaches talk back through <see cref="TalkBack.DictationActive"/>.
/// Called only while talk back is speaking or has something waiting, never on a timer when idle.
/// </summary>
internal static class MicMonitor
{
    private static readonly int OwnPid = Environment.ProcessId;

    public static (bool Busy, string App) Check(IReadOnlyCollection<string> ignore)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        using var session = sessions[i];
                        if (session.State != AudioSessionState.AudioSessionStateActive) continue;
                        var pid = (int)session.GetProcessID;
                        if (pid == OwnPid || pid == 0) continue;
                        var name = ProcessName(pid);
                        if (ignore.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase))) continue;
                        return (true, name);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Microphone check failed", ex);
        }
        return (false, "");
    }

    private static string ProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch (ArgumentException)
        {
            return $"process {pid}";
        }
        catch (InvalidOperationException)
        {
            return $"process {pid}";
        }
    }
}
