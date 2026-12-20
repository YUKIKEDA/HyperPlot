// SPIKE (row R3e3, Issue #515). Not product code.
namespace HyperPlot.ElementDensity;

public enum Kind { Rect, Segment }

/// <summary>Elements in the normalized space [0, 1]²: rects (x0 ≤ x1, y0 ≤ y1) or segments (two end points), and a color value.</summary>
public sealed class Elements
{
    public string Name = "";
    public Kind Kind;
    public int N;
    public double[] X0 = [], Y0 = [], X1 = [], Y1 = [];
    public float[] V = [];

    /// <summary>The bytes of the source columns per element as float32 columns (bars: x and y only; the width and the baseline are constants).</summary>
    public int ColumnBytes;

    public long DataBytes(bool color) => (long)N * (ColumnBytes + (color ? 4 : 0));

    public static Elements Make(string name, int n, ulong seed)
    {
        var e = new Elements { Name = name, N = n, X0 = new double[n], Y0 = new double[n], X1 = new double[n], Y1 = new double[n], V = new float[n] };
        var parts = Math.Max(1, Math.Min(64, n / 65536));
        Parallel.For(0, parts, new ParallelOptions { MaxDegreeOfParallelism = 16 }, p =>
        {
            var from = (int)((long)n * p / parts);
            var to = (int)((long)n * (p + 1) / parts);
            var r = new Rng(seed * 1000003 + (ulong)p * 7919 + 1);
            for (var i = from; i < to; i++)
            {
                Fill(e, name, i, n, ref r);
            }
        });
        e.Kind = name.StartsWith("seg", StringComparison.Ordinal) || name.StartsWith("rule", StringComparison.Ordinal) ? Kind.Segment : Kind.Rect;
        e.ColumnBytes = name.StartsWith("bar", StringComparison.Ordinal) ? 8 : 16;
        return e;
    }

    static double LogUniform(ref Rng r, double lo, double hi) => Math.Exp(Math.Log(lo) + (r.NextDouble() * (Math.Log(hi) - Math.Log(lo))));

    static void Fill(Elements e, string name, int i, int n, ref Rng r)
    {
        switch (name)
        {
            case "rect-uniform":
            {
                // Sizes log-uniform from 2^-20 to 2^-9 of the range (about 0.002 to 3.75 px on a 1,920 px full view).
                var w = LogUniform(ref r, Math.Pow(2, -20), Math.Pow(2, -9));
                var h = LogUniform(ref r, Math.Pow(2, -20), Math.Pow(2, -9));
                var x = r.NextDouble() * (1 - w);
                var y = r.NextDouble() * (1 - h);
                Set(e, i, x, y, x + w, y + h, r.NextDouble());
                break;
            }
            case "rect-cluster":
            {
                // A Gaussian cluster (sigma 0.05) of rects of 2^-16 to 2^-8, and a value that follows the position.
                var w = LogUniform(ref r, Math.Pow(2, -16), Math.Pow(2, -8));
                var h = LogUniform(ref r, Math.Pow(2, -16), Math.Pow(2, -8));
                var x = Math.Clamp(0.5 + (0.05 * r.NextGaussian()), 0, 1 - w);
                var y = Math.Clamp(0.5 + (0.05 * r.NextGaussian()), 0, 1 - h);
                Set(e, i, x, y, x + w, y + h, Math.Clamp(0.5 + (4 * (x - 0.5)) + (0.1 * r.NextGaussian()), 0, 1));
                break;
            }
            case "rect-heatmap":
            {
                // A grid of cells that tile the square, side ⌈√n⌉; the value is a smooth field with noise.
                var side = (int)Math.Ceiling(Math.Sqrt(n));
                var cx = i % side;
                var cy = i / side;
                var x0 = (double)cx / side;
                var y0 = (double)cy / side;
                var v = 0.5 + (0.35 * Math.Sin(x0 * 9) * Math.Cos(y0 * 7)) + (0.1 * (r.NextDouble() - 0.5));
                Set(e, i, x0, y0, (double)(cx + 1) / side, (double)(cy + 1) / side, Math.Clamp(v, 0, 1));
                break;
            }
            case "bar":
            {
                // Bars on a numeric x: n bars side by side, width 0.8 of the spacing, from the baseline 0 to a random walk-ish height.
                var spacing = 1.0 / n;
                var x = (i + 0.1) * spacing;
                var h = Math.Clamp(0.5 + (0.3 * Math.Sin(i * 6.283 / n * 5)) + (0.15 * r.NextGaussian()), 0, 1);
                Set(e, i, x, 0, x + (0.8 * spacing), h, h);
                break;
            }
            case "segment":
            {
                // Segments from a uniform start, a random direction, length log-uniform from 2^-20 to 2^-6.
                var len = LogUniform(ref r, Math.Pow(2, -20), Math.Pow(2, -6));
                var a = r.NextDouble() * 2 * Math.PI;
                var x = r.NextDouble();
                var y = r.NextDouble();
                var x1 = Math.Clamp(x + (len * Math.Cos(a)), 0, 1);
                var y1 = Math.Clamp(y + (len * Math.Sin(a)), 0, 1);
                Set(e, i, x, y, x1, y1, r.NextDouble());
                break;
            }
            case "rule-v":
            {
                // Error-bar-like vertical segments: x uniform, centered on a smooth curve, half length up to 0.05.
                var x = r.NextDouble();
                var c = 0.5 + (0.3 * Math.Sin(x * 12));
                var hl = 0.05 * r.NextDouble();
                Set(e, i, x, c - hl, x, c + hl, hl * 20);
                break;
            }
            default:
                throw new ArgumentException(name);
        }
    }

    static void Set(Elements e, int i, double x0, double y0, double x1, double y1, double v)
    {
        e.X0[i] = x0;
        e.Y0[i] = y0;
        e.X1[i] = x1;
        e.Y1[i] = y1;
        e.V[i] = (float)v;
    }

    /// <summary>The element's bounding box (rect: itself).</summary>
    public void Box(int i, out double x0, out double y0, out double x1, out double y1)
    {
        x0 = Math.Min(X0[i], X1[i]);
        x1 = Math.Max(X0[i], X1[i]);
        y0 = Math.Min(Y0[i], Y1[i]);
        y1 = Math.Max(Y0[i], Y1[i]);
    }
}

/// <summary>splitmix64 / xorshift: a fast seeded generator.</summary>
public struct Rng
{
    ulong _s;
    double _spare;
    bool _has;

    public Rng(ulong seed)
    {
        _s = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
        _spare = 0;
        _has = false;
        Next();
    }

    public ulong Next()
    {
        var z = _s += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    public double NextDouble() => (Next() >> 11) * (1.0 / (1UL << 53));

    public double NextGaussian()
    {
        if (_has)
        {
            _has = false;
            return _spare;
        }

        double u, v, s;
        do
        {
            u = (2 * NextDouble()) - 1;
            v = (2 * NextDouble()) - 1;
            s = (u * u) + (v * v);
        }
        while (s >= 1 || s == 0);
        var m = Math.Sqrt(-2 * Math.Log(s) / s);
        _spare = v * m;
        _has = true;
        return u * m;
    }
}
