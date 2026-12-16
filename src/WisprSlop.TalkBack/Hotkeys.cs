using System.Windows.Input;
using System.Windows.Interop;
using WisprBack.Core;

namespace WisprSlop.TalkBack;

/// <summary>
/// Global shortcuts through RegisterHotKey on a message-only window: no keyboard hook, no polling,
/// and Windows tells us when another app already owns a combination. Create and dispose on the UI thread.
/// </summary>
internal sealed class Hotkeys : IDisposable
{
    private readonly HwndSource _window;
    private readonly Dictionary<int, Action> _actions = new();
    private int _nextId = 0x5742;

    public Hotkeys()
    {
        var p = new HwndSourceParameters("WisprSlopTalkBackHotkeys") { Width = 0, Height = 0, ParentWindow = new IntPtr(-3) };
        _window = new HwndSource(p);
        _window.AddHook(WndProc);
    }

    /// <summary>Registers "Ctrl+Alt+J"-style combos. Returns an error message, or null when it worked.</summary>
    public string? Register(string combo, Action action)
    {
        if (string.IsNullOrWhiteSpace(combo)) return null;
        if (!TryParse(combo, out var mods, out var vk)) return $"{combo}: not a valid shortcut";
        var id = _nextId++;
        if (!TalkNative.RegisterHotKey(_window.Handle, id, mods | TalkNative.MOD_NOREPEAT, vk))
            return $"{combo} is already used by another app";
        _actions[id] = action;
        return null;
    }

    internal static bool TryParse(string combo, out uint mods, out uint vk)
    {
        mods = 0;
        vk = 0;
        foreach (var raw in combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= TalkNative.MOD_CONTROL; continue;
                case "alt": mods |= TalkNative.MOD_ALT; continue;
                case "shift": mods |= TalkNative.MOD_SHIFT; continue;
                case "win" or "windows": mods |= TalkNative.MOD_WIN; continue;
            }
            var name = raw.ToLowerInvariant() switch { "esc" => "Escape", "del" => "Delete", var x => raw };
            if (!Enum.TryParse<Key>(name, ignoreCase: true, out var key)) return false;
            vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        }
        return vk != 0 && mods != 0;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == TalkNative.WM_HOTKEY && _actions.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            try { action(); }
            catch (Exception ex) { Log.Error("Hotkey action failed", ex); }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        foreach (var id in _actions.Keys) TalkNative.UnregisterHotKey(_window.Handle, id);
        _window.Dispose();
    }
}
