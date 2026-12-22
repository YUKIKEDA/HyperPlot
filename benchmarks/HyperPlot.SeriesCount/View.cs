// SPIKE (row R3g, Issue #841). Not product code.
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace HyperPlot.SeriesCount;

public enum Source
{
    /// <summary>The points M4.Extract gives.</summary>
    M4,

    /// <summary>All the rows in view: the first, the last, and a SIMD minimum and maximum of each pixel column's rows.</summary>
    Scan,
}

public readonly record struct Form(Source From, Sink Sink);

public readonly record struct Window(double X0, double X1, double Y0, double Y1);

public sealed class Result
{
    public ushort[] Count = [];
    public double Wall, M4, Walk, Reduce;    // ms; M4 and Walk are the workers' sums over the number of workers
    public long Points, Deposits, RowsTouched, QueryColumns, RowsInView;
}

/// <summary>One view of W x H pixels, on one thread or several.</summary>
public sealed unsafe class View(int w, int h, int maxWorkers) : IDisposable
{
    readonly nint[] _grids = [.. Enumerable.Range(0, maxWorkers).Select(_ => (nint)NativeMemory.AlignedAlloc((nuint)((long)w * (h + 1) * 4), 64))];
    readonly M4Point[][] _points = [.. Enumerable.Range(0, maxWorkers).Select(_ => new M4Point[M4.MaxPointCount(w)])];
    readonly ushort[] _out = new ushort[w * h];

    /// <summary>What the last run with Sink.Norm gave, in units of 1 / Walker.One.</summary>
    public readonly uint[] Norm = new uint[w * h];

    public void Dispose()
    {
        foreach (var g in _grids)
        {
            NativeMemory.AlignedFree((void*)g);
        }
    }

    public static double[] Boundaries(Window v, int w)
    {
        var b = new double[w + 1];
        for (var k = 0; k < w; k++)
        {
            b[k] = v.X0 + ((v.X1 - v.X0) / w * k);
        }

        b[w] = v.X1;
        return b;
    }

    public Result Run(Scene scene, Window v, Form form, bool step, int workers)
    {
        var r = new Result();
        var bounds = Boundaries(v, w);
        var next = 0;
        var batch = Math.Max(1, scene.Key.Series / 512);
        long m4 = 0, walk = 0, reduce = 0;
        var t0 = Stopwatch.GetTimestamp();
        void Work(int id)
        {
            var grid = (short*)_grids[id];
            var a = Stopwatch.GetTimestamp();
            NativeMemory.Clear(grid, (nuint)((long)w * (h + 1) * (form.Sink == Sink.Norm ? 4 : 2)));
            var clear = Stopwatch.GetTimestamp() - a;
            long tm = 0, tw = 0;
            fixed (double* b = bounds)
            {
                var walker = new Walker(b, w, h, grid, form.Sink);
                int from;
                while ((from = Interlocked.Add(ref next, batch) - batch) < scene.Key.Series)
                {
                    for (var s = from; s < Math.Min(from + batch, scene.Key.Series); s++)
                    {
                        var t = Stopwatch.GetTimestamp();
                        if (form.From == Source.M4)
                        {
                            var n = Extract(scene, s, bounds, _points[id]);
                            var u = Stopwatch.GetTimestamp();
                            tm += u - t;
                            t = u;
                            Feed(_points[id].AsSpan(0, n), b, v, step, ref walker);
                        }
                        else
                        {
                            Scan(scene, s, b, v, step, ref walker);
                        }

                        tw += Stopwatch.GetTimestamp() - t;
                    }
                }

                Interlocked.Add(ref r.Points, walker.Points);
                Interlocked.Add(ref r.Deposits, walker.Deposits);
                Interlocked.Add(ref r.RowsTouched, walker.Rows);
            }

            Interlocked.Add(ref m4, tm);
            Interlocked.Add(ref walk, tw);
            Interlocked.Add(ref reduce, clear);
        }

        Go(workers, Work);
        var t1 = Stopwatch.GetTimestamp();
        Go(workers, id => Reduce(form.Sink, id, workers));
        var t2 = Stopwatch.GetTimestamp();
        var ms = 1000.0 / Stopwatch.Frequency;
        r.Wall = (t2 - t0) * ms;
        r.M4 = m4 * ms / workers;
        r.Walk = walk * ms / workers;
        r.Reduce = ((reduce / (double)workers) + (t2 - t1)) * ms;
        r.Count = _out;
        return r;
    }

    static void Go(int workers, Action<int> body)
    {
        if (workers == 1)
        {
            body(0);
        }
        else
        {
            Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, body);
        }
    }

    // Adds the workers' grids and, for Diff, the rows above; a strip of pixel columns a worker, one pass.
    void Reduce(Sink sink, int id, int workers)
    {
        var strips = Math.Max(1, workers);
        if (sink == Sink.Norm)
        {
            var edge = (w / strips) & ~15;
            var (c0, c1) = (id * edge, id == strips - 1 ? w : (id + 1) * edge);
            var acc = new uint[c1 - c0];
            for (var y = 0; y <= h; y++)
            {
                for (var g = 0; g < workers; g++)
                {
                    var from = new ReadOnlySpan<uint>((uint*)_grids[g] + ((long)y * w) + c0, c1 - c0);
                    var i = 0;
                    for (; i <= acc.Length - Vector<uint>.Count; i += Vector<uint>.Count)
                    {
                        (new Vector<uint>(acc, i) + new Vector<uint>(from[i..])).CopyTo(acc, i);
                    }

                    for (; i < acc.Length; i++)
                    {
                        acc[i] += from[i];
                    }
                }

                if (y < h)
                {
                    acc.CopyTo(Norm, (y * w) + c0);
                }
                else if (acc.AsSpan().ContainsAnyExcept(0u))
                {
                    throw new InvalidOperationException("A column does not return to 0.");
                }
            }

            return;
        }

        fixed (ushort* o = _out)
        {
            if (sink == Sink.Diff)
            {
                var edge = (w / strips) & ~15;
                var (c0, c1) = (id * edge, id == strips - 1 ? w : (id + 1) * edge);
                var acc = stackalloc short[c1 - c0];
                NativeMemory.Clear(acc, (nuint)((c1 - c0) * 2));
                for (var y = 0; y < h; y++)
                {
                    for (var g = 0; g < workers; g++)
                    {
                        Add(acc, (short*)_grids[g] + ((long)y * w) + c0, c1 - c0);
                    }

                    new Span<short>(acc, c1 - c0).CopyTo(new Span<short>((short*)o + ((long)y * w) + c0, c1 - c0));
                }

                return;
            }

            // Touch: by columns; add, then turn into rows by blocks of 16 columns.
            var each = (w + strips - 1) / strips;
            var end = Math.Min(w, (id + 1) * each);
            var sum = stackalloc short[16 * h];
            for (var c = id * each; c < end; c += 16)
            {
                var n = Math.Min(16, end - c);
                NativeMemory.Clear(sum, (nuint)(16 * h * 2));
                for (var g = 0; g < workers; g++)
                {
                    Add(sum, (short*)_grids[g] + ((long)c * h), n * h);
                }

                for (var y = 0; y < h; y++)
                {
                    for (var i = 0; i < n; i++)
                    {
                        o[((long)y * w) + c + i] = (ushort)sum[(i * h) + y];
                    }
                }
            }
        }
    }

    static void Add(short* into, short* from, int n)
    {
        var i = 0;
        for (; i <= n - Vector<short>.Count; i += Vector<short>.Count)
        {
            (Vector.Load(into + i) + Vector.Load(from + i)).Store(into + i);
        }

        for (; i < n; i++)
        {
            into[i] += from[i];
        }
    }

    public static int Extract(Scene scene, int s, double[] bounds, M4Point[] points)
    {
        var origin = new ScaleOrigin(0, 0);
        var result = scene.Uniform is { } u
            ? M4.Extract(u, scene.Pyramids[s], origin, bounds, points)
            : M4.Extract(scene.Xs!, scene.Pyramids[0], origin, bounds, points, default, new RowRange((long)s * scene.N, (long)(s + 1) * scene.N), true);
        return result.IsProvisional ? throw new InvalidOperationException("provisional") : result.Count;
    }

    void Feed(ReadOnlySpan<M4Point> points, double* b, Window v, bool step, ref Walker walker)
    {
        var (sy, oy) = (-h / (v.Y1 - v.Y0), v.Y1 * h / (v.Y1 - v.Y0));
        var col = -1;
        var last = 0.0;
        var has = false;
        walker.Points += points.Length;
        foreach (ref readonly var p in points)
        {
            while (col < w && p.X >= b[col + 1])
            {
                col++;
            }

            if (p.BreakBefore)
            {
                walker.Break();
                has = false;
            }

            var y = (p.Y * sy) + oy;
            if (step && has)
            {
                walker.Point(p.X, last, col);
            }

            walker.Point(p.X, y, col);
            last = y;
            has = true;
        }

        walker.End();
    }

    void Scan(Scene scene, int s, double* b, Window v, bool step, ref Walker walker)
    {
        var (sy, oy) = (-h / (v.Y1 - v.Y0), v.Y1 * h / (v.Y1 - v.Y0));
        var n = scene.N;
        var ys = scene.Y + ((long)s * n);
        var xs = scene.X == null ? null : scene.X + ((long)s * n);
        var uniform = xs == null ? new M4.UniformX(scene.Uniform!, 0) : default;
        var last = 0.0;
        var has = false;

        double At(int i) => xs == null ? uniform.ValueAt(i) : xs[i];
        void One(ref Walker k, int i, int col)
        {
            if (float.IsNaN(ys[i]))
            {
                k.Break();
                has = false;
                return;
            }

            var y = (ys[i] * sy) + oy;
            var x = At(i);
            if (step && has)
            {
                k.Point(x, last, col);
            }

            k.Point(x, y, col);
            last = y;
            has = true;
        }

        var start = xs == null ? (int)uniform.LowerBound(b[0]) : Search(xs, 0, n, b[0]);
        if (start > 0)
        {
            One(ref walker, start - 1, -1);
        }

        for (var c = 0; c < w && start < n; c++)
        {
            var end = xs == null ? (int)uniform.LowerBound(b[c + 1]) : Gallop(xs, start, n, b[c + 1]);
            if (end - start > 8 && Extent(ys + start, end - start, out var min, out var max))
            {
                One(ref walker, start, c);
                walker.Extend((min * sy) + oy);
                walker.Extend((max * sy) + oy);

                // The last row is the piece's end; for step its corner lies inside the extent already.
                last = (ys[end - 1] * sy) + oy;
                walker.Point(At(end - 1), last, c);
            }
            else
            {
                for (var i = start; i < end; i++)
                {
                    One(ref walker, i, c);
                }
            }

            walker.Points += end - start;
            start = end;
        }

        if (start < n)
        {
            One(ref walker, start, w);
        }

        walker.End();
    }

    static int Search(double* x, int lo, int hi, double at)
    {
        while (lo < hi)
        {
            var m = lo + ((hi - lo) >> 1);
            if (x[m] >= at)
            {
                hi = m;
            }
            else
            {
                lo = m + 1;
            }
        }

        return lo;
    }

    static int Gallop(double* x, int lo, int n, double at)
    {
        var step = 1;
        var hi = lo;
        while (hi < n && x[hi] < at)
        {
            lo = hi + 1;
            hi += step;
            step <<= 1;
        }

        return Search(x, lo, Math.Min(hi, n), at);
    }

    // False when a value is NaN.
    static bool Extent(float* p, int n, out float min, out float max)
    {
        var lo = new Vector<float>(float.PositiveInfinity);
        var hi = new Vector<float>(float.NegativeInfinity);
        var ok = Vector<int>.AllBitsSet;
        var i = 0;
        for (; i <= n - Vector<float>.Count; i += Vector<float>.Count)
        {
            var q = Vector.Load(p + i);
            lo = Vector.MinNative(lo, q);
            hi = Vector.MaxNative(hi, q);
            ok &= Vector.Equals(q, q);
        }

        (min, max) = (float.PositiveInfinity, float.NegativeInfinity);
        var fine = ok == Vector<int>.AllBitsSet;
        for (var j = 0; j < Vector<float>.Count; j++)
        {
            min = MathF.Min(min, lo[j]);
            max = MathF.Max(max, hi[j]);
        }

        for (; i < n; i++)
        {
            fine &= !float.IsNaN(p[i]);
            min = MathF.Min(min, p[i]);
            max = MathF.Max(max, p[i]);
        }

        return fine;
    }
}
