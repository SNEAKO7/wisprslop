using System.Windows;

namespace WisprSlop.UI;

/// <summary>The pill's outline, device pixels: its centre, half its width and half its height.</summary>
internal readonly record struct PillShape(Point At, double Half, double R)
{
    public PillShape Toward(PillShape to, double t) =>
        new(At + (to.At - At) * t, Half + (to.Half - Half) * t, R + (to.R - R) * t);
}

/// <summary>
/// The shape of the slime over a set of words, as a bundle of pointed strands, like a symbiote pulling itself over skin:
/// from where it lands, strands race along each line of text at their own pace, side by side, and fill in behind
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
        // What has not been poured out yet is still a knot where it landed.
        var left = 1 - 2.4 * grow;
        if (left > 0) Knot(goo, Origin, 1.35 * DropR * _s * Math.Sqrt(left), 1.35, 0.85, time, id + 1);
    }

    /// <summary>
    /// The slime with nothing to cover: never a ball but a writhing knot of ropes, with spikes that lash out and pull back,
    /// each in its own time, and webbing stretched between them.
    /// </summary>
    private static void Knot(List<Goo> goo, Point at, double size, double wide, double tall, double time, int id)
    {
        Point Polar(double angle, double far) => new(at.X + Math.Cos(angle) * far * size * wide, at.Y + Math.Sin(angle) * far * size * tall);

        // Ropes that cross near the middle, pointed at both ends.
        for (var k = 0; k < 5; k++, id++)
        {
            var a = k * 0.66 + 0.45 * Math.Sin(1.7 * time + 2.1 * k);
            Point from = Polar(a, 1.05 + 0.25 * Math.Sin(2.3 * time + 1.3 * k)), to = Polar(a + Math.PI + 0.7 * Math.Sin(1.3 * time + 3.7 * k), 0.95 + 0.3 * Math.Sin(2.9 * time + 4.1 * k));
            var over = Polar(a + Math.PI / 2, 0.75 * Math.Sin(2.1 * time + 1.9 * k));
            var last = from;
            for (var i = 1; i <= 8; i++)
            {
                double u = i / 8.0, v = 1 - u;
                var next = new Point(v * v * from.X + 2 * v * u * over.X + u * u * to.X, v * v * from.Y + 2 * v * u * over.Y + u * u * to.Y);
                Add(goo, last, next, Rope(u - 0.125), Rope(u), id);
                last = next;
            }
        }
        double Rope(double u) => size * 0.16 * Math.Pow(Math.Max(0, Math.Sin(Math.PI * Math.Clamp(u, 0, 1))), 0.8);

        const int spikes = 11;
        var tips = new Point[spikes];
        for (var k = 0; k < spikes; k++, id++)
        {
            var a = k * 2 * Math.PI / spikes + 0.35 * Math.Sin(5.3 * k) + 0.22 * Math.Sin(1.9 * time + k);
            var lash = Math.Max(0, Math.Sin((2.2 + 0.31 * (k * 7 % 5)) * time + 2.6 * k));
            var reach = 0.95 + 1.35 * lash * lash * (0.55 + 0.45 * Math.Abs(Math.Sin(3.1 * k)));
            var hook = 0.75 * Math.Sin(2.4 * time + 1.7 * k);
            var last = Polar(a, 0.25);
            for (var i = 1; i <= 6; i++)
            {
                var u = i / 6.0;
                var next = Polar(a + hook * u * u, 0.25 + (reach - 0.25) * u);
                Add(goo, last, next, size * 0.13 * Math.Pow(1 - u + 1 / 6.0, 0.9), size * 0.13 * Math.Pow(1 - u, 0.9), id);
                if (i == 4) tips[k] = next;
                last = next;
            }
        }
        // Webbing: threads between neighbouring spikes, sagging towards the knot.
        for (var k = 0; k < spikes; k += k % 3 == 1 ? 2 : 1, id++)
        {
            Point a = tips[k], b = tips[(k + 1) % spikes];
            var mid = new Point(0.36 * (a.X + b.X) + 0.28 * at.X, 0.36 * (a.Y + b.Y) + 0.28 * at.Y);
            Add(goo, a, mid, size * 0.05, size * 0.025, id);
            Add(goo, mid, b, size * 0.025, size * 0.05, id);
        }
    }

    /// <summary>
    /// The slime at the pill, anywhere between a writhing knot (<paramref name="calm"/> 0) and exactly the pill's own
    /// shape (1). It is one body all the way: its ropes and spikes are drawn into the pill, or pushed out of it.
    /// </summary>
    /// <returns>The pixels it can touch.</returns>
    public static Rect AtPill(PillShape pill, double calm, double s, double time, List<Goo> goo)
    {
        goo.Clear();
        var bounds = new Rect(pill.At, pill.At);
        if (calm < 1)
        {
            Knot(goo, pill.At, DropR * s, 1.5, 0.85, 1.5 * time, 1);
            // Each piece slides onto the pill's centre line and thins until it adds nothing to the outline.
            var gone = pill.R - 7 * Slime.Melt * s;
            var thin = Math.Pow(calm, 4);
            for (var i = 0; i < goo.Count; i++)
            {
                var g = goo[i];
                Point a = Drawn(g.Ax, g.Ay), b = Drawn(g.Bx, g.By);
                goo[i] = new Goo((float)a.X, (float)a.Y, (float)b.X, (float)b.Y, Thin(g.RA), Thin(g.RB), g.Strand);
            }
            bounds.Inflate(62 * s * (1 - calm), 36 * s * (1 - calm));

            Point Drawn(double x, double y)
            {
                var line = pill.At.X + Math.Clamp((x - pill.At.X) * (1 + calm), pill.R - pill.Half, pill.Half - pill.R);
                return new Point(x + (line - x) * calm, y + (pill.At.Y - y) * calm);
            }
            float Thin(double r) => (float)(r * (1 - calm) + gone * thin);
        }
        if (calm > 0)
        {
            var wide = new Vector(Math.Max(0, pill.Half - pill.R) * calm, 0);
            Add(goo, pill.At - wide, pill.At + wide, pill.R * calm, pill.R * calm, 0);
        }
        bounds.Union(new Rect(pill.At.X - pill.Half, pill.At.Y - pill.R, 2 * pill.Half, 2 * pill.R));
        bounds.Inflate(20 * s, 20 * s);
        return bounds;
    }

    /// <summary>The pill's shape while it shows a recording, or a message at its narrowest.</summary>
    public static PillShape Home(Point at, double s) => new(at, (35 + DropR) * s, DropR * s);

    /// <summary>
    /// The slime in flight: the pill's shape tears into a knot that drags ragged strings behind it, along a thrown arc.
    /// Its first and last pictures are exactly the pill, and the knot <see cref="Pieces"/> draws where it lands.
    /// </summary>
    /// <param name="outward">From the pill to the text; otherwise back home, into the pill's shape.</param>
    /// <returns>The pixels it can touch.</returns>
    public static Rect Flight(PillShape home, Point there, double t, bool outward, double s, double time, List<Goo> goo)
    {
        goo.Clear();
        Point from = outward ? home.At : there, to = outward ? there : home.At;
        var landed = outward ? t : 1 - t; // 0 at the pill, 1 at the text
        var pill = Math.Max(0, 1 - landed / 0.3);
        var head = At(t);
        var bounds = new Rect(head, head);
        if (pill > 0)
        {
            var r = home.R * Math.Sqrt(pill);
            var wide = new Vector(Math.Max(0, home.Half - home.R) * pill * pill, 0);
            Add(goo, head - wide, head + wide, r, r, 0);
            bounds = new Rect(head - wide, head + wide);
        }
        if (pill < 1)
        {
            // Tall while it flies, wide where it lands; its writhing speeds up away from the text.
            var rest = Math.Pow(landed, 3);
            Knot(goo, head, DropR * s * Math.Sqrt(1 - pill) * (1 + 0.35 * rest), 0.85 + 0.5 * rest, 1.25 - 0.4 * rest,
                time + (outward ? -5 : 5) * (1 - landed), 100);
        }
        var loose = Math.Min(1, Math.Min(landed, 1 - landed) / 0.2);
        if (loose <= 0)
        {
            bounds.Inflate(48 * s, 48 * s);
            return bounds;
        }
        // The strings: each its own length and swing, some tied to the next by a thread.
        var ties = new Point[6];
        for (var k = 0; k < 6; k++)
        {
            var at = head;
            var lag = 0.09 + 0.05 * (k * 5 % 6) / 2.0;
            var r = 3.2 + 1.1 * (k * 7 % 4);
            for (var i = 1; i <= 10; i++)
            {
                var u = i / 10.0;
                var p = At(Math.Max(0, t - u * lag));
                var side = (k - 2.5) * (4.5 + 5 * u) + 7 * u * Math.Sin(7 * u + 11 * t + 2.3 * k);
                p += new Vector(side * s * loose, 3 * s * u * Math.Sin(5 * u + 1.7 * k));
                Add(goo, at, p, Thin(r * Math.Pow(1.1 - u, 0.8)), Thin(r * Math.Pow(1 - u, 0.8)), k + 1);
                bounds.Union(p);
                at = p;
                if (i == 3 + k % 3) ties[k] = p;
            }
        }
        for (var k = 0; k < 5; k += 1 + k % 2) Add(goo, ties[k], ties[k + 1], Thin(1.3), Thin(0.9), 10 + k);
        bounds.Inflate(48 * s, 48 * s);
        return bounds;

        // Drawn in, a string gets thinner than nothing, so it adds nothing to the outline.
        double Thin(double r) => (r * loose - 7 * Slime.Melt * Math.Pow(1 - loose, 2)) * s;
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
