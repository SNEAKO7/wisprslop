using System.Runtime.InteropServices;

namespace WisprSlop.Core;

public enum HotkeyAction
{
    /// <summary>Combo pressed: start recording in push-to-talk mode.</summary>
    StartPushToTalk,

    /// <summary>Finish recording and transcribe.</summary>
    Stop,

    /// <summary>Throw the recording away (Esc, a too-short tap, or another shortcut was meant).</summary>
    Cancel,

    /// <summary>Keep recording after the keys are released, until the combo is pressed again.</summary>
    EnterHandsFree
}

/// <summary>
/// Global low-level keyboard hook implementing Wispr Flow's gestures on Windows:
/// hold the combo to talk, double-tap it for hands-free, Esc to cancel.
/// The combo is either modifiers only (Ctrl + Win; add Space for hands-free) or modifiers plus a key
/// (Ctrl + Space, the default). The key half of the combo is swallowed so it never reaches the app.
/// Runs on its own thread with its own message loop so typing never waits on the UI.
/// </summary>
public sealed class HotkeyHook : IDisposable
{
    private const long TapMs = 300;       // shorter than this counts as a tap, not a dictation
    private const long DoubleTapMs = 450; // two taps within this window = hands-free

    private enum Mode { Idle, PushToTalk, HandsFree }

    private readonly AppSettings _settings;
    private readonly Action<HotkeyAction> _onAction;
    private readonly Native.HookProc _proc; // kept as a field so the GC never collects it
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hook;

    // Physical modifier state, tracked from hook events (GetAsyncKeyState lags inside the hook).
    private bool _ctrl, _win, _alt, _shift;

    // Written by the hook thread and, for pill-button actions, the UI thread.
    private volatile Mode _mode = Mode.Idle;
    private bool _comboHeld;
    private long _comboDownAt;
    private long _lastTapAt;
    private bool _ignoreNextRelease;
    private bool _swallowSpaceUp, _swallowEscUp;
    private bool _triggerHeld; // the combo's key is down and was swallowed: swallow its repeats and release
    private bool _triggerDown; // the combo's key is physically down (tells a fresh press from auto-repeat)
    private long _lastKeyAt;   // hook thread only

    private const uint RehookMs = 15_000;

    /// <summary>
    /// For a shortcut you tap rather than hold (Ctrl + Alt, the rewrite): letting go of the combo always raises
    /// <see cref="HotkeyAction.Stop"/>, however short the press, unless another key was pressed with it (then
    /// <see cref="HotkeyAction.Cancel"/>, so Ctrl + Alt + D and the like keep working). No double-tap, no hands-free.
    /// </summary>
    public bool ReleaseFires { get; init; }

    /// <summary>You pressed Ctrl + V or Shift + Insert (never Wispr Slop's own paste). Raised on the hook thread.</summary>
    public event Action? PasteKeys;

    public HotkeyHook(AppSettings settings, Action<HotkeyAction> onAction)
    {
        _settings = settings;
        _onAction = onAction;
        _proc = HookCallback;
    }

    public void Start()
    {
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = Native.GetCurrentThreadId();
            _hook = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandleW(null), 0);
            ready.Set();
            if (_hook == IntPtr.Zero) return;

            Native.SetTimer(IntPtr.Zero, UIntPtr.Zero, RehookMs, IntPtr.Zero);
            while (Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                if (msg.message == Native.WM_TIMER) Rehook();

            Native.UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        })
        {
            IsBackground = true,
            Name = "WisprSlop keyboard hook",
            Priority = ThreadPriority.AboveNormal
        };
        _thread.Start();
        ready.Wait();

        if (_hook == IntPtr.Zero)
            throw new InvalidOperationException(
                $"Could not install the keyboard hook (Win32 error {Marshal.GetLastWin32Error()}).");
    }

    /// <summary>
    /// Windows silently removes a low-level keyboard hook whose callback once answered too late (LowLevelHooksTimeout),
    /// e.g. while the PC is swamped or paging, and never says so: the shortcut just stops working until a restart.
    /// Every 15 s, while no key is in play, the hook is put in again. (Windows gives no way to tell a removed hook from a
    /// live one: unhooking a removed one still reports success, so it is simply replaced each time.)
    /// No key can arrive in between: hook callbacks only run while this thread waits in GetMessage. This changes the order
    /// of the app's hooks in Windows' chain; that only matters for combos that overlap, and the default ones don't
    /// (Ctrl + Space and Ctrl + Shift + Space need their modifiers exactly, so Win held rules both out).
    /// </summary>
    private void Rehook()
    {
        if (_mode != Mode.Idle || _comboHeld || _triggerDown || Environment.TickCount64 - _lastKeyAt < 2000) return;
        var fresh = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandleW(null), 0);
        if (fresh == IntPtr.Zero) return; // keep the old one
        var old = _hook;
        _hook = fresh;
        Native.UnhookWindowsHookEx(old);
    }

    /// <summary>
    /// For sessions the UI ends itself (pill buttons, mic failure). Never call it in response to an
    /// action the hook raised: the hook has already moved on, and may be mid-way through the next tap.
    /// </summary>
    public void ResetToIdle() => _mode = Mode.Idle;

    /// <summary>For hands-free sessions the UI starts (clicking the idle bar): the next combo press ends it.</summary>
    public void SetHandsFree() => _mode = Mode.HandsFree;

    /// <summary>Virtual key of the combo's non-modifier key, or 0 for a modifiers-only combo.</summary>
    private int TriggerVk() =>
        string.Equals(_settings.HotkeyKey, "Space", StringComparison.OrdinalIgnoreCase) ? Native.VK_SPACE : 0;

    private bool ComboMatches()
    {
        var s = _settings;
        if (!(s.HotkeyCtrl || s.HotkeyWin || s.HotkeyAlt || s.HotkeyShift)) return false;

        // With a key in the combo the modifiers must match exactly, so Ctrl + Shift + Space etc. still reach apps.
        if (TriggerVk() != 0)
            return _ctrl == s.HotkeyCtrl && _win == s.HotkeyWin && _alt == s.HotkeyAlt && _shift == s.HotkeyShift;

        return (!s.HotkeyCtrl || _ctrl) && (!s.HotkeyWin || _win) &&
               (!s.HotkeyAlt || _alt) && (!s.HotkeyShift || _shift);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode != Native.HC_ACTION)
            return Native.CallNextHookEx(_hook, nCode, wParam, lParam);

        try
        {
            var info = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            _lastKeyAt = Environment.TickCount64;

            // Ignore keystrokes we injected ourselves (the mask key and Ctrl+V).
            if (info.dwExtraInfo == (UIntPtr)Native.SlopTag)
                return Native.CallNextHookEx(_hook, nCode, wParam, lParam);

            var msg = (int)wParam;
            var down = msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
            var vk = (int)info.vkCode;

            if (Handle(vk, down))
                return 1; // swallow
            if (down && !_alt && !_win && (vk == Native.VK_V && _ctrl || vk == Native.VK_INSERT && _shift && !_ctrl))
                PasteKeys?.Invoke();
        }
        catch
        {
            // An exception must never escape into the OS hook chain.
        }

        return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>Updates state for one key event. Returns true to swallow the event.</summary>
    private bool Handle(int vk, bool down)
    {
        var isModifier = UpdateModifier(vk, down);
        if (down) ClearMissedReleases(vk);
        var now = Environment.TickCount64;
        var trigger = TriggerVk();

        if (isModifier)
        {
            var matches = ComboMatches();

            // A modifiers-only combo starts here; one with a key starts when the key goes down.
            if (!_comboHeld && matches && trigger == 0) ComboPressed(now);
            else if (_comboHeld && !matches) ComboReleased(now);
            return false; // never swallow modifiers: that is what causes stuck keys
        }

        if (trigger != 0 && vk == trigger)
        {
            if (down)
            {
                if (_triggerHeld) return true; // auto-repeat while held, even after the modifier was let go
                // Windows' own key state settles a missed key-up: then this is a new press, not auto-repeat.
                var repeat = _triggerDown && Native.IsDown(vk);
                _triggerDown = true;
                if (repeat || !ComboMatches()) return false; // a plain Space, Space held before Ctrl, or another shortcut
                _triggerHeld = true;
                ComboPressed(now);
                return true;
            }

            _triggerDown = false;
            if (!_triggerHeld) return false;
            _triggerHeld = false;
            if (_comboHeld) ComboReleased(now);
            return true;
        }

        // Swallow the key-up half of a key-down we already swallowed.
        if (!down)
        {
            if (vk == Native.VK_SPACE && _swallowSpaceUp) { _swallowSpaceUp = false; return true; }
            if (vk == Native.VK_ESCAPE && _swallowEscUp) { _swallowEscUp = false; return true; }
            return false;
        }

        if (vk == Native.VK_ESCAPE && _mode != Mode.Idle)
        {
            _mode = Mode.Idle;
            if (_comboHeld) _ignoreNextRelease = true;
            _swallowEscUp = true;
            _onAction(HotkeyAction.Cancel);
            return true;
        }

        if (_comboHeld && _mode == Mode.PushToTalk)
        {
            if (vk == Native.VK_SPACE)
            {
                // Combo + Space: switch to hands-free without needing a double-tap.
                _mode = Mode.HandsFree;
                _ignoreNextRelease = true;
                _swallowSpaceUp = true;
                _onAction(HotkeyAction.EnterHandsFree);
                return true;
            }

            // Any other key means the user wanted a Windows shortcut (Ctrl+Win+Left, Ctrl+Win+D...).
            // Drop the recording and let the key through untouched.
            _mode = Mode.Idle;
            _ignoreNextRelease = true;
            _onAction(HotkeyAction.Cancel);
        }

        return false;
    }

    private void ComboPressed(long now)
    {
        _comboHeld = true;
        _comboDownAt = now;
        MaskWindowsKey();

        if (_mode == Mode.HandsFree)
        {
            // Pressing the combo again ends hands-free dictation.
            _mode = Mode.Idle;
            _ignoreNextRelease = true;
            _onAction(HotkeyAction.Stop);
        }
        else if (_mode == Mode.Idle)
        {
            _mode = Mode.PushToTalk;
            _onAction(HotkeyAction.StartPushToTalk);
        }
    }

    private void ComboReleased(long now)
    {
        _comboHeld = false;
        if (_ignoreNextRelease)
        {
            _ignoreNextRelease = false;
        }
        else if (_mode == Mode.PushToTalk)
        {
            OnPushToTalkReleased(now);
        }
    }

    private void OnPushToTalkReleased(long now)
    {
        if (ReleaseFires)
        {
            _mode = Mode.Idle;
            _onAction(HotkeyAction.Stop);
            return;
        }
        if (now - _comboDownAt >= TapMs)
        {
            _mode = Mode.Idle;
            _onAction(HotkeyAction.Stop);
            return;
        }

        // A quick tap. Two in a row means hands-free; a lone tap is discarded.
        if (now - _lastTapAt <= DoubleTapMs)
        {
            _lastTapAt = 0;
            _mode = Mode.HandsFree; // keep the recording that the second press started
            _onAction(HotkeyAction.EnterHandsFree);
        }
        else
        {
            _lastTapAt = now;
            _mode = Mode.Idle;
            _onAction(HotkeyAction.Cancel);
        }
    }

    private bool UpdateModifier(int vk, bool down)
    {
        switch (vk)
        {
            case Native.VK_LCONTROL or Native.VK_RCONTROL or Native.VK_CONTROL: _ctrl = down; return true;
            case Native.VK_LWIN or Native.VK_RWIN: _win = down; return true;
            case 0xA4 or 0xA5 or Native.VK_MENU: _alt = down; return true;
            case 0xA0 or 0xA1 or Native.VK_SHIFT: _shift = down; return true;
            default: return false;
        }
    }

    /// <summary>
    /// The hook never sees a key-up that happens on the lock screen (Win+L, Ctrl+Alt+Del) or while a window of an app
    /// running as administrator has focus (Task Manager, an elevated terminal). The modifier then stayed down here and
    /// the combo stopped matching until that key was pressed again. Before deciding anything, drop the modifiers Windows
    /// says are up. The key of the current event is skipped: Windows updates its state only after the hook returns.
    /// </summary>
    private void ClearMissedReleases(int vk)
    {
        var current = ModifierOf(vk);
        var cleared = "";
        if (_ctrl && current != "Ctrl" && !Native.IsDown(Native.VK_CONTROL)) { _ctrl = false; cleared += " Ctrl"; }
        if (_win && current != "Win" && !Native.IsDown(Native.VK_LWIN) && !Native.IsDown(Native.VK_RWIN)) { _win = false; cleared += " Win"; }
        if (_alt && current != "Alt" && !Native.IsDown(Native.VK_MENU)) { _alt = false; cleared += " Alt"; }
        if (_shift && current != "Shift" && !Native.IsDown(Native.VK_SHIFT)) { _shift = false; cleared += " Shift"; }
        if (cleared.Length > 0) Log.Info($"Keyboard hook had missed the release of{cleared}; cleared");
    }

    private static string ModifierOf(int vk) => vk switch
    {
        Native.VK_LCONTROL or Native.VK_RCONTROL or Native.VK_CONTROL => "Ctrl",
        Native.VK_LWIN or Native.VK_RWIN => "Win",
        0xA4 or 0xA5 or Native.VK_MENU => "Alt",
        0xA0 or 0xA1 or Native.VK_SHIFT => "Shift",
        _ => "",
    };

    /// <summary>
    /// Releasing Win on its own opens the Start menu. Injecting an unassigned key while Win
    /// is held makes Windows treat Win as used in a chord, so Start stays closed.
    /// </summary>
    private void MaskWindowsKey()
    {
        // Alt let go on its own would also open an app's menu bar, so a tapped Ctrl + Alt gets the same mask.
        if (!_win && !(ReleaseFires && _alt)) return;
        Native.SendKey(Native.VK_MASK, keyUp: false);
        Native.SendKey(Native.VK_MASK, keyUp: true);
    }

    public void Dispose()
    {
        if (_threadId != 0)
            Native.PostThreadMessageW(_threadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(1000);
    }
}
