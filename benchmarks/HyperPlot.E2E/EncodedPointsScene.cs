using System.Diagnostics;
using System.Globalization;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scene of a scatter layer colored and sized by numbers on the index path (design §9, row R3d2, requirements P-3 and P-4):
/// seeded points in memory on the hardware, a frame every 16.7 ms or more. Draws rounds of one view held still, the whole view
/// moving by a hundredth of the range, a zoom into 1/300 of it and out, and a view past the data, whose GPU time is the
/// frame's without the points.
/// </summary>
internal static class EncodedPointsScene
{
    private const double Side = 1000;
    private const int Still = 60;
    private const int Pan = 100;
    private const int Zoom = 240;
    private const int Outside = 20;
    private const int Round = Still + Pan + Zoom + Outside;

    // The whole script once: the ticks' labels of its views are shaped, and the faces of its tiles are sent, before the count.
    private const int Warmup = Round;

    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(5);

    /// <summary>Runs the scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">
    /// The count, what a column gives ("plain" for neither, "color", "size", "both", or "missing" for a color with one value in
    /// 64 missing), "auto" or "points", and a file for one row a frame, or nothing.
    /// </param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("encoded-points <count> <plain|color|size|both|missing> <auto|points> [csv]");
            return 2;
        }

        var count = (int)double.Parse(args[0], CultureInfo.InvariantCulture);
        var (color, size) = (args[1] is "color" or "both" or "missing", args[1] is "size" or "both");
        var draw = args[2] == "points" ? PointDraw.Points : PointDraw.Auto;
        var (x, y, v, s) = Make(count, args[1] == "missing");
        using var xs = Column.Wrap(x);
        using var ys = Column.Wrap(y);
        using var vs = Column.Wrap(v);
        using var ss = Column.Wrap(s);
        var table = DataTable.Create().Add("x", xs).Add("y", ys).Add("v", vs).Add("s", ss).Build();
        using var backend = D3D11Backend.Create();
        TickTimer.Begin();
        try
        {
            _ = DensityScene.Warm(backend);
            using var engine = new PlotEngine(backend, 1920, 1080);
            Print($"--- points={count} columns={args[1]} draw={args[2]} target=1920x1080");
            if (!Show(engine, backend, Plot(table, color, size, draw)))
            {
                return 1;
            }

            var from = MachineLoad.Now();
            Time(engine, backend, rounds: 2, args.Length > 3 ? args[3] : null);
            var (others, own) = MachineLoad.CoresSince(from);
            using var process = Process.GetCurrentProcess();
            Print($"cores: others {others:F2}, own {own:F2}; memory: private {process.PrivateMemorySize64} bytes");
            return 0;
        }
        finally
        {
            _ = TickTimer.Report();
            TickTimer.End();
        }
    }

    private static void Print(FormattableString text) => Console.WriteLine(text.ToString(CultureInfo.InvariantCulture));

    // The color is a wave over the place with noise, the size even over [0, 1].
    private static (float[] X, float[] Y, float[] V, float[] S) Make(int count, bool missing)
    {
        var random = new Random(865);
        var (x, y, v, s) = (new float[count], new float[count], new float[count], new float[count]);
        for (var i = 0; i < count; i++)
        {
            (x[i], y[i]) = ((float)(Side * random.NextDouble()), (float)(Side * random.NextDouble()));
            var noise = random.NextSingle();
            v[i] = missing && i % 64 == 63 ? float.NaN : 0.5f + (0.35f * MathF.Sin(x[i] / 90) * MathF.Cos(y[i] / 70)) + (0.3f * (noise - 0.5f));
            s[i] = random.NextSingle();
        }

        return (x, y, v, s);
    }

    private static PlotSpec Plot(DataTable table, bool color, bool size, PointDraw draw)
    {
        var unit = Scale.Linear().WithDomain(0, 1);
        var spec = HyperPlot
            .Plot.Create(table)
            .Point(table.Col<float>("x"), table.Col<float>("y"), p =>
            {
                p = p.Draw(draw);
                p = color ? p.ColorBy(table.Col<float>("v")) : p;
                _ = size ? p.SizeBy(table.Col<float>("s")) : p;
            })
            .ScaleX(Scale.Linear().WithDomain(0, Side))
            .ScaleY(Scale.Linear().WithDomain(0, Side))
            .Build();
        return spec with
        {
            ScaleColor = color ? Scale.Sequential(ColorMaps.Viridis, unit) : null,
            ScaleSize = size ? Scale.Size(unit) with { RangeMin = 2, RangeMax = 12 } : null,
        };
    }

    /// <summary>Draws a frame a period until one is not provisional, and prints when the first points or density and the last came.</summary>
    private static bool Show(PlotEngine engine, D3D11Backend backend, PlotSpec spec)
    {
        engine.SetPlot(spec);
        var clock = Stopwatch.StartNew();
        var (frames, first, sent, pages, slowest) = (0, -1, 0, 0, 0.0);
        var full = TimeSpan.Zero;
        while (true)
        {
            var start = Stopwatch.GetTimestamp();
            engine.RenderFrame();
            slowest = Math.Max(slowest, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            frames++;
            var list = engine.Plan!.List;
            first = first < 0 && list.Images.Length + list.ResidentRuns.Length > 0 ? frames : first;
            sent += backend.Images.Points.PagesInUse > pages ? 1 : 0;
            pages = backend.Images.Points.PagesInUse;
            full =
                full == TimeSpan.Zero && engine.Plan!.Layers.Count > 0 && engine.Plan.Layers[0] is IndexedPointPlan { SpatialIndex.IsComplete: true }
                    ? clock.Elapsed
                    : full;
            if (engine.Plan!.Layers.Count > 0 && !engine.IsProvisional)
            {
                Print(
                    $"index complete {full.TotalSeconds:F3} s; not provisional {clock.Elapsed.TotalSeconds:F3} s, frame {frames}; first picture in frame {first}; frames that sent pages {sent}; pages {backend.Images.Points.PagesInUse}, faces {backend.Images.SlotsInUse}; slowest frame {slowest:F3} ms"
                );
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

    private static PanelView2D View(double centerX, double centerY, double span) =>
        new(ViewRange.FromValues(centerX - (span / 2), centerX + (span / 2)), ViewRange.FromValues(centerY - (span / 2), centerY + (span / 2)));

    private static PanelView2D ViewOf(int frame)
    {
        const double Middle = Side / 2;
        if (frame < Still)
        {
            return View(Middle, Middle, Side);
        }

        if (frame < Still + Pan)
        {
            var turn = 2 * Math.PI * (frame - Still) / Pan;
            return View(Middle + (0.01 * Side * Math.Sin(turn)), Middle + (0.01 * Side * Math.Cos(turn)), 1.02 * Side);
        }

        if (frame < Still + Pan + Zoom)
        {
            var depth = Math.Sin(Math.PI * (frame - Still - Pan) / Zoom);
            return View(Middle + (0.1 * Side * depth), Middle - (0.05 * Side * depth), Side * Math.Pow(300, -depth));
        }

        return View(5 * Side, 5 * Side, Side * (1 + (0.001 * (frame - Still - Pan - Zoom))));
    }

    private static void Time(PlotEngine engine, D3D11Backend backend, int rounds, string? csv)
    {
        var views = Enumerable.Range(0, Round).Select(ViewOf).ToArray();
        var total = Warmup + (rounds * Round) + 8;
        var (cpu, gpu, bytes) = (new double[total], new double[total], new long[total]);
        var (missed, density, drawn) = (new bool[total], new bool[total], new long[total]);
        var predicted = new double[total];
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
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            engine.Views.SetView(panel, views[f % Round]);
            engine.RenderFrame();
            cpu[f] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bytes[f] = GC.GetAllocatedBytesForCurrentThread() - allocated;
            (missed[f], density[f]) = (engine.IsProvisional, engine.Plan!.Layers[0] is IndexedPointPlan { DrewDensity: true });
            predicted[f] = engine.Plan.Layers[0] is IndexedPointPlan plan ? plan.Switch.LastTime : double.NaN;
            foreach (ref readonly var run in engine.Plan.List.ResidentRuns)
            {
                drawn[f] += run.Count;
            }

            Pace(start);
        }

        backend.Timer.TestTimed = null;
        if (csv is not null)
        {
            File.WriteAllLines(
                csv,
                Enumerable
                    .Range(Warmup, rounds * Round)
                    .Select(f =>
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{f - Warmup},{cpu[f]:F3},{gpu[f]:F3},{predicted[f]:F3},{(density[f] ? 1 : 0)},{drawn[f]},{(missed[f] ? 1 : 0)},{bytes[f]}"
                        )
                    )
                    .Prepend("frame,cpu,gpu,predicted,density,points,provisional,bytes")
            );
        }

        foreach (
            var (name, low, high) in new[]
            {
                ("still", 0, Still),
                ("pan", Still, Still + Pan),
                ("zoom", Still + Pan, Still + Pan + Zoom),
                ("outside", Still + Pan + Zoom + 2, Round),
            }
        )
        {
            var frames = Enumerable.Range(0, rounds).SelectMany(round => Enumerable.Range(Warmup + (round * Round) + low, high - low)).ToArray();
            Report(name, frames);
            if (name == "zoom")
            {
                Report("zoom, density", [.. frames.Where(f => density[f])]);
                Report("zoom, points", [.. frames.Where(f => !density[f])]);
            }
        }

        void Report(string name, int[] frames)
        {
            var timed = frames.Where(f => !double.IsNaN(gpu[f])).ToArray();
            if (timed.Length == 0)
            {
                Print($"{name}: n=0/{frames.Length}");
                return;
            }

            double[] Of(Func<int, double> value) => [.. timed.Select(value)];
            var (c, g, sum) = (Of(f => cpu[f]), Of(f => gpu[f]), Of(f => cpu[f] + gpu[f]));
            Print(
                $"{name}: n={timed.Length}/{frames.Length} cpu p50={P(c, 0.5):F3} p95={P(c, 0.95):F3} gpu p50={P(g, 0.5):F3} p95={P(g, 0.95):F3} cpu+gpu p50={P(sum, 0.5):F3} p95={P(sum, 0.95):F3} max={sum.Max():F3} ms; density={frames.Count(f => density[f])}; points drawn max={frames.Max(f => drawn[f])}; provisional={frames.Count(f => missed[f])}; bytes={frames.Sum(f => bytes[f])}"
            );
        }

        static double P(double[] values, double share) => PointsScene.Percentile(values, share);
    }
}
