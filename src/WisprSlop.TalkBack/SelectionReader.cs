using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace WisprSlop.TalkBack;

/// <summary>
/// Gets the text you selected in any app, for "read this to me": copies it with Ctrl+C, reads it, then puts
/// your clipboard back. In terminals Ctrl+C would interrupt the running program, so there it only reads
/// what you already copied. Runs on the UI thread (the clipboard needs STA).
/// </summary>
internal static class SelectionReader
{
    private static readonly HashSet<string> Terminals = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "OpenConsole", "conhost", "cmd", "powershell", "pwsh", "wezterm-gui", "alacritty",
        "mintty", "Hyper", "Tabby", "WarpTerminal", "kitty", "bash", "wsl", "ubuntu",
    };

    public static async Task<string> ReadAsync()
    {
        var until = DateTime.UtcNow.AddSeconds(2);
        while (TalkNative.AnyModifierDown() && DateTime.UtcNow < until) await Task.Delay(15);

        if (Terminals.Contains(TalkNative.ForegroundProcessName())) return ClipboardText();

        var before = TalkNative.GetClipboardSequenceNumber();
        var original = Snapshot();
        TalkNative.SendCopy();

        var deadline = DateTime.UtcNow.AddMilliseconds(600);
        while (TalkNative.GetClipboardSequenceNumber() == before && DateTime.UtcNow < deadline) await Task.Delay(20);
        if (TalkNative.GetClipboardSequenceNumber() == before) return ClipboardText(); // nothing selected: use what you copied

        await Task.Delay(30);
        var text = ClipboardText();
        if (original is not null) WithRetry(() => Clipboard.SetDataObject(original, copy: true));
        return text;
    }

    private static string ClipboardText()
    {
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
        catch (COMException) { return ""; }
        catch (ExternalException) { return ""; }
    }

    private static DataObject? Snapshot()
    {
        try
        {
            var current = Clipboard.GetDataObject();
            if (current is null) return null;
            var copy = new DataObject();
            foreach (var format in current.GetFormats(autoConvert: false))
            {
                try
                {
                    var data = current.GetData(format, autoConvert: false);
                    if (data is not null) copy.SetData(format, data);
                }
                catch (Exception ex) when (ex is COMException or ExternalException or OutOfMemoryException or IOException)
                {
                    // Some formats (delayed rendering, private) cannot be read back; skip them.
                }
            }
            return copy.GetFormats().Length > 0 ? copy : null;
        }
        catch (Exception ex) when (ex is COMException or ExternalException)
        {
            return null;
        }
    }

    private static void WithRetry(Action action)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try { action(); return; }
            catch (ExternalException) { Thread.Sleep(20); }
        }
    }
}
