using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.E2E;

namespace HyperPlot.PolarPoints;

/// <summary>
/// A circle of a polar panel (design §4.4, row G11) and the view of its points: the angle's data and the radius's both over
/// [0, 100], mapped to the stretched space's angle pixels 0 to L and radius pixels 0 to R − r0.
/// </summary>
internal sealed class Circle
{
    public Circle(string name, int radius, double inner, double start, bool clockwise, bool thetaIsY, double centerX, double centerY)
    {
        Name = name;
        ThetaIsY = thetaIsY;
        var spec = Coord.Polar(thetaIsY ? PolarTheta.Y : PolarTheta.X, start, clockwise, inner);
        Inner = (int)Math.Floor(inner * radius);
        Transform = new PolarTransform(centerX, centerY, radius, Inner, spec);
        X = new Axis(0, 100, 0, Transform.AlongSize);
        Y = new Axis(0, 100, 0, Transform.AcrossSize);
        Outer = radius - Inner + PolarTransform.OuterTolerance;
        var length = Transform.Circumference;
        Constants = new PolarConstants
        {
            Center = new Vector2((float)centerX, (float)centerY),
            Inner = Inner,
            Outer = (float)Outer,
            Sigma = clockwise ? 1 : -1,
            Start = (float)start,
            Turn = (float)(2 * Math.PI / length),
            StartTurns = (float)(start / (2 * Math.PI)),
            InverseLength = (float)(1.0 / length),
            Length = (uint)length,
            ThetaIsY = thetaIsY ? 1u : 0u,
        };
        Table = new Vector2[length];
        for (var k = 0; k < length; k++)
        {
            var theta = Transform.Theta(k);
            Table[k] = new Vector2((float)Math.Sin(theta), (float)Math.Cos(theta));
        }
    }

    public string Name { get; }

    public bool ThetaIsY { get; }

    public int Inner { get; }

    public double Outer { get; }

    public PolarTransform Transform { get; }

    public Axis X { get; }

    public Axis Y { get; }

    public PolarConstants Constants { get; }

    public Vector2[] Table { get; }

    /// <summary>Gets the radius pixels that one unit of the radius's data spans.</summary>
    public double RadiusPerUnit => (Transform.Radius - Inner) / 100.0;

    /// <summary>Returns a point of the angle's data and the radius's as the x and y of the panel.</summary>
    public (double X, double Y) Values(double angle, double radius) => ThetaIsY ? (radius, angle) : (angle, radius);

    /// <summary>
    /// The CPU's map of a point: whether it is drawn (Map's test), the target point in double, Map's float point, and the
    /// radius pixel c.
    /// </summary>
    public (bool Drawn, double X, double Y, Vector2 Map, double C) Reference(double x, double y)
    {
        var (along, across) = (X.Pixel(x), Y.Pixel(y));
        var map = Transform.Map(along, across);
        var (a, c) = ThetaIsY ? (across, along) : (along, across);
        var theta = Transform.Theta(a);
        var r = Transform.RadiusOf(c);
        return (!float.IsNaN(map.X), Transform.CenterX + (r * Math.Sin(theta)), Transform.CenterY - (r * Math.Cos(theta)), map, c);
    }
}

/// <summary>The scenes of the spike (row R3e2, Issue #514).</summary>
internal static class Scenes
{
    private const int Width = 1920;
    private const int Height = 1080;

    private static readonly Variant[] _polar = [Variant.Sincos, Variant.Turns, Variant.Table, Variant.Rotate];

    // tab10's blue at the opacity of the scenes, premultiplied.
    private static Vector4 ColorOf(float alpha) => new Vector4(0.122f, 0.467f, 0.706f, 1) * alpha;

    /// <summary>Hypotheses 1 and 4: the centers of each variant against the CPU's map.</summary>
    public static int Accuracy(ReadOnlySpan<string> args)
    {
        var folder = args[0];
        var warp = args.Contains("--warp");
        _ = Directory.CreateDirectory(folder);
        using var gpu = new Gpu(warp, Width, Height);
        Console.WriteLine($"accuracy device={(warp ? "WARP" : "hardware")}");
        Circle[] circles =
        [
            new("r540", 540, 0, 0, clockwise: true, thetaIsY: false, 960, 540),
            new("r540-inner-start-ccw", 540, 0.3, 0.3, clockwise: false, thetaIsY: false, 960, 540),
            new("r4000", 4000, 0, 0, clockwise: true, thetaIsY: false, 4000, 4000),
            new("r4000-inner-start-ccw-thetay", 4000, 0.3, 0.3, clockwise: false, thetaIsY: true, 4000, 4000),
        ];
        foreach (var circle in circles)
        {
            gpu.SetTable(circle.Table);
            foreach (var (set, angle, radius) in Sets(circle))
            {
                var x = new double[angle.Length];
                var y = new double[angle.Length];
                for (var i = 0; i < angle.Length; i++)
                {
                    (x[i], y[i]) = circle.Values(angle[i], radius[i]);
                }

                var data = PointData.Place(x, y, ordered: false);
                gpu.SetPoints(data);
                var cells = new CellRecord[PointData.Grid * PointData.Grid];
                var references = new (bool Drawn, double X, double Y, Vector2 Map, double C)[x.Length];
                for (var i = 0; i < x.Length; i++)
                {
                    references[i] = circle.Reference(data.X[i], data.Y[i]);
                }

                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"circle={circle.Name} R={circle.Transform.Radius} r0={circle.Inner} L={circle.Transform.Circumference} set={set} points={x.Length} drawn_by_map={references.Count(r => r.Drawn)}"
                    )
                );
                PrintMapFloor(references);

                // The place in the stretched space alone, as the cartesian shader finds it: the floor that every variant shares.
                Axis.Records(data, circle.X, circle.Y, cells);
                gpu.SetFrame(cells, Resident(6, 1), circle.Constants);
                var along = gpu.Capture(Variant.Cartesian, x.Length);
                var alongMax = 0.0;
                for (var i = 0; i < x.Length; i++)
                {
                    alongMax = Math.Max(alongMax, Distance(along[i], circle.X.Pixel(data.X[i]), circle.Y.Pixel(data.Y[i])));
                }

                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  stretched place (a, c) of ResidentMarkerVS: max_error_px={alongMax:E3}"));

                // As the product's cells, then with each cell's base pixel on the angle's axis taken into [0, L) in double.
                foreach (var wrapped in set is "wrap" or "far" ? new[] { false, true } : [false])
                {
                    Axis.Records(data, circle.X, circle.Y, cells, wrapped ? circle.Transform.Circumference : 0, circle.ThetaIsY);
                    gpu.SetFrame(cells, Resident(6, 1), circle.Constants);
                    foreach (var variant in _polar)
                    {
                        var centers = gpu.Capture(variant, x.Length);
                        var name = $"{variant}{(wrapped ? "+wrapped_cells" : string.Empty)}";
                        Write(Path.Combine(folder, $"{circle.Name}-{set}-{name}.bin"), centers);
                        PrintErrors(name, centers, references, circle);
                    }
                }
            }
        }

        // The cartesian resident markers of the same uniform points, as the floor of the place in the cell itself.
        {
            var random = new Random(1);
            var count = 1_000_000;
            var x = new double[count];
            var y = new double[count];
            for (var i = 0; i < count; i++)
            {
                (x[i], y[i]) = (random.NextDouble() * 100, random.NextDouble() * 100);
            }

            var data = PointData.Place(x, y, ordered: false);
            gpu.SetPoints(data);
            var (ax, ay) = (new Axis(0, 100, 0, Width), new Axis(0, 100, Height, 0));
            var cells = new CellRecord[PointData.Grid * PointData.Grid];
            Axis.Records(data, ax, ay, cells);
            gpu.SetFrame(cells, Resident(6, 1), default);
            var centers = gpu.Capture(Variant.Cartesian, count);
            Write(Path.Combine(folder, "cartesian-uniform-Cartesian.bin"), centers);
            var (max, sum) = (0.0, 0.0);
            for (var i = 0; i < count; i++)
            {
                var error = Distance(centers[i], ax.Pixel(data.X[i]), ay.Pixel(data.Y[i]));
                (max, sum) = (Math.Max(max, error), sum + error);
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"cartesian 1920x1080 set=uniform points={count}: Cartesian max_error_px={max:E3} mean_error_px={sum / count:E3}"
                )
            );
        }

        return 0;
    }

    /// <summary>Hypothesis 2: the pixels of the CPU path and of each variant, each drawn twice.</summary>
    public static int Image(ReadOnlySpan<string> args)
    {
        var folder = args[0];
        var warp = args.Contains("--warp");
        var count = (int)Option(args, "--count", 100_000);
        var diameter = (float)Option(args, "--diameter", 6);
        var cluster = args.Contains("--cluster");
        _ = Directory.CreateDirectory(folder);
        using var gpu = new Gpu(warp, Width, Height);
        var data = PointData.Make(count, cluster, 1);
        gpu.SetPoints(data);
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"image device={(warp ? "WARP" : "hardware")} points={count} dist={(cluster ? "cluster" : "uniform")} diameter={diameter} alpha=0.6 viewport={Width}x{Height}"
            )
        );
        Circle[] circles =
        [
            new("r540", 540, 0, 0, clockwise: true, thetaIsY: false, 960, 540),
            new("r540-inner-start-ccw", 540, 0.3, 0.3, clockwise: false, thetaIsY: false, 960, 540),
        ];
        var cells = new CellRecord[PointData.Grid * PointData.Grid];
        var markers = new MarkerInstance[count];
        var resident = Resident(diameter, 0.6f);
        foreach (var circle in circles)
        {
            gpu.SetTable(circle.Table);
            Axis.Records(data, circle.X, circle.Y, cells);
            var drawn = 0;
            for (var i = 0; i < count; i++)
            {
                var reference = circle.Reference(data.X[i], data.Y[i]);
                if (reference.Drawn)
                {
                    markers[drawn++] = new MarkerInstance
                    {
                        Center = reference.Map,
                        Size = diameter,
                        Kind = 0,
                        Color = ColorOf(0.6f),
                    };
                }
            }

            gpu.DrawMarkers(markers.AsSpan(0, drawn));
            var cpu = gpu.Read();
            Save(folder, $"{circle.Name}-cpu", cpu);
            Console.WriteLine($"{circle.Name} cpu: markers={drawn} drawn_pixels={Drawn(cpu)} sha256={Convert.ToHexString(SHA256.HashData(cpu))}");
            foreach (var variant in _polar)
            {
                gpu.SetFrame(cells, resident, circle.Constants);
                gpu.Draw(variant, -1);
                var first = gpu.Read();

                // Another image between the two, so that the second does not read what the first left behind.
                gpu.Draw(variant == Variant.Sincos ? Variant.Table : Variant.Sincos, -1);
                _ = gpu.Read();
                gpu.Draw(variant, -1);
                var second = gpu.Read();
                Save(folder, $"{circle.Name}-{variant}", first);
                Console.WriteLine(
                    $"{circle.Name} {variant}: repeat_identical={first.AsSpan().SequenceEqual(second)} {Compare(first, cpu, "vs_cpu")} sha256={Convert.ToHexString(SHA256.HashData(first))}"
                );
            }
        }

        // The cartesian resident markers against their CPU path, as the measure of what the existing path keeps.
        {
            var (ax, ay) = (new Axis(0, 100, 0, Width), new Axis(0, 100, Height, 0));
            Axis.Records(data, ax, ay, cells);
            for (var i = 0; i < count; i++)
            {
                markers[i] = new MarkerInstance
                {
                    Center = new Vector2((float)ax.Pixel(data.X[i]), (float)ay.Pixel(data.Y[i])),
                    Size = diameter,
                    Kind = 0,
                    Color = ColorOf(0.6f),
                };
            }

            gpu.DrawMarkers(markers);
            var cpu = gpu.Read();
            Save(folder, "cartesian-cpu", cpu);
            gpu.SetFrame(cells, resident, default);
            gpu.Draw(Variant.Cartesian, -1);
            var first = gpu.Read();
            gpu.DrawMarkers(markers);
            _ = gpu.Read();
            gpu.Draw(Variant.Cartesian, -1);
            var second = gpu.Read();
            Save(folder, "cartesian-Cartesian", first);
            Console.WriteLine(
                $"cartesian Cartesian: repeat_identical={first.AsSpan().SequenceEqual(second)} {Compare(first, cpu, "vs_cpu")} sha256={Convert.ToHexString(SHA256.HashData(first))}"
            );
        }

        return 0;
    }

    /// <summary>Compares the files of the same name in two folders: centers bit for bit, or images pixel by pixel.</summary>
    public static int CompareFiles(string a, string b, bool images)
    {
        foreach (var path in Directory.GetFiles(a, images ? "*.bgra" : "*.bin").Order(StringComparer.Ordinal))
        {
            var other = Path.Combine(b, Path.GetFileName(path));
            if (!File.Exists(other))
            {
                Console.WriteLine($"{Path.GetFileName(path)}: missing in {b}");
                continue;
            }

            var (left, right) = (File.ReadAllBytes(path), File.ReadAllBytes(other));
            if (images)
            {
                Console.WriteLine($"{Path.GetFileName(path)}: {Compare(left, right, "a_vs_b")}");
                continue;
            }

            var p = MemoryMarshal.Cast<byte, Vector2>(left);
            var q = MemoryMarshal.Cast<byte, Vector2>(right);
            var (differ, nanDiffer, max) = (0, 0, 0.0);
            for (var i = 0; i < p.Length; i++)
            {
                if (float.IsNaN(p[i].X) != float.IsNaN(q[i].X))
                {
                    nanDiffer++;
                }
                else if (!float.IsNaN(p[i].X) && p[i] != q[i])
                {
                    differ++;
                    max = Math.Max(max, Vector2.Distance(p[i], q[i]));
                }
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{Path.GetFileName(path)}: points={p.Length} centers_differing={differ} drawn_differing={nanDiffer} max_difference_px={max:E3}"
                )
            );
        }

        return 0;
    }

    /// <summary>Hypothesis 3: the GPU time of the whole view's points, each method in turn.</summary>
    public static int Run(ReadOnlySpan<string> args)
    {
        var count = (int)Option(args, "--count", 1e7);
        var cluster = args.Contains("--cluster");
        var diameter = (float)Option(args, "--diameter", 2);
        var alpha = (float)Option(args, "--alpha", 0.6);
        var rounds = (int)Option(args, "--rounds", 3);
        var frames = (int)Option(args, "--frames", 1200);
        var warmup = (int)Option(args, "--warmup", 120);
        var seed = (int)Option(args, "--seed", 1);
        var methodIndex = args.IndexOf("--methods");
        var methods = methodIndex >= 0
            ? [.. args[methodIndex + 1].Split(',').Select(m => Enum.Parse<Variant>(m, ignoreCase: true))]
            : new[] { Variant.Cartesian, Variant.Sincos, Variant.Table, Variant.Rotate };
        var made = Stopwatch.GetTimestamp();
        var data = PointData.Make(count, cluster, seed);
        using var gpu = new Gpu(warp: false, Width, Height);
        gpu.SetPoints(data);
        var circle = new Circle("r540", 540, 0, 0, clockwise: true, thetaIsY: false, 960, 540);
        gpu.SetTable(circle.Table);
        var polarCells = new CellRecord[PointData.Grid * PointData.Grid];
        Axis.Records(data, circle.X, circle.Y, polarCells);
        var cartesianCells = new CellRecord[PointData.Grid * PointData.Grid];
        Axis.Records(data, new Axis(data.MinX, data.MinX + (data.ExtentX * PointData.Grid), 0, Width), new Axis(data.MinY, data.MinY + (data.ExtentY * PointData.Grid), Height, 0), cartesianCells);

        // The control: the polar points' target points as cartesian points in the same order, a point the circle does not
        // draw placed outside the target, and the cells' records the identity from a target pixel to itself.
        var controlCells = new CellRecord[PointData.Grid * PointData.Grid];
        if (methods.Contains(Variant.Control))
        {
            var (tx, ty) = (new double[count], new double[count]);
            for (var i = 0; i < count; i++)
            {
                var reference = circle.Reference(data.X[i], data.Y[i]);
                (tx[i], ty[i]) = reference.Drawn ? (reference.X, reference.Y) : (-1000, -1000);
            }

            var control = PointData.Place(tx, ty, ordered: false);
            gpu.SetPoints(control, control: true);
            var identity = new Axis(0, 1, 0, 1);
            Axis.Records(control, identity, identity, controlCells);
        }

        // The polar view is the circle's [0, 100]² of the data: the whole of the uniform points, and the blob's points out of
        // it are not drawn. The cartesian view is the points' bounds, as the whole view of row R3a.
        var resident = Resident(diameter, alpha);
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"run points={count} dist={(cluster ? "cluster" : "uniform")} diameter={diameter} alpha={alpha} viewport={Width}x{Height} R={circle.Transform.Radius} L={circle.Transform.Circumference} pages={data.Pages} frames={frames} (after {warmup}) rounds={rounds} data_s={Stopwatch.GetElapsedTime(made).TotalSeconds:F1}"
            )
        );

        // A scene records what it says it draws (.cursor/rules/bench.mdc): the points each method's vertex shader keeps.
        foreach (var method in methods)
        {
            gpu.SetFrame(method switch { Variant.Cartesian => cartesianCells, Variant.Control => controlCells, _ => polarCells }, resident, circle.Constants);
            var centers = gpu.Capture(method, count);
            var kept = centers.Count(c => !float.IsNaN(c.X) && c.X > -0.5f * diameter && c.X < Width + (0.5f * diameter) && c.Y > -0.5f * diameter && c.Y < Height + (0.5f * diameter));
            Console.WriteLine($"check {method}: points drawn in the target {kept} of {count}");
        }

        var gpuTimes = new double[warmup + frames];
        var cpuTimes = new double[warmup + frames];
        var period = TimeSpan.FromMilliseconds(1000.0 / 60);
        for (var round = 0; round < rounds; round++)
        {
            var order = round % 2 == 0 ? methods : [.. Enumerable.Reverse(methods)];
            foreach (var method in order)
            {
                Array.Fill(gpuTimes, double.NaN);
                var take = new TimedHandler((frame, _, points) => gpuTimes[frame] = points);
                var load = MachineLoad.Now();
                var from = DateTime.Now;
                TickTimer.Begin();
                try
                {
                    for (var f = 0; f < warmup + frames; f++)
                    {
                        var start = Stopwatch.GetTimestamp();
                        gpu.SetFrame(method switch { Variant.Cartesian => cartesianCells, Variant.Control => controlCells, _ => polarCells }, resident, circle.Constants);
                        gpu.Draw(method, f);
                        gpu.Poll(take, wait: false);
                        cpuTimes[f] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        var left = period - Stopwatch.GetElapsedTime(start);
                        if (left > TimeSpan.Zero)
                        {
                            TickTimer.Sleep(left);
                        }

                        TickTimer.Record(start);
                    }
                }
                finally
                {
                    TickTimer.End();
                }

                var to = DateTime.Now;
                gpu.Poll(take, wait: true);
                var (others, own) = MachineLoad.CoresSince(load);
                var measured = gpuTimes.AsSpan(warmup).ToArray().Where(t => !double.IsNaN(t)).Order().ToArray();
                var cpu = cpuTimes.AsSpan(warmup).ToArray().Order().ToArray();
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"segment round={round} method={method} from={from:HH:mm:ss.fff} to={to:HH:mm:ss.fff} gpu_points_ms p50={Percentile(measured, 0.5):F3} p95={Percentile(measured, 0.95):F3} max={(measured.Length > 0 ? measured[^1] : double.NaN):F3} timed={measured.Length} cpu_frame_ms p50={Percentile(cpu, 0.5):F3} p95={Percentile(cpu, 0.95):F3} other_cores={others:F2} own_cores={own:F2}"
                    )
                );
                _ = TickTimer.Report($" round={round} method={method}");
            }
        }

        return 0;
    }

    private static ResidentConstants Resident(float diameter, float alpha) =>
        new()
        {
            InverseSize = new Vector2(1f / Width, 1f / Height),
            Size = diameter,
            Color = ColorOf(alpha),
            ClampLow = new Vector2(float.MinValue),
            ClampHigh = new Vector2(float.MaxValue),
        };

    /// <summary>
    /// The point sets of a circle, as the angle's data and the radius's: uniform in the view; the outer edge and the middle
    /// radius at 16 steps an angle pixel; angles past a turn (−2 to 3 turns, and about 100 turns on); and radii at and
    /// around the two edges drawn (c = 0 and c = R − r0 + 0.25), within 3 pixels and within 0.001 pixels.
    /// </summary>
    private static IEnumerable<(string Name, double[] Angle, double[] Radius)> Sets(Circle circle)
    {
        var random = new Random(1);
        var length = circle.Transform.Circumference;
        yield return Make("uniform", 1_000_000, _ => (random.NextDouble() * 100, random.NextDouble() * 100));
        yield return Make("sweep", 32 * length, i => ((i >> 1) * 100.0 / (16 * length), (i & 1) == 0 ? 100 : 50));
        yield return Make("wrap", 300_000, _ => (-200 + (random.NextDouble() * 500), random.NextDouble() * 100));
        yield return Make("far", 100_000, _ => (10_000 + (random.NextDouble() * 100), random.NextDouble() * 100));
        var perPixel = 1 / circle.RadiusPerUnit;
        var outerCut = circle.Outer * perPixel;
        yield return Make(
            "edges",
            600_000,
            i =>
                (
                    random.NextDouble() * 100,
                    (i % 6) switch
                    {
                        0 => 0,
                        1 => 100,
                        2 => ((random.NextDouble() * 6) - 3) * perPixel,
                        3 => outerCut + (((random.NextDouble() * 6) - 3) * perPixel),
                        4 => ((random.NextDouble() * 2e-3) - 1e-3) * perPixel,
                        _ => outerCut + (((random.NextDouble() * 2e-3) - 1e-3) * perPixel),
                    }
                )
        );

        static (string, double[], double[]) Make(string name, int count, Func<int, (double Angle, double Radius)> point)
        {
            var (angle, radius) = (new double[count], new double[count]);
            for (var i = 0; i < count; i++)
            {
                (angle[i], radius[i]) = point(i);
            }

            return (name, angle, radius);
        }
    }

    private static void PrintMapFloor((bool Drawn, double X, double Y, Vector2 Map, double C)[] references)
    {
        var max = 0.0;
        foreach (var r in references)
        {
            if (r.Drawn)
            {
                max = Math.Max(max, Distance(r.Map, r.X, r.Y));
            }
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  Map (float) max_error_px={max:E3}"));
    }

    private static void PrintErrors(string name, Vector2[] centers, (bool Drawn, double X, double Y, Vector2 Map, double C)[] references, Circle circle)
    {
        var errors = new List<double>(centers.Length);
        var (worst, worstAt, drawnDiffer, mapDiffer) = (0.0, -1, 0, 0);
        var (innerDiffer, outerDiffer, farthest) = (0, 0, 0.0);
        var examples = new List<string>();
        for (var i = 0; i < centers.Length; i++)
        {
            var gpuDrawn = !float.IsNaN(centers[i].X);
            if (gpuDrawn != references[i].Drawn)
            {
                drawnDiffer++;
                var c = references[i].C;
                var inner = c < circle.Outer / 2;
                var edge = inner ? c : c - circle.Outer;
                _ = inner ? innerDiffer++ : outerDiffer++;
                farthest = Math.Max(farthest, Math.Abs(edge));
                if (examples.Count < 2)
                {
                    examples.Add(string.Create(CultureInfo.InvariantCulture, $"(c={c:R}, from_edge_px={edge:E2}, gpu_drawn={gpuDrawn})"));
                }

                continue;
            }

            if (!gpuDrawn)
            {
                continue;
            }

            var error = Distance(centers[i], references[i].X, references[i].Y);
            errors.Add(error);
            if (error > worst)
            {
                (worst, worstAt) = (error, i);
            }

            if (centers[i] != references[i].Map)
            {
                mapDiffer++;
            }
        }

        var sorted = errors.Order().ToArray();
        var at = worstAt >= 0 ? string.Create(CultureInfo.InvariantCulture, $" worst_c={references[worstAt].C:F3}") : string.Empty;
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"  {name}: max_error_px={worst:E3} p99_px={Percentile(sorted, 0.99):E3} mean_px={(sorted.Length > 0 ? sorted.Average() : double.NaN):E3}{at} centers_not_equal_to_map={mapDiffer} drawn_differing_from_map={drawnDiffer} (inner_edge={innerDiffer} outer_edge={outerDiffer} farthest_from_edge_px={farthest:E2}) {string.Join(' ', examples)}"
            )
        );
    }

    private static double Distance(Vector2 point, double x, double y) => Math.Sqrt(((point.X - x) * (point.X - x)) + ((point.Y - y) * (point.Y - y)));

    private static double Option(ReadOnlySpan<string> args, string name, double fallback)
    {
        var index = args.IndexOf(name);
        return index >= 0 ? double.Parse(args[index + 1], CultureInfo.InvariantCulture) : fallback;
    }

    private static double Percentile(double[] sorted, double share) =>
        sorted.Length == 0 ? double.NaN : sorted[Math.Max(0, (int)Math.Ceiling(share * sorted.Length) - 1)];

    private static void Write(string path, Vector2[] centers) => File.WriteAllBytes(path, MemoryMarshal.AsBytes(centers.AsSpan()).ToArray());

    private static void Save(string folder, string name, byte[] pixels) => File.WriteAllBytes(Path.Combine(folder, name + ".bgra"), pixels);

    private static int Drawn(byte[] pixels)
    {
        var count = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            count += pixels[i] != 255 || pixels[i + 1] != 255 || pixels[i + 2] != 255 ? 1 : 0;
        }

        return count;
    }

    // The pixels that differ, the largest difference of a channel, and how many differ by 1, by 2, and by more.
    private static string Compare(byte[] a, byte[] b, string name)
    {
        var (differ, max, one, two, more) = (0, 0, 0, 0, 0);
        for (var i = 0; i < a.Length; i += 4)
        {
            var d = Math.Max(Math.Max(Math.Abs(a[i] - b[i]), Math.Abs(a[i + 1] - b[i + 1])), Math.Max(Math.Abs(a[i + 2] - b[i + 2]), Math.Abs(a[i + 3] - b[i + 3])));
            if (d == 0)
            {
                continue;
            }

            differ++;
            max = Math.Max(max, d);
            _ = d == 1 ? one++ : d == 2 ? two++ : more++;
        }

        return $"{name}_pixels_differing={differ} max_channel_difference={max} by_1={one} by_2={two} by_more={more}";
    }
}
