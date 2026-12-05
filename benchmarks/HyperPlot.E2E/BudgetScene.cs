using System.Diagnostics;
using System.Globalization;
using System.Text;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.DataPath;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scenes of row R3b2's fifth part (Issue #627, design §9 "重なりと予算（行 R3b2）"), on a <see cref="PlotEngine"/> at
/// 1,920 × 1,080 on the hardware, a frame every 16.7 ms or more. "full": a Points layer of the density scene's seeded
/// uniform <see cref="float"/> points mapped from files, at the whole view, past the budget: once the pages that fit are on
/// the GPU, 600 frames are recorded and not drawn (two views a millionth of the side apart, so that each frame records),
/// for the time of a frame whose budget is full. "two": two Auto layers of 13,107,200 uniform points each (200 pages,
/// 157,286,400 bytes, 150 MiB) at the whole view, 1-DIP markers and a threshold of 2e7 points, so that only the budget's
/// sum decides: the frames until none is provisional, and which layer draws a density. "fill" (Issue #682): the same Points
/// layer as "full", drawn: the frames from the index's full snapshot until none is provisional.
/// </summary>
internal static class BudgetScene
{
    private const int Warmup = 120;
    private const int Measured = 600;

    // Issue #697: the frames of the filled whole view drawn, and as many recorded and not drawn.
    private const int Steady = 300;
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(10);
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>Runs a scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">"full", the folder of the data files, the count, and a file for one row a measured frame, if any; or "two".</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        const string Usage =
            "budget full <dir> <count> | budget fill <dir> <count> [frame file] | budget two | budget figure <raw|dense> <dir> [frame file] [count of dense, 1e8 by default] [plots, 4 by default] | budget engines <count> <move|still> [frame file]";
        TickTimer.Begin();
        try
        {
            return args.Length switch
            {
                >= 3 when args[0] == "full" => Full(
                    args[1],
                    (long)double.Parse(args[2], CultureInfo.InvariantCulture),
                    args.Length > 3 ? args[3] : null
                ),
                >= 3 when args[0] == "fill" => Fill(
                    args[1],
                    (long)double.Parse(args[2], CultureInfo.InvariantCulture),
                    args.Length > 3 ? args[3] : null
                ),
                >= 1 when args[0] == "two" => Two(),
                >= 3 when args[0] == "figure" && args[1] is "raw" or "dense" => FigureFrames(
                    args[1] == "dense",
                    args[2],
                    args.Length > 3 && args[3].Length > 0 ? args[3] : null,
                    args.Length > 4 ? (long)double.Parse(args[4], CultureInfo.InvariantCulture) : 100_000_000,
                    args.Length > 5 ? int.Parse(args[5], CultureInfo.InvariantCulture) : 4
                ),
                >= 3 when args[0] == "engines" && args[2] is "move" or "still" => Engines(
                    int.Parse(args[1], CultureInfo.InvariantCulture),
                    args[2] == "move",
                    args.Length > 3 ? args[3] : null
                ),
                _ => Fail(Usage),
            };
        }
        finally
        {
            _ = TickTimer.Report();
            TickTimer.End();
        }
    }

    private static int Fail(string usage)
    {
        Console.Error.WriteLine(usage);
        return 2;
    }

    /// <summary>
    /// The fill of the whole view of a Points layer past the budget (design §9, Issue #682): once the index has published
    /// its last full snapshot, the frames until one finds every page it asks for on the GPU and is not provisional, with the
    /// bytes sent and the reads in flight a frame, and the time of the pages' start of a frame, which looks at every read,
    /// during the fill and over 300 frames after it.
    /// </summary>
    private static int Fill(string directory, long count, string? frameFile)
    {
        _ = Directory.CreateDirectory(directory);
        var made = Stopwatch.StartNew();
        var (xPath, yPath, written) = DensityScene.Ensure(directory, count, "uniform");
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"files: {xPath} and {yPath}, seed {DensityScene.Seed}, {(written ? $"written now in {made.Elapsed.TotalSeconds:F1} s" : "kept")}"
            )
        );
        using var x = Column.MapFile<float>(xPath);
        using var y = Column.MapFile<float>(yPath);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        var plot = Plot.Create(table)
            .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Points))
            .ScaleX(Scale.Linear().WithDomain(0, PointFiles.Side))
            .ScaleY(Scale.Linear().WithDomain(0, PointFiles.Side))
            .Build();
        using var inner = D3D11Backend.Create();
        var backend = new PointsScene.CountingBackend(inner);
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        try
        {
            _ = DensityScene.Warm(inner);
            using var engine = new PlotEngine(backend, 1920, 1080, 1, pool);
            engine.SetPlot(plot);
            var shown = Stopwatch.StartNew();
            var cache = backend.Images;
            var pages = cache.Points;

            // Until the index publishes its last full snapshot, the one the pages are read from to the end: the fill is
            // counted from the frame after it (the index completes a few frames later).
            var built = 0;
            while (!Final(engine))
            {
                if (shown.Elapsed > Deadline)
                {
                    Console.Error.WriteLine("fill: the index did not publish its last snapshot before the deadline");
                    return 1;
                }

                _ = Frame(engine, null);
                built++;
            }

            var builtAt = shown.Elapsed;
            var load = MachineLoad.Now();
            var rows = new List<string>();
            var (cpu, begin, sent) = (new List<double>(), new List<double>(), 0L);
            var filling = Stopwatch.StartNew();
            var frames = 0;

            // Issue #697: the reads withdrawn and the pages read and let go of unsent over the fill.
            var reads = (pages.WithdrawnUnasked, pages.WithdrawnForRoom, pages.LetGoUnsent);

            // Until a frame finds every page it asks for on the GPU and is not provisional.
            while (frames == 0 || engine.IsProvisional || pages.MissedThisFrame > 0)
            {
                if (filling.Elapsed > Deadline)
                {
                    Console.Error.WriteLine($"fill: still provisional {frames} frames after the index completed");
                    return 1;
                }

                var at = DateTime.Now;
                var (time, bytes) = Frame(engine, null);
                frames++;
                var beginUs = pages.BeginTicks * 1e6 / Stopwatch.Frequency;
                cpu.Add(time);
                begin.Add(beginUs);
                sent += cache.BytesThisTick;
                var plan = engine.Plan!;
                rows.Add(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{frames},{at:HH:mm:ss.fff},{time:F3},{beginUs:F2},{cache.BytesThisTick},{pages.PagesInUse},{pages.ReadsInUse},{pages.BytesInUse},{(engine.IsProvisional ? 1 : 0)},{bytes},{backend.Runs},{backend.Points},{Ms(plan.ScanTicks):F3},{Ms(plan.RecordTicks):F3},{Ms(backend.DrawTicks):F3},{Ms(backend.EndTicks):F3},{pages.WithdrawnUnasked - reads.WithdrawnUnasked},{pages.WithdrawnForRoom - reads.WithdrawnForRoom},{pages.LetGoUnsent - reads.LetGoUnsent}"
                    )
                );
            }

            var filled = filling.Elapsed;
            var (others, own) = MachineLoad.CoresSince(load);
            var withdrawn = (
                pages.WithdrawnUnasked - reads.WithdrawnUnasked,
                pages.WithdrawnForRoom - reads.WithdrawnForRoom,
                pages.LetGoUnsent - reads.LetGoUnsent
            );
            var settled = new List<double>();
            for (var f = 0; f < 300; f++)
            {
                _ = Frame(engine, null);
                settled.Add(pages.BeginTicks * 1e6 / Stopwatch.Frequency);
            }

            // Issue #697: the frame that draws every page of the whole view, once filled: 300 frames drawn and 300 recorded
            // and not drawn, each at a view moved by a millionth of the side every other frame, so that each records; the
            // stages (the scan, the recording, the backend's drawing, the close of the frame), the draw calls, and the GPU time.
            var nudge = PointFiles.Side * 1e-6;
            var view = new PanelView2D(ViewRange.FromValues(0, PointFiles.Side), ViewRange.FromValues(0, PointFiles.Side));
            var other = new PanelView2D(ViewRange.FromValues(nudge, PointFiles.Side + nudge), ViewRange.FromValues(0, PointFiles.Side));
            var first = inner.FramesBegun;
            var timed = new double[(2 * Steady) + 16];
            Array.Fill(timed, double.NaN);
            inner.Timer.TestTimed = time =>
            {
                var at = time.Frame - first;
                if (at >= 0 && at < timed.Length)
                {
                    timed[at] = time.Duration.TotalMilliseconds;
                }
            };
            var stages = new List<string>(2 * Steady);
            var (drawn, recorded, numbers) = (new double[Steady], new double[Steady], new long[Steady]);
            var (scanMs, recordMs, drawMs, endMs, runsDrawn) = (new double[Steady], new double[Steady], new double[Steady], new double[Steady], 0);
            var steadyLoad = MachineLoad.Now();
            for (var f = 0; f < 2 * Steady; f++)
            {
                backend.Skips = f >= Steady;
                var number = inner.FramesBegun - first;
                var (time, bytes) = Frame(engine, f % 2 == 0 ? other : view);
                var plan = engine.Plan!;
                stages.Add(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{f},{(backend.Skips ? "record" : "draw")},{time:F3},{Ms(plan.ScanTicks):F3},{Ms(plan.RecordTicks):F3},{Ms(backend.DrawTicks):F3},{Ms(backend.EndTicks):F3},{backend.Runs},{backend.Points},{bytes}"
                    )
                );
                if (f < Steady)
                {
                    (drawn[f], numbers[f], scanMs[f], recordMs[f], drawMs[f], endMs[f], runsDrawn) = (
                        time,
                        number,
                        Ms(plan.ScanTicks),
                        Ms(plan.RecordTicks),
                        Ms(backend.DrawTicks),
                        Ms(backend.EndTicks),
                        backend.Runs
                    );
                }
                else
                {
                    recorded[f - Steady] = time;
                }
            }

            backend.Skips = false;
            var (steadyOthers, steadyOwn) = MachineLoad.CoresSince(steadyLoad);
            inner.Timer.TestTimed = null;
            var gpu = numbers.Select(n => timed[n]).Where(double.IsFinite).ToArray();
            if (frameFile is not null)
            {
                File.WriteAllLines(
                    frameFile,
                    [
                        "frame,time,cpu_ms,begin_us,sent_bytes,pages,reads,page_bytes,provisional,bytes,runs,points,scan_ms,record_ms,draw_ms,end_ms,withdrawn_unasked,withdrawn_for_room,let_go_unsent",
                        .. rows,
                    ]
                );
                File.WriteAllLines(frameFile + ".steady.csv", ["frame,form,cpu_ms,scan_ms,record_ms,draw_ms,end_ms,runs,points,bytes", .. stages]);
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"fill steady: {runsDrawn} draw calls a frame; drawn cpu p50={PointsScene.Percentile(drawn, 0.5):F3} p95={PointsScene.Percentile(drawn, 0.95):F3} max={drawn.Max():F3} ms (scan p50={PointsScene.Percentile(scanMs, 0.5):F3}, record p50={PointsScene.Percentile(recordMs, 0.5):F3}, backend draw p50={PointsScene.Percentile(drawMs, 0.5):F3}, close p50={PointsScene.Percentile(endMs, 0.5):F3} ms); gpu frames={gpu.Length} p50={(gpu.Length == 0 ? double.NaN : PointsScene.Percentile(gpu, 0.5)):F3} p95={(gpu.Length == 0 ? double.NaN : PointsScene.Percentile(gpu, 0.95)):F3} ms; recorded not drawn cpu p50={PointsScene.Percentile(recorded, 0.5):F3} p95={PointsScene.Percentile(recorded, 0.95):F3} ms; other processes' cores {steadyOthers:F2}, this process's {steadyOwn:F2}"
                )
            );
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"fill reads: withdrawn as not asked again {withdrawn.Item1}, withdrawn for room {withdrawn.Item2}, pages read and let go of unsent {withdrawn.Item3}"
                )
            );

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"fill: last snapshot after {builtAt.TotalSeconds:F1} s, {built} frames; filled in {frames} frames, {filled.TotalSeconds:F2} s; pages {pages.PagesInUse} ({pages.BytesInUse} bytes of a budget of {cache.Budget}), points fraction {engine.PointFraction:F6}; sent {sent} bytes, {sent / (double)frames:F0} a frame; cpu p50={PointsScene.Percentile([.. cpu], 0.5):F3} p95={PointsScene.Percentile([.. cpu], 0.95):F3} max={cpu.Max():F3} ms; pages' start of a frame filling p50={PointsScene.Percentile([.. begin], 0.5):F2} p95={PointsScene.Percentile([.. begin], 0.95):F2} max={begin.Max():F2} us, settled p50={PointsScene.Percentile([.. settled], 0.5):F2} p95={PointsScene.Percentile([.. settled], 0.95):F2} max={settled.Max():F2} us; other processes' cores {others:F2}, this process's {own:F2}"
                )
            );
            return 0;
        }
        finally
        {
            pool.Dispose();
        }
    }

    // Whether the first layer's index has published its last full snapshot: full and not provisional.
    private static bool Final(PlotEngine engine)
    {
        if (engine.Plan?.Layers is not { Count: > 0 } layers || layers[0] is not IndexedPointPlan { SpatialIndex: { } index })
        {
            return false;
        }

        var snapshot = index.Acquire();
        try
        {
            return snapshot.Stage == SpatialStage.Full && !snapshot.IsProvisional;
        }
        finally
        {
            snapshot.Release();
        }
    }

    /// <summary>The full-budget frame (design §9 "予算が満ちたフレーム"): the frames of a Points layer past the budget, recorded and not drawn.</summary>
    private static int Full(string directory, long count, string? frameFile)
    {
        _ = Directory.CreateDirectory(directory);
        var made = Stopwatch.StartNew();
        var (xPath, yPath, written) = DensityScene.Ensure(directory, count, "uniform");
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"files: {xPath} and {yPath}, seed {DensityScene.Seed}, {(written ? $"written now in {made.Elapsed.TotalSeconds:F1} s" : "kept")}"
            )
        );
        using var x = Column.MapFile<float>(xPath);
        using var y = Column.MapFile<float>(yPath);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        var plot = Plot.Create(table)
            .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Points))
            .ScaleX(Scale.Linear().WithDomain(0, PointFiles.Side))
            .ScaleY(Scale.Linear().WithDomain(0, PointFiles.Side))
            .Build();
        using var inner = D3D11Backend.Create();
        var backend = new PointsScene.CountingBackend(inner);
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        try
        {
            _ = DensityScene.Warm(inner);
            using var engine = new PlotEngine(backend, 1920, 1080, 1, pool);
            var view = new PanelView2D(ViewRange.FromValues(0, PointFiles.Side), ViewRange.FromValues(0, PointFiles.Side));
            var nudge = PointFiles.Side * 1e-6;
            var other = new PanelView2D(ViewRange.FromValues(nudge, PointFiles.Side + nudge), ViewRange.FromValues(0, PointFiles.Side));
            engine.SetPlot(plot);
            var shown = Stopwatch.StartNew();
            var pages = backend.Images.Points;

            // Until the index has its full snapshot and the pages that fit stay the same for 60 frames.
            var (steady, last, frames) = (0, -1, 0);
            while (steady < 60)
            {
                if (shown.Elapsed > Deadline)
                {
                    Console.Error.WriteLine("full: the pages did not settle before the deadline");
                    return 1;
                }

                _ = Frame(engine, null);
                frames++;
                var part = engine.Plan?.Layers is { Count: > 0 } layers ? layers[0] as IndexedPointPlan : null;
                var full = part?.SpatialIndex is { IsComplete: true };
                steady = full && pages.PagesInUse == last ? steady + 1 : 0;
                last = pages.PagesInUse;
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"settled: {shown.Elapsed.TotalSeconds:F1} s, {frames} frames; pages {pages.PagesInUse} ({pages.BytesInUse} bytes of a budget of {backend.Images.Budget})"
                )
            );
            var load = MachineLoad.Now();
            var (cpu, scan, searches, missed) = (new List<double>(), new List<double>(), new List<int>(), new List<int>());
            var (fullFrames, allocated) = (0, 0L);
            var rows = new List<string>(Measured);
            backend.Skips = true;
            for (var f = 0; f < Warmup + Measured; f++)
            {
                var collections = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
                var at = DateTime.Now;
                var (time, bytes) = Frame(engine, f % 2 == 0 ? other : view);
                if (f < Warmup)
                {
                    continue;
                }

                // One row a frame: its time of day, its CPU time, the scan, the recording of the layers, the extraction,
                // the rest of the frame, the collections of each generation during it, and its bytes.
                var plan = engine.Plan!;
                var (scanMs, recordMs, extractMs) = (Ms(plan.ScanTicks), Ms(plan.RecordTicks), Ms(plan.ExtractTicks));
                rows.Add(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{f - Warmup},{at:HH:mm:ss.fff},{time:F3},{scanMs:F3},{recordMs:F3},{extractMs:F3},{time - scanMs - recordMs - extractMs:F3},{GC.CollectionCount(0) - collections.Item1},{GC.CollectionCount(1) - collections.Item2},{GC.CollectionCount(2) - collections.Item3},{bytes}"
                    )
                );

                cpu.Add(time);
                scan.Add(engine.Plan!.ScanTicks * 1000.0 / Stopwatch.Frequency);
                searches.Add(pages.SearchesThisFrame);
                missed.Add(pages.MissedThisFrame);
                fullFrames += backend.Images.FullThisFrame ? 1 : 0;
                allocated += bytes;
            }

            backend.Skips = false;
            var (others, own) = MachineLoad.CoresSince(load);
            if (frameFile is not null)
            {
                File.WriteAllLines(frameFile, ["frame,time,cpu_ms,scan_ms,record_ms,extract_ms,rest_ms,gen0,gen1,gen2,bytes", .. rows]);
            }

            var records = rows.Select(r => double.Parse(r.Split(',')[4], CultureInfo.InvariantCulture)).ToArray();
            var times = cpu.ToArray();
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"full frames: frames={times.Length} cpu p50={PointsScene.Percentile(times, 0.5):F3} p95={PointsScene.Percentile(times, 0.95):F3} max={times.Max():F3} ms; scan p50={PointsScene.Percentile([.. scan], 0.5):F3} ms; record p50={PointsScene.Percentile(records, 0.5):F3} p95={PointsScene.Percentile(records, 0.95):F3} max={records.Max():F3} ms; requests that missed a page p50={PointsScene.Percentile([.. missed.Select(m => (double)m)], 0.5):F0}; searches a frame p50={PointsScene.Percentile([.. searches.Select(s => (double)s)], 0.5):F0} max={searches.Max()}; frames known full {fullFrames}; allocated {allocated} bytes; pages {pages.PagesInUse}; other processes' cores {others:F2}, this process's {own:F2}"
                )
            );
            return 0;
        }
        finally
        {
            pool.Dispose();
        }
    }

    /// <summary>Two Auto layers of 150 MiB each, whose sum passes the budget (design §9 "予算"): the switch and the end of the provisional frames.</summary>
    private static int Two()
    {
        const int Count = 200 * PointPages.PagePoints;
        var builder = DataTable.Create();
        var columns = new List<IDisposable>();
        for (var layer = 0; layer < 2; layer++)
        {
            var random = new Random(627 + layer);
            var (xs, ys) = (new float[Count], new float[Count]);
            for (var i = 0; i < Count; i++)
            {
                (xs[i], ys[i]) = ((float)random.NextDouble(), (float)random.NextDouble());
            }

            var (x, y) = (Column.Wrap(xs), Column.Wrap(ys));
            columns.Add(x);
            columns.Add(y);
            builder = builder.Add($"x{layer}", x).Add($"y{layer}", y);
        }

        var table = builder.Build();
        var plot = Plot.Create(table)
            .Point(table.Col<float>("x0"), table.Col<float>("y0"), p => p.Size(1).Density(threshold: 20_000_000))
            .Point(table.Col<float>("x1"), table.Col<float>("y1"), p => p.Size(1).Density(threshold: 20_000_000))
            .ScaleX(Scale.Linear().WithDomain(0, 1))
            .ScaleY(Scale.Linear().WithDomain(0, 1))
            .Build();
        using var inner = D3D11Backend.Create();
        var backend = new PointsScene.CountingBackend(inner);
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        try
        {
            _ = DensityScene.Warm(inner);
            using var engine = new PlotEngine(backend, 1920, 1080, 1, pool);
            var shown = Stopwatch.StartNew();
            engine.SetPlot(plot);
            var (frames, settled, provisional) = (0, -1.0, 0);
            var (cpu, allocated) = (new List<double>(), 0L);
            while (shown.Elapsed < Deadline)
            {
                var (time, bytes) = Frame(engine, null);
                frames++;
                cpu.Add(time);
                allocated += bytes;
                provisional += engine.IsProvisional ? 1 : 0;
                if (
                    !engine.IsProvisional
                    && engine.Plan!.Layers.Count == 2
                    && engine.Plan.Layers[0] is IndexedPointPlan { SpatialIndex.IsComplete: true }
                )
                {
                    settled = shown.Elapsed.TotalSeconds;
                    break;
                }
            }

            var plan = engine.Plan!;
            var (a, b) = ((IndexedPointPlan)plan.Layers[0], (IndexedPointPlan)plan.Layers[1]);
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"two: {(settled < 0 ? "still provisional at the deadline" : $"not provisional after {settled:F2} s")}, {frames} frames ({provisional} provisional); layer 0 needs {a.Switch.Needed} bytes and draws {(a.DrewDensity ? "a density" : "raw points")}, layer 1 needs {b.Switch.Needed} bytes and draws {(b.DrewDensity ? "a density" : "raw points")}; predicted times {a.Switch.LastTime:F2} and {b.Switch.LastTime:F2} ms, counts {a.Switch.LastCount} and {b.Switch.LastCount}; the sum left {plan.Budget.LastSum} bytes of {backend.Images.Budget}; pages {backend.Images.Points.PagesInUse}, tiles' slots {backend.Images.SlotsInUse}; cpu p50={PointsScene.Percentile([.. cpu], 0.5):F3} max={cpu.Max():F3} ms; allocated {allocated} bytes"
                )
            );
            return settled < 0 ? 1 : 0;
        }
        finally
        {
            pool.Dispose();
            foreach (var column in columns)
            {
                column.Dispose();
            }
        }
    }

    /// <summary>
    /// The frames of a figure whose plots but one do not change (Issue #636, design §9 "変わらないプロットの記録し直し"): a
    /// 2 × 2 figure of four plots, each a point layer; plot 0's view moves a millionth of its side each frame, so that each
    /// frame records it, and the other three do not change. "raw": four Points layers of 4,000,000 seeded uniform points of
    /// their own (62 pages each, within the budget together). "dense": four Auto layers over the same uniform points of the
    /// density scene's files (1e8 by default), which draw densities. Once every index is complete and the frames are not provisional for
    /// 60 frames, 600 frames are recorded and not drawn; the CPU time of a frame, and the scan and the recording of plot 0 and
    /// of the three others, those of the frames they recorded.
    /// </summary>
    private static int FigureFrames(bool dense, string directory, string? frameFile, long denseCount, int plotCount)
    {
        var columns = new List<IDisposable>();
        var plots = new PlotSpec[plotCount];
        double side;
        if (dense)
        {
            _ = Directory.CreateDirectory(directory);
            var (xPath, yPath, written) = DensityScene.Ensure(directory, denseCount, "uniform");
            Console.WriteLine($"files: {xPath} and {yPath}, {(written ? "written now" : "kept")}");
            var (x, y) = (Column.MapFile<float>(xPath), Column.MapFile<float>(yPath));
            columns.Add(x);
            columns.Add(y);
            var table = DataTable.Create().Add("x", x).Add("y", y).Build();
            side = PointFiles.Side;
            for (var k = 0; k < plots.Length; k++)
            {
                plots[k] = Plot.Create(table)
                    .Point(table.Col<float>("x"), table.Col<float>("y"))
                    .ScaleX(Scale.Linear().WithDomain(0, side))
                    .ScaleY(Scale.Linear().WithDomain(0, side))
                    .Build();
            }
        }
        else
        {
            const int Count = 4_000_000;
            side = 1;
            for (var k = 0; k < plots.Length; k++)
            {
                var random = new Random(636 + k);
                var (xs, ys) = (new float[Count], new float[Count]);
                for (var i = 0; i < Count; i++)
                {
                    (xs[i], ys[i]) = ((float)random.NextDouble(), (float)random.NextDouble());
                }

                var (x, y) = (Column.Wrap(xs), Column.Wrap(ys));
                columns.Add(x);
                columns.Add(y);
                var table = DataTable.Create().Add("x", x).Add("y", y).Build();
                plots[k] = Plot.Create(table)
                    .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Points))
                    .ScaleX(Scale.Linear().WithDomain(0, 1))
                    .ScaleY(Scale.Linear().WithDomain(0, 1))
                    .Build();
            }
        }

        using var inner = D3D11Backend.Create();
        var backend = new PointsScene.CountingBackend(inner);
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        try
        {
            _ = DensityScene.Warm(inner);
            using var engine = new PlotEngine(backend, 1920, 1080, 1, pool);
            engine.SetFigure(Figure.Concat(Math.Min(2, plotCount), plots));
            var view = new PanelView2D(ViewRange.FromValues(0, side), ViewRange.FromValues(0, side));
            var nudge = side * 1e-6;
            var other = new PanelView2D(ViewRange.FromValues(nudge, side + nudge), ViewRange.FromValues(0, side));
            var shown = Stopwatch.StartNew();
            var (steady, frames) = (0, 0);
            while (steady < 60)
            {
                if (shown.Elapsed > Deadline)
                {
                    Console.Error.WriteLine("figure: the frames did not settle before the deadline");
                    return 1;
                }

                _ = Frame(engine, null);
                frames++;
                var plans = engine.Figure!.Plans;
                var complete = plans.All(plan =>
                    plan.Layers is { Count: > 0 } layers && layers[0] is IndexedPointPlan { SpatialIndex.IsComplete: true }
                );
                steady = complete && !engine.IsProvisional ? steady + 1 : 0;
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"settled: {shown.Elapsed.TotalSeconds:F1} s, {frames} frames; pages {backend.Images.Points.PagesInUse}, tiles' slots {backend.Images.SlotsInUse}, bytes {backend.Images.BytesInUse} of {backend.Images.Budget}"
                )
            );
            var load = MachineLoad.Now();
            var (cpu, first, rest, recorded, allocated) = (new List<double>(), new List<double>(), new List<double>(), 0, 0L);
            var rows = new List<string>(Measured);
            var figurePlans = engine.Figure!.Plans;
            var counts = new int[figurePlans.Count];
            backend.Skips = true;
            for (var f = 0; f < Warmup + Measured; f++)
            {
                for (var k = 0; k < counts.Length; k++)
                {
                    counts[k] = figurePlans[k].Recordings;
                }

                var at = DateTime.Now;
                engine.Views.SetView(Panel, f % 2 == 0 ? other : view);
                var (time, bytes) = Frame(engine, null);
                if (f < Warmup)
                {
                    continue;
                }

                // Plot 0's scan and recording, and those of the plots that do not change, summed over the ones that recorded.
                var plan = figurePlans[0];
                var own = Ms(plan.ScanTicks) + Ms(plan.RecordTicks);
                var (others, again) = (0.0, 0);
                for (var k = 1; k < counts.Length; k++)
                {
                    if (figurePlans[k].Recordings != counts[k])
                    {
                        others += Ms(figurePlans[k].ScanTicks) + Ms(figurePlans[k].RecordTicks);
                        again++;
                    }
                }

                rows.Add(
                    string.Create(CultureInfo.InvariantCulture, $"{f - Warmup},{at:HH:mm:ss.fff},{time:F3},{own:F3},{others:F3},{again},{bytes}")
                );
                cpu.Add(time);
                first.Add(own);
                rest.Add(others);
                recorded += again;
                allocated += bytes;
            }

            backend.Skips = false;
            var (otherCores, ownCores) = MachineLoad.CoresSince(load);
            if (frameFile is not null)
            {
                File.WriteAllLines(frameFile, ["frame,time,cpu_ms,plot0_scan_record_ms,others_scan_record_ms,others_recorded,bytes", .. rows]);
            }

            var times = cpu.ToArray();
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"figure {(dense ? "dense" : "raw")}: frames={times.Length} cpu p50={PointsScene.Percentile(times, 0.5):F3} p95={PointsScene.Percentile(times, 0.95):F3} max={times.Max():F3} ms; plot 0 scan+record p50={PointsScene.Percentile([.. first], 0.5):F3} ms; the other plots' scan+record a frame p50={PointsScene.Percentile([.. rest], 0.5):F3} p95={PointsScene.Percentile([.. rest], 0.95):F3} ms; recordings of the other plots {recorded} in {times.Length} frames; allocated {allocated} bytes; other processes' cores {otherCores:F2}, this process's {ownCores:F2}"
                )
            );
            return 0;
        }
        finally
        {
            pool.Dispose();
            foreach (var column in columns)
            {
                column.Dispose();
            }
        }
    }

    /// <summary>
    /// The ticks of engines that share one backend's cache (Issue #664, design §5.5.2 "キャッシュを分け合う計画", §9): one or
    /// two engines of 1,920 × 1,080, each a Points layer of 4,000,000 seeded uniform points of its own (62 pages each,
    /// within the budget together), drawn in turn each tick. "move": engine 0's view moves a millionth of its side each
    /// tick, so that it records, and the others do not change; "still": no view moves, so that every engine keeps its
    /// list. Once every index is complete and no tick is provisional for 60 ticks, 600 ticks after 120 of warm-up are
    /// recorded and not drawn: the CPU time of each engine's frame and of the tick, and of each engine's keep of its list
    /// and the budget's choice in its frame.
    /// </summary>
    private static int Engines(int count, bool move, string? frameFile)
    {
        const int Count = 4_000_000;
        var columns = new List<IDisposable>();
        var plots = new PlotSpec[count];
        for (var k = 0; k < count; k++)
        {
            var random = new Random(664 + k);
            var (xs, ys) = (new float[Count], new float[Count]);
            for (var i = 0; i < Count; i++)
            {
                (xs[i], ys[i]) = ((float)random.NextDouble(), (float)random.NextDouble());
            }

            var (x, y) = (Column.Wrap(xs), Column.Wrap(ys));
            columns.Add(x);
            columns.Add(y);
            var table = DataTable.Create().Add("x", x).Add("y", y).Build();
            plots[k] = Plot.Create(table)
                .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Points))
                .ScaleX(Scale.Linear().WithDomain(0, 1))
                .ScaleY(Scale.Linear().WithDomain(0, 1))
                .Build();
        }

        using var inner = D3D11Backend.Create();
        var backend = new PointsScene.CountingBackend(inner);
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        var engines = new List<PlotEngine>(count);
        try
        {
            _ = DensityScene.Warm(inner);
            for (var k = 0; k < count; k++)
            {
                engines.Add(new PlotEngine(backend, 1920, 1080, 1, pool));
                engines[k].SetPlot(plots[k]);
            }

            var view = new PanelView2D(ViewRange.FromValues(0, 1), ViewRange.FromValues(0, 1));
            var other = new PanelView2D(ViewRange.FromValues(1e-6, 1 + 1e-6), ViewRange.FromValues(0, 1));
            var stages = new Stage[count];
            var shown = Stopwatch.StartNew();
            var (steady, frames) = (0, 0);
            while (steady < 60)
            {
                if (shown.Elapsed > Deadline)
                {
                    Console.Error.WriteLine("engines: the ticks did not settle before the deadline");
                    return 1;
                }

                Tick(engines, null, stages);
                frames++;
                var settled = engines.All(engine =>
                    !engine.IsProvisional
                    && engine.Plan?.Layers is { Count: > 0 } layers
                    && layers[0] is IndexedPointPlan { SpatialIndex.IsComplete: true }
                );
                steady = settled ? steady + 1 : 0;
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"settled: {shown.Elapsed.TotalSeconds:F1} s, {frames} ticks; pages {backend.Images.Points.PagesInUse}, bytes {backend.Images.BytesInUse} of {backend.Images.Budget}, cache frame {backend.Images.Frame}"
                )
            );
            var load = MachineLoad.Now();
            var (tick, own, keep, decide) = (new List<double>(), new List<double>[count], new List<double>[count], new List<double>[count]);
            for (var k = 0; k < count; k++)
            {
                (own[k], keep[k], decide[k]) = (new List<double>(), new List<double>(), new List<double>());
            }

            var (recorded, allocated, provisional, firstFrame) = (new int[count], 0L, 0, backend.Images.Frame);
            var rows = new List<string>(Measured);
            backend.Skips = true;
            for (var f = 0; f < Warmup + Measured; f++)
            {
                var at = DateTime.Now;
                if (f == Warmup)
                {
                    firstFrame = backend.Images.Frame;
                }

                var total = Tick(engines, move ? (f % 2 == 0 ? other : view) : null, stages);
                if (f < Warmup)
                {
                    continue;
                }

                var row = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"{f - Warmup},{at:HH:mm:ss.fff},{total:F3}"));
                for (var k = 0; k < count; k++)
                {
                    var stage = stages[k];
                    recorded[k] += stage.Recorded ? 1 : 0;
                    own[k].Add(stage.Cpu);
                    keep[k].Add(stage.Keep);
                    decide[k].Add(stage.Decide);
                    allocated += stage.Bytes;
                    provisional += engines[k].IsProvisional ? 1 : 0;
                    _ = row.Append(
                        CultureInfo.InvariantCulture,
                        $",{stage.Cpu:F3},{(stage.Recorded ? 1 : 0)},{stage.Scan:F4},{stage.Record:F4},{stage.Decide:F4},{stage.Keep:F4},{stage.Rest:F4},{stage.Staged},{stage.Gen0},{stage.Gen1},{stage.Gen2},{stage.Bytes}"
                    );
                }

                tick.Add(total);
                rows.Add(row.ToString());
            }

            backend.Skips = false;
            var (otherCores, ownCores) = MachineLoad.CoresSince(load);
            if (frameFile is not null)
            {
                var header =
                    "tick,time,tick_cpu_ms"
                    + string.Concat(
                        Enumerable
                            .Range(0, count)
                            .Select(k =>
                                $",cpu{k}_ms,recorded{k},scan{k}_ms,record{k}_ms,decide{k}_ms,keep{k}_ms,rest{k}_ms,staged{k},gen0_{k},gen1_{k},gen2_{k},bytes{k}"
                            )
                    );
                File.WriteAllLines(frameFile, [header, .. rows]);
            }

            var text = new StringBuilder(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"engines {count} {(move ? "move" : "still")}: ticks={tick.Count} tick cpu p50={PointsScene.Percentile([.. tick], 0.5):F3} p95={PointsScene.Percentile([.. tick], 0.95):F3} max={tick.Max():F3} ms; cache frames {backend.Images.Frame - firstFrame} in {Measured} ticks"
                )
            );
            for (var k = 0; k < count; k++)
            {
                _ = text.Append(
                    CultureInfo.InvariantCulture,
                    $"; engine {k}: cpu p50={PointsScene.Percentile([.. own[k]], 0.5):F3} p95={PointsScene.Percentile([.. own[k]], 0.95):F3} ms, keep p50={PointsScene.Percentile([.. keep[k]], 0.5):F4} p95={PointsScene.Percentile([.. keep[k]], 0.95):F4} ms, choice p50={PointsScene.Percentile([.. decide[k]], 0.5):F4} ms, recorded {recorded[k]}"
                );
            }

            _ = text.Append(
                CultureInfo.InvariantCulture,
                $"; provisional frames {provisional}; allocated {allocated} bytes; other processes' cores {otherCores:F2}, this process's {ownCores:F2}"
            );
            Console.WriteLine(text.ToString());

            // The slowest tick's row, stage by stage (the header of the frame file names the columns).
            Console.WriteLine($"slowest tick: {rows[tick.IndexOf(tick.Max())]}");
            return 0;
        }
        finally
        {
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

    /// <summary>The keep of a plot alone's list in its last frame, in ms (Issue #664).</summary>
    private static double KeepMs(PlotPlan plan) => Ms(plan.KeepTicks);

    /// <summary>
    /// Draws one tick of engines in turn, at a view of engine 0 if one is given, and paces it to the period; returns the
    /// tick's CPU time in ms, and each engine's stages.
    /// </summary>
    private static double Tick(List<PlotEngine> engines, PanelView2D? view, Stage[] stages)
    {
        var start = Stopwatch.GetTimestamp();
        if (view is { } next)
        {
            engines[0].Views.SetView(Panel, next);
        }

        for (var k = 0; k < engines.Count; k++)
        {
            // Each engine's stages are read right after its frame: the budget is the cache's, so the next engine's frame
            // writes its choice's time over this one's.
            var plan = engines[k].Plan!;
            var recordings = plan.Recordings;
            var collections = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
            var begun = Stopwatch.GetTimestamp();
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            engines[k].RenderFrame();
            var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            var frame = Stopwatch.GetElapsedTime(begun).TotalMilliseconds;
            var recorded = plan.Recordings != recordings;
            stages[k] = new Stage(
                frame,
                recorded,
                recorded ? Ms(plan.ScanTicks) : 0,
                recorded ? Ms(plan.RecordTicks) : 0,
                Ms(plan.Budget.DecideTicks),
                KeepMs(plan),
                plan.Images.BytesThisFrame,
                GC.CollectionCount(0) - collections.Item1,
                GC.CollectionCount(1) - collections.Item2,
                GC.CollectionCount(2) - collections.Item3,
                bytes
            );
        }

        var cpu = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var left = Period - Stopwatch.GetElapsedTime(start);
        if (left > TimeSpan.Zero)
        {
            TickTimer.Sleep(left);
        }

        TickTimer.Record(start);
        return cpu;
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>
    /// The stages of an engine's frame of a tick (Issue #664): its CPU time; whether it recorded; the scan and the recording
    /// of the layers, 0 for a frame that did not record; the budget's choice; the keep of the list; the bytes the cache
    /// staged and the backend did not send yet; the collections of each generation during it; and its bytes.
    /// </summary>
    private readonly record struct Stage(
        double Cpu,
        bool Recorded,
        double Scan,
        double Record,
        double Decide,
        double Keep,
        long Staged,
        int Gen0,
        int Gen1,
        int Gen2,
        long Bytes
    )
    {
        /// <summary>Gets the rest of the frame: its CPU time less the stages timed.</summary>
        public double Rest => Cpu - Scan - Record - Decide - Keep;
    }

    /// <summary>Draws one frame, at a view if one is given, and paces it to the period; returns its CPU time in ms and its bytes.</summary>
    private static (double Cpu, long Bytes) Frame(PlotEngine engine, PanelView2D? view)
    {
        var start = Stopwatch.GetTimestamp();
        if (view is { } next)
        {
            engine.Views.SetView(Panel, next);
        }

        var bytes = GC.GetAllocatedBytesForCurrentThread();
        engine.RenderFrame();
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        var cpu = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var left = Period - Stopwatch.GetElapsedTime(start);
        if (left > TimeSpan.Zero)
        {
            TickTimer.Sleep(left);
        }

        TickTimer.Record(start);
        return (cpu, bytes);
    }
}
