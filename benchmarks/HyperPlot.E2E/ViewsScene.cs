using System.Diagnostics;
using System.Globalization;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The plans that share one GPU (design §9 "1 つの GPU を分け合う計画", §5.5.2 "tick の時間の和", Issue #661's scene): two
/// <see cref="PlotEngine"/>s of 1,920 × 1,080 on one D3D11 backend, each its own render target and one point layer, drawn
/// in turn each tick, a tick every 16.7 ms or more; or one engine of a figure of two such plots side by side ("figure").
/// A layer is 8e6 seeded points as in the points scene's pair of Issue #563 (layer k takes seed k + 1): "uniform" over
/// [0, 100]², "cluster:σ" a normal blob of σ around the middle, or "tiny" (1,000 uniform points, the CPU path: a frame of
/// little more than its axes). Discs of 6 DIPs, opacity 0.6, the whole view moved by a hundredth of the side each tick.
/// Each engine frame's GPU time is read through the D3D11 frame timer's test hook of every time read (<c>TestTimed</c>),
/// put on the frame's number; a tick counts when all its frames were timed. The layers draw as given (Points or Auto);
/// after the measured ticks the layers are set to Auto, if they were not, and what each layer predicts over the same views
/// is read: the terms of the tick's sum, whether a layer draws a density, and the time of the choice.
/// </summary>
internal static class ViewsScene
{
    private const int Warmup = 120;
    private const int Measured = 600;
    private const int Flush = 48;
    private const int Count = 8_000_000;
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>Runs the scene; returns the exit code.</summary>
    /// <param name="args">The drawing ("points" or "auto"), then "figure" for one engine of two plots, or not; then each layer as "uniform", "cluster:σ", or "tiny", one or two of them.</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 2 || (args[0] != "points" && args[0] != "auto"))
        {
            Console.Error.WriteLine("views <points|auto> [figure] <uniform|cluster:sigma|tiny> [<uniform|cluster:sigma|tiny>]");
            return 2;
        }

        var drawing = args[0] == "auto" ? PointDraw.Auto : PointDraw.Points;
        var figure = args[1] == "figure";
        var kinds = args[(figure ? 2 : 1)..].ToArray();
        if (kinds.Length is < 1 or > 2 || (figure && kinds.Length != 2))
        {
            Console.Error.WriteLine("views: one or two layers; a figure of two");
            return 2;
        }

        var columns = new List<IDisposable>();
        var (plots, autoPlots) = (new PlotSpec[kinds.Length], new PlotSpec[kinds.Length]);
        for (var k = 0; k < kinds.Length; k++)
        {
            var (xs, ys) = Points(new Random(k + 1), kinds[k]);
            var (x, y) = (Column.Wrap(xs), Column.Wrap(ys));
            columns.Add(x);
            columns.Add(y);
            var table = DataTable.Create().Add("x", x).Add("y", y).Build();
            PlotSpec Make(PointDraw draw) =>
                Plot.Create(table)
                    .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Size(6).Opacity(0.6).Shape(MarkerShape.Circle).Draw(draw))
                    .ScaleX(Scale.Linear().WithDomain(0, 100))
                    .ScaleY(Scale.Linear().WithDomain(0, 100))
                    .Build();
            (plots[k], autoPlots[k]) = (Make(drawing), Make(PointDraw.Auto));
        }

        TickTimer.Begin();
        using var device = D3D11Backend.Create();
        var backend = new PointsScene.CountingBackend(device);
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        var engines = new List<PlotEngine>();
        var (measuredFrom, offset, latest) = (long.MaxValue, 0L, -1L);
        double[]? gpu = null;
        try
        {
            _ = DensityScene.Warm(device);

            // The timer's hook (a test hook of the backend) sees every time read, in order. The hardware's timer numbers
            // every outermost frame, the warm-up's too; the offset to the counting backend's count is found after settling.
            device.Timer.TestTimed = time =>
            {
                latest = Math.Max(latest, time.Frame);
                var at = time.Frame - offset - measuredFrom;
                if (gpu is not null && at >= 0 && at < gpu.Length)
                {
                    gpu[at] = time.Duration.TotalMilliseconds;
                }
            };
            if (figure)
            {
                engines.Add(new PlotEngine(backend, 1920, 1080, 1, pool));
                engines[0].SetFigure(Figure.HConcat(plots[0], plots[1]));
            }
            else
            {
                for (var k = 0; k < kinds.Length; k++)
                {
                    engines.Add(new PlotEngine(backend, 1920, 1080, 1, pool));
                    engines[k].SetPlot(plots[k]);
                }
            }

            var engineCount = engines.Count;

            // The views of the points scene's "whole" script: the whole data in view, moved by a hundredth of the side.
            var total = Warmup + Measured;
            var views = new PanelView2D[total];
            for (var f = 0; f < total; f++)
            {
                var t = (f % 300) / 300.0;
                var (cx, cy) = (50 + Math.Sin(t * 2 * Math.PI), 50 + Math.Cos(t * 2 * Math.PI));
                views[f] = new PanelView2D(ViewRange.FromValues(cx - 51, cx + 51), ViewRange.FromValues(cy - 51, cy + 51));
            }

            // Until no engine is provisional and every index is complete, for 60 ticks.
            var shown = Stopwatch.StartNew();
            var steady = 0;
            while (steady < 60)
            {
                if (shown.Elapsed > TimeSpan.FromMinutes(3))
                {
                    Console.Error.WriteLine("views: the engines did not settle in 3 minutes");
                    return 1;
                }

                foreach (var engine in engines)
                {
                    engine.RenderFrame();
                }

                Thread.Sleep(Period);
                steady = engines.All(Settled) ? steady + 1 : 0;
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"settled: {shown.Elapsed.TotalSeconds:F1} s; pages {device.Images.Points.PagesInUse} ({device.Images.Points.BytesInUse} bytes of a budget of {device.Images.Budget})"
                )
            );

            // The offset of the timer's numbers: after the GPU has finished every frame (a read of the pixels waits for it), a
            // frame's close reads the times of every frame before it and not its own, whose end was just asked for; two such
            // frames, and the latest time read is the first one's.
            var pixels = new byte[1920 * 1080 * 4];
            engines[0].ReadPixels(pixels);
            var calibration = backend.Frames;
            engines[0].RenderFrame();
            engines[0].ReadPixels(pixels);
            engines[0].RenderFrame();
            offset = latest - calibration;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"timer offset {offset} (latest {latest}, counted {calibration})"));

            // Each engine frame's number among the frames the counting backend began, and its GPU time once read.
            var frameOf = new long[total, engineCount];
            var baseFrame = backend.Frames;
            var slots = ((total + Flush) * engineCount) + 8;
            gpu = new double[slots];
            Array.Fill(gpu, double.NaN);
            measuredFrom = baseFrame;
            var (tickCpu, bytes) = (new double[total], new long[total]);
            var (decide, density) = (new double[total, engineCount], new bool[total, 2]);

            // The layers' parts stay the same through the measured ticks: listed once, so that the loop allocates nothing.
            var parts = Layers(engines);
            var load = MachineLoad.Now();
            var from = DateTime.Now;
            var began = Stopwatch.GetTimestamp();
            for (var f = 0; f < total; f++)
            {
                var start = Stopwatch.GetTimestamp();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                for (var k = 0; k < engineCount; k++)
                {
                    frameOf[f, k] = backend.Frames - baseFrame;
                    engines[k].Views.SetView(Panel, views[f]);
                    if (figure)
                    {
                        engines[k].Views.SetView(new PanelId(1, 0), views[f]);
                    }

                    engines[k].RenderFrame();
                    decide[f, k] = Budget(engines[k]).DecideTicks * 1000.0 / Stopwatch.Frequency;
                }

                bytes[f] = GC.GetAllocatedBytesForCurrentThread() - allocated;
                tickCpu[f] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                for (var i = 0; i < parts.Count; i++)
                {
                    density[f, i] = parts[i].Part?.DrewDensity ?? false;
                }

                var left = Period - Stopwatch.GetElapsedTime(start);
                if (left > TimeSpan.Zero)
                {
                    TickTimer.Sleep(left);
                }

                TickTimer.Record(start);
            }

            var seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
            var to = DateTime.Now;
            var (others, ownCores) = MachineLoad.CoresSince(load);

            // The last frames' times come up to 64 frames later while the GPU is the bottleneck (Issue #675): draw more ticks,
            // the last view kept, untimed by the scene.
            for (var extra = 0; extra < Flush; extra++)
            {
                foreach (var engine in engines)
                {
                    engine.RenderFrame();
                }

                Thread.Sleep(Period);
            }

            // A tick counts when all its frames were timed: the sum of its frames' times.
            var (sum, each) = (new List<double>(), new List<double>[engineCount]);
            for (var k = 0; k < engineCount; k++)
            {
                each[k] = [];
            }

            for (var f = Warmup; f < total; f++)
            {
                var (summed, all) = (0.0, true);
                for (var k = 0; k < engineCount; k++)
                {
                    var ms = gpu[frameOf[f, k]];
                    all &= !double.IsNaN(ms);
                    if (!double.IsNaN(ms))
                    {
                        each[k].Add(ms);
                        summed += ms;
                    }
                }

                if (all)
                {
                    sum.Add(summed);
                }
            }

            static string Stats(List<double> values, string format = "F3") =>
                values.Count == 0
                    ? "none"
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"n={values.Count} p50={PointsScene.Percentile([.. values], 0.5).ToString(format, CultureInfo.InvariantCulture)} p95={PointsScene.Percentile([.. values], 0.95).ToString(format, CultureInfo.InvariantCulture)} min={values.Min().ToString(format, CultureInfo.InvariantCulture)} max={values.Max().ToString(format, CultureInfo.InvariantCulture)}"
                    );

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"views {args[0]} {(figure ? "figure " : string.Empty)}{string.Join(' ', kinds)}: ran {Clock(from)} to {Clock(to)} tick_period_ms={seconds * 1000 / total:F2} other_cores={others:F2} own_cores={ownCores:F2}"
                )
            );
            Console.WriteLine($"gpu_tick: {Stats(sum)} ms (ticks with every frame timed: {sum.Count} of {Measured})");
            for (var k = 0; k < engineCount; k++)
            {
                Console.WriteLine($"gpu_engine{k}: {Stats(each[k])} ms");
                var choice = new List<double>(Measured);
                for (var f = Warmup; f < total; f++)
                {
                    choice.Add(decide[f, k]);
                }

                Console.WriteLine($"decide_engine{k}: {Stats(choice, "F4")} ms");
            }

            var measuredLayers = parts.Count;
            for (var i = 0; i < measuredLayers; i++)
            {
                var drew = 0;
                for (var f = Warmup; f < total; f++)
                {
                    drew += density[f, i] ? 1 : 0;
                }

                Console.WriteLine($"layer{i}: density in {drew} of {Measured} ticks");
            }

            Console.WriteLine($"cpu_tick: {Stats([.. tickCpu.AsSpan(Warmup).ToArray()])} ms");
            Console.WriteLine($"allocated after warm-up: {bytes.AsSpan(Warmup).ToArray().Sum()} bytes over {Measured} ticks");

            // What Auto reads of each layer over the same views: every 30th view of one round of the script. A Points run sets
            // the layers to Auto first and waits for the density tiles.
            if (drawing != PointDraw.Auto)
            {
                if (figure)
                {
                    engines[0].SetFigure(Figure.HConcat(autoPlots[0], autoPlots[1]));
                }
                else
                {
                    for (var k = 0; k < engineCount; k++)
                    {
                        engines[k].SetPlot(autoPlots[k]);
                    }
                }
            }

            var waited = Stopwatch.StartNew();
            while (!Layers(engines).All(TilesCame) && waited.Elapsed < TimeSpan.FromSeconds(60))
            {
                foreach (var engine in engines)
                {
                    engine.RenderFrame();
                }

                Thread.Sleep(10);
            }

            var came = Layers(engines).All(TilesCame);
            var (time, terms, perTick) = (new List<double>[measuredLayers], new List<double>[measuredLayers], new List<double>());
            for (var i = 0; i < measuredLayers; i++)
            {
                (time[i], terms[i]) = ([], []);
            }

            for (var f = Warmup; f < Warmup + 300; f += 30)
            {
                foreach (var engine in engines)
                {
                    engine.Views.SetView(Panel, views[f]);
                    if (figure)
                    {
                        engine.Views.SetView(new PanelId(1, 0), views[f]);
                    }

                    engine.RenderFrame();
                }

                var layers = Layers(engines);
                var summed = PredictedTime.Fixed;
                for (var i = 0; i < measuredLayers; i++)
                {
                    // The CPU path has no switch: its terms are those of its count alone.
                    var (own, part) = layers[i].Switch is { } s
                        ? (s.LastTime, s.Terms)
                        : (PredictedTime.Fixed + (6.11 * 1_000 / 1e7), 6.11 * 1_000 / 1e7);
                    time[i].Add(own);
                    terms[i].Add(part);
                    summed += part;
                }

                perTick.Add(summed);
            }

            for (var i = 0; i < measuredLayers; i++)
            {
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"predicted layer{i}: tiles_came={came} after {waited.Elapsed.TotalSeconds:F2} s; time={time[i].Min():F4}..{time[i].Max():F4} ms; terms={terms[i].Min():F4}..{terms[i].Max():F4} ms"
                    )
                );
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"predicted tick sum (fixed once, every layer raw): {perTick.Min():F4}..{perTick.Max():F4} ms"
                )
            );
            return 0;
        }
        finally
        {
            _ = TickTimer.Report();
            TickTimer.End();
            foreach (var engine in engines)
            {
                engine.Dispose();
            }

            pool.Dispose();
            foreach (var column in columns)
            {
                column.Dispose();
            }
        }
    }

    // The points of a layer, as the points scene makes them (Issue #563's pair).
    private static (double[] Xs, double[] Ys) Points(Random seeded, string kind)
    {
        var count = kind == "tiny" ? 1_000 : Count;
        var sigma = kind.StartsWith("cluster", StringComparison.Ordinal) ? double.Parse(kind.AsSpan(8), CultureInfo.InvariantCulture) : 0;
        var (xs, ys) = (new double[count], new double[count]);
        for (var i = 0; i < count; i++)
        {
            if (sigma > 0)
            {
                var r = sigma * Math.Sqrt(-2 * Math.Log(1 - seeded.NextDouble()));
                var a = 2 * Math.PI * seeded.NextDouble();
                (xs[i], ys[i]) = (50 + (r * Math.Cos(a)), 50 + (r * Math.Sin(a)));
            }
            else
            {
                (xs[i], ys[i]) = (seeded.NextDouble() * 100, seeded.NextDouble() * 100);
            }
        }

        return (xs, ys);
    }

    /// <summary>The cache's one budget, which every plan of the backend begins in its frame: read after an engine's frame, its plan's choice.</summary>
    private static PointBudget Budget(PlotEngine engine) => engine.Plan?.Budget ?? engine.Figure!.Plans[0].Budget;

    private static bool Settled(PlotEngine engine) =>
        !engine.IsProvisional && Plans(engine).All(plan => Parts(plan).All(part => part.SpatialIndex is { IsComplete: true }));

    private static IEnumerable<PlotPlan> Plans(PlotEngine engine) => engine.Figure is { } figure ? figure.Plans : [engine.Plan!];

    // Each layer of the scene, in the order of the engines and the figure's plots: its first part, or a stand-in for the CPU path.
    private static List<Layer> Layers(List<PlotEngine> engines)
    {
        var layers = new List<Layer>();
        foreach (var engine in engines)
        {
            foreach (var plan in Plans(engine))
            {
                var part = Parts(plan).FirstOrDefault();
                layers.Add(new Layer(part, part?.DrewDensity ?? false));
            }
        }

        return layers;
    }

    private static IEnumerable<IndexedPointPlan> Parts(PlotPlan plan) =>
        plan.Panels.SelectMany(p => p.Layers[0] is SplitPlan split ? split.Parts : [p.Layers[0]]).OfType<IndexedPointPlan>();

    private static bool TilesCame(Layer layer)
    {
        if (layer.Part is not { } part)
        {
            return true;
        }

        if (part.SpatialIndex is not { } index)
        {
            return false;
        }

        var snapshot = index.Acquire();
        var full = snapshot.Stage == SpatialStage.Full && snapshot.Tiles is not null;
        snapshot.Release();
        return full;
    }

    private static string Clock(DateTime time) =>
        string.Create(CultureInfo.InvariantCulture, $"{time.Hour:D2}:{time.Minute:D2}:{time.Second:D2}.{time.Millisecond:D3}");

    /// <summary>A layer of the scene: its first part on the index path, or none on the CPU path, and whether it drew a density.</summary>
    private readonly record struct Layer(IndexedPointPlan? Part, bool DrewDensity)
    {
        public DensitySwitch? Switch => Part?.Switch;
    }
}
