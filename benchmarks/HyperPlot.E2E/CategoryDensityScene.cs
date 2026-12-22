using System.Diagnostics;
using System.Globalization;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scene of the composited densities of a layer split by a category (design §9 "散布の色のカテゴリと点ごとの色", row R3d1,
/// requirement P-3): seeded points in memory, at 1,920 × 1,080 and 3,840 × 2,160 on the hardware, a frame every 16.7 ms or
/// more. "time" draws rounds of the whole view moving by a hundredth of the range, a zoom into a hundredth of it and out,
/// and a view past the data, whose GPU time is the frame's without the density. "opacity" prints how opaque the picture is.
/// </summary>
internal static class CategoryDensityScene
{
    private const double Side = 1000;
    private const int Warmup = 120;
    private const int Whole = 100;
    private const int Zoom = 240;
    private const int Outside = 20;
    private const int Round = Whole + Zoom + Outside;

    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(5);
    private static readonly string[] Ways = ["gpu", "sum", "max", "r3b1"];

    /// <summary>Runs the scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">The count, the categories, "uniform" (every category over the whole square, of one size) or "uneven" (a cluster a category, the k-th of a share of 1 / (k + 1)), and "time" or "opacity".</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 4 || args[2] is not ("uniform" or "uneven") || args[3] is not ("time" or "opacity"))
        {
            Console.Error.WriteLine("category-density <count> <categories> <uniform|uneven> <time|opacity>");
            return 2;
        }

        var count = (int)double.Parse(args[0], CultureInfo.InvariantCulture);
        var categories = int.Parse(args[1], CultureInfo.InvariantCulture);
        var (x, y, kinds) = Make(count, categories, args[2] == "uneven");
        using var xs = Column.Wrap(x);
        using var ys = Column.Wrap(y);
        var table = DataTable.Create().Add("x", xs).Add("y", ys).Add("c", Column.Categorical(kinds)).Build();
        kinds = null;
        using var backend = D3D11Backend.Create();
        TickTimer.Begin();
        try
        {
            _ = DensityScene.Warm(backend);
            foreach (var (width, height) in new[] { (1920, 1080), (3840, 2160) })
            {
                using var engine = new PlotEngine(backend, width, height);
                Print($"--- points={count} categories={categories} data={args[2]} target={width}x{height}");
                if (args[3] == "opacity")
                {
                    Opacity(engine, table, width, height);
                    break;
                }

                if (!Show(engine, Plot(table, DensityNorm.Log, white: false)))
                {
                    return 1;
                }

                Tiles(engine, count);
                Time(engine, backend, categories);
            }

            using var process = Process.GetCurrentProcess();
            Print($"memory: private {process.PrivateMemorySize64} bytes");
            return 0;
        }
        finally
        {
            _ = TickTimer.Report();
            TickTimer.End();
        }
    }

    private static void Print(FormattableString text) => Console.WriteLine(text.ToString(CultureInfo.InvariantCulture));

    private static (float[] X, float[] Y, string?[] Kinds) Make(int count, int categories, bool uneven)
    {
        var random = new Random(517);
        var (x, y, kinds) = (new float[count], new float[count], new string?[count]);
        var names = Enumerable.Range(0, categories).Select(k => $"k{k}").ToArray();
        var shares = new double[categories];
        var total = 0.0;
        for (var k = 0; k < categories; k++)
        {
            total += 1.0 / (k + 1);
            shares[k] = total;
        }

        for (var i = 0; i < count; i++)
        {
            var k = i % categories;
            if (uneven)
            {
                k = Array.BinarySearch(shares, random.NextDouble() * total);
                k = Math.Min(k < 0 ? ~k : k, categories - 1);
            }

            kinds[i] = names[k];
            (x[i], y[i]) = ((float)(Side * random.NextDouble()), (float)(Side * random.NextDouble()));
            if (uneven)
            {
                // A cluster a category, their centers along a spiral about the middle.
                var (turn, reach) = (k * 2.4, 0.32 * Side * Math.Sqrt((k + 0.5) / categories));
                var radius = 0.07 * Side * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble()));
                var angle = 2 * Math.PI * random.NextDouble();
                x[i] = (float)Math.Clamp((Side / 2) + (reach * Math.Cos(turn)) + (radius * Math.Cos(angle)), 0, Side);
                y[i] = (float)Math.Clamp((Side / 2) + (reach * Math.Sin(turn)) + (radius * Math.Sin(angle)), 0, Side);
            }
        }

        return (x, y, kinds);
    }

    private static PlotSpec Plot(DataTable table, DensityNorm norm, bool white)
    {
        var spec = HyperPlot
            .Plot.Create(table)
            .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Density).Density(norm).ColorBy(table.Cat("c")))
            .ScaleX(Scale.Linear().WithDomain(0, Side))
            .ScaleY(Scale.Linear().WithDomain(0, Side))
            .Build();
        var black = new Color(0, 0, 0, 255);
        return !white
            ? spec
            : spec with
            {
                Theme = Theme.Light with { Background = black, PanelBackground = black, ShowAxes = false, ShowGrid = false },
                ScaleColor = Scale.Ordinal(new Palette(new Color(255, 255, 255, 255))),
            };
    }

    /// <summary>Draws a frame a period until one is not provisional, or until the missing tiles no longer change for 2 s.</summary>
    private static bool Show(PlotEngine engine, PlotSpec spec)
    {
        engine.SetPlot(spec);
        var clock = Stopwatch.StartNew();
        var frames = 0;
        var (images, since) = (-1, TimeSpan.Zero);
        while (true)
        {
            var start = Stopwatch.GetTimestamp();
            engine.RenderFrame();
            frames++;
            var ready = true;
            foreach (var part in ((SplitPlan)engine.Plan!.Layers[0]).Parts)
            {
                ready &= part is IndexedPointPlan { SpatialIndex: { IsComplete: true } };
            }

            if (engine.Plan!.List.Images.Length != images || !ready)
            {
                (images, since) = (engine.Plan!.List.Images.Length, clock.Elapsed);
            }

            if (!engine.IsProvisional || clock.Elapsed - since > TimeSpan.FromSeconds(2))
            {
                Print($"shown after {clock.Elapsed.TotalSeconds:F2} s, {frames} frames, provisional={engine.IsProvisional}, records={images}");
                return true;
            }

            if (clock.Elapsed > Deadline)
            {
                Console.Error.WriteLine("not shown in time");
                return false;
            }

            Pace(start);
        }
    }

    private static void Pace(long start)
    {
        var left = Period - Stopwatch.GetElapsedTime(start);
        if (left > TimeSpan.Zero)
        {
            TickTimer.Sleep(left);
        }

        TickTimer.Record(start);
    }

    /// <summary>Prints the bytes of the parts' density tiles over those of the data (requirement P-8).</summary>
    private static void Tiles(PlotEngine engine, int count)
    {
        var bytes = 0L;
        foreach (var part in ((SplitPlan)engine.Plan!.Layers[0]).Parts.Cast<IndexedPointPlan>())
        {
            var snapshot = part.SpatialIndex!.Acquire();
            bytes += snapshot.Tiles?.ByteCount ?? 0;
            snapshot.Release();
        }

        Print($"density tiles: {bytes} bytes, {100.0 * bytes / (count * 8L):F2} % of x and y");
    }

    private static PanelView2D View(double centerX, double centerY, double span) =>
        new(ViewRange.FromValues(centerX - (span / 2), centerX + (span / 2)), ViewRange.FromValues(centerY - (span / 2), centerY + (span / 2)));

    private static void Time(PlotEngine engine, D3D11Backend backend, int categories)
    {
        var views = new PanelView2D[Round];
        for (var f = 0; f < Round; f++)
        {
            if (f < Whole)
            {
                var turn = 2 * Math.PI * f / Whole;
                views[f] = View((Side / 2) + (0.01 * Side * Math.Sin(turn)), (Side / 2) + (0.01 * Side * Math.Cos(turn)), 1.02 * Side);
            }
            else if (f < Whole + Zoom)
            {
                var depth = Math.Sin(Math.PI * (f - Whole) / Zoom);
                views[f] = View((Side / 2) + (0.1 * Side * depth), (Side / 2) - (0.05 * Side * depth), Side * Math.Pow(10, -2 * depth));
            }
            else
            {
                views[f] = View(5 * Side, 5 * Side, Side * (1 + (0.001 * (f - Whole - Zoom))));
            }
        }

        // Each way in turn and back, so that a drift of the clock or the load falls on all of them.
        int[] ways = categories <= 64 ? [0, 2, 3, 3, 2, 0] : [0, 2, 2, 0];
        var total = Warmup + (ways.Length * Round) + 8;
        var (cpu, gpu, bytes, missed, records) = (new double[total], new double[total], new long[total], new bool[total], new int[total]);
        Array.Fill(gpu, double.NaN);
        var first = backend.FramesBegun;
        backend.Timer.TestTimed = time =>
        {
            if (time.Frame - first is >= 0 and var at && at < total)
            {
                gpu[at] = time.Duration.TotalMilliseconds;
            }
        };
        var panel = new PanelId(0, 0);
        for (var f = 0; f < total; f++)
        {
            var at = f - Warmup;
            var way = at >= 0 && at / Round < ways.Length ? ways[at / Round] : 0;
            DensityPanel.TopWay = way;
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            engine.Views.SetView(panel, views[at < 0 ? f % Whole : at % Round]);
            engine.RenderFrame();
            cpu[f] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bytes[f] = GC.GetAllocatedBytesForCurrentThread() - allocated;
            missed[f] = engine.IsProvisional;
            records[f] = engine.Plan!.List.Images.Length;
            Pace(start);
        }

        backend.Timer.TestTimed = null;
        foreach (var way in ways.Distinct().Order())
        {
            foreach (var (name, low, high) in new[] { ("whole", 0, Whole), ("zoom", Whole, Whole + Zoom), ("outside", Whole + Zoom + 2, Round) })
            {
                var frames = Enumerable
                    .Range(0, ways.Length * Round)
                    .Where(f => ways[f / Round] == way && f % Round >= low && f % Round < high)
                    .Select(f => f + Warmup)
                    .ToArray();
                var timed = frames.Where(f => !double.IsNaN(gpu[f])).ToArray();
                double[] Of(Func<int, double> value) => [.. timed.Select(value)];
                var (c, g, sum) = (Of(f => cpu[f]), Of(f => gpu[f]), Of(f => cpu[f] + gpu[f]));
                Print(
                    $"{Ways[way]} {name} n={timed.Length}/{frames.Length} cpu p50={P(c, 0.5):F3} p95={P(c, 0.95):F3} gpu p50={P(g, 0.5):F3} p95={P(g, 0.95):F3} cpu+gpu p50={P(sum, 0.5):F3} p95={P(sum, 0.95):F3} max={sum.Max():F3} ms; records p50={P([.. frames.Select(f => (double)records[f])], 0.5):F0} max={frames.Max(f => records[f])}; provisional={frames.Count(f => missed[f])}; bytes={frames.Sum(f => bytes[f])}"
                );
            }
        }

        static double P(double[] values, double share) => PointsScene.Percentile(values, share);
    }

    /// <summary>Prints the opacity of the whole view for each norm and each way: every category white over black, so that a channel is the opacity.</summary>
    private static void Opacity(PlotEngine engine, DataTable table, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        foreach (var norm in new[] { DensityNorm.Log, DensityNorm.Linear, DensityNorm.Cbrt })
        {
            var reference = new byte[width * height];
            foreach (var way in new[] { 0, 1, 2 })
            {
                DensityPanel.TopWay = way;
                if (!Show(engine, Plot(table, norm, white: true)))
                {
                    return;
                }

                engine.Views.SetView(new PanelId(0, 0), View(Side / 2, Side / 2, Side * (1.02 + (0.0001 * way))));
                engine.RenderFrame();
                engine.ReadPixels(pixels);
                var guide = engine.Plan!.Guides.PanelAt(0);
                var (drawn, sum, saturated, largest, apart, far) = (0, 0L, 0, 0, 0L, 0);
                for (var py = guide.Top; py < guide.Top + guide.Height; py++)
                {
                    for (var px = guide.Left; px < guide.Left + guide.Width; px++)
                    {
                        var value = pixels[((py * width) + px) * 4];
                        if (way == 0)
                        {
                            reference[(py * width) + px] = value;
                        }

                        if (reference[(py * width) + px] == 0)
                        {
                            continue;
                        }

                        drawn++;
                        sum += value;
                        saturated += value == 255 ? 1 : 0;
                        largest = Math.Max(largest, value);
                        var off = Math.Abs(value - reference[(py * width) + px]);
                        apart += off;
                        far = Math.Max(far, off);
                    }
                }

                var top = ((IndexedPointPlan)((SplitPlan)engine.Plan!.Layers[0]).Parts.First()).Panel;
                Print(
                    $"{norm} {Ways[way]}: sum of tops={top.Sum:G5} max of tops={top.Top:G5}; mean={sum / (double)drawn:F1}/255 largest={largest} saturated={100.0 * saturated / drawn:F2} %; from gpu: mean={apart / (double)drawn:F1} largest={far}; pixels={drawn}"
                );
            }
        }
    }
}
