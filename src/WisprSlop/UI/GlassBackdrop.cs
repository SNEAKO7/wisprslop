using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WisprSlop.UI;

/// <summary>
/// The pill's liquid-glass body. Grabs the screen pixels under the pill (the pill window is
/// excluded from screen capture, so a grab shows what lies behind it), bends them through a
/// fixed fractal-noise displacement map and softens them with a small blur, like looking
/// through a lens. Also measures the backdrop's average luminance so the content can switch
/// between dark and light.
///
/// A screen grab blocks until the next DWM frame (~7 ms at 144 Hz), so it runs on its own
/// thread and never stalls the UI. It grabs only at the requested rate, refracts only when the
/// grabbed pixels changed, and reuses all of its buffers.
/// </summary>
internal sealed class GlassBackdrop : IDisposable
{
    private const int MinGapMs = 15;     // fastest grab rate while the pill is moving (~60 Hz)

    private readonly int _maxW, _maxH, _margin, _capW, _capH;
    private readonly double _scale;
    private readonly Dispatcher _ui;
    private readonly Action<double> _onFrame;
    private readonly Action _present;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _gate = new();
    private readonly int[] _out, _tmp, _map;
    private readonly short[] _dx, _dy;
    private int[] _src, _prev;
    private volatile bool _stop;
    private int _pending; // 1 while a finished frame waits for the UI thread

    // Requested region, device pixels (written by the UI thread under _gate).
    private int _rx, _ry, _rw, _rh, _intervalMs;

    // Worker state.
    private int _gx = int.MinValue, _gy, _gw, _gh; // last grabbed region
    private int _mapW, _mapH;
    private long _lastGrab;
    private int _frameW, _frameH;
    private double _frameLum;

    /// <summary>The refracted backdrop; only the top-left <see cref="Width"/> x <see cref="Height"/> is current.</summary>
    public WriteableBitmap Bitmap { get; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <param name="maxWidth">Largest region ever requested, device pixels.</param>
    /// <param name="scale">Device pixels per DIP, so the lens looks the same at any DPI.</param>
    /// <param name="onFrame">Called on the UI thread after <see cref="Bitmap"/> changed, with the backdrop's luminance (0..1).</param>
    public GlassBackdrop(int maxWidth, int maxHeight, double scale, Dispatcher ui, Action<double> onFrame)
    {
        _maxW = maxWidth;
        _maxH = maxHeight;
        _margin = (int)Math.Ceiling(8 * scale);
        _scale = scale;
        _capW = maxWidth + 2 * _margin;
        _capH = maxHeight + 2 * _margin;
        _ui = ui;
        _onFrame = onFrame;
        _present = Present;
        Bitmap = new WriteableBitmap(maxWidth, maxHeight, 96, 96, PixelFormats.Bgr32, null);

        _src = new int[_capW * _capH];
        _prev = new int[_capW * _capH];
        _out = new int[maxWidth * maxHeight];
        _tmp = new int[maxWidth * maxHeight];
        _map = new int[maxWidth * maxHeight];
        _dx = new short[maxWidth * maxHeight];
        _dy = new short[maxWidth * maxHeight];
        BuildNoise(12 * scale, 20 * scale);

        _thread = new Thread(Run) { IsBackground = true, Name = "Pill glass" };
        _thread.Start();
    }

    /// <summary>
    /// What to grab and how often (UI thread). <paramref name="intervalMs"/> 0 pauses all work.
    /// A new region is grabbed right away (at most every 15 ms) so the glass follows animations.
    /// </summary>
    public void Request(int x, int y, int w, int h, int intervalMs)
    {
        w = Math.Clamp(w, 0, _maxW);
        h = Math.Clamp(h, 0, _maxH);
        bool changed;
        lock (_gate)
        {
            changed = x != _rx || y != _ry || w != _rw || h != _rh || intervalMs != _intervalMs;
            (_rx, _ry, _rw, _rh, _intervalMs) = (x, y, w, h, intervalMs);
        }
        if (changed) _wake.Set();
    }

    /// <summary>
    /// How strong the lens is at this height: 1 for the open pill, down to 0 for the idle bar. The full bend and blur on
    /// something 8 DIPs high would only mix what is behind it into one flat, milky colour.
    /// </summary>
    public static double Strength(double heightDips) => Math.Clamp((heightDips - 8) / (30 - 8), 0, 1);

    private void Run()
    {
        var screen = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screen);
        var bi = new BitmapInfoHeader { Size = 40, Width = _capW, Height = -_capH, Planes = 1, BitCount = 32 };
        var dib = CreateDIBSection(screen, ref bi, 0, out var bits, IntPtr.Zero, 0);
        ReleaseDC(IntPtr.Zero, screen);
        var old = SelectObject(memDc, dib);
        try
        {
            while (!_stop)
            {
                int x, y, w, h, interval;
                lock (_gate) (x, y, w, h, interval) = (_rx, _ry, _rw, _rh, _intervalMs);
                if (interval <= 0 || w < 1 || h < 1) { _wake.WaitOne(); continue; }

                var moved = x != _gx || y != _gy || w != _gw || h != _gh;
                var due = _lastGrab + (moved ? MinGapMs : interval);
                var now = Environment.TickCount64;
                if (now < due) { _wake.WaitOne((int)(due - now)); continue; }
                if (Volatile.Read(ref _pending) != 0) { _wake.WaitOne(4); continue; }

                _lastGrab = now;
                Grab(memDc, bits, x, y, w, h);
            }
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(dib);
            DeleteDC(memDc);
        }
    }

    private void Grab(IntPtr memDc, IntPtr bits, int x, int y, int w, int h)
    {
        int cw = w + 2 * _margin, ch = h + 2 * _margin;
        var screen = GetDC(IntPtr.Zero);
        var ok = BitBlt(memDc, 0, 0, cw, ch, screen, x - _margin, y - _margin, SrcCopy);
        ReleaseDC(IntPtr.Zero, screen);
        if (!ok) return; // e.g. the secure desktop (lock screen, UAC) is up
        GdiFlush();

        var n = _capW * ch;
        Marshal.Copy(bits, _src, 0, n);
        var sameRegion = x == _gx && y == _gy && w == _gw && h == _gh;
        if (sameRegion && _src.AsSpan(0, n).SequenceEqual(_prev.AsSpan(0, n))) return; // nothing changed behind the pill
        (_src, _prev) = (_prev, _src);
        (_gx, _gy, _gw, _gh) = (x, y, w, h);

        if (w != _mapW || h != _mapH) BuildMap(w, h);

        // Refract: each output pixel takes a neighbour picked by the noise map.
        var src = _prev;
        long lum = 0;
        for (var k = 0; k < w * h; k++)
        {
            var p = src[_map[k]];
            _out[k] = p;
            lum += 18 * (p & 0xFF) + 183 * ((p >> 8) & 0xFF) + 54 * ((p >> 16) & 0xFF); // Rec. 709 weights / 255
        }

        var blur = Math.Max(1, (int)Math.Round((0.5 + 1.5 * Strength(h / _scale)) * _scale));
        for (var pass = 0; pass < 2; pass++)
        {
            BlurH(_out, _tmp, w, h, blur);
            BlurV(_tmp, _out, w, h, blur);
        }

        (_frameW, _frameH, _frameLum) = (w, h, lum / (w * h * 255.0 * 255.0));
        Volatile.Write(ref _pending, 1);
        _ui.BeginInvoke(DispatcherPriority.Render, _present);
    }

    // UI thread: publish the finished frame.
    private void Present()
    {
        if (!_stop)
        {
            Bitmap.WritePixels(new Int32Rect(0, 0, _frameW, _frameH), _out, _frameW * 4, 0);
            Width = _frameW;
            Height = _frameH;
            _onFrame(_frameLum);
        }
        Volatile.Write(ref _pending, 0);
    }

    private void BuildMap(int w, int h)
    {
        int cw = w + 2 * _margin, ch = h + 2 * _margin;
        var bend = 0.35 + 0.65 * Strength(h / _scale);
        for (var j = 0; j < h; j++)
            for (var i = 0; i < w; i++)
            {
                var n = j * _maxW + i;
                var sx = Math.Clamp(i + _margin + (int)(bend * _dx[n]), 0, cw - 1);
                var sy = Math.Clamp(j + _margin + (int)(bend * _dy[n]), 0, ch - 1);
                _map[j * w + i] = sy * _capW + sx;
            }
        (_mapW, _mapH) = (w, h);
    }

    private static void BlurH(int[] src, int[] dst, int w, int h, int r)
    {
        var n = 2 * r + 1;
        for (var y = 0; y < h; y++)
        {
            var row = y * w;
            int sb = 0, sg = 0, sr = 0;
            for (var k = -r; k <= r; k++) Add(src[row + Math.Clamp(k, 0, w - 1)], ref sb, ref sg, ref sr, 1);
            for (var x = 0; x < w; x++)
            {
                dst[row + x] = (sb / n) | ((sg / n) << 8) | ((sr / n) << 16);
                Add(src[row + Math.Min(x + r + 1, w - 1)], ref sb, ref sg, ref sr, 1);
                Add(src[row + Math.Max(x - r, 0)], ref sb, ref sg, ref sr, -1);
            }
        }
    }

    private static void BlurV(int[] src, int[] dst, int w, int h, int r)
    {
        var n = 2 * r + 1;
        for (var x = 0; x < w; x++)
        {
            int sb = 0, sg = 0, sr = 0;
            for (var k = -r; k <= r; k++) Add(src[Math.Clamp(k, 0, h - 1) * w + x], ref sb, ref sg, ref sr, 1);
            for (var y = 0; y < h; y++)
            {
                dst[y * w + x] = (sb / n) | ((sg / n) << 8) | ((sr / n) << 16);
                Add(src[Math.Min(y + r + 1, h - 1) * w + x], ref sb, ref sg, ref sr, 1);
                Add(src[Math.Max(y - r, 0) * w + x], ref sb, ref sg, ref sr, -1);
            }
        }
    }

    private static void Add(int p, ref int b, ref int g, ref int r, int sign)
    {
        b += sign * (p & 0xFF);
        g += sign * ((p >> 8) & 0xFF);
        r += sign * ((p >> 16) & 0xFF);
    }

    /// <summary>Smooth value noise (fixed seed), one map per axis: offsets of ±strength/2 px, features ~cell px.</summary>
    private void BuildNoise(double strength, double cell)
    {
        var rng = new Random(1);
        int gw = (int)(_maxW / cell) + 2, gh = (int)(_maxH / cell) + 2;
        var gx = new float[gw * gh];
        var gy = new float[gw * gh];
        for (var k = 0; k < gx.Length; k++) { gx[k] = (float)rng.NextDouble(); gy[k] = (float)rng.NextDouble(); }

        for (var j = 0; j < _maxH; j++)
        {
            var v = (float)(j / cell);
            var j0 = (int)v;
            var fv = Smooth(v - j0);
            for (var i = 0; i < _maxW; i++)
            {
                var u = (float)(i / cell);
                var i0 = (int)u;
                var fu = Smooth(u - i0);
                int a = j0 * gw + i0, b = a + 1, c = a + gw, d = c + 1;
                var n = j * _maxW + i;
                _dx[n] = (short)((Lerp(Lerp(gx[a], gx[b], fu), Lerp(gx[c], gx[d], fu), fv) - 0.5f) * strength);
                _dy[n] = (short)((Lerp(Lerp(gy[a], gy[b], fu), Lerp(gy[c], gy[d], fu), fv) - 0.5f) * strength);
            }
        }

        static float Smooth(float t) => t * t * (3 - 2 * t);
        static float Lerp(float a, float b, float t) => a + (b - a) * t;
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        _thread.Join(500);
    }

    private const uint SrcCopy = 0x00CC0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
}
