using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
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

    /// <summary>Runs the scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">The geom, the count, the frames of a sequence (300 by default), the way of drawing ("auto" by default), and the rounds after the warm-up one (3 by default).</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 2 || args[0] is not ("rect" or "segment" or "bar" or "rule" or "errorbar"))
        {
            Console.Error.WriteLine("elements <rect|segment|bar|rule|errorbar> <count> [frames] [auto|elements|density] [rounds]");
            return 2;
        }

        var geom = args[0];
        var count = checked((int)double.Parse(args[1], CultureInfo.InvariantCulture));
        var frames = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 300;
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
            engine.RenderFrame();
            while (first < 0 || engine.IsProvisional)
            {
                if (shown.Elapsed > Deadline)
                {
                    Console.Error.WriteLine("The first display was still provisional at the deadline.");
                    return 1;
                }

                Thread.Sleep(1);
                engine.RenderFrame();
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

            var run = new SelectionScene.Runner(engine, backend);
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
        engine.RenderFrame();
        while (engine.IsProvisional && clock.Elapsed < Deadline)
        {
            Thread.Sleep(1);
            engine.RenderFrame();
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
    private static PlotSpec Make(string geom, int count, ElementDraw draw)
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
        var table = DataTable
            .Create()
            .Add("a", Column.Wrap(a))
            .Add("b", Column.Wrap(b))
            .Add("c", Column.Wrap(c))
            .Add("d", Column.Wrap(d))
            .Add("v", Column.Wrap(v))
            .Build();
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
            _ => plot.ErrorBar(x0, y0, y1, configure: s => s.ColorBy(by).Draw(draw)),
        };
        return plot.ScaleX(Scale.Linear().WithDomain(0, 1)).ScaleY(Scale.Linear().WithDomain(0, 1)).Build();
    }

    // A size whose logarithm is uniform between two powers of two.
    private static double Size(Random random, int from, int to) => Math.Pow(2, from + (random.NextDouble() * (to - from)));

    private static (double X, double Y) Turned(double length, double share) =>
        (length * Math.Cos(2 * Math.PI * share), length * Math.Sin(2 * Math.PI * share));

    private static void Print(FormattableString text) => Console.WriteLine(text.ToString(CultureInfo.InvariantCulture));
}
