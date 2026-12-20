using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using WisprSlop.Core;
using Forms = System.Windows.Forms;

namespace WisprSlop.UI;

/// <summary>
/// The rewrite effect. A drop of the pill's glass flies to the selected text and creeps over it like alien slime: it
/// covers the words themselves (<see cref="SlimeBody"/>), not a box around them, with lumps, drips and a surface that
/// keeps moving (<see cref="Slime"/>). The text behind is swapped (the glass is live, so the new prompt shows through as
/// it lands), then the slime crawls back into a drop that flies home to the pill.
///
/// A see-through, click-through, always-on-top window that never takes the focus, so the app keeps its selection and its
/// caret. It is left out of screen capture, so a grab of the screen under it shows the text behind it. Everything is drawn
/// on its own thread, which hands Windows each picture together with its place and size, so the glass never tears off
/// its shape. With Windows' "animation effects" off, the slime just fades in and out over the text.
/// </summary>
internal sealed class VenomOverlay : IDisposable
{
    private const double FlyMs = 280, SpreadMs = 620, SwallowMs = 420, FadeMs = 160;
    private const int FrameMs = 15;

    private enum Phase { Hidden, Fly, Spread, Hold, Swallow, FlyBack, FadeIn, FadeOut }

    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _gate = new();
    private volatile bool _stop;

    // Set by the UI thread, read by the drawing thread; under _gate.
    private Phase _phase = Phase.Hidden;
    private double _phaseMs;
    private long _phaseAt;
    private TaskCompletionSource? _phaseDone;
    private SlimeBody? _body;
    private Point _from, _to;
    private double _scale = 1;

    // Drawing thread only.
    private readonly Slime _slime = new();
    private readonly List<Goo> _goo = [];
    private readonly Stopwatch _time = Stopwatch.StartNew(); // runs across phases, so the surface never jumps
    private IntPtr _hwnd, _outDc, _outDib, _outBits, _inDc, _inDib, _inBits;
    private int _bufW, _bufH;
    private int[] _behind = [];
    private bool _live, _shown, _logged;

    public VenomOverlay()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "Rewrite slime" };
        _thread.Start();
    }

    /// <summary>Windows' "Animation effects" setting; off means a plain fade.</summary>
    private static bool Motion => SystemParameters.ClientAreaAnimation;

    /// <summary>
    /// Flies a drop of glass from <paramref name="fromPx"/> (the pill's centre) to the text and lets it creep over the
    /// words in <paramref name="linesPx"/> (one box per line). Device pixels. Completes once the text is covered; the
    /// slime then keeps moving until <see cref="UncoverAsync"/>.
    /// </summary>
    public async Task CoverAsync(Point fromPx, IReadOnlyList<Rect> linesPx)
    {
        var (body, scale) = await Task.Run(() =>
        {
            var all = Rect.Empty;
            foreach (var l in linesPx) all.Union(l);
            int x = (int)Math.Floor(all.X), y = (int)Math.Floor(all.Y);
            int w = (int)Math.Ceiling(all.Width) + 1, h = (int)Math.Ceiling(all.Height) + 1;
            var s = ScaleAt(all);
            var words = linesPx;
            if (GrabOnce(x, y, w, h) is { } px)
            {
                var found = Slime.Words(px, w, h, linesPx.Select(l => Rect.Offset(l, -x, -y)), s);
                if (found.Count > 0) words = found.Select(r => Rect.Offset(r, x, y)).ToList();
            }
            return (new SlimeBody(words, fromPx, s), s);
        });
        lock (_gate) (_body, _scale, _from, _to) = (body, scale, fromPx, body.Origin);
        if (Motion)
        {
            await Run(Phase.Fly, FlyMs);
            await Run(Phase.Spread, SpreadMs);
        }
        else await Run(Phase.FadeIn, FadeMs);
        _ = Run(Phase.Hold, double.PositiveInfinity);
    }

    /// <summary>Pulls the slime back into a drop and flies it to <paramref name="homePx"/> (the pill), then hides.</summary>
    public async Task UncoverAsync(Point homePx)
    {
        lock (_gate) if (_phase == Phase.Hidden) return;
        if (Motion)
        {
            await Run(Phase.Swallow, SwallowMs);
            lock (_gate) (_from, _to) = (_to, homePx);
            await Run(Phase.FlyBack, FlyMs);
        }
        else await Run(Phase.FadeOut, FadeMs);
        _ = Run(Phase.Hidden, 0);
    }

    private Task Run(Phase phase, double ms)
    {
        lock (_gate)
        {
            _phaseDone?.TrySetResult(); // a phase cut short counts as done
            _phase = phase;
            _phaseMs = ms;
            _phaseAt = Stopwatch.GetTimestamp();
            _phaseDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _wake.Set();
            return _phaseDone.Task;
        }
    }

    private void Loop()
    {
        var window = new Forms.NativeWindow();
        window.CreateHandle(new Forms.CreateParams
        {
            Caption = "Wispr Slop rewrite",
            Style = unchecked((int)0x80000000), // WS_POPUP
            ExStyle = (int)(Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TRANSPARENT) | WsExLayered | WsExTopmost,
        });
        _hwnd = window.Handle;
        // Without this a grab would show the slime itself; older Windows keeps the picture from before it arrived.
        _live = SetWindowDisplayAffinity(_hwnd, WdaExcludeFromCapture);

        while (!_stop)
        {
            Forms.Application.DoEvents();
            Phase phase;
            double t, s;
            SlimeBody? body;
            Point from, to;
            TaskCompletionSource? done = null;
            lock (_gate)
            {
                (phase, body, from, to, s) = (_phase, _body, _from, _to, _scale);
                var ms = Stopwatch.GetElapsedTime(_phaseAt).TotalMilliseconds;
                t = _phaseMs > 0 ? Math.Min(1, ms / _phaseMs) : 1;
                if (t >= 1) (done, _phaseDone) = (_phaseDone, null);
            }
            if (phase == Phase.Hidden || body is null)
            {
                if (_shown) ShowWindow(_hwnd, 0);
                _shown = false;
                done?.TrySetResult();
                _wake.WaitOne(500);
                continue;
            }
            var began = Stopwatch.GetTimestamp();
            try { Frame(phase, t, body, from, to, s); }
            catch (Exception ex)
            {
                if (!_logged) Log.Error("Drawing the rewrite slime failed", ex);
                _logged = true;
            }
            done?.TrySetResult();
            var rest = FrameMs - (int)Stopwatch.GetElapsedTime(began).TotalMilliseconds;
            if (rest > 0) Thread.Sleep(rest);
        }
        window.DestroyHandle();
        FreeBuffers();
    }

    private void Frame(Phase phase, double t, SlimeBody body, Point from, Point to, double s)
    {
        var time = _time.Elapsed.TotalSeconds;
        var area = body.Bounds;
        double lumps = 1, opacity = 1;
        switch (phase)
        {
            case Phase.Fly or Phase.FlyBack:
                area = SlimeBody.Flight(from, to, t, phase == Phase.Fly, s, _goo);
                lumps = 0.35;
                break;
            case Phase.Spread:
                body.Pieces(t, time, _goo);
                lumps = 0.35 + 0.65 * t;
                break;
            case Phase.Swallow:
                body.Pieces(1 - t * t, time, _goo);
                lumps = 1 - 0.65 * t;
                break;
            default:
                if (!Motion) time = 0;
                body.Pieces(1, time, _goo);
                if (phase == Phase.FadeIn) opacity = t;
                if (phase == Phase.FadeOut) opacity = 1 - t;
                break;
        }

        // Nothing off screen is drawn, so the buffers never grow past the desktop.
        area.Intersect(new Rect(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79)));
        if (area.IsEmpty || area.Width < 2 || area.Height < 2) return;
        int x = (int)area.X, y = (int)area.Y, w = (int)area.Width, h = (int)area.Height;
        EnsureBuffers(w, h);
        if (_live || !_shown) Grab(x, y, w, h);
        unsafe { _slime.Render(_behind, (int*)_outBits, _bufW, w, h, x, y, _goo, (float)s, (float)time, (float)lumps, (float)opacity); }

        var pos = new Pt { X = x, Y = y };
        var size = new Pt { X = w, Y = h };
        var zero = new Pt();
        var blend = 0x01FF0000; // per-pixel alpha, otherwise opaque
        UpdateLayeredWindow(_hwnd, IntPtr.Zero, ref pos, ref size, _outDc, ref zero, 0, ref blend, 2);
        if (_shown) return;
        _shown = true;
        SetWindowPos(_hwnd, -1, 0, 0, 0, 0, 0x0053); // topmost and shown; not activated, moved or sized
    }

    private void Grab(int x, int y, int w, int h)
    {
        var screen = GetDC(IntPtr.Zero);
        var ok = BitBlt(_inDc, 0, 0, w, h, screen, x, y, SrcCopy);
        ReleaseDC(IntPtr.Zero, screen);
        if (!ok) return; // the secure desktop (UAC, lock screen) is up
        GdiFlush();
        for (var j = 0; j < h; j++) Marshal.Copy(_inBits + j * _bufW * 4, _behind, j * w, w);
    }

    private void EnsureBuffers(int w, int h)
    {
        if (_behind.Length < w * h) _behind = new int[w * h];
        if (w <= _bufW && h <= _bufH) return;
        FreeBuffers();
        (_bufW, _bufH) = (Math.Max(w, _bufW), Math.Max(h, _bufH));
        (_outDc, _outDib, _outBits) = MakeBuffer(_bufW, _bufH);
        (_inDc, _inDib, _inBits) = MakeBuffer(_bufW, _bufH);
    }

    private void FreeBuffers()
    {
        Free(_outDc, _outDib);
        Free(_inDc, _inDib);
        (_outDc, _outDib, _inDc, _inDib) = (IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
    }

    private static (IntPtr Dc, IntPtr Dib, IntPtr Bits) MakeBuffer(int w, int h)
    {
        var dc = CreateCompatibleDC(IntPtr.Zero);
        var bi = new BitmapInfoHeader { Size = 40, Width = w, Height = -h, Planes = 1, BitCount = 32 };
        var dib = CreateDIBSection(dc, ref bi, 0, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero)
        {
            DeleteDC(dc);
            throw new InvalidOperationException($"No {w} x {h} picture buffer");
        }
        SelectObject(dc, dib);
        return (dc, dib, bits);
    }

    private static void Free(IntPtr dc, IntPtr dib)
    {
        if (dc == IntPtr.Zero) return;
        DeleteDC(dc); // first: a bitmap still selected into a DC can't be deleted
        DeleteObject(dib);
    }

    private static int[]? GrabOnce(int x, int y, int w, int h)
    {
        var (dc, dib, bits) = MakeBuffer(w, h);
        var screen = GetDC(IntPtr.Zero);
        var ok = BitBlt(dc, 0, 0, w, h, screen, x, y, SrcCopy);
        ReleaseDC(IntPtr.Zero, screen);
        GdiFlush();
        var px = new int[w * h];
        Marshal.Copy(bits, px, 0, px.Length);
        Free(dc, dib);
        return ok ? px : null;
    }

    private static double ScaleAt(Rect r)
    {
        var monitor = MonitorFromPoint(new Pt { X = (int)(r.X + r.Width / 2), Y = (int)(r.Y + r.Height / 2) }, 2);
        return GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi / 96.0 : 1;
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        _thread.Join(500);
    }

    private const int WsExLayered = 0x00080000, WsExTopmost = 0x00000008;
    private const uint WdaExcludeFromCapture = 0x11, SrcCopy = 0x00CC0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct Pt { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Pt p, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr screen, ref Pt pos, ref Pt size, IntPtr src, ref Pt srcPos, int key, ref int blend, uint flags);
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
