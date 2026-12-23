using System.Diagnostics;
using System.Globalization;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scene of the grouped lines of row R3g (design §9 "グループで分けた線"): one line layer split by its Group into many
/// series of one color, 1 DIP wide, drawn by a <see cref="PlotEngine"/> at 1,920 × 1,080 on the hardware while the view, half of
/// the x range, moves by 0.05 % of the range a frame, one frame every 16.7 ms. It prints the time to the first settled frame,
/// the frames' CPU time, GPU time, and allocations, the points drawn, the GPU's clock, and the cores the other processes used;
/// then the CPU time of a move of the mouse under the default hover with the frame it asks for, of the plan alone over the same
/// views (the extraction and the recording, without the GPU's calls), and of the hit test.
/// <c>groups &lt;series&gt; &lt;rows a series&gt; &lt;runs|mixed|one|color|log|holes&gt; [frames]</c>; <c>one</c> draws all the rows as
/// one line with no Group, and <c>color</c> splits the runs by ColorBy (256 series at most). <c>log</c> and <c>holes</c> time the
/// moves alone, above, on, and below the runs on a log y: every thousandth y is −1, or every other one NaN.
/// </summary>
internal static class GroupScene
{
    private const int Warmup = 120;
    private const int Width = 1920;
    private const int Height = 1080;

    internal static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 3 || args[2] is not ("runs" or "mixed" or "one" or "color" or "log" or "holes"))
        {
            Console.Error.WriteLine("groups <series> <rows a series> <runs|mixed|one|color|log|holes> [frames]");
            return 2;
        }

        var series = int.Parse(args[0], CultureInfo.InvariantCulture);
        var rows = int.Parse(args[1], CultureInfo.InvariantCulture);
        var order = args[2];
        var frames = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 600;
        var (table, x, y) = Data(series, rows, order);
        using var ownX = x;
        using var ownY = y;
        var plot = Plot.Create(table)
            .Line(table.Col<double>("x"), table.Col<float>("y"), l =>
            {
                _ = order switch
                {
                    "one" => l,
                    "color" => l.ColorBy(table.Cat("g")),
                    _ => l.Group(table.Cat("g")),
                };
            })
            .ScaleX(Scale.Linear().WithDomain(0, 100))
            .ScaleY(order is "log" or "holes" ? Scale.Log().WithDomain(1, 1000) : Scale.Linear().WithDomain(0, 100))
            .Theme(Theme.Light with { ShowAxes = false, ShowGrid = false, Padding = 0 })
            .Build();

        TickTimer.Begin();
        using var backend = D3D11Backend.Create();
        using var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        using var engine = new PlotEngine(backend, Width, Height, 1, pool);
        var made = Stopwatch.GetTimestamp();
        engine.SetPlot(plot);
        engine.RenderFrame();
        while (engine.IsProvisional)
        {
            Thread.Sleep(1);
            engine.RenderFrame();
        }

        var making = Stopwatch.GetElapsedTime(made).TotalMilliseconds;
        if (order is "log" or "holes")
        {
            Print($"scene=groups series={series} rows={rows} order={order}; provisional={engine.IsProvisional}");
            var mark = MachineLoad.Now();
            Moves(engine);
            Print($"cores: others={MachineLoad.CoresSince(mark).Others:F2}");
            _ = TickTimer.Report();
            TickTimer.End();
            return 0;
        }

        var panel = new PanelId(0, 0);
        var total = frames + Warmup;
        var cpu = new List<double>(frames);
        var gpu = new List<double>(frames);
        long allocated = 0;
        var (allocating, largest, provisional) = (0, 0L, 0);
        var (points, lines) = (0L, 0);
        long lastTimed = -1;
        var period = TimeSpan.FromMilliseconds(16.7);
        var load = MachineLoad.Now();
        var collections = GC.CollectionCount(0);
        for (var f = 0; f < total; f++)
        {
            if (f == Warmup)
            {
                load = MachineLoad.Now();
                collections = GC.CollectionCount(0);
            }

            engine.Views.SetView(panel, ViewAt(f));
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            engine.RenderFrame();
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (f >= Warmup)
            {
                cpu.Add(elapsed);
                allocated += bytes;
                allocating += bytes > 0 ? 1 : 0;
                largest = Math.Max(largest, bytes);
                provisional += engine.IsProvisional ? 1 : 0;
                (points, lines) = (points + engine.Plan!.List.Segments.Length, engine.Plan.List.Polylines.Length);
                if (backend.LastFrameTime is { } time && time.Frame > lastTimed)
                {
                    lastTimed = time.Frame;
                    gpu.Add(time.Duration.TotalMilliseconds);
                }
            }

            var left = period - Stopwatch.GetElapsedTime(start);
            if (left > TimeSpan.Zero)
            {
                TickTimer.Sleep(left);
            }

            TickTimer.Record(start);
        }

        var (others, own) = MachineLoad.CoresSince(load);
        collections = GC.CollectionCount(0) - collections;
        Print($"scene=groups series={series} rows={rows} order={order} frames={frames} (after {Warmup})");
        Print(
            $"making: {making:F0} ms; managed heap {GC.GetTotalMemory(false) / 1e6:F0} MB, private {Process.GetCurrentProcess().PrivateMemorySize64 / 1e6:F0} MB"
        );
        Print($"drawn: polylines={lines} segments a frame={points / frames} provisional frames={provisional}");
        Print($"cpu_frame: {Line(cpu)}");
        Print($"gpu_frame: frames={gpu.Count} {Line(gpu)}");
        Print($"allocated: {allocated} bytes in {allocating} frames, largest {largest}; collections {collections}");
        Print($"cores: others={others:F2} own={own:F2}");
        PrintClock();
        Hover(engine);
        TickTimer.End();
        PlanAlone(plot, backend, pool, Math.Min(frames, 200));
        Hits(engine, series);
        _ = TickTimer.Report();
        return 0;
    }

    /// <summary>Returns the view of a frame: half of the x range, from its left end to its right and back.</summary>
    private static PanelView2D ViewAt(int frame)
    {
        var step = frame % 2000;
        var low = 0.05 * (step < 1000 ? step : 2000 - step);
        return new PanelView2D(ViewRange.FromValues(low, low + 50), ViewRange.FromValues(0.0, 100.0));
    }

    /// <summary>Times the plan alone: the M4 of every series on the workers and the calling thread, and the recording.</summary>
    private static void PlanAlone(PlotSpec plot, D3D11Backend backend, PlotWorkerPool pool, int frames)
    {
        using var plan = new PlotPlan(pool, Width, Height, backend.Text, 1);
        PlotSpec[] specs =
        [
            .. Enumerable.Range(0, 10).Select(i => plot with { ScaleX = Scale.Linear().WithDomain(20 + (0.05 * i), 70 + (0.05 * i)) }),
        ];
        var times = new List<double>(frames);
        var again = new List<double>(frames);
        PlotSpec[] fills = [specs[0] with { Layers = [(LineLayerSpec)plot.Layers[0] with { Style = new StrokeSpec(null, 1.5f) }] }, specs[0]];
        for (var f = -20; f < frames; f++)
        {
            var start = Stopwatch.GetTimestamp();
            _ = plan.Render(specs[(f + 20) % specs.Length]);
            if (f >= 0)
            {
                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        }

        // Another width over the same view: the series are recorded again from the points they have (design §4.8).
        var extractions = plan.Extractions;
        for (var f = -20; f < frames; f++)
        {
            if (f == 0)
            {
                extractions = plan.Extractions;
            }

            var start = Stopwatch.GetTimestamp();
            _ = plan.Render(fills[f & 1]);
            if (f >= 0)
            {
                again.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        }

        Print($"plan_alone: {Line(times)}");
        Print($"record_alone: {Line(again)} extractions={plan.Extractions - extractions}");
    }

    /// <summary>Times the hit test at seeded cursors: each series' value at the cursor's x, and the points within 8 pixels.</summary>
    private static void Hits(PlotEngine engine, int series)
    {
        var random = new Random(1);
        var hits = new SeriesHit[series];
        foreach (var mode in (HitMode[])[HitMode.X, HitMode.XY])
        {
            var times = new List<double>(300);
            for (var k = -30; k < 300; k++)
            {
                var cursor = new System.Numerics.Vector2(random.NextSingle() * Width, random.NextSingle() * Height);
                var start = Stopwatch.GetTimestamp();
                _ = engine.HitTest(cursor, 8, mode, hits);
                if (k >= 0)
                {
                    times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
            }

            Print($"hit_{mode}: {Line(times)}");
        }
    }

    /// <summary>
    /// Times the moves of the mouse under the default hover (design §6.5): the move, which hits, and the frame it asks for,
    /// which copies the plot and draws the hover over it. 200 pixels along a wave across the panel, one every 16.7 ms: a
    /// round to warm, then a round timed.
    /// </summary>
    private static void Hover(PlotEngine engine)
    {
        const int Moves = 200;
        var period = TimeSpan.FromMilliseconds(16.7);
        var (moves, frames, both) = (new List<double>(Moves), new List<double>(Moves), new List<double>(Moves));
        var (allocated, hits, most) = (0L, 0L, 0);
        for (var k = -Moves; k < Moves; k++)
        {
            var at = (k + Moves) % Moves;
            var cursor = new System.Numerics.Vector2(100 + (at * 8.6f), (Height / 2f) + (300 * MathF.Sin(at * 0.07f)));
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            _ = engine.OnPointer(
                new PointerEvent(PointerEventKind.Move, cursor, PointerButtons.None, PointerButtons.None, ModifierKeys.None, PointerKind.Mouse, start)
            );
            var moved = Stopwatch.GetTimestamp();
            engine.RenderFrame();
            var drawn = Stopwatch.GetTimestamp();
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (k >= 0)
            {
                moves.Add(Stopwatch.GetElapsedTime(start, moved).TotalMilliseconds);
                frames.Add(Stopwatch.GetElapsedTime(moved, drawn).TotalMilliseconds);
                both.Add(Stopwatch.GetElapsedTime(start, drawn).TotalMilliseconds);
                (allocated, hits, most) = (allocated + bytes, hits + engine.Hover.Length, Math.Max(most, engine.Hover.Length));
            }

            var left = period - Stopwatch.GetElapsedTime(start);
            if (left > TimeSpan.Zero)
            {
                TickTimer.Sleep(left);
            }
        }

        Print($"hover_move: {Line(moves)}");
        Print($"hover_frame: {Line(frames)}");
        Print($"hover_both: {Line(both)}");
        Print($"hover_hits: mean={hits / (double)Moves:F1} most={most} allocated={allocated} bytes");
    }

    /// <summary>
    /// Times the default hover's moves alone at 200 seeded pixels above the lines, on them, and below them: y in [10, 100] over
    /// [1, 1000] of a log scale is the middle third of the panel.
    /// </summary>
    private static void Moves(PlotEngine engine)
    {
        var random = new Random(1);
        foreach (var (name, low, high) in new[] { ("above", 0.05f, 0.28f), ("on", 0.35f, 0.65f), ("below", 0.72f, 0.95f) })
        {
            var times = new List<double>(200);
            var hits = 0;
            for (var k = -20; k < 200; k++)
            {
                var cursor = new System.Numerics.Vector2(random.NextSingle() * Width, (low + (random.NextSingle() * (high - low))) * Height);
                var start = Stopwatch.GetTimestamp();
                _ = engine.OnPointer(
                    new PointerEvent(
                        PointerEventKind.Move,
                        cursor,
                        PointerButtons.None,
                        PointerButtons.None,
                        ModifierKeys.None,
                        PointerKind.Mouse,
                        start
                    )
                );
                if (k >= 0)
                {
                    times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    hits += engine.Hover.Length;
                }
            }

            Print($"move_{name}: {Line(times)} hits={hits}");
        }
    }

    /// <summary>
    /// Makes the rows: a seeded walk a series, from a level of its own in [10, 90], over the same evenly spaced x in [0, 100].
    /// The rows of a series lie together, or the rows of an x do.
    /// </summary>
    private static (DataTable Table, Column<double> X, Column<float> Y) Data(int series, int rows, string order)
    {
        var count = checked(series * rows);
        var (xs, ys, codes) = (new double[count], new float[count], new int[count]);
        var together = order != "mixed";
        _ = Parallel.For(0, series, s =>
        {
            var random = new Random(s);
            var y = 10 + (80 * random.NextDouble());
            for (var r = 0; r < rows; r++)
            {
                var at = together ? ((long)s * rows) + r : ((long)r * series) + s;
                y = Math.Clamp(y + ((random.NextDouble() - 0.5) * 1.5), order is "log" or "holes" ? 10 : 0, 100);
                var drawn =
                    order == "log" && r % 1000 == 500 ? -1
                    : order == "holes" && r % 2 == 1 ? float.NaN
                    : (float)y;
                (xs[at], ys[at], codes[at]) = (100.0 * r / (rows - 1), drawn, s);
            }
        });
        if (order == "one")
        {
            for (var i = 0; i < count; i++)
            {
                xs[i] = 100.0 * i / (count - 1);
            }
        }

        var (x, yColumn) = (Column.Wrap(xs), Column.Wrap(ys));
        var names = Enumerable.Range(0, series).Select(s => string.Create(CultureInfo.InvariantCulture, $"s{s}")).ToArray();
        var table = DataTable
            .Create()
            .Add("x", x)
            .Add("y", yColumn)
            .Add("g", Column.Categorical([.. codes.Select(c => (string?)names[c])], names))
            .Build();
        return (table, x, yColumn);
    }

    /// <summary>Prints the GPU's clock and performance state right after the frames, from nvidia-smi.</summary>
    private static void PrintClock()
    {
        using var smi = Process.Start(
            new ProcessStartInfo("nvidia-smi", "--query-gpu=clocks.gr,pstate,utilization.gpu --format=csv,noheader")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        )!;
        Print($"clock after the frames: {smi.StandardOutput.ReadToEnd().Trim()}");
        smi.WaitForExit();
    }

    private static string Line(List<double> values)
    {
        var sorted = values.Order().ToArray();
        double At(double share) => sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * share))];
        return string.Create(CultureInfo.InvariantCulture, $"p50={At(0.5):F3} p95={At(0.95):F3} max={At(1):F3} ms");
    }

    private static void Print(FormattableString text) => Console.WriteLine(FormattableString.Invariant(text));
}
