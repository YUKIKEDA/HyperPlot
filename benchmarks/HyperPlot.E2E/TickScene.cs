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
/// The scenes of row R3b4's closing measurements (Issue #758, design §8.4): two <see cref="PlotEngine"/>s of 1,920 × 1,080
/// on one D3D11 backend, each a point layer over the density scene's seeded <see cref="float"/> files mapped from disk (both
/// engines read the same files; each plan has its own index), drawn in turn each tick with the tick's mark, as a host with a
/// display tick draws (design §8.4 "印のある使い手"), a tick every 16.7 ms or more. "upload": Points layers of 1-DIP markers,
/// each engine zoomed into a fifth of the side; engine 0 pans by a share of its view's width a tick while engine 1 jumps to a
/// view whose pages are not on the GPU, then engine 0 stops: each tick's bytes staged by each engine (requirement R-1, design
/// §8.4 "1 tick の送り"), and when engine 1's provisional mark clears (the limit's trigger of row R3b4). "zoom": Auto layers
/// that run the density scene's zoom script, engine 1 half a round behind engine 0: each tick's CPU time and the GPU time of
/// the frames it drew, and the same for each engine's frames (requirement P-3).
/// </summary>
internal static class TickScene
{
    private const int Warmup = 120;
    private const int Round = 300;
    private const int Flush = 48;
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(10);
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>Runs a scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">"upload", the folder of the data files, the count, the pan a tick as a share of the view's width; or "zoom", the folder, the count, "uniform" or "cluster"; then a file for one row a tick, if any.</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        const string Usage =
            "tick upload <dir> <count> <pan a tick, share of the view's width> [tick file] | tick zoom <dir> <count> <uniform|cluster> [tick file]";
        if (args.Length < 4 || args[0] is not ("upload" or "zoom"))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var count = (long)double.Parse(args[2], CultureInfo.InvariantCulture);
        var file = args.Length > 4 && args[4].Length > 0 ? args[4] : null;
        TickTimer.Begin();
        try
        {
            return args[0] == "upload"
                ? Upload(args[1], count, double.Parse(args[3], CultureInfo.InvariantCulture), file)
                : Zoom(args[1], count, args[3] == "uniform" ? "uniform" : "clustered", file);
        }
        finally
        {
            _ = TickTimer.Report();
            TickTimer.End();
        }
    }

    /// <summary>
    /// The upload of a tick shared by two engines (requirement R-1, design §8.4 "1 tick の送り"): after 30 still ticks, engine
    /// 0 pans for 300 ticks, its view's center moving by the share given of the view's width a tick across the data (x and y
    /// back and forth, y at 0.37 of x's speed, so that its path keeps leaving the pages it has); at the 60th tick engine 1's
    /// view jumps to a part of the data it has not drawn; after the pan, 300 still ticks.
    /// </summary>
    private static int Upload(string directory, long count, double pan, string? file)
    {
        const int Still = 30;
        const int Pan = 300;
        const int After = 300;
        const int Jump = 60;
        var (x, y, table, made) = Open(directory, count, "uniform");
        using var xColumn = x;
        using var yColumn = y;
        Console.WriteLine(made);
        PlotSpec Make() =>
            Plot.Create(table)
                .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Size(1).Opacity(0.6).Draw(PointDraw.Points))
                .ScaleX(Scale.Linear().WithDomain(0, PointFiles.Side))
                .ScaleY(Scale.Linear().WithDomain(0, PointFiles.Side))
                .Build();

        using var device = D3D11Backend.Create();
        var cache = device.Images;
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        var engines = new List<PlotEngine>();
        try
        {
            _ = DensityScene.Warm(device);
            var width = PointFiles.Side / 5;
            PanelView2D At(double left, double bottom) => new(ViewRange.FromValues(left, left + width), ViewRange.FromValues(bottom, bottom + width));

            // Engine 0 starts at the lower left fifth; engine 1 at the middle of the left column, and jumps to its upper left.
            var start0 = At(0, 0);
            var (start1, jumped1) = (At(0, 2 * width), At(0, 4 * width));
            for (var k = 0; k < 2; k++)
            {
                engines.Add(new PlotEngine(device, 1920, 1080, 1, pool));
                engines[k].SetPlot(Make());
            }

            // A view needs the plot's layout: each engine draws its first frame at the whole view.
            var marks = 0L;
            foreach (var engine in engines)
            {
                engine.RenderFrame(TimeSpan.FromTicks(++marks));
            }

            engines[0].Views.SetView(Panel, start0);
            engines[1].Views.SetView(Panel, start1);
            if (!Settle(engines, ref marks, out var settled))
            {
                return 1;
            }

            Console.WriteLine(settled);
            var total = Still + Pan + After;
            var views0 = new PanelView2D[total];
            for (var t = 0; t < total; t++)
            {
                var moved = Math.Clamp(t - Still, 0, Pan) * pan * width;
                views0[t] = At(Bounce(moved, 4 * width), Bounce(0.37 * moved, 4 * width));
            }

            var (bytes0, bytes1, tickBytes) = (new long[total], new long[total], new long[total]);
            var (provisional0, provisional1) = (new bool[total], new bool[total]);
            var (skipped, cpu, allocated) = (new int[total], new double[total], new long[total]);
            var (missed1, fraction) = (new int[total], new double[total]);
            var load = MachineLoad.Now();
            var from = DateTime.Now;
            for (var t = 0; t < total; t++)
            {
                var start = Stopwatch.GetTimestamp();
                var before = GC.GetAllocatedBytesForCurrentThread();
                var mark = TimeSpan.FromTicks(++marks);
                engines[0].Views.SetView(Panel, views0[t]);
                if (t == Jump)
                {
                    engines[1].Views.SetView(Panel, jumped1);
                }

                // The tick's upload counts from 0 at its start (design §8.4): engine 0 starts the tick, so its bytes are the
                // count after its frame, and engine 1's what its frame added.
                engines[0].RenderFrame(mark);
                bytes0[t] = cache.BytesThisTick;
                engines[1].RenderFrame(mark);
                missed1[t] = cache.Points.MissedThisFrame;
                tickBytes[t] = cache.BytesThisTick;
                bytes1[t] = tickBytes[t] - bytes0[t];
                allocated[t] = GC.GetAllocatedBytesForCurrentThread() - before;
                cpu[t] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                (provisional0[t], provisional1[t]) = (engines[0].IsProvisional, engines[1].IsProvisional);
                skipped[t] = (engines[0].LastFrameSkipped ? 1 : 0) + (engines[1].LastFrameSkipped ? 2 : 0);
                fraction[t] = engines[1].PointFraction;
                Pace(start);
            }

            var to = DateTime.Now;
            var (others, own) = MachineLoad.CoresSince(load);
            if (file is not null)
            {
                var rows = new List<string>(total + 1)
                {
                    "tick,phase,bytes0,bytes1,tick_bytes,provisional0,provisional1,skipped0,skipped1,missed1,point_fraction1,cpu_ms,allocated",
                };
                for (var t = 0; t < total; t++)
                {
                    var phase =
                        t < Still ? "still"
                        : t < Still + Pan ? "pan"
                        : "after";
                    rows.Add(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{t},{phase},{bytes0[t]},{bytes1[t]},{tickBytes[t]},{(provisional0[t] ? 1 : 0)},{(provisional1[t] ? 1 : 0)},{skipped[t] & 1},{skipped[t] >> 1},{missed1[t]},{fraction[t]:F4},{cpu[t]:F3},{allocated[t]}"
                        )
                    );
                }

                File.WriteAllLines(file, rows);
            }

            // Engine 1 from its jump: the ticks with bytes during engine 0's pan, its bytes then, and the first tick from
            // which it stays not provisional to the end, counted from the jump and from the end of the pan.
            var panEnd = Still + Pan;
            var (sentDuringPan, ticksWithBytes) = (0L, 0);
            for (var t = Jump; t < panEnd; t++)
            {
                sentDuringPan += bytes1[t];
                ticksWithBytes += bytes1[t] > 0 ? 1 : 0;
            }

            var clear = total;
            while (clear > Jump && !provisional1[clear - 1])
            {
                clear--;
            }

            var panning = tickBytes.AsSpan(Still, Pan).ToArray();
            var engine0Pan = bytes0.AsSpan(Still, Pan).ToArray();
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"tick upload pan={pan} of the view's width a tick: ran {Clock(from)} to {Clock(to)}; tick bytes max={tickBytes.Max()} (bound {ResidencyCache.FrameUpload}), ticks over the bound {tickBytes.Count(b => b > ResidencyCache.FrameUpload)}, during the pan p50={RankOf(panning, 0.5)} p95={RankOf(panning, 0.95)} max={panning.Max()}; engine 0 during the pan p50={RankOf(engine0Pan, 0.5)} max={engine0Pan.Max()}, provisional {provisional0.AsSpan(Still, Pan).ToArray().Count(p => p)} of {Pan} ticks"
                )
            );
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"engine 1 from the jump (tick {Jump}) to the end of the pan (tick {panEnd}): sent {sentDuringPan} bytes in {ticksWithBytes} of {panEnd - Jump} ticks; provisional {provisional1.AsSpan(Jump, panEnd - Jump).ToArray().Count(p => p)} ticks; not provisional from tick {(clear >= total ? "none" : clear.ToString(CultureInfo.InvariantCulture))} to the end ({(clear >= total ? "never" : (clear - Jump).ToString(CultureInfo.InvariantCulture))} ticks after the jump, {(clear >= total ? "never" : (clear - panEnd).ToString(CultureInfo.InvariantCulture))} after the end of the pan); sent after the pan {bytes1.AsSpan(panEnd).ToArray().Sum()} bytes; point fraction at the end {fraction[total - 1]:F4}"
                )
            );
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"skipped ticks: engine 0 {skipped.Count(s => (s & 1) != 0)}, engine 1 {skipped.Count(s => (s & 2) != 0)}; tick cpu p50={Percentile(cpu, 0.5):F3} p95={Percentile(cpu, 0.95):F3} max={cpu.Max():F3} ms; allocated {allocated.Sum()} bytes over {total} ticks; other processes' cores {others:F2}, this process's {own:F2}; pages {cache.Points.PagesInUse} ({cache.Points.BytesInUse} bytes of a budget of {cache.Budget})"
                )
            );
            return 0;
        }
        finally
        {
            foreach (var engine in engines)
            {
                engine.Dispose();
            }

            pool.Dispose();
        }
    }

    /// <summary>
    /// The density zoom of two engines over the same data (requirement P-3 with two plans): the density scene's zoom script
    /// (whole view into 1e-4 of the range and back, 300 ticks a round), engine 1 half a round behind engine 0, Auto layers;
    /// 120 ticks of warm-up and 600 measured.
    /// </summary>
    private static int Zoom(string directory, long count, string distribution, string? file)
    {
        const int Measured = 600;
        var (x, y, table, made) = Open(directory, count, distribution);
        using var xColumn = x;
        using var yColumn = y;
        Console.WriteLine(made);
        var (lo, hi) = distribution == "uniform" ? (0.0, PointFiles.Side) : (-PointFiles.OutlierReach, PointFiles.OutlierReach);
        PlotSpec Make() =>
            Plot.Create(table)
                .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Auto))
                .ScaleX(Scale.Linear().WithDomain(lo, hi))
                .ScaleY(Scale.Linear().WithDomain(lo, hi))
                .Build();

        using var device = D3D11Backend.Create();
        var engines = new List<PlotEngine>();
        try
        {
            _ = DensityScene.Warm(device);

            // Each engine's index is built in turn, as the density scene shows one plot: the engine's frames until one is
            // not provisional.
            for (var k = 0; k < 2; k++)
            {
                engines.Add(new PlotEngine(device, 1920, 1080));
                Console.WriteLine($"engine {k}:");
                if (DensityScene.Show(engines[k], device, Make()) < 0)
                {
                    return 1;
                }
            }

            var total = Warmup + Measured;
            var (script, _) = DensityScene.Script("zoom", lo, hi, total + (Round / 2));
            var number = new long[total, 2];
            var first = device.FramesBegun;
            var gpu = new double[(2 * (total + Flush)) + 16];
            Array.Fill(gpu, double.NaN);
            device.Timer.TestTimed = time =>
            {
                var at = time.Frame - first;
                if (at >= 0 && at < gpu.Length)
                {
                    gpu[at] = time.Duration.TotalMilliseconds;
                }
            };
            var (cpu, frameCpu, kinds) = (new double[total], new double[total, 2], new char[total, 2]);
            var (provisional, allocated, marks) = (new bool[total, 2], new long[total], 0L);
            var load = MachineLoad.Now();
            var from = DateTime.Now;
            for (var t = 0; t < total; t++)
            {
                var start = Stopwatch.GetTimestamp();
                var before = GC.GetAllocatedBytesForCurrentThread();
                var mark = TimeSpan.FromTicks(++marks);
                for (var k = 0; k < 2; k++)
                {
                    var begun = Stopwatch.GetTimestamp();
                    number[t, k] = device.FramesBegun - first;
                    engines[k].Views.SetView(Panel, script[k == 0 ? t + (Round / 2) : t]);
                    engines[k].RenderFrame(mark);
                    frameCpu[t, k] = Stopwatch.GetElapsedTime(begun).TotalMilliseconds;

                    // A skipped frame begins no frame on the GPU: the number read before it is the next frame's.
                    number[t, k] = engines[k].LastFrameSkipped ? -1 : number[t, k];
                    kinds[t, k] = engines[k].LastFrameSkipped ? 'S' : DensityScene.KindOf(engines[k].Plan!.List);
                    provisional[t, k] = engines[k].IsProvisional;
                }

                allocated[t] = GC.GetAllocatedBytesForCurrentThread() - before;
                cpu[t] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Pace(start);
            }

            var to = DateTime.Now;
            var (others, own) = MachineLoad.CoresSince(load);

            // The last frames' times come some frames later: draw more ticks at the last views, not counted.
            for (var extra = 0; extra < Flush; extra++)
            {
                var start = Stopwatch.GetTimestamp();
                foreach (var engine in engines)
                {
                    engine.RenderFrame(TimeSpan.FromTicks(++marks));
                }

                Pace(start);
            }

            device.Timer.TestTimed = null;
            var (tickSum, untimed) = (new List<double>(), 0);
            var engineSum = new[] { new List<double>(), new List<double>() };
            var (density, raw, skips, provisionals) = (new int[2], new int[2], new int[2], new int[2]);
            var rows = new List<string>(Measured + 1)
            {
                "tick,kind0,kind1,cpu_ms,cpu0_ms,cpu1_ms,gpu0_ms,gpu1_ms,provisional0,provisional1,allocated",
            };
            for (var t = Warmup; t < total; t++)
            {
                var (summed, all, drew) = (0.0, true, false);
                var times = new double[2];
                for (var k = 0; k < 2; k++)
                {
                    times[k] = number[t, k] < 0 ? double.NaN : gpu[number[t, k]];
                    density[k] += kinds[t, k] == 'D' ? 1 : 0;
                    raw[k] += kinds[t, k] is 'P' or 'B' ? 1 : 0;
                    skips[k] += kinds[t, k] == 'S' ? 1 : 0;
                    provisionals[k] += provisional[t, k] ? 1 : 0;
                    if (number[t, k] < 0)
                    {
                        continue;
                    }

                    drew = true;
                    all &= !double.IsNaN(times[k]);
                    if (!double.IsNaN(times[k]))
                    {
                        summed += times[k];
                        engineSum[k].Add(frameCpu[t, k] + times[k]);
                    }
                }

                if (all && drew)
                {
                    tickSum.Add(cpu[t] + summed);
                }
                else
                {
                    untimed++;
                }

                rows.Add(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{t - Warmup},{kinds[t, 0]},{kinds[t, 1]},{cpu[t]:F3},{frameCpu[t, 0]:F3},{frameCpu[t, 1]:F3},{times[0]:F3},{times[1]:F3},{(provisional[t, 0] ? 1 : 0)},{(provisional[t, 1] ? 1 : 0)},{allocated[t]}"
                    )
                );
            }

            if (file is not null)
            {
                File.WriteAllLines(file, rows);
            }

            var text = new StringBuilder(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"tick zoom {count} {distribution}: ran {Clock(from)} to {Clock(to)}; tick cpu+gpu n={tickSum.Count} p50={Percentile([.. tickSum], 0.5):F3} p95={Percentile([.. tickSum], 0.95):F3} max={(tickSum.Count == 0 ? double.NaN : tickSum.Max()):F3} ms ({untimed} ticks not timed whole); tick cpu p95={Percentile(cpu.AsSpan(Warmup).ToArray(), 0.95):F3} ms"
                )
            );
            for (var k = 0; k < 2; k++)
            {
                _ = text.Append(
                    CultureInfo.InvariantCulture,
                    $"; engine {k} frame cpu+gpu n={engineSum[k].Count} p50={Percentile([.. engineSum[k]], 0.5):F3} p95={Percentile([.. engineSum[k]], 0.95):F3} max={(engineSum[k].Count == 0 ? double.NaN : engineSum[k].Max()):F3} ms, density {density[k]}, raw {raw[k]}, skipped {skips[k]}, provisional {provisionals[k]}"
                );
            }

            _ = text.Append(
                CultureInfo.InvariantCulture,
                $"; allocated in the last round {allocated.AsSpan(total - Round).ToArray().Sum()} bytes; other processes' cores {others:F2}, this process's {own:F2}"
            );
            Console.WriteLine(text.ToString());
            return 0;
        }
        finally
        {
            foreach (var engine in engines)
            {
                engine.Dispose();
            }
        }
    }

    /// <summary>Opens the density scene's files of the count and the distribution, writing them when missing; returns the columns, a table of them, and a line that says where they came from.</summary>
    private static (Column<float> X, Column<float> Y, DataTable Table, string Made) Open(string directory, long count, string distribution)
    {
        _ = Directory.CreateDirectory(directory);
        var made = Stopwatch.StartNew();
        var (xPath, yPath, written) = DensityScene.Ensure(directory, count, distribution);
        var x = Column.MapFile<float>(xPath);
        var y = Column.MapFile<float>(yPath);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        return (
            x,
            y,
            table,
            string.Create(
                CultureInfo.InvariantCulture,
                $"files: {xPath} and {yPath}, seed {DensityScene.Seed}, {(written ? $"written now in {made.Elapsed.TotalSeconds:F1} s" : "kept")}"
            )
        );
    }

    /// <summary>
    /// Draws marked ticks until no engine is provisional and every index is complete, for 60 ticks; false past the deadline.
    /// </summary>
    private static bool Settle(List<PlotEngine> engines, ref long marks, out string line)
    {
        var shown = Stopwatch.StartNew();
        var (steady, ticks) = (0, 0);
        while (steady < 60)
        {
            if (shown.Elapsed > Deadline)
            {
                line = "the engines did not settle before the deadline";
                Console.Error.WriteLine(line);
                return false;
            }

            var start = Stopwatch.GetTimestamp();
            var mark = TimeSpan.FromTicks(++marks);
            foreach (var engine in engines)
            {
                engine.RenderFrame(mark);
            }

            ticks++;
            steady = engines.All(Settled) ? steady + 1 : 0;
            Pace(start);
        }

        line = string.Create(CultureInfo.InvariantCulture, $"settled: {shown.Elapsed.TotalSeconds:F1} s, {ticks} ticks");
        return true;
    }

    private static bool Settled(PlotEngine engine) =>
        !engine.IsProvisional && engine.Plan?.Layers is { Count: > 0 } layers && layers[0] is IndexedPointPlan { SpatialIndex.IsComplete: true };

    // A distance walked back and forth over [0, span].
    private static double Bounce(double distance, double span)
    {
        var at = distance % (2 * span);
        return at <= span ? at : (2 * span) - at;
    }

    private static double Percentile(double[] values, double share) => values.Length == 0 ? double.NaN : PointsScene.Percentile(values, share);

    private static long RankOf(long[] values, double share)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * share))];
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

    private static string Clock(DateTime time) =>
        string.Create(CultureInfo.InvariantCulture, $"{time.Hour:D2}:{time.Minute:D2}:{time.Second:D2}.{time.Millisecond:D3}");
}
