using System.Windows;
using System.Windows.Media;

namespace WisprSlop.UI;

public enum PillVisual { None, Bars, Dots }

/// <summary>
/// Draws the pill's live waveform (recording) or pulsing dots (transcribing).
/// Rendered directly with DrawingContext: no per-bar elements, so it stays cheap at any frame rate.
/// </summary>
public sealed class WaveBars : FrameworkElement
{
    private const double BarWidth = 3;
    private const double BarGap = 3;
    private const double MinBar = 3;
    private const double RedrawStep = 0.1; // px a bar must move from where it was drawn before it is redrawn

    private int _barCount;
    private double[] _heights = [];
    private double[] _drawn = [];
    private double[] _weights = [];
    private double[] _jitter = [];
    private double _jitterAge;
    private readonly Random _rng = new();
    private double _phase;

    public PillVisual Visual { get; set; } = PillVisual.None;

    /// <summary>Colour of the bars and dots.</summary>
    public Brush Fill { get; set; } = Brushes.White;

    /// <summary>Number of bars (9 by default; the talking widget uses fewer to stay compact).</summary>
    public int BarCount
    {
        get => _barCount;
        set
        {
            _barCount = value;
            _heights = new double[value];
            Array.Fill(_heights, MinBar); // drawn at MinBar anyway; easing up from 0 only cost redraws
            _drawn = new double[value];
            _weights = new double[value];
            _jitter = new double[value];
            Array.Fill(_jitter, 1.0);
            // Bell-shaped weighting: centre bars swing the most, edges stay calmer.
            for (var i = 0; i < value; i++)
            {
                var x = (i - (value - 1) / 2.0) / ((value - 1) / 2.0);
                _weights[i] = 0.45 + 0.55 * Math.Cos(x * Math.PI / 2);
            }
        }
    }

    public WaveBars() => BarCount = 9;

    /// <summary>
    /// Advances the animation by <paramref name="dt"/> seconds using the current level (0..1).
    /// Time-based, so it moves at the same speed at any display refresh rate (tuned at 30 fps).
    /// </summary>
    public void Tick(float level, double dt = 1 / 30.0)
    {
        var f = dt * 30; // how many 30 fps frames this step is worth
        _phase += 0.16 * f;

        if (Visual == PillVisual.Bars)
        {
            // New random jitter 30 times a second; the bars ease towards it every frame.
            _jitterAge += dt;
            var reroll = _jitterAge >= 1 / 30.0;
            if (reroll) _jitterAge = 0;
            // Rise fast, fall slower — reads as responsive without flicker.
            var rise = 1 - Math.Pow(1 - 0.6, f);
            var fall = 1 - Math.Pow(1 - 0.22, f);
            var max = Math.Max(MinBar, ActualHeight - 2);
            var moved = false;
            for (var i = 0; i < BarCount; i++)
            {
                if (reroll) _jitter[i] = 0.75 + _rng.NextDouble() * 0.5;
                var target = MinBar + (max - MinBar) * Math.Min(1.0, level * _weights[i] * _jitter[i]);
                var step = (target - _heights[i]) * (target > _heights[i] ? rise : fall);
                _heights[i] += step;
                moved |= Math.Abs(_heights[i] - _drawn[i]) >= RedrawStep;
            }
            // Room noise only nudges the bars by hundredths of a pixel: skip those frames, so each one
            // isn't a full render of the glass window. Speech moves them pixels per frame and redraws every frame.
            if (!moved) return;
        }
        else if (Visual == PillVisual.None) return;

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        if (Visual == PillVisual.Bars)
        {
            var total = BarCount * BarWidth + (BarCount - 1) * BarGap;
            var x = (w - total) / 2;
            for (var i = 0; i < BarCount; i++)
            {
                _drawn[i] = _heights[i];
                var bh = Math.Max(MinBar, _heights[i]);
                var rect = new Rect(x, (h - bh) / 2, BarWidth, bh);
                dc.DrawRoundedRectangle(Fill, null, rect, BarWidth / 2, BarWidth / 2);
                x += BarWidth + BarGap;
            }
        }
        else if (Visual == PillVisual.Dots)
        {
            const double d = 5, gap = 6;
            var x = (w - (3 * d + 2 * gap)) / 2;
            for (var i = 0; i < 3; i++)
            {
                // Staggered pulse, like a typing indicator.
                var o = 0.3 + 0.7 * (0.5 + 0.5 * Math.Sin(_phase * 1.6 - i * 0.9));
                dc.PushOpacity(o);
                dc.DrawEllipse(Fill, null, new Point(x + d / 2, h / 2), d / 2, d / 2);
                dc.Pop();
                x += d + gap;
            }
        }
    }
}
