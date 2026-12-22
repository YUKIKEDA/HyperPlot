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
/// more. Draws rounds of the whole view moving by a hundredth of the range, a zoom into a hundredth of it and out, and a view
/// past the data, whose GPU time is the frame's without the density.
/// </summary>
internal static class CategoryDensityScene
{
    private const double Side = 1000;
    private const int Warmup = 120;
    private const int Whole = 100;
    private const int Zoom = 240;
    private const int Outside = 20;
    private const int Round = Whole + Zoom + Outside;
    private const int Rounds = 2;

    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(5);

    /// <summary>Runs the scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">The count and the categories, each over the whole square and of one size.</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("category-density <count> <categories>");
            return 2;
        }

        var count = (int)double.Parse(args[0], CultureInfo.InvariantCulture);
        var categories = int.Parse(args[1], CultureInfo.InvariantCulture);
        var (x, y, kinds) = Make(count, categories);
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
                Print($"--- points={count} categories={categories} target={width}x{height}");
                if (!Show(engine, Plot(table)))
                {
                    return 1;
                }

                Tiles(engine, count);
                Time(engine, backend);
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

    private static (float[] X, float[] Y, string?[] Kinds) Make(int count, int categories)
    {
        var random = new Random(517);
        var (x, y, kinds) = (new float[count], new float[count], new string?[count]);
        var names = Enumerable.Range(0, categories).Select(k => $"k{k}").ToArray();
        for (var i = 0; i < count; i++)
        {
            kinds[i] = names[i % categories];
            (x[i], y[i]) = ((float)(Side * random.NextDouble()), (float)(Side * random.NextDouble()));
        }

        return (x, y, kinds);
    }

    private static PlotSpec Plot(DataTable table) =>
        HyperPlot
            .Plot.Create(table)
            .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Density).ColorBy(table.Cat("c")))
            .ScaleX(Scale.Linear().WithDomain(0, Side))
            .ScaleY(Scale.Linear().WithDomain(0, Side))
            .Build();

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

            // The plan is made on a worker: the first frames have no layer.
            var ready = engine.Plan!.Layers.Count > 0;
            if (ready)
            {
                foreach (var part in ((SplitPlan)engine.Plan!.Layers[0]).Parts)
                {
                    ready &= part is IndexedPointPlan { SpatialIndex: { IsComplete: true } };
                }
            }

            if (engine.Plan!.List.Images.Length != images || !ready)
            {
                (images, since) = (engine.Plan!.List.Images.Length, clock.Elapsed);
            }

            if ((ready && !engine.IsProvisional) || clock.Elapsed - since > TimeSpan.FromSeconds(2))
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

    private static void Time(PlotEngine engine, D3D11Backend backend)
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

        const int total = Warmup + (Rounds * Round) + 8;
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
        for (var round = 0; round < Rounds; round++)
        {
            foreach (var (name, low, high) in new[] { ("whole", 0, Whole), ("zoom", Whole, Whole + Zoom), ("outside", Whole + Zoom + 2, Round) })
            {
                var frames = Enumerable.Range(Warmup + (round * Round) + low, high - low).ToArray();
                var timed = frames.Where(f => !double.IsNaN(gpu[f])).ToArray();
                if (timed.Length == 0)
                {
                    // The last frames' times are not read when the GPU is many frames behind.
                    Print($"round {round + 1} {name} n=0/{frames.Length}");
                    continue;
                }

                double[] Of(Func<int, double> value) => [.. timed.Select(value)];
                var (c, g, sum) = (Of(f => cpu[f]), Of(f => gpu[f]), Of(f => cpu[f] + gpu[f]));
                Print(
                    $"round {round + 1} {name} n={timed.Length}/{frames.Length} cpu p50={P(c, 0.5):F3} p95={P(c, 0.95):F3} gpu p50={P(g, 0.5):F3} p95={P(g, 0.95):F3} cpu+gpu p50={P(sum, 0.5):F3} p95={P(sum, 0.95):F3} max={sum.Max():F3} ms; records p50={P([.. frames.Select(f => (double)records[f])], 0.5):F0} max={frames.Max(f => records[f])}; provisional={frames.Count(f => missed[f])}; bytes={frames.Sum(f => bytes[f])}"
                );
            }
        }

        static double P(double[] values, double share) => PointsScene.Percentile(values, share);
    }
}
