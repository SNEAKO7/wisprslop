using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WisprSlop.UI;

/// <summary>
/// Heavy frosted glass for the rewrite overlay. Grabs the screen under a region (the overlay is excluded from capture,
/// so the grab shows what is behind it, including the text changing), shrinks it by <see cref="Shrink"/>, blurs the
/// small copy and hands it to the UI, which stretches it back up smoothly. Blurring the small copy makes a strong blur
/// cheap: a few hundred thousand pixel reads a frame, on its own thread.
/// </summary>
internal sealed class FrostGrab : IDisposable
{
    private const int Shrink = 6;     // device pixels per frosted pixel
    private const int BlurRadius = 2; // in frosted pixels, three passes: roughly a 30 px blur on screen
    private const int GapMs = 16;     // at most ~60 grabs a second

    private readonly Dispatcher _ui;
    private readonly Action<BitmapSource> _onFrame;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _gate = new();
    private volatile bool _stop;
    private int _pending;
    private int _rx, _ry, _rw, _rh; // requested region, device pixels; 0 size = paused
    private WriteableBitmap? _bitmap;

    // Worker buffers, reused while the size stays.
    private int[] _small = [], _tmp = [], _raw = [];
    private int _sw, _sh;

    /// <param name="onFrame">Called on the UI thread with the frosted picture of the last requested region.</param>
    public FrostGrab(Dispatcher ui, Action<BitmapSource> onFrame)
    {
        _ui = ui;
        _onFrame = onFrame;
        _thread = new Thread(Run) { IsBackground = true, Name = "Rewrite frost" };
        _thread.Start();
    }

    /// <summary>What to frost (device pixels). An empty region pauses the work.</summary>
    public void Request(int x, int y, int w, int h)
    {
        lock (_gate) (_rx, _ry, _rw, _rh) = (x, y, Math.Max(0, w), Math.Max(0, h));
        _wake.Set();
    }

    private void Run()
    {
        var last = 0L;
        while (!_stop)
        {
            int x, y, w, h;
            lock (_gate) (x, y, w, h) = (_rx, _ry, _rw, _rh);
            if (w < Shrink || h < Shrink) { _wake.WaitOne(); continue; }
            var wait = last + GapMs - Environment.TickCount64;
            if (wait > 0) { _wake.WaitOne((int)wait); continue; }
            if (Volatile.Read(ref _pending) != 0) { _wake.WaitOne(4); continue; }
            last = Environment.TickCount64;
            try { Grab(x, y, w, h); }
            catch { /* a display change mid-grab: try again next frame */ }
        }
    }

    private void Grab(int x, int y, int w, int h)
    {
        int sw = (w + Shrink - 1) / Shrink, sh = (h + Shrink - 1) / Shrink;
        if (_raw.Length < w * h) _raw = new int[w * h];
        if (sw != _sw || sh != _sh) { _small = new int[sw * sh]; _tmp = new int[sw * sh]; (_sw, _sh) = (sw, sh); }

        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bi = new BitmapInfoHeader { Size = 40, Width = w, Height = -h, Planes = 1, BitCount = 32 };
        var dib = CreateDIBSection(screen, ref bi, 0, out var bits, IntPtr.Zero, 0);
        var old = SelectObject(mem, dib);
        var ok = BitBlt(mem, 0, 0, w, h, screen, x, y, SrcCopy);
        ReleaseDC(IntPtr.Zero, screen);
        if (ok)
        {
            GdiFlush();
            Marshal.Copy(bits, _raw, 0, w * h);
        }
        SelectObject(mem, old);
        DeleteObject(dib);
        DeleteDC(mem);
        if (!ok) return; // the secure desktop (UAC, lock screen) is up

        // Shrink: average each Shrink x Shrink block, then lift it toward white a little, as frosted glass does.
        for (var j = 0; j < sh; j++)
            for (var i = 0; i < sw; i++)
            {
                int b = 0, g = 0, r = 0, n = 0;
                int y1 = Math.Min(h, (j + 1) * Shrink), x1 = Math.Min(w, (i + 1) * Shrink);
                for (var yy = j * Shrink; yy < y1; yy++)
                {
                    var row = yy * w;
                    for (var xx = i * Shrink; xx < x1; xx++)
                    {
                        var p = _raw[row + xx];
                        b += p & 0xFF; g += (p >> 8) & 0xFF; r += (p >> 16) & 0xFF; n++;
                    }
                }
                b = b / n * 7 / 8 + 32; g = g / n * 7 / 8 + 32; r = r / n * 7 / 8 + 32;
                _small[j * sw + i] = b | (g << 8) | (r << 16);
            }

        for (var pass = 0; pass < 3; pass++)
        {
            BlurH(_small, _tmp, sw, sh, BlurRadius);
            BlurV(_tmp, _small, sw, sh, BlurRadius);
        }

        var frame = (int[])_small.Clone();
        Volatile.Write(ref _pending, 1);
        _ui.BeginInvoke(DispatcherPriority.Render, () => Present(frame, sw, sh));
    }

    private void Present(int[] pixels, int w, int h)
    {
        try
        {
            if (_stop) return;
            if (_bitmap is null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
                _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
            _bitmap.WritePixels(new Int32Rect(0, 0, w, h), pixels, w * 4, 0);
            _onFrame(_bitmap);
        }
        finally
        {
            Volatile.Write(ref _pending, 0);
        }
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
