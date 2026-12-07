using System.Diagnostics;
using System.Globalization;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.DataPath;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scene of spike Issue #761 (design §5.5.2 "tick の時間の和", "境目"): where the GPU time of a raw-point frame leaves
/// the predicted time. One or two <see cref="PlotEngine"/>s of 1,920 × 1,080 on one D3D11 backend, each an Auto point layer
/// over the density scene's uniform seeded files mapped from disk, drawn in turn each tick with the tick's mark, a tick
/// every 16.7 ms or more, as row R3b4's "tick zoom" scene (Issue #758) draws them. First the density scene's zoom script,
/// 120 ticks of warm-up and 600 measured, engine 1 half a round behind engine 0. Then the held views: the views of the
/// zoom-out half of the script nearest to the counts in view of <see cref="Targets"/>, each held in
/// <see cref="Cycles"/> cycles of <see cref="Rest"/> ticks at the script's deepest view (the GPU's clock falls) and
/// <see cref="Hold"/> ticks at the view (the clock rises), engine 1, when there is one, at the deepest view throughout.
/// Every view moves by a millionth of its width every other tick, so that each frame draws. One row a frame of each engine
/// goes to the file: the time of day at the frame's start and end, for the GPU clock log of nvidia-smi; the GPU time; what
/// the layer's choice read (the upper count, the largest bin, the predicted time and its terms); the plan's tick sum and the
/// other plans' terms; the backend's time scale; the points of the resident runs recorded, and of those whose page is on the
/// GPU (a run of a page not on the GPU yet draws nothing); the bytes the frame staged; and the provisional mark.
/// </summary>
/// <remarks>
/// Spike Issue #767 (design §5.5.2 "クロックを追う比") adds: the candidate of the ratio that follows the GPU's clock from
/// <c>HYPERPLOT_CLOCK</c> ("off", the form of main, or "floor:halving", the floor of a frame's estimate in ms and the
/// seconds in which the ratio halves); with <c>HYPERPLOT_CLOCK_LIST</c> ("label=candidate;…"), only the zoom script, once
/// for each candidate in turn, the list started at <c>HYPERPLOT_CLOCK_ROUND</c> modulo its length, each after
/// <see cref="Rest"/> ticks at the script's first views with the ratio at 1, to a file of its own each; the engine count
/// "lead", one engine whose frame and a copy of its target into a host's shared surface are one outermost frame, as WPF's
/// view draws, at held views 3 and 4 in blocks with and without the copy; and the columns of the ratio the layer used, the
/// ratio a time gave in the frame, the time and the bytes of the clock's stage, and the bytes the frame allocated.
/// Spike Issue #778 (Issue #759 decisions 18 to 21) adds: the candidate "floor:halving:W:cap", whose layer that went back
/// to raw points as the ratio decayed gives no ratio for W seconds and, after a trial that failed, waits twice as long
/// before the next, up to cap seconds; the columns of the trials started and failed so far; and the engine count "rise",
/// one engine in <see cref="RiseEpisodes"/> episodes of <see cref="Rest"/> ticks at the script's deepest view or with no
/// frame at all, in turn, then <see cref="Hold"/> ticks at held view 4 or 2, for the time the GPU's clock takes to rise
/// from P8 to P0 once raw points are drawn without a pause (Issue #759 decision 19). Spike Issue #783 adds the column of
/// the share of the threshold the layer's count goes back under (decision 23: 1 after the time made it a density).
/// </remarks>
internal static class EstimateScene
{
    private const int Warmup = 120;
    private const int Measured = 600;
    private const int Round = 300;
    private const int Flush = 48;
    private const int Rest = 240;
    private const int Hold = 300;
    private const int Cycles = 3;
    private const int LeadBlocks = 4;
    private const int RiseEpisodes = 48;
    private static readonly double[] Targets = [1e6, 2e6, 4e6, 6e6, 8.5e6];
    private static readonly int[] LeadViews = [3, 4];
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>Runs the scene; returns the exit code.</summary>
    /// <param name="args">The folder of the data files, the count, "one", "two", or "lead", and the file for one row a frame.</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 4 || args[2] is not ("one" or "two" or "lead" or "rise"))
        {
            Console.Error.WriteLine("estimate <dir> <count> <one|two|lead|rise> <frame file>");
            return 2;
        }

        var count = (long)double.Parse(args[1], CultureInfo.InvariantCulture);
        TickTimer.Begin();
        try
        {
            return Measure(args[0], count, args[2], args[3]);
        }
        finally
        {
            _ = TickTimer.Report();
            TickTimer.End();
        }
    }

    private static int Measure(string directory, long count, string mode, string file)
    {
        var engineCount = mode == "two" ? 2 : 1;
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
        var (lo, hi) = (0.0, PointFiles.Side);
        PlotSpec Make() =>
            Plot.Create(table)
                .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Auto))
                .ScaleX(Scale.Linear().WithDomain(lo, hi))
                .ScaleY(Scale.Linear().WithDomain(lo, hi))
                .Build();

        using var device = D3D11Backend.Create();
        var engines = new List<PlotEngine>();
        D3D11SharedSurface? surface = null;
        try
        {
            _ = DensityScene.Warm(device);
            for (var k = 0; k < engineCount; k++)
            {
                engines.Add(new PlotEngine(device, 1920, 1080));
                Console.WriteLine($"engine {k}:");
                if (DensityScene.Show(engines[k], device, Make()) < 0)
                {
                    return 1;
                }
            }

            // The zoom script, then the held views: each tick's view of each engine, its phase, and the held view's number.
            var zoomTicks = Warmup + Measured;
            var (script, spans) = DensityScene.Script("zoom", lo, hi, zoomTicks + (Round / 2));
            var deepest = script[Round / 2];
            var held = new int[Targets.Length];
            for (var v = 0; v < Targets.Length; v++)
            {
                var best = Round / 2;
                for (var f = Round / 2; f < Round; f++)
                {
                    var n = count * Math.Pow(spans[f] / (hi - lo), 2);
                    var bestN = count * Math.Pow(spans[best] / (hi - lo), 2);
                    best = Math.Abs(Math.Log(n / Targets[v])) < Math.Abs(Math.Log(bestN / Targets[v])) ? f : best;
                }

                held[v] = best;
            }

            for (var v = 0; v < Targets.Length; v++)
            {
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"held view {v}: script frame {held[v]}, width {spans[held[v]] / (hi - lo):E4} of the range, {count * Math.Pow(spans[held[v]] / (hi - lo), 2):E3} points in view at a uniform density"
                    )
                );
            }

            var candidate = Environment.GetEnvironmentVariable("HYPERPLOT_CLOCK") ?? "off";
            Apply(device.Tick, candidate);
            var list = Environment.GetEnvironmentVariable("HYPERPLOT_CLOCK_LIST");
            if (mode == "lead")
            {
                surface = new D3D11SharedSurface(device, 1920, 1080);
                var leadTotal = LeadViews.Length * (Rest + (LeadBlocks * Hold));
                var (lv, lp, ln, copies) = (new PanelView2D[leadTotal, 1], new char[leadTotal], new int[leadTotal], new bool[leadTotal]);
                var t = 0;
                for (var i = 0; i < LeadViews.Length; i++)
                {
                    for (var j = 0; j < Rest + (LeadBlocks * Hold); j++, t++)
                    {
                        lv[t, 0] = Moved(script[held[LeadViews[i]]], t);
                        var block = j < Rest ? -1 : (j - Rest) / Hold;
                        copies[t] = block >= 0 && block % 2 == 0;
                        (lp[t], ln[t]) = (
                            block < 0 ? 'W'
                            : copies[t] ? 'C'
                            : 'N',
                            LeadViews[i]
                        );
                    }
                }

                Console.WriteLine($"lead: clock {candidate}");
                return Record(device, engines, lv, lp, ln, leadTotal, file, $"lead {count}", copies, surface, null);
            }

            if (mode == "rise")
            {
                // Episodes of a rest, at the deepest view ('L') or with no frame ('I') in turn, then raw points held at view
                // 4 or 2, two episodes each in turn: the phase is the rest's kind, then 'H'; the number is the episode's.
                var riseTotal = RiseEpisodes * (Rest + Hold);
                var (rv, rp, rn, idle) = (new PanelView2D[riseTotal, 1], new char[riseTotal], new int[riseTotal], new bool[riseTotal]);
                var t = 0;
                for (var e = 0; e < RiseEpisodes; e++)
                {
                    var (light, view) = (e % 2 == 0, (e / 2) % 2 == 0 ? 4 : 2);
                    for (var i = 0; i < Rest + Hold; i++, t++)
                    {
                        var holding = i >= Rest;
                        rv[t, 0] = Moved(holding ? script[held[view]] : deepest, t);
                        idle[t] = !holding && !light;
                        (rp[t], rn[t]) = (
                            holding ? 'H'
                            : light ? 'L'
                            : 'I',
                            (e * 10) + view
                        );
                    }
                }

                Console.WriteLine($"rise: clock {candidate}");
                return Record(device, engines, rv, rp, rn, riseTotal, file, $"rise {count}", null, null, idle);
            }

            if (list is not null)
            {
                // The zoom alone, once for each candidate, after a rest at the script's first views with the ratio at 1.
                var entries = list.Split(';', StringSplitOptions.RemoveEmptyEntries);
                var first = int.Parse(Environment.GetEnvironmentVariable("HYPERPLOT_CLOCK_ROUND") ?? "0", CultureInfo.InvariantCulture);
                var screen = Rest + zoomTicks;
                for (var e = 0; e < entries.Length; e++)
                {
                    var entry = entries[(first + e) % entries.Length];
                    var (label, value) = (
                        entry[..entry.IndexOf('=', StringComparison.Ordinal)],
                        entry[(entry.IndexOf('=', StringComparison.Ordinal) + 1)..]
                    );
                    Apply(device.Tick, value);
                    device.Tick.ResetClock();
                    var (sv, sp, sn) = (new PanelView2D[screen, engineCount], new char[screen], new int[screen]);
                    for (var t = 0; t < screen; t++)
                    {
                        var z = t - Rest;
                        for (var k = 0; k < engineCount; k++)
                        {
                            var at = k == 0 ? Math.Max(z, 0) + (Round / 2) : Math.Max(z, 0);
                            sv[t, k] = z < 0 ? Moved(script[k == 0 ? Round / 2 : 0], t) : script[at];
                        }

                        (sp[t], sn[t]) = (z < 0 ? 'R' : 'Z', z < Warmup ? -1 : z - Warmup);
                    }

                    Console.WriteLine($"candidate {label}: clock {value}");
                    var code = Record(device, engines, sv, sp, sn, screen, $"{file}.{label}.csv", $"screen {label} {count}", null, null, null);
                    if (code != 0)
                    {
                        return code;
                    }
                }

                return 0;
            }

            var total = zoomTicks + (Targets.Length * Cycles * (Rest + Hold));
            var (views, phases, numbers) = (new PanelView2D[total, engineCount], new char[total], new int[total]);
            for (var t = 0; t < zoomTicks; t++)
            {
                for (var k = 0; k < engineCount; k++)
                {
                    views[t, k] = script[k == 0 ? t + (Round / 2) : t];
                }

                (phases[t], numbers[t]) = ('Z', t < Warmup ? -1 : t - Warmup);
            }

            var at2 = zoomTicks;
            for (var v = 0; v < Targets.Length; v++)
            {
                for (var c = 0; c < Cycles; c++)
                {
                    for (var i = 0; i < Rest + Hold; i++, at2++)
                    {
                        var holding = i >= Rest;
                        views[at2, 0] = Moved(holding ? script[held[v]] : deepest, at2);
                        if (engineCount == 2)
                        {
                            views[at2, 1] = Moved(deepest, at2);
                        }

                        (phases[at2], numbers[at2]) = (holding ? 'H' : 'R', (v * Cycles) + c);
                    }
                }
            }

            Console.WriteLine($"clock {candidate}");
            return Record(device, engines, views, phases, numbers, total, file, $"estimate {count} uniform", null, null, null);
        }
        finally
        {
            foreach (var engine in engines)
            {
                engine.Dispose();
            }

            surface?.Dispose();
        }
    }

    // A candidate of the ratio that follows the clock: "off", "floor:halving" (spike Issue #767, no trial), or
    // "floor:halving:W:cap" (spike Issue #778), with ":k" after it for the fed frames whose least ratio a rise takes (spike
    // Issue #784; 2 when left out).
    private static void Apply(FrameTick tick, string candidate)
    {
        if (candidate == "off")
        {
            tick.ClockFollows = false;
            return;
        }

        var parts = candidate.Split(':');
        tick.ClockFollows = true;
        tick.ClockFloor = double.Parse(parts[0], CultureInfo.InvariantCulture);
        tick.ClockHalving = double.Parse(parts[1], CultureInfo.InvariantCulture);
        tick.RiseFrames = parts.Length >= 5 ? int.Parse(parts[4], CultureInfo.InvariantCulture) : 2;
        (tick.TrialSeconds, tick.WaitCap) =
            parts.Length >= 4 ? (double.Parse(parts[2], CultureInfo.InvariantCulture), double.Parse(parts[3], CultureInfo.InvariantCulture)) : (0, 0);
    }

    // Draws the ticks, one row a frame to the file, and the summary line.
    private static int Record(
        D3D11Backend device,
        List<PlotEngine> engines,
        PanelView2D[,] views,
        char[] phases,
        int[] numbers,
        int total,
        string file,
        string name,
        bool[]? copies,
        D3D11SharedSurface? surface,
        bool[]? idle
    )
    {
        var engineCount = engines.Count;
        var rows = total * engineCount;
        var first = device.FramesBegun;
        var gpu = new double[(engineCount * (total + Flush)) + 64];
        Array.Fill(gpu, double.NaN);
        device.Timer.TestTimed = time =>
        {
            var slot = time.Frame - first;
            if (slot >= 0 && slot < gpu.Length)
            {
                gpu[slot] = time.Duration.TotalMilliseconds;
            }
        };
        var (began, ended, cpu) = (new DateTime[rows], new DateTime[rows], new double[rows]);
        var (frame, kinds, provisional) = (new long[rows], new char[rows], new bool[rows]);
        var (recorded, drawn, runs, upper, bin) = (new long[rows], new long[rows], new int[rows], new long[rows], new double[rows]);
        var (predicted, terms, role, density) = (new double[rows], new double[rows], new int[rows], new bool[rows]);
        var (tickTime, othersTime, scale) = (new double[rows], new double[rows], new double[rows]);
        var (bytes, pages, missed) = (new long[rows], new int[rows], new int[rows]);
        var (ratio, sample, clockUs, clockBytes, allocated) = (new double[rows], new double[rows], new double[rows], new long[rows], new long[rows]);
        var (trials, failed, band) = (new long[rows], new long[rows], new double[rows]);
        var cache = device.Images;
        var tick = device.Tick;
        var marks = 0L;
        var load = MachineLoad.Now();
        var from = DateTime.Now;
        for (var t = 0; t < total; t++)
        {
            var start = Stopwatch.GetTimestamp();
            var mark = TimeSpan.FromTicks(++marks);
            var staged = 0L;
            for (var k = 0; k < engineCount; k++)
            {
                var r = (t * engineCount) + k;
                var engine = engines[k];
                if (idle is not null && idle[t])
                {
                    // A tick with no frame: the GPU idles (the "rise" episodes' rest).
                    (frame[r], kinds[r], began[r], ended[r], ratio[r], sample[r]) = (-1, 'I', DateTime.Now, DateTime.Now, double.NaN, double.NaN);
                    (trials[r], failed[r]) = (tick.Trials, tick.TrialsFailed);
                    continue;
                }

                engine.Views.SetView(Panel, views[t, k]);
                frame[r] = device.FramesBegun - first;
                began[r] = DateTime.Now;
                var (samples, clockTicks, clockAlloc) = (tick.ClockSamples, tick.ClockTicks, tick.ClockBytes);
                var begun = Stopwatch.GetTimestamp();
                var before = GC.GetAllocatedBytesForCurrentThread();
                if (copies is not null && copies[t])
                {
                    using (device.BeginFrame())
                    {
                        engine.RenderFrame(mark);
                        if (!engine.LastFrameSkipped)
                        {
                            surface!.Present(engine.Target);
                        }
                    }

                    _ = surface!.TryTakeCompleted(out _);
                }
                else
                {
                    engine.RenderFrame(mark);
                }

                allocated[r] = GC.GetAllocatedBytesForCurrentThread() - before;
                cpu[r] = Stopwatch.GetElapsedTime(begun).TotalMilliseconds;
                ended[r] = DateTime.Now;
                sample[r] = tick.ClockSamples != samples ? tick.LastClockSample : double.NaN;
                clockUs[r] = (tick.ClockTicks - clockTicks) * 1e6 / Stopwatch.Frequency;
                clockBytes[r] = tick.ClockBytes - clockAlloc;

                // A skipped frame begins no frame on the GPU. The tick's bytes count from 0 at its start: this frame's
                // are what it added.
                frame[r] = engine.LastFrameSkipped ? -1 : frame[r];
                var plan = engine.Plan!;
                kinds[r] = engine.LastFrameSkipped ? 'S' : DensityScene.KindOf(plan.List);
                provisional[r] = engine.IsProvisional;
                (recorded[r], drawn[r], runs[r]) = (DensityScene.Drawn(plan.List), OnGpu(plan.List), plan.List.ResidentRuns.Length);
                ratio[r] = double.NaN;
                if (plan.Layers.Count > 0 && plan.Layers[0] is IndexedPointPlan part)
                {
                    var choice = part.Switch;
                    (upper[r], bin[r], predicted[r], terms[r]) = (choice.LastCount, choice.LastLargestBin, choice.LastTime, choice.Terms);
                    (role[r], density[r], ratio[r]) = ((int)choice.Role, choice.Density, choice.TimeScale / tick.GpuTimeScale);
                    band[r] = choice.CountBand;
                }

                (tickTime[r], othersTime[r], scale[r]) = (plan.Budget.LastTickTime, plan.Budget.LastOthersTime, tick.GpuTimeScale);
                (bytes[r], staged) = (cache.BytesThisTick - staged, cache.BytesThisTick);
                (pages[r], missed[r]) = (cache.Points.PagesInUse, cache.Points.MissedThisFrame);
                (trials[r], failed[r]) = (tick.Trials, tick.TrialsFailed);
            }

            Pace(start);
        }

        var to = DateTime.Now;
        var (others, own) = MachineLoad.CoresSince(load);

        // The last frames' times come some frames later: draw more ticks at the last views, not counted.
        for (var extra = 0; extra < Flush; extra++)
        {
            var start = Stopwatch.GetTimestamp();
            var mark = TimeSpan.FromTicks(++marks);
            for (var k = 0; k < engineCount; k++)
            {
                engines[k].Views.SetView(Panel, Moved(views[total - 1, k], extra));
                engines[k].RenderFrame(mark);
            }

            Pace(start);
        }

        device.Timer.TestTimed = null;
        var lines = new List<string>(rows + 1)
        {
            "tick,phase,number,engine,began,ended,kind,provisional,cpu_ms,gpu_ms,recorded,drawn,runs,upper_count,largest_bin,predicted_ms,terms_ms,role,density,tick_time_ms,others_time_ms,time_scale,bytes,pages,missed,ratio,sample,clock_us,clock_bytes,allocated,trials,failed,band",
        };
        var (raw, timed) = (0, 0);
        for (var t = 0; t < total; t++)
        {
            for (var k = 0; k < engineCount; k++)
            {
                var r = (t * engineCount) + k;
                var ms = frame[r] < 0 ? double.NaN : gpu[frame[r]];
                raw += kinds[r] is 'P' or 'B' ? 1 : 0;
                timed += double.IsNaN(ms) ? 0 : 1;
                lines.Add(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{t},{phases[t]},{numbers[t]},{k},{began[r]:HH:mm:ss.ffff},{ended[r]:HH:mm:ss.ffff},{kinds[r]},{(provisional[r] ? 1 : 0)},{cpu[r]:F3},{ms:F3},{recorded[r]},{drawn[r]},{runs[r]},{upper[r]},{bin[r]:F4},{predicted[r]:F4},{terms[r]:F4},{role[r]},{(density[r] ? 1 : 0)},{tickTime[r]:F4},{othersTime[r]:F4},{scale[r]:F3},{bytes[r]},{pages[r]},{missed[r]},{ratio[r]:F4},{sample[r]:F4},{clockUs[r]:F3},{clockBytes[r]},{allocated[r]},{trials[r]},{failed[r]},{band[r]:F1}"
                    )
                );
            }
        }

        File.WriteAllLines(file, lines);
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{name}, {engineCount} engine(s): ran {from:HH:mm:ss.fff} to {to:HH:mm:ss.fff}; {total} ticks, {rows} frames, {raw} with raw points, {timed} timed; other processes' cores {others:F2}, this process's {own:F2}"
            )
        );
        return 0;
    }

    // The points of the resident runs whose page is on the GPU: a run of a page not on it yet (slot −1) draws nothing.
    private static long OnGpu(RenderList list)
    {
        long points = 0;
        foreach (ref readonly var run in list.ResidentRuns)
        {
            points += run.Slot >= 0 ? run.Count : 0;
        }

        return points;
    }

    // The view moved by a millionth of its width on odd ticks, so that each frame draws.
    private static PanelView2D Moved(PanelView2D view, int tick)
    {
        var shift = (tick & 1) * 1e-6 * (view.X.HighValue - view.X.LowValue);
        return new(ViewRange.FromValues(view.X.LowValue + shift, view.X.HighValue + shift), view.Y);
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
}
