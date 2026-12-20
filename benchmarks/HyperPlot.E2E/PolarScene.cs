using System.Diagnostics;
using System.Globalization;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scenes of the polar point layers on the index path (row R3e2, design §9 "索引の道の polar の点", Issue #806): the drift
/// of the vertex shader's centers from the double map, read through a stream output, and the frames of a whole view.
/// </summary>
internal static class PolarScene
{
    // Two seconds of frames before the measured ones (.cursor/rules/bench.mdc).
    private const int Warmup = 120;

    /// <summary>Runs a scene; returns the exit code.</summary>
    /// <param name="args">
    /// "drift", the count, the turns the angles span, R (540 or 4000), and "warp" or "hardware"; or "frames", the count, the
    /// diameter in DIPs, "uniform" or "cluster", "auto" or "points", the frames measured (600 by default), the turns the
    /// angles span (1 by default), "whole" or "zoom" (the whole view by default), and "trace" for a line a frame; or "count",
    /// the count, and "uniform" or "cluster".
    /// </param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length >= 5 && args[0] == "drift")
        {
            return Drift(
                int.Parse(args[1], CultureInfo.InvariantCulture),
                double.Parse(args[2], CultureInfo.InvariantCulture),
                int.Parse(args[3], CultureInfo.InvariantCulture),
                args[4] == "warp"
            );
        }

        if (args.Length >= 5 && args[0] == "frames")
        {
            return Frames(
                int.Parse(args[1], CultureInfo.InvariantCulture),
                float.Parse(args[2], CultureInfo.InvariantCulture),
                args[3] == "cluster",
                args[4] == "points" ? PointDraw.Points : PointDraw.Auto,
                args.Length > 5 ? int.Parse(args[5], CultureInfo.InvariantCulture) : 600,
                args.Length > 6 ? double.Parse(args[6], CultureInfo.InvariantCulture) : 1,
                args.Length > 7 && args[7] == "zoom",
                args.Length > 8 && args[8] == "trace"
            );
        }

        if (args.Length >= 3 && args[0] == "count")
        {
            return Counts(int.Parse(args[1], CultureInfo.InvariantCulture), args[2] == "cluster");
        }

        Console.Error.WriteLine(
            "polar drift <count> <turns> <540|4000> <warp|hardware>, polar frames <count> <diameter> <uniform|cluster> <auto|points> [frames] [turns] [whole|zoom] [trace], or polar count <count> <uniform|cluster>"
        );
        return 2;
    }

    // Seeded points: the angle uniform over [0, 100 × turns] (a turn is the domain [0, 100]), the radius uniform over [0, 100]
    // or both in a normal clump of σ 10 around (50 × turns, 50).
    private static (double[] Angles, double[] Radii) Points(int count, double turns, bool cluster)
    {
        var random = new Random(1);
        var (angles, radii) = (new double[count], new double[count]);
        for (var i = 0; i < count; i++)
        {
            if (cluster)
            {
                var r = 10 * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble()));
                var a = 2 * Math.PI * random.NextDouble();
                (angles[i], radii[i]) = ((50 * turns) + (r * Math.Cos(a)), 50 + (r * Math.Sin(a)));
            }
            else
            {
                (angles[i], radii[i]) = (random.NextDouble() * 100 * turns, random.NextDouble() * 100);
            }
        }

        return (angles, radii);
    }

    private static PlotSpec Spec(DataTable table, float diameter, PointDraw draw) =>
        Plot.Create(table)
            .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Size(diameter).Opacity(0.6).Draw(draw))
            .ScaleX(Scale.Linear().WithDomain(0, 100))
            .ScaleY(Scale.Linear().WithDomain(0, 100))
            .Coord(Coord.Polar())
            .Build() with
        {
            Theme = Theme.Light with { ShowAxes = false, ShowGrid = false, Padding = 0 },
        };

    /// <summary>
    /// Prints the distances of the vertex shader's centers from the double map of each center's own point: the run's points
    /// are read from its page with the centers, and a point's values are its cell's corner plus its units of 2^-32 of the
    /// cell's extent. Also the widest cell, in turns.
    /// </summary>
    private static int Drift(int count, double turns, int radius, bool warp)
    {
        var (angles, radii) = Points(count, turns, cluster: false);
        using var x = Column.Wrap(angles);
        using var y = Column.Wrap(radii);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        var (width, height) = radius == 540 ? (1920, 1080) : (2 * radius, 2 * radius);
        using var backend = D3D11Backend.Create(useWarp: warp);
        using var pool = new PlotWorkerPool(4);
        using var renderer = new HeadlessRenderer(backend, width, height, pool);
        renderer.Render(Spec(table, 1, PointDraw.Points));
        var plan = renderer.Plan!;
        var polar = plan.Guides.PanelAt(0).Polar!.Value;
        var (length, span) = (polar.Circumference, polar.Radius - polar.Inner);
        var part = (IndexedPointPlan)plan.Panels[0].Layers[0];
        var snapshot = part.SpatialIndex!.Acquire();
        var distances = new List<double>(count);
        var (undrawn, widest) = (0, 0.0);
        try
        {
            var cells = snapshot.ResidentCells;
            foreach (var cell in cells)
            {
                widest = Math.Max(widest, cell.ExtentX / 100);
            }

            var origin = (X: (double)snapshot.XRange.Origin, Y: (double)snapshot.YRange.Origin);
            foreach (var run in plan.List.ResidentRuns.ToArray())
            {
                var (centers, points) = backend.ResidentMarkers.Capture((D3D11RenderTarget)renderer.Target, run);
                for (var i = 0; i < centers.Length; i++)
                {
                    if (float.IsNaN(centers[i].X))
                    {
                        undrawn++;
                        continue;
                    }

                    var cell = cells[(int)points[i].Cell];
                    var angle = origin.X + cell.CornerX + (points[i].X / SpatialSnapshot.CellUnits * cell.ExtentX);
                    var c = (origin.Y + cell.CornerY + (points[i].Y / SpatialSnapshot.CellUnits * cell.ExtentY)) / 100 * span;
                    var theta = (polar.Clockwise ? 1 : -1) * (polar.Start + (angle / 100 * 2 * Math.PI));
                    var r = polar.Inner + c;
                    var (dx, dy) = (centers[i].X - (polar.CenterX + (r * Math.Sin(theta))), centers[i].Y - (polar.CenterY - (r * Math.Cos(theta))));
                    distances.Add(Math.Sqrt((dx * dx) + (dy * dy)));
                }
            }
        }
        finally
        {
            snapshot.Release();
        }

        var sorted = distances.Order().ToArray();
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"drift device={(warp ? "WARP" : "hardware")} points={count} turns={turns} R={polar.Radius} L={length} cells={snapshot.ResidentCells.Length} widest_cell_turns={widest:G6} drawn={sorted.Length} undrawn={undrawn} p50={Percentile(sorted, 0.5):E3} p99={Percentile(sorted, 0.99):E3} max={sorted[^1]:E3} px"
            )
        );
        return 0;
    }

    /// <summary>
    /// Draws a polar layer's whole view, or a zoom into the clump's middle and back, at 1,920 × 1,080 a frame a period, and
    /// prints the CPU and GPU times, the step drawn, the predicted times, and the allocations. With a trace, also a line a
    /// frame: the steps, the load the time step read (n and ρ), the clock's ratio, and the predicted times of steps 0 to 3.
    /// </summary>
    private static int Frames(int count, float diameter, bool cluster, PointDraw draw, int frames, double turns, bool zoom, bool trace)
    {
        var (angles, radii) = Points(count, turns, cluster);
        using var x = Column.Wrap(angles);
        using var y = Column.Wrap(radii);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        using var device = D3D11Backend.Create();
        using var engine = new PlotEngine(device, 1920, 1080);
        var panel = new PanelId(0, 0);
        var shown = Stopwatch.StartNew();
        engine.SetPlot(Spec(table, diameter, draw));
        engine.RenderFrame();
        while (engine.IsProvisional)
        {
            Thread.Sleep(1);
            engine.RenderFrame();
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"first display: {shown.Elapsed.TotalSeconds:F3} s"));
        var total = Warmup + frames;

        // The zoom: the radius's range from [0, 100] to [40, 60] around the clump and back, every 300 frames. The angle keeps
        // its full turn, the domain [0, 100] (design §6.2): data past it wraps.
        var views = new PanelView2D[total];
        for (var f = 0; f < total; f++)
        {
            var half = zoom ? 50 * Math.Pow(10, -Math.Sin((f % 300) / 300.0 * Math.PI)) : 50;
            views[f] = new PanelView2D(ViewRange.FromValues(0, 100), ViewRange.FromValues(50 - half, 50 + half));
        }

        var (cpu, allocated, steps, predicted, gpuOf) = (new double[total], new long[total], new int[total], new double[total], new double[total]);
        var sent = new long[total];
        var (timeSteps, loads, rhos, ratios) = (new int[total], new long[total], new double[total], new double[total]);
        var timedAt = new Dictionary<long, double>();
        var numbers = new long[total];
        var period = TimeSpan.FromMilliseconds(1000.0 / 60);
        TickTimer.Begin();
        var (busyFrom, ownFrom, clockFrom) = (MachineBusy(), Environment.CpuUsage.TotalTime, DateTime.Now);
        var began = Stopwatch.GetTimestamp();
        for (var f = 0; f < total; f++)
        {
            var number = device.FramesBegun;
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            engine.Views.SetView(panel, views[f]);
            engine.RenderFrame();
            cpu[f] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocated[f] = GC.GetAllocatedBytesForCurrentThread() - bytes;
            numbers[f] = device.FramesBegun > number ? number : -1;
            var layer = ((IndexedPointPlan)engine.Plan!.Panels[0].Layers[0]).Switch;
            (steps[f], predicted[f], sent[f]) = (layer.DrawnStep, layer.LastTime, device.Images.BytesThisTick);
            (timeSteps[f], loads[f], rhos[f], ratios[f]) = (layer.TimeStep, layer.LastCount, layer.LastLargestBin, device.Tick.ClockRatio);
            if (device.LastFrameTime is { } time)
            {
                timedAt[time.Frame] = time.Duration.TotalMilliseconds;
            }

            var left = period - Stopwatch.GetElapsedTime(start);
            if (left > TimeSpan.Zero)
            {
                TickTimer.Sleep(left);
            }

            TickTimer.Record(start);
        }

        var seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
        var others = ((MachineBusy() - busyFrom) - (Environment.CpuUsage.TotalTime - ownFrom)).TotalSeconds / seconds;
        var clockTo = DateTime.Now;
        TickTimer.End();
        for (var f = 0; f < total; f++)
        {
            gpuOf[f] = numbers[f] >= 0 && timedAt.TryGetValue(numbers[f], out var ms) ? ms : double.NaN;
        }

        var kept = Enumerable.Range(Warmup, frames).ToArray();
        var gpu = kept.Select(f => gpuOf[f]).Where(double.IsFinite).ToArray();
        var sum = kept.Where(f => double.IsFinite(gpuOf[f])).Select(f => cpu[f] + gpuOf[f]).ToArray();
        var cpuKept = kept.Select(f => cpu[f]).ToArray();
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"frames points={count} diameter={diameter} dist={(cluster ? "cluster" : "uniform")} draw={draw} turns={turns} script={(zoom ? "zoom" : "whole")} frames={frames} (after {Warmup}) ran {Clock(clockFrom)} to {Clock(clockTo)} other_cores={others:F2} frame_period_ms={seconds * 1000 / total:F2} ratio={device.Tick.ClockRatio:F3}"
            )
        );
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"cpu_frame: p50={Percentile(cpuKept, 0.5):F3} p95={Percentile(cpuKept, 0.95):F3} max={cpuKept.Max():F3} ms"
            )
        );
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"gpu_frame: frames={gpu.Length} p50={Percentile(gpu, 0.5):F3} p95={Percentile(gpu, 0.95):F3} max={(gpu.Length > 0 ? gpu.Max() : double.NaN):F3} ms"
            )
        );
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"cpu_plus_gpu: frames={sum.Length} p50={Percentile(sum, 0.5):F3} p95={Percentile(sum, 0.95):F3} ms"
            )
        );

        // Each step drawn: its frames, the predicted time (the machine's: the clock's ratio taken), and the GPU time measured.
        foreach (var group in kept.GroupBy(f => steps[f]).OrderBy(g => g.Key))
        {
            var times = group.Select(f => gpuOf[f]).Where(double.IsFinite).ToArray();
            var guesses = group.Select(f => predicted[f]).ToArray();
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"  step {group.Key} (share {PointPages.Fraction(group.Key, device.Images.StepsPerHalving):G4}): frames={group.Count()} predicted p50={Percentile(guesses, 0.5):F3} gpu p50={Percentile(times, 0.5):F3} p95={Percentile(times, 0.95):F3} ms"
                )
            );
        }

        var changes = kept.Skip(1).Count(f => steps[f] != steps[f - 1]);
        if (trace)
        {
            // The predicted times of steps 0 to 3 from the frame's load, at the user's scale of 1 times the ratio and the
            // diameter in physical pixels of a scale of 1: they reproduce the time step's own (LastTime at its step).
            var perHalving = device.Images.StepsPerHalving;
            foreach (var f in kept)
            {
                var times = string.Join(
                    ' ',
                    Enumerable
                        .Range(0, 4)
                        .Select(s =>
                            DensitySwitch.StepTime(s, loads[f], diameter, rhos[f], ratios[f], perHalving).ToString("F3", CultureInfo.InvariantCulture)
                        )
                );
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"trace f={f - Warmup} at={(f - Warmup) % 300} step={steps[f]} time_step={timeSteps[f]} n={loads[f]} rho={rhos[f]:G6} ratio={ratios[f]:F4} last={predicted[f]:F3} T0..3={times}"
                    )
                );
            }

            // The cell that gave ρ on each frame where the step changes or ρ moves by more than 1.5 times, found again from
            // the view and the snapshot's cells as the scan finds it (radius on y, the angle's view [0, 100]).
            var part = (IndexedPointPlan)engine.Plan!.Panels[0].Layers[0];
            var polar = engine.Plan.Guides.PanelAt(0).Polar!.Value;
            var (length, span) = ((double)polar.Circumference, polar.Radius - polar.Inner);
            var snapshot = part.SpatialIndex!.Acquire();
            try
            {
                var cells = snapshot.ResidentCells;
                var origin = (double)snapshot.YRange.Origin;
                var unmatched = 0;
                foreach (var f in kept)
                {
                    var (low, high) = (views[f].Y.LowValue, views[f].Y.HighValue);
                    var (best, bestRho, bestC0, bestC1) = (-1, 0.0, 0.0, 0.0);
                    for (var c = 0; c < cells.Length; c++)
                    {
                        var (from, to) = (origin + cells[c].CornerY, origin + cells[c].CornerY + cells[c].ExtentY);
                        if (from > high || to < low)
                        {
                            continue;
                        }

                        var (c0, c1) = ((from - low) / (high - low) * span, (to - low) / (high - low) * span);
                        var rho = DensityMath.SectorDensity(cells[c].Count, cells[c].ExtentX / 100 * length, c0, c1, polar);
                        if (rho > bestRho)
                        {
                            (best, bestRho, bestC0, bestC1) = (c, rho, c0, c1);
                        }
                    }

                    unmatched += Math.Abs(bestRho - rhos[f]) > 1e-6 * Math.Max(1, rhos[f]) ? 1 : 0;
                    var jump = f > Warmup && (steps[f] != steps[f - 1] || rhos[f] > 1.5 * rhos[f - 1] || rhos[f - 1] > 1.5 * rhos[f]);
                    if (jump && best >= 0)
                    {
                        var edge =
                            bestC0 < 0 ? "inner"
                            : bestC1 > span ? "outer"
                            : "inside";
                        Console.WriteLine(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"argmax f={f - Warmup} at={(f - Warmup) % 300} step={steps[f - 1]}->{steps[f]} rho={rhos[f - 1]:G6}->{rhos[f]:G6} cell={best} count={cells[best].Count} c0={bestC0:F3} c1={bestC1:F3} da={cells[best].ExtentX / 100 * length:F3} edge={edge} found={bestRho:G6}"
                            )
                        );
                    }
                }

                Console.WriteLine($"argmax frames whose found rho differs from the scan's: {unmatched} of {kept.Length}");
            }
            finally
            {
                snapshot.Release();
            }
        }

        // The steps in order as runs, "step×frames" with the predicted time of the run's first frame, for a zoom's way there
        // and back.
        if (zoom)
        {
            var runs = new List<string>();
            for (var at = Warmup; at < total; )
            {
                var end = at;
                while (end < total && steps[end] == steps[at])
                {
                    end++;
                }

                runs.Add(string.Create(CultureInfo.InvariantCulture, $"{steps[at]}x{end - at}@{(at - Warmup) % 300}({predicted[at]:F2})"));
                at = end;
            }

            Console.WriteLine($"step runs (step x frames @ frame of the period (predicted ms)): {string.Join(' ', runs)}");
        }

        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"step changes: {changes}; sent after warm-up: {kept.Sum(f => sent[f])} bytes, the most a frame {kept.Max(f => sent[f])}; allocated after warm-up: {kept.Sum(f => allocated[f])} bytes, frames that allocated: {kept.Count(f => allocated[f] > 0)}; tables made: {device.ResidentMarkers.PolarTablesMade}"
            )
        );
        return 0;
    }

    /// <summary>
    /// Times the count of the view (<see cref="SpatialSnapshot.Count"/>) that a cartesian Points layer's scan takes for the
    /// estimate of the clock's ratio (design §5.5.2 "比を取るフレーム", Issue #806 Decision 6), over the views of the zoom of
    /// <see cref="Frames"/> at 1,920 × 1,080: the same rectangle and level as the scan's.
    /// </summary>
    private static int Counts(int count, bool cluster)
    {
        var (angles, radii) = Points(count, 1, cluster);
        using var x = Column.Wrap(angles);
        using var y = Column.Wrap(radii);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        using var device = D3D11Backend.Create();
        using var engine = new PlotEngine(device, 1920, 1080);
        var spec = Plot.Create(table)
            .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Size(6).Opacity(0.6).Draw(PointDraw.Points))
            .ScaleX(Scale.Linear().WithDomain(0, 100))
            .ScaleY(Scale.Linear().WithDomain(0, 100))
            .Build() with
        {
            Theme = Theme.Light with { ShowAxes = false, ShowGrid = false, Padding = 0 },
        };
        engine.SetPlot(spec);
        engine.RenderFrame();
        while (engine.IsProvisional || ((IndexedPointPlan)engine.Plan!.Panels[0].Layers[0]).SpatialIndex is not { IsComplete: true })
        {
            Thread.Sleep(1);
            engine.RenderFrame();
        }

        var part = (IndexedPointPlan)engine.Plan!.Panels[0].Layers[0];
        var snapshot = part.SpatialIndex!.Acquire();
        try
        {
            var origin = (X: (double)snapshot.XRange.Origin, Y: (double)snapshot.YRange.Origin);
            var (_, _, rangeX, rangeY) = snapshot.CellBox(0, 0);
            var times = new double[Warmup + 600];
            var counted = 0L;
            for (var f = 0; f < times.Length; f++)
            {
                var half = 50 * Math.Pow(10, -Math.Sin((f % 300) / 300.0 * Math.PI));
                var view = new SpatialRect(50 - half - origin.X, 50 + half - origin.X, 50 - half - origin.Y, 50 + half - origin.Y);
                var level = DensityMath.PixelLevel(rangeX * 1920 / (2 * half), rangeY * 1080 / (2 * half));
                var start = Stopwatch.GetTimestamp();
                var result = snapshot.Count(view, level);
                times[f] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                counted += result.Inside + result.Touching;
            }

            var kept = times.AsSpan(Warmup).ToArray();
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"count points={count} dist={(cluster ? "cluster" : "uniform")} cells={snapshot.ResidentCells.Length} calls={kept.Length} (after {Warmup}) p50={Percentile(kept, 0.5):F4} p95={Percentile(kept, 0.95):F4} max={kept.Max():F4} ms; counted {counted}"
                )
            );
        }
        finally
        {
            snapshot.Release();
        }

        return 0;
    }

    private static double Percentile(double[] values, double share)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * share))];
    }

    // The time every processor of the machine was busy since it started: the kernel time holds the idle time.
    private static TimeSpan MachineBusy() =>
        NativeTimes.GetSystemTimes(out var idle, out var kernel, out var user) ? new TimeSpan(kernel + user - idle) : default;

    private static string Clock(DateTime time) =>
        string.Create(CultureInfo.InvariantCulture, $"{time.Hour:D2}:{time.Minute:D2}:{time.Second:D2}.{time.Millisecond:D3}");
}

/// <summary>The kernel's times of the machine, for the cores the other processes used.</summary>
internal static partial class NativeTimes
{
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", EntryPoint = "GetSystemTimes")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static partial bool GetSystemTimes(out long idle, out long kernel, out long user);
}
