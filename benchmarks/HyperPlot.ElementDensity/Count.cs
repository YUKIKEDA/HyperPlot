// SPIKE (row R3e3, Issue #515). Not product code.
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace HyperPlot.ElementDensity;

/// <summary>Hypotheses 2 and 4: the count of the elements in a view, its work, and the gather of the visible elements.</summary>
public static class CountRun
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public record struct View(string Name, double X0, double Y0, double X1, double Y1, int W, int H);

    public static List<View> Script(double cx, double cy)
    {
        var views = new List<View>();
        for (var k = 0; k <= 14; k += 2)
        {
            var h = Math.ScaleB(0.5, -k);
            views.Add(new View($"xy 2^{k}", cx - h, cy - h, cx + h, cy + h, 1920, 1080));
        }

        for (var k = 4; k <= 16; k += 4)
        {
            var h = Math.ScaleB(0.5, -k);
            views.Add(new View($"x 2^{k}", cx - h, 0, cx + h, 1, 1920, 1080));
            views.Add(new View($"y 2^{k}", 0, cy - h, 1, cy + h, 1920, 1080));
        }

        return views;
    }

    public static string[] VariantNames = ["aniso-256", "iso-256", "isobox-256", "anisobox-256", "isobox-64"];

    // Names: aniso-256, iso-256, isobox-256, anisobox-256, and hyb<shift>-<cap> (aniso groups in steps of 2^shift levels,
    // boxes, and the loose rule).
    public static ElementIndex Make(Elements e, string variant)
    {
        var dash = variant.IndexOf('-');
        var kind = variant[..dash];
        var cap = int.Parse(variant[(dash + 1)..], CultureInfo.InvariantCulture);
        if (kind.StartsWith("hyb", StringComparison.Ordinal))
        {
            return new ElementIndex(e, false, cap, true, boxes: true, loose: true, shift: int.Parse(kind[3..], CultureInfo.InvariantCulture));
        }

        return new ElementIndex(e, kind.StartsWith("iso", StringComparison.Ordinal), cap, true, kind.EndsWith("box", StringComparison.Ordinal));
    }

    public static void Run(StringBuilder o, int n, string[] scenes, int rounds)
    {
        o.AppendLine(string.Create(Inv, $"# Count in a view (n = {n:N0}, view 1,920 x 1,080 px, center (0.37, 0.53), {rounds} rounds alternating the variants)"));
        o.AppendLine();
        o.AppendLine("upper: the bound (cells inside the widened view whole; across its edge down to a leaf or a cell <= 1 px on both axes).");
        o.AppendLine("leaf: the same, but a leaf across the edge above the pixel stop tests its elements. exact: a scan of every element.");
        o.AppendLine("nodes: cells visited; tests: elements tested. Time: the median of 15 calls of the round, µs; the range over rounds.");
        o.AppendLine();
        foreach (var name in scenes)
        {
            var e = Elements.Make(name, n, 3);
            var variants = VariantNames.Select(v => (Name: v, Iso: false, Cap: 0)).ToArray();
            var idx = new ElementIndex[variants.Length];
            for (var v = 0; v < variants.Length; v++)
            {
                idx[v] = Make(e, variants[v].Name);
            }

            o.AppendLine(string.Create(Inv, $"## {name}"));
            o.AppendLine();
            o.AppendLine("| groups / cells | " + string.Join(" | ", variants.Select((v, i) => $"{v.Name}: {idx[i].Groups.Length} / {idx[i].NodeCount:N0}")) + " |");
            o.AppendLine();
            o.AppendLine("| view | exact | brute µs | variant | upper | upper/exact | nodes | µs | leaf | leaf/exact | nodes+tests | leaf µs |");
            o.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
            foreach (var view in Script(0.37, 0.53))
            {
                var px = (view.X1 - view.X0) / view.W;
                var py = (view.Y1 - view.Y0) / view.H;
                var sw = Stopwatch.StartNew();
                var exact = Geometry.BruteCount(e, view.X0, view.Y0, view.X1, view.Y1);
                var bruteUs = sw.Elapsed.TotalMicroseconds;
                var times = new List<double>[variants.Length, 2];
                for (var v = 0; v < variants.Length; v++)
                {
                    times[v, 0] = [];
                    times[v, 1] = [];
                }

                var res = new ElementIndex.CountResult[variants.Length, 2];
                for (var round = 0; round < rounds; round++)
                {
                    for (var t = 0; t < variants.Length; t++)
                    {
                        var v = round % 2 == 0 ? t : variants.Length - 1 - t;
                        for (var mode = 0; mode < 2; mode++)
                        {
                            var reps = mode == 1 && n >= 50_000_000 ? 3 : 15;
                            var samples = new double[reps];
                            for (var rep = 0; rep < reps; rep++)
                            {
                                var t0 = Stopwatch.GetTimestamp();
                                res[v, mode] = idx[v].Count(view.X0, view.Y0, view.X1, view.Y1, px, py, mode == 1);
                                samples[rep] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                            }

                            Array.Sort(samples);
                            times[v, mode].Add(samples[reps / 2]);
                        }
                    }
                }

                Console.WriteLine($"count {name} {view.Name} {DateTime.Now:HH:mm:ss}");
                for (var v = 0; v < variants.Length; v++)
                {
                    var u = res[v, 0];
                    var l = res[v, 1];
                    o.AppendLine(string.Create(Inv,
                        $"| {(v == 0 ? view.Name : "")} | {(v == 0 ? exact.ToString("N0", Inv) : "")} | {(v == 0 ? bruteUs.ToString("F0", Inv) : "")} | {variants[v].Name} | {u.Upper:N0} | {Ratio(u.Upper, exact)} | {u.Nodes:N0} | {Range(times[v, 0])} | {l.Upper:N0} | {Ratio(l.Upper, exact)} | {l.Nodes + l.Tests:N0} | {Range(times[v, 1])} |"));
                }
            }

            o.AppendLine();
            for (var v = 0; v < idx.Length; v++)
            {
                Perimeter(o, idx[v], e, variants[v].Name);
                Gather(o, idx[v], e, variants[v].Name);
                if (v == 0)
                {
                    ViewDensity(o, idx[v], e, variants[v].Name);
                }
            }

            idx = [];
            GC.Collect();
        }
    }

    // An on-demand density of the view on the workers: walk the index for the view, and add the measure of every element in
    // the view, clipped to the view, into 1,920 x 1,080 bins of W and W·v (double, compare-exchange adds).
    static void ViewDensity(StringBuilder o, ElementIndex idx, Elements e, string vname)
    {
        o.AppendLine($"View density on demand ({vname}, 8 workers; zoom on both axes at (0.37, 0.53); 1,920 x 1,080 bins of W and W·v; median of 3):");
        o.AppendLine();
        o.AppendLine("| zoom | upper | ms |");
        o.AppendLine("| --- | --- | --- |");
        const int W = 1920, H = 1080;
        var w = new double[W * H];
        var wv = new double[W * H];
        var dep = new double[(W + 2) * (H + 2)];
        var depv = new double[(W + 2) * (H + 2)];
        for (var k = 0; k <= 8; k++)
        {
            var hw = Math.ScaleB(0.5, -k);
            var (x0, y0, x1, y1) = (0.37 - hw, 0.53 - hw, 0.37 + hw, 0.53 + hw);
            var times = new double[3];
            long upper = 0;
            for (var rep = 0; rep < 3; rep++)
            {
                Array.Clear(w);
                Array.Clear(wv);
                Array.Clear(dep);
                Array.Clear(depv);
                var t0 = Stopwatch.GetTimestamp();
                var ranges = new List<(int From, int To)>();
                upper = idx.Count(x0, y0, x1, y1, (x1 - x0) / W, (y1 - y0) / H, false, ranges).Upper;
                var arr = ranges.ToArray();
                Parallel.For(0, arr.Length, Opt.Workers, r =>
                {
                    var add = new ViewAdd { W = w, WV = wv, Stride = W, H = H };
                    for (var kk = arr[r].From; kk < arr[r].To; kk++)
                    {
                        if (!idx.Hits(kk, x0, y0, x1, y1))
                        {
                            continue;
                        }

                        add.Value = idx.SV[kk];
                        // Map to bin units of the view; the grid is W x H, so scale each axis on its own.
                        var ax = (idx.SX0[kk] - x0) / (x1 - x0) * W;
                        var ay = (idx.SY0[kk] - y0) / (y1 - y0) * H;
                        var bx = (idx.SX1[kk] - x0) / (x1 - x0) * W;
                        var by = (idx.SY1[kk] - y0) / (y1 - y0) * H;
                        if (e.Kind == Kind.Rect && (Math.Ceiling(bx) - Math.Floor(ax)) * (Math.Ceiling(by) - Math.Floor(ay)) > 16)
                        {
                            BuildRun.CornersWH(ax, ay, bx, by, W, H, dep, depv, idx.SV[kk]);
                        }
                        else if (e.Kind == Kind.Rect)
                        {
                            RectWH(ax, ay, bx, by, W, H, ref add);
                        }
                        else
                        {
                            Raster.Segment(Math.Clamp(ax, 0, W - 1e-9), Math.Clamp(ay, 0, H - 1e-9), Math.Clamp(bx, 0, W - 1e-9), Math.Clamp(by, 0, H - 1e-9), Math.Max(W, H), ref add);
                        }
                    }
                });
                BuildRun.PrefixWH(dep, W + 2, H + 2);
                BuildRun.PrefixWH(depv, W + 2, H + 2);
                Parallel.For(0, H, Opt.Workers, j =>
                {
                    for (var i = 0; i < W; i++)
                    {
                        w[(j * W) + i] += dep[(j * (W + 2)) + i];
                        wv[(j * W) + i] += depv[(j * (W + 2)) + i];
                    }
                });
                times[rep] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            }

            Array.Sort(times);
            o.AppendLine(string.Create(Inv, $"| 2^{k} | {upper:N0} | {times[1]:F1} |"));
            Console.WriteLine($"viewdensity {e.Name} 2^{k} {times[1]:F1} ms {DateTime.Now:HH:mm:ss}");
            if (upper <= 131_072)
            {
                break;
            }
        }

        o.AppendLine();
    }

    static void RectWH(double ax, double ay, double bx, double by, int w, int h, ref ViewAdd add)
    {
        ax = Math.Clamp(ax, 0, w);
        bx = Math.Clamp(bx, 0, w);
        ay = Math.Clamp(ay, 0, h);
        by = Math.Clamp(by, 0, h);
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

    struct ViewAdd : IAdd
    {
        public double[] W;
        public double[] WV;
        public int Stride;
        public int H;
        public double Value;

        public void Add(int i, int j, double m)
        {
            if ((uint)i >= (uint)Stride || (uint)j >= (uint)H)
            {
                return;
            }

            var k = (j * Stride) + i;
            AtomicAdd.Add(W, k, m);
            AtomicAdd.Add(WV, k, m * Value);
        }
    }

    static string Ratio(long a, long b) => b == 0 ? (a == 0 ? "1" : "inf") : ((double)a / b).ToString("F3", Inv);

    static string Range(List<double> l) => l.Count == 0 ? "-" : string.Create(Inv, $"{l.Min():F1}-{l.Max():F1}");

    // The work against the view's size in pixels at a fixed zoom (2^4 on both axes): the cells visited grow with the perimeter.
    static void Perimeter(StringBuilder o, ElementIndex idx, Elements e, string vname)
    {
        o.AppendLine($"Perimeter ({vname}, view 2^-4 of the range on both axes at (0.37, 0.53), the pixel size varied):");
        o.AppendLine();
        o.AppendLine("| px | perimeter px | upper | nodes | nodes / perimeter | µs (median of 15) |");
        o.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var (w, h) in new[] { (480, 270), (960, 540), (1920, 1080), (3840, 2160), (7680, 4320) })
        {
            var hw = Math.ScaleB(0.5, -4);
            var (x0, y0, x1, y1) = (0.37 - hw, 0.53 - hw, 0.37 + hw, 0.53 + hw);
            var s = new double[15];
            ElementIndex.CountResult r = default;
            for (var rep = 0; rep < 15; rep++)
            {
                var t0 = Stopwatch.GetTimestamp();
                r = idx.Count(x0, y0, x1, y1, (x1 - x0) / w, (y1 - y0) / h, false);
                s[rep] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
            }

            Array.Sort(s);
            var per = 2 * (w + h);
            o.AppendLine(string.Create(Inv, $"| {w} x {h} | {per:N0} | {r.Upper:N0} | {r.Nodes:N0} | {(double)r.Nodes / per:F2} | {s[7]:F1} |"));
        }

        o.AppendLine();
    }

    // Hypothesis 4: the frame's work to find and copy the visible elements when about 131,072 are in view.
    static void Gather(StringBuilder o, ElementIndex idx, Elements e, string vname)
    {
        o.AppendLine($"Gather ({vname}, both axes zoomed at (0.37, 0.53) until the upper bound is at most 131,072; count + walk + exact test + copy of 36 B per visible element):");
        o.AppendLine();
        o.AppendLine("| view half width | upper | tested | visible | count µs | gather µs warm (median of 15) | gather µs cold (64 MB walked first, median of 15) |");
        o.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
        var hw = 0.5;
        ElementIndex.CountResult r;
        while (true)
        {
            r = idx.Count(0.37 - hw, 0.53 - hw, 0.37 + hw, 0.53 + hw, 2 * hw / 1920, 2 * hw / 1080, false);
            if (r.Upper <= 131_072 || hw < 1e-9)
            {
                break;
            }

            hw *= 0.9;
        }

        var (x0, y0, x1, y1) = (0.37 - hw, 0.53 - hw, 0.37 + hw, 0.53 + hw);
        var outBuf = new float[(int)r.Upper * 9];
        var ranges = new List<(int From, int To)>(1 << 16);
        var cs = new double[15];
        var gs = new double[30];
        long tested = 0, visible = 0;
        var flush = new byte[64 << 20];
        for (var rep = 0; rep < 30; rep++)
        {
            if (rep >= 15)
            {
                // Cold: push the caches out first (walk 64 MB), as the first call of a frame finds them.
                for (var f = 0; f < flush.Length; f += 64)
                {
                    flush[f]++;
                }
            }

            ranges.Clear();
            var t0 = Stopwatch.GetTimestamp();
            idx.Count(x0, y0, x1, y1, (x1 - x0) / 1920, (y1 - y0) / 1080, false, ranges);
            if (rep < 15)
            {
                cs[rep] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
            }
            tested = 0;
            visible = 0;
            var at = 0;
            foreach (var (from, to) in ranges)
            {
                for (var k = from; k < to; k++)
                {
                    tested++;
                    if (idx.Hits(k, x0, y0, x1, y1))
                    {
                        // A record: 4 corners mapped to pixels, the value, and 4 more floats of the 36 B record.
                        outBuf[at++] = (float)((idx.SX0[k] - x0) / (x1 - x0) * 1920);
                        outBuf[at++] = (float)((idx.SY0[k] - y0) / (y1 - y0) * 1080);
                        outBuf[at++] = (float)((idx.SX1[k] - x0) / (x1 - x0) * 1920);
                        outBuf[at++] = (float)((idx.SY1[k] - y0) / (y1 - y0) * 1080);
                        outBuf[at++] = idx.SV[k];
                        outBuf[at++] = 0;
                        outBuf[at++] = 0;
                        outBuf[at++] = 0;
                        outBuf[at++] = idx.Order[k];
                        visible++;
                    }
                }
            }

            gs[rep] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
        }

        Array.Sort(cs);
        var warm = gs[..15];
        var cold = gs[15..];
        Array.Sort(warm);
        Array.Sort(cold);
        o.AppendLine(string.Create(Inv, $"| {hw:E3} | {r.Upper:N0} | {tested:N0} | {visible:N0} | {cs[7]:F0} | {warm[7]:F0} | {cold[7]:F0} |"));
        o.AppendLine();
    }
}
