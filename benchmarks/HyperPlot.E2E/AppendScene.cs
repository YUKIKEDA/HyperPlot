using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// Requirement P-7's scenes of the full view and the latest view that follow (design §9 "追記（行 C4a）", Issue #835 decisions 17 to 22): 16 lines
/// of a table that another thread appends 625,000 rows a second to, 1e7 values a second in total, drawn at 1,920 × 1,080
/// with no view set, one tick every 16.7 ms as a host draws them. It prints the time from each commit to the return of the
/// Present of the first frame that holds its rows, and to that frame's end on the GPU; each frame's CPU and GPU time and their
/// sum; the ticks that were skipped; the frames' intervals; the time the appends took of the appending thread; and the bytes the frames allocated, apart for the frames with no new tick label.
/// <c>append &lt;uniform|stored|points|numbers&gt; [seconds] [rows an append] [full|width|rows]</c>; <c>width</c> and <c>rows</c> show the
/// latest 10 s of x, or as many rows, with y fitted to them (row C4b); <c>points</c> draws one point layer of 1,000,000 rows at
/// the start instead, whose index is made again as it grows, and notes its delay without a target (Issue #835 decision 4).
/// <c>numbers</c> draws it as raw points colored, with nice, and sized by the x that every append widens (Issue #876): it also prints
/// the frames that lacked points of the layer, those that lacked more than the rows of the last replacement, and the time to find the scales of the layer that stands by, a stage of the frame.
/// </summary>
internal static class AppendScene
{
    private const int LineCount = 16;
    private const int FirstPoints = 1_000_000;
    private const int Warmup = 120;
    private const int RowsPerSecond = 625_000;
    private const int LatestSeconds = 10;
    private const int Ring = 1 << 20;
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);

    internal static int Run(ReadOnlySpan<string> args)
    {
        var numbers = args[0] == "numbers";
        var points = numbers || args[0] == "points";
        var stored = args[0] switch
        {
            "stored" or "points" or "numbers" => true,
            "uniform" => false,
            _ => throw new ArgumentException("append takes uniform, stored, points, or numbers."),
        };
        var lines = points ? 1 : LineCount;
        var seconds = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 60;
        var batch = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 1_000;
        var view = args.Length > 3 ? args[3] : "full";
        var follow = view switch
        {
            "full" => XFollow.Full,
            "width" => XFollow.LatestWidth(LatestSeconds),
            "rows" => XFollow.LatestRows(LatestSeconds * RowsPerSecond),
            _ => throw new ArgumentException("append shows full, width, or rows."),
        };
        var builder = AppendableTable.Create();
        _ = stored ? builder.Add<double>("x") : builder.AddUniform("x", 0, 1.0 / RowsPerSecond);
        for (var i = 0; i < lines; i++)
        {
            builder.Add<float>($"y{i}");
        }

        using var table = builder.Build();
        var plot = Plot.Create(table.Table);
        for (var i = 0; i < lines; i++)
        {
            _ =
                numbers
                    ? plot.Point(table.Table.Col<double>("x"), table.Table.Col<float>($"y{i}"), p =>
                        p.Draw(PointDraw.Points).ColorBy(table.Table.Col<double>("x")).SizeBy(table.Table.Col<double>("x"))
                    )
                : points ? plot.Point(table.Table.Col<double>("x"), table.Table.Col<float>($"y{i}"))
                : plot.Line(table.Table.Col<double>("x"), table.Table.Col<float>($"y{i}"));
        }

        TickTimer.Begin();
        using var backend = D3D11Backend.Create();
        using var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        _ = DensityScene.Warm(backend);
        using var engine = new PlotEngine(backend, 1920, 1080, 1, pool);
        using var surface = new D3D11SharedSurface(backend, engine.Width, engine.Height);
        var spec = plot.Build();
        engine.SetPlot(numbers ? spec with { ScaleColor = Scale.Sequential(ColorMaps.Viridis, Scale.Linear() with { Nice = true }) } : spec);
        engine.Views.SetFollow(follow);
        var changes = 0;
        engine.FullRangeChanged += () => changes++;
        if (view != "full")
        {
            engine.Constraints.Add(new AutoRangeY(engine));
        }

        var writer = new Writer(table, stored, lines, batch, seconds + 10);
        var total = Warmup + (seconds * 60);
        var doneAt = new long[total + 1_000];
        var gpuMs = new double[total + 1_000];
        Array.Fill(gpuMs, double.NaN);
        backend.Timer.TestTimed = time =>
        {
            if (time.Frame < gpuMs.Length)
            {
                gpuMs[time.Frame] = time.Duration.TotalMilliseconds;
            }
        };
        using var watch = new LeadScene.DoneWatch(backend, LeadScene.Frames(backend), doneAt);
        var frames = new List<Frame>(total);
        var (cpu, interval, still, labelled) = (new List<double>(total), new List<double>(total), new List<double>(total), new List<double>(total));
        var (labels, texts, skipped, missed, idle, unsteady, late) = (0, 0, 0, 0, 0, 0, 0);
        var tried = new List<double>(total);
        var (ahead, lacking, lackingFrom, lackingOld, replaced) = (new List<double>(total), 0, 0L, 0, 0);
        var (drawn, before, views) = (0L, 0L, new List<string>());
        var seenTo = 0.0;
        var grew = new List<(int Tick, long Bytes)>(total);
        var load = MachineLoad.Now();
        var collections = GC.CollectionCount(0);
        long previous = 0;
        writer.Start(points ? FirstPoints : 0);
        var began = Stopwatch.GetTimestamp();
        try
        {
            for (var f = 0; f < total; f++)
            {
                var start = Stopwatch.GetTimestamp();
                if (f > Warmup)
                {
                    interval.Add(Stopwatch.GetElapsedTime(previous, start).TotalMilliseconds);
                }

                // A tick that starts after the next one was due would have been skipped by a host, which draws one a refresh.
                missed += f >= Warmup && start >= DueAt(f + 1) ? 1 : 0;
                previous = start;
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                if (engine.CheckRows())
                {
                    var number = LeadScene.Frames(backend);
                    using (backend.BeginFrame())
                    {
                        engine.RenderFrame(TimeSpan.FromTicks(f + 1));
                        if (!engine.LastFrameSkipped)
                        {
                            surface.Present(engine.Target);
                        }
                    }

                    var presented = Stopwatch.GetTimestamp();
                    _ = surface.TryTakeCompleted(out _);
                    allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                    if (engine.LastFrameSkipped)
                    {
                        skipped += f >= Warmup ? 1 : 0;
                    }
                    else
                    {
                        watch.Signal(number);
                        frames.Add(
                            new Frame(number, RowsDrawn(engine.Plan!), presented, Stopwatch.GetElapsedTime(start, presented).TotalMilliseconds)
                        );
                        unsteady += engine.IsProvisional && f >= Warmup ? 1 : 0;
                        var now = Labels(engine);
                        if (f >= Warmup)
                        {
                            if (engine.Plan!.AheadTicks > 0)
                            {
                                ahead.Add(engine.Plan.AheadTicks * 1e6 / Stopwatch.Frequency);
                            }

                            if (frames[^1].Rows != drawn)
                            {
                                (replaced, before, drawn) = (replaced + (drawn != 0 ? 1 : 0), drawn, frames[^1].Rows);
                            }

                            var there = numbers ? PointsThere(engine.Plan) : drawn;
                            var shown = engine.Plan.Guides.PanelAt(0).X.FinalDomain;
                            if (there < drawn && views.Count < 8)
                            {
                                views.Add($"rows {before} -> {drawn}, there {there}, x to {seenTo:F3} -> {shown.Origin + shown.Upper:F3}");
                            }

                            seenTo = shown.Origin + shown.Upper;
                            lackingOld += there < before ? 1 : 0;
                            if (there < drawn)
                            {
                                (lacking, lackingFrom) = (lacking + 1, lackingFrom == 0 ? drawn : lackingFrom);
                            }

                            cpu.Add(frames[^1].Cpu);
                            (
                                now != labels ? labelled
                                : backend.Text.CacheCount != texts ? tried
                                : still
                            ).Add(allocated);
                            if (now == labels && backend.Text.CacheCount == texts && allocated > 0)
                            {
                                grew.Add((f, allocated));
                            }
                        }

                        (labels, texts) = (now, backend.Text.CacheCount);
                    }
                }
                else
                {
                    idle += f >= Warmup ? 1 : 0;
                }

                // The ticks lie on a grid, as a screen's refreshes do: a tick that starts late does not move the ones after it.
                // A sleep of 1 ms wakes up to 1 ms late, so the last 2 ms are yields.
                var next = DueAt(f + 1);
                late += f >= Warmup && Stopwatch.GetTimestamp() > next ? 1 : 0;
                while (Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), next) is var left && left > TimeSpan.Zero)
                {
                    TickTimer.Sleep(left > TimeSpan.FromMilliseconds(2) ? TimeSpan.FromMilliseconds(1) : TimeSpan.Zero);
                }

                TickTimer.Record(start);
            }
        }
        finally
        {
            writer.Stop();
            TickTimer.End();
        }

        var (others, own) = MachineLoad.CoresSince(load);
        collections = GC.CollectionCount(0) - collections;
        var drained = Stopwatch.StartNew();
        while (Volatile.Read(ref doneAt[frames[^1].Number]) == 0 && drained.Elapsed < TimeSpan.FromSeconds(10))
        {
            Thread.Sleep(1);
        }

        // The GPU times of the last frames, which no later frame's read of the timer took.
        _ = backend.FramesInFlight;
        backend.Timer.TestTimed = null;
        var timed = frames.Skip(Warmup).Where(f => !double.IsNaN(gpuMs[f.Number])).ToArray();
        var gpu = timed.Select(f => gpuMs[f.Number]).ToList();
        var sum = timed.Select(f => f.Cpu + gpuMs[f.Number]).ToList();

        // Each append's rows are in the first frame that read a count at or past its last row.
        var (presentDelay, gpuDelay, missing) = (new List<double>(writer.Appends), new List<double>(writer.Appends), 0);
        var first = frames[Warmup].Presented;
        var at = 0;
        for (var a = 0; a < writer.Appends; a++)
        {
            var (committed, rows) = writer.Commit(a);
            while (at < frames.Count && frames[at].Rows < rows)
            {
                at++;
            }

            if (at == frames.Count)
            {
                missing++;
            }
            else if (committed >= first)
            {
                presentDelay.Add(Stopwatch.GetElapsedTime(committed, frames[at].Presented).TotalMilliseconds);
                gpuDelay.Add(Stopwatch.GetElapsedTime(committed, doneAt[frames[at].Number]).TotalMilliseconds);
            }
        }

        // The time between two frames that drew other rows: every frame for lines, every index for points.
        var changed = new List<double>();
        var last = frames[Warmup];
        foreach (var frame in frames.Skip(Warmup + 1))
        {
            if (frame.Rows != last.Rows)
            {
                changed.Add(Stopwatch.GetElapsedTime(last.Presented, frame.Presented).TotalMilliseconds);
                last = frame;
            }
        }

        var twoFrames = 2 * Period.TotalMilliseconds;
        var (delay95, sum95) = (PointsScene.Percentile([.. presentDelay], 0.95), PointsScene.Percentile([.. sum], 0.95));
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"append x={args[0]} view={view} lines={lines} seconds={seconds} rows_an_append={batch} rows={table.Length} values_per_s={writer.RowsAppended * lines / writer.Seconds:F0} other_cores={others:F2} own_cores={own:F2} gen0={collections}"
            )
        );
        if (engine.CurrentView(new PanelId(0, 0)) is PanelView2D shown)
        {
            var (x, y, all) = (shown.X, shown.Y, engine.FullRange(new PanelId(0, 0), ViewAxes.X));
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"last_view: x {x.LowValue:G9} to {x.HighValue:G9} y {y.LowValue:G6} to {y.HighValue:G6} full_x {all.LowValue:G9} to {all.HighValue:G9} full_range_changes={changes}"
                )
            );
        }

        Console.WriteLine($"commit_to_present_ms: {LeadScene.Stats(presentDelay)} (appends after the last frame: {missing})");
        Console.WriteLine($"picture_changed_ms: {LeadScene.Stats(changed)}");
        Console.WriteLine($"commit_to_gpu_done_ms: {LeadScene.Stats(gpuDelay)}");
        Console.WriteLine($"frame_interval_ms: {LeadScene.Stats(interval)}");
        Console.WriteLine($"cpu_frame_ms: {LeadScene.Stats(cpu)}");
        if (numbers)
        {
            Console.WriteLine($"scales_ahead_us: {LeadScene.Stats(ahead)} frames={ahead.Count}");
            Console.WriteLine(
                $"frames_lacking_points={lacking} of {cpu.Count} first_at_rows={lackingFrom} lacking_old_rows={lackingOld} replacements={replaced}"
            );
            views.ForEach(Console.WriteLine);
        }

        Console.WriteLine($"gpu_frame_ms: {LeadScene.Stats(gpu)} timed={timed.Length} of {frames.Count - Warmup}");
        Console.WriteLine($"cpu_plus_gpu_of_a_frame_ms: {LeadScene.Stats(sum)}");
        Console.WriteLine($"skipped_ticks={skipped} missed_ticks={missed} late_ticks={late} ticks_without_rows={idle} provisional_frames={unsteady}");
        Console.WriteLine($"bytes_same_labels: {LeadScene.Stats(still)} frames_that_allocated={still.Count(b => b > 0)}");
        Console.WriteLine(
            $"ticks_of_same_labels_that_allocated (warm-up {Warmup}): {string.Join(' ', grew.Take(40).Select(g => $"{g.Tick}:{g.Bytes}"))}"
        );
        Console.WriteLine($"bytes_same_labels_but_a_new_text_tried: {LeadScene.Stats(tried)}");
        Console.WriteLine($"bytes_new_labels: {LeadScene.Stats(labelled)}");
        Console.WriteLine(
            string.Create(CultureInfo.InvariantCulture, $"appending_thread_core_percent={writer.BusyPercent:F2} append_us: {writer.Times()}")
        );
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"targets: commit_to_present p95 {delay95:F2} <= {twoFrames:F1} {delay95 <= twoFrames}; cpu+gpu p95 {sum95:F2} <= 16.7 {sum95 <= 16.7}; skipped and missed ticks {skipped + missed} = 0 {skipped + missed == 0}; appending thread {writer.BusyPercent:F2} <= 10 {writer.BusyPercent <= 10}"
            )
        );
        _ = TickTimer.Report();
        return 0;

        long DueAt(int tick) => began + (long)(tick * Period.TotalSeconds * Stopwatch.Frequency);
    }

    /// <summary>Returns a hash of the tick labels' characters, so that a frame with a new label is told from the others.</summary>
    private static int Labels(PlotEngine engine)
    {
        var guide = engine.Plan!.Guides.PanelAt(0);
        var hash = default(HashCode);
        Add(guide.X.TickLabels, ref hash);
        Add(guide.Y.TickLabels, ref hash);
        return hash.ToHashCode();

        static void Add(HyperPlot.TickLabelList labels, ref HashCode hash)
        {
            foreach (var label in labels)
            {
                hash.Add(string.GetHashCode(label, StringComparison.Ordinal));
            }
        }
    }

    /// <summary>The spec the plan compiles: its layers' columns are as long as the rows the layer draws.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pinned")]
    private static extern ref PlotSpec? Pinned(PlotPlan plan);

    /// <summary>The rows the first layer draws: the frame's for a line, those of its index for points.</summary>
    private static long RowsDrawn(PlotPlan plan)
    {
        var spec = Pinned(plan)!;
        return spec.Layers[0] is PointLayerSpec point ? point.X.Column.Length : spec.Data.Length;
    }

    /// <summary>Returns the points of the pages on the GPU, those of their codes too, that the last frame drew.</summary>
    private static long PointsThere(PlotPlan plan)
    {
        var there = 0L;
        foreach (ref readonly var run in plan.List.ResidentRuns)
        {
            there += run.Slot < 0 || run.Codes is { Drawn: true, Slot: < 0 } ? 0 : run.Count;
        }

        return there;
    }

    /// <summary>A frame shown: its number, the rows it drew, when its Present returned, and its CPU time in milliseconds.</summary>
    private readonly record struct Frame(long Number, long Rows, long Presented, double Cpu);

    /// <summary>The thread that appends at the scene's rate and notes each commit's time.</summary>
    private sealed class Writer
    {
        private readonly AppendableTable _table;
        private readonly bool _stored;
        private readonly int _batch;
        private readonly float[][] _values;
        private readonly long[] _committed;
        private readonly long[] _spent;
        private readonly Thread _thread;
        private volatile bool _stop;
        private long _first;
        private long _began;
        private long _ended;

        public Writer(AppendableTable table, bool stored, int lines, int batch, int seconds)
        {
            (_table, _stored, _batch) = (table, stored, batch);
            var capacity = (int)((long)seconds * RowsPerSecond / batch);
            (_committed, _spent) = (new long[capacity], new long[capacity]);

            // A random walk a line, made before the run: a source has its values, and making them is no part of appending.
            _values = new float[lines][];
            for (var i = 0; i < lines; i++)
            {
                var (random, value) = (new Random(i), 0.0);
                _values[i] = new float[Ring + batch];
                for (var j = 0; j < _values[i].Length; j++)
                {
                    value += random.NextDouble() - 0.5;
                    _values[i][j] = (float)(value + (i * 1_000));
                }
            }

            _thread = new Thread(Append) { IsBackground = true, Name = "append" };
        }

        public int Appends { get; private set; }

        public long RowsAppended => (long)Appends * _batch;

        public double Seconds => Stopwatch.GetElapsedTime(_began, _ended).TotalSeconds;

        public double BusyPercent => 100.0 * _spent.AsSpan(0, Appends).ToArray().Sum() / (_ended - _began);

        /// <summary>Appends the rows there at the start, then starts the thread.</summary>
        public void Start(int rows)
        {
            if (rows > 0)
            {
                var walk = _values[0].AsSpan(0, rows).ToArray();
                using var first = _table.BeginAppend(rows);
                first.Write(_table.Table.Col<double>("x"), [.. Enumerable.Range(-rows, rows).Select(i => i / (double)RowsPerSecond)]);
                first.Write(_table.Table.Col<float>("y0"), walk);
                first.Commit();
            }

            _first = rows;
            _thread.Start();
        }

        public void Stop()
        {
            _stop = true;
            _thread.Join();
        }

        public (long Committed, long Rows) Commit(int append) => (_committed[append], _first + ((append + 1L) * _batch));

        public string Times() => LeadScene.Stats([.. _spent.Take(Appends).Select(t => (t * 1e6) / Stopwatch.Frequency)]);

        private void Append()
        {
            var x = _stored ? _table.Table.Col<double>("x") : default;
            var y = Enumerable.Range(0, _values.Length).Select(i => _table.Table.Col<float>($"y{i}")).ToArray();
            var times = new double[_batch];
            _began = Stopwatch.GetTimestamp();
            for (var a = 0; a < _committed.Length && !_stop; a++)
            {
                for (var i = 0; _stored && i < times.Length; i++)
                {
                    // Uneven steps: each of 3 rows is late by a part of a step.
                    var row = ((long)a * _batch) + i;
                    times[i] = (row + ((row % 3) * 0.3)) / RowsPerSecond;
                }

                while (Stopwatch.GetElapsedTime(_began).TotalSeconds * RowsPerSecond < (a + 1.0) * _batch)
                {
                    Thread.Sleep(1);
                }

                var start = Stopwatch.GetTimestamp();
                using (var batch = _table.BeginAppend(_batch))
                {
                    if (_stored)
                    {
                        batch.Write(x, times);
                    }

                    var from = (int)(((long)a * _batch) % Ring);
                    for (var i = 0; i < y.Length; i++)
                    {
                        batch.Write(y[i], _values[i].AsSpan(from, _batch));
                    }

                    batch.Commit();
                }

                _committed[a] = Stopwatch.GetTimestamp();
                _spent[a] = _committed[a] - start;
                Appends = a + 1;
            }

            _ended = Stopwatch.GetTimestamp();
        }
    }
}
