using System.Windows;

namespace WisprSlop.UI;

/// <summary>How the slime sits on a set of words and how it gets there: creeping word to word from where the drop lands.</summary>
internal sealed class SlimeBody
{
    private readonly record struct Blob(Rect Word, double Delay, double Pad);
    private readonly record struct Drip(int Blob, double X, double Dir, double Length, double R, double Speed, double Phase);

    private const double DropR = 17; // the pill is 34 DIPs high while recording

    private readonly List<Blob> _blobs = [];
    private readonly List<Drip> _drips = [];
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
        var far = Math.Max(1, words.Max(r => (Centre(r) - Origin).Length));
        var bounds = Rect.Empty;
        foreach (var r in words)
        {
            _blobs.Add(new Blob(r, 0.85 * (Centre(r) - Origin).Length / far + 0.15 * rng.NextDouble(), (4 + 4.5 * rng.NextDouble()) * s));
            bounds.Union(r);
        }
        bounds.Inflate(40 * s, 40 * s);
        Bounds = bounds;

        // Drips where the edge is open: long ones hang below, short stubs push up. None between lines of text.
        for (var i = 0; i < words.Count; i++)
        {
            var r = words[i];
            for (var x = r.Left + (6 + 34 * rng.NextDouble()) * s; x < r.Right; x += (26 + 130 * rng.NextDouble()) * s)
            {
                var down = rng.NextDouble() < 0.68;
                var probe = new Rect(x - 4 * s, down ? r.Bottom + 1 : r.Top - 1 - 22 * s, 8 * s, 22 * s);
                var own = i;
                if (words.Where((_, j) => j != own).Any(o => o.IntersectsWith(probe))) continue;
                _drips.Add(new Drip(i, x, down ? 1 : -1, (down ? 4 + 22 * Math.Pow(rng.NextDouble(), 1.6) : 3 + 7 * rng.NextDouble()) * s,
                    (1.8 + 3.2 * rng.NextDouble()) * s, 0.5 + 0.9 * rng.NextDouble(), 6.3 * rng.NextDouble()));
            }
        }
    }

    /// <summary>The slime when it has crept <paramref name="grow"/> (0..1) of the way over the words.</summary>
    public void Pieces(double grow, double time, List<Goo> goo)
    {
        goo.Clear();
        for (var i = 0; i < _blobs.Count; i++)
        {
            var (r, _, pad) = _blobs[i];
            var g = Growth(i, grow);
            if (g <= 0) continue;
            var half = r.Height / 2;
            var inset = Math.Min(r.Width / 2, half * 0.5);
            double a = r.Left + inset, b = r.Right - inset, y = r.Top + half;
            // It pours in from the side nearer the landing spot.
            if (Math.Abs(a - Origin.X) > Math.Abs(b - Origin.X)) (a, b) = (b, a);
            var breathe = 1 + 0.10 * Math.Sin(1.7 * time + i * 1.9);
            Add(goo, a, y, a + (b - a) * g, y, (half + pad * breathe) * (0.35 + 0.65 * g) * Math.Min(1, 4 * g));
        }
        foreach (var d in _drips)
        {
            var g = Growth(d.Blob, grow);
            if (g < 0.5) continue;
            var r = _blobs[d.Blob].Word;
            var start = d.Dir > 0 ? r.Bottom : r.Top;
            var len = d.Length * (2 * g - 1) * (0.62 + 0.38 * Math.Sin(d.Speed * time + d.Phase));
            var x = d.X + 1.5 * _s * Math.Sin(0.8 * time + d.Phase);
            // A thin neck with a heavier bead at the tip.
            Add(goo, d.X, start, x, start + d.Dir * (len + 4 * _s), d.R * 0.75);
            Add(goo, x, start + d.Dir * (len + 5 * _s), x, start + d.Dir * (len + 6 * _s), d.R * 1.35);
        }
        // What has not been poured out yet is still a drop where it landed.
        var left = 1 - 2.2 * grow;
        if (left > 0) Add(goo, Origin.X, Origin.Y, Origin.X, Origin.Y, DropR * _s * Math.Sqrt(left));
    }

    /// <summary>The drop in flight: the pill's shape gathers into a ball that trails a string of slime, along a thrown arc.</summary>
    /// <param name="outward">From the pill to the text; otherwise back home, where it takes the pill's shape again.</param>
    /// <returns>The pixels it can touch.</returns>
    public static Rect Flight(Point from, Point to, double t, bool outward, double s, List<Goo> goo)
    {
        goo.Clear();
        var bounds = Rect.Empty;
        var ahead = from;
        var pill = outward ? Math.Max(0, 1 - t / 0.35) : Math.Max(0, (t - 0.65) / 0.35); // 1 = the pill's own shape
        for (var i = 0; i < 6; i++)
        {
            var p = At(Math.Max(0, t - 0.045 * i));
            var r = (DropR - i * 2.4) * s;
            var wide = i == 0 ? 35 * s * pill * pill : 0;
            Add(goo, p.X - wide, p.Y, p.X + wide, p.Y, r);
            if (i > 0) Add(goo, p.X, p.Y, ahead.X, ahead.Y, r * 0.45); // a strand keeps the tail on
            ahead = p;
            bounds.Union(new Rect(p.X - wide - r, p.Y - r, 2 * (wide + r), 2 * r));
        }
        bounds.Inflate(22 * s, 22 * s);
        return bounds;

        Point At(double u)
        {
            var e = u < 0.5 ? 4 * u * u * u : 1 - Math.Pow(-2 * u + 2, 3) / 2;
            return new Point(from.X + (to.X - from.X) * e, from.Y + (to.Y - from.Y) * e - Math.Sin(Math.PI * e) * 40 * s);
        }
    }

    private static void Add(List<Goo> goo, double ax, double ay, double bx, double by, double r) =>
        goo.Add(new Goo((float)ax, (float)ay, (float)bx, (float)by, (float)r));

    private double Growth(int i, double grow)
    {
        const double own = 0.38; // the part of the creep one word takes
        var v = Math.Clamp((grow - _blobs[i].Delay * (1 - own)) / own, 0, 1);
        return v * v * (3 - 2 * v);
    }

    private static Point Centre(Rect r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
}
