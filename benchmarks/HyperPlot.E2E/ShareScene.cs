using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using HyperPlot.DataPath;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scenes of row R3b2's sixth part (Issue #674, design §9 "`Points` の割合 f"): a <see cref="PointDraw.Points"/> layer
/// of the density scene's seeded uniform <see cref="float"/> points mapped from files, 1 DIP, at 1,920 × 1,080. "still": the
/// whole view past the budget, the frames recorded and not drawn on a cache of the budget given (no GPU), for the time of
/// each stage of a thinned frame (the choice of the share and the steps, the recording, the least step drawn), then the hit
/// tests at seeded places in both modes. "pan": drawn on the hardware, the prototype's pan off the data and back (Issue
/// #567's "edge" script), at the steps of a ratio and a band given: the bytes sent, the pages put again, and the frames
/// until the provisional mark goes. "sway": the frames on the default budget, the view moved every
/// frame so that the share crosses the edge of a step, drawn on the hardware too (a backend that does not draw sends no page): the pages put again with the band and without.
/// "draw" (Issue #697): the whole view drawn on the hardware, of one layer of a diameter given, the same in 8 parts, two
/// layers, or a layer beside an Auto one, on the default budget or a smaller one: the steps, the bytes held, and the times.
/// </summary>
internal static class ShareScene
{
    private const int Warmup = 120;
    private const int Measured = 600;
    private const int Places = 1000;
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(10);
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>Runs a scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">"still", the folder, the count, the budget in MiB; or "pan" or "sway", the folder, the count, the steps a halving, and the band; then a file for one row a frame, if any.</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        const string Usage =
            "share still <dir> <count> <budget MiB> [frame file] | share pan|sway <dir> <count> <steps a halving> <band> [frame file] [depth of the pan, 0.6 by default] | share draw <dir> <count> <diameter DIPs> <budget KiB, 0 for the default> <one|parts8|two|auto> <uniform|clustered> [frame file]";
        if (args.Length < 4)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var count = (long)double.Parse(args[2], CultureInfo.InvariantCulture);
        _ = PointsScene.TimeBeginPeriod(1);
        try
        {
            return args[0] switch
            {
                "still" => Still(args[1], count, long.Parse(args[3], CultureInfo.InvariantCulture), args.Length > 4 ? args[4] : null),
                "draw" when args.Length >= 7 => Draw(
                    args[1],
                    count,
                    float.Parse(args[3], CultureInfo.InvariantCulture),
                    long.Parse(args[4], CultureInfo.InvariantCulture),
                    args[5],
                    args[6] == "uniform" ? "uniform" : "clustered",
                    args.Length > 7 && args[7].Length > 0 ? args[7] : null,
                    args.Length > 8 && args[8] == "center16",
                    args.Length > 9 && args[9] == "auto" ? PointDraw.Auto : PointDraw.Points
                ),
                "autobudget" when args.Length >= 4 => AutoBudget(args[1], count, args[3] == "zoom", args.Length > 4 ? args[4] : null),
                "pan" or "sway" or "slow" or "zoomf" when args.Length >= 5 => Moving(
                    args[0] != "sway",
                    args[1],
                    count,
                    int.Parse(args[3], CultureInfo.InvariantCulture),
                    double.Parse(args[4], CultureInfo.InvariantCulture),
                    args.Length > 5 && args[5].Length > 0 ? args[5] : null,
                    args.Length > 6 ? double.Parse(args[6], CultureInfo.InvariantCulture) : 0.6,
                    args[0]
                ),
                _ => Fail(Usage),
            };
        }
        finally
        {
            _ = PointsScene.TimeEndPeriod(1);
        }
    }

    private static int Fail(string usage)
    {
        Console.Error.WriteLine(usage);
        return 2;
    }

    private static (Column<float> X, Column<float> Y, PlotSpec Plot) Data(string directory, long count)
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
        var x = Column.MapFile<float>(xPath);
        var y = Column.MapFile<float>(yPath);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        var plot = Plot.Create(table)
            .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Points).Size(1).Opacity(0.6))
            .ScaleX(Scale.Linear().WithDomain(0, PointFiles.Side))
            .ScaleY(Scale.Linear().WithDomain(0, PointFiles.Side))
            .Build();
        return (x, y, plot);
    }

    private static PanelView2D View(double offset) =>
        new(ViewRange.FromValues(offset, offset + PointFiles.Side), ViewRange.FromValues(0, PointFiles.Side));

    /// <summary>The thinned frames recorded and not drawn, and the hit tests (design §9 "`Points` の割合 f", §6.3).</summary>
    private static int Still(string directory, long count, long budgetMiB, string? frameFile)
    {
        var (x, y, plot) = Data(directory, count);
        using var xs = x;
        using var ys = y;
        var cache = new ResidencyCache(budgetMiB << 20);
        using var inner = D3D11Backend.Create();
        var backend = new CacheBackend(inner, cache);
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        try
        {
            using var engine = new PlotEngine(backend, 1920, 1080, 1, pool);
            engine.SetPlot(plot);
            var nudge = PointFiles.Side * 1e-6;
            if (!Settle(engine, cache, "still"))
            {
                return 1;
            }

            var load = MachineLoad.Now();
            var (cpu, record, decide, share, fraction) = (
                new List<double>(),
                new List<double>(),
                new List<double>(),
                new List<double>(),
                new List<double>()
            );
            var (allocated, rows) = (0L, new List<string>(Measured));
            for (var f = 0; f < Warmup + Measured; f++)
            {
                var (time, bytes) = Frame(engine, View(f % 2 == 0 ? nudge : 0), pace: false);
                if (f < Warmup)
                {
                    continue;
                }

                var plan = engine.Plan!;
                var (recordMs, decideMs, shareMs, fractionMs) = (
                    Ms(plan.RecordTicks),
                    Ms(plan.Budget.DecideTicks),
                    Ms(plan.Budget.ShareTicks),
                    Ms(plan.FractionTicks)
                );
                rows.Add(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{f - Warmup},{time:F4},{recordMs:F4},{decideMs:F5},{shareMs:F5},{fractionMs:F5},{bytes}"
                    )
                );
                cpu.Add(time);
                record.Add(recordMs);
                decide.Add(decideMs);
                share.Add(shareMs);
                fraction.Add(fractionMs);
                allocated += bytes;
            }

            var (others, own) = MachineLoad.CoresSince(load);
            if (frameFile is not null)
            {
                File.WriteAllLines(frameFile, ["frame,cpu_ms,record_ms,decide_ms,share_ms,fraction_ms,bytes", .. rows]);
            }

            var layer = (IndexedPointPlan)engine.Plan!.Layers[0];
            var budget = engine.Plan.Budget;
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"still frames: count={count} budget={cache.Budget} needed={layer.Switch.Needed} share={budget.LastShare:F4} step={layer.DrawnStep} fraction={engine.PointFraction} pages={cache.Points.PagesInUse} held={cache.Points.BytesInUse} ({cache.Points.BytesInUse / (double)cache.Budget:P1} of the room); cpu {Stats(cpu)} ms; record {Stats(record)} ms; decide {Stats(decide, "F4")} ms; share {Stats(share, "F5")} ms; fraction {Stats(fraction, "F5")} ms; allocated {allocated} bytes; other processes' cores {others:F2}, this process's {own:F2}"
                )
            );
            HitTests(engine, layer);
            return 0;
        }
        finally
        {
            pool.Dispose();
        }
    }

    /// <summary>Times one hit test a place in both modes at seeded places of the whole view, twice; prints the second round.</summary>
    private static void HitTests(PlotEngine engine, IndexedPointPlan layer)
    {
        var random = new Random(674);
        var cursors = new Vector2[Places];
        for (var i = 0; i < cursors.Length; i++)
        {
            var (px, py) = (random.NextDouble() * PointFiles.Side, random.NextDouble() * PointFiles.Side);
            cursors[i] = engine.ViewToPixel(Panel, ViewRange.FromValues(px, px), ViewRange.FromValues(py, py));
        }

        var hits = new SeriesHit[4];
        var radius = 8 * engine.Scale;
        var (inX, inXY) = (new double[Places], new double[Places]);
        var (foundX, foundXY) = (0, 0);
        var load = MachineLoad.Now();
        for (var round = 0; round < 2; round++)
        {
            (foundX, foundXY) = (0, 0);
            for (var i = 0; i < Places; i++)
            {
                var start = Stopwatch.GetTimestamp();
                foundX += engine.HitTest(cursors[i], radius, HitMode.X, hits);
                var middle = Stopwatch.GetTimestamp();
                foundXY += engine.HitTest(cursors[i], radius, HitMode.XY, hits);
                inX[i] = Stopwatch.GetElapsedTime(start, middle).TotalMilliseconds * 1000;
                inXY[i] = Stopwatch.GetElapsedTime(middle).TotalMilliseconds * 1000;
            }
        }

        var (others, _) = MachineLoad.CoresSince(load);
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"hit tests: step={layer.DrawnStep} places={Places} radius={radius} px; X p50={PointsScene.Percentile(inX, 0.5):F1} p99={PointsScene.Percentile(inX, 0.99):F1} max={inX.Max():F1} us, found {foundX}; XY p50={PointsScene.Percentile(inXY, 0.5):F1} p99={PointsScene.Percentile(inXY, 0.99):F1} max={inXY.Max():F1} us, found {foundXY}; other processes' cores {others:F2}"
            )
        );
    }

    /// <summary>
    /// The pan off the data and back (Issue #567's "edge" script), drawn on the hardware, or the sway that crosses the edge
    /// of a step every frame, drawn too: the bytes staged, the pages put again, and the frames provisional.
    /// </summary>
    /// <param name="kind">Issue #697: "slow", a pan off the data by the depth over 300 frames and back over 300, a little a frame; "zoomf", a zoom from the whole view into the middle sixteenth over 300 frames and out over 300 (design §9 "f の動き方").</param>
    private static int Moving(
        bool pan,
        string directory,
        long count,
        int perHalving,
        double band,
        string? frameFile,
        double depth,
        string kind = "pan"
    )
    {
        var (x, y, plot) = Data(directory, count);
        using var xs = x;
        using var ys = y;
        using var inner = D3D11Backend.Create();
        inner.Images.StepsPerHalving = perHalving;
        inner.Images.StepBand = band;
        var backend = new PointsScene.CountingBackend(inner);
        var cache = inner.Images;
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        try
        {
            _ = DensityScene.Warm(inner);
            using var engine = new PlotEngine(backend, 1920, 1080, 1, pool);
            engine.SetPlot(plot);
            if (!Settle(engine, cache, pan ? "pan" : "sway"))
            {
                return 1;
            }

            var layer = (IndexedPointPlan)engine.Plan!.Layers[0];
            var settled = (Step: layer.DrawnStep, Held: cache.Points.BytesInUse, Share: engine.Plan.Budget.LastShare, Points: backend.Points);

            // The pan: 45 frames off the data by the depth, 0.6 of the side by default (2/5 of the view keeps data), 105 still, 45 back, 105 still,
            // twice. The sway: the whole view and one 15 % of the side off it, in turn (a 4 % view still holds a block of every page).
            var offsets = new double[Measured];
            for (var f = 0; f < Measured; f++)
            {
                var t = f % 300;
                offsets[f] =
                    pan
                        ? PointFiles.Side
                            * depth
                            * (
                                t < 45 ? (t + 1) / 45.0
                                : t < 150 ? 1
                                : t < 195 ? 1 - ((t - 149) / 45.0)
                                : 0
                            )
                    : f % 2 == 0 ? PointFiles.Side * 0.15
                    : 0;
            }

            // The views: for the zoom, a side from the whole view to a quarter of it and back; for the others, their offsets
            // (the slow pan's off the data by the depth over 300 frames and back over 300).
            var views = new PanelView2D[Measured];
            for (var f = 0; f < Measured; f++)
            {
                var along = (f % 600) < 300 ? (f % 600) / 300.0 : (600 - (f % 600)) / 300.0;
                var side = PointFiles.Side * Math.Pow(4, -along);
                offsets[f] = kind == "slow" ? PointFiles.Side * depth * along : offsets[f];
                views[f] =
                    kind == "zoomf"
                        ? new PanelView2D(
                            ViewRange.FromValues((PointFiles.Side - side) / 2, (PointFiles.Side + side) / 2),
                            ViewRange.FromValues((PointFiles.Side - side) / 2, (PointFiles.Side + side) / 2)
                        )
                        : View(offsets[f]);
            }

            var (rows, cpu, gpu) = (new List<string>(Measured), new double[Measured], new double[Measured]);
            var (sent, rebuilt, provisional, steps, held, shares) = (
                new long[Measured],
                new int[Measured],
                new bool[Measured],
                new int[Measured],
                new long[Measured],
                new double[Measured]
            );
            Array.Fill(gpu, double.NaN);
            var (lastTimed, firstFrame) = (-1L, backend.Frames);
            var before = cache.Points.Rebuilt;

            // Issue #697: the reads withdrawn and the pages read and let go of unsent over the measured frames.
            var reads = (cache.Points.WithdrawnUnasked, cache.Points.WithdrawnForRoom, cache.Points.LetGoUnsent);
            var load = MachineLoad.Now();
            var began = DateTime.Now;
            cache.Points.SpikeOn = true;
            for (var f = 0; f < Measured; f++)
            {
                var rebuiltBefore = cache.Points.Rebuilt;
                (cpu[f], _) = Frame(engine, views[f], pace: pan);
                (sent[f], rebuilt[f], provisional[f]) = (cache.BytesThisTick, cache.Points.Rebuilt - rebuiltBefore, engine.IsProvisional);
                (steps[f], held[f], shares[f]) = (layer.DrawnStep, cache.Points.BytesInUse, engine.Plan.Budget.LastShare);
                if (!pan)
                {
                    _ = cache.Points.AwaitReads();
                }

                if (backend.LastFrameTime is { } time && time.Frame > lastTimed)
                {
                    lastTimed = time.Frame;
                    var timed = time.Frame - firstFrame;
                    if (timed >= 0 && timed < Measured)
                    {
                        gpu[timed] = time.Duration.TotalMilliseconds;
                    }
                }

                rows.Add(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{f},{offsets[f] / PointFiles.Side:F4},{shares[f]:F4},{steps[f]},{cpu[f]:F3},{sent[f]},{rebuilt[f]},{(provisional[f] ? 1 : 0)},{held[f]},{backend.Points}"
                    )
                );
            }

            var ended = DateTime.Now;
            cache.Points.SpikeOn = false;
            var (others, own) = MachineLoad.CoresSince(load);
            if (Environment.GetEnvironmentVariable("HP709_EVENTS") is { Length: > 0 } eventsFile)
            {
                // Spike #709: every read event over the measured frames, and each frame's start.
                var lines = new List<string> { $"# readpages={PointPages.ReadPages} life={PointPages.SpikeLife} freq={Stopwatch.Frequency} firstframe={firstFrame}", "type,kind,other,frame,asked_frame,wanted,last_requested,refused,asked_ticks,taken_ticks,end_ticks,at_ticks,count,reason,state" };
                foreach (var e in cache.Points.SpikeEvents)
                {
                    lines.Add(string.Create(CultureInfo.InvariantCulture, $"{e.Type},{e.Kind},{e.Other},{e.Frame},{e.AskedFrame},{e.Wanted},{e.LastRequested},{e.Refused},{e.AskedTicks},{e.TakenTicks},{e.EndTicks},{e.AtTicks},{e.Count},{e.Reason},{e.State}"));
                }

                File.WriteAllLines(eventsFile, lines);
                File.WriteAllLines(eventsFile + ".frames.csv", ["frame,ticks", .. cache.Points.SpikeFrames.Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.Frame},{x.Ticks}"))]);
            }

            if (frameFile is not null)
            {
                File.WriteAllLines(frameFile, ["frame,offset,share,step,cpu_ms,sent_bytes,rebuilt,provisional,held_bytes,points", .. rows]);
            }

            for (var f = 0; f < Measured; f++)
            {
                gpu[f] = f + 3 < Measured ? gpu[f] : double.NaN;
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{kind}: count={count} steps_a_halving={perHalving} band={band} depth={depth} ran {began:HH:mm:ss.fff} to {ended:HH:mm:ss.fff}; settled step={settled.Step} share={settled.Share:F4} held={settled.Held} ({settled.Held / (double)cache.Budget:P1} of the budget) points={settled.Points}; pages put again {cache.Points.Rebuilt - before}; bytes staged {sent.Sum()} ({sent.Sum() / 1048576.0:F1} MiB), the most a frame {sent.Max()}; provisional frames {provisional.Count(p => p)}; reads withdrawn as not asked again {cache.Points.WithdrawnUnasked - reads.WithdrawnUnasked}, withdrawn for room {cache.Points.WithdrawnForRoom - reads.WithdrawnForRoom}, pages read and let go of unsent {cache.Points.LetGoUnsent - reads.LetGoUnsent}; other processes' cores {others:F2}, this process's {own:F2}"
                )
            );
            if (kind == "pan")
            {
                // Each move of 45 frames and the 105 still frames after it: the bytes sent, the pages put again, the steps
                // drawn at its end, and the frames from the move's end to the first frame not provisional.
                for (var cycle = 0; cycle < Measured / 300; cycle++)
                {
                    foreach (var (name, from) in new[] { ("out", 0), ("back", 150) })
                    {
                        var start = (cycle * 300) + from;
                        var (first, last) = (start, start + 150);
                        var moveEnd = start + 44;
                        var clear = -1;
                        for (var f = moveEnd; f < last; f++)
                        {
                            if (!provisional[f])
                            {
                                clear = f - moveEnd;
                                break;
                            }
                        }

                        var still = Enumerable.Range(start + 75, 75).Select(f => gpu[f]).Where(double.IsFinite).ToArray();
                        var moving = Enumerable.Range(start, 45).Select(f => cpu[f]).ToArray();
                        var stillCpu = Enumerable.Range(start + 45, 105).Select(f => cpu[f]).ToArray();
                        Console.WriteLine(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"pan {name} {cycle + 1}: sent {sent.AsSpan(first, last - first).ToArray().Sum() / 1048576.0:F1} MiB, put again {rebuilt.AsSpan(first, last - first).ToArray().Sum()} pages, provisional {provisional.AsSpan(first, last - first).ToArray().Count(p => p)} frames, clear {clear} frames after the move; steps {string.Join('/', steps.AsSpan(first, last - first).ToArray().Distinct())}; share at the end {shares[last - 1]:F4}, held at the end {held[last - 1]} bytes; cpu moving p50={PointsScene.Percentile(moving, 0.5):F2} p95={PointsScene.Percentile(moving, 0.95):F2} ms, still p50={PointsScene.Percentile(stillCpu, 0.5):F2} p95={PointsScene.Percentile(stillCpu, 0.95):F2} ms; gpu still p50={PointsScene.Percentile(still, 0.5):F2} p95={PointsScene.Percentile(still, 0.95):F2} ms"
                            )
                        );
                    }
                }
            }

            return 0;
        }
        finally
        {
            pool.Dispose();
        }
    }

    /// <summary>
    /// Issue #697 (design §9 "`Points` の割合 f"): the whole view drawn on the hardware, 600 frames a period once settled, of
    /// one <see cref="PointDraw.Points"/> layer ("one"), the same split into 8 color categories ("parts8"), two Points
    /// layers over x, y and y, x ("two"), or a Points layer and an <see cref="PointDraw.Auto"/> one over y, x that draws a
    /// density ("auto"), on the default budget or one given in KiB: each layer's step and the share, the bytes held of the
    /// budget and the tiles' part, the points drawn, and the frames' CPU and GPU times.
    /// </summary>
    private static int Draw(
        string directory,
        long count,
        float diameter,
        long budgetKiB,
        string variant,
        string distribution,
        string? frameFile,
        bool center16 = false,
        PointDraw drawing = PointDraw.Points
    )
    {
        if (variant is not ("one" or "parts8" or "two" or "auto"))
        {
            return Fail("share draw: the variant is one, parts8, two, or auto");
        }

        _ = Directory.CreateDirectory(directory);
        var made = Stopwatch.StartNew();
        var (xPath, yPath, written) = DensityScene.Ensure(directory, count, distribution);
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"files: {xPath} and {yPath}, seed {DensityScene.Seed}, {(written ? $"written now in {made.Elapsed.TotalSeconds:F1} s" : "kept")}"
            )
        );
        using var x = Column.MapFile<float>(xPath);
        using var y = Column.MapFile<float>(yPath);
        var builder = DataTable.Create().Add("x", x).Add("y", y);
        if (variant == "parts8")
        {
            builder = builder.Add("c", DensityScene.CategoriesOf(count));
        }

        var table = builder.Build();
        var (lo, hi) = distribution == "uniform" ? (0.0, PointFiles.Side) : (-PointFiles.OutlierReach, PointFiles.OutlierReach);
        var made2 = Plot.Create(table)
            .Point(
                table.Col<float>("x"),
                table.Col<float>("y"),
                p =>
                {
                    _ = p.Draw(drawing).Size(diameter).Opacity(0.6);
                    _ = variant == "parts8" ? p.ColorBy(table.Cat("c")) : p;
                }
            );
        if (variant is "two" or "auto")
        {
            made2 = made2.Point(
                table.Col<float>("y"),
                table.Col<float>("x"),
                p => p.Draw(variant == "two" ? PointDraw.Points : PointDraw.Auto).Size(diameter).Opacity(0.6)
            );
        }

        var plot = made2.ScaleX(Scale.Linear().WithDomain(lo, hi)).ScaleY(Scale.Linear().WithDomain(lo, hi)).Build();
        using var inner = budgetKiB > 0 ? D3D11Backend.CreateForTest(useWarp: false, budgetKiB << 10) : D3D11Backend.Create();
        var backend = new PointsScene.CountingBackend(inner);
        var cache = inner.Images;
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        try
        {
            // The warm-up draws a density, whose tiles a budget of a few hundred KiB does not hold: its frames stay
            // provisional until its deadline. The settled frames and the 120 of warm-up make the pipelines instead.
            if (budgetKiB == 0)
            {
                _ = DensityScene.Warm(inner);
            }

            using var engine = new PlotEngine(backend, 1920, 1080, 1, pool);
            engine.SetPlot(plot);
            var nudge = (hi - lo) * 1e-6;

            // "center16": the middle sixteenth of the data (a quarter of each side), design §9 "拡大した分けた層".
            var (from, to) = center16 ? (lo + (0.375 * (hi - lo)), lo + (0.625 * (hi - lo))) : (lo, hi);
            nudge = (to - from) * 1e-6;
            PanelView2D At(double offset) => new(ViewRange.FromValues(from + offset, to + offset), ViewRange.FromValues(from, to));

            // Until every part's index is complete, a frame is not provisional, and the bytes held stay the same, for 60 frames.
            var shown = Stopwatch.StartNew();
            var (steady, last, settling) = (0, -1L, 0);
            while (steady < 60)
            {
                if (shown.Elapsed > TimeSpan.FromMinutes(3))
                {
                    Console.Error.WriteLine("draw: the pages did not settle in 3 minutes");
                    return 1;
                }

                // The first frame lays the plot out: a view is set only after it.
                _ = Frame(engine, settling == 0 ? null : At(settling % 2 == 0 ? nudge : 0), pace: true);
                settling++;
                var complete = Parts(engine.Plan!).All(p => p.SpatialIndex is { IsComplete: true });
                steady = complete && !engine.IsProvisional && cache.BytesInUse == last ? steady + 1 : 0;
                last = cache.BytesInUse;
            }

            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"settled: {shown.Elapsed.TotalSeconds:F1} s, {settling} frames"));
            var total = Warmup + Measured;
            var (cpu, numbers, points, provisional) = (new double[total], new long[total], new long[total], new bool[total]);
            var first = inner.FramesBegun;
            var timed = new double[total + 16];
            Array.Fill(timed, double.NaN);
            inner.Timer.TestTimed = time =>
            {
                var at = time.Frame - first;
                if (at >= 0 && at < timed.Length)
                {
                    timed[at] = time.Duration.TotalMilliseconds;
                }
            };
            var allocated = 0L;
            var load = MachineLoad.Now();
            var began = DateTime.Now;
            for (var f = 0; f < total; f++)
            {
                numbers[f] = inner.FramesBegun - first;
                (cpu[f], var bytes) = Frame(engine, At(f % 2 == 0 ? nudge : 0), pace: true);
                (points[f], provisional[f]) = (backend.Points, engine.IsProvisional);
                allocated += f >= Warmup ? bytes : 0;
            }

            var ended = DateTime.Now;
            var (others, own) = MachineLoad.CoresSince(load);
            for (var k = 0; k < 8; k++)
            {
                _ = Frame(engine, At(k % 2 == 0 ? nudge : 0), pace: true);
            }

            inner.Timer.TestTimed = null;
            var gpu = Enumerable.Range(Warmup, Measured).Select(f => timed[numbers[f]]).ToArray();
            var gpuKept = gpu.Where(double.IsFinite).ToArray();
            var sums = Enumerable
                .Range(Warmup, Measured)
                .Where(f => double.IsFinite(timed[numbers[f]]))
                .Select(f => cpu[f] + timed[numbers[f]])
                .ToArray();
            var cpuKept = cpu[Warmup..];
            if (frameFile is not null)
            {
                File.WriteAllLines(
                    frameFile,
                    [
                        "frame,cpu_ms,gpu_ms,points,provisional",
                        .. Enumerable
                            .Range(0, total)
                            .Select(f =>
                                string.Create(
                                    CultureInfo.InvariantCulture,
                                    $"{f},{cpu[f]:F3},{timed[numbers[f]]:F3},{points[f]},{(provisional[f] ? 1 : 0)}"
                                )
                            ),
                    ]
                );
            }

            var layers = string.Join(
                "; ",
                Enumerable
                    .Range(0, engine.Plan!.Layers.Count)
                    .Select(l =>
                    {
                        var parts = Parts(engine.Plan!, l).ToArray();
                        return string.Create(
                            CultureInfo.InvariantCulture,
                            $"layer {l}: {parts.Length} parts, steps {string.Join('/', parts.Select(p => p.DrawnStep).Distinct())}, density {parts.Count(p => p.DrewDensity)}, needed {parts.Sum(p => p.Switch.Needed)}, count {parts.Sum(p => p.Switch.LastCount)}, predicted {parts.Max(p => p.Switch.LastTime):F3} ms"
                        );
                    })
            );
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"draw {variant}: count={count} dist={distribution} diameter={diameter} view={(center16 ? "center16" : "whole")} drawing={drawing} budget={cache.Budget} ran {began:HH:mm:ss.fff} to {ended:HH:mm:ss.fff}; {layers}; share={engine.Plan!.Budget.LastShare:F6} fraction={engine.PointFraction:F6}; held {cache.BytesInUse} of {cache.Budget} ({cache.BytesInUse / (double)cache.Budget:P1}), pages {cache.Points.PagesInUse} ({cache.Points.BytesInUse} bytes), tiles {cache.SlotsInUse} ({(long)cache.SlotsInUse * ResidencyCache.FaceBytes} bytes); points drawn a frame {points[Warmup..].Min()}..{points[Warmup..].Max()}; provisional frames {provisional[Warmup..].Count(p => p)}; cpu p50={PointsScene.Percentile(cpuKept, 0.5):F3} p95={PointsScene.Percentile(cpuKept, 0.95):F3} max={cpuKept.Max():F3} ms; gpu frames={gpuKept.Length} p50={PointsScene.Percentile(gpuKept, 0.5):F3} p95={PointsScene.Percentile(gpuKept, 0.95):F3} max={(gpuKept.Length == 0 ? double.NaN : gpuKept.Max()):F3} ms; cpu+gpu p95={PointsScene.Percentile(sums, 0.95):F3} ms; allocated {allocated} bytes; other processes' cores {others:F2}, this process's {own:F2}"
                )
            );
            return 0;
        }
        finally
        {
            pool.Dispose();
        }
    }

    /// <summary>
    /// Issue #697 (design §9 "`Auto` の層が予算を超えたとき"): an <see cref="PointDraw.Auto"/> layer of the density scene's
    /// uniform points (1 DIP, opacity 0.6) whose count and predicted time never switch it (a <c>DensityThreshold</c> of
    /// 1e10 and a GPU time scale of 0.01), settled at the middle sixteenth of the data, then moved to the whole view at once
    /// ("jump") or zoomed out to it over 120 frames ("zoom"), drawn on the hardware: the frames until the layer draws a
    /// density, what each frame sent, the bytes the layer needed and the cache held, and the frames' allocations.
    /// </summary>
    private static int AutoBudget(string directory, long count, bool zoom, string? frameFile)
    {
        _ = Directory.CreateDirectory(directory);
        var (xPath, yPath, _) = DensityScene.Ensure(directory, count, "uniform");
        using var x = Column.MapFile<float>(xPath);
        using var y = Column.MapFile<float>(yPath);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        var plot = Plot.Create(table)
            .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Auto).Size(1).Opacity(0.6).Density(threshold: 10_000_000_000))
            .ScaleX(Scale.Linear().WithDomain(0, PointFiles.Side))
            .ScaleY(Scale.Linear().WithDomain(0, PointFiles.Side))
            .Build();
        using var inner = D3D11Backend.Create();
        var backend = new PointsScene.CountingBackend(inner);
        var cache = inner.Images;
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        try
        {
            _ = DensityScene.Warm(inner);
            using var engine = new PlotEngine(backend, 1920, 1080, 1, pool);
            engine.GpuTimeScale = 0.01;
            engine.SetPlot(plot);
            static PanelView2D Around(double side, double nudge) =>
                new(
                    ViewRange.FromValues(((PointFiles.Side - side) / 2) + nudge, ((PointFiles.Side + side) / 2) + nudge),
                    ViewRange.FromValues((PointFiles.Side - side) / 2, (PointFiles.Side + side) / 2)
                );

            // Settled at the middle sixteenth: the index complete, no frame provisional, the bytes held the same for 60 frames.
            var shown = Stopwatch.StartNew();
            var (steady, last, settling) = (0, -1L, 0);
            while (steady < 60)
            {
                if (shown.Elapsed > TimeSpan.FromMinutes(3))
                {
                    Console.Error.WriteLine("autobudget: the pages did not settle in 3 minutes");
                    return 1;
                }

                _ = Frame(engine, settling == 0 ? null : Around(PointFiles.Side / 4, settling % 2 == 0 ? 1e-3 : 0), pace: true);
                settling++;
                var complete = Parts(engine.Plan!).All(p => p.SpatialIndex is { IsComplete: true });
                steady = complete && !engine.IsProvisional && cache.BytesInUse == last ? steady + 1 : 0;
                last = cache.BytesInUse;
            }

            var part = Parts(engine.Plan!).First();
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"settled: {shown.Elapsed.TotalSeconds:F1} s, {settling} frames; density {part.DrewDensity}; needed {part.Switch.Needed}; held {cache.BytesInUse} of {cache.Budget}"
                )
            );
            const int Moving = 120;
            const int Held = 120;
            var frames = (zoom ? Moving : 1) + Held;
            var rows = new List<string>(frames + 1) { "frame,side,density,provisional,needed_bytes,held_bytes,sent_bytes,cpu_ms,bytes" };
            var (firstOver, firstDensity, sentBefore, mostSent, bytesBefore) = (-1, -1, 0L, 0L, 0L);
            var load = MachineLoad.Now();
            for (var f = 0; f < frames; f++)
            {
                var side = zoom && f < Moving ? PointFiles.Side / 4 * Math.Pow(4, (f + 1) / (double)Moving) : PointFiles.Side;
                var (cpu, bytes) = Frame(engine, Around(side, f % 2 == 0 ? 1e-3 : 0), pace: true);
                var (dense, needed, sent) = (part.DrewDensity, part.Switch.Needed, cache.BytesThisTick);
                firstOver = firstOver < 0 && needed > cache.Budget ? f : firstOver;
                firstDensity = firstDensity < 0 && dense ? f : firstDensity;
                if (firstOver >= 0 && firstDensity < 0)
                {
                    (sentBefore, mostSent, bytesBefore) = (sentBefore + sent, Math.Max(mostSent, sent), bytesBefore + bytes);
                }

                rows.Add(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{f},{side:F1},{(dense ? 1 : 0)},{(engine.IsProvisional ? 1 : 0)},{needed},{cache.BytesInUse},{sent},{cpu:F3},{bytes}"
                    )
                );
            }

            var (others, _) = MachineLoad.CoresSince(load);
            if (frameFile is not null)
            {
                File.WriteAllLines(frameFile, rows);
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"autobudget {(zoom ? "zoom" : "jump")}: count={count}; first frame past the budget {firstOver}, first density frame {firstDensity} ({(firstOver >= 0 && firstDensity >= 0 ? firstDensity - firstOver : -1)} frames between); sent between {sentBefore} bytes, the most a frame {mostSent} (FrameUpload {ResidencyCache.FrameUpload}); allocated between {bytesBefore} bytes; held at the end {cache.BytesInUse} of {cache.Budget}, density {part.DrewDensity}; other processes' cores {others:F2}"
                )
            );
            return 0;
        }
        finally
        {
            pool.Dispose();
        }
    }

    // The parts of the plot's layers on the index path, one layer's or every layer's, in every panel.
    private static IEnumerable<IndexedPointPlan> Parts(PlotPlan plan, int layer = -1) =>
        plan
            .Panels.SelectMany(p => (layer < 0 ? p.Layers : [p.Layers[layer]]).SelectMany(l => l is SplitPlan split ? split.Parts : [l]))
            .OfType<IndexedPointPlan>();

    /// <summary>Draws until the index is complete, a frame is not provisional, and the pages stay the same for 60 frames.</summary>
    private static bool Settle(PlotEngine engine, ResidencyCache cache, string scene)
    {
        var shown = Stopwatch.StartNew();
        var (steady, last, frames) = (0, -1L, 0);
        while (steady < 60)
        {
            if (shown.Elapsed > Deadline)
            {
                Console.Error.WriteLine($"{scene}: the pages did not settle before the deadline");
                return false;
            }

            _ = Frame(engine, null, pace: true);
            _ = cache.Points.AwaitReads();
            frames++;
            var full = engine.Plan?.Layers is [IndexedPointPlan { SpatialIndex.IsComplete: true }, ..];
            steady = full && !engine.IsProvisional && cache.Points.BytesInUse == last ? steady + 1 : 0;
            last = cache.Points.BytesInUse;
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"settled: {shown.Elapsed.TotalSeconds:F1} s, {frames} frames"));
        return true;
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static string Stats(List<double> values, string format = "F3")
    {
        var array = values.ToArray();
        return string.Create(
            CultureInfo.InvariantCulture,
            $"p50={PointsScene.Percentile(array, 0.5).ToString(format, CultureInfo.InvariantCulture)} p95={PointsScene.Percentile(array, 0.95).ToString(format, CultureInfo.InvariantCulture)} max={array.Max().ToString(format, CultureInfo.InvariantCulture)}"
        );
    }

    /// <summary>Draws one frame, at a view if one is given, paced to the period when asked; returns its CPU time in ms and its bytes.</summary>
    private static (double Cpu, long Bytes) Frame(PlotEngine engine, PanelView2D? view, bool pace)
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
        if (pace && left > TimeSpan.Zero)
        {
            Thread.Sleep(left);
        }

        return (cpu, bytes);
    }

    /// <summary>
    /// A backend of a residency cache of the scene's own budget over the hardware's text: it records and never draws, and
    /// counts every frame's uploads as sent, so that a frame's CPU time is what the engine does before it draws.
    /// </summary>
    private sealed class CacheBackend(D3D11Backend inner, ResidencyCache cache) : IGpuBackend
    {
        public bool IsWarp => inner.IsWarp;

        public long DeviceGeneration => inner.DeviceGeneration;

        public GpuFrameTime? LastFrameTime => null;

        public TextEngine Text => inner.Text;

        public ResidencyCache Images => cache;

        public IRenderTarget CreateRenderTarget(in RenderTargetDescription description) => inner.CreateRenderTarget(description);

        public FrameScope BeginFrame() => new(this, 1);

        public void Draw(IRenderTarget target, RenderList list) => cache.Sent();

        public void Copy(IRenderTarget source, IRenderTarget destination) { }

        public void EndFrame(long token) { }

        public void Dispose() { }
    }
}
