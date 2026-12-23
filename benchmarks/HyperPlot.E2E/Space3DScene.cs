using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scene of a spec in three dimensions of rows K1c and K1d (design §9 "3D の小さい道（行 K1）", Issues #857 and #875): layers
/// of 131,072 rows with axes, whose camera a left drag turns through the engine's input, one move and one frame every 16.7 ms.
/// </summary>
internal static class Space3DScene
{
    private const int Rows = 131_072;
    private const int Turn = 300;
    private const int Warmup = 120;

    /// <summary>Runs the scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">
    /// line or point; walk (random walks inside the box) or face (a walk whose x goes in and out of a face of the box at each
    /// row) or half (independent uniform rows, half of them in the box, so that nearly every segment crosses the panel and a
    /// face); the width and the height; the layers; the frames measured (600 by default); and, for a line, solid, dash, or a
    /// number of series, which Group tells apart by runs of rows of one length (solid by default).
    /// </param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 5 || args[0] is not ("line" or "point") || args[1] is not ("walk" or "face" or "half"))
        {
            Console.Error.WriteLine("space-3d <line|point> <walk|face|half> <width> <height> <layers> [frames] [solid|dash|<series>]");
            return 2;
        }

        var (line, data) = (args[0] == "line", args[1]);
        var (width, height, layers, frames) = (Number(args[2]), Number(args[3]), Number(args[4]), args.Length > 5 ? Number(args[5]) : 600);
        var stroke = args.Length > 6 ? args[6] : "solid";
        var series = stroke is "solid" or "dash" ? 1 : Number(stroke);
        var columns = new List<Column<double>>();
        var tables = DataTable.Create().Add("series", Column.Categorical([.. Enumerable.Range(0, Rows).Select(i => $"s{(long)i * series / Rows}")]));
        for (var layer = 0; layer < layers; layer++)
        {
            var random = new Random(layer + 1);
            for (var axis = 0; axis < 3; axis++)
            {
                var column = Column.Wrap(
                    data == "half" ? Uniform(random)
                    : data == "face" && axis == 0 ? Across(random)
                    : Walk(random)
                );
                columns.Add(column);
                tables = tables.Add($"{"xyz"[axis]}{layer}", column);
            }
        }

        var table = tables.Build();
        var builder = Plot.Create(table);
        var domain = Scale.Linear().WithDomain(-1, 1);
        for (var layer = 0; layer < layers; layer++)
        {
            var (x, y, z) = (table.Col<double>($"x{layer}"), table.Col<double>($"y{layer}"), table.Col<double>($"z{layer}"));
            _ = line ? builder.Line(x, y, z, l => Stroke(l.Width(2))) : builder.Point(x, y, z, p => p.Size(4));
        }

        void Stroke(LineBuilder l)
        {
            _ = stroke == "dash" ? l.Dash(new LineDash(8, 4)) : l;
            _ = series > 1 ? l.Group(table.Cat("series")) : l;
        }

        var spec = builder
            .ScaleX(domain.WithTitle("x"))
            .ScaleY(domain.WithTitle("y"))
            .ScaleZ(domain.WithTitle("z"))
            .Coord(Coord.Cartesian3D(new Camera3D(0, Math.PI / 6, Projection3D.Perspective(Math.PI / 4))))
            .Build();

        using var backend = D3D11Backend.Create();
        using var engine = new PlotEngine(backend, width, height) { WaitsForIndexes = true };
        var total = Warmup + frames + 8;
        var (cpu, gpu) = (new double[total], new double[total]);
        Array.Fill(gpu, double.NaN);
        engine.SetPlot(spec);
        engine.RenderFrame();
        var guides = engine.Plan!.Guides;
        var middle = new Vector2(guides.Left + (guides.Width / 2f), guides.Top + (guides.Height / 2f));
        var step = 2f * guides.Width / Turn;
        double azimuth = 0;
        engine.ViewChanged += (in ViewChange change) => azimuth = change.TryGet3D(out _, out _, out _, out var camera) ? camera.Azimuth : azimuth;

        // One drag before the frames: its release makes the first entry of the history, which takes the room of all of them
        // once (design §6.2), about 10 KB.
        Send(PointerEventKind.Down, 0, PointerButtons.Left);
        Send(PointerEventKind.Move, Turn, PointerButtons.Left);
        Send(PointerEventKind.Up, Turn, PointerButtons.None);
        engine.RenderFrame();
        var first = backend.FramesBegun;
        backend.Timer.TestTimed = time =>
        {
            if (time.Frame - first is >= 0 and var at && at < total)
            {
                gpu[at] = time.Duration.TotalMilliseconds;
            }
        };
        long allocated = 0;
        var period = TimeSpan.FromMilliseconds(16.7);
        TickTimer.Begin();
        var mark = MachineLoad.Now();
        for (var f = 0; f < total; f++)
        {
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();

            // A drag a whole turn, of two panel widths (design §13.8); its release and the next press are in one frame.
            var at = f % Turn;
            if (at == 0)
            {
                Send(PointerEventKind.Up, Turn, PointerButtons.None);
                Send(PointerEventKind.Down, 0, PointerButtons.Left);
            }

            Send(PointerEventKind.Move, at, PointerButtons.Left);
            engine.RenderFrame();
            cpu[f] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocated += f < Warmup ? 0 : GC.GetAllocatedBytesForCurrentThread() - bytes;
            var left = period - Stopwatch.GetElapsedTime(start);
            if (left > TimeSpan.Zero)
            {
                TickTimer.Sleep(left);
            }

            TickTimer.Record(start);
        }

        var (others, own) = MachineLoad.CoresSince(mark);
        _ = TickTimer.Report();
        TickTimer.End();
        backend.Timer.TestTimed = null;
        var timed = Enumerable.Range(Warmup, frames).Where(f => !double.IsNaN(gpu[f])).ToArray();
        var list = engine.Plan!.List;
        Print(
            $"drag {args[0]} {args[1]} {stroke} {width}x{height} layers={layers} rows={Rows} warp={backend.IsWarp} frames={timed.Length}/{frames} allocated={allocated} bytes segments={list.Segments3D.Length} markers={list.Markers3D.Length} turned={azimuth / Math.Tau:F2} other_cores={others:F2} own_cores={own:F2}"
        );
        Show("cpu", f => cpu[f]);
        Show("gpu", f => gpu[f]);
        Show("cpu+gpu", f => cpu[f] + gpu[f]);
        columns.ForEach(c => c.Dispose());
        return 0;

        void Send(PointerEventKind kind, int at, PointerButtons buttons) =>
            _ = engine.OnPointer(
                new PointerEvent(
                    kind,
                    middle + new Vector2(at * step, 0),
                    kind == PointerEventKind.Move ? PointerButtons.None : PointerButtons.Left,
                    buttons,
                    ModifierKeys.None,
                    PointerKind.Mouse,
                    TimeProvider.System.GetTimestamp()
                )
            );

        void Show(string name, Func<int, double> value)
        {
            double[] values = [.. timed.Select(value)];
            Print(
                $"  {name}: p50={PointsScene.Percentile(values, 0.5):F3} p95={PointsScene.Percentile(values, 0.95):F3} p99={PointsScene.Percentile(values, 0.99):F3} max={values.Max():F3} ms"
            );
        }
    }

    // A random walk that turns back at −1 and 1, as the scene of row K1b draws.
    private static double[] Walk(Random random)
    {
        var values = new double[Rows];
        var at = random.NextDouble() - 0.5;
        for (var i = 0; i < Rows; i++)
        {
            at += 0.003 * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            at =
                at > 1 ? 2 - at
                : at < -1 ? -2 - at
                : at;
            values[i] = at;
        }

        return values;
    }

    // In and out of the face at 1, by up to 0.003: every segment is cut there.
    private static double[] Across(Random random)
    {
        var values = new double[Rows];
        for (var i = 0; i < Rows; i++)
        {
            values[i] = 1 + ((i % 2 == 0 ? 0.003 : -0.003) * (1 - random.NextDouble()));
        }

        return values;
    }

    // Uniform over a cube of twice the box's volume.
    private static double[] Uniform(Random random)
    {
        var side = Math.Cbrt(2);
        return [.. Enumerable.Range(0, Rows).Select(_ => ((random.NextDouble() * 2) - 1) * side)];
    }

    private static int Number(string text) => int.Parse(text, CultureInfo.InvariantCulture);

    private static void Print(FormattableString text) => Console.WriteLine(text.ToString(CultureInfo.InvariantCulture));
}
