// SPIKE (row R3e3, Issues #515 and #834). Not product code.
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace HyperPlot.ElementDensity;

/// <summary>
/// The density of a view made on the workers, in three forms, and what a view drawn from coarse tiles looks like beside it.
/// atomic: one pair of grids, compare-exchange adds (the form of the first spike). own: a set of grids a worker, plain adds,
/// summed at the end. own+col: own, and an element at most two columns wide adds its column's length by 4 deposits.
/// </summary>
public static class ViewRun
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const int Workers = 8;
    const int W = 1920, H = 1080;

    sealed class Grids
    {
        public double[]? D, DV, C, CV, Y, YV;
    }

    static readonly Grids[] Sets = [.. Enumerable.Range(0, Workers).Select(_ => new Grids())];

    static double[] Need(ref double[]? a, long size)
    {
        if (a is null || a.Length < size)
        {
            a = new double[size];
        }
        else
        {
            Array.Clear(a, 0, (int)size);
        }

        return a;
    }

    static void Put(double[] a, long k, double m, bool atomic)
    {
        if (atomic)
        {
            AtomicAdd.Add(a, k, m);
        }
        else
        {
            a[k] += m;
        }
    }

    struct Adder : IAdd
    {
        public double[] A, V;
        public int Gw, Gh;
        public double Value;
        public bool Atomic;

        public void Add(int i, int j, double m)
        {
            if ((uint)i >= (uint)Gw || (uint)j >= (uint)Gh)
            {
                return;
            }

            var k = ((long)j * (Gw + 2)) + i;
            Put(A, k, m, Atomic);
            Put(V, k, m * Value, Atomic);
        }
    }

    /// <summary>W and W·v of the elements in the view [x0, x1] x [y0, y1] on w x h bins (row stride w).</summary>
    public static (double[] S, double[] SV) Grid(ElementIndex idx, double x0, double y0, double x1, double y1, int w, int h, string form)
    {
        var e = idx.Src;
        var atomic = form == "atomic";
        var col = form == "own+col";
        var ranges = new List<(int From, int To)>();
        idx.Count(x0, y0, x1, y1, (x1 - x0) / w, (y1 - y0) / h, false, ranges);
        var parts = new List<(int From, int To)>();
        foreach (var (f, t) in ranges)
        {
            for (var a = f; a < t; a += 65536)
            {
                parts.Add((a, Math.Min(t, a + 65536)));
            }
        }

        var size = (long)(w + 2) * (h + 2);
        var next = -1;
        var rect = e.Kind == Kind.Rect;
        void Alloc(Grids g)
        {
            Need(ref g.D, size);
            Need(ref g.DV, size);
            if (rect)
            {
                Need(ref g.C, size);
                Need(ref g.CV, size);
            }

            if (col)
            {
                Need(ref g.Y, size);
                Need(ref g.YV, size);
            }
        }

        if (atomic)
        {
            Alloc(Sets[0]);
        }

        Parallel.For(0, Workers, Opt.Workers, wk =>
        {
            var g = Sets[atomic ? 0 : wk];
            if (!atomic)
            {
                Alloc(g);
            }

            var add = new Adder { A = g.D!, V = g.DV!, Gw = w, Gh = h, Atomic = atomic };
            Span<int> yi = stackalloc int[4];
            Span<double> yw = stackalloc double[4];
            int part;
            while ((part = Interlocked.Increment(ref next)) < parts.Count)
            {
                var (from, to) = parts[part];
                for (var k = from; k < to; k++)
                {
                    if (!idx.Hits(k, x0, y0, x1, y1))
                    {
                        continue;
                    }

                    var ax = (idx.SX0[k] - x0) / (x1 - x0) * w;
                    var ay = (idx.SY0[k] - y0) / (y1 - y0) * h;
                    var bx = (idx.SX1[k] - x0) / (x1 - x0) * w;
                    var by = (idx.SY1[k] - y0) / (y1 - y0) * h;
                    double v = idx.SV[k];
                    add.Value = v;
                    if (rect)
                    {
                        ax = Math.Clamp(ax, 0, w);
                        bx = Math.Clamp(bx, 0, w);
                        ay = Math.Clamp(ay, 0, h);
                        by = Math.Clamp(by, 0, h);
                        var c0 = (int)ax;
                        var c1 = Math.Max(c0, (int)Math.Ceiling(bx) - 1);
                        var rows = Math.Ceiling(by) - Math.Floor(ay);
                        if (col && c1 - c0 <= 1 && rows > 2)
                        {
                            BuildRun.Weights(ay, by, yi, yw);
                            for (var c = c0; c <= c1; c++)
                            {
                                Deposit(g.Y!, g.YV!, w, c, Math.Min(bx, c + 1) - Math.Max(ax, c), v, yi, yw);
                            }
                        }
                        else if ((Math.Ceiling(bx) - Math.Floor(ax)) * rows > 16)
                        {
                            Corner(ax, ay, bx, by, w, g.C!, g.CV!, v, atomic);
                        }
                        else
                        {
                            Small(ax, ay, bx, by, w, h, ref add);
                        }
                    }
                    else if (Clip(ref ax, ref ay, ref bx, ref by, w, h))
                    {
                        if (col && ax == bx && Math.Abs(by - ay) > 2)
                        {
                            BuildRun.Weights(Math.Clamp(Math.Min(ay, by), 0, h), Math.Clamp(Math.Max(ay, by), 0, h), yi, yw);
                            Deposit(g.Y!, g.YV!, w, Math.Clamp((int)ax, 0, w - 1), 1, v, yi, yw);
                        }
                        else
                        {
                            Raster.Segment(ax, ay, bx, by, Math.Max(w, h) + 1, ref add);
                        }
                    }
                }
            }
        });

        // Sum the workers' grids into the first set, by rows, then the prefix sums.
        var z = Sets[0];
        if (!atomic)
        {
            Parallel.For(0, h + 2, Opt.Workers, j =>
            {
                void Sum(Func<Grids, double[]?> of)
                {
                    var into = of(z);
                    if (into is null)
                    {
                        return;
                    }

                    var dst = into.AsSpan(j * (w + 2), w + 2);
                    for (var s = 1; s < Workers; s++)
                    {
                        var src = of(Sets[s]).AsSpan(j * (w + 2), w + 2);
                        AddInto(dst, src);
                    }
                }

                Sum(static g => g.D);
                Sum(static g => g.DV);
                if (rect)
                {
                    Sum(static g => g.C);
                    Sum(static g => g.CV);
                }

                if (col)
                {
                    Sum(static g => g.Y);
                    Sum(static g => g.YV);
                }
            });
        }

        if (rect)
        {
            BuildRun.PrefixWH(z.C!, w + 2, h + 2);
            BuildRun.PrefixWH(z.CV!, w + 2, h + 2);
        }

        if (col)
        {
            Down(z.Y!, w + 2, h + 2);
            Down(z.YV!, w + 2, h + 2);
        }

        var o = new double[(long)w * h];
        var ov = new double[(long)w * h];
        Parallel.For(0, h, Opt.Workers, j =>
        {
            for (var i = 0; i < w; i++)
            {
                var k = ((long)j * (w + 2)) + i;
                var q = ((long)j * w) + i;
                o[q] = z.D![k] + (rect ? z.C![k] : 0) + (col ? z.Y![k] : 0);
                ov[q] = z.DV![k] + (rect ? z.CV![k] : 0) + (col ? z.YV![k] : 0);
            }
        });
        return (o, ov);
    }

    static void AddInto(Span<double> into, ReadOnlySpan<double> from)
    {
        var i = 0;
        for (; i <= into.Length - System.Numerics.Vector<double>.Count; i += System.Numerics.Vector<double>.Count)
        {
            (new System.Numerics.Vector<double>(into[i..]) + new System.Numerics.Vector<double>(from[i..])).CopyTo(into[i..]);
        }

        for (; i < into.Length; i++)
        {
            into[i] += from[i];
        }
    }

    static void Down(double[] d, int sw, int sh)
    {
        // Columns in blocks of 256, so that a row's part stays in the cache.
        Parallel.For(0, (sw + 255) / 256, Opt.Workers, b =>
        {
            var from = b * 256;
            var len = Math.Min(256, sw - from);
            for (var j = 1; j < sh; j++)
            {
                var up = d.AsSpan(((j - 1) * sw) + from, len);
                var at = d.AsSpan((j * sw) + from, len);
                AddInto(at, up);
            }
        });
    }

    static void Deposit(double[] y, double[] yv, int w, int c, double width, double v, Span<int> yi, Span<double> yw)
    {
        for (var a = 0; a < 4; a++)
        {
            var k = ((long)yi[a] * (w + 2)) + c;
            var m = yw[a] * width;
            y[k] += m;
            yv[k] += m * v;
        }
    }

    static void Corner(double ax, double ay, double bx, double by, int w, double[] d, double[] dv, double v, bool atomic)
    {
        Span<int> xi = stackalloc int[4];
        Span<double> xw = stackalloc double[4];
        Span<int> yi = stackalloc int[4];
        Span<double> yw = stackalloc double[4];
        BuildRun.Weights(ax, bx, xi, xw);
        BuildRun.Weights(ay, by, yi, yw);
        for (var b = 0; b < 4; b++)
        {
            for (var a = 0; a < 4; a++)
            {
                var k = ((long)yi[b] * (w + 2)) + xi[a];
                if (yi[b] < 0 || xi[a] > w + 1)
                {
                    continue;
                }

                var m = xw[a] * yw[b];
                Put(d, k, m, atomic);
                Put(dv, k, m * v, atomic);
            }
        }
    }

    static void Small(double ax, double ay, double bx, double by, int w, int h, ref Adder add)
    {
        var i0 = Math.Min((int)ax, w - 1);
        var i1 = Math.Max(i0, Math.Min((int)Math.Ceiling(bx) - 1, w - 1));
        var j0 = Math.Min((int)ay, h - 1);
        var j1 = Math.Max(j0, Math.Min((int)Math.Ceiling(by) - 1, h - 1));
        for (var j = j0; j <= j1; j++)
        {
            var oy = Math.Min(by, j + 1) - Math.Max(ay, j);
            for (var i = i0; i <= i1; i++)
            {
                var a = (Math.Min(bx, i + 1) - Math.Max(ax, i)) * oy;
                if (a > 0)
                {
                    add.Add(i, j, a);
                }
            }
        }
    }

    // Liang-Barsky against [0, w] x [0, h].
    static bool Clip(ref double ax, ref double ay, ref double bx, ref double by, int w, int h)
    {
        double t0 = 0, t1 = 1, dx = bx - ax, dy = by - ay;
        bool Edge(double p, double q)
        {
            if (p == 0)
            {
                return q >= 0;
            }

            var r = q / p;
            if (p < 0)
            {
                t0 = Math.Max(t0, r);
            }
            else
            {
                t1 = Math.Min(t1, r);
            }

            return t0 <= t1;
        }

        if (!Edge(-dx, ax) || !Edge(dx, w - ax) || !Edge(-dy, ay) || !Edge(dy, h - ay))
        {
            return false;
        }

        (bx, by) = t1 < 1 ? (ax + (t1 * dx), ay + (t1 * dy)) : (bx, by);
        (ax, ay) = t0 > 0 ? (ax + (t0 * dx), ay + (t0 * dy)) : (ax, ay);
        return true;
    }

    static (double X0, double Y0, double X1, double Y1) View(int k)
    {
        var hw = Math.ScaleB(0.5, -k);
        return (0.37 - hw, 0.53 - hw, 0.37 + hw, 0.53 + hw);
    }

    /// <summary>The time of the three forms, alternating, and the largest difference of their sums.</summary>
    public static void Time(StringBuilder o, int n, string[] scenes, int rounds)
    {
        string[] forms = Environment.GetEnvironmentVariable("SPIKE_FORMS") is { Length: > 0 } f ? f.Split(',') : ["atomic", "own", "own+col"];
        o.AppendLine(string.Create(Inv, $"# Density of a view on demand (n = {n:N0}, hyb1-256, 1,920 x 1,080 bins of W and W·v in double, {Workers} workers, {rounds} rounds alternating the forms; ms, min-max)"));
        o.AppendLine();
        o.AppendLine("diff: the largest |W - W of the first form| / the largest W, over the bins.");
        o.AppendLine();
        o.AppendLine($"| scene | zoom | upper | {string.Join(" | ", forms)} | diff |");
        o.AppendLine("| --- | --- | --- | " + string.Concat(forms.Select(_ => "--- | ")) + "--- |");
        foreach (var name in scenes)
        {
            var e = Elements.Make(name, n, 5);
            var idx = CountRun.Make(e, "hyb1-256");
            GC.Collect();
            for (var k = 0; k <= 4; k++)
            {
                var (x0, y0, x1, y1) = View(k);
                var upper = idx.Count(x0, y0, x1, y1, (x1 - x0) / W, (y1 - y0) / H, false).Upper;
                if (upper <= 131_072)
                {
                    break;
                }

                var t = forms.Select(_ => new List<double>()).ToArray();
                double[]? first = null;
                double diff = 0;
                for (var r = 0; r < rounds; r++)
                {
                    for (var i = 0; i < forms.Length; i++)
                    {
                        var at = r % 2 == 0 ? i : forms.Length - 1 - i;
                        var s0 = Stopwatch.GetTimestamp();
                        var (s, _) = Grid(idx, x0, y0, x1, y1, W, H, forms[at]);
                        t[at].Add(Stopwatch.GetElapsedTime(s0).TotalMilliseconds);
                        if (first is null)
                        {
                            first = s;
                        }
                        else if (r == 0)
                        {
                            var max = first.Max();
                            for (var q = 0; q < s.Length; q++)
                            {
                                diff = Math.Max(diff, Math.Abs(s[q] - first[q]) / max);
                            }
                        }
                    }
                }

                var line = string.Create(Inv, $"| {name} | 2^{k} | {upper:N0} | {string.Join(" | ", t.Select(l => string.Create(Inv, $"{l.Min():F0}-{l.Max():F0}")))} | {diff:E1} |");
                o.AppendLine(line);
                Console.WriteLine(line);
            }
        }
    }

    /// <summary>The view from tiles of coarse bins against the view's own density: the color difference and a picture.</summary>
    public static void Coarse(StringBuilder o, int n, string[] scenes, string dir)
    {
        o.AppendLine(string.Create(Inv, $"# A view drawn from coarse bins (n = {n:N0}, 1,920 x 1,080 px, center (0.37, 0.53))"));
        o.AppendLine();
        o.AppendLine("The largest of the 3 channel differences (0-255) on white, mean / p99 / max over the pixels either image touches; color of the");
        o.AppendLine("weighted mean, alpha min(1, W a pixel). bin px: the bin's width x height in pixels. Pictures: 640 x 360 px of the middle, own density first.");
        o.AppendLine("length: the sum of the coarse view's W over the own density's (segments: a length kept in data units, drawn as if square).");
        o.AppendLine();
        o.AppendLine("| scene | zoom | base side | bin px | mean / p99 / max | length |");
        o.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var name in scenes)
        {
            var e = Elements.Make(name, n, 5);
            var idx = CountRun.Make(e, "hyb1-256");
            var bases = new Dictionary<int, (double[] S, double[] SV)>();
            foreach (var side in new[] { 2048, 1024, 512, 256 })
            {
                bases[side] = Grid(idx, 0, 0, 1, 1, side, side, "own+col");
            }

            foreach (var zoom in new[] { 0, 1, 2 })
            {
                var (x0, y0, x1, y1) = View(zoom);
                var own = Grid(idx, x0, y0, x1, y1, W, H, "own+col");
                var exact = new byte[W * H * 3];
                for (var q = 0; q < W * H; q++)
                {
                    Paint(exact, q, own.S[q], own.SV[q]);
                }

                var strips = new List<byte[]> { exact };
                foreach (var (side, b) in bases)
                {
                    var bw = W / ((x1 - x0) * side);
                    var bh = H / ((y1 - y0) * side);
                    var unit = e.Kind == Kind.Rect ? 1.0 : 1 / Math.Sqrt(bw * bh);
                    var img = new byte[W * H * 3];
                    double total = 0;
                    for (var j = 0; j < H; j++)
                    {
                        var y = (int)Math.Floor((y0 + ((j + 0.5) / H * (y1 - y0))) * side);
                        for (var i = 0; i < W; i++)
                        {
                            var x = (int)Math.Floor((x0 + ((i + 0.5) / W * (x1 - x0))) * side);
                            var inside = (uint)x < (uint)side && (uint)y < (uint)side;
                            var s = inside ? b.S[(y * side) + x] * unit : 0;
                            total += s;
                            Paint(img, (j * W) + i, s, inside ? b.SV[(y * side) + x] * unit : 0);
                        }
                    }

                    var d = new List<double>(W * H);
                    for (var q = 0; q < W * H; q++)
                    {
                        var m = 0;
                        var touched = false;
                        for (var c = 0; c < 3; c++)
                        {
                            int p = exact[(q * 3) + c], r = img[(q * 3) + c];
                            m = Math.Max(m, Math.Abs(p - r));
                            touched |= p != 255 || r != 255;
                        }

                        if (touched)
                        {
                            d.Add(m);
                        }
                    }

                    d.Sort();
                    var line = string.Create(Inv, $"| {name} | 2^{zoom} | {side} | {bw:F1} x {bh:F1} | {d.Average():F2} / {d[(int)(0.99 * (d.Count - 1))]:F0} / {d[^1]:F0} | {total / own.S.Sum():F3} |");
                    o.AppendLine(line);
                    Console.WriteLine(line);
                    strips.Add(img);
                }

                Png(Path.Combine(dir, $"coarse-{name}-z{zoom}.png"), strips);
            }
        }
    }

    static void Paint(byte[] img, int q, double s, double sv)
    {
        var a = Math.Min(1, Math.Max(0, s));
        var (r, g, b) = s > 1e-12 ? ColorRun.Viridis(sv / s) : (255.0, 255.0, 255.0);
        img[q * 3] = (byte)Math.Round((r * a) + (255 * (1 - a)));
        img[(q * 3) + 1] = (byte)Math.Round((g * a) + (255 * (1 - a)));
        img[(q * 3) + 2] = (byte)Math.Round((b * a) + (255 * (1 - a)));
    }

    // The middle 640 x 360 px of each image, side by side with a black line between, y up.
    static void Png(string path, List<byte[]> images)
    {
        const int Cw = 640, Ch = 360;
        var width = (Cw + 4) * images.Count;
        var raw = new byte[((width * 3) + 1) * Ch];
        for (var j = 0; j < Ch; j++)
        {
            var src = ((H / 2) + (Ch / 2) - 1 - j) * W;
            var at = (((width * 3) + 1) * j) + 1;
            foreach (var img in images)
            {
                Array.Copy(img, (src + (W / 2) - (Cw / 2)) * 3, raw, at, Cw * 3);
                at += (Cw + 4) * 3;
            }
        }

        using var f = File.Create(path);
        f.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), Ch);
        ihdr[8] = 8;
        ihdr[9] = 2;
        Chunk(f, "IHDR", ihdr);
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, true))
        {
            zs.Write(raw);
        }

        Chunk(f, "IDAT", ms.ToArray());
        Chunk(f, "IEND", []);
    }

    static void Chunk(Stream f, string type, byte[] data)
    {
        Span<byte> n = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(n, data.Length);
        f.Write(n);
        byte[] body = [.. Encoding.ASCII.GetBytes(type), .. data];
        f.Write(body);
        var crc = 0xFFFFFFFFu;
        foreach (var b in body)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(n, ~crc);
        f.Write(n);
    }
}
