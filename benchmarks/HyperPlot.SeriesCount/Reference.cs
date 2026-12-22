// SPIKE (row R3g, Issue #841). Not product code.
namespace HyperPlot.SeriesCount;

/// <summary>
/// The same rule by brute force: every raw segment by itself, every pixel it touches stamped with the series' number, so that
/// no interval is merged and no column is summed. Shares with the walker only the boundaries and the map of y.
/// </summary>
public static unsafe class Reference
{
    public static ushort[] Count(Scene scene, Window v, bool step, int w, int h, int workers)
    {
        var bounds = View.Boundaries(v, w);
        var total = new int[w * h];
        var next = -1;
        Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, _ =>
        {
            var stamp = new int[w * h];
            var mine = new int[w * h];
            int s;
            while ((s = Interlocked.Increment(ref next)) < scene.Key.Series)
            {
                Series(scene, s, v, step, bounds, w, h, stamp, mine);
            }

            lock (total)
            {
                for (var i = 0; i < total.Length; i++)
                {
                    total[i] += mine[i];
                }
            }
        });
        return Array.ConvertAll(total, i => checked((ushort)i));
    }

    static void Series(Scene scene, int s, Window v, bool step, double[] b, int w, int h, int[] stamp, int[] mine)
    {
        var n = scene.N;
        var ys = scene.Y + ((long)s * n);
        var (sy, oy) = (-h / (v.Y1 - v.Y0), v.Y1 * h / (v.Y1 - v.Y0));
        double X(int i) => scene.X == null ? scene.Uniform!.GetValue(i) : scene.X[((long)s * n) + i];

        void Stamp(int c, double y0, double y1)
        {
            var (lo, hi) = (Math.Floor(Math.Min(y0, y1)), Math.Floor(Math.Max(y0, y1)));
            for (var r = Math.Max(0, lo); r <= Math.Min(h - 1, hi); r++)
            {
                ref var at = ref stamp[((int)r * w) + c];
                if (at != s + 1)
                {
                    at = s + 1;
                    mine[((int)r * w) + c]++;
                }
            }
        }

        int Col(double x)
        {
            var i = Array.BinarySearch(b, x);
            return i >= 0 ? i : ~i - 1;   // -1 left of the view, w at or past its end
        }

        void Segment(double xa, double ya, double xb, double yb)
        {
            var (ca, cb) = (Col(xa), Col(xb));
            for (var c = Math.Max(ca, 0); c <= Math.Min(cb, w - 1); c++)
            {
                var y0 = c == ca ? ya : ya + ((yb - ya) / (xb - xa) * (b[c] - xa));
                var y1 = c == cb ? yb : ya + ((yb - ya) / (xb - xa) * (b[c + 1] - xa));
                Stamp(c, y0, y1);
            }
        }

        for (var i = 0; i < n; i++)
        {
            if (float.IsNaN(ys[i]))
            {
                continue;
            }

            var (xa, ya) = (X(i), (ys[i] * sy) + oy);
            if (i + 1 < n && !float.IsNaN(ys[i + 1]))
            {
                var (xb, yb) = (X(i + 1), (ys[i + 1] * sy) + oy);
                if (step)
                {
                    Segment(xa, ya, xb, ya);
                    Segment(xb, ya, xb, yb);
                }
                else
                {
                    Segment(xa, ya, xb, yb);
                }
            }
            else if (Col(xa) is var c && c >= 0 && c < w)
            {
                Stamp(c, ya, ya);
            }
        }
    }
}
