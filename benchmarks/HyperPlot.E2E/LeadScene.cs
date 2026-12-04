using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scene of the GPU's lead (design §9 "GPU の先行", Issue #677's spike, row R3b2's Issue #686): one or two engines of
/// 1,920 × 1,080 on one D3D11 backend, one Points layer each (discs of 6 DIPs, opacity 0.6, seed k + 1), drawn in turn each
/// tick, a tick every 16.7 ms or more, the whole view moved by about a hundredth of the side each tick. For the view set at
/// tick f, the latency runs to the time the GPU was seen to finish the first frame of the engine that drew it: the time the
/// frame timer read the frame's query set, which the scene polls about once a millisecond between the ticks. The host
/// "shared" draws each engine's frame and its copy to a <see cref="D3D11SharedSurface"/> in one outermost frame and takes
/// the newest finished copy, as <c>HyperPlotView.Render</c> does.
/// </summary>
/// <remarks>
/// The scene reads the timer through the timer's test hook of every time read and two accessors of private members
/// (the timer's poll, the backend's count of outermost frames), so that the build before row R3b2's change, which has no
/// <see cref="IGpuBackend.FramesInFlight"/>, runs the same scene: a copy of this file in a worktree of that build changes
/// <see cref="Skipped"/> to false and nothing else.
/// </remarks>
internal static class LeadScene
{
    private const int Warmup = 120;
    private const int Capacity = 1 << 16;
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>Runs the scene; returns the exit code.</summary>
    /// <param name="args">The host ("engine" or "shared"), the measured ticks, then each engine's layer as "uniform[@count]" or "cluster:σ[@count]".</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length is < 3 or > 4 || args[0] is not ("engine" or "shared"))
        {
            Console.Error.WriteLine("lead <engine|shared> <ticks> <layer> [<layer>]");
            return 2;
        }

        var shared = args[0] == "shared";
        var measured = int.Parse(args[1], CultureInfo.InvariantCulture);
        var kinds = args[2..].ToArray();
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

            if (shared)
            {
                surfaces = [.. engines.Select(e => new D3D11SharedSurface(backend, e.Width, e.Height))];
            }

            // Let the GPU drain, so that each build starts from an idle queue.
            Thread.Sleep(2000);
            Poll(backend.Timer);
            var doneAt = new long[Capacity];
            var gpuMs = new double[Capacity];
            backend.Timer.TestTimed = time =>
            {
                if (time.Frame < Capacity)
                {
                    (doneAt[time.Frame], gpuMs[time.Frame]) = (Stopwatch.GetTimestamp(), time.Duration.TotalMilliseconds);
                }
            };
            var closedAt = new long[Capacity];
            var drewFrame = new long[total, engineCount];
            var setAt = new long[total, engineCount];
            var (tickCpu, bytes) = (new double[total], new long[total]);
            var skippedCall = new List<double>(measured * engineCount);
            var skipped = new int[engineCount];
            var firstFrame = long.MaxValue;
            var load = MachineLoad.Now();
            var from = DateTime.Now;
            var began = Stopwatch.GetTimestamp();
            for (var f = 0; f < total; f++)
            {
                if (f == Warmup)
                {
                    firstFrame = Frames(backend);
                    D3D11FrameTimer.SpikeOn = true;
                }

                var start = Stopwatch.GetTimestamp();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                for (var k = 0; k < engineCount; k++)
                {
                    engines[k].Views.SetView(Panel, views[f]);
                    setAt[f, k] = Stopwatch.GetTimestamp();
                    var call = Stopwatch.GetTimestamp();
                    var number = Frames(backend);
                    if (surfaces is null)
                    {
                        engines[k].RenderFrame();
                    }
                    else
                    {
                        using (backend.BeginFrame())
                        {
                            engines[k].RenderFrame();
                            if (!Skipped(engines[k]))
                            {
                                surfaces[k].Present(engines[k].Target);
                            }
                        }

                        _ = surfaces[k].TryTakeCompleted(out _);
                    }

                    if (Skipped(engines[k]))
                    {
                        drewFrame[f, k] = -1;
                        if (f >= Warmup)
                        {
                            skipped[k]++;
                            skippedCall.Add(Stopwatch.GetElapsedTime(call).TotalMilliseconds);
                        }

                        continue;
                    }

                    // The engine's outermost frame is the one the call opened: the host's, or the engine's own.
                    drewFrame[f, k] = number;
                    if (number < Capacity)
                    {
                        closedAt[number] = Stopwatch.GetTimestamp();
                    }
                }

                bytes[f] = GC.GetAllocatedBytesForCurrentThread() - allocated;
                tickCpu[f] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

                // Sleep out the tick, polling the frame timer about once a millisecond.
                while (Period - Stopwatch.GetElapsedTime(start) is var left && left > TimeSpan.Zero)
                {
                    if (!NoScenePoll)
                    {
                        Poll(backend.Timer);
                    }

                    Thread.Sleep(left > TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : left);
                }
            }

            D3D11FrameTimer.SpikeOn = false;
            var seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
            var to = DateTime.Now;
            var (others, ownCores) = MachineLoad.CoresSince(load);
            var lastFrame = Frames(backend) - 1;

            // Wait for the GPU to finish every frame, so that the last views get their time too.
            var drained = Stopwatch.StartNew();
            while (drained.Elapsed < TimeSpan.FromSeconds(10) && Enumerable.Range(0, engineCount).Any(k => Pending(k)))
            {
                Poll(backend.Timer);
                Thread.Sleep(1);
            }

            backend.Timer.TestTimed = null;

            bool Pending(int k)
            {
                for (var f = total - 1; f >= 0; f--)
                {
                    if (drewFrame[f, k] >= 0)
                    {
                        return drewFrame[f, k] < Capacity && doneAt[drewFrame[f, k]] == 0;
                    }
                }

                return false;
            }

            // The view of tick f is drawn by the engine's first frame at tick f or later.
            var (latency, ahead) = (new List<double>(), new List<double>());
            var perEngine = new List<double>[engineCount];
            var missing = 0;
            for (var k = 0; k < engineCount; k++)
            {
                perEngine[k] = [];
                for (var f = Warmup; f < total; f++)
                {
                    var g = f;
                    while (g < total && drewFrame[g, k] < 0)
                    {
                        g++;
                    }

                    if (g == total || drewFrame[g, k] >= Capacity || doneAt[drewFrame[g, k]] == 0)
                    {
                        missing++;
                        continue;
                    }

                    var v = drewFrame[g, k];
                    var done = doneAt[v];
                    var ms = Stopwatch.GetElapsedTime(setAt[f, k], done).TotalMilliseconds;
                    latency.Add(ms);
                    perEngine[k].Add(ms);

                    // The frames closed after v by the time the GPU was seen to finish v.
                    var count = 0;
                    for (var w = v + 1; w <= Math.Min(lastFrame, Capacity - 1); w++)
                    {
                        count += closedAt[w] != 0 && closedAt[w] <= done ? 1 : 0;
                    }

                    ahead.Add(count);
                }
            }

            var gpuTimes = new List<double>();
            for (var v = firstFrame; v <= Math.Min(lastFrame, Capacity - 1); v++)
            {
                if (closedAt[v] != 0 && doneAt[v] != 0)
                {
                    gpuTimes.Add(gpuMs[v]);
                }
            }

            var drawn = Enumerable.Range(0, engineCount).Select(k => measured - skipped[k]).ToArray();
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"lead {args[0]} {string.Join(' ', kinds)}: ran {Clock(from)} to {Clock(to)} tick_period_ms={seconds * 1000 / total:F2} other_cores={others:F2} own_cores={ownCores:F2} settled_s={shown.Elapsed.TotalSeconds:F1}"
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
                    $"drawn_ticks: {string.Join('/', drawn)} skipped_ticks: {string.Join('/', skipped)} of {measured} per engine; drawn_per_s={drawn.Sum() / (seconds * measured / total):F1}"
                )
            );
            Console.WriteLine($"cpu_tick_ms: {Stats([.. tickCpu[Warmup..]])}");
            Console.WriteLine($"cpu_skipped_call_ms: {Stats(skippedCall)}");
            Console.WriteLine($"allocated after warm-up: {bytes.AsSpan(Warmup).ToArray().Sum()} bytes over {measured} ticks");
            SpikeReport();
            return 0;
        }
        finally
        {
            _ = PointsScene.TimeEndPeriod(1);
            backend.Timer.TestTimed = null;
            foreach (var engine in engines)
            {
                engine.Dispose();
            }

            foreach (var surface in surfaces ?? [])
            {
                surface.Dispose();
            }

            pool.Dispose();
            foreach (var column in columns)
            {
                column.Dispose();
            }
        }
    }

    private static readonly bool NoScenePoll = Environment.GetEnvironmentVariable("HP704_NOSCENEPOLL") == "1";

    // Spike #704: the GetData calls by caller and query, the Count calls (the tick's read), and the polls at frame close.
    private static void SpikeReport()
    {
        static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        Console.WriteLine($"spike704 mode={D3D11FrameTimer.SpikeMode} scene_poll={(NoScenePoll ? 0 : 1)}");
        var calls = D3D11FrameTimer.SpikeCalls.AsSpan(0, D3D11FrameTimer.SpikeCallsN).ToArray();
        foreach (var group in calls.GroupBy(c => (c.Where, c.Query)).OrderBy(g => g.Key))
        {
            var ms = group.Select(c => Ms(c.Ticks)).ToList();
            var slow = ms.Where(m => m > 0.3).ToList();
            var ok = group.Count(c => c.Result == 0);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"getdata where={group.Key.Where} query={group.Key.Query}: {Stats(ms)} over0.3ms={slow.Count} slow_range={(slow.Count > 0 ? $"{slow.Min():F3}-{slow.Max():F3}" : "-")} s_ok={ok}"));
        }

        var counts = D3D11FrameTimer.SpikeCounts.AsSpan(0, D3D11FrameTimer.SpikeCountsN).ToArray();
        var countMs = counts.Select(c => Ms(c.Ticks)).ToList();
        var slowCounts = countMs.Where(m => m > 0.3).ToList();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"count_call: {Stats(countMs)} over0.3ms={slowCounts.Count} slow_range={(slowCounts.Count > 0 ? $"{slowCounts.Min():F3}-{slowCounts.Max():F3}" : "-")} returned>=2: {counts.Count(c => c.Count >= 2)}"));
        var endMs = D3D11FrameTimer.SpikeEndPolls.AsSpan(0, D3D11FrameTimer.SpikeEndPollsN).ToArray().Select(Ms).ToList();
        var slowEnds = endMs.Where(m => m > 0.3).ToList();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"end_poll: {Stats(endMs)} over0.3ms={slowEnds.Count} slow_range={(slowEnds.Count > 0 ? $"{slowEnds.Min():F3}-{slowEnds.Max():F3}" : "-")}"));
    }

    /// <summary>Returns whether the engine's last frame skipped its tick: never in the build before row R3b2's change.</summary>
    private static bool Skipped(PlotEngine engine) => engine.LastFrameSkipped;

    /// <summary>Reads every query set that is ready, without waiting (the frame timer's own poll).</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Poll")]
    private static extern void Poll(D3D11FrameTimer timer);

    /// <summary>The backend's count of outermost frames opened: the number the next one takes.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_frames")]
    private static extern ref long FramesField(D3D11Backend backend);

    private static long Frames(D3D11Backend backend) => FramesField(backend);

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
