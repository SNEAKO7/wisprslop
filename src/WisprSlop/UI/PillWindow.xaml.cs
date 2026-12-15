using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WisprSlop.Core;

namespace WisprSlop.UI;

/// <summary>
/// The floating dictation pill. A thin idle bar at the bottom of the screen that grows into
/// a live waveform while you talk. It never takes keyboard focus, so the app you are
/// dictating into (editor, browser, terminal) keeps its caret.
/// </summary>
public partial class PillWindow : Window
{
    private enum State { Idle, Hint, Recording, HandsFree, Processing, Message }

    private static readonly Duration Anim = new(TimeSpan.FromMilliseconds(180));
    private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };

    private readonly DispatcherTimer _frame;
    private readonly DispatcherTimer _messageTimer;
    private State _state = State.Idle;
    private string _hotkeyLabel = "Ctrl + Win";
    private bool _showIdleBar = true;

    /// <summary>Supplies the current microphone level while recording.</summary>
    public Func<float> LevelSource { get; set; } = () => 0f;

    public event Action? IdleClicked;
    public event Action? CancelClicked;
    public event Action? StopClicked;

    public PillWindow()
    {
        InitializeComponent();

        _frame = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _frame.Tick += (_, _) => Bars.Tick(LevelSource());

        _messageTimer = new DispatcherTimer();
        _messageTimer.Tick += (_, _) => { _messageTimer.Stop(); ShowIdle(); };

        Pill.SizeChanged += (_, _) =>
        {
            var r = Pill.ActualHeight / 2;
            Pill.CornerRadius = new CornerRadius(r);
            // The sheen covers the upper ~55% and follows the capsule's curve.
            Sheen.Height = Math.Max(0, Pill.ActualHeight * 0.55 - 1);
            Sheen.CornerRadius = new CornerRadius(r, r, 0, 0);
        };

        Pill.MouseEnter += (_, _) => { if (_state == State.Idle) ShowHint(); };
        Pill.MouseLeave += (_, _) => { if (_state == State.Hint) ShowIdle(); };
        Pill.MouseLeftButtonUp += OnPillClicked;

        CancelButton.Click += (_, _) => CancelClicked?.Invoke();
        StopButton.Click += (_, _) => StopClicked?.Invoke();

        SourceInitialized += (_, _) => MakeNonActivating();
        Loaded += (_, _) => PlaceAtBottomCenter();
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
        _frame.Stop();
        Bars.Visual = PillVisual.None;
        SetButtons(false);
        Fade(Live, 0);
        Fade(Label, 0);
        Resize(40, 8, _showIdleBar ? 0.8 : 0);
    }

    public void ShowRecording(bool handsFree)
    {
        _messageTimer.Stop();
        _state = handsFree ? State.HandsFree : State.Recording;
        Bars.Visual = PillVisual.Bars;
        SetButtons(handsFree);
        Fade(Label, 0);
        Fade(Live, 1);
        Resize(handsFree ? 152 : 104, 34, 1);
        _frame.Start();
        EnsureOnTop();
    }

    public void ShowProcessing()
    {
        _state = State.Processing;
        Bars.Visual = PillVisual.Dots;
        SetButtons(false);
        Fade(Label, 0);
        Fade(Live, 1);
        Resize(104, 34, 1);
        _frame.Start();
    }

    /// <summary>Shows a short status line, then returns to idle after <paramref name="ms"/> (0 = stay).</summary>
    public void ShowMessage(string text, bool isError = false, int ms = 2600)
    {
        _state = State.Message;
        _frame.Stop();
        Bars.Visual = PillVisual.None;
        SetButtons(false);
        Label.Text = text;
        Label.Foreground = new System.Windows.Media.SolidColorBrush(isError
            ? System.Windows.Media.Color.FromRgb(0xF8, 0x71, 0x71)
            : System.Windows.Media.Color.FromRgb(0xE6, 0xE7, 0xEC));
        Fade(Live, 0);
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

    private void ShowHint()
    {
        _state = State.Hint;
        Label.Text = $"Hold {_hotkeyLabel} to dictate · click for hands-free";
        Label.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xCA, 0xD1));
        Fade(Label, 1);
        Resize(Math.Clamp(MeasureText(Label.Text) + 32, 120, 360), 30, 1);
    }

    private void OnPillClicked(object sender, MouseButtonEventArgs e)
    {
        if (_state is State.Idle or State.Hint) IdleClicked?.Invoke();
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
    }

    private static void Fade(UIElement el, double to) =>
        el.BeginAnimation(OpacityProperty, new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(140))));

    private double MeasureText(string text)
    {
        var ft = new System.Windows.Media.FormattedText(text,
            System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new System.Windows.Media.Typeface(Label.FontFamily, Label.FontStyle, Label.FontWeight, Label.FontStretch),
            Label.FontSize, Label.Foreground, VisualTreeHelperDpi());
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
    }

    /// <summary>
    /// WS_EX_NOACTIVATE: clicks on the pill never move focus away from the target app.
    /// WS_EX_TOOLWINDOW: keeps it out of Alt+Tab.
    /// </summary>
    private void MakeNonActivating()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = Native.GetWindowLongW(hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongW(hwnd, Native.GWL_EXSTYLE, ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
    }
}
