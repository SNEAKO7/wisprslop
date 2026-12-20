using System.Windows;

namespace WisprSlop.UI;

/// <summary>
/// The shape of the slime over a set of words, as a bundle of pointed strands, like a symbiote pulling itself over skin:
/// from where the drop lands, strands race along each line of text at their own pace, side by side, and fill in behind
/// their tips; thin tendrils whip out of the edge and curl back.
/// </summary>
internal sealed class SlimeBody
{
    /// <summary>One strand along a row of words, from Start to End (End is left of Start for one running left).</summary>
    private readonly record struct Strand(double Start, double End, double Y, double R, double Stray, double Weave, double Delay, double Last, double Seed);
    private readonly record struct Whip(Point Root, double Up, double Lean, double Length, double R, double Delay, double Speed, double Seed);

    private const double DropR = 17; // the pill is 34 DIPs high while recording

    private readonly List<Strand> _strands = [];
    private readonly List<(Point A, Point B, double Delay)> _links = [];
    private readonly List<Whip> _whips = [];
    private readonly double _s;

    /// <summary>Where the drop lands: the word nearest the pill.</summary>
    public Point Origin { get; }

    /// <summary>The pixels the slime can ever touch.</summary>
    public Rect Bounds { get; }

    /// <param name="words">One box per word, device pixels; at least one.</param>
    /// <param name="home">The pill's centre.</param>
    /// <param name="s">Device pixels per DIP.</param>
    public SlimeBody(IReadOnlyList<Rect> words, Point home, double s)
    {
        _s = s;
        var rng = new Random(11);
        Origin = Centre(words.MinBy(r => (Centre(r) - home).Length));
        var rows = Rows(words);
        var far = Math.Max(6 * rows[0].Height, rows.Max(r => Math.Abs(Centre(r).Y - Origin.Y)));
        var bounds = Rect.Empty;
        foreach (var row in rows)
        {
            bounds.Union(row);
            // Other lines wait a little, so a slime that has shrunk to a blob is one blob.
            var away = Math.Abs(Centre(row).Y - Origin.Y);
            var delay = away < 1 && row.Left <= Origin.X && Origin.X <= row.Right ? 0 : 0.15 + 0.25 * away / far;
            var start = Math.Clamp(Origin.X, row.Left, row.Right);
            // Enough strands to cover the letters, two that weave across them, and at each edge two
            // thinner ones that peel away and come back.
            var n = Math.Clamp((int)Math.Round(row.Height / (6.5 * s)), 2, 7);
            for (var k = -2; k < n + 4; k++)
                foreach (var end in new[] { row.Left, row.Right })
                {
                    var weaves = k >= n + 2;
                    var loose = k < 0 ? -1 : k >= n && !weaves ? 1 : 0;
                    var past = (5 + 26 * rng.NextDouble() * rng.NextDouble()) * s * (end == row.Left ? -1 : 1);
                    _strands.Add(new Strand(start, end + past, weaves ? Centre(row).Y : row.Top + (Math.Clamp(k, 0, n - 1) + 0.5) * row.Height / n,
                        loose == 0 && !weaves ? row.Height / (2 * n) + (2.9 + 1.1 * rng.NextDouble()) * s : (2 + 2.2 * rng.NextDouble()) * s,
                        loose * (6 + 8 * rng.NextDouble()) * s, weaves ? row.Height * 0.5 : 2.1 * s, delay, delay + (1 - delay) * (0.55 + 0.45 * rng.NextDouble()), 100 * rng.NextDouble()));
                }
            // The way from line to line: each row is reached from the one nearer the landing spot.
            var from = rows.Where(o => Math.Abs(Centre(o).Y - Origin.Y) < Math.Abs(Centre(row).Y - Origin.Y) - 1)
                .OrderBy(o => Math.Abs(Centre(o).Y - Centre(row).Y)).Cast<Rect?>().FirstOrDefault();
            if (from is { } f && Math.Abs(Centre(f).Y - Centre(row).Y) < 4 * row.Height)
                _links.Add((new Point(Math.Clamp(start, f.Left, f.Right), Centre(f).Y), new Point(start, Centre(row).Y), delay));
        }
        bounds.Inflate(52 * s, 46 * s);
        Bounds = bounds;

        // Tendrils, only where the edge is open: none between lines of text.
        foreach (var row in rows)
            for (var x = row.Left + 50 * rng.NextDouble() * s; x < row.Right && _whips.Count < 60; x += (18 + 80 * rng.NextDouble()) * s)
            {
                var up = rng.NextDouble() < 0.5 ? -1 : 1;
                var root = new Point(x, up < 0 ? row.Top : row.Bottom);
                var probe = new Rect(x - 8 * s, up < 0 ? row.Top - 1 - 20 * s : row.Bottom + 1, 16 * s, 20 * s);
                if (rows.Any(o => o != row && o.IntersectsWith(probe))) continue;
                var away = x < Origin.X ? -1 : 1;
                // It grows out of a strand, so it waits until the strands have passed.
                var lead = _strands.Where(d => Math.Abs(d.Y - Centre(row).Y) < row.Height / 2 && Math.Sign(d.End - d.Start) == away && (x - d.Start) * away >= 0)
                    .Select(d => d.Delay + (d.Last - d.Delay) * (1 - Math.Sqrt(Math.Max(0, 1 - (x - d.Start) / (d.End - d.Start))))).DefaultIfEmpty(0.3).Average();
                _whips.Add(new Whip(root, up, away * (0.5 + 1.3 * rng.NextDouble()), (16 + 26 * Math.Pow(rng.NextDouble(), 1.3)) * s, (2.4 + 2.2 * rng.NextDouble()) * s,
                    lead, 0.6 + 0.7 * rng.NextDouble(), 100 * rng.NextDouble()));
            }
    }

    /// <summary>The slime when it has crept <paramref name="grow"/> (0..1) of the way over the words.</summary>
    public void Pieces(double grow, double time, List<Goo> goo)
    {
        goo.Clear();
        var id = 0;
        foreach (var d in _strands)
        {
            id++;
            var p = Math.Clamp((grow - d.Delay) / (d.Last - d.Delay), 0, 1);
            if (p <= 0) continue;
            p = 1 - (1 - p) * (1 - p);
            var run = (d.End - d.Start) * p;
            var dir = Math.Sign(run);
            var length = Math.Abs(run);
            // Long needle tips while racing, blunter ones at rest.
            var taper = (12 + 50 * (1 - p)) * _s;
            var step = 13 * _s;
            var n = Math.Max(1, (int)Math.Ceiling(length / step));
            Point At(double along)
            {
                var x = d.Start + dir * along;
                var u = x / _s;
                var sway = Math.Sin(u / 31 + d.Seed + 0.8 * time) + 0.6 * Math.Sin(u / 13 + 2 * d.Seed - 1.2 * time);
                return new Point(x, d.Y + (d.Stray == 0 ? d.Weave * sway : d.Stray * (0.55 + 0.5 * sway)));
            }
            double Thick(double along) => d.R * Math.Pow(Math.Clamp((length - along) / taper, 0, 1), 0.7) * Math.Min(1, 0.4 + length / (30 * _s))
                                          * (1 + 0.16 * Math.Sin(along / (17 * _s) + 3 * d.Seed - 1.5 * time));
            for (var i = 0; i < n; i++)
            {
                double a = length * i / n, b = length * (i + 1) / n;
                Add(goo, At(a), At(b), Thick(a), Thick(b), id);
            }
        }
        foreach (var (a, b, delay) in _links)
        {
            id++;
            var p = Math.Clamp((grow - delay * 0.6) / 0.15, 0, 1);
            if (p > 0) Add(goo, a, a + (b - a) * p, 3.2 * _s, 1.5 * _s, id);
        }
        foreach (var w in _whips)
        {
            id++;
            // All lash out as the front passes; afterwards each stretches and curls back in its own time.
            var since = grow - w.Delay;
            if (since <= 0) continue;
            var lash = grow < 1 ? Math.Sin(Math.PI * Math.Min(1, since / 0.4)) : 0;
            var rest = Math.Max(0, Math.Sin(w.Speed * time + w.Seed));
            var reach = w.Length * Math.Max(lash, (0.25 + 0.6 * rest) * Math.Min(1, since / 0.3));
            if (reach < 2 * _s) continue;
            var curl = 0.9 * Math.Sin(1.6 * time + w.Seed) * 0.35 + 1.1;
            var at = w.Root;
            for (var i = 0; i < 6; i++)
            {
                // It leaves the edge steeply, then bends over along the line, like a hook.
                var bend = curl * w.Lean * i / 5.0;
                var next = at + new Vector(Math.Sin(bend), w.Up * Math.Cos(bend)) * (reach / 6 + (i == 0 ? 2 * _s : 0));
                Add(goo, at, next, w.R * (1 - i / 6.0), w.R * (1 - (i + 1) / 6.0), id);
                at = next;
            }
        }
        // What has not been poured out yet is still a drop where it landed.
        var left = 1 - 2.4 * grow;
        if (left > 0) Add(goo, Origin, Origin, DropR * _s * Math.Sqrt(left), DropR * _s * Math.Sqrt(left), id + 1);
    }

    /// <summary>The drop in flight: the pill's shape gathers into a ball that drags pointed strands behind it, along a thrown arc.</summary>
    /// <param name="outward">From the pill to the text; otherwise back home, where it takes the pill's shape again.</param>
    /// <returns>The pixels it can touch.</returns>
    public static Rect Flight(Point from, Point to, double t, bool outward, double s, List<Goo> goo)
    {
        goo.Clear();
        var pill = outward ? Math.Max(0, 1 - t / 0.35) : Math.Max(0, (t - 0.65) / 0.35); // 1 = the pill's own shape
        var head = At(t);
        var wide = new Vector(35 * s * pill * pill, 0);
        Add(goo, head - wide, head + wide, DropR * s, DropR * s, 0);
        var bounds = new Rect(head - wide, head + wide);
        for (var k = 0; k < 5; k++)
        {
            var at = head;
            for (var i = 1; i <= 8; i++)
            {
                var u = i / 8.0;
                var p = At(Math.Max(0, t - u * (0.10 + 0.045 * k)));
                var side = (k - 2) * (5.5 + 3 * u) + 3 * u * Math.Sin(9 * u + 14 * t + 2.3 * k);
                p += new Vector(side * s, 0);
                Add(goo, at, p, (6 - 5.2 * (u - 0.125)) * s, (6 - 5.2 * u) * s, k + 1);
                bounds.Union(p);
                at = p;
            }
        }
        bounds.Inflate(40 * s, 40 * s);
        return bounds;

        Point At(double u)
        {
            var e = u < 0.5 ? 4 * u * u * u : 1 - Math.Pow(-2 * u + 2, 3) / 2;
            return new Point(from.X + (to.X - from.X) * e, from.Y + (to.Y - from.Y) * e - Math.Sin(Math.PI * e) * 40 * s);
        }
    }

    /// <summary>Words side by side make a row; a wide gap (columns, tabs) starts a new one, so nothing empty is covered.</summary>
    private static List<Rect> Rows(IReadOnlyList<Rect> words)
    {
        var rows = new List<Rect>();
        foreach (var w in words)
        {
            var row = rows.Count > 0 ? rows[^1] : Rect.Empty;
            var sameLine = !row.IsEmpty && Math.Min(row.Bottom, w.Bottom) - Math.Max(row.Top, w.Top) > -2 && w.Left >= row.Left;
            if (sameLine && w.Left - row.Right < 2.2 * Math.Max(row.Height, w.Height)) rows[^1] = Rect.Union(row, w);
            else rows.Add(w);
        }
        return rows;
    }

    private static void Add(List<Goo> goo, Point a, Point b, double ra, double rb, int strand) =>
        goo.Add(new Goo((float)a.X, (float)a.Y, (float)b.X, (float)b.Y, (float)ra, (float)rb, strand));

    private static Point Centre(Rect r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
}
