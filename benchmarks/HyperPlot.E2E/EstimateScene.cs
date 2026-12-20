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
/// GPU (a run of a page not on the GPU yet draws nothing); the bytes the frame staged; and the provisional mark. With
/// "clamp", both scales clamp, so that the raw path draws every point outside a view at the view's edges (Issue #712).
/// </summary>
/// <remarks>
/// Row R3b5 (Issue #759, docs/benchmarks/r3b5-clock-impl.md) adds the columns of the ratio that follows the GPU's clock, in
/// the form of spike #784's scene so that its analysis reads both: the ratio the layer used (its time scale over the
/// user's), the ratio a time fed in the frame's call, the bytes the call allocated, and the counts of the trials started,
/// missed, and hit so far over the engines, with the layer's trial, wait, and reason. The product counts no trial, so the
/// scene follows the layer's state after each frame as <c>DensitySwitch.Follow</c> does, on the frame's start time: a trial
/// starts when the layer goes on one; a trial that ran out (off it on raw points, or a density 1.5 s or more after it began)
/// starts the watch; a density that makes the wait grow is a miss (at the cap of the wait, a density by the time in the
/// watch, under 3 s after the trial began); raw points through 3 s a hit. A trial the layer was on before the scene
/// recorded counts no hit. The column of the band reads 1 for a density the time made and 0.8 otherwise.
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
    private static readonly double[] Targets = [1e6, 2e6, 4e6, 6e6, 8.5e6];
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>Runs the scene; returns the exit code.</summary>
    /// <param name="args">
    /// The folder of the data files, the count, "one" or "two" engines, the file for one row a frame, and "clamp" to clamp
    /// both axes (Issue #712: the raw points outside the view are drawn at its edges) or "free", the default.
    /// </param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 4 || args[2] is not ("one" or "two") || (args.Length > 4 && args[4] is not ("clamp" or "free")))
        {
            Console.Error.WriteLine("estimate <dir> <count> <one|two> <frame file> [clamp|free]");
            return 2;
        }

        var count = (long)double.Parse(args[1], CultureInfo.InvariantCulture);
        TickTimer.Begin();
        try
        {
            return Measure(args[0], count, args[2] == "two" ? 2 : 1, args[3], args.Length > 4 && args[4] == "clamp");
        }
        finally
        {
            _ = TickTimer.Report();
            TickTimer.End();
        }
    }

    private static int Measure(string directory, long count, int engineCount, string file, bool clamp)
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
        var (lo, hi) = (0.0, PointFiles.Side);
        PlotSpec Make() =>
            Plot.Create(table)
                .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Auto))
                .ScaleX(Scale.Linear().WithDomain(lo, hi) with { Clamp = clamp })
                .ScaleY(Scale.Linear().WithDomain(lo, hi) with { Clamp = clamp })
                .Build();

        using var device = D3D11Backend.Create();
        var engines = new List<PlotEngine>();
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

            var at = zoomTicks;
            for (var v = 0; v < Targets.Length; v++)
            {
                for (var c = 0; c < Cycles; c++)
                {
                    for (var i = 0; i < Rest + Hold; i++, at++)
                    {
                        var holding = i >= Rest;
                        views[at, 0] = Moved(holding ? script[held[v]] : deepest, at);
                        if (engineCount == 2)
                        {
                            views[at, 1] = Moved(deepest, at);
                        }

                        (phases[at], numbers[at]) = (holding ? 'H' : 'R', (v * Cycles) + c);
                    }
                }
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

            var rows = total * engineCount;
            var first = device.FramesBegun;
            var gpu = new double[(engineCount * (total + Flush)) + 64];
            Array.Fill(gpu, double.NaN);
            var tick = device.Tick;

            // The hook runs after the tick took the time: a fed frame moves the tick's last fed ratio and the one before it.
            var (lastFed, earlierFed, fed) = (double.NaN, double.NaN, double.NaN);
            device.Timer.TestTimed = time =>
            {
                var slot = time.Frame - first;
                if (slot >= 0 && slot < gpu.Length)
                {
                    gpu[slot] = time.Duration.TotalMilliseconds;
                }

                if (!Same(tick.LastFed, lastFed) || !Same(tick.EarlierFed, earlierFed))
                {
                    (lastFed, earlierFed, fed) = (tick.LastFed, tick.EarlierFed, tick.LastFed);
                }
            };
            var (ratio, sample, allocated) = (new double[rows], new double[rows], new long[rows]);
            var (trials, failed, hits, band) = (new long[rows], new long[rows], new long[rows], new double[rows]);
            var (onTrial, wait, why) = (new bool[rows], new double[rows], new int[rows]);
            var follow = new Follower[engineCount];
            var counts = default(Follower.Counts);
            var (began, ended, cpu) = (new DateTime[rows], new DateTime[rows], new double[rows]);
            var (frame, kinds, provisional) = (new long[rows], new char[rows], new bool[rows]);
            var (recorded, drawn, runs, upper, bin) = (new long[rows], new long[rows], new int[rows], new long[rows], new double[rows]);
            var (predicted, terms, role, density) = (new double[rows], new double[rows], new int[rows], new bool[rows]);
            var (tickTime, othersTime, scale) = (new double[rows], new double[rows], new double[rows]);
            var (bytes, pages, missed) = (new long[rows], new int[rows], new int[rows]);
            var cache = device.Images;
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
                    engine.Views.SetView(Panel, views[t, k]);
                    frame[r] = device.FramesBegun - first;
                    began[r] = DateTime.Now;
                    fed = double.NaN;
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    var begun = Stopwatch.GetTimestamp();
                    engine.RenderFrame(mark);
                    cpu[r] = Stopwatch.GetElapsedTime(begun).TotalMilliseconds;
                    allocated[r] = GC.GetAllocatedBytesForCurrentThread() - before;
                    ended[r] = DateTime.Now;
                    sample[r] = fed;
                    ratio[r] = double.NaN;

                    // A skipped frame begins no frame on the GPU. The tick's bytes count from 0 at its start: this frame's
                    // are what it added.
                    frame[r] = engine.LastFrameSkipped ? -1 : frame[r];
                    var plan = engine.Plan!;
                    kinds[r] = engine.LastFrameSkipped ? 'S' : DensityScene.KindOf(plan.List);
                    provisional[r] = engine.IsProvisional;
                    (recorded[r], drawn[r], runs[r]) = (DensityScene.Drawn(plan.List), OnGpu(plan.List), plan.List.ResidentRuns.Length);
                    if (plan.Layers.Count > 0 && plan.Layers[0] is IndexedPointPlan part)
                    {
                        var choice = part.Switch;
                        (upper[r], bin[r], predicted[r], terms[r]) = (choice.LastCount, choice.LastLargestBin, choice.LastTime, choice.Terms);
                        (role[r], density[r]) = ((int)choice.Role, choice.Density);
                        (ratio[r], onTrial[r], wait[r], why[r]) = (
                            choice.TimeScale / tick.GpuTimeScale,
                            choice.OnTrial,
                            choice.Wait.TotalMilliseconds,
                            (int)choice.Why
                        );
                        band[r] = choice.Why == DensitySwitch.Reason.Time ? 1 : DensitySwitch.Back;
                        if (!engine.LastFrameSkipped)
                        {
                            follow[k].See(choice, begun, ref counts);
                        }
                    }

                    (trials[r], failed[r], hits[r]) = (counts.Trials, counts.Misses, counts.Hits);

                    (tickTime[r], othersTime[r], scale[r]) = (plan.Budget.LastTickTime, plan.Budget.LastOthersTime, device.Tick.GpuTimeScale);
                    (bytes[r], staged) = (cache.BytesThisTick - staged, cache.BytesThisTick);
                    (pages[r], missed[r]) = (cache.Points.PagesInUse, cache.Points.MissedThisFrame);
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
                "tick,phase,number,engine,began,ended,kind,provisional,cpu_ms,gpu_ms,recorded,drawn,runs,upper_count,largest_bin,predicted_ms,terms_ms,role,density,tick_time_ms,others_time_ms,time_scale,bytes,pages,missed,ratio,sample,allocated,trials,failed,hits,band,on_trial,wait_ms,why",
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
                            $"{t},{phases[t]},{numbers[t]},{k},{began[r]:HH:mm:ss.ffff},{ended[r]:HH:mm:ss.ffff},{kinds[r]},{(provisional[r] ? 1 : 0)},{cpu[r]:F3},{ms:F3},{recorded[r]},{drawn[r]},{runs[r]},{upper[r]},{bin[r]:F4},{predicted[r]:F4},{terms[r]:F4},{role[r]},{(density[r] ? 1 : 0)},{tickTime[r]:F4},{othersTime[r]:F4},{scale[r]:F3},{bytes[r]},{pages[r]},{missed[r]},{ratio[r]:F4},{sample[r]:F4},{allocated[r]},{trials[r]},{failed[r]},{hits[r]},{band[r]:F1},{(onTrial[r] ? 1 : 0)},{wait[r]:F0},{why[r]}"
                        )
                    );
                }
            }

            File.WriteAllLines(file, lines);
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"estimate {count} uniform, {engineCount} engine(s), {(clamp ? "clamped" : "free")} axes: ran {from:HH:mm:ss.fff} to {to:HH:mm:ss.fff}; {total} ticks ({zoomTicks} of the zoom, {total - zoomTicks} of the holds), {rows} frames, {raw} with raw points, {timed} timed; other processes' cores {others:F2}, this process's {own:F2}"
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
        }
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

    // Two ratios read alike, NaN as NaN.
    private static bool Same(double a, double b) => a.Equals(b);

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

    /// <summary>
    /// Follows one engine's layer through its trials from its state after each drawn frame, as <c>DensitySwitch.Follow</c>
    /// moves it (design §5.5.2 "試しに戻す", "外れと当たり"), and counts the trials started, the misses, and the hits. A miss
    /// is a wait that grew, or a density by the time in the watch at the cap of the wait, where the wait stays. A trial
    /// already on at the first frame seen began before the scene recorded: its start is not known, so its watch counts no
    /// hit, and its miss is read off the wait alone.
    /// </summary>
    private struct Follower
    {
        private bool _seen;
        private bool _on;
        private bool _density;
        private bool _watching;
        private bool _unknown;
        private long _start;
        private TimeSpan _wait;

        /// <summary>Takes the layer's state after a drawn frame that began at a timestamp of <see cref="Stopwatch"/>.</summary>
        public void See(DensitySwitch layer, long now, ref Counts counts)
        {
            var (on, density, wait) = (layer.OnTrial, layer.Density, layer.Wait);
            if (!_seen)
            {
                (_seen, _on, _density, _unknown, _wait) = (true, on, density, on, wait);
                return;
            }

            var trial = TimeSpan.FromSeconds(1.5);
            var elapsed = Stopwatch.GetElapsedTime(_start, now);

            // Off the trial on raw points, or a density at or past its end: the trial ran out and the watch began; a density
            // before its end cut it short.
            if (_on && !on && (!density || _unknown || elapsed >= trial))
            {
                _watching = true;
            }

            if (!_on && on)
            {
                (counts.Trials, _start, _watching, _unknown) = (counts.Trials + 1, now, false, false);
            }
            else if (!_density && density)
            {
                var capped = wait == _wait && wait == TimeSpan.FromSeconds(8);
                var watched = _watching && !_unknown && layer.Why == DensitySwitch.Reason.Time && elapsed < 2 * trial;
                counts.Misses += wait > _wait || (capped && watched) ? 1 : 0;
                (_watching, _unknown) = (false, false);
            }
            else if (_watching && !_unknown && !density && elapsed >= 2 * trial)
            {
                (counts.Hits, _watching) = (counts.Hits + 1, false);
            }

            (_on, _density, _wait) = (on, density, wait);
        }

        /// <summary>The counts over the engines so far.</summary>
        public struct Counts
        {
            public long Trials;
            public long Misses;
            public long Hits;
        }
    }
}
