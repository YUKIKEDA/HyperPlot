using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scene of the lines and markers in three dimensions of row K1b (design §9 "3D の小さい道（行 K1）", Issue #843): layers of
/// 131,072 rows of <see cref="double"/> x, y, and z, turned by the camera, each frame taken to <see cref="Vector3"/>, recorded, and drawn
/// headless on the hardware every 16.7 ms. And the order of markers whose depths differ by a few steps of a float, on the
/// hardware and on WARP against the CPU (Issue #477 Decision 19).
/// </summary>
internal static class Depth3DScene
{
    private const int Turn = 300;
    private const int Warmup = 120;

    /// <summary>Runs the scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">
    /// time, then line or point; walk, knot, or uniform; none, test, or write; the width and the height; the layers; and the
    /// frames measured (600 by default). passes takes the same, and adds the GPU time of each pass of its one line. Or order, then walk, knot, or uniform; the markers; their size; the width and the
    /// height; the frames; and hardware or warp.
    /// </param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length >= 7 && args[0] is "time" or "passes" && args[1] is "line" or "point")
        {
            return Time(
                args[1] == "line",
                args[2],
                args[3] switch
                {
                    "none" => DepthMode.None,
                    "test" => DepthMode.Test,
                    _ => DepthMode.TestWrite,
                },
                Number(args[4]),
                Number(args[5]),
                Number(args[6]),
                args.Length > 7 ? Number(args[7]) : 600,
                passes: args[0] == "passes"
            );
        }

        if (args.Length == 8 && args[0] == "order")
        {
            return Order(args[1], Number(args[2]), Number(args[3]), Number(args[4]), Number(args[5]), Number(args[6]), args[7] == "warp");
        }

        Console.Error.WriteLine("depth-3d time <line|point> <walk|knot|uniform> <none|test|write> <width> <height> <layers> [frames]");
        Console.Error.WriteLine("depth-3d passes line <walk|knot|uniform> <none|test|write> <width> <height> 1 [frames]");
        Console.Error.WriteLine("depth-3d order <walk|knot|uniform> <markers> <size> <width> <height> <frames> <hardware|warp>");
        return 2;
    }

    private static int Number(string text) => int.Parse(text, CultureInfo.InvariantCulture);

    private static int Time(bool line, string data, DepthMode mode, int width, int height, int layers, int frames, bool passes)
    {
        const int Rows = 131_072;
        var (x, y, z) = (new double[layers][], new double[layers][], new double[layers][]);
        for (var layer = 0; layer < layers; layer++)
        {
            (x[layer], y[layer], z[layer]) = Data(data, Rows, layer + 1);
        }

        var positions = new Vector3[Rows];
        var matrix = new double[16];
        Color[] colors = [new(31, 119, 180, 255), new(255, 127, 14, 255), new(44, 160, 44, 255), new(214, 39, 40, 255)];
        using var backend = D3D11Backend.Create();
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(width, height, DepthFormat.Float32));
        var list = new RenderList();
        var total = Warmup + frames + 8;
        var (convert, record, draw, gpu) = (new double[total], new double[total], new double[total], new double[total]);
        Array.Fill(gpu, double.NaN);
        var first = backend.FramesBegun;
        backend.Timer.TestTimed = time =>
        {
            if (time.Frame - first is >= 0 and var at && at < total)
            {
                gpu[at] = time.Duration.TotalMilliseconds;
            }
        };
        using var timer = passes ? new LinePassTimer(backend, mode == DepthMode.TestWrite ? 4 : 3, total) : null;
        long allocated = 0;
        var period = TimeSpan.FromMilliseconds(16.7);
        TickTimer.Begin();
        for (var f = 0; f < total; f++)
        {
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            list.Clear();
            list.SetTransform(Camera(f, width, height, matrix));
            var converting = 0.0;
            for (var layer = 0; layer < layers; layer++)
            {
                var began = Stopwatch.GetTimestamp();
                Convert(x[layer], y[layer], z[layer], positions);
                converting += Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                if (line)
                {
                    list.DrawPolyline3D(positions, new LineStyle(colors[layer & 3], 2), mode);
                }
                else
                {
                    list.DrawMarkers3D(positions, new MarkerStyle(colors[layer & 3], 4), mode);
                }
            }

            timer?.Begin(f);
            var recorded = Stopwatch.GetTimestamp();
            using (backend.BeginFrame())
            {
                target.Clear(new Color(255, 255, 255, 255));
                backend.Draw(target, list);
            }

            draw[f] = Stopwatch.GetElapsedTime(recorded).TotalMilliseconds;
            convert[f] = converting;
            record[f] = Stopwatch.GetElapsedTime(start, recorded).TotalMilliseconds - converting;
            allocated += f < Warmup ? 0 : GC.GetAllocatedBytesForCurrentThread() - bytes;
            var left = period - Stopwatch.GetElapsedTime(start);
            if (left > TimeSpan.Zero)
            {
                TickTimer.Sleep(left);
            }

            TickTimer.Record(start);
        }

        _ = TickTimer.Report();
        TickTimer.End();
        backend.Timer.TestTimed = null;
        var timed = Enumerable.Range(Warmup, frames).Where(f => !double.IsNaN(gpu[f])).ToArray();
        Print(
            $"{(line ? "line" : "point")} {data} {mode} {width}x{height} layers={layers} rows={Rows} warp={backend.IsWarp} frames={timed.Length}/{frames} allocated={allocated} bytes segments={list.Segments3D.Length}"
        );
        Show("convert", f => convert[f]);
        Show("record", f => record[f]);
        Show("draw", f => draw[f]);
        Show("cpu", f => convert[f] + record[f] + draw[f]);
        Show("gpu", f => gpu[f]);
        Show("cpu+gpu", f => convert[f] + record[f] + draw[f] + gpu[f]);
        string[] names = ["coverage", "color", "zero", "depth"];
        for (var i = 0; i < (timer?.Times.Length ?? 0); i++)
        {
            Groups(names[i], timer!.Times[i]);
        }

        return 0;

        // The frames of a pass by its time, for the two groups the prototype saw (ADR 0004).
        void Groups(string name, double[] times)
        {
            double[] read = [.. times.Skip(Warmup).Take(frames).Where(t => !double.IsNaN(t))];
            double[] edges = [0.05, 0.1, 0.2, 0.4, 0.8, 1.6, 3.2, double.PositiveInfinity];
            var counts = string.Join(' ', edges.Select((edge, i) => read.Count(t => t < edge && (i == 0 || t >= edges[i - 1]))));
            Print(
                $"  pass {name}: p50={PointsScene.Percentile(read, 0.5):F3} p95={PointsScene.Percentile(read, 0.95):F3} max={read.Max():F3} ms frames={read.Length} below 0.05 0.1 0.2 0.4 0.8 1.6 3.2 inf: {counts}"
            );
        }

        void Show(string name, Func<int, double> value)
        {
            double[] values = [.. timed.Select(value)];
            Print(
                $"  {name}: p50={PointsScene.Percentile(values, 0.5):F3} p95={PointsScene.Percentile(values, 0.95):F3} p99={PointsScene.Percentile(values, 0.99):F3} max={values.Max():F3} ms"
            );
        }
    }

    // The one scan a layer of the small path makes of its rows (design §13.2): the differences from the start point, here 0.
    private static void Convert(double[] x, double[] y, double[] z, Vector3[] positions)
    {
        y = y.Length == x.Length ? y : throw new ArgumentException("The columns have one length.", nameof(y));
        z = z.Length == x.Length ? z : throw new ArgumentException("The columns have one length.", nameof(z));
        for (var i = 0; i < x.Length; i++)
        {
            positions[i] = new Vector3((float)x[i], (float)y[i], (float)z[i]);
        }
    }

    /// <summary>
    /// Draws opaque squares, each of a color of its own, and asks at each pixel whether the nearest one shows. Square markers
    /// cover whole pixels, so a pixel shows one marker's color; a pixel that a marker at least as near covers in part
    /// is left out. The nearest is judged by the depth in <see cref="double"/>.
    /// </summary>
    private static int Order(string data, int count, int size, int width, int height, int frames, bool warp)
    {
        var (x, y, z) = Data(data, count, 1);
        count = Math.Min(x.Length, (1 << 24) - 2);
        var positions = new Vector3[count];
        var matrix = new double[16];
        var colors = new Color[count];
        for (var i = 0; i < count; i++)
        {
            positions[i] = new Vector3((float)x[i], (float)y[i], (float)z[i]);
            colors[i] = new Color((byte)(i + 1), (byte)((i + 1) >> 8), (byte)((i + 1) >> 16), 255);
        }

        using var backend = D3D11Backend.Create(warp);
        using var target = (D3D11RenderTarget)backend.CreateRenderTarget(new RenderTargetDescription(width, height, DepthFormat.Float32));
        var list = new RenderList();
        var pixels = new byte[width * height * 4];
        var depths = new float[width * height];
        var exact = new double[count];
        var centers = new Vector2[count];
        Print($"order {data} markers={count} size={size} {width}x{height} warp={backend.IsWarp}");
        for (var f = 0; f < frames; f++)
        {
            var transform = Camera(f * Turn / frames, width, height, matrix);
            list.Clear();
            list.SetTransform(transform);
            list.DrawMarkers3D(positions, colors, default, default, new MarkerStyle(default, size, MarkerShape.Square), DepthMode.TestWrite);
            using (backend.BeginFrame())
            {
                target.Clear(new Color(0, 0, 0, 255));
                backend.Draw(target, list);
                target.ReadPixels(pixels);
                target.ReadDepth(depths);
            }

            for (var i = 0; i < count; i++)
            {
                (centers[i], exact[i]) = Project(positions[i], matrix, width, height);
            }

            Compare(f);
        }

        return 0;

        void Compare(int frame)
        {
            // From the nearest to the farthest: the first marker to touch a pixel is its nearest, and the second gives the gap.
            var order = Enumerable.Range(0, count).ToArray();
            Array.Sort((double[])exact.Clone(), order);
            var nearest = new int[width * height];
            var next = new int[width * height];
            Array.Fill(nearest, -1);
            Array.Fill(next, -1);
            var part = new bool[width * height];
            foreach (var i in order)
            {
                var low = centers[i] - new Vector2(size / 2f);
                var high = centers[i] + new Vector2(size / 2f);
                var (x0, y0) = (Math.Max((int)MathF.Floor(low.X), 0), Math.Max((int)MathF.Floor(low.Y), 0));
                var (x1, y1) = (Math.Min((int)MathF.Ceiling(high.X), width), Math.Min((int)MathF.Ceiling(high.Y), height));
                for (var py = y0; py < y1; py++)
                {
                    for (var px = x0; px < x1; px++)
                    {
                        var at = (py * width) + px;

                        // 0.01 pixel of room for the float projection on the GPU.
                        var whole = px >= low.X + 0.01f && px + 1 <= high.X - 0.01f && py >= low.Y + 0.01f && py + 1 <= high.Y - 0.01f;
                        if (nearest[at] < 0)
                        {
                            (nearest[at], part[at]) = (i, !whole);
                        }
                        else if (next[at] < 0 && !part[at])
                        {
                            next[at] = i;
                        }
                    }
                }
            }

            // The gap of the two nearest in float steps, and of what shows in place of the nearest.
            var (judged, wrong, close, mixed, unexplained) = (0, 0, new int[4], 0, 0);
            var wrongAt = new int[4];
            var least = new float[count];
            var most = new float[count];
            Array.Fill(least, float.PositiveInfinity);
            Array.Fill(most, float.NegativeInfinity);
            for (var at = 0; at < nearest.Length; at++)
            {
                var expected = nearest[at];
                if (expected < 0 || part[at])
                {
                    continue;
                }

                judged++;
                if (next[at] >= 0 && Steps(exact[expected], exact[next[at]]) is >= 0 and < 4 and var gap)
                {
                    close[gap]++;
                }

                var shown = (pixels[at * 4] | (pixels[(at * 4) + 1] << 8) | (pixels[(at * 4) + 2] << 16)) - 1;
                if (shown == expected)
                {
                    least[expected] = MathF.Min(least[expected], depths[at]);
                    most[expected] = MathF.Max(most[expected], depths[at]);
                    continue;
                }

                wrong++;
                if (IsMarkerAt(shown, at) && Steps(exact[expected], exact[shown]) is >= 0 and < 4 and var step)
                {
                    wrongAt[step]++;
                }
                else if (IsBlend(at, expected))
                {
                    // A marker as near within 3 steps covers the pixel in part and was taken as the nearer one: its edge is blended over.
                    mixed++;
                }
                else
                {
                    unexplained++;
                }
            }

            // The depth the GPU stored for the markers that show, against the CPU's double rounded to float.
            var offsets = new SortedDictionary<int, int>();
            var (seen, varies) = (0, 0);
            for (var i = 0; i < count; i++)
            {
                if (float.IsFinite(least[i]))
                {
                    seen++;
                    varies += least[i] == most[i] ? 0 : 1;
                    var offset = BitConverter.SingleToInt32Bits(least[i]) - BitConverter.SingleToInt32Bits((float)exact[i]);
                    offsets[offset] = offsets.GetValueOrDefault(offset) + 1;
                }
            }

            Print(
                $"  frame {frame}: judged={judged} wrong={wrong} [shown farther by 0: {wrongAt[0]}, 1: {wrongAt[1]}, 2: {wrongAt[2]}, 3: {wrongAt[3]} float steps; mixed colors: {mixed}, unexplained: {unexplained}] pixels whose two nearest differ by 0: {close[0]}, 1: {close[1]}, 2: {close[2]}, 3: {close[3]}"
            );
            Print(
                $"    stored depth: markers={seen} varying inside one marker={varies}; steps from the CPU's: {string.Join(" ", offsets.Select(o => $"{o.Key}:{o.Value}"))}"
            );
        }

        bool IsMarkerAt(int marker, int at) =>
            marker >= 0 && marker < count && Vector2.Distance(centers[marker], new Vector2((at % width) + 0.5f, (at / width) + 0.5f)) <= size;

        // Whether the pixel is the color of one marker, or the black background, with the edges of up to four others over it, each by
        // the share of the pixel it covers, all of them within 3 steps of the nearest.
        bool IsBlend(int at, int expected)
        {
            var close = Enumerable.Range(0, count).Where(i => Steps(exact[expected], exact[i]) is >= 0 and < 4 && Share(i, at) > 0).ToArray();
            var edges = close.Where(i => Share(i, at) < 1).ToArray();
            var actual = new Vector3(pixels[at * 4], pixels[(at * 4) + 1], pixels[(at * 4) + 2]);
            return Reaches(Vector3.Zero, 1) || close.Where(i => Share(i, at) == 1).Any(under => Reaches(Bytes(under), 1));

            bool Reaches(Vector3 color, int blends) =>
                blends < 5
                && edges.Any(i =>
                {
                    var next = Vector3.Lerp(color, Bytes(i), Share(i, at));
                    return IsNear(actual, next, blends) || Reaches(next, blends + 1);
                });
        }

        float Share(int marker, int at)
        {
            var pixel = new Vector2(at % width, at / width);
            var half = new Vector2(size / 2f);
            var overlap = Vector2.Min(pixel + Vector2.One, centers[marker] + half) - Vector2.Max(pixel, centers[marker] - half);
            return Math.Clamp(overlap.X, 0, 1) * Math.Clamp(overlap.Y, 0, 1);
        }

        static Vector3 Bytes(int marker) => new((byte)(marker + 1), (byte)((marker + 1) >> 8), (byte)((marker + 1) >> 16));

        // Each blend rounds a channel to a byte.
        static bool IsNear(Vector3 a, Vector3 b, int blends) =>
            Vector3.Abs(a - b) is var off && MathF.Max(off.X, MathF.Max(off.Y, off.Z)) <= 0.51f * blends;

        static int Steps(double near, double far) => BitConverter.SingleToInt32Bits((float)far) - BitConverter.SingleToInt32Bits((float)near);
    }

    private static (Vector2 Center, double Depth) Project(Vector3 p, double[] m, int width, int height)
    {
        double Row(int r) => (m[r * 4] * p.X) + (m[(r * 4) + 1] * p.Y) + (m[(r * 4) + 2] * p.Z) + m[(r * 4) + 3];
        var w = Row(3);
        return (new Vector2((float)(((Row(0) / w) + 1) / 2 * width), (float)((1 - (Row(1) / w)) / 2 * height)), Row(2) / w);
    }

    // The camera of the prototype (tag k1-depth-measurement): 30° above the horizon, a turn in 300 frames, a field of view of
    // 45°, at the distance where the box's sphere fits it; the faces touch the sphere (design §13.2).
    private static Transform3D Camera(int frame, int width, int height, Span<double> matrix)
    {
        var (sinA, cosA) = Math.SinCos(2 * Math.PI * (frame % Turn) / Turn);
        var (sinE, cosE) = Math.SinCos(Math.PI / 6);
        var (sin, cos) = Math.SinCos(Math.PI / 8);
        var radius = Math.Sqrt(3);
        var distance = radius / sin;
        var (near, far) = (distance - radius, distance + radius);
        var scale = cos / sin;
        var depth = far / (far - near);
        ReadOnlySpan<double> toward = [cosE * cosA, cosE * sinA, sinE];
        ReadOnlySpan<double> rows =
        [
            -sinA * scale * height / width,
            cosA * scale * height / width,
            0,
            0,
            -sinE * cosA * scale,
            -sinE * sinA * scale,
            cosE * scale,
            0,
            -toward[0] * depth,
            -toward[1] * depth,
            -toward[2] * depth,
            (distance - near) * depth,
            -toward[0],
            -toward[1],
            -toward[2],
            distance,
        ];
        rows.CopyTo(matrix);
        return new Transform3D(matrix, [0, 0, 0], [0, 0, 0], 0, 0, width, height);
    }

    // The shapes of the prototype: a random walk of normal steps of 0.003, a Lissajous knot, and uniform points in [−1, 1]³.
    private static (double[] X, double[] Y, double[] Z) Data(string name, int count, int seed)
    {
        var random = new Random(seed);
        double[][] axes = [new double[count], new double[count], new double[count]];
        for (var axis = 0; axis < 3; axis++)
        {
            var at = random.NextDouble() - 0.5;
            var phase = random.NextDouble() * 2 * Math.PI;
            for (var i = 0; i < count; i++)
            {
                if (name == "walk")
                {
                    at += 0.003 * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
                    at =
                        at > 1 ? 2 - at
                        : at < -1 ? -2 - at
                        : at;
                }

                axes[axis][i] = name switch
                {
                    "walk" => at,
                    "knot" => 0.9 * Math.Sin(((37 + (2 * axis)) * 2 * Math.PI * i / count) + phase),
                    "uniform" => (random.NextDouble() * 2) - 1,
                    _ => throw new ArgumentException($"Unknown data {name}.", nameof(name)),
                };
            }
        }

        return (axes[0], axes[1], axes[2]);
    }

    private static void Print(FormattableString text) => Console.WriteLine(text.ToString(CultureInfo.InvariantCulture));
}
