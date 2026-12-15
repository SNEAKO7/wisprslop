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
    private const int BarCount = 9;
    private const double BarWidth = 3;
    private const double BarGap = 3;
    private const double MinBar = 3;

    private readonly double[] _heights = new double[BarCount];
    private readonly double[] _weights = new double[BarCount];
    private readonly Random _rng = new();
    private readonly Brush _barBrush;
    private double _phase;

    public PillVisual Visual { get; set; } = PillVisual.None;

    public WaveBars()
    {
        _barBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF5));
        _barBrush.Freeze();

        // Bell-shaped weighting: centre bars swing the most, edges stay calmer.
        for (var i = 0; i < BarCount; i++)
        {
            var x = (i - (BarCount - 1) / 2.0) / ((BarCount - 1) / 2.0);
            _weights[i] = 0.45 + 0.55 * Math.Cos(x * Math.PI / 2);
        }
    }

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
                dc.DrawRoundedRectangle(_barBrush, null, rect, BarWidth / 2, BarWidth / 2);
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
                dc.DrawEllipse(_barBrush, null, new Point(x + d / 2, h / 2), d / 2, d / 2);
                dc.Pop();
                x += d + gap;
            }
        }
    }
}
