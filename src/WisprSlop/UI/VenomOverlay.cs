using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using WisprSlop.Core;

namespace WisprSlop.UI;

/// <summary>
/// The rewrite effect. A drop of the pill's glass flies to the selected text, then spreads over it like a living
/// liquid: its edge creeps out unevenly, in lobes, and swallows the text under heavy frosted glass. While the local
/// model works the edge ripples slowly and a soft sheen drifts across. The text behind is swapped (the glass is live,
/// so the blur changes as the new prompt lands), then the glass pulls back into a drop that flies home to the pill.
///
/// A see-through, click-through, always-on-top window that never takes the focus, so the app keeps its selection
/// and its caret. It is left out of screen capture, so a grab of the screen under it shows the text behind it.
/// With Windows' "animation effects" off, the glass just fades in and out over the text.
/// </summary>
internal sealed class VenomOverlay : Window
{
    private const double FlyMs = 260, SpreadMs = 480, SwallowMs = 360, FadeMs = 160;
    private const double DropW = 104, DropH = 34;   // the drop leaves the pill at the pill's recording size (DIPs)
    private const double Pad = 12;                  // the glass reaches this far past the text (DIPs)
    private const double Room = 22;                 // room around the shape for its ripples (DIPs)
    private const int Points = 220;                 // outline points; dense enough to look smooth at any size
    private const double Squircle = 2.0 / 5;        // corner shape: 2/n of a superellipse with n = 5

    private enum Phase { Hidden, Fly, Spread, Hold, Swallow, FlyBack, FadeIn, FadeOut }

    private readonly Canvas _root = new() { ClipToBounds = false };
    private readonly Image _frost = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly System.Windows.Shapes.Path _skin = new()
    {
        Fill = new SolidColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)),
        Stroke = new SolidColorBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF)),
        StrokeThickness = 1,
        StrokeLineJoin = PenLineJoin.Round,
    };
    private readonly System.Windows.Shapes.Path _shade = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(0x38, 0, 0, 0)),
        StrokeThickness = 7,
        Effect = new BlurEffect { Radius = 7 },
    };
    private readonly Rectangle _sheen = new() { Opacity = 0, IsHitTestVisible = false };
    private readonly TranslateTransform _sheenShift = new();
    private readonly double[] _lag = new double[Points];   // how late each part of the edge moves (0..1)
    private readonly double[] _theta = new double[Points]; // outline points, as squircle angles, evenly spaced along the edge
    private Size _thetaFor;                                 // the shape _theta was spaced for
    private readonly Stopwatch _clock = new();
    private FrostGrab? _grab;
    private IntPtr _hwnd;
    private Phase _phase = Phase.Hidden;
    private TaskCompletionSource? _phaseDone;
    private double _phaseMs;
    private Point _from, _to;        // device pixels: the flight's start and end (drop centre)
    private Rect _target;            // device pixels: the text the glass covers
    private double _ripple;          // ripple clock, seconds; keeps running across phases so the edge never jumps
    private TimeSpan _lastFrame;
    private bool _rendering;

    public VenomOverlay()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Manual;
        Left = -32000;
        Top = -32000;
        Width = 10;
        Height = 10;
        Title = "Wispr Slop rewrite";

        RenderOptions.SetBitmapScalingMode(_frost, BitmapScalingMode.Linear);
        _sheen.Fill = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.3), EndPoint = new Point(1, 0.7),
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            RelativeTransform = _sheenShift,
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, 0xFF, 0xFF, 0xFF), 0.30),
                new GradientStop(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF), 0.50),
                new GradientStop(Color.FromArgb(0, 0xFF, 0xFF, 0xFF), 0.70),
            },
        };
        _root.Children.Add(_frost);
        _root.Children.Add(_skin);
        _root.Children.Add(_shade);
        _root.Children.Add(_sheen);
        Content = _root;

        // Each stretch of the edge gets its own head start, so the glass creeps out in a few broad lobes, not as one
        // ring. The lag follows the distance along the edge (not the angle), so a long, flat shape gets lobes, not spikes.
        var rng = new Random(7);
        double a = rng.NextDouble() * 6.3, b = rng.NextDouble() * 6.3, c = rng.NextDouble() * 6.3;
        double lo = double.MaxValue, hi = double.MinValue;
        for (var i = 0; i < Points; i++)
        {
            var u = 2 * Math.PI * i / Points;
            _lag[i] = 0.5 * Math.Sin(2 * u + a) + 0.3 * Math.Sin(3 * u + b) + 0.2 * Math.Sin(5 * u + c);
            lo = Math.Min(lo, _lag[i]);
            hi = Math.Max(hi, _lag[i]);
        }
        for (var i = 0; i < Points; i++) _lag[i] = (_lag[i] - lo) / (hi - lo);

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            var ex = Native.GetWindowLongW(_hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLongW(_hwnd, Native.GWL_EXSTYLE,
                ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TRANSPARENT);
            // Without this a grab would show the glass itself; older Windows gets plain light glass instead.
            if (SetWindowDisplayAffinity(_hwnd, WdaExcludeFromCapture))
                _grab = new FrostGrab(Dispatcher, bmp => _frost.Source = bmp);
            else
                _skin.Fill = new SolidColorBrush(Color.FromArgb(0xC8, 0xF2, 0xF2, 0xF4));
        };
        Closed += (_, _) => { SetRendering(false); _grab?.Dispose(); };
    }

    /// <summary>Windows' "Animation effects" setting; off means a plain fade.</summary>
    private static bool Motion => SystemParameters.ClientAreaAnimation;

    /// <summary>
    /// Flies a drop of glass from <paramref name="fromPx"/> (the pill's centre) to the text and spreads it over
    /// <paramref name="textPx"/>. Both in device pixels. Completes once the text is covered; the glass then ripples
    /// until <see cref="UncoverAsync"/>.
    /// </summary>
    public async Task CoverAsync(Point fromPx, Rect textPx)
    {
        _target = textPx;
        _from = fromPx;
        _to = new Point(textPx.X + textPx.Width / 2, textPx.Y + textPx.Height / 2);
        if (!IsVisible) Show();
        if (!Motion)
        {
            await Run(Phase.FadeIn, FadeMs);
            Run(Phase.Hold, double.PositiveInfinity).Forget();
            return;
        }
        await Run(Phase.Fly, FlyMs);
        await Run(Phase.Spread, SpreadMs);
        Run(Phase.Hold, double.PositiveInfinity).Forget();
    }

    /// <summary>Pulls the glass back into a drop and flies it to <paramref name="homePx"/> (the pill), then hides.</summary>
    public async Task UncoverAsync(Point homePx)
    {
        if (_phase == Phase.Hidden) return;
        if (!Motion)
        {
            await Run(Phase.FadeOut, FadeMs);
        }
        else
        {
            await Run(Phase.Swallow, SwallowMs);
            (_from, _to) = (_to, homePx);
            await Run(Phase.FlyBack, FlyMs);
        }
        _phase = Phase.Hidden;
        SetRendering(false);
        _grab?.Request(0, 0, 0, 0);
        _frost.Source = null;
        Hide();
    }

    private Task Run(Phase phase, double ms)
    {
        _phaseDone?.TrySetResult(); // a phase cut short counts as done
        _phase = phase;
        _phaseMs = ms;
        _phaseDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _clock.Restart();
        SetRendering(true);
        Frame(0); // draw the first frame now, not one frame late
        return _phaseDone.Task;
    }

    private void SetRendering(bool on)
    {
        if (on == _rendering) return;
        _rendering = on;
        _lastFrame = TimeSpan.Zero;
        if (on) CompositionTarget.Rendering += OnRendering;
        else CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == _lastFrame) return; // raised more than once for the same frame
        var dt = _lastFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Min(0.1, (now - _lastFrame).TotalSeconds);
        _lastFrame = now;
        _ripple += dt;

        var t = double.IsInfinity(_phaseMs) ? 0 : Math.Min(1, _clock.Elapsed.TotalMilliseconds / _phaseMs);
        Frame(t);
        if (t >= 1 && _phaseDone is { } done)
        {
            _phaseDone = null;
            done.TrySetResult();
        }
    }

    /// <summary>Places the window and draws the glass for progress <paramref name="t"/> (0..1) of the current phase.</summary>
    private void Frame(double t)
    {
        if (_phase == Phase.Hidden) return;
        var s = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var drop = new Size(DropW / 2, DropH / 2);
        var full = new Size(_target.Width / s / 2 + Pad, _target.Height / s / 2 + Pad);

        switch (_phase)
        {
            case Phase.Fly or Phase.FlyBack:
            {
                // The drop arcs a little on its way, like something thrown, and stretches along its path.
                var e = EaseInOut(t);
                var x = _from.X + (_to.X - _from.X) * e;
                var y = _from.Y + (_to.Y - _from.Y) * e - Math.Sin(Math.PI * e) * 40 * s;
                var stretch = 1 + 0.18 * Math.Sin(Math.PI * t);
                var size = new Size(drop.Width * stretch, drop.Height / stretch);
                Place(new Point(x, y), size, s);
                Draw(size, size, 1, 1.5, 1);
                _sheen.Opacity = 0;
                break;
            }
            case Phase.Spread:
                Place(_to, full, s);
                Draw(drop, full, t, 2 + 7 * Math.Sin(Math.PI * t), 1);
                break;
            case Phase.Hold:
            {
                Place(_to, full, s);
                Draw(drop, full, 1, 3, 1);
                // A slow sheen drifting across says "working on it".
                _sheen.Opacity = Math.Min(1, _sheen.Opacity + 0.03);
                _sheenShift.X = (_ripple / 1.8 % 1) * 2.4 - 1.2;
                break;
            }
            case Phase.Swallow:
                Place(_to, full, s);
                Draw(drop, full, 1 - EaseIn(t), 2 + 6 * Math.Sin(Math.PI * t), 1);
                _sheen.Opacity = Math.Max(0, 1 - 3 * t);
                break;
            case Phase.FadeIn or Phase.FadeOut:
                Place(_to, full, s);
                Draw(drop, full, 1, 0, 1);
                _root.Opacity = _phase == Phase.FadeIn ? t : 1 - t;
                return;
        }
        _root.Opacity = 1;
    }

    /// <summary>Sizes the window around <paramref name="centrePx"/> to hold a shape of <paramref name="half"/> (DIPs).</summary>
    private void Place(Point centrePx, Size half, double s)
    {
        var w = 2 * (half.Width + Room);
        var h = 2 * (half.Height + Room);
        var left = centrePx.X / s - w / 2;
        var top = centrePx.Y / s - h / 2;
        if (Width != w) Width = w;
        if (Height != h) Height = h;
        if (Left != left) Left = left;
        if (Top != top) Top = top;
        _root.Width = w;
        _root.Height = h;
        _frost.Width = w;
        _frost.Height = h;
        _sheen.Width = w;
        _sheen.Height = h;
        _grab?.Request((int)Math.Round(left * s), (int)Math.Round(top * s), (int)Math.Ceiling(w * s), (int)Math.Ceiling(h * s));
    }

    /// <summary>
    /// Draws the glass, centred in the window: each point of the edge moves from the drop's outline to the full
    /// outline as <paramref name="grow"/> goes 0..1, some points early and some late, and ripples by up to
    /// <paramref name="wobble"/> DIPs.
    /// </summary>
    private void Draw(Size from, Size to, double grow, double wobble, double opacity)
    {
        var cx = Width / 2;
        var cy = Height / 2;
        if (to != _thetaFor) SpaceAlongEdge(to);
        var pts = new Point[Points];
        for (var i = 0; i < Points; i++)
        {
            // Each point slides from the drop's outline to the full outline along the same squircle angle.
            var p = Creep(grow, _lag[i]);
            var (x0, y0) = OnSquircle(from, _theta[i]);
            var (x1, y1) = OnSquircle(to, _theta[i]);
            var x = x0 + (x1 - x0) * p;
            var y = y0 + (y1 - y0) * p;
            var len = Math.Sqrt(x * x + y * y);
            if (len > 0.001 && wobble > 0)
            {
                var off = wobble * Ripple(2 * Math.PI * i / Points, _ripple);
                x += x / len * off;
                y += y / len * off;
            }
            pts[i] = new Point(cx + x, cy + y);
        }

        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(pts[0], isFilled: true, isClosed: true);
            ctx.PolyLineTo(pts.Skip(1).ToList(), isStroked: true, isSmoothJoin: true);
        }
        g.Freeze();
        _skin.Data = g;
        _shade.Data = g;
        _shade.Clip = g;
        _frost.Clip = g;
        _sheen.Clip = g;
        _skin.Opacity = opacity;
    }

    private static (double X, double Y) OnSquircle(Size half, double th)
    {
        double c = Math.Cos(th), s = Math.Sin(th);
        return (half.Width * Math.Sign(c) * Math.Pow(Math.Abs(c), Squircle), half.Height * Math.Sign(s) * Math.Pow(Math.Abs(s), Squircle));
    }

    /// <summary>
    /// Picks the outline's points evenly by distance along the edge of a shape of <paramref name="half"/>, so a wide
    /// shape's long sides get as many points as its rounded ends.
    /// </summary>
    private void SpaceAlongEdge(Size half)
    {
        const int Fine = 1440;
        var len = new double[Fine + 1];
        var (px, py) = OnSquircle(half, 0);
        for (var k = 1; k <= Fine; k++)
        {
            var (x, y) = OnSquircle(half, 2 * Math.PI * k / Fine);
            len[k] = len[k - 1] + Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
            (px, py) = (x, y);
        }
        var j = 0;
        for (var i = 0; i < Points; i++)
        {
            var want = len[Fine] * i / Points;
            while (j < Fine - 1 && len[j + 1] < want) j++;
            var step = len[j + 1] - len[j];
            var f = step > 0 ? (want - len[j]) / step : 0;
            _theta[i] = 2 * Math.PI * (j + f) / Fine;
        }
        _thetaFor = half;
    }

    /// <summary>How far one point of the edge has moved, given the overall progress and that point's lag.</summary>
    private static double Creep(double grow, double lag)
    {
        const double spread = 0.5; // the latest point starts this far into the phase
        var v = Math.Clamp((grow - lag * spread) / (1 - spread), 0, 1);
        return v * v * (3 - 2 * v);
    }

    /// <summary>A slow, smooth wave around the edge, -1..1.</summary>
    private static double Ripple(double th, double time) =>
        0.5 * Math.Sin(3 * th + 1.3 * time + 0.7)
        + 0.3 * Math.Sin(5 * th - 1.9 * time + 2.1)
        + 0.2 * Math.Sin(8 * th + 2.6 * time + 4.0);

    private static double EaseInOut(double t) => t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
    private static double EaseIn(double t) => t * t * t;

    private const uint WdaExcludeFromCapture = 0x11;

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}

internal static class TaskExtensions
{
    /// <summary>Starts a task without awaiting it.</summary>
    public static void Forget(this Task task) { }
}
