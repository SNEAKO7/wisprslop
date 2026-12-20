using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using WisprSlop.Core;
using Forms = System.Windows.Forms;

namespace WisprSlop.UI;

/// <summary>
/// The rewrite effect. A drop of the pill's glass flies to the selected text and creeps over it like alien slime: it
/// covers the words themselves (<see cref="SlimeBody"/>), not a box around them, as a bundle of wet strands that
/// keep moving (<see cref="Slime"/>). It swallows the text: the words are drawn into it as it shrinks to a blob, and a
/// veil in the box's own colour hides the real ones, which stay selected in the app until the new prompt is pasted over
/// them. Then it swells out over the new prompt (the glass is live), and crawls back into a drop that flies home to the pill.
///
/// A see-through, click-through, always-on-top window that never takes the focus, so the app keeps its selection and its
/// caret. It is left out of screen capture, so a grab of the screen under it shows the text behind it. Everything is drawn
/// on its own thread, which hands Windows each picture together with its place and size, so the glass never tears off
/// its shape. With Windows' "animation effects" off, the slime just fades in and out over the text.
/// </summary>
internal sealed class VenomOverlay : IDisposable
{
    private const double FlyMs = 220, SpreadMs = 440, AbsorbMs = 400, RegrowMs = 440, SwallowMs = 380, FadeMs = 160;
    private const int FrameMs = 15;

    private enum Phase { Hidden, Fly, Spread, Hold, Absorb, Blob, Regrow, Swallow, FlyBack, FadeIn, FadeOut }

    /// <summary>A still picture over <paramref name="Area"/> without the old text; pixels with no alpha are see-through.</summary>
    /// <param name="Text">Where the old text is, all lines together.</param>
    /// <param name="Paper">The colour of the box around it.</param>
    private sealed record Veil(Int32Rect Area, int[] Px, Int32Rect Text, int Paper);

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
    private Veil? _veil;
    private IReadOnlyList<Rect> _lines = []; // the old text
    private IntPtr _window;                  // the app it is in
    private Point _from, _to;
    private double _scale = 1;

    // Drawing thread only.
    private readonly Slime _slime = new();
    private readonly List<Goo> _goo = [];
    private readonly Stopwatch _time = Stopwatch.StartNew(); // runs across phases, so the surface never jumps
    private IntPtr _hwnd, _outDc, _outDib, _outBits, _inDc, _inDib, _inBits;
    private int _bufW, _bufH;
    private int[] _behind = [], _warp = [];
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
        var (body, scale) = await Task.Run(() => BodyOver(linesPx, fromPx));
        lock (_gate)
        {
            (_body, _scale, _from, _to) = (body, scale, fromPx, body.Origin);
            (_lines, _veil, _window) = (linesPx, null, Native.GetForegroundWindow());
        }
        if (Motion)
        {
            await Run(Phase.Fly, FlyMs);
            await Run(Phase.Spread, SpreadMs);
        }
        else await Run(Phase.FadeIn, FadeMs);
        _ = Run(Phase.Hold, double.PositiveInfinity);
    }

    private static (SlimeBody Body, double Scale) BodyOver(IReadOnlyList<Rect> linesPx, Point nearPx)
    {
        var all = Bounds(linesPx);
        var s = ScaleAt(new Rect(all.X, all.Y, all.Width, all.Height));
        var words = linesPx;
        if (GrabOnce(all.X, all.Y, all.Width, all.Height) is { } px)
        {
            var found = Slime.Words(px, all.Width, all.Height, linesPx.Select(l => Rect.Offset(l, -all.X, -all.Y)), s);
            if (found.Count > 0) words = found.Select(r => Rect.Offset(r, all.X, all.Y)).ToList();
        }
        return (new SlimeBody(words, nearPx, s), s);
    }

    private static Int32Rect Bounds(IEnumerable<Rect> rects)
    {
        var all = Rect.Empty;
        foreach (var r in rects) all.Union(r);
        int x = (int)Math.Floor(all.X), y = (int)Math.Floor(all.Y);
        return new Int32Rect(x, y, (int)Math.Ceiling(all.Right) - x + 1, (int)Math.Ceiling(all.Bottom) - y + 1);
    }

    // Without motion, or where a grab would show the slime itself, it just stays over the text.
    private bool Absorbs => Motion && _live;

    /// <summary>Swallows the covered text: the slime shrinks to a blob that keeps squirming, and the words go with it.</summary>
    public async Task AbsorbAsync()
    {
        if (!Absorbs) return;
        var veil = await Task.Run(() => MakeVeil(null));
        lock (_gate) _veil = veil;
        await Run(Phase.Absorb, AbsorbMs);
        _ = Run(Phase.Blob, double.PositiveInfinity);
    }

    /// <summary>
    /// Keeps <paramref name="roomPx"/> looking as it does now while the new text is pasted into it, so the text isn't seen
    /// before the slime is over it. Completes once that is on screen.
    /// </summary>
    public async Task HoldStillAsync(Rect roomPx)
    {
        if (!Absorbs) return;
        var veil = await Task.Run(() => MakeVeil(roomPx));
        lock (_gate) _veil = veil;
        await Task.Delay(3 * FrameMs);
    }

    /// <summary>Swells out of the blob over the text in <paramref name="linesPx"/>, until it is covered.</summary>
    public async Task RegrowAsync(IReadOnlyList<Rect> linesPx)
    {
        lock (_gate) if (_phase != Phase.Blob) return;
        Point blob;
        lock (_gate) blob = _to;
        var (body, scale) = await Task.Run(() => BodyOver(linesPx, blob));
        lock (_gate) (_body, _scale, _from, _to) = (body, scale, blob, body.Origin);
        await Run(Phase.Regrow, RegrowMs);
        _ = Run(Phase.Hold, double.PositiveInfinity);
    }

    /// <summary>A picture of the old text's lines (or of all of <paramref name="room"/>) with the text painted over.</summary>
    private Veil? MakeVeil(Rect? room)
    {
        IReadOnlyList<Rect> lines;
        double s;
        lock (_gate) (lines, s) = (_lines, _scale);
        var text = Bounds(lines);
        var ring = (int)Math.Ceiling(7 * s);
        var area = Bounds([new Rect(text.X - ring, text.Y - ring, text.Width + 2 * ring, text.Height + 2 * ring), room ?? Rect.Empty]);
        if (GrabOnce(area.X, area.Y, area.Width, area.Height) is not { } px) return null;

        // The box's colour: the most common one just around the text (the text itself has the selection's colour).
        var count = new Dictionary<int, int>();
        int x0 = text.X - area.X, y0 = text.Y - area.Y, x1 = x0 + text.Width, y1 = y0 + text.Height, near = (int)Math.Ceiling(2 * s);
        for (var y = Math.Max(0, y0 - ring); y < Math.Min(area.Height, y1 + ring); y++)
            for (var x = Math.Max(0, x0 - ring); x < Math.Min(area.Width, x1 + ring); x++)
            {
                if (x >= x0 - near && x < x1 + near && y >= y0 - near && y < y1 + near) continue;
                var c = px[y * area.Width + x] & 0xFFFFFF;
                count[c] = count.GetValueOrDefault(c) + 1;
            }
        var paper = count.MaxBy(c => c.Value).Key;

        for (var i = 0; i < px.Length; i++) px[i] = room is null ? 0 : px[i] & 0xFFFFFF | 0xFF << 24;
        foreach (var l in lines)
            for (var y = Math.Max(0, (int)(l.Top - s) - area.Y); y < Math.Min(area.Height, (int)Math.Ceiling(l.Bottom + s) - area.Y); y++)
                Array.Fill(px, paper | 0xFF << 24, y * area.Width + Math.Max(0, (int)(l.Left - s) - area.X),
                    Math.Min(area.Width, (int)Math.Ceiling(l.Right + s) - area.X) - Math.Max(0, (int)(l.Left - s) - area.X));
        return new Veil(area, px, text, paper);
    }

    /// <summary>Pulls the slime back into a drop and flies it to <paramref name="homePx"/> (the pill), then hides.</summary>
    public async Task UncoverAsync(Point homePx)
    {
        bool blob;
        lock (_gate)
        {
            if (_phase == Phase.Hidden) return;
            blob = _phase is Phase.Absorb or Phase.Blob;
        }
        if (Motion)
        {
            if (!blob) await Run(Phase.Swallow, SwallowMs);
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
            Veil? veil;
            Point from, to;
            TaskCompletionSource? done = null;
            lock (_gate)
            {
                (phase, body, from, to, s) = (_phase, _body, _from, _to, _scale);
                veil = Native.GetForegroundWindow() == _window ? _veil : null; // never over another app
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
            try { Frame(phase, t, body, veil, from, to, s); }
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

    private void Frame(Phase phase, double t, SlimeBody body, Veil? veil, Point from, Point to, double s)
    {
        var time = _time.Elapsed.TotalSeconds;
        var area = body.Bounds;
        double lumps = 1, opacity = 1, hide = 0;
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
            case Phase.Absorb:
                body.Pieces(1 - (1 - BlobGrow(time)) * t * t, time, _goo);
                hide = 1;
                break;
            case Phase.Blob:
                body.Pieces(BlobGrow(time), time, _goo);
                hide = 1;
                break;
            case Phase.Regrow:
                var from0 = BlobGrow(time);
                body.Pieces(from0 + (1 - from0) * t, time, _goo);
                // The new text can start elsewhere: the blob slides there as it swells.
                var slide = (from - to) * Math.Pow(1 - Math.Min(1, t / 0.4), 2);
                for (var i = 0; i < _goo.Count; i++)
                    _goo[i] = _goo[i] with { Ax = _goo[i].Ax + (float)slide.X, Ay = _goo[i].Ay + (float)slide.Y, Bx = _goo[i].Bx + (float)slide.X, By = _goo[i].By + (float)slide.Y };
                area.Union(Rect.Inflate(new Rect(from, from), 40 * s, 40 * s));
                hide = 1;
                break;
            case Phase.Swallow:
                body.Pieces(1 - t * t, time, _goo);
                lumps = 1 - 0.65 * t;
                hide = Math.Max(0, 1 - t / 0.2); // the rest of the box goes live while the text is still covered
                break;
            default:
                if (!Motion) time = 0;
                body.Pieces(1, time, _goo);
                if (phase == Phase.FadeIn) opacity = t;
                if (phase == Phase.FadeOut) opacity = 1 - t;
                break;
        }

        if (veil is null) hide = 0;
        else if (hide > 0) area.Union(new Rect(veil.Area.X, veil.Area.Y, veil.Area.Width, veil.Area.Height));

        // Nothing off screen is drawn, so the buffers never grow past the desktop.
        area.Intersect(new Rect(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79)));
        if (area.IsEmpty || area.Width < 2 || area.Height < 2) return;
        int x = (int)area.X, y = (int)area.Y, w = (int)area.Width, h = (int)area.Height;
        EnsureBuffers(w, h);
        if (_live || !_shown) Grab(x, y, w, h);
        if (hide > 0 && phase is Phase.Absorb or Phase.Blob) Squeeze(veil!, phase == Phase.Blob ? 1 : t, to, x, y, w, h);
        unsafe
        {
            _slime.Render(_behind, (int*)_outBits, _bufW, w, h, x, y, _goo, (float)s, (float)time, (float)lumps, (float)opacity);
            if (hide > 0) Lay(veil!, hide, (int*)_outBits, x, y, w, h);
        }

        var pos = new Pt { X = x, Y = y };
        var size = new Pt { X = w, Y = h };
        var zero = new Pt();
        var blend = 0x01FF0000; // per-pixel alpha, otherwise opaque
        UpdateLayeredWindow(_hwnd, IntPtr.Zero, ref pos, ref size, _outDc, ref zero, 0, ref blend, 2);
        if (_shown) return;
        _shown = true;
        SetWindowPos(_hwnd, -1, 0, 0, 0, 0, 0x0053); // topmost and shown; not activated, moved or sized
    }

    /// <summary>How far the blob reaches out: it squirms and pulses.</summary>
    private static double BlobGrow(double time) => 0.075 + 0.035 * Math.Sin(6.5 * time) + 0.015 * Math.Sin(11 * time);

    /// <summary>What the glass shows while it swallows the text: the words drawn together towards the blob, then none.</summary>
    private void Squeeze(Veil veil, double t, Point into, int x, int y, int w, int h)
    {
        int x0 = Math.Max(0, veil.Text.X - x), x1 = Math.Min(w, veil.Text.X + veil.Text.Width - x);
        int y0 = Math.Max(0, veil.Text.Y - y), y1 = Math.Min(h, veil.Text.Y + veil.Text.Height - y);
        if (x0 >= x1 || y0 >= y1) return;
        if (_warp.Length < w * h) _warp = new int[w * h];
        Array.Copy(_behind, _warp, w * h);
        double k = 1 / Math.Max(0.03, 1 - t * t), ox = into.X - x, oy = into.Y - y;
        Parallel.For(y0, y1, j =>
        {
            var sy = (int)(oy + (j - oy) * k);
            for (var i = x0; i < x1; i++)
            {
                var sx = (int)(ox + (i - ox) * k);
                _behind[j * w + i] = t < 1 && sx >= x0 && sx < x1 && sy >= y0 && sy < y1 ? _warp[sy * w + sx] : veil.Paper;
            }
        });
    }

    /// <summary>Puts the veil under the slime that is already drawn.</summary>
    private unsafe void Lay(Veil veil, double opacity, int* output, int x, int y, int w, int h)
    {
        var a = veil.Area;
        int x0 = Math.Max(0, a.X - x), x1 = Math.Min(w, a.X + a.Width - x);
        Parallel.For(Math.Max(0, a.Y - y), Math.Max(Math.Max(0, a.Y - y), Math.Min(h, a.Y + a.Height - y)), j =>
        {
            var row = output + (long)j * _bufW;
            var from = (j + y - a.Y) * a.Width + x - a.X;
            for (var i = x0; i < x1; i++)
            {
                var v = veil.Px[from + i];
                if (v >> 24 == 0) continue;
                var p = (uint)row[i];
                var left = (int)((255 - (p >> 24)) * opacity); // what the slime lets through here
                if (left == 0) continue;
                row[i] = (int)(p + ((uint)left << 24)) + (((v >> 16) & 0xFF) * left / 255 << 16) + (((v >> 8) & 0xFF) * left / 255 << 8) + (v & 0xFF) * left / 255;
            }
        });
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
