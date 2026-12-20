using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace WisprSlop.Core;

/// <summary>
/// Puts text into whichever app has focus. Uses the same method Wispr Flow uses on Windows:
/// place the text on the clipboard, send Ctrl+V, then restore what was there before.
/// This works in editors, browsers, the Claude app, Windows Terminal, PowerShell and cmd.
/// Must be called on an STA thread (the WPF UI thread).
/// </summary>
public static class TextInjector
{
    // While a restore is pending the clipboard holds our own dictated text, so a second dictation
    // must reuse the user's real clipboard captured by the first, not snapshot our text.
    private static DataObject? _original;
    private static int _generation;

    public static async Task InsertAsync(string text, AppSettings settings)
    {
        if (string.IsNullOrEmpty(text)) return;

        // If the user is still holding Ctrl/Win, our Ctrl+V would become Ctrl+Win+V.
        await WaitForModifiersReleasedAsync(TimeSpan.FromSeconds(2));

        if (settings.InsertMode == InsertMode.Type)
        {
            Native.SendUnicode(OneLine(text));
            return;
        }

        var restorePending = _generation != 0;
        var original = restorePending ? _original : Snapshot();
        if (!TrySetText(text))
        {
            // Clipboard locked by another process: typing still gets the words in.
            Native.SendUnicode(OneLine(text));
            return;
        }

        var ourSeq = Native.GetClipboardSequenceNumber();
        await Task.Delay(25); // let the clipboard owner change propagate before pasting
        Native.SendChord(Native.VK_CONTROL, Native.VK_V);

        _original = original;
        var gen = ++_generation;
        _ = RestoreLaterAsync(gen, ourSeq, Math.Max(300, settings.ClipboardRestoreDelayMs));
    }

    /// <summary>
    /// Typing a newline presses Enter, which sends the message in chat apps. Typed text never has one; only a paste
    /// keeps line breaks.
    /// </summary>
    private static string OneLine(string text) =>
        text.Replace("\r", "").Replace("\n\n", " ").Replace('\n', ' ');

    /// <summary>
    /// Wispr Flow leaves the text on the clipboard for ~3 s so Ctrl+V can repeat it, then puts
    /// the user's clipboard back. Runs detached so the next dictation never waits on it.
    /// </summary>
    private static async Task RestoreLaterAsync(int gen, uint ourSeq, int delayMs)
    {
        await Task.Delay(delayMs);
        if (gen != _generation) return; // a newer dictation now owns the restore

        // Only restore if nobody has copied anything since; never clobber a newer copy.
        if (_original is not null && Native.GetClipboardSequenceNumber() == ourSeq)
            TryRestore(_original);

        _original = null;
        _generation = 0;
    }

    private static async Task WaitForModifiersReleasedAsync(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until &&
               (Native.IsDown(Native.VK_LWIN) || Native.IsDown(Native.VK_RWIN) ||
                Native.IsDown(Native.VK_CONTROL) || Native.IsDown(Native.VK_MENU) ||
                Native.IsDown(Native.VK_SHIFT)))
        {
            await Task.Delay(15);
        }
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
                catch
                {
                    // Some formats (delayed-render, private) cannot be read back; skip them.
                }
            }
            return copy.GetFormats().Length > 0 ? copy : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TrySetText(string text)
    {
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, text);
        data.SetData(DataFormats.Text, text);

        // Keep dictation out of Win+V history and the cloud clipboard.
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[4]));

        return WithRetry(() => Clipboard.SetDataObject(data, copy: true));
    }

    private static void TryRestore(DataObject snapshot) =>
        WithRetry(() => Clipboard.SetDataObject(snapshot, copy: true));

    // Another process often holds the clipboard open for a few ms; retry briefly.
    private static bool WithRetry(Action action)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                action();
                return true;
            }
            catch (COMException)
            {
                Thread.Sleep(20);
            }
            catch (ExternalException)
            {
                Thread.Sleep(20);
            }
        }
        return false;
    }
}
