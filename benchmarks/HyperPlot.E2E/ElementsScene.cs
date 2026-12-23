using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scene of a layer of many elements (design §9 "要素の密度（行 R3e3）", requirement P-3): a <see cref="PlotEngine"/> over
/// one layer of seeded rects, segments, bars, vertical rules, or error bars in float columns, colored by a number, at
/// 1,920 × 1,080 on the hardware, a frame every 16.7 ms or more. It prints the time from the plot to the first picture and
/// to the settled one, the time of the picture of a view on the workers and the time until a new view is settled, and the
/// CPU time, the GPU time, and the allocations of the frames of a mouse that moves, of a pan, of a zoom, and of a pan
/// in a view of single elements.
/// </summary>
internal static class ElementsScene
{
    private const int BlockLength = 1 << 16;
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(5);
    private static readonly PanelId Panel = new(0, 0);

    // The host's mark of a frame, a new one for each, without which the engine follows no clock of the GPU (design §5.5.2).
    private static TimeSpan Mark => Stopwatch.GetElapsedTime(0);

    /// <summary>Runs the scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">The geom, the count, the frames of a sequence (300 by default), the way of drawing ("auto" by default), and the rounds after the warm-up one (3 by default); or "steps" for the way, and the width of the error bars' lines; or "grow", and the rows appended before a frame.</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 2 || args[0] is not ("rect" or "segment" or "bar" or "rule" or "errorbar"))
        {
            Console.Error.WriteLine(
                "elements <rect|segment|bar|rule|errorbar> <count> [frames] [auto|elements|density|steps|grow] [rounds|stroke|rows a frame]"
            );
            return 2;
        }

        var geom = args[0];
        var count = checked((int)double.Parse(args[1], CultureInfo.InvariantCulture));
        var frames = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 300;
        if (args.Length > 3 && args[3] == "steps")
        {
            return Steps(geom, count, frames, args.Length > 4 ? float.Parse(args[4], CultureInfo.InvariantCulture) : null);
        }

        if (args.Length > 3 && args[3] == "grow")
        {
            return Grow(geom, count, frames, args.Length > 4 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 200);
        }

        var draw = args.Length > 3 ? Enum.Parse<ElementDraw>(args[3], ignoreCase: true) : ElementDraw.Auto;
        var rounds = args.Length > 4 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 3;
        var plot = Make(geom, count, draw);
        using var backend = D3D11Backend.Create();
        using var engine = new PlotEngine(backend, 1920, 1080);
        TickTimer.Begin();
        try
        {
            var shown = Stopwatch.StartNew();
            engine.SetPlot(plot);
            var first = -1.0;
            engine.RenderFrame(Mark);
            while (first < 0 || engine.IsProvisional)
            {
                if (shown.Elapsed > Deadline)
                {
                    Console.Error.WriteLine("The first display was still provisional at the deadline.");
                    return 1;
                }

                Thread.Sleep(1);
                engine.RenderFrame(Mark);
                if (first < 0 && engine.Plan is { List.Images.Length: > 0 })
                {
                    first = shown.Elapsed.TotalMilliseconds;
                }
            }

            var guide = HoverScene.Panel(engine);
            Print(
                $"elements geom={geom} count={count} draw={draw} frames={frames} viewport=1920x1080 panel={guide.Width}x{guide.Height} first_picture_ms={first:F1} settled_ms={shown.Elapsed.TotalMilliseconds:F1}"
            );
            Pictures(engine);

            var run = new SelectionScene.Runner(engine, backend) { Marks = true };
            for (var round = 0; round <= rounds; round++)
            {
                Settle(engine, View(0, 0));
                run.Sequence("hover", round, 30, frames, f =>
                    Move(engine, guide.Left, guide.Top, guide.Width, guide.Height, (f % frames) + 0.5, frames)
                );
                run.Sequence("pan", round, 30, frames, f => engine.Views.SetView(Panel, View(2, 0.001 * (f % 200))));
                run.Sequence("zoom", round, 30, frames, f => engine.Views.SetView(Panel, View(14.0 * Math.Abs((f % 120) - 60) / 60, 0)));
                Settle(engine, View(12, 0));
                run.Sequence("pan-deep", round, 30, frames, f => engine.Views.SetView(Panel, View(12, 0.000001 * (f % 200))));
            }

            using var process = Process.GetCurrentProcess();
            Print($"memory: working set {process.WorkingSet64 / 1048576.0:F0} MB, private {process.PrivateMemorySize64 / 1048576.0:F0} MB");
            return 0;
        }
        finally
        {
            _ = TickTimer.Report();
            TickTimer.End();
        }
    }

    /// <summary>
    /// Times the stages of the frames that draw single elements at fixed zooms, beside the elements and the pixels their
    /// quads shade: frames whose elements were read before ("held"), and the first frame of a view the workers read them for
    /// ("read"). Then it prints the frames of the script "zoom" one by one. The clock of the lines matches a log of the GPU's clock to them.
    /// </summary>
    private static int Steps(string geom, int count, int frames, float? stroke)
    {
        var plot = Make(geom, count, ElementDraw.Auto, stroke);
        using var inner = D3D11Backend.Create();
        var backend = new PointsScene.CountingBackend(inner);
        using var engine = new PlotEngine(backend, 1920, 1080);
        var gpu = new Dictionary<long, double>();
        inner.Timer.TestTimed = time => gpu[time.Frame] = time.Duration.TotalMilliseconds;
        TickTimer.Begin();
        try
        {
            engine.SetPlot(plot);
            engine.RenderFrame(Mark);
            _ = Settle(engine, View(0, 0));
            Print($"steps geom={geom} count={count} frames={frames} stroke={stroke?.ToString(CultureInfo.InvariantCulture) ?? "default"}");
            for (var zoom = 3.0; zoom <= 9; zoom += 0.5)
            {
                _ = Settle(engine, View(zoom, 0));
                if (!((IndexedElementPlan)engine.Plan!.Layers[0]).Panel.ShowsElements)
                {
                    Print($"step zoom=2^{zoom:F1} density");
                    continue;
                }

                var width = Math.Pow(2, -zoom);
                foreach (var isRead in (bool[])[false, true])
                {
                    var rows = new List<(long Frame, double[] Stages)>();
                    var (from, mark) = (DateTime.Now, MachineLoad.Now());
                    var began = Stopwatch.GetTimestamp();
                    for (var f = 0; f < (isRead ? frames / 4 : frames); f++)
                    {
                        // A thousandth of the view lies in the elements held; a view beside it does not.
                        engine.Views.SetView(Panel, View(zoom, width * (isRead ? (f + 1) % 2 : 0.001 * (f % 50))));
                        var row = Timed(engine, backend, ref began);
                        while (isRead && engine.IsProvisional)
                        {
                            row = Timed(engine, backend, ref began);
                        }

                        rows.Add(row);
                    }

                    var (elements, shaded) = Shaded(engine.Plan!.List);
                    var (others, _) = MachineLoad.CoresSince(mark);
                    var to = DateTime.Now;
                    for (var f = 0; f < 4; f++)
                    {
                        _ = Timed(engine, backend, ref began);
                    }

                    var times = rows.Select(row => gpu.GetValueOrDefault(row.Frame, double.NaN)).Where(double.IsFinite).ToArray();
                    string Of(int stage) => Pair([.. rows.Select(row => row.Stages[stage])]);
                    Print(
                        $"step zoom=2^{zoom:F1} {(isRead ? "read" : "held")} n={rows.Count} {from:HH:mm:ss.fff}-{to:HH:mm:ss.fff} elements={elements} shaded_mpx={shaded / 1e6:F1} cpu={Of(0)} scan={Of(1)} record={Of(2)} draw={Of(3)} end={Of(4)} rest={Of(5)} gc_pause={Of(6)} gpu={Pair(times)} other={others:F1}"
                    );
                }
            }

            Zoom(engine, backend, gpu);
            return 0;
        }
        finally
        {
            inner.Timer.TestTimed = null;
            TickTimer.End();
        }

        static string Pair(double[] values) =>
            string.Create(CultureInfo.InvariantCulture, $"{PointsScene.Percentile(values, 0.5):F2}/{PointsScene.Percentile(values, 0.95):F2}");
    }

    // The script "zoom" of the sequences frame by frame, twice there and back after one to warm up: what each frame drew, its
    // stages, its elements, the pixels shaded, the time predicted for its elements and the clock's ratio in it, and the GPU's time.
    private static void Zoom(PlotEngine engine, PointsScene.CountingBackend backend, Dictionary<long, double> gpu)
    {
        var rows =
            new List<(
                DateTime At,
                double Zoom,
                string Kind,
                int Elements,
                double Shaded,
                double Predicted,
                double Ratio,
                long Frame,
                double[] Stages
            )>();
        var (began, last) = (Stopwatch.GetTimestamp(), (ElementSet?)null);
        for (var f = 0; f < 360; f++)
        {
            var zoom = 14.0 * Math.Abs((f % 120) - 60) / 60;
            engine.Views.SetView(Panel, View(zoom, 0));
            var (frame, stages) = Timed(engine, backend, ref began);
            var at = DateTime.Now;
            var panel = ((IndexedElementPlan)engine.Plan!.Layers[0]).Panel;
            var kind =
                !panel.ShowsElements ? "density"
                : ReferenceEquals(panel.Set, last) ? "held"
                : "first";
            last = panel.ShowsElements ? panel.Set : last;
            var (elements, shaded) = Shaded(engine.Plan.List);
            if (f >= 120)
            {
                rows.Add((at, zoom, kind, elements, shaded, panel.Layer.LastTime, backend.Inner.Tick.ClockRatio, frame, stages));
            }
        }

        for (var f = 0; f < 4; f++)
        {
            _ = Timed(engine, backend, ref began);
        }

        Print($"frame,at,zoom,kind,elements,shaded_mpx,predicted,ratio,cpu,scan,record,draw,end,rest,gc_pause,gpu");
        foreach (var row in rows)
        {
            Print(
                $"frame,{row.At:HH:mm:ss.fff},{row.Zoom:F2},{row.Kind},{row.Elements},{row.Shaded / 1e6:F1},{row.Predicted:F2},{row.Ratio:F2},{string.Join(',', row.Stages.Select(static s => s.ToString("F2", CultureInfo.InvariantCulture)))},{gpu.GetValueOrDefault(row.Frame, double.NaN):F2}"
            );
        }
    }

    /// <summary>
    /// Times the frames of a table that grows before each of them, in a view of two fifths of x, as the p50, the p95, and the
    /// largest: apart, the frames that draw single elements and those that draw the density, and of each the frames that also
    /// record the layer that stands by (design §4.8 "伸びる表").
    /// </summary>
    private static int Grow(string geom, int count, int frames, int batch)
    {
        if (geom is not ("rect" or "segment"))
        {
            Console.Error.WriteLine("grow takes rect or segment: the x of the others is that of a count known before.");
            return 2;
        }

        var values = Values(geom, count + (frames * batch));
        using var table = AppendableTable.Create().Add<float>("a").Add<float>("b").Add<float>("c").Add<float>("d").Add<float>("v").Build();
        Append(count);
        using var inner = D3D11Backend.Create();
        var backend = new PointsScene.CountingBackend(inner);
        using var engine = new PlotEngine(backend, 1920, 1080);
        var gpu = new Dictionary<long, double>();
        inner.Timer.TestTimed = time => gpu[time.Frame] = time.Duration.TotalMilliseconds;
        TickTimer.Begin();
        try
        {
            engine.SetPlot(Spec(geom, table.Table, count, ElementDraw.Auto, null));
            engine.RenderFrame();
            _ = Settle(engine, new(ViewRange.FromValues(0, 0.4), ViewRange.FromValues(0, 1)));
            var rows = new List<(long Frame, bool Singles, double Cpu, double Aside)>();
            var (began, mark, replaced, layer) = (Stopwatch.GetTimestamp(), MachineLoad.Now(), 0, engine.Plan!.Layers[0]);
            for (var f = 0; f < frames; f++)
            {
                Append(batch);
                _ = engine.CheckRows();
                var (frame, stages) = Timed(engine, backend, ref began);
                var drawn = (IndexedElementPlan)engine.Plan!.Layers[0];
                rows.Add((frame, drawn.Panel.ShowsElements, stages[0], engine.Plan.RecordAsideTicks * 1000.0 / Stopwatch.Frequency));
                (layer, replaced) = (drawn, ReferenceEquals(layer, drawn) ? replaced : replaced + 1);
            }

            var (others, _) = MachineLoad.CoresSince(mark);
            for (var f = 0; f < 4; f++)
            {
                _ = Timed(engine, backend, ref began);
            }

            Print($"grow geom={geom} rows={count}..{table.Length} batch={batch} frames={frames} replaced={replaced} other={others:F1}");
            foreach (var kind in rows.GroupBy(static row => (row.Singles, Aside: row.Aside > 0)).OrderBy(static kind => kind.Key))
            {
                var sums = kind.Select(row => row.Cpu + gpu.GetValueOrDefault(row.Frame, double.NaN)).Where(double.IsFinite).ToArray();
                Print(
                    $"grow {(kind.Key.Singles ? "elements" : "density")} {(kind.Key.Aside ? "aside" : "plain")} n={kind.Count()} cpu={Of(kind.Select(static row => row.Cpu))} aside={Of(kind.Select(static row => row.Aside))} cpu+gpu={Of(sums)} timed={sums.Length} over16={sums.Count(static sum => sum > 16)}"
                );
            }

            return 0;
        }
        finally
        {
            inner.Timer.TestTimed = null;
            _ = TickTimer.Report();
            TickTimer.End();
        }

        void Append(int rows)
        {
            var first = (int)table.Length;
            using var write = table.BeginAppend(rows);
            for (var i = 0; i < values.Length; i++)
            {
                write.Write(table.Table.Col<float>("abcdv".Substring(i, 1)), values[i].AsSpan(first, rows));
            }

            write.Commit();
        }

        static string Of(IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            return sorted.Length == 0
                ? "none"
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"{PointsScene.Percentile(sorted, 0.5):F2}/{PointsScene.Percentile(sorted, 0.95):F2}/{sorted[^1]:F2}"
                );
        }
    }

    // Draws a frame a period after the last one: its number, and its milliseconds in all, in the choice of the drawing, the
    // recording, the sending and the draw calls, the closing, the rest, and the collector's pauses.
    private static (long Frame, double[] Stages) Timed(PlotEngine engine, PointsScene.CountingBackend backend, ref long began)
    {
        var left = TimeSpan.FromMilliseconds(16.7) - Stopwatch.GetElapsedTime(began);
        if (left > TimeSpan.Zero)
        {
            TickTimer.Sleep(left);
        }

        var (number, pause) = (backend.Inner.FramesBegun, GC.GetTotalPauseDuration());
        began = Stopwatch.GetTimestamp();
        engine.RenderFrame(Mark);
        var all = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
        static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        var (scan, record, draw, end) = (Ms(engine.Plan!.ScanTicks), Ms(engine.Plan.RecordTicks), Ms(backend.DrawTicks), Ms(backend.EndTicks));
        return (number, [all, scan, record, draw, end, all - scan - record - draw - end, (GC.GetTotalPauseDuration() - pause).TotalMilliseconds]);
    }

    // The elements of a list and the pixels in the target that the quads of their shader cover: the whole pixels that a rectangle
    // touches, and those in a line's reach on each side of it, half of its width and a pixel.
    private static (int Elements, double Pixels) Shaded(RenderList list)
    {
        var pixels = 0.0;
        foreach (ref readonly var rect in list.Rects)
        {
            pixels += Area(MathF.Floor(rect.X), MathF.Ceiling(rect.X + rect.Width), MathF.Floor(rect.Y), MathF.Ceiling(rect.Y + rect.Height));
        }

        foreach (ref readonly var call in list.ElementLineCalls)
        {
            var reach = (call.Style.Width / 2) + 1;
            foreach (ref readonly var line in list.ElementLines.Slice(call.Start, call.Count))
            {
                var (dx, dy) = (Math.Abs(line.B.X - line.A.X), Math.Abs(line.B.Y - line.A.Y));
                pixels += dx == 0 || dy == 0 ? Around(line.A, line.B, reach) : ((new Vector2(dx, dy).Length() + (2 * reach)) * 2 * reach);
                if (call.Parts == 3)
                {
                    var cap = new Vector2(line.Cap, 0);
                    pixels += Around(line.A - cap, line.A + cap, reach) + Around(line.B - cap, line.B + cap, reach);
                }
            }
        }

        return (list.Rects.Length + list.ElementLines.Length, pixels);

        static double Around(Vector2 a, Vector2 b, double reach) =>
            Area(Math.Min(a.X, b.X) - reach, Math.Max(a.X, b.X) + reach, Math.Min(a.Y, b.Y) - reach, Math.Max(a.Y, b.Y) + reach);

        static double Area(double x0, double x1, double y0, double y1) =>
            Math.Max(0, Math.Min(1920, x1) - Math.Max(0, x0)) * Math.Max(0, Math.Min(1080, y1) - Math.Max(0, y0));
    }

    // The time of the picture on the workers alone, and from a new view to the frame that shows it settled, at zooms of both axes.
    private static void Pictures(PlotEngine engine)
    {
        const int Repeats = 7;
        foreach (var zoom in (double[])[0, 1, 2, 4, 6, 8, 10])
        {
            var (paints, settles) = (new double[Repeats], new double[Repeats]);
            var elements = true;
            for (var repeat = 0; repeat < Repeats; repeat++)
            {
                Settle(engine, View(12, 0.0001));

                // A place of its own for each repeat, so that no picture made before is the view's.
                settles[repeat] = Settle(engine, View(zoom, 0.001 * (repeat + 1) * Math.Pow(2, -zoom)));
                var layer = (IndexedElementPlan)engine.Plan!.Layers[0];
                elements = layer.Panel.ShowsElements;
                if (elements || layer.Panel.Pictures.Shown is not { } picture)
                {
                    continue;
                }

                var painter = new ElementPainter(
                    PlotWorkerPool.Shared,
                    [layer.PartOf(1) with { Color = layer.PartColor }],
                    layer.NumberColors?.Copy(),
                    Strips
                );
                var made = new ViewPicture(picture.View, painter.HasValues, null);
                var began = Stopwatch.GetTimestamp();
                painter.Paint(made).GetAwaiter().GetResult();
                paints[repeat] = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
            }

            Print(
                $"view zoom=2^{zoom:F0} drawn={(elements ? "elements" : "density")} picture_ms median {Median(paints):F1} max {paints.Max():F1}, settled_ms median {Median(settles):F1} max {settles.Max():F1}"
            );
        }
    }

    private static ConcurrentBag<AmountStrip> Strips { get; } = [];

    private static double Median(double[] values) => values.Order().ElementAt(values.Length / 2);

    // Sets a view and draws until it is settled; returns the milliseconds.
    private static double Settle(PlotEngine engine, PanelView2D view)
    {
        var clock = Stopwatch.StartNew();
        engine.Views.SetView(Panel, view);
        engine.RenderFrame(Mark);
        while (engine.IsProvisional && clock.Elapsed < Deadline)
        {
            Thread.Sleep(1);
            engine.RenderFrame(Mark);
        }

        return clock.Elapsed.TotalMilliseconds;
    }

    // The view of a 2^zoom-th of [0, 1] on both axes around (0.37, 0.53), moved on x by a share of the data.
    private static PanelView2D View(double zoom, double moved)
    {
        var half = Math.Pow(2, -zoom) / 2;
        var (x, y) = zoom == 0 ? (0.5, 0.5) : (0.37, 0.53);
        return new(ViewRange.FromValues(x + moved - half, x + moved + half), ViewRange.FromValues(y - half, y + half));
    }

    private static void Move(PlotEngine engine, int left, int top, int width, int height, double frame, int frames)
    {
        var t = frame / frames;
        var at = new Vector2((float)(left + (width * (0.05 + (0.9 * t)))), (float)(top + (height * (0.5 + (0.35 * Math.Sin(t * 6 * Math.PI))))));
        _ = engine.OnPointer(
            new PointerEvent(
                PointerEventKind.Move,
                at,
                PointerButtons.None,
                PointerButtons.None,
                ModifierKeys.None,
                PointerKind.Mouse,
                engine.Time.GetTimestamp()
            )
        );
    }

    // The shapes of HyperPlot.DataPath's element scene, over [0, 1]², x of the bars, rules, and error bars in order.
    private static PlotSpec Make(string geom, int count, ElementDraw draw, float? stroke = null)
    {
        var values = Values(geom, count);
        var table = DataTable
            .Create()
            .Add("a", Column.Wrap(values[0]))
            .Add("b", Column.Wrap(values[1]))
            .Add("c", Column.Wrap(values[2]))
            .Add("d", Column.Wrap(values[3]))
            .Add("v", Column.Wrap(values[4]))
            .Build();
        return Spec(geom, table, count, draw, stroke);
    }

    private static float[][] Values(string geom, int count)
    {
        var (a, b, c, d, v) = (new float[count], new float[count], new float[count], new float[count], new float[count]);
        Parallel.For(0, (count + BlockLength - 1) / BlockLength, block =>
        {
            var random = new Random(1 + (block * 7919));
            var end = (int)Math.Min(count, (block + 1L) * BlockLength);
            for (var i = block * BlockLength; i < end; i++)
            {
                var (x, y) = (random.NextDouble(), random.NextDouble());
                var (w, h) = geom switch
                {
                    "rect" => (Size(random, -20, -9), Size(random, -20, -9)),
                    "segment" => Turned(Size(random, -20, -6), random.NextDouble()),
                    _ => (0, random.NextDouble() * 0.1),
                };
                x = geom is "rect" or "segment" ? x : (double)i / count;
                (a[i], b[i], c[i], d[i], v[i]) = ((float)x, (float)y, (float)(x + w), (float)(y + h), (float)random.NextDouble());
            }
        });
        return [a, b, c, d, v];
    }

    private static PlotSpec Spec(string geom, DataTable table, int count, ElementDraw draw, float? stroke)
    {
        var (x0, y0, x1, y1, by) = (
            table.Col<float>("a"),
            table.Col<float>("b"),
            table.Col<float>("c"),
            table.Col<float>("d"),
            table.Col<float>("v")
        );
        var plot = Plot.Create(table);
        plot = geom switch
        {
            "rect" => plot.Rect(x0, x1, y0, y1, r => r.ColorBy(by).Draw(draw)),
            "segment" => plot.Segment(x0, y0, x1, y1, s => s.ColorBy(by).Draw(draw)),
            "bar" => plot.Bar(x0, y0, width: 0.8 / count, configure: r => r.ColorBy(by).Draw(draw)),
            "rule" => plot.VRule(x0, s => s.ColorBy(by).Draw(draw)),
            _ => plot.ErrorBar(x0, y0, y1, configure: s =>
            {
                _ = s.ColorBy(by).Draw(draw);
                if (stroke is { } width)
                {
                    _ = s.Width(width);
                }
            }),
        };
        return plot.ScaleX(Scale.Linear().WithDomain(0, 1)).ScaleY(Scale.Linear().WithDomain(0, 1)).Build();
    }

    // A size whose logarithm is uniform between two powers of two.
    private static double Size(Random random, int from, int to) => Math.Pow(2, from + (random.NextDouble() * (to - from)));

    private static (double X, double Y) Turned(double length, double share) =>
        (length * Math.Cos(2 * Math.PI * share), length * Math.Sin(2 * Math.PI * share));

    private static void Print(FormattableString text) => Console.WriteLine(text.ToString(CultureInfo.InvariantCulture));
}
