using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.DataPath;
using HyperPlot.Interaction;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scene of Issue #712's spike (design §5.5.2 "クランプする軸" "端の山"): what the raw points piled at the edges of a
/// view on clamped axes cost the GPU. One <see cref="PlotEngine"/> of 1,920 × 1,080 on a D3D11 backend draws an Auto point
/// layer over the density scene's uniform seeded files, both scales clamped, for each diameter of <see cref="Diameters"/>
/// and each view of <see cref="Shapes"/>: the corner piles of a view a thousandth of the range wide, the piles of the left and
/// right edges of a slab a hundredth wide over the whole y range, those of the bottom and top edges of a slab over the whole x
/// range, and two boxes a tenth and three tenths wide, whose piles are at the corners and the edges both. Each view is drawn
/// <see cref="Warmup"/> ticks and then <see cref="Measured"/> ticks, a tick every 16.7 ms or more with the tick's mark,
/// moved by a millionth of its width every other tick so that each frame draws. One row a frame goes to the file: the
/// diameter, the view, the tick, the time of day at the frame's start and end (for the clock log), the kind and the
/// provisional mark, the CPU and GPU times, and what the layer's choice read (the upper count, the largest bin, the predicted
/// time and its terms). Before the frames, each view's points are counted from the files, exactly: those in the view, on each
/// edge's pile (outside the view on one axis only), and on each corner's (outside on both); they go to the file of piles.
/// Options after the order, for the implementation's measurement (§9 "クランプする軸の端の山"): <c>clamp=x|y|both</c> (both by
/// default), <c>shape=</c> a <see cref="MarkerShape"/> (a circle by default), <c>views=</c> names of <see cref="Shapes"/>
/// joined by commas (all but the two of one pile by default), and <c>diameters=</c> joined by commas. "corner1" and "edge1"
/// are views near the data's upper right whose piles are nearly all at one corner or along one edge.
/// </summary>
internal static class PileScene
{
    private const int Warmup = 120;
    private const int Measured = 300;
    private const int Flush = 48;
    private static readonly float[] Diameters = [1, 2, 4, 6, 8, 12];
    private static readonly (string Name, double HalfX, double HalfY)[] Shapes =
    [
        ("corner", 0.0005, 0.0005),
        ("edgex", 0.005, 0.5),
        ("edgey", 0.5, 0.005),
        ("box10", 0.05, 0.05),
        ("box30", 0.15, 0.15),
        ("corner1", 0.0005, 0.0005),
        ("edge1", 0.005, 0.5),
    ];

    // The middles of the views; "corner1" and "edge1" lie near the data's upper right, the others at its middle.
    private static readonly (double X, double Y)[] Middles =
    [
        (0.5, 0.5),
        (0.5, 0.5),
        (0.5, 0.5),
        (0.5, 0.5),
        (0.5, 0.5),
        (0.995, 0.995),
        (0.99, 0.5),
    ];

    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>Runs the scene; returns the exit code.</summary>
    /// <param name="args">The folder of the data files, the count, the file for one row a frame, "forward" or "reverse" for the order of the diameters, and "rect" to print the plot area and stop, or the options.</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        var options = new Options(true, true, MarkerShape.Circle, [0, 1, 2, 3, 4], Diameters, false);
        var good = args.Length >= 4 && args[3] is ("forward" or "reverse");
        for (var i = 4; good && i < args.Length; i++)
        {
            var (key, value) = args[i].IndexOf('=') is var at and > 0 ? (args[i][..at], args[i][(at + 1)..]) : (args[i], string.Empty);
            options = key switch
            {
                "rect" => options with { RectOnly = true },
                "clamp" when value is "x" or "y" or "both" => options with { ClampX = value != "y", ClampY = value != "x" },
                "shape" when Enum.TryParse<MarkerShape>(value, out var shape) => options with { Shape = shape },
                "views" => options with { Views = [.. value.Split(',').Select(v => Array.FindIndex(Shapes, s => s.Name == v))] },
                "diameters" => options with { Diameters = [.. value.Split(',').Select(d => float.Parse(d, CultureInfo.InvariantCulture))] },
                _ => options with { Views = [] },
            };
            good = options.Views.Length > 0 && !options.Views.Contains(-1);
        }

        if (!good)
        {
            Console.Error.WriteLine(
                "pile <dir> <count> <frame file> <forward|reverse> [rect] [clamp=x|y|both] [shape=<marker>] [views=a,b] [diameters=1,2]"
            );
            return 2;
        }

        var count = (long)double.Parse(args[1], CultureInfo.InvariantCulture);
        TickTimer.Begin();
        try
        {
            return Measure(args[0], count, args[2], args[3] == "reverse", options);
        }
        finally
        {
            _ = TickTimer.Report();
            TickTimer.End();
        }
    }

    private static int Measure(string directory, long count, string file, bool reverse, Options options)
    {
        _ = Directory.CreateDirectory(directory);
        var (xPath, yPath, written) = DensityScene.Ensure(directory, count, "uniform");
        Console.WriteLine($"files: {xPath} and {yPath}, seed {DensityScene.Seed}, {(written ? "written now" : "kept")}");
        var (lo, hi) = (0.0, PointFiles.Side);
        var views = new PanelView2D[Shapes.Length];
        for (var s = 0; s < Shapes.Length; s++)
        {
            var (_, halfX, halfY) = Shapes[s];
            var (middleX, middleY) = (lo + (Middles[s].X * (hi - lo)), lo + (Middles[s].Y * (hi - lo)));
            var (wx, wy) = (halfX * (hi - lo), halfY * (hi - lo));
            views[s] = new PanelView2D(ViewRange.FromValues(middleX - wx, middleX + wx), ViewRange.FromValues(middleY - wy, middleY + wy));
        }

        WritePiles(xPath, yPath, views, file + ".piles.csv");
        using var x = Column.MapFile<float>(xPath);
        using var y = Column.MapFile<float>(yPath);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        PlotSpec Make(float diameter) =>
            Plot.Create(table)
                .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Auto).Size(diameter).Shape(options.Shape))
                .ScaleX(Scale.Linear().WithDomain(lo, hi) with { Clamp = options.ClampX })
                .ScaleY(Scale.Linear().WithDomain(lo, hi) with { Clamp = options.ClampY })
                .Build();

        using var device = D3D11Backend.Create();
        _ = DensityScene.Warm(device);
        using var engine = new PlotEngine(device, 1920, 1080);
        var diameters = reverse ? options.Diameters.Reverse().ToArray() : options.Diameters;
        var shown = options.Views;
        var perView = Warmup + Measured;
        var rows = diameters.Length * shown.Length * Measured;
        var first = device.FramesBegun;
        var gpu = new double[(diameters.Length * shown.Length * (perView + Flush)) + 64];
        Array.Fill(gpu, double.NaN);
        device.Timer.TestTimed = time =>
        {
            var slot = time.Frame - first;
            if (slot >= 0 && slot < gpu.Length)
            {
                gpu[slot] = time.Duration.TotalMilliseconds;
            }
        };
        var (began, ended, cpu, frame) = (new DateTime[rows], new DateTime[rows], new double[rows], new long[rows]);
        var (kinds, provisional, upper, bin) = (new char[rows], new bool[rows], new long[rows], new double[rows]);
        var (predicted, terms, at) = (new double[rows], new double[rows], new (float D, int S, int T)[rows]);
        var (marks, r) = (0L, 0);
        var load = MachineLoad.Now();
        var from = DateTime.Now;
        foreach (var diameter in diameters)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"diameter {diameter}:"));
            if (DensityScene.Show(engine, device, Make(diameter)) < 0)
            {
                return 1;
            }

            // The plot area the piles lie on the sides of (the record of Issue #712 gives it); "rect" prints it and stops.
            var (left, top, width, height) = engine.PanelRectangle(Panel);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"plot area: left {left}, top {top}, width {width}, height {height} px"));
            if (options.RectOnly)
            {
                return 0;
            }

            foreach (var s in shown)
            {
                for (var t = 0; t < perView + Flush; t++)
                {
                    var start = Stopwatch.GetTimestamp();
                    engine.Views.SetView(Panel, Moved(views[s], t));
                    var measured = t >= Warmup && t < perView;
                    if (measured)
                    {
                        (frame[r], began[r], at[r]) = (device.FramesBegun - first, DateTime.Now, (diameter, s, t - Warmup));
                    }

                    var begun = Stopwatch.GetTimestamp();
                    engine.RenderFrame(TimeSpan.FromTicks(++marks));
                    if (measured)
                    {
                        (cpu[r], ended[r]) = (Stopwatch.GetElapsedTime(begun).TotalMilliseconds, DateTime.Now);
                        frame[r] = engine.LastFrameSkipped ? -1 : frame[r];
                        var plan = engine.Plan!;
                        (kinds[r], provisional[r]) = (engine.LastFrameSkipped ? 'S' : DensityScene.KindOf(plan.List), engine.IsProvisional);
                        if (plan.Layers.Count > 0 && plan.Layers[0] is IndexedPointPlan part)
                        {
                            var choice = part.Switch;
                            (upper[r], bin[r], predicted[r], terms[r]) = (choice.LastCount, choice.LastLargestBin, choice.LastTime, choice.Terms);
                        }

                        r++;
                    }

                    Pace(start);
                }
            }
        }

        var to = DateTime.Now;
        var (others, own) = MachineLoad.CoresSince(load);
        device.Timer.TestTimed = null;
        var lines = new List<string>(rows + 1)
        {
            "diameter,shape,tick,began,ended,kind,provisional,cpu_ms,gpu_ms,upper_count,largest_bin,predicted_ms,terms_ms",
        };
        for (var i = 0; i < r; i++)
        {
            var ms = frame[i] < 0 ? double.NaN : gpu[frame[i]];
            lines.Add(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{at[i].D},{Shapes[at[i].S].Name},{at[i].T},{began[i]:HH:mm:ss.ffff},{ended[i]:HH:mm:ss.ffff},{kinds[i]},{(provisional[i] ? 1 : 0)},{cpu[i]:F3},{ms:F3},{upper[i]},{bin[i]:F4},{predicted[i]:F4},{terms[i]:F4}"
                )
            );
        }

        File.WriteAllLines(file, lines);
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"pile {count} uniform, {(reverse ? "reverse" : "forward")}, clamp {(options.ClampX ? "x" : string.Empty)}{(options.ClampY ? "y" : string.Empty)}, {options.Shape}: ran {from:HH:mm:ss.fff} to {to:HH:mm:ss.fff}; {r} frames measured; other processes' cores {others:F2}, this process's {own:F2}"
            )
        );
        return 0;
    }

    // Counts each view's points exactly from the files: in the view, on each edge's pile, and on each corner's.
    private static void WritePiles(string xPath, string yPath, PanelView2D[] views, string file)
    {
        var xs = MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(xPath));
        var ys = MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(yPath));
        var lines = new List<string> { "shape,inside,left,right,bottom,top,corner_ll,corner_lr,corner_ul,corner_ur" };
        for (var s = 0; s < views.Length; s++)
        {
            var (x0, x1, y0, y1) = (views[s].X.LowValue, views[s].X.HighValue, views[s].Y.LowValue, views[s].Y.HighValue);
            var c = new long[9];
            for (var i = 0; i < xs.Length; i++)
            {
                var (sx, sy) = (
                    xs[i] < x0 ? 0
                    : xs[i] > x1 ? 2
                    : 1,
                    ys[i] < y0 ? 0
                    : ys[i] > y1 ? 2
                    : 1
                );
                c[(sy * 3) + sx]++;
            }

            // c[4] in the view; c[3], c[5] left and right; c[1], c[7] bottom and top; c[0], c[2], c[6], c[8] the corners.
            lines.Add(
                string.Create(CultureInfo.InvariantCulture, $"{Shapes[s].Name},{c[4]},{c[3]},{c[5]},{c[1]},{c[7]},{c[0]},{c[2]},{c[6]},{c[8]}")
            );
        }

        File.WriteAllLines(file, lines);
    }

    // What a run draws: the axes that clamp, the markers' shape, the views (positions in Shapes), the diameters, and whether it only prints the plot area.
    private readonly record struct Options(bool ClampX, bool ClampY, MarkerShape Shape, int[] Views, float[] Diameters, bool RectOnly);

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
