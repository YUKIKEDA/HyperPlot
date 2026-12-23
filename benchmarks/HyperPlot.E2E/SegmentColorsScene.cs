using System.Diagnostics;
using System.Globalization;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scene of the lines colored one by one by a number of row R3e4 (design §9 "線分ごとの色", Issue #810): a
/// <see cref="PlotEngine"/> over 131,072 rules, error bars, or segments at 1,920 × 1,080 on the hardware, width 1, opaque,
/// colored by a number or in one color (today's product path), a frame every 16.7 ms, each recorded and drawn whole. It prints the frames' CPU time, GPU time, and allocations, and the GPU's
/// clock and performance state from nvidia-smi every 200 ms over the frames measured.
/// </summary>
internal static class SegmentColorsScene
{
    private const int Warmup = 120;
    private const int Width = 1920;
    private const int Height = 1080;

    /// <summary>Runs the scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">
    /// The scene: rule, errorbar, segment, polar-circle (horizontal rules around the angle), polar-radial (vertical rules),
    /// polar-errorbar, polar-mixed (one full circle and short arcs in one layer), polar-segment, or polar-spiral and
    /// polar-spiral-dash (spirals of 150 turns, each at the 8,192 chords of PolarMap.MaxPieces, solid or dashed (4, 2)); number
    /// or one; the elements (131,072 by default); the frames measured (1,200 by default).
    /// </param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length > 0 && args[0] == "record")
        {
            return RunRecord(args[1..]);
        }

        if (args.Length > 0 && args[0] == "hit")
        {
            return RunHit(args[1..]);
        }

        if (args.Length < 2 || args[1] is not ("number" or "one"))
        {
            Console.Error.WriteLine(
                "segment-colors <rule|errorbar|segment|polar-circle|polar-radial|polar-errorbar|polar-mixed|polar-segment|polar-spiral|polar-spiral-dash> <number|one> [count] [frames]"
            );
            return 2;
        }

        var scene = args[0];
        var numbered = args[1] == "number";
        var count = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 131_072;
        var frames = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 1200;
        if (Spec(scene, numbered, count) is not var (spec, columns))
        {
            Console.Error.WriteLine($"Unknown scene {scene}.");
            return 2;
        }

        using var backend = D3D11Backend.Create();
        using var engine = new PlotEngine(backend, Width, Height);
        engine.SetPlot(spec);
        engine.RenderFrame();

        var total = frames + Warmup;
        var cpu = new double[total];
        var allocated = new long[total];
        var gpu = new List<double>(frames);
        long lastTimed = -1;
        var period = TimeSpan.FromMilliseconds(16.7);
        var clocks = new List<(int Mhz, string State)>();
        var measuring = false;
        using var smi = new Process
        {
            StartInfo = new ProcessStartInfo("nvidia-smi", "--query-gpu=clocks.gr,pstate --format=csv,noheader,nounits -lms 200")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        smi.OutputDataReceived += (_, e) =>
        {
            var parts = e.Data?.Split(',', StringSplitOptions.TrimEntries);
            if (Volatile.Read(ref measuring) && parts is { Length: 2 } && int.TryParse(parts[0], CultureInfo.InvariantCulture, out var mhz))
            {
                lock (clocks)
                {
                    clocks.Add((mhz, parts[1]));
                }
            }
        };
        _ = smi.Start();
        smi.BeginOutputReadLine();

        // A wait of a few milliseconds needs the timer's finer step (.cursor/rules/bench.mdc).
        TickTimer.Begin();
        for (var f = 0; f < total; f++)
        {
            if (f == Warmup)
            {
                Volatile.Write(ref measuring, true);
            }

            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();

            // With nothing over the plot, the engine keeps no frame (design §5.4): each one records and draws the layer.
            engine.RenderFrame(Stopwatch.GetElapsedTime(0));

            cpu[f] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocated[f] = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (f >= Warmup && backend.LastFrameTime is { } time && time.Frame > lastTimed)
            {
                lastTimed = time.Frame;
                gpu.Add(time.Duration.TotalMilliseconds);
            }

            var left = period - Stopwatch.GetElapsedTime(start);
            if (left > TimeSpan.Zero)
            {
                TickTimer.Sleep(left);
            }

            TickTimer.Record(start);
        }

        TickTimer.End();
        Volatile.Write(ref measuring, false);
        smi.Kill();
        smi.WaitForExit();
        var kept = cpu.Skip(Warmup).ToArray();
        var gpuKept = gpu.ToArray();
        Console.WriteLine(
            string.Create(CultureInfo.InvariantCulture, $"scene={scene} color={args[1]} count={count} frames={frames} (after {Warmup})")
        );
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"cpu_frame: p50={Percentile(kept, 0.5):F3} p95={Percentile(kept, 0.95):F3} p99={Percentile(kept, 0.99):F3} max={kept.Max():F3} ms"
            )
        );
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"gpu_frame: frames={gpuKept.Length} p50={Percentile(gpuKept, 0.5):F3} p95={Percentile(gpuKept, 0.95):F3} p99={Percentile(gpuKept, 0.99):F3} max={(gpuKept.Length > 0 ? gpuKept.Max() : double.NaN):F3} ms"
            )
        );
        lock (clocks)
        {
            var states = string.Join(
                " ",
                clocks.GroupBy(c => c.State).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}:{g.Count()}")
            );
            var mhz = clocks.Select(c => (double)c.Mhz).ToArray();
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"clock: samples={clocks.Count} states={states} mhz p50={Percentile(mhz, 0.5):F0} min={(mhz.Length > 0 ? mhz.Min() : double.NaN):F0} max={(mhz.Length > 0 ? mhz.Max() : double.NaN):F0}"
                )
            );
        }

        Console.WriteLine(
            string.Create(CultureInfo.InvariantCulture, $"allocated after warm-up: {allocated.Skip(Warmup).Sum()} bytes over {frames} frames")
        );
        _ = TickTimer.Report();
        foreach (var column in columns)
        {
            column.Dispose();
        }

        return 0;
    }

    /// <summary>
    /// Times the record stage alone (design §9 "線分ごとの色", Issue #810 Decision 6): the plan's Render of a scene's spec at
    /// 1,920 × 1,080 on the CPU, with no GPU, 1,200 times after 120, and its allocations.
    /// </summary>
    private static int RunRecord(ReadOnlySpan<string> args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("segment-colors record <scene> [count] [iterations]");
            return 2;
        }

        var count = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 131_072;
        var iterations = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 1200;
        if (Spec(args[0], numbered: true, count) is not var (spec, columns))
        {
            Console.Error.WriteLine($"Unknown scene {args[0]}.");
            return 2;
        }

        using var backend = D3D11Backend.Create();
        using var pool = new PlotWorkerPool(Environment.ProcessorCount);
        using var plan = new PlotPlan(pool, Width, Height, backend.Text, 1);

        // Two specs of x domains a hair apart, in turn: a new mapping, so that each Render records the layer again.
        PlotSpec[] specs = [spec, spec with { ScaleX = Scale.Linear().WithDomain(0, 100.000001) }];
        var times = new double[iterations];
        long allocated = 0;
        for (var k = -Warmup; k < iterations; k++)
        {
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            var list = plan.Render(specs[k & 1]);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (k >= 0)
            {
                times[k] = elapsed;
                allocated += GC.GetAllocatedBytesForCurrentThread() - bytes;
            }

            if (list.ElementLines.Length == 0)
            {
                Console.Error.WriteLine("The plan recorded no element.");
                return 1;
            }
        }

        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"record: scene={args[0]} count={count} elements={plan.List.ElementLines.Length} chords={(plan.List.ElementLineCalls.Length > 0 ? plan.List.ElementLineCalls[0].Polar.Chords : 0)} sectors={(plan.List.ElementLineCalls.Length > 0 ? plan.List.ElementLineCalls[0].Polar.Sectors : 0)} record_bytes={System.Runtime.CompilerServices.Unsafe.SizeOf<HyperPlot.Rendering.ElementLineRecord>()} iterations={iterations} p50={Percentile(times, 0.5):F3} p95={Percentile(times, 0.95):F3} p99={Percentile(times, 0.99):F3} ms allocated={allocated} bytes"
            )
        );
        foreach (var column in columns)
        {
            column.Dispose();
        }

        return 0;
    }

    /// <summary>
    /// Times the hit test of error bars colored by a number (design §9 "線分ごとの色", Issue #810 Decision 1): 131,072 of
    /// them over a numeric x, or over 64 categories, drawn once at 1,920 × 1,080; then 2,000 hit tests at seeded cursors in
    /// each of X mode and XY with a radius of 8 pixels.
    /// </summary>
    private static int RunHit(ReadOnlySpan<string> args)
    {
        if (args.Length < 1 || args[0] is not ("numeric" or "categories"))
        {
            Console.Error.WriteLine("segment-colors hit <numeric|categories> [count]");
            return 2;
        }

        var count = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 131_072;
        var random = new Random(1);
        var xs = Enumerable.Range(0, count).Select(_ => random.NextDouble() * 100).Order().ToArray();
        var lows = Enumerable.Range(0, count).Select(_ => random.NextDouble() * 50).ToArray();
        var highs = lows.Select(l => l + (random.NextDouble() * 50)).ToArray();
        using var x = Column.Wrap(xs);
        using var low = Column.Wrap(lows);
        using var high = Column.Wrap(highs);
        using var v = Column.Wrap(Enumerable.Range(0, count).Select(i => (double)i).ToArray());
        var categories = args[0] == "categories";
        var builder = DataTable.Create().Add("lo", low).Add("hi", high).Add("v", v);
        builder = categories ? builder.Add("x", Column.Categorical([.. Enumerable.Range(0, count).Select(i => $"k{i % 64}")])) : builder.Add("x", x);
        var table = builder.Build();
        var spec = new PlotSpec
        {
            Data = table,
            Layers =
            [
                new ErrorBarLayerSpec
                {
                    X = categories ? table.Cat("x").ToColumnRef() : table.Col<double>("x").ToColumnRef(),
                    YMin = table.Col<double>("lo").ToColumnRef(),
                    YMax = table.Col<double>("hi").ToColumnRef(),
                    ColorBy = table.Col<double>("v").ToColumnRef(),
                },
            ],
            ScaleX = categories ? Scale.Band() : Scale.Linear().WithDomain(0, 100),
            ScaleY = Scale.Linear().WithDomain(0, 100),
            ScaleColor = Scale.Sequential(scale: Scale.Linear().WithDomain(0, count - 1)),
        };
        using var backend = D3D11Backend.Create();
        using var engine = new PlotEngine(backend, Width, Height) { WaitsForIndexes = true };
        engine.SetPlot(spec);
        for (var f = 0; f < 3; f++)
        {
            engine.RenderFrame();
        }

        var hits = new HyperPlot.Interaction.SeriesHit[8];
        foreach (var mode in (HitMode[])[HitMode.X, HitMode.XY])
        {
            var times = new double[2000];
            long allocated = 0;
            var found = 0;
            for (var k = -200; k < times.Length; k++)
            {
                var cursor = new System.Numerics.Vector2((float)(random.NextDouble() * Width), (float)(random.NextDouble() * Height));
                var bytes = GC.GetAllocatedBytesForCurrentThread();
                var start = Stopwatch.GetTimestamp();
                var n = engine.HitTest(cursor, mode == HitMode.XY ? 8 : 0, mode, hits);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (k >= 0)
                {
                    (times[k], found) = (elapsed, found + (n > 0 ? 1 : 0));
                    allocated += GC.GetAllocatedBytesForCurrentThread() - bytes;
                }
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"hit: x={args[0]} count={count} mode={mode} tests={times.Length} found={found} p50={Percentile(times, 0.5):F4} p95={Percentile(times, 0.95):F4} p99={Percentile(times, 0.99):F4} max={times.Max():F4} ms allocated={allocated} bytes"
                )
            );
        }

        return 0;
    }

    /// <summary>Returns the scene's spec and the columns it holds, or null for a scene it does not know.</summary>
    private static (PlotSpec Spec, Column<double>[] Columns)? Spec(string scene, bool numbered, int count)
    {
        var random = new Random(1);
        var xs = new double[count];
        var lows = new double[count];
        var highs = new double[count];
        var ends = new double[count];
        var ys = new double[count];
        for (var i = 0; i < count; i++)
        {
            xs[i] = random.NextDouble() * 100;
        }

        // Rules and error bars take a non-decreasing x.
        if (scene is "rule" or "errorbar" or "polar-radial" or "polar-circle" or "polar-errorbar")
        {
            Array.Sort(xs);
        }

        for (var i = 0; i < count; i++)
        {
            lows[i] = random.NextDouble() * 50;
            highs[i] = lows[i] + (random.NextDouble() * 50);

            // Segments about 64 pixels long in a seeded direction, on a panel of about 1,920 × 1,080.
            var angle = random.NextDouble() * 2 * Math.PI;
            ys[i] = random.NextDouble() * 100;
            ends[i] = xs[i] + (64 * Math.Cos(angle) * 100 / Width);
            lows[i] = scene is "segment" or "polar-segment" ? ys[i] + (64 * Math.Sin(angle) * 100 / Height) : lows[i];
        }

        if (scene is "polar-spiral" or "polar-spiral-dash")
        {
            // 150 turns from radius 50 to 100 or back: √(r Δθ² / (8ε)) passes 8,192 for r ≥ 270 pixels of 540, so that each
            // segment is cut at PolarMap.MaxPieces chords, each about 0.15 radians.
            for (var i = 0; i < count; i++)
            {
                ends[i] = xs[i] + 15_000;
                (ys[i], lows[i]) = i % 2 == 0 ? (50, 100) : (100, 50);
            }
        }

        if (scene == "polar-mixed")
        {
            // Short arcs, an error bar around the angle (theta = y) a row, and last one full circle at the outer radius.
            Array.Sort(xs);
            for (var i = 0; i < count; i++)
            {
                lows[i] = random.NextDouble() * 99;
                highs[i] = lows[i] + 0.2;
            }

            (xs[^1], lows[^1], highs[^1]) = (100, 0, 100);
        }

        var v = Enumerable.Range(0, count).Select(i => (double)i).ToArray();
        Column<double>[] columns = [Column.Wrap(xs), Column.Wrap(lows), Column.Wrap(highs), Column.Wrap(ends), Column.Wrap(ys), Column.Wrap(v)];
        var table = DataTable
            .Create()
            .Add("x", columns[0])
            .Add("lo", columns[1])
            .Add("hi", columns[2])
            .Add("xe", columns[3])
            .Add("y", columns[4])
            .Add("v", columns[5])
            .Build();
        var (x, lo, hi, xe, y) = (
            table.Col<double>("x"),
            table.Col<double>("lo"),
            table.Col<double>("hi"),
            table.Col<double>("xe"),
            table.Col<double>("y")
        );
        ColumnRef? color = numbered ? table.Col<double>("v") : null;
        LayerSpec? layer = scene switch
        {
            "rule" or "polar-radial" => new RuleLayerSpec { X = x, ColorBy = color },
            "polar-circle" => new RuleLayerSpec { Y = x, ColorBy = color },
            "errorbar" or "polar-errorbar" => new ErrorBarLayerSpec
            {
                X = x,
                YMin = lo,
                YMax = hi,
                ColorBy = color,
            },
            "polar-mixed" => new ErrorBarLayerSpec
            {
                X = x,
                YMin = lo,
                YMax = hi,
                CapWidth = 0,
                ColorBy = color,
            },
            "segment" or "polar-segment" or "polar-spiral" or "polar-spiral-dash" => new SegmentLayerSpec
            {
                X = x,
                Y = y,
                XEnd = xe,
                YEnd = lo,
                ColorBy = color,
                Style = new StrokeSpec(null, 1, scene == "polar-spiral-dash" ? new LineDash(4, 2) : null),
            },
            _ => null,
        };
        if (layer is null)
        {
            foreach (var column in columns)
            {
                column.Dispose();
            }

            return null;
        }

        var polar = scene.StartsWith("polar", StringComparison.Ordinal);
        var spec = new PlotSpec
        {
            Data = table,
            Layers = [layer],
            Theme = Theme.Light with { ShowAxes = false, ShowGrid = false, Padding = 0 },
            ScaleX = Scale.Linear().WithDomain(0, 100),
            ScaleY = Scale.Linear().WithDomain(0, 100),
            ScaleColor = numbered ? Scale.Sequential(scale: Scale.Linear().WithDomain(0, count - 1)) : null,
            Coord = polar ? Coord.Polar(scene == "polar-mixed" ? PolarTheta.Y : PolarTheta.X) : Coord.Cartesian(),
        };
        return (spec, columns);
    }

    private static double Percentile(double[] values, double share)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * share))];
    }
}
