using System.Windows;

namespace WisprSlop.UI;

/// <summary>One piece of slime: a fat line from A to B (device pixels). Pieces close together melt into one body.</summary>
internal readonly record struct Goo(float Ax, float Ay, float Bx, float By, float R);

/// <summary>
/// Draws liquid glass in any shape. The shape is a distance field: every <see cref="Goo"/> adds to it and neighbours fuse
/// smoothly, then slow noise makes the edge lumpy. The field's slope is the surface of the slime, which bends the screen
/// behind it like a lens and catches the light. Pure arithmetic on pixel arrays, so it can be drawn and checked off screen.
/// </summary>
internal sealed class Slime
{
    private const int Cell = 3; // device pixels per field sample; the field is smooth, so it is stretched between samples

    private float[] _sum = [], _dist = [], _high = [], _nx = [], _ny = [];
    private int[] _soft = [], _tmp = [];

    /// <param name="behind">The screen behind, 0xRRGGBB, <paramref name="w"/> x <paramref name="h"/>.</param>
    /// <param name="output">Premultiplied ARGB, rows of <paramref name="stride"/> pixels.</param>
    /// <param name="left">Screen position of the region, so the lumps stay put when the region moves.</param>
    /// <param name="s">Device pixels per DIP.</param>
    /// <param name="lumps">How uneven the edge is, 0..1.</param>
    public unsafe void Render(int[] behind, int* output, int stride, int w, int h, int left, int top,
        IReadOnlyList<Goo> goo, float s, float time, float lumps, float opacity)
    {
        int gw = w / Cell + 3, gh = h / Cell + 3, n = gw * gh;
        if (_sum.Length < n) (_sum, _dist, _high, _nx, _ny) = (new float[n], new float[n], new float[n], new float[n], new float[n]);
        if (_soft.Length < w * h) (_soft, _tmp) = (new int[w * h], new int[w * h]);
        Array.Clear(_sum, 0, n);

        // Smooth union: the sum of exp(-d/melt) over all pieces, turned back into one distance below.
        var melt = 4.5f * s;
        var reach = 4.5f * melt;
        foreach (var g in goo)
        {
            if (g.R <= 0.3f) continue;
            float ax = g.Ax - left, ay = g.Ay - top, dx = g.Bx - g.Ax, dy = g.By - g.Ay, len2 = dx * dx + dy * dy;
            var far = g.R + reach;
            int x0 = Math.Max(0, (int)((Math.Min(ax, ax + dx) - far) / Cell)), x1 = Math.Min(gw - 1, (int)((Math.Max(ax, ax + dx) + far) / Cell) + 1);
            int y0 = Math.Max(0, (int)((Math.Min(ay, ay + dy) - far) / Cell)), y1 = Math.Min(gh - 1, (int)((Math.Max(ay, ay + dy) + far) / Cell) + 1);
            for (var j = y0; j <= y1; j++)
                for (var i = x0; i <= x1; i++)
                {
                    float px = i * Cell - ax, py = j * Cell - ay;
                    var u = len2 > 0 ? Math.Clamp((px * dx + py * dy) / len2, 0, 1) : 0;
                    float ex = px - u * dx, ey = py - u * dy;
                    var d = MathF.Sqrt(ex * ex + ey * ey) - g.R;
                    if (d < reach) _sum[j * gw + i] += MathF.Exp(-d / melt);
                }
        }

        // Distance to the edge (negative inside), made lumpy, and the height of the surface above the page.
        var dome = 11 * s;
        Parallel.For(0, gh, j =>
        {
            for (var i = 0; i < gw; i++)
            {
                var k = j * gw + i;
                if (_sum[k] <= 0) { _dist[k] = reach; _high[k] = 0; continue; }
                float x = (i * Cell + left) / s, y = (j * Cell + top) / s;
                var d = -melt * MathF.Log(_sum[k]);
                // It swells freely but thins only a little, so no letter pokes out.
                d -= lumps * s * 4 * (MathF.Exp(1.3f * Noise(x / 27, y / 21, time * 0.55f) + 0.5f * Noise(x / 10, y / 10, time * 0.9f + 40)) - 1);
                _dist[k] = d;
                var u = Math.Clamp(-d / dome, 0, 1);
                _high[k] = dome * MathF.Sqrt(1 - (1 - u) * (1 - u))
                           + u * s * (9f * Noise(x / 24, y / 15, time * 0.7f + 80) + 2.2f * Noise(x / 9, y / 8, time + 120));
            }
        });
        Parallel.For(0, gh, j =>
        {
            int up = Math.Max(0, j - 1) * gw, down = Math.Min(gh - 1, j + 1) * gw;
            for (var i = 0; i < gw; i++)
            {
                var k = j * gw + i;
                _nx[k] = (_high[j * gw + Math.Max(0, i - 1)] - _high[j * gw + Math.Min(gw - 1, i + 1)]) / (2 * Cell);
                _ny[k] = (_high[up + i] - _high[down + i]) / (2 * Cell);
            }
        });

        Soften(behind, w, h, Math.Max(1, (int)MathF.Round(5 * s)));

        // Light from the upper left.
        const float lx = -0.42f, ly = -0.62f;
        const float hx = -0.23f, hy = -0.34f, hz = 0.91f; // halfway between the light and the eye: where it glints
        var bend = 16 * s;
        Parallel.For(0, h, y =>
        {
            var row = output + (long)y * stride;
            for (var x = 0; x < w; x++)
            {
                float fx = (float)x / Cell, fy = (float)y / Cell;
                int i = (int)fx, j = (int)fy;
                fx -= i;
                fy -= j;
                var k = j * gw + i;
                var d = Mix(_dist, k, gw, fx, fy);
                if (d > 14 * s) { row[x] = 0; continue; }

                // A soft shadow falls just outside and a little below.
                var sd = Math.Max(0, Mix(_dist, Math.Max(0, j - (int)MathF.Ceiling(s)) * gw + i, gw, fx, fy)) / (4.5f * s);
                var shade = 0.30f * MathF.Exp(-sd * sd);
                var cover = Math.Clamp(0.5f - d, 0, 1);
                if (cover <= 0) { row[x] = (int)(shade * opacity * 255) << 24; continue; }

                float nx = Mix(_nx, k, gw, fx, fy), ny = Mix(_ny, k, gw, fx, fy);
                var inv = 1 / MathF.Sqrt(nx * nx + ny * ny + 1);
                float ux = nx * inv, uy = ny * inv;
                var p = _soft[Math.Clamp((int)(y - uy * bend), 0, h - 1) * w + Math.Clamp((int)(x - ux * bend), 0, w - 1)];
                float r = (p >> 16) & 0xFF, g = (p >> 8) & 0xFF, b = p & 0xFF;

                var depth = -d / s;
                // Darker toward the rim, where you look through more of it; then a thin bright edge, as on the pill.
                var toLight = ux * lx + uy * ly;
                var dark = 1 - 0.34f * MathF.Exp(-depth * depth / 22) - 0.20f * Math.Max(0, -toLight);
                var lit = Math.Max(0, ux * hx + uy * hy + inv * hz);
                var gloss = MathF.Pow(lit, 220) * 0.60f + MathF.Pow(lit, 26) * 0.12f;
                var back = Math.Max(0, -toLight) * MathF.Exp(-depth / 3.2f) * 0.30f; // light leaving the far side
                var rim = MathF.Exp(-depth * 1.5f) * (0.22f + 0.45f * Math.Max(0, toLight));
                var white = Math.Min(1, gloss + back + rim);
                r = r * dark * (1 - white) + 255 * white;
                g = g * dark * (1 - white) + 255 * white;
                b = b * dark * (1 - white) + 255 * white;

                var a = (cover + (1 - cover) * shade) * opacity;
                var m = cover * opacity;
                row[x] = (int)(a * 255) << 24 | (int)(r * m) << 16 | (int)(g * m) << 8 | (int)(b * m);
            }
        });
    }

    private static float Mix(float[] f, int k, int gw, float fx, float fy)
    {
        var a = f[k] + (f[k + 1] - f[k]) * fx;
        var b = f[k + gw] + (f[k + gw + 1] - f[k + gw]) * fx;
        return a + (b - a) * fy;
    }

    /// <summary>The screen behind, softened until words melt into tone: two box-blur passes into <see cref="_soft"/>.</summary>
    private void Soften(int[] src, int w, int h, int r)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            var from = pass == 0 ? src : _soft;
            Parallel.For(0, h, y => Blur(from, _tmp, y * w, 1, w, r));
            Parallel.For(0, w, x => Blur(_tmp, _soft, x, w, h, r));
        }
    }

    private static void Blur(int[] src, int[] dst, int start, int step, int count, int r)
    {
        var n = 2 * r + 1;
        int sb = 0, sg = 0, sr = 0;
        for (var k = -r; k <= r; k++) Add(src[start + Math.Clamp(k, 0, count - 1) * step], 1);
        for (var x = 0; x < count; x++)
        {
            dst[start + x * step] = sb / n | sg / n << 8 | sr / n << 16;
            Add(src[start + Math.Min(x + r + 1, count - 1) * step], 1);
            Add(src[start + Math.Max(x - r, 0) * step], -1);
        }

        void Add(int p, int sign)
        {
            sb += sign * (p & 0xFF);
            sg += sign * ((p >> 8) & 0xFF);
            sr += sign * ((p >> 16) & 0xFF);
        }
    }

    /// <summary>Smooth noise, about -1..1.</summary>
    private static float Noise(float x, float y, float z)
    {
        int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y), zi = (int)MathF.Floor(z);
        float u = Ease(x - xi), v = Ease(y - yi), t = Ease(z - zi);
        return Lerp(Plane(zi), Plane(zi + 1), t) * 2 - 1;

        float Plane(int zz) => Lerp(Lerp(Hash(xi, yi, zz), Hash(xi + 1, yi, zz), u), Lerp(Hash(xi, yi + 1, zz), Hash(xi + 1, yi + 1, zz), u), v);
        static float Ease(float f) => f * f * (3 - 2 * f);
        static float Lerp(float a, float b, float f) => a + (b - a) * f;
    }

    private static float Hash(int x, int y, int z)
    {
        unchecked
        {
            var n = (uint)(x * 374761393 + y * 668265263 + z * 1274126177);
            n = (n ^ (n >> 13)) * 1274126177u;
            return ((n ^ (n >> 16)) & 0xFFFF) / 65535f;
        }
    }

    /// <summary>
    /// Where the words are inside <paramref name="lines"/> (pixels of the picture): each run of ink, found by comparing
    /// with the line's most common colour. A line whose ink can't be told apart counts as one word.
    /// </summary>
    public static List<Rect> Words(int[] px, int w, int h, IEnumerable<Rect> lines, double s)
    {
        var words = new List<Rect>();
        foreach (var line in lines)
        {
            int x0 = Math.Clamp((int)line.Left, 0, w), x1 = Math.Clamp((int)Math.Ceiling(line.Right), 0, w);
            int y0 = Math.Clamp((int)line.Top, 0, h), y1 = Math.Clamp((int)Math.Ceiling(line.Bottom), 0, h);
            if (x1 - x0 < 2 || y1 - y0 < 2) continue;

            var count = new Dictionary<int, int>();
            for (var y = y0; y < y1; y++)
                for (var x = x0; x < x1; x++)
                {
                    var key = px[y * w + x] & 0xF8F8F8;
                    count[key] = count.GetValueOrDefault(key) + 1;
                }
            var paper = count.MaxBy(c => c.Value).Key;
            bool Ink(int x, int y)
            {
                var p = px[y * w + x];
                return Math.Abs((p & 0xFF) - (paper & 0xFF)) > 48 || Math.Abs(((p >> 8) & 0xFF) - ((paper >> 8) & 0xFF)) > 48
                       || Math.Abs(((p >> 16) & 0xFF) - ((paper >> 16) & 0xFF)) > 48;
            }
            bool InkInRow(int y, int a, int b) { for (var x = a; x < b; x++) if (Ink(x, y)) return true; return false; }
            bool InkInColumn(int x, int a, int b) { for (var y = a; y < b; y++) if (Ink(x, y)) return true; return false; }

            var before = words.Count;
            // A tall box is a whole block of text (the app gave no lines): split it into rows first.
            var rows = y1 - y0 > 48 * s ? Runs(y0, y1, y => InkInRow(y, x0, x1), 2 * s) : [(y0, y1)];
            foreach (var (top, bottom) in rows)
                foreach (var (a, b) in Runs(x0, x1, x => InkInColumn(x, top, bottom), Math.Min(bottom - top, 48 * s) * 0.16))
                {
                    int t = top, u = bottom;
                    while (t < u - 1 && !InkInRow(t, a, b)) t++;
                    while (u > t + 1 && !InkInRow(u - 1, a, b)) u--;
                    words.Add(new Rect(a, t, b - a, u - t));
                }
            if (words.Count == before) words.Add(new Rect(x0, y0, x1 - x0, y1 - y0));
        }
        return words;
    }

    /// <summary>Stretches of [from, to) where <paramref name="on"/> holds, joined across gaps of up to <paramref name="gap"/>.</summary>
    private static List<(int From, int To)> Runs(int from, int to, Func<int, bool> on, double gap)
    {
        var runs = new List<(int From, int To)>();
        for (var i = from; i < to; i++)
        {
            if (!on(i)) continue;
            if (runs.Count > 0 && i - runs[^1].To <= gap) runs[^1] = (runs[^1].From, i + 1);
            else runs.Add((i, i + 1));
        }
        return runs;
    }
}
