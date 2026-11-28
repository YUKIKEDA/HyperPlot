using System.Diagnostics;
using System.Globalization;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The spike of Issue #661: one or two <see cref="PlotEngine"/>s of 1,920 × 1,080 on one D3D11 backend, each its own
/// render target and one Points layer, drawn in turn each tick, a tick every 16.7 ms or more. A layer is 8e6 seeded points
/// as in the points scene's pair of Issue #563 (engine k takes seed k + 1): "uniform" over [0, 100]², "cluster" a normal
/// blob of σ around the middle, or "tiny" (1,000 uniform points, the CPU path: a frame of little more than its axes).
/// Discs of 6 DIPs, opacity 0.6, the whole view moved by a hundredth of the side each tick. The GPU stamps of every
/// engine frame are read from the backend's timer (a spike hook); a tick counts when all its frames were timed. Then each
/// engine is set to Auto and its predicted time read over the same views.
/// </summary>
internal static class ViewsScene
{
    private const int Warmup = 120;
    private const int Measured = 600;
    private const int Count = 8_000_000;
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>Runs the scene; returns the exit code.</summary>
    /// <param name="args">Each engine's layer as "uniform", "cluster:σ", or "tiny"; one or two of them.</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length is < 1 or > 2)
        {
            Console.Error.WriteLine("views <uniform|cluster:sigma|tiny> [<uniform|cluster:sigma|tiny>]");
            return 2;
        }

        var kinds = args.ToArray();
        var engineCount = kinds.Length;
        var columns = new List<IDisposable>();
        var (rawPlots, autoPlots) = (new PlotSpec[engineCount], new PlotSpec[engineCount]);
        for (var k = 0; k < engineCount; k++)
        {
            var (xs, ys) = Points(new Random(k + 1), kinds[k]);
            var (x, y) = (Column.Wrap(xs), Column.Wrap(ys));
            columns.Add(x);
            columns.Add(y);
            var table = DataTable.Create().Add("x", x).Add("y", y).Build();
            PlotSpec Make(PointDraw drawing) =>
                Plot.Create(table)
                    .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Size(6).Opacity(0.6).Shape(MarkerShape.Circle).Draw(drawing))
                    .ScaleX(Scale.Linear().WithDomain(0, 100))
                    .ScaleY(Scale.Linear().WithDomain(0, 100))
                    .Build();
            (rawPlots[k], autoPlots[k]) = (Make(PointDraw.Points), Make(PointDraw.Auto));
        }

        _ = PointsScene.TimeBeginPeriod(1);
        using var backend = D3D11Backend.Create();
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        var engines = new List<PlotEngine>(engineCount);
        try
        {
            _ = DensityScene.Warm(backend);
            for (var k = 0; k < engineCount; k++)
            {
                engines.Add(new PlotEngine(backend, 1920, 1080, 1, pool));
                engines[k].SetPlot(rawPlots[k]);
            }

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
                    $"settled: {shown.Elapsed.TotalSeconds:F1} s; pages {backend.Images.Points.PagesInUse} ({backend.Images.Points.BytesInUse} bytes of a budget of {backend.Images.Budget})"
                )
            );

            // The stamps of every frame of the measured ticks, put on the frame's number.
            var frameOf = new long[total, engineCount];
            var slots = (total * engineCount) + 64;
            var (starts, ends) = (new ulong[slots], new ulong[slots]);
            var timed = new bool[slots];
            var frequency = 0UL;
            var baseFrame = backend.Timer.LastBegun + 1;
            backend.Timer.TestStamps = (frame, start, end, hz) =>
            {
                var at = frame - baseFrame;
                if (at >= 0 && at < slots)
                {
                    (starts[at], ends[at], timed[at], frequency) = (start, end, true, hz);
                }
            };

            var (tickCpu, ownCpu, bytes) = (new double[total], new double[total, engineCount], new long[total]);
            var load = MachineLoad.Now();
            var from = DateTime.Now;
            var began = Stopwatch.GetTimestamp();
            for (var f = 0; f < total; f++)
            {
                var start = Stopwatch.GetTimestamp();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                for (var k = 0; k < engineCount; k++)
                {
                    var own = Stopwatch.GetTimestamp();
                    engines[k].Views.SetView(Panel, views[f]);
                    engines[k].RenderFrame();
                    ownCpu[f, k] = Stopwatch.GetElapsedTime(own).TotalMilliseconds;
                    frameOf[f, k] = backend.Timer.LastBegun - baseFrame;
                }

                bytes[f] = GC.GetAllocatedBytesForCurrentThread() - allocated;
                tickCpu[f] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var left = Period - Stopwatch.GetElapsedTime(start);
                if (left > TimeSpan.Zero)
                {
                    Thread.Sleep(left);
                }
            }

            var seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
            var to = DateTime.Now;
            var (others, ownCores) = MachineLoad.CoresSince(load);

            // Read the last frames' stamps: draw a few more ticks, untimed by the scene.
            for (var extra = 0; extra < 8; extra++)
            {
                foreach (var engine in engines)
                {
                    engine.RenderFrame();
                }

                Thread.Sleep(Period);
            }

            backend.Timer.TestStamps = null;
            double Ms(ulong ticks) => ticks * 1000.0 / frequency;

            // A tick counts when all its frames were timed: its span from the first frame's start to the last frame's end,
            // the sum of its frames' times, and the gaps between them (negative: they overlap).
            var (span, sum, gap, idle) = (new List<double>(), new List<double>(), new List<double>(), new List<double>());
            var each = new List<double>[engineCount];
            for (var k = 0; k < engineCount; k++)
            {
                each[k] = [];
            }

            var (whole, consecutive) = (0, 0);
            for (var f = Warmup; f < total; f++)
            {
                var all = true;
                for (var k = 0; k < engineCount; k++)
                {
                    var at = frameOf[f, k];
                    all &= at >= 0 && at < slots && timed[at];
                }

                // Each engine frame alone, whether or not the tick's other frame was timed.
                for (var k = 0; k < engineCount; k++)
                {
                    var at = frameOf[f, k];
                    if (at >= 0 && at < slots && timed[at])
                    {
                        each[k].Add(Ms(ends[at] - starts[at]));
                    }
                }

                if (!all)
                {
                    continue;
                }

                whole++;
                var (first, last) = (frameOf[f, 0], frameOf[f, engineCount - 1]);
                span.Add(Ms(ends[last] - starts[first]));
                var summed = 0.0;
                for (var k = 0; k < engineCount; k++)
                {
                    var at = frameOf[f, k];
                    summed += Ms(ends[at] - starts[at]);
                    if (k > 0)
                    {
                        var before = frameOf[f, k - 1];
                        gap.Add((double)(long)(starts[at] - ends[before]) * 1000.0 / frequency);
                    }
                }

                sum.Add(summed);

                // The GPU's idle time before the next tick, when its first frame was timed too.
                if (f + 1 < total && frameOf[f + 1, 0] is var next && next >= 0 && next < slots && timed[next])
                {
                    idle.Add((double)(long)(starts[next] - ends[last]) * 1000.0 / frequency);
                    consecutive++;
                }
            }

            static string Stats(List<double> values) =>
                values.Count == 0
                    ? "none"
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"n={values.Count} p50={PointsScene.Percentile([.. values], 0.5):F3} p95={PointsScene.Percentile([.. values], 0.95):F3} min={values.Min():F3} max={values.Max():F3}"
                    );

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"views {string.Join(' ', kinds)}: ran {Clock(from)} to {Clock(to)} tick_period_ms={seconds * 1000 / total:F2} other_cores={others:F2} own_cores={ownCores:F2} gpu_hz={frequency}"
                )
            );
            Console.WriteLine($"gpu_tick_span: {Stats(span)} ms (ticks with every frame timed: {whole} of {Measured})");
            Console.WriteLine($"gpu_tick_sum: {Stats(sum)} ms");
            Console.WriteLine($"gpu_gap_between_frames: {Stats(gap)} ms");
            Console.WriteLine($"gpu_idle_before_next_tick: {Stats(idle)} ms");
            for (var k = 0; k < engineCount; k++)
            {
                Console.WriteLine($"gpu_engine{k}: {Stats(each[k])} ms");
            }

            var kept = new List<double>(tickCpu.AsSpan(Warmup).ToArray());
            Console.WriteLine($"cpu_tick: {Stats(kept)} ms");
            for (var k = 0; k < engineCount; k++)
            {
                var own = new List<double>(Measured);
                for (var f = Warmup; f < total; f++)
                {
                    own.Add(ownCpu[f, k]);
                }

                Console.WriteLine($"cpu_engine{k}: {Stats(own)} ms");
            }

            Console.WriteLine($"allocated after warm-up: {bytes.AsSpan(Warmup).ToArray().Sum()} bytes over {Measured} ticks");

            // What Auto reads of each engine's layer over the same views: every 30th view of one round of the script.
            for (var k = 0; k < engineCount; k++)
            {
                engines[k].SetPlot(autoPlots[k]);
            }

            var waited = Stopwatch.StartNew();
            while (!engines.All(e => TilesCame(e.Plan!)) && waited.Elapsed < TimeSpan.FromSeconds(60))
            {
                foreach (var engine in engines)
                {
                    engine.RenderFrame();
                }

                Thread.Sleep(10);
            }

            var came = engines.All(e => TilesCame(e.Plan!));
            var (time, count, bin) = (new List<double>[engineCount], new List<double>[engineCount], new List<double>[engineCount]);
            for (var k = 0; k < engineCount; k++)
            {
                (time[k], count[k], bin[k]) = ([], [], []);
            }

            var (perEngine, perTick) = (new List<double>(), new List<double>());
            for (var f = Warmup; f < Warmup + 300; f += 30)
            {
                var (summed, fixedCount) = (0.0, 0);
                for (var k = 0; k < engineCount; k++)
                {
                    engines[k].Views.SetView(Panel, views[f]);
                    engines[k].RenderFrame();
                    var part = Parts(engines[k].Plan!).FirstOrDefault();

                    // The CPU path has no switch: its predicted time is the fixed term and its count's term.
                    var value = part is null ? PredictedTime.Fixed + (6.11 * 1_000 / 1e7) : part.Switch.LastTime;
                    time[k].Add(value);
                    count[k].Add(part?.Switch.LastCount ?? 1_000);
                    bin[k].Add(part?.Switch.LastLargestBin ?? 0);
                    summed += value;
                    fixedCount++;
                }

                perEngine.Add(summed);
                perTick.Add(summed - ((fixedCount - 1) * PredictedTime.Fixed));
            }

            for (var k = 0; k < engineCount; k++)
            {
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"predicted engine{k}: tiles_came={came} after {waited.Elapsed.TotalSeconds:F2} s; count={count[k].Min():F0}..{count[k].Max():F0}; largest_bin={bin[k].Min():F4}..{bin[k].Max():F4}; time={time[k].Min():F4}..{time[k].Max():F4} ms"
                    )
                );
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"predicted sum: fixed once per engine {perEngine.Min():F4}..{perEngine.Max():F4} ms; fixed once per tick {perTick.Min():F4}..{perTick.Max():F4} ms; fixed term {PredictedTime.Fixed} ms"
                )
            );
            return 0;
        }
        finally
        {
            _ = PointsScene.TimeEndPeriod(1);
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

    private static bool Settled(PlotEngine engine) =>
        !engine.IsProvisional && Parts(engine.Plan!).All(part => part.SpatialIndex is { IsComplete: true });

    private static IEnumerable<IndexedPointPlan> Parts(PlotPlan plan) =>
        plan.Panels.SelectMany(p => p.Layers[0] is SplitPlan split ? split.Parts : [p.Layers[0]]).OfType<IndexedPointPlan>();

    private static bool TilesCame(PlotPlan plan)
    {
        foreach (var part in Parts(plan))
        {
            if (part.SpatialIndex is not { } index)
            {
                return false;
            }

            var snapshot = index.Acquire();
            var full = snapshot.Stage == SpatialStage.Full && snapshot.Tiles is not null;
            snapshot.Release();
            if (!full)
            {
                return false;
            }
        }

        return true;
    }

    private static string Clock(DateTime time) =>
        string.Create(CultureInfo.InvariantCulture, $"{time.Hour:D2}:{time.Minute:D2}:{time.Second:D2}.{time.Millisecond:D3}");
}
