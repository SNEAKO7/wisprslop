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
/// hold the combo to talk, double-tap it (or add Space) for hands-free, Esc to cancel.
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

            while (Native.GetMessageW(out _, IntPtr.Zero, 0, 0) > 0) { }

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
    /// For sessions the UI ends itself (pill buttons, mic failure). Never call it in response to an
    /// action the hook raised: the hook has already moved on, and may be mid-way through the next tap.
    /// </summary>
    public void ResetToIdle() => _mode = Mode.Idle;

    /// <summary>For hands-free sessions the UI starts (clicking the idle bar): the next combo press ends it.</summary>
    public void SetHandsFree() => _mode = Mode.HandsFree;

    private bool ComboMatches()
    {
        var s = _settings;
        if (!(s.HotkeyCtrl || s.HotkeyWin || s.HotkeyAlt || s.HotkeyShift)) return false;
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

            // Ignore keystrokes we injected ourselves (the mask key and Ctrl+V).
            if (info.dwExtraInfo == (UIntPtr)Native.SlopTag)
                return Native.CallNextHookEx(_hook, nCode, wParam, lParam);

            var msg = (int)wParam;
            var down = msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
            var vk = (int)info.vkCode;

            if (Handle(vk, down))
                return 1; // swallow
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
        var now = Environment.TickCount64;

        if (isModifier)
        {
            var matches = ComboMatches();

            if (!_comboHeld && matches)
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
            else if (_comboHeld && !matches)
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
            return false; // never swallow modifiers: that is what causes stuck keys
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

    private void OnPushToTalkReleased(long now)
    {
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
    /// Releasing Win on its own opens the Start menu. Injecting an unassigned key while Win
    /// is held makes Windows treat Win as used in a chord, so Start stays closed.
    /// </summary>
    private void MaskWindowsKey()
    {
        if (!_win) return;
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
