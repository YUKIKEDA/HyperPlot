// SPIKE (row R3e3, Issue #515). Not product code.
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace HyperPlot.ElementDensity;

/// <summary>Hypothesis 6: the build time (P-2) and the memory of the structure and the tiles (P-8, 10 %).</summary>
public static class BuildRun
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public const int TileBins = 256 * 256;

    /// <summary>A level whose planned tiles pass this count is not planned further (it is far past any budget).</summary>
    public const int PlanCap = 1 << 16;

    /// <summary>
    /// The cells that get a tile, level by level: more than split elements touching the cell (by the upper bound, counted
    /// with a stop at 1/64 of the cell), level at most 24, and the parent has a tile. A level past PlanCap tiles ends the
    /// plan there (the count of that level is then a lower bound, marked by Truncated).
    /// </summary>
    public static List<int>[] Plan(ElementIndex idx, long split, out bool truncated, int maxLevel = 24)
    {
        var perLevel = new List<int>[maxLevel + 1];
        for (var l = 0; l <= maxLevel; l++)
        {
            perLevel[l] = [];
        }

        truncated = false;
        var cur = new List<(int X, int Y)> { (0, 0) };
        for (var l = 0; l <= maxLevel && cur.Count > 0; l++)
        {
            var s = Math.ScaleB(1.0, -l);
            var next = new List<(int X, int Y)>();
            foreach (var (x, y) in cur)
            {
                var c = idx.Count(x * s, y * s, (x + 1) * s, (y + 1) * s, s / 64, s / 64, false).Upper;
                if (c <= split)
                {
                    continue;
                }

                perLevel[l].Add(1);
                if (perLevel[l].Count > PlanCap)
                {
                    truncated = true;
                    return perLevel;
                }

                for (var q = 0; q < 4; q++)
                {
                    next.Add(((2 * x) + (q & 1), (2 * y) + (q >> 1)));
                }
            }

            cur = next;
        }

        return perLevel;
    }

    public static void Run(StringBuilder o, int n, string[] scenes, int rounds)
    {
        o.AppendLine(string.Create(Inv, $"# Build (n = {n:N0}, 8 workers, {rounds} rounds, scene order reversed in odd rounds, index {Environment.GetEnvironmentVariable("SPIKE_BUILD") ?? "isobox-256"})"));
        o.AppendLine();
        o.AppendLine("Times in ms. keys: levels and Morton codes; sort: sample sort of (key, row); copy: the sorted copy (4 doubles and a float a row);");
        o.AppendLine("tree: the cell table. tiles: the dense pyramid of W and W·v (float32) to the planned depth: deposit, prefix sums, 2 x 2 sums.");
        o.AppendLine("GB/s: the float32 source columns (rects and segments 16 B, bars 8 B, +4 B color) over keys+sort+copy+tree.");
        o.AppendLine();
        var rows = new Dictionary<string, List<string>>();
        for (var round = 0; round < rounds; round++)
        {
            var order = round % 2 == 0 ? scenes : scenes.Reverse().ToArray();
            foreach (var name in order)
            {
                var e = Elements.Make(name, n, 5);
                GC.Collect();
                var idx = CountRun.Make(e, Environment.GetEnvironmentVariable("SPIKE_BUILD") is { Length: > 0 } bv ? bv : "isobox-256");
                var structMs = idx.KeyMs + idx.SortMs + idx.CopyMs + idx.TreeMs;
                var gbps = e.DataBytes(true) / (structMs / 1000) / 1e9;
                var sw = Stopwatch.StartNew();
                var plan = Plan(idx, 1 << 17, out var truncated17);
                var planMs = sw.Elapsed.TotalMilliseconds;
                var depth = 0;
                for (var l = 0; l < plan.Length; l++)
                {
                    if (plan[l].Count > 0)
                    {
                        depth = l;
                    }
                }

                // The depth the budget allows (10 % of float32 source with color, minus the table), 8 B a bin (W and W·v).
                var budget = (0.10 * e.DataBytes(true)) - idx.TableBytes;
                double used = 0;
                var kept = -1;
                for (var l = 0; l < plan.Length && plan[l].Count > 0; l++)
                {
                    var bytes = plan[l].Count * ((TileBins * 8.0) + 32 + 2048);
                    if (used + bytes > budget)
                    {
                        break;
                    }

                    used += bytes;
                    kept = l;
                }

                var buildDepth = Math.Max(0, Math.Min(kept, 5));
                sw.Restart();
                var g = Dense(idx, 1 << (buildDepth + 8));
                var tilesMs = sw.Elapsed.TotalMilliseconds;
                if (!rows.TryGetValue(name, out var list))
                {
                    rows[name] = list = [];
                }

                list.Add(string.Create(Inv,
                    $"| {name} | {round} | {idx.KeyMs:F0} | {idx.SortMs:F0} | {idx.CopyMs:F0} | {idx.TreeMs:F0} | {structMs:F0} | {gbps:F2} | {planMs:F0} | {depth} | {kept} | {1 << (buildDepth + 8)} | {tilesMs:F0} | {g:E4} |"));
                if (round == 0)
                {
                    Memory(o, name, e, idx, plan, truncated17);
                    Zoom(name, idx, plan, kept);
                }
            }
        }

        o.AppendLine("| scene | round | keys | sort | copy | tree | structure | GB/s | plan | plan depth | kept depth (10 %) | dense base side | tiles | total W |");
        o.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var (_, list) in rows)
        {
            foreach (var r in list)
            {
                o.AppendLine(r);
            }
        }

        o.AppendLine();
    }

    static readonly StringBuilder MemoryText = new();
    static readonly StringBuilder ZoomText = new();

    public static string MemoryReport => MemoryText.ToString() + Environment.NewLine + ZoomText.ToString();

    // Along a zoom at (0.37, 0.53) on both axes (1,920 x 1,080 px): elements or density by the bound against 131,072, and for a
    // density frame the level whose bins are about a pixel against the deepest level the budget keeps: bins drawn that many
    // pixels wide (the ancestor's bins, as the point density draws a cell with no tile, design §5.5.2).
    static void Zoom(string name, ElementIndex idx, List<int>[] plan, int kept)
    {
        var z = ZoomText;
        if (z.Length == 0)
        {
            z.AppendLine("# Zoom: elements or density, and the size of a drawn bin (S = 2^17, f32 W+Wv, depth kept at 10 %)");
            z.AppendLine();
            z.AppendLine("| scene | n | zoom | upper | path | level for 1 px bins | planned depth | kept depth | bin px |");
            z.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        }

        var planned = Array.FindLastIndex(plan.Select(l => l.Count).ToArray(), c => c > 0);
        for (var k = 0; k <= 16; k++)
        {
            var hw = Math.ScaleB(0.5, -k);
            var (x0, y0, x1, y1) = (0.37 - hw, 0.53 - hw, 0.37 + hw, 0.53 + hw);
            var px = (x1 - x0) / 1920;
            var up = idx.Count(x0, y0, x1, y1, px, (y1 - y0) / 1080, false).Upper;
            var density = up > 131_072;
            // Bins of level L are 2^-(L+8) wide; the level whose bins are at most a pixel.
            var need = (int)Math.Ceiling(-Math.Log2(px) - 8);
            var binPx = density ? Math.ScaleB(1.0, -(Math.Max(0, kept) + 8)) / px : 0;
            z.AppendLine(string.Create(Inv, $"| {name} | {idx.Src.N:N0} | 2^{k} | {up:N0} | {(density ? "density" : "elements")} | {need} | {planned} | {kept} | {(density ? binPx.ToString("F1", Inv) : "-")} |"));
            if (!density)
            {
                break;
            }
        }
    }

    static void Memory(StringBuilder o, string name, Elements e, ElementIndex idx, List<int>[] plan, bool truncated17)
    {
        var m = MemoryText;
        if (m.Length == 0)
        {
            m.AppendLine("# Memory against P-8 (10 % of the source; float32 columns: rects and segments 16 B, bars 8 B, color +4 B)");
            m.AppendLine();
            m.AppendLine("Tiles where more than S elements touch the cell (level <= 24), 256 x 256 bins + 32 B + 2,048 B each. table: the cell table (24 B a cell).");
            m.AppendLine("copy: the sorted copy as float32 (4 coordinates, the color value, the 4 B row) = 24 B an element, outside the 10 % like the point copy.");
            m.AppendLine();
            m.AppendLine("| scene | n | source MB | table MB (% src) | S | tiles per level 0.. | tiles | f32 W MB | f32 W+Wv MB (% src) | half W+Wv MB (% src) | levels kept at 10 % (f32 W+Wv) |");
            m.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        }

        var src = e.DataBytes(true);
        foreach (var split in new long[] { 1 << 12, 1 << 15, 1 << 17, 1 << 18, 1 << 20 })
        {
            var truncated = truncated17;
            var p = split == 1 << 17 ? plan : Plan(idx, split, out truncated);
            var counts = p.Select(l => l.Count).ToArray();
            var last = Array.FindLastIndex(counts, c => c > 0);
            var tiles = counts.Sum();
            double each(double b) => (TileBins * b) + 32 + 2048;
            var budget = (0.10 * src) - idx.TableBytes;
            double used = 0;
            var kept = -1;
            for (var l = 0; l <= last; l++)
            {
                if (used + (counts[l] * each(8)) > budget)
                {
                    break;
                }

                used += counts[l] * each(8);
                kept = l;
            }

            m.AppendLine(string.Create(Inv,
                $"| {name} | {e.N:N0} | {src / 1e6:F0} | {idx.TableBytes / 1e6:F1} ({100.0 * idx.TableBytes / src:F2} %) | 2^{Math.Log2(split):F0} | {string.Join(" ", counts.Take(last + 1))}{(truncated ? " (cut)" : "")} | {(truncated ? ">= " : "")}{tiles:N0} | {tiles * each(4) / 1e6:F0} | {tiles * each(8) / 1e6:F0} ({100 * tiles * each(8) / src:F1} %) | {tiles * each(4) / 1e6:F0} ({100 * tiles * each(4) / src:F1} %) | 0-{kept} |"));
        }
    }

    /// <summary>
    /// The dense base of W and W·v at side g from the sorted copy, on 8 workers: small elements add exactly into their bins,
    /// rects over more than 16 bins deposit the 16 corner weights of their area (an O(1) form) into a second grid whose 2-D
    /// prefix sums are added after; then the float32 pyramid by 2 x 2 sums. Returns the total W.
    /// </summary>
    public static double Dense(ElementIndex idx, int g)
    {
        var e = idx.Src;
        var n = e.N;
        var w = new double[(long)g * g];
        var wv = new double[(long)g * g];
        var dep = new double[(long)(g + 2) * (g + 2)];
        var depv = new double[(long)(g + 2) * (g + 2)];
        Parallel.For(0, 256, Opt.Workers, p =>
        {
            var from = (int)((long)n * p / 256);
            var to = (int)((long)n * (p + 1) / 256);
            var add = new AtomicAdd { W = w, WV = wv, G = g };
            for (var k = from; k < to; k++)
            {
                add.Value = idx.SV[k];
                double x0 = idx.SX0[k] * g, y0 = idx.SY0[k] * g, x1 = idx.SX1[k] * g, y1 = idx.SY1[k] * g;
                if (e.Kind == Kind.Rect && (Math.Ceiling(x1) - Math.Floor(x0)) * (Math.Ceiling(y1) - Math.Floor(y0)) > 16)
                {
                    Corners(x0, y0, x1, y1, g, dep, depv, idx.SV[k]);
                }
                else if (e.Kind == Kind.Rect)
                {
                    Raster.Rect(x0, y0, x1, y1, g, ref add);
                }
                else
                {
                    Raster.Segment(x0, y0, x1, y1, g, ref add);
                }
            }
        });
        Prefix(dep, g + 2);
        Prefix(depv, g + 2);
        var fw = new float[(long)g * g];
        var fv = new float[(long)g * g];
        Parallel.For(0, g, Opt.Workers, j =>
        {
            for (var i = 0; i < g; i++)
            {
                var k = ((long)j * g) + i;
                var d = ((long)j * (g + 2)) + i;
                fw[k] = (float)(w[k] + dep[d]);
                fv[k] = (float)(wv[k] + depv[d]);
            }
        });
        var pw = Pyramid.Build(fw, g);
        Pyramid.Build(fv, g);
        return pw[^1][0];
    }

    static void Corners(double ax, double ay, double bx, double by, int g, double[] dep, double[] depv, double v)
    {
        Span<int> xi = stackalloc int[4];
        Span<double> xw = stackalloc double[4];
        Span<int> yi = stackalloc int[4];
        Span<double> yw = stackalloc double[4];
        Weights(Math.Clamp(ax, 0, g), Math.Clamp(bx, 0, g), xi, xw);
        Weights(Math.Clamp(ay, 0, g), Math.Clamp(by, 0, g), yi, yw);
        for (var b = 0; b < 4; b++)
        {
            for (var a = 0; a < 4; a++)
            {
                var m = xw[a] * yw[b];
                var k = ((long)yi[b] * (g + 2)) + xi[a];
                AtomicAdd.Add(dep, k, m);
                AtomicAdd.Add(depv, k, m * v);
            }
        }
    }

    // The 1-D deposits whose prefix sum is the overlap of [a, b] with each bin: +(1 - fa) at ⌊a⌋, +fa at ⌊a⌋ + 1, the same negated for b.
    public static void Weights(double a, double b, Span<int> i, Span<double> w)
    {
        var fa = Math.Floor(a);
        var fb = Math.Floor(b);
        i[0] = (int)fa;
        w[0] = 1 - (a - fa);
        i[1] = (int)fa + 1;
        w[1] = a - fa;
        i[2] = (int)fb;
        w[2] = -(1 - (b - fb));
        i[3] = (int)fb + 1;
        w[3] = -(b - fb);
    }

    /// <summary>The corner deposits of a rect's area into a (w + 2) x (h + 2) grid (see <see cref="Weights"/>).</summary>
    public static void CornersWH(double ax, double ay, double bx, double by, int w, int h, double[] dep, double[] depv, double v)
    {
        Span<int> xi = stackalloc int[4];
        Span<double> xw = stackalloc double[4];
        Span<int> yi = stackalloc int[4];
        Span<double> yw = stackalloc double[4];
        Weights(Math.Clamp(ax, 0, w), Math.Clamp(bx, 0, w), xi, xw);
        Weights(Math.Clamp(ay, 0, h), Math.Clamp(by, 0, h), yi, yw);
        for (var b = 0; b < 4; b++)
        {
            for (var a = 0; a < 4; a++)
            {
                var m = xw[a] * yw[b];
                var k = ((long)yi[b] * (w + 2)) + xi[a];
                AtomicAdd.Add(dep, k, m);
                AtomicAdd.Add(depv, k, m * v);
            }
        }
    }

    public static void PrefixWH(double[] d, int sw, int sh)
    {
        Parallel.For(0, sh, Opt.Workers, j =>
        {
            var row = (long)j * sw;
            for (var i = 1; i < sw; i++)
            {
                d[row + i] += d[row + i - 1];
            }
        });
        Parallel.For(0, sw, Opt.Workers, i =>
        {
            for (var j = 1; j < sh; j++)
            {
                d[((long)j * sw) + i] += d[((long)(j - 1) * sw) + i];
            }
        });
    }

    static void Prefix(double[] d, int s)
    {
        Parallel.For(0, s, Opt.Workers, j =>
        {
            var row = (long)j * s;
            for (var i = 1; i < s; i++)
            {
                d[row + i] += d[row + i - 1];
            }
        });
        Parallel.For(0, s, Opt.Workers, i =>
        {
            for (var j = 1; j < s; j++)
            {
                d[((long)j * s) + i] += d[((long)(j - 1) * s) + i];
            }
        });
    }
}

public struct AtomicAdd : IAdd
{
    public double[] W;
    public double[] WV;
    public int G;
    public double Value;

    public void Add(int i, int j, double m)
    {
        var k = ((long)j * G) + i;
        Add(W, k, m);
        Add(WV, k, m * Value);
    }

    public static void Add(double[] a, long k, double m)
    {
        ref var cell = ref a[k];
        var seen = Volatile.Read(ref cell);
        while (true)
        {
            var was = Interlocked.CompareExchange(ref cell, seen + m, seen);
            if (was == seen)
            {
                return;
            }

            seen = was;
        }
    }
}
