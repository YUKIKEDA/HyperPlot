using System.Diagnostics;
using System.Globalization;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The spike of Issue #677: how far the CPU runs ahead of a busy GPU, and how long a view change takes to reach the pixels.
/// One or two engines of 1,920 × 1,080 on one D3D11 backend, one Points layer each (discs of 6 DIPs, opacity 0.6, seed
/// k + 1), drawn in turn each tick, a tick every 16.7 ms or more, the whole view moved by a hundredth of the side each tick
/// (Issue #661's scene). A fence signalled at each outermost frame's close, and a thread that stamps its completion, give
/// for the view set at tick f the time until the GPU finished the first frame that drew it, and how many frames the CPU had
/// closed by then. Modes: "none" (as main), "wait N" (BeginFrame waits for frame k − N, option a), "drop N" (an engine does
/// not draw while N or more closed frames are not done, option c; its view is drawn by its next frame).
/// </summary>
internal static class LeadScene
{
    private const int Warmup = 120;
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>Runs the scene; returns the exit code.</summary>
    /// <param name="args">mode, N, measured ticks, then each engine's layer as "uniform[@count]" or "cluster:σ[@count]".</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length is < 4 or > 5)
        {
            Console.Error.WriteLine("lead <none|wait|drop> <N> <ticks> <layer> [<layer>]");
            return 2;
        }

        var mode = args[0];
        var n = int.Parse(args[1], CultureInfo.InvariantCulture);
        var measured = int.Parse(args[2], CultureInfo.InvariantCulture);
        var kinds = args[3..].ToArray();
        var engineCount = kinds.Length;
        var columns = new List<IDisposable>();
        var plots = new PlotSpec[engineCount];
        for (var k = 0; k < engineCount; k++)
        {
            var (xs, ys) = Points(new Random(k + 1), kinds[k]);
            var (x, y) = (Column.Wrap(xs), Column.Wrap(ys));
            columns.Add(x);
            columns.Add(y);
            var table = DataTable.Create().Add("x", x).Add("y", y).Build();
            plots[k] = Plot.Create(table)
                .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Size(6).Opacity(0.6).Shape(MarkerShape.Circle).Draw(PointDraw.Points))
                .ScaleX(Scale.Linear().WithDomain(0, 100))
                .ScaleY(Scale.Linear().WithDomain(0, 100))
                .Build();
        }

        _ = PointsScene.TimeBeginPeriod(1);
        using var backend = D3D11Backend.Create();
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        var engines = new List<PlotEngine>(engineCount);
        SpikeLead? lead = null;
        D3D11SharedSurface[]? surfaces = null;
        try
        {
            _ = DensityScene.Warm(backend);
            for (var k = 0; k < engineCount; k++)
            {
                engines.Add(new PlotEngine(backend, 1920, 1080, 1, pool));
                engines[k].SetPlot(plots[k]);
            }

            var total = Warmup + measured;
            var views = new PanelView2D[total];
            for (var f = 0; f < total; f++)
            {
                var t = (f % 300) / 300.0;
                var (cx, cy) = (50 + Math.Sin(t * 2 * Math.PI), 50 + Math.Cos(t * 2 * Math.PI));
                views[f] = new PanelView2D(ViewRange.FromValues(cx - 51, cx + 51), ViewRange.FromValues(cy - 51, cy + 51));
            }

            var shown = Stopwatch.StartNew();
            var steady = 0;
            while (steady < 60)
            {
                if (shown.Elapsed > TimeSpan.FromMinutes(3))
                {
                    Console.Error.WriteLine("lead: the engines did not settle in 3 minutes");
                    return 1;
                }

                foreach (var engine in engines)
                {
                    engine.RenderFrame();
                }

                Thread.Sleep(Period);
                steady = engines.All(Settled) ? steady + 1 : 0;
            }

            // Let the GPU drain before the fence starts, so that every mode starts from an idle queue.
            var shared = Environment.GetEnvironmentVariable("S677_HOST") == "shared";
            if (shared)
            {
                surfaces = [.. engines.Select(e => new D3D11SharedSurface(backend, e.Width, e.Height))];
            }

            Thread.Sleep(2000);
            var useFence = Environment.GetEnvironmentVariable("S677_LEAD") == "fence";
            lead = new SpikeLead(backend, useFence);
            backend.Lead = lead;
            lead.WaitFrames = mode == "wait" ? n : 0;

            var (gpuFrame, gpuMs, gpuCount) = (new long[SpikeLead.Capacity], new double[SpikeLead.Capacity], 0);
            backend.Timer.TestTimed = time =>
            {
                if (gpuCount < gpuFrame.Length)
                {
                    (gpuFrame[gpuCount], gpuMs[gpuCount]) = (time.Frame, time.Duration.TotalMilliseconds);
                    gpuCount++;
                }
            };
            var firstFrame = long.MaxValue;
            var value = new long[total, engineCount];
            var setAt = new long[total, engineCount];
            var (tickCpu, bytes) = (new double[total], new long[total]);
            var (flush, map, update, draw, waited) = (new double[total], new double[total], new double[total], new double[total], new double[total]);
            var (ended, cleared) = (new double[total], new double[total]);
            var skipped = new int[engineCount];
            var load = MachineLoad.Now();
            var from = DateTime.Now;
            var began = Stopwatch.GetTimestamp();
            for (var f = 0; f < total; f++)
            {
                if (f == Warmup)
                {
                    SpikeWaits.Reset();
                    firstFrame = lead.LastFrame + 1;
                }

                var start = Stopwatch.GetTimestamp();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var before = (SpikeWaits.FlushTicks, SpikeWaits.MapTicks, SpikeWaits.UpdateTicks, SpikeWaits.DrawTicks, lead.WaitedTicks, SpikeWaits.EndTicks, SpikeWaits.ClearTicks);
                lead.Poll();
                var dropTick = mode == "droptick" && lead.InFlight >= n;
                for (var k = 0; k < engineCount; k++)
                {
                    engines[k].Views.SetView(Panel, views[f]);
                    setAt[f, k] = Stopwatch.GetTimestamp();
                    if (dropTick || (mode == "drop" && lead.InFlight >= n))
                    {
                        value[f, k] = -1;
                        if (f >= Warmup)
                        {
                            skipped[k]++;
                        }

                        continue;
                    }

                    var signalled = lead.Signalled;
                    if (surfaces is null)
                    {
                        engines[k].RenderFrame();
                    }
                    else
                    {
                        // The WPF host's tick (HyperPlotView.Render): the frame and its copy in one outermost frame, then
                        // the newest finished copy taken without waiting.
                        using (backend.BeginFrame())
                        {
                            engines[k].RenderFrame();
                            surfaces[k].Present(engines[k].Target);
                        }

                        _ = surfaces[k].TryTakeCompleted(out _);
                    }

                    value[f, k] = lead.Signalled > signalled ? lead.Signalled : -1;
                }

                bytes[f] = GC.GetAllocatedBytesForCurrentThread() - allocated;
                tickCpu[f] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                flush[f] = Ms(SpikeWaits.FlushTicks - before.FlushTicks);
                map[f] = Ms(SpikeWaits.MapTicks - before.MapTicks);
                update[f] = Ms(SpikeWaits.UpdateTicks - before.UpdateTicks);
                draw[f] = Ms(SpikeWaits.DrawTicks - before.DrawTicks);
                waited[f] = Ms(lead.WaitedTicks - before.WaitedTicks);
                ended[f] = Ms(SpikeWaits.EndTicks - before.EndTicks);
                cleared[f] = Ms(SpikeWaits.ClearTicks - before.ClearTicks);

                // Sleep out the tick, reading the event queries about once a millisecond.
                while (Period - Stopwatch.GetElapsedTime(start) is var left && left > TimeSpan.Zero)
                {
                    lead.Poll();
                    Thread.Sleep(left > TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : left);
                }
            }

            var seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
            var to = DateTime.Now;
            var (others, ownCores) = MachineLoad.CoresSince(load);

            // Wait for the GPU to finish every frame, so that the last views get their time too.
            var drained = Stopwatch.StartNew();
            while (lead.Completed < lead.Signalled && drained.Elapsed < TimeSpan.FromSeconds(10))
            {
                lead.Poll();
                Thread.Sleep(1);
            }

            Thread.Sleep(50);
            backend.Timer.TestTimed = null;

            // The view of tick f is drawn by the engine's first frame at tick f or later.
            var (latency, ahead) = (new List<double>(), new List<double>());
            var perEngine = new List<double>[engineCount];
            var closed = lead.ClosedAt.AsSpan(1, (int)Math.Min(lead.Signalled, SpikeLead.Capacity - 1)).ToArray();
            var missing = 0;
            for (var k = 0; k < engineCount; k++)
            {
                perEngine[k] = [];
                for (var f = Warmup; f < total; f++)
                {
                    var g = f;
                    while (g < total && value[g, k] < 0)
                    {
                        g++;
                    }

                    if (g == total)
                    {
                        missing++;
                        continue;
                    }

                    var v = value[g, k];
                    var done = lead.DoneAt[v];
                    if (done == 0)
                    {
                        missing++;
                        continue;
                    }

                    var ms = Stopwatch.GetElapsedTime(setAt[f, k], done).TotalMilliseconds;
                    latency.Add(ms);
                    perEngine[k].Add(ms);

                    // The frames closed by the time the GPU finished frame v, after v itself.
                    var at = Array.BinarySearch(closed, done);
                    var count = at >= 0 ? at + 1 : ~at;
                    ahead.Add(count - v);
                }
            }

            // GPU time of the measured frames, and the frames drawn per second.
            var gpuTimes = Enumerable.Range(0, gpuCount).Where(i => gpuFrame[i] >= firstFrame).Select(i => gpuMs[i]).ToList();
            var drawn = Enumerable.Range(0, engineCount).Select(k => measured - skipped[k]).ToArray();

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"lead {mode} {n} {string.Join(' ', kinds)} {(useFence ? "fence" : "event")}{(shared ? " shared" : string.Empty)}: ran {Clock(from)} to {Clock(to)} tick_period_ms={seconds * 1000 / total:F2} other_cores={others:F2} own_cores={ownCores:F2} settled_s={shown.Elapsed.TotalSeconds:F1}"
                )
            );
            Console.WriteLine($"latency_ms: {Stats(latency)} (views without a time: {missing})");
            for (var k = 0; k < engineCount; k++)
            {
                Console.WriteLine($"latency_engine{k}_ms: {Stats(perEngine[k])}");
            }

            Console.WriteLine($"frames_ahead_when_done: {Stats(ahead)}");
            Console.WriteLine($"gpu_frame_ms: {Stats(gpuTimes)}");
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"drawn_frames: {string.Join('/', drawn)} of {measured} per engine; drawn_per_s={drawn.Sum() / (seconds * measured / total):F1}"
                )
            );
            var kept = Warmup..;
            Console.WriteLine($"cpu_tick_ms: {Stats([.. tickCpu[kept]])}");
            Console.WriteLine($"cpu_draw_ms: {Stats([.. draw[kept]])}");
            Console.WriteLine($"cpu_flush_ms: {Stats([.. flush[kept]])} max_one={Ms(SpikeWaits.FlushMax):F3}");
            Console.WriteLine($"cpu_map_ms: {Stats([.. map[kept]])} max_one={Ms(SpikeWaits.MapMax):F3}");
            Console.WriteLine($"cpu_update_ms: {Stats([.. update[kept]])} max_one={Ms(SpikeWaits.UpdateMax):F3}");
            Console.WriteLine($"cpu_endframe_ms: {Stats([.. ended[kept]])} max_one={Ms(SpikeWaits.EndMax):F3}");
            Console.WriteLine($"cpu_clear_ms: {Stats([.. cleared[kept]])} max_one={Ms(SpikeWaits.ClearMax):F3}");
            Console.WriteLine($"cpu_wait_ms: {Stats([.. waited[kept]])} max_one={Ms(lead.MaxWaitTicks):F3} waits={lead.Waits}");
            Console.WriteLine($"allocated after warm-up: {bytes.AsSpan(Warmup).ToArray().Sum()} bytes over {measured} ticks");
            return 0;
        }
        finally
        {
            _ = PointsScene.TimeEndPeriod(1);
            backend.Lead = null;
            foreach (var engine in engines)
            {
                engine.Dispose();
            }

            foreach (var surface in surfaces ?? [])
            {
                surface.Dispose();
            }

            lead?.Dispose();
            pool.Dispose();
            foreach (var column in columns)
            {
                column.Dispose();
            }
        }
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static string Stats(List<double> values) =>
        values.Count == 0
            ? "none"
            : string.Create(
                CultureInfo.InvariantCulture,
                $"n={values.Count} p50={PointsScene.Percentile([.. values], 0.5):F3} p95={PointsScene.Percentile([.. values], 0.95):F3} min={values.Min():F3} max={values.Max():F3}"
            );

    private static (double[] Xs, double[] Ys) Points(Random seeded, string kind)
    {
        var at = kind.IndexOf('@', StringComparison.Ordinal);
        var count = at < 0 ? 8_000_000 : (int)double.Parse(kind.AsSpan(at + 1), CultureInfo.InvariantCulture);
        var name = at < 0 ? kind : kind[..at];
        var sigma = name.StartsWith("cluster", StringComparison.Ordinal) ? double.Parse(name.AsSpan(8), CultureInfo.InvariantCulture) : 0;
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

    private static string Clock(DateTime time) =>
        string.Create(CultureInfo.InvariantCulture, $"{time.Hour:D2}:{time.Minute:D2}:{time.Second:D2}.{time.Millisecond:D3}");
}
