using System.Windows;
using System.Windows.Media;

namespace WisprSlop.UI;

public enum PillVisual { None, Bars, Dots }

/// <summary>
/// Draws the pill's live waveform (recording) or pulsing dots (transcribing).
/// Rendered directly with DrawingContext: no per-bar elements, so it stays cheap at 30 fps.
/// </summary>
public sealed class WaveBars : FrameworkElement
{
    private const double BarWidth = 3;
    private const double BarGap = 3;
    private const double MinBar = 3;

    private int _barCount;
    private double[] _heights = [];
    private double[] _weights = [];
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
            _weights = new double[value];
            // Bell-shaped weighting: centre bars swing the most, edges stay calmer.
            for (var i = 0; i < value; i++)
            {
                var x = (i - (value - 1) / 2.0) / ((value - 1) / 2.0);
                _weights[i] = 0.45 + 0.55 * Math.Cos(x * Math.PI / 2);
            }
        }
    }

    public WaveBars() => BarCount = 9;

    /// <summary>Advances one animation frame using the current microphone level (0..1).</summary>
    public void Tick(float level)
    {
        _phase += 0.16;

        if (Visual == PillVisual.Bars)
        {
            var max = Math.Max(MinBar, ActualHeight - 2);
            for (var i = 0; i < BarCount; i++)
            {
                var jitter = 0.75 + _rng.NextDouble() * 0.5;
                var target = MinBar + (max - MinBar) * Math.Min(1.0, level * _weights[i] * jitter);
                // Rise fast, fall slower — reads as responsive without flicker.
                var k = target > _heights[i] ? 0.6 : 0.22;
                _heights[i] += (target - _heights[i]) * k;
            }
        }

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
