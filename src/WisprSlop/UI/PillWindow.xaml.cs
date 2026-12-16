using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WisprSlop.Core;

namespace WisprSlop.UI;

/// <summary>
/// The floating dictation pill. A thin idle bar at the bottom of the screen that grows into
/// a live waveform while you talk, and into a small caption widget while Wispr Slop speaks.
/// It never takes keyboard focus, so the app you are dictating into (editor, browser,
/// terminal) keeps its caret.
/// </summary>
public partial class PillWindow : Window
{
    private enum State { Idle, Hint, Recording, HandsFree, Processing, Message, Talking }

    /// <summary>Width of the talking widget (voice bars + one line of captions).</summary>
    private const double TalkWidth = 280;

    private static readonly Duration Anim = new(TimeSpan.FromMilliseconds(180));
    private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };

    private readonly DispatcherTimer _frame;
    private readonly DispatcherTimer _messageTimer;
    private State _state = State.Idle;
    private string _hotkeyLabel = "Ctrl + Space";
    private bool _showIdleBar = true;
    private bool _talking;        // a talk session is on (possibly behind a message)
    private string? _caption;     // caption string last laid out
    private IntPtr _hwnd;
    private bool _glassVisible = true;

    /// <summary>Supplies the current microphone level while recording.</summary>
    public Func<float> LevelSource { get; set; } = () => 0f;

    /// <summary>Supplies the current voice level (0..1) while speaking.</summary>
    public Func<float> TalkLevelSource { get; set; } = () => 0f;

    /// <summary>Supplies the words spoken so far; the pill shows the tail that fits.</summary>
    public Func<string> CaptionSource { get; set; } = () => "";

    public event Action? IdleClicked;
    public event Action? CancelClicked;
    public event Action? StopClicked;

    /// <summary>The pill was clicked while talking (= stop speaking).</summary>
    public event Action? TalkClicked;

    public PillWindow()
    {
        InitializeComponent();

        Talk.Width = TalkWidth - 2; // inside the 1 px hairline on each side

        _frame = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _frame.Tick += (_, _) => OnFrame();

        _messageTimer = new DispatcherTimer();
        _messageTimer.Tick += (_, _) =>
        {
            _messageTimer.Stop();
            if (_talking) EnterTalking(); else ShowIdle();
        };

        Pill.SizeChanged += (_, _) =>
        {
            var r = Pill.ActualHeight / 2;
            Pill.CornerRadius = new CornerRadius(r);
            // The sheen covers the upper ~55% and follows the capsule's curve.
            Sheen.Height = Math.Max(0, Pill.ActualHeight * 0.55 - 1);
            Sheen.CornerRadius = new CornerRadius(r, r, 0, 0);
            Rim.CornerRadius = new CornerRadius(Math.Max(0, r - 1));
            UpdateGlass();
        };

        Pill.MouseEnter += (_, _) => { if (_state == State.Idle) ShowHint(); };
        Pill.MouseLeave += (_, _) => { if (_state == State.Hint) ShowIdle(); };
        Pill.MouseLeftButtonUp += OnPillClicked;

        CancelButton.Click += (_, _) => CancelClicked?.Invoke();
        StopButton.Click += (_, _) => StopClicked?.Invoke();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            MakeNonActivating();
            CreateGlass();
        };
        Loaded += (_, _) => PlaceAtBottomCenter();
        LocationChanged += (_, _) => UpdateGlass();
        IsVisibleChanged += (_, _) => UpdateGlass();
    }

    public void Configure(string hotkeyLabel, bool showIdleBar)
    {
        _hotkeyLabel = hotkeyLabel;
        _showIdleBar = showIdleBar;
        if (_state == State.Idle) ShowIdle();
    }

    public void ShowIdle()
    {
        _state = State.Idle;
        _talking = false;
        _frame.Stop();
        Bars.Visual = PillVisual.None;
        SetButtons(false);
        Fade(Live, 0);
        Fade(Talk, 0);
        Fade(Label, 0);
        Resize(40, 8, _showIdleBar ? 0.8 : 0);
    }

    public void ShowRecording(bool handsFree)
    {
        _messageTimer.Stop();
        _state = handsFree ? State.HandsFree : State.Recording;
        _talking = false; // dictation wins; a later StopTalking must not yank the pill to idle
        Bars.Visual = PillVisual.Bars;
        SetButtons(handsFree);
        Fade(Label, 0);
        Fade(Talk, 0);
        Fade(Live, 1);
        Resize(handsFree ? 152 : 104, 34, 1);
        _frame.Start();
        EnsureOnTop();
    }

    public void ShowProcessing()
    {
        _state = State.Processing;
        _talking = false;
        Bars.Visual = PillVisual.Dots;
        SetButtons(false);
        Fade(Label, 0);
        Fade(Talk, 0);
        Fade(Live, 1);
        Resize(104, 34, 1);
        _frame.Start();
    }

    /// <summary>
    /// Shows a short status line, then returns to idle after <paramref name="ms"/> (0 = stay).
    /// If a talk session is on, it returns to the talking widget instead.
    /// </summary>
    public void ShowMessage(string text, bool isError = false, int ms = 2600)
    {
        _state = State.Message;
        _frame.Stop();
        Bars.Visual = PillVisual.None;
        SetButtons(false);
        Label.Text = text;
        Label.Foreground = new System.Windows.Media.SolidColorBrush(isError
            ? System.Windows.Media.Color.FromRgb(0xD7, 0x26, 0x1E)
            : System.Windows.Media.Color.FromRgb(0x1D, 0x1D, 0x1F));
        Fade(Live, 0);
        Fade(Talk, 0);
        Fade(Label, 1);
        Resize(Math.Clamp(MeasureText(text) + 32, 120, 360), 34, 1);
        EnsureOnTop();

        _messageTimer.Stop();
        if (ms > 0)
        {
            _messageTimer.Interval = TimeSpan.FromMilliseconds(ms);
            _messageTimer.Start();
        }
    }

    /// <summary>Grows the pill into the talking widget: voice bars plus live captions.</summary>
    public void ShowTalking()
    {
        _talking = true;
        EnterTalking();
    }

    /// <summary>Ends the talk session; returns to idle only if the talking widget is showing.</summary>
    public void StopTalking()
    {
        _talking = false;
        if (_state == State.Talking) ShowIdle();
    }

    private void EnterTalking()
    {
        _messageTimer.Stop();
        _state = State.Talking;
        TalkBars.Visual = PillVisual.Bars;
        SetButtons(false);
        UpdateCaption();
        Fade(Label, 0);
        Fade(Live, 0);
        Fade(Talk, 1);
        Resize(TalkWidth, 34, 1);
        _frame.Start();
        EnsureOnTop();
    }

    private void ShowHint()
    {
        _state = State.Hint;
        Label.Text = $"Hold {_hotkeyLabel} to dictate · click for hands-free";
        Label.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x3A, 0x3C));
        Fade(Label, 1);
        Resize(Math.Clamp(MeasureText(Label.Text) + 32, 120, 360), 30, 1);
    }

    private void OnFrame()
    {
        if (_state == State.Talking)
        {
            TalkBars.Tick(TalkLevelSource());
            UpdateCaption();
        }
        else Bars.Tick(LevelSource());
    }

    /// <summary>Live-caption style: the last words that fit on the line, "…" when the front was dropped.</summary>
    private void UpdateCaption()
    {
        var text = CaptionSource() ?? "";
        if (text == _caption) return;
        var max = Caption.ActualWidth;
        if (max <= 0) return; // not laid out yet; try again next frame
        _caption = text;

        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            // Voice still loading.
            Caption.Text = "…";
            Caption.Opacity = 0.4;
            return;
        }
        Caption.Opacity = 1;

        var from = words.Length - 1;
        while (from > 0 && Measure(Caption, Tail(words, from - 1)) <= max) from--;
        var line = Tail(words, from);
        // A single word wider than the line (a URL, say): keep its end.
        while (line.Length > 1 && Measure(Caption, line) > max) line = "…" + line[2..];
        Caption.Text = line;
    }

    private static string Tail(string[] words, int from) =>
        (from > 0 ? "… " : "") + string.Join(' ', words, from, words.Length - from);

    private void OnPillClicked(object sender, MouseButtonEventArgs e)
    {
        if (_state is State.Idle or State.Hint) IdleClicked?.Invoke();
        else if (_talking) TalkClicked?.Invoke();
    }

    private void SetButtons(bool visible)
    {
        var v = visible ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Visibility = v;
        StopButton.Visibility = v;
    }

    private void Resize(double width, double height, double opacity)
    {
        Pill.BeginAnimation(WidthProperty, new DoubleAnimation(width, Anim) { EasingFunction = Ease });
        Pill.BeginAnimation(HeightProperty, new DoubleAnimation(height, Anim) { EasingFunction = Ease });
        Pill.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity, Anim) { EasingFunction = Ease });
        _glassVisible = opacity > 0;
        UpdateGlass();
    }

    private static void Fade(UIElement el, double to) =>
        el.BeginAnimation(OpacityProperty, new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(140))));

    private double MeasureText(string text) => Measure(Label, text);

    private double Measure(TextBlock tb, string text)
    {
        var ft = new System.Windows.Media.FormattedText(text,
            System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new System.Windows.Media.Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch),
            tb.FontSize, tb.Foreground, VisualTreeHelperDpi());
        return ft.WidthIncludingTrailingWhitespace;
    }

    private double VisualTreeHelperDpi() => System.Windows.Media.VisualTreeHelper.GetDpi(this).PixelsPerDip;

    /// <summary>Bottom-centre of the primary monitor's work area, just above the taskbar.</summary>
    private void PlaceAtBottomCenter()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - Width) / 2;
        Top = wa.Bottom - Height - 6;
    }

    private void EnsureOnTop()
    {
        // Full-screen apps can push us down; re-assert without activating.
        Topmost = false;
        Topmost = true;
        UpdateGlass();
    }

    /// <summary>
    /// WS_EX_NOACTIVATE: clicks on the pill never move focus away from the target app.
    /// WS_EX_TOOLWINDOW: keeps it out of Alt+Tab.
    /// </summary>
    private void MakeNonActivating()
    {
        var ex = Native.GetWindowLongW(_hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongW(_hwnd, Native.GWL_EXSTYLE, ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
    }

    // ---- Liquid Glass backdrop -------------------------------------------------------------
    // The frosted blur comes from DWM (acrylic accent). DWM frosts a window's whole rectangle
    // and ignores window regions, and this window must stay layered (per-pixel alpha for the
    // capsule's soft edge and shadow). So the blur lives in a separate borderless popup kept
    // directly under the pill and resized with it. DWM rounds that popup's corners (8 px) and it
    // is inset just enough to stay inside the capsule; the pill's tint, hairline and rim cover
    // the seam, so no hard edge shows.

    private HwndSource? _glass;

    private void CreateGlass()
    {
        _glass = new HwndSource(new HwndSourceParameters("WisprSlopGlass")
        {
            WindowStyle = WsPopup,
            ExtendedWindowStyle = Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | WsExTopmost,
            Width = 0,
            Height = 0,
        });
        var h = _glass.Handle;
        var round = DwmwcpRound;
        DwmSetWindowAttribute(h, DwmwaWindowCornerPreference, ref round, sizeof(int));
        var noBorder = DwmwaColorNone;
        DwmSetWindowAttribute(h, DwmwaBorderColor, ref noBorder, sizeof(int));

        var accent = new AccentPolicy { AccentState = AccentEnableAcrylicBlurBehind, GradientColor = 0x10FFFFFF };
        var size = Marshal.SizeOf<AccentPolicy>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new WindowCompositionAttributeData { Attribute = WcaAccentPolicy, Data = ptr, SizeOfData = size };
            SetWindowCompositionAttribute(h, ref data);
        }
        finally { Marshal.FreeHGlobal(ptr); }

        Closed += (_, _) => _glass.Dispose();
    }

    // WPF draws this layered window a few frames after layout, while the popup moves at once.
    // So the popup takes the smallest pill size of the last GlassLagMs: it trails a growing pill
    // and leads a shrinking one, never poking out; a settle timer then snaps it to the final size.
    private const int GlassLagMs = 70;
    private readonly Queue<(long T, double W, double H)> _glassTrail = new();
    private DispatcherTimer? _glassSettle;

    /// <summary>Call on any pill size / position / visibility change.</summary>
    private void UpdateGlass()
    {
        if (_glass == null) return;
        var now = Environment.TickCount64;
        _glassTrail.Enqueue((now, Pill.ActualWidth, Pill.ActualHeight));
        while (now - _glassTrail.Peek().T > GlassLagMs) _glassTrail.Dequeue();
        PlaceGlass(_glassTrail.Min(e => e.W), _glassTrail.Min(e => e.H));

        if (_glassSettle == null)
        {
            _glassSettle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(GlassLagMs + 10) };
            _glassSettle.Tick += (_, _) =>
            {
                _glassSettle.Stop();
                _glassTrail.Clear();
                PlaceGlass(Pill.ActualWidth, Pill.ActualHeight);
            };
        }
        _glassSettle.Stop();
        _glassSettle.Start();
    }

    /// <summary>Puts the blur popup under a capsule of the given size (hidden for the thin idle bar / hidden pill).</summary>
    private void PlaceGlass(double width, double height)
    {
        if (_glass == null) return;
        if (!_glassVisible || !IsVisible || height < 20)
        {
            SetWindowPos(_glass.Handle, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpHideWindow);
            return;
        }

        // The pill is centred horizontally and sits on the window's bottom margin (device pixels).
        var s = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
        var tl = Pill.PointToScreen(new Point(0, 0));
        var cx = tl.X + Pill.ActualWidth * s / 2;
        var bottom = tl.Y + Pill.ActualHeight * s;
        double w = width * s, ht = height * s;
        // Inset so DWM's 8 px corner fits inside the capsule's round ends: 2 px top/bottom,
        // and horizontally whatever the curve needs (about 3 px at the 34 px height).
        double r = ht / 2, c = 8 * s, dy = 2 * s;
        var dx = r - c - Math.Sqrt(Math.Max(0, (r - c) * (r - c) - (r - dy - c) * (r - dy - c)));
        var left = (int)Math.Ceiling(cx - w / 2 + dx);
        var top = (int)Math.Ceiling(bottom - ht + dy);
        var right = (int)Math.Floor(cx + w / 2 - dx);
        var bot = (int)Math.Floor(bottom - dy);
        // Directly below the pill in z-order.
        SetWindowPos(_glass.Handle, _hwnd, left, top, right - left, bot - top, SwpNoActivate | SwpShowWindow);
    }

    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsExTopmost = 0x00000008;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040, SwpHideWindow = 0x0080;
    private const int DwmwaWindowCornerPreference = 33, DwmwcpRound = 2;
    private const int DwmwaBorderColor = 34, DwmwaColorNone = unchecked((int)0xFFFFFFFE);
    private const int WcaAccentPolicy = 19;
    private const int AccentEnableAcrylicBlurBehind = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor; // AABBGGRR
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
