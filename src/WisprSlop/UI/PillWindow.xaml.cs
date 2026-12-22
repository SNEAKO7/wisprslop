using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using WisprSlop.Core;

namespace WisprSlop.UI;

/// <summary>
/// The floating dictation pill. A thin idle bar at the bottom of the screen that grows into
/// a live waveform while you talk, and into a small caption card while Wispr Slop speaks.
/// It never takes keyboard focus, so the app you are dictating into (editor, browser,
/// terminal) keeps its caret.
/// </summary>
public partial class PillWindow : Window
{
    private enum State { Idle, Hint, Recording, HandsFree, Processing, Message, Talking, Held, HeldSmall }

    // Talking card: a small portrait card, iOS-widget style.
    private const double CardWidth = 240;
    private const double CardHeight = 260;
    private const double CardRadius = 24;
    private const int CaptionKeepChars = 1500; // past this, older text is dropped (it is long gone above the fade)
    private const int CaptionTrimTo = 900;
    private const int OpenGlassMs = 33;    // glass refresh while open (~30 fps; skipped when nothing changed behind)
    private const int IdleGlassMs = 100;   // the idle bar: clear enough to see what moves behind it

    private static readonly Duration Anim = new(TimeSpan.FromMilliseconds(180));
    private static readonly Duration ToneFade = new(TimeSpan.FromMilliseconds(220));
    private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };

    // Content and edge colours for a light backdrop (dark ink) and a dark one (white ink).
    private static readonly Color InkOnLight = Color.FromRgb(0x1D, 0x1D, 0x1F), InkOnDark = Colors.White;
    private static readonly Color ErrorOnLight = Color.FromRgb(0xD7, 0x26, 0x1E), ErrorOnDark = Color.FromRgb(0xFF, 0x8A, 0x80);
    private static readonly Color EdgeOnLight = Color.FromArgb(0x73, 0, 0, 0), EdgeOnDark = Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF);
    private static readonly Color VignetteOnLight = Color.FromArgb(0x2E, 0, 0, 0), VignetteOnDark = Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF);

    private readonly DispatcherTimer _messageTimer;
    private readonly SolidColorBrush _ink = new(InkOnLight);
    private readonly SolidColorBrush _errorInk = new(ErrorOnLight);
    private readonly SolidColorBrush _edge = new(EdgeOnLight);
    private readonly GradientStop[] _rim = [new(EdgeOnLight, 0), new(EdgeOnLight, 0.5), new(EdgeOnLight, 1)];
    private readonly SolidColorBrush _vignette = new(VignetteOnLight);
    private readonly ImageBrush _glassBrush = new() { ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
    private State _state = State.Idle;
    private string _hotkeyLabel = "Ctrl + Space";
    private bool _showIdleBar = true;
    private bool _talking;        // a talk session is on (possibly behind a message)
    private string? _caption;     // caption string last shown
    private int _captionStart;    // where the shown part of the caption starts
    private bool _onDark;         // the backdrop is dark: white content and edges
    private bool _glassVisible = true;
    private int _landing;         // counts looks, so a landing the pill has moved on from does nothing
    private GlassBackdrop? _backdrop;
    private IntPtr _hwnd;
    private IntPtr _monitor;      // monitor the pill is on
    private int? _hz;             // its refresh rate; every animation runs at it
    private bool _live;           // per-frame updates on (bars, dots, captions)
    private TimeSpan _lastFrame;
    private readonly Brush? _captionFade; // top fade, only while the captions overflow

    /// <summary>Waiting for words: nothing newer is on the pill.</summary>
    public bool IsWaiting => _state == State.Processing;

    /// <summary>Supplies the current microphone level while recording.</summary>
    public Func<float> LevelSource { get; set; } = () => 0f;

    /// <summary>Supplies the current voice level (0..1) while speaking.</summary>
    public Func<float> TalkLevelSource { get; set; } = () => 0f;

    /// <summary>Supplies the words spoken so far; the card shows the most recent lines.</summary>
    public Func<string> CaptionSource { get; set; } = () => "";

    /// <summary>The slime that takes the pill's place while your words are transcribed; null or no motion: moving dots.</summary>
    internal VenomOverlay? Slime { get; set; }

    public event Action? IdleClicked;
    public event Action? CancelClicked;
    public event Action? StopClicked;

    /// <summary>The pill was clicked while talking (= stop speaking).</summary>
    public event Action? TalkClicked;

    /// <summary>The pill was right-clicked: open Wispr Slop's menu.</summary>
    public event Action? MenuRequested;

    public PillWindow()
    {
        InitializeComponent();

        Talk.Width = CardWidth - 2;   // inside the 1 px hairline on each side
        Talk.Height = CardHeight - 2;
        Pill.BorderBrush = new LinearGradientBrush(new GradientStopCollection(_rim), new Point(0, 0), new Point(1, 1));
        _edge.Changed += (_, _) => ShadeRim(); // also on every step of its colour fade
        Vignette.BorderBrush = _vignette;
        Label.Foreground = _ink;
        Caption.Foreground = _ink;
        Bars.Fill = _ink;
        TalkBars.Fill = _ink;
        CancelGlyph.Stroke = _ink;
        InitHeld();

        _messageTimer = new DispatcherTimer();
        _messageTimer.Tick += (_, _) =>
        {
            _messageTimer.Stop();
            if (_talking) EnterTalking(); else ShowIdle();
        };

        Pill.SizeChanged += (_, _) =>
        {
            // A capsule while short, an iOS-widget card once tall.
            var r = Math.Min(Pill.ActualHeight / 2, CardRadius);
            Pill.CornerRadius = new CornerRadius(r);
            var ri = Math.Max(0, r - 1);
            Inner.Clip = new RectangleGeometry(new Rect(0, 0, Inner.ActualWidth, Inner.ActualHeight), ri, ri);
            Vignette.CornerRadius = new CornerRadius(ri + 3);
            // On the thin idle bar the vignette's two edges would meet and fill it with white.
            Vignette.Opacity = GlassBackdrop.Strength(Pill.ActualHeight);
            ShadeRim();
            RefreshGlass();
        };

        // Captions sit centred while they fit; once they overflow, the newest line stays at the bottom and older
        // lines scroll up under a top fade. Either way, lines glide up as a new one wraps in.
        _captionFade = CaptionHost.OpacityMask;
        CaptionHost.OpacityMask = null;
        CaptionHost.SizeChanged += (_, _) => FitCaption();
        Caption.SizeChanged += (_, e) =>
        {
            var centred = Caption.VerticalAlignment == VerticalAlignment.Center;
            FitCaption();
            var grew = e.NewSize.Height - e.PreviousSize.Height;
            if (_state == State.Talking && e.PreviousSize.Height > 0 && grew > 0)
                CaptionShift.BeginAnimation(TranslateTransform.YProperty,
                    Paced(new DoubleAnimation(centred ? grew / 2 : grew, 0, new Duration(TimeSpan.FromMilliseconds(200))) { EasingFunction = Ease }));
        };

        Pill.MouseEnter += (_, _) => { if (_state == State.Idle) ShowHint(); };
        Pill.MouseLeave += (_, _) => { if (_state == State.Hint) ShowIdle(); };
        Pill.MouseLeftButtonUp += OnPillClicked;
        Pill.MouseRightButtonUp += (_, e) => { e.Handled = true; MenuRequested?.Invoke(); };

        CancelButton.Click += (_, _) => CancelClicked?.Invoke();
        StopButton.Click += (_, _) => StopClicked?.Invoke();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            MakeNonActivating();
            ReadRefreshRate();
            HwndSource.FromHwnd(_hwnd).AddHook(WndProc);
            StartGlass();
        };
        Loaded += (_, _) => PlaceAtBottomCenter();
        LocationChanged += (_, _) =>
        {
            if (MonitorFromWindow(_hwnd, MonitorDefaultToNearest) != _monitor) ReadRefreshRate();
            RefreshGlass();
        };
        IsVisibleChanged += (_, _) => RefreshGlass();
        DpiChanged += (_, _) =>
        {
            // Moved to a screen with other scaling (WPF has already rescaled the window).
            ReadRefreshRate();
            if (_backdrop != null) CreateBackdrop();
            PlaceAtBottomCenter();
        };
        Closed += (_, _) => { SetLive(false); _backdrop?.Dispose(); };
    }

    public void Configure(string hotkeyLabel, bool showIdleBar)
    {
        _hotkeyLabel = hotkeyLabel;
        _showIdleBar = showIdleBar;
        if (_state == State.Idle) ShowIdle();
    }

    public void ShowIdle() => GoIdle(null);

    private void GoIdle(Duration? over)
    {
        _talking = false;
        if (_held is not null)
        {
            ReturnToHeld();
            return;
        }
        _state = State.Idle;
        HideHeld();
        SetLive(false);
        Bars.Visual = PillVisual.None;
        SetButtons(false);
        Fade(Live, 0);
        Fade(Talk, 0);
        Fade(Label, 0);
        Resize(40, 8, _showIdleBar ? 1 : 0, over);
    }

    public void ShowRecording(bool handsFree)
    {
        Slime?.Drop(); // still away with the last words: the pill must show at once that it listens
        _messageTimer.Stop();
        _state = handsFree ? State.HandsFree : State.Recording;
        HideHeld();
        _talking = false; // dictation wins; a later StopTalking must not yank the pill to idle
        Bars.Visual = PillVisual.Bars;
        SetButtons(handsFree);
        Fade(Label, 0);
        Fade(Talk, 0);
        Fade(Live, 1, AfterCardMs);
        Resize(handsFree ? 152 : 104, 34, 1);
        SetLive(true);
        EnsureOnTop();
    }

    /// <param name="spot">Where the words will go in (device pixels), when that is known: the slime waits there.</param>
    public void ShowProcessing(Task<Rect?>? spot = null)
    {
        _state = State.Processing;
        HideHeld();
        _talking = false;
        Bars.Visual = PillVisual.Dots;
        SetButtons(false);
        Fade(Label, 0);
        Fade(Talk, 0);
        if (Slime is { } slime) _ = BecomeSlimeAsync(slime, spot);
        else ShowDots();
    }

    private void ShowDots()
    {
        Fade(Live, 1);
        Resize(104, 34, 1);
        SetLive(true);
    }

    /// <summary>The pill gives way to the slime once that covers it; whatever the pill shows next brings it back.</summary>
    private async Task BecomeSlimeAsync(VenomOverlay slime, Task<Rect?>? spot)
    {
        Fade(Live, 0);
        _landing++; // a landing under way turns back into the slime
        var shown = await slime.WaitAsync(Shape(Pill.ActualWidth, Pill.ActualHeight), spot);
        if (_state != State.Processing) return; // the words were quicker
        if (shown) Vanish();
        else ShowDots();
    }

    /// <summary>Hides the pill for a rewrite once the slime's glass covers it, in the same shape.</summary>
    public async Task GiveWayAsync()
    {
        _state = State.Processing; // no hover hint meanwhile
        HideHeld();
        _landing++;
        _messageTimer.Stop();
        if (Slime is not null) await Slime.AppearAsync(Shape(Pill.ActualWidth, Pill.ActualHeight));
        if (_state == State.Processing) Vanish();
    }

    /// <summary>Where the pill is on screen at this size: centred, its bottom edge fixed.</summary>
    private PillShape Shape(double width, double height)
    {
        var s = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var at = PointToScreen(new Point(ActualWidth / 2, ActualHeight - Pill.Margin.Bottom - height / 2));
        return new PillShape(at, width / 2 * s, height / 2 * s);
    }

    /// <summary>
    /// The slime has the pill's place: it flows into the shape the pill takes next, and only then does the pill show
    /// itself, in that very shape, as the slime's glass fades off it.
    /// </summary>
    private async Task LandAsync(VenomOverlay slime, Task<bool> landed, double width, double height, double opacity, Action? then)
    {
        var turn = ++_landing;
        Pill.BeginAnimation(OpacityProperty, null);
        Pill.BeginAnimation(WidthProperty, null);
        Pill.BeginAnimation(HeightProperty, null);
        (Pill.Opacity, Pill.Width, Pill.Height) = (0, width, height);
        _glassVisible = true; // its glass is ready by the time it shows
        RefreshGlass();
        if (!await landed || turn != _landing) return;
        Pill.Opacity = opacity;
        slime.Dissolve();
        _glassVisible = opacity > 0;
        RefreshGlass();
        then?.Invoke();
    }

    /// <summary>
    /// Shows a short status line, then returns to idle after <paramref name="ms"/> (0 = stay).
    /// If a talk session is on, it returns to the talking card instead.
    /// </summary>
    public void ShowMessage(string text, bool isError = false, int ms = 2600)
    {
        _state = State.Message;
        HideHeld();
        SetLive(false);
        Bars.Visual = PillVisual.None;
        SetButtons(false);
        Label.Text = text;
        Label.Foreground = isError ? _errorInk : _ink;
        Fade(Live, 0);
        Fade(Talk, 0);
        Fade(Label, 1, AfterCardMs);
        Resize(Math.Clamp(MeasureText(text) + 32, 120, 360), 34, 1);
        EnsureOnTop();

        _messageTimer.Stop();
        if (ms > 0)
        {
            _messageTimer.Interval = TimeSpan.FromMilliseconds(ms);
            _messageTimer.Start();
        }
    }

    /// <summary>The centre of the pill on screen, in device pixels: where the rewrite's glass drop leaves from.</summary>
    public Point CentreOnScreen() =>
        Pill.ActualWidth > 0
            ? Pill.PointToScreen(new Point(Pill.ActualWidth / 2, Pill.ActualHeight / 2))
            : PointToScreen(new Point(ActualWidth / 2, ActualHeight - 18));

    /// <summary>
    /// Hides the pill at once while its glass is away covering text (the rewrite). <see cref="ShowIdle"/> or
    /// <see cref="ShowMessage"/> brings it back.
    /// </summary>
    private void Vanish()
    {
        _landing++;
        _messageTimer.Stop();
        _state = State.Processing; // no hover hint while it is away
        HideHeld();
        _talking = false;
        SetLive(false);
        SetButtons(false);
        Pill.BeginAnimation(OpacityProperty, null);
        Pill.Opacity = 0;
        _glassVisible = false;
        RefreshGlass();
    }

    /// <summary>Grows the pill into the talking card: voice bars plus live captions.</summary>
    public void ShowTalking()
    {
        _talking = true;
        EnterTalking();
    }

    /// <summary>Ends the talk session; returns to idle only if the talking card is showing.</summary>
    public void StopTalking()
    {
        _talking = false;
        if (_state == State.Talking) ShowIdle();
    }

    private void EnterTalking()
    {
        _messageTimer.Stop();
        _state = State.Talking;
        HideHeld();
        TalkBars.Visual = PillVisual.Bars;
        SetButtons(false);
        UpdateCaption();
        Fade(Label, 0);
        Fade(Live, 0);
        Fade(Talk, 1);
        Resize(CardWidth, CardHeight, 1);
        SetLive(true);
        EnsureOnTop();
    }

    private void ShowHint()
    {
        _state = State.Hint;
        Label.Text = $"Hold {_hotkeyLabel} to dictate · click for hands-free";
        Label.Foreground = _ink;
        Fade(Label, 1);
        Resize(Math.Clamp(MeasureText(Label.Text) + 32, 120, 360), 30, 1);
    }

    /// <summary>
    /// Per-frame updates (bars, dots, captions) ride WPF's own render loop, so they move at the
    /// display's refresh rate; subscribed only while recording, transcribing or talking.
    /// </summary>
    private void SetLive(bool on)
    {
        if (on == _live) return;
        _live = on;
        _lastFrame = TimeSpan.Zero;
        if (on) CompositionTarget.Rendering += OnRendering;
        else CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == _lastFrame) return; // raised more than once for the same frame
        var dt = _lastFrame == TimeSpan.Zero ? 1.0 / (_hz ?? 60) : Math.Min(0.1, (now - _lastFrame).TotalSeconds);
        _lastFrame = now;

        if (_state == State.Talking)
        {
            TalkBars.Tick(TalkLevelSource(), dt);
            UpdateCaption();
        }
        else Bars.Tick(LevelSource(), dt);
    }

    /// <summary>Shows the words spoken so far; the card's layout keeps the newest lines in view.</summary>
    private void UpdateCaption()
    {
        var text = CaptionSource() ?? "";
        if (text == _caption) return;
        _caption = text;

        var words = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (words.Length == 0)
        {
            // Voice still loading.
            _captionStart = 0;
            Caption.Text = "…";
            Caption.Opacity = 0.4;
            return;
        }
        Caption.Opacity = 1;

        // Keep layout cheap on long replies: drop old text in one rare jump, at a word start,
        // long after it has scrolled away under the fade.
        if (_captionStart > words.Length) _captionStart = 0; // a new reply
        if (words.Length - _captionStart > CaptionKeepChars)
        {
            var cut = words.IndexOf(' ', words.Length - CaptionTrimTo);
            _captionStart = cut < 0 ? words.Length - CaptionTrimTo : cut + 1;
        }
        Caption.Text = words[_captionStart..];
    }

    private void OnPillClicked(object sender, MouseButtonEventArgs e)
    {
        // Clicks on the Cancel/Stop buttons are handled by the buttons and never reach here.
        if (_state is State.Idle or State.Hint) IdleClicked?.Invoke();
        else if (_state is State.Recording or State.HandsFree) StopClicked?.Invoke(); // click again = finish and insert
        else if (_state == State.HeldSmall) OpenHeld();
        else if (_talking) TalkClicked?.Invoke();
    }

    private void FitCaption()
    {
        var overflow = Caption.ActualHeight > CaptionHost.ActualHeight + 0.5;
        Caption.VerticalAlignment = overflow ? VerticalAlignment.Bottom : VerticalAlignment.Center;
        CaptionHost.OpacityMask = overflow ? _captionFade : null;
    }

    private void SetButtons(bool visible)
    {
        var v = visible ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Visibility = v;
        StopButton.Visibility = v;
    }

    private void Resize(double width, double height, double opacity, Duration? over = null)
    {
        // The talking card is no pill: the slime lands as the small pill, which then grows into the card.
        var (w, h) = height > 34 ? (104.0, 34.0) : (width, height);
        if (Slime is { } slime && slime.Land(Shape(w, h)) is { } landed)
        {
            _ = LandAsync(slime, landed, w, h, opacity, height > h ? () => Resize(width, height, opacity, over) : null);
            return;
        }
        _landing++;
        var time = over ?? Anim;
        // Only the pill inside the fixed-size window animates; the window itself never moves or resizes.
        Pill.BeginAnimation(WidthProperty, Paced(new DoubleAnimation(width, time) { EasingFunction = Ease }));
        Pill.BeginAnimation(HeightProperty, Paced(new DoubleAnimation(height, time) { EasingFunction = Ease }));
        Pill.BeginAnimation(OpacityProperty, Paced(new DoubleAnimation(opacity, time) { EasingFunction = Ease }));
        if (_state == State.Held) RevealHeld(); // not before the slime has landed and the card grows
        _glassVisible = opacity > 0;
        RefreshGlass();
    }

    private void Fade(UIElement el, double to, int afterMs = 0) =>
        el.BeginAnimation(OpacityProperty, Paced(new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(140)))
        {
            BeginTime = TimeSpan.FromMilliseconds(afterMs),
        }));

    /// <summary>Runs an animation at the refresh rate of the pill's monitor (WPF's default is 60 fps).</summary>
    private T Paced<T>(T timeline) where T : Timeline
    {
        Timeline.SetDesiredFrameRate(timeline, _hz);
        return timeline;
    }

    /// <summary>Reads the refresh rate of the monitor the pill is on (e.g. 144 or 60), never assumed.</summary>
    private void ReadRefreshRate()
    {
        _monitor = MonitorFromWindow(_hwnd, MonitorDefaultToNearest);
        var hz = 0;
        var mi = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        var dm = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
        if (GetMonitorInfoW(_monitor, ref mi) && EnumDisplaySettingsW(mi.Device, EnumCurrentSettings, ref dm))
            hz = dm.DisplayFrequency;
        if (hz <= 1) // 0 or 1 = "hardware default": ask the compositor instead
        {
            var ti = new DwmTimingInfo { Size = Marshal.SizeOf<DwmTimingInfo>() };
            if (DwmGetCompositionTimingInfo(IntPtr.Zero, ref ti) == 0 && ti.RefreshDen != 0)
                hz = (int)Math.Round((double)ti.RefreshNum / ti.RefreshDen);
        }
        _hz = hz > 1 ? hz : null; // null: WPF's default rate
    }

    /// <summary>Screen changes: resolution, refresh rate, monitors, taskbar (work area).</summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDisplayChange)
            Dispatcher.InvokeAsync(() => { ReadRefreshRate(); PlaceAtBottomCenter(); });
        else if (msg == WmSettingChange && wParam == SpiSetWorkArea)
            Dispatcher.InvokeAsync(PlaceAtBottomCenter);
        return IntPtr.Zero;
    }

    private double MeasureText(string text)
    {
        var ft = new FormattedText(text,
            System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(Label.FontFamily, Label.FontStyle, Label.FontWeight, Label.FontStretch),
            Label.FontSize, Label.Foreground, VisualTreeHelperDpi());
        return ft.WidthIncludingTrailingWhitespace;
    }

    private double VisualTreeHelperDpi() => VisualTreeHelper.GetDpi(this).PixelsPerDip;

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
        var ex = Native.GetWindowLongW(_hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongW(_hwnd, Native.GWL_EXSTYLE, ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
    }

    // ---- Liquid glass ----------------------------------------------------------------------
    // The pill is excluded from screen capture, so a grab of the screen under it shows what is
    // behind it; GlassBackdrop refracts that into the pill's body. Side effect: the pill does
    // not appear in screenshots, recordings or screen shares.

    private void StartGlass()
    {
        if (!SetWindowDisplayAffinity(_hwnd, WdaExcludeFromCapture))
        {
            // Older Windows (before 10 2004): no way to see behind ourselves; plain light glass.
            Body.Background = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
            return;
        }
        CreateBackdrop();
        Body.Background = _glassBrush;
    }

    private void CreateBackdrop()
    {
        _backdrop?.Dispose();
        var s = VisualTreeHelper.GetDpi(this);
        _backdrop = new GlassBackdrop((int)Math.Ceiling(Width * s.DpiScaleX), (int)Math.Ceiling(Height * s.DpiScaleY),
            s.DpiScaleX, Dispatcher, OnGlassFrame);
        _glassBrush.ImageSource = _backdrop.Bitmap;
        RefreshGlass();
    }

    /// <summary>
    /// Tells the glass thread where the pill's body is and how often to look behind it:
    /// ~30 times a second while open, 10 times for the idle bar, never while hidden.
    /// </summary>
    private void RefreshGlass()
    {
        if (_backdrop == null) return;
        if (!_glassVisible || !IsVisible || Body.ActualWidth <= 0) { _backdrop.Request(0, 0, 0, 0, 0); return; }

        var s = VisualTreeHelper.GetDpi(this);
        var tl = Body.PointToScreen(new Point(0, 0)); // device pixels
        var w = (int)Math.Ceiling(Body.ActualWidth * s.DpiScaleX);
        var h = (int)Math.Ceiling(Body.ActualHeight * s.DpiScaleY);
        _backdrop.Request((int)Math.Round(tl.X), (int)Math.Round(tl.Y), w, h,
            Body.ActualHeight < 18 ? IdleGlassMs : OpenGlassMs);
    }

    /// <summary>A new refracted frame is in the bitmap: show it and adapt the content to its brightness.</summary>
    private void OnGlassFrame(double luminance)
    {
        var vb = new Rect(0, 0, _backdrop!.Width, _backdrop.Height);
        if (_glassBrush.Viewbox != vb) _glassBrush.Viewbox = vb;

        // Hysteresis, so a mid-tone backdrop does not make the content flicker.
        if (luminance < 0.45) ApplyTone(onDark: true);
        else if (luminance > 0.58) ApplyTone(onDark: false);
    }

    /// <summary>The hairline: even on the open pill; on the thin idle bar only its lit corner is bright, as on the slime.</summary>
    private void ShadeRim()
    {
        var even = GlassBackdrop.Strength(Pill.ActualHeight);
        var c = _edge.Color;
        double[] thin = [0.8, 0.2, 0.45];
        for (var i = 0; i < _rim.Length; i++)
            _rim[i].Color = Color.FromArgb((byte)(c.A * (thin[i] + (1 - thin[i]) * even)), c.R, c.G, c.B);
    }

    private void ApplyTone(bool onDark)
    {
        if (onDark == _onDark) return;
        _onDark = onDark;
        Tint(_ink, onDark ? InkOnDark : InkOnLight);
        Tint(_errorInk, onDark ? ErrorOnDark : ErrorOnLight);
        Tint(_edge, onDark ? EdgeOnDark : EdgeOnLight);
        Tint(_vignette, onDark ? VignetteOnDark : VignetteOnLight);
        // White content gets a soft dark shadow, dark content a faint light halo.
        ((DropShadowEffect)Ink.Effect).BeginAnimation(DropShadowEffect.ColorProperty,
            Paced(new ColorAnimation(onDark ? Colors.Black : Colors.White, ToneFade)));
    }

    private void Tint(SolidColorBrush brush, Color to) =>
        brush.BeginAnimation(SolidColorBrush.ColorProperty, Paced(new ColorAnimation(to, ToneFade)));

    private const uint WdaExcludeFromCapture = 0x11;
    private const int WmDisplayChange = 0x007E, WmSettingChange = 0x001A;
    private static readonly IntPtr SpiSetWorkArea = 0x002F;
    private const uint MonitorDefaultToNearest = 2;
    private const int EnumCurrentSettings = -1;

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string device, int mode, ref DevMode dm);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref DwmTimingInfo info);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public int MonLeft, MonTop, MonRight, MonBottom, WorkLeft, WorkTop, WorkRight, WorkBottom;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    // DEVMODEW, display variant (220 bytes).
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public short SpecVersion, DriverVersion, Size, DriverExtra;
        public int Fields, PositionX, PositionY, DisplayOrientation, DisplayFixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public short LogPixels;
        public int BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public int IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    // DWM_TIMING_INFO (packed, 292 bytes); only the refresh rate is read.
    [StructLayout(LayoutKind.Explicit, Size = 292)]
    private struct DwmTimingInfo
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(4)] public uint RefreshNum;
        [FieldOffset(8)] public uint RefreshDen;
    }
}
