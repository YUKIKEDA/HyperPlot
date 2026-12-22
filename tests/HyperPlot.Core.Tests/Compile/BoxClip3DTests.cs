using System.Numerics;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The clipping of points and lines to the axis box (design §13.2 "箱の外の切り取り", §10 row K1), against exact fractions of
/// <see cref="BigInteger"/> and against samples along the line.
/// </summary>
public sealed class BoxClip3DTests
{
    // Three ranges of different origins, low ends, and widths: the kernel takes differences from the origin.
    private static readonly BoxClip3D Clip = new(new ScaleRange(100, -1, 1), new ScaleRange(0, 2, 6), new ScaleRange(-5, 0, 3));

    private static readonly double[] Lower = [-1, 2, 0];

    private static readonly double[] Upper = [1, 6, 3];

    /// <summary>
    /// A point is kept when its center is in the box, the faces included, and a row that is not finite is not.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The low end, the middle, the high end, the values one step of a double past each end, NaN, and ±∞ on each axis:
    ///   512 combinations, in an order that mixes them, then runs of 5 inside and 6 outside.
    ///
    /// Steps:
    /// - Clip the points, whole and in the first 1 to 40 rows alone.
    ///
    /// Expected:
    /// - The rows written are those whose three values are in the ranges, in order, compared one by one.
    /// - Each point is the row's difference from the low ends, rounded to float.
    /// </remarks>
    [Fact]
    public void Points_KeepsTheCentersInTheBox()
    {
        double[] Values(int axis) =>
            [
                Lower[axis],
                (Lower[axis] + Upper[axis]) / 2,
                Upper[axis],
                Math.BitDecrement(Lower[axis]),
                Math.BitIncrement(Upper[axis]),
                double.NaN,
                double.PositiveInfinity,
                double.NegativeInfinity,
            ];
        var (vx, vy, vz) = (Values(0), Values(1), Values(2));
        var x = new double[512 + 220];
        var (y, z) = (new double[x.Length], new double[x.Length]);
        for (var i = 0; i < x.Length; i++)
        {
            // 201 is prime to 512, so every combination comes once.
            var pick = (i * 201) % 512;
            (x[i], y[i], z[i]) = i < 512 ? (vx[pick & 7], vy[(pick >> 3) & 7], vz[pick >> 6]) : (i % 11 < 5 ? 0.25 : 7, 3, 1);
        }

        foreach (var length in Enumerable.Range(0, 41).Append(x.Length))
        {
            var points = new Vector3[length];
            var rows = new int[length];
            var count = Clip.Points(x.AsSpan(0, length), y.AsSpan(0, length), z.AsSpan(0, length), points, rows);
            var expected = Enumerable
                .Range(0, length)
                .Where(i => x[i] >= -1 && x[i] <= 1 && y[i] >= 2 && y[i] <= 6 && z[i] >= 0 && z[i] <= 3)
                .ToArray();
            Assert.Equal(expected, rows[..count]);
            Assert.Equal(expected.Select(i => new Vector3((float)(x[i] + 1), (float)(y[i] - 2), (float)z[i])), points[..count]);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => Clip.Points(x, y.AsSpan(1), z, new Vector3[x.Length], new int[x.Length]));
    }

    /// <summary>
    /// A line's parts in the box are the exact ones, on lines that cross faces, edges, and corners.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 4,000 seeded lines of 0 to 60 rows whose coordinates are multiples of 1/2 up to 2 past the box, so that rows on
    ///   faces, segments along faces and through edges and corners, and equal rows are common. Rows stay near the row before
    ///   in half of the lines, so that runs of 4 rows and more lie inside and outside. One row in 20 has a NaN or an ∞.
    ///
    /// Steps:
    /// - Clip each line.
    /// - Cut each segment with fractions: the parameters at which it is in each axis's range, and what they share. Join the
    ///   segments' pieces that meet at a row, and add the rows in the box that no piece reaches.
    ///
    /// Expected:
    /// - The vertices are the same in number and order, within 1e-6, with the same row or −1 for a cut, and NaN between two
    ///   parts, not before the first or after the last.
    /// - A cut has one coordinate that is its face's exactly.
    /// </remarks>
    [Fact]
    public void Polyline_RandomLines_MatchExactCuts()
    {
        var random = new Random(839);
        var (parts, cuts, touching) = (0, 0, 0);
        for (var line = 0; line < 4000; line++)
        {
            var rows = MakeLine(random, random.Next(61), nearby: line % 2 == 0);
            var expected = ExactParts(rows, ref touching);
            var (points, sources) = Run(rows);
            Assert.True(expected.Count == points.Length, $"line {line}: {points.Length} vertices, expected {expected.Count}");
            for (var i = 0; i < points.Length; i++)
            {
                Assert.True(expected[i].Row == sources[i], $"line {line}, vertex {i}: row {sources[i]}, expected {expected[i].Row}");
                if (expected[i].Point is not { } exact)
                {
                    Assert.True(float.IsNaN(points[i].X), $"line {line}, vertex {i}: {points[i]} is not a break");
                    parts++;
                    continue;
                }

                var onFace = sources[i] >= 0;
                cuts += onFace ? 0 : 1;
                for (var axis = 0; axis < 3; axis++)
                {
                    var value = (double)(exact[axis] - Fraction.Of(Lower[axis]));
                    Assert.True(
                        Math.Abs(value - points[i][axis]) < 1e-6,
                        $"line {line}, vertex {i}, axis {axis}: {points[i][axis]}, expected {value}"
                    );
                    onFace |= points[i][axis] == 0 || points[i][axis] == (float)(Upper[axis] - Lower[axis]);
                }

                Assert.True(onFace, $"line {line}, vertex {i}: the cut {points[i]} is not exactly on a face");
            }
        }

        Assert.True(parts > 1000 && cuts > 1000 && touching > 100, $"{parts} breaks, {cuts} cuts, and {touching} touching segments are too few");
    }

    /// <summary>
    /// What is drawn of a line covers its parts in the box and nothing else, seen by samples along it.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300 seeded lines of 40 rows with coordinates that are not on a grid, up to twice the box's size past it.
    ///
    /// Steps:
    /// - Clip each line. Walk each original segment in 200 samples, and count the samples in the box.
    /// - Add up the lengths of the original's samples in the box and of the drawn segments.
    ///
    /// Expected:
    /// - Every vertex is in the box.
    /// - The two lengths agree within a sample's step at each end of each segment.
    /// - Each sample inside by 1e-3 of the box is within 1e-5 of a drawn segment.
    /// </remarks>
    [Fact]
    public void Polyline_Samples_CoverTheSameLine()
    {
        var random = new Random(34);
        for (var line = 0; line < 300; line++)
        {
            var rows = new double[40][];
            for (var i = 0; i < rows.Length; i++)
            {
                rows[i] = [.. Enumerable.Range(0, 3).Select(a => Lower[a] + (((random.NextDouble() * 5) - 2) * (Upper[a] - Lower[a])))];
            }

            var (points, _) = Run(rows);
            var drawn = new List<(Vector3 From, Vector3 To)>();
            for (var i = 0; i < points.Length; i++)
            {
                if (float.IsNaN(points[i].X))
                {
                    continue;
                }

                Assert.True(points[i] is { X: >= 0 and <= 2, Y: >= 0 and <= 4, Z: >= 0 and <= 3 }, $"{points[i]} is outside the box");
                if (i > 0 && !float.IsNaN(points[i - 1].X))
                {
                    drawn.Add((points[i - 1], points[i]));
                }
            }

            var (sampled, slack) = (0.0, 0.0);
            for (var i = 1; i < rows.Length; i++)
            {
                var (from, to) = (rows[i - 1], rows[i]);
                var step = Math.Sqrt(from.Zip(to, (a, b) => (a - b) * (a - b)).Sum()) / 200;
                slack += 2 * step;
                for (var k = 0; k < 200; k++)
                {
                    double[] sample = [.. Enumerable.Range(0, 3).Select(a => from[a] + ((to[a] - from[a]) * ((k + 0.5) / 200)) - Lower[a])];
                    var margin = Enumerable.Range(0, 3).Min(a => Math.Min(sample[a], Upper[a] - Lower[a] - sample[a]));
                    sampled += margin >= 0 ? step : 0;
                    if (margin > 1e-3)
                    {
                        var p = new Vector3((float)sample[0], (float)sample[1], (float)sample[2]);
                        Assert.True(drawn.Any(s => Distance(p, s.From, s.To) < 1e-5), $"line {line}: the sample {p} of segment {i} is not drawn");
                    }
                }
            }

            Assert.Equal(sampled, drawn.Sum(s => (double)Vector3.Distance(s.From, s.To)), slack);
        }
    }

    /// <summary>
    /// A line that leaves the box and comes back is cut into parts, written out by hand.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The cases below, in the box [−1, 1] × [2, 6] × [0, 3]; y is 4 and z is 1 where not named.
    ///
    /// Steps:
    /// - Clip each line and read its x, "|" for a break, and "*" after a cut.
    ///
    /// Expected:
    /// - Inside, out through the high face, back through it, and out again: two parts.
    /// - A segment through the whole box between two rows outside: two cuts, in the line's direction.
    /// - A row on a face ends the part itself, with no cut beside it, whether the line comes from inside or outside.
    /// - A row that is not finite between two rows inside breaks the line; between two outside it hides the segment.
    /// - A row alone in the box is a part of one vertex.
    /// </remarks>
    [Theory]
    [InlineData("0 3 0 -3", "0 1* | 1* 0 -1*")]
    [InlineData("-3 3 -3", "-1* 1* | 1* -1*")]
    [InlineData("0 1 3 1 0", "0 1 | 1 0")]
    [InlineData("3 1 3", "1")]
    [InlineData("0 NaN 0.5 Infinity -0.5 0", "0 | 0.5 | -0.5 0")]
    [InlineData("-3 NaN 3", "")]
    [InlineData("-3 -Infinity 3 0", "1* 0")]
    [InlineData("5 5 5 5 5 5 5 5 0 0 0 0 0 0 0 0 5 5 5 5 5 5 5 5 -5", "1* 0 0 0 0 0 0 0 0 1* | 1* -1*")]
    [InlineData("5 5 5 5 5 5 5 -Infinity 0 0", "0 0")]
    [InlineData("0", "0")]
    [InlineData("", "")]
    public void Polyline_LeavesAndComesBack_IsCutIntoParts(string xs, string expected)
    {
        var rows = xs.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => new double[] { double.Parse(x, System.Globalization.CultureInfo.InvariantCulture), 4, 1 })
            .ToArray();
        var (points, sources) = Run(rows);
        var written = points.Select(
            (p, i) => float.IsNaN(p.X) ? "|" : FormattableString.Invariant($"{p.X - 1}{(sources[i] < 0 ? "*" : string.Empty)}")
        );
        Assert.Equal(expected, string.Join(' ', written));
    }

    /// <summary>
    /// A row very far away does not move the cut.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A segment from (0, 4, 1) in the box to (1e300, 4e300, 1), and the same backward; one from (−1e12, 4, 1) to
    ///   (1e12, 4, 1); one from (−1.5e308, 4, 1) to (1.5e308, 4, 1), whose x differ by more than
    ///   <see cref="double.MaxValue"/>.
    ///
    /// Steps:
    /// - Clip them.
    ///
    /// Expected:
    /// - The first leaves through the high y face at y = 6, where x is 0.5, within 1e-6 (4 + 4e300 · t = 6).
    /// - The third crosses the box from x = −1 to 1. The last gives nothing: a double does not tell its two cuts apart.
    /// </remarks>
    [Fact]
    public void Polyline_FarRows_KeepsTheCut()
    {
        double[] inside = [0, 4, 1];
        double[] far = [1e300, 4e300, 1];
        foreach (var (rows, cut) in ((double[][], int)[])[([inside, far], 1), ([far, inside], 0)])
        {
            var (points, sources) = Run(rows);
            Assert.Equal(2, points.Length);
            Assert.Equal(BoxClip3D.NoRow, sources[cut]);
            Assert.Equal(1.5, points[cut].X, 1e-6);
            Assert.Equal(4, points[cut].Y);
            Assert.Equal(1, points[cut].Z);
        }

        double[][] past =
        [
            [-1.5e308, 4, 1],
            [1.5e308, 4, 1],
        ];
        Assert.Empty(Run(past).Points);
        double[][] through =
        [
            [-1e12, 4, 1],
            [1e12, 4, 1],
        ];
        var (across, _) = Run(through);
        Assert.Equal((Vector3[])[new Vector3(0, 2, 1), new Vector3(2, 2, 1)], across);
    }

    /// <summary>
    /// The room of three vertices a row is enough for the line that needs the most.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,000 rows that go from one side of the box to the other, so that every segment has a break and two cuts.
    ///
    /// Steps:
    /// - Clip them into buffers of 3,000 vertices, then into buffers one shorter.
    ///
    /// Expected:
    /// - 999 parts: 1,998 cuts and 998 breaks.
    /// - The shorter points or rows throw <see cref="ArgumentOutOfRangeException"/>.
    /// </remarks>
    [Fact]
    public void Polyline_EverySegmentCrosses_FitsThreeVerticesARow()
    {
        var x = Enumerable.Range(0, 1000).Select(i => i % 2 == 0 ? -3.0 : 3).ToArray();
        var y = Enumerable.Repeat(4.0, 1000).ToArray();
        var z = Enumerable.Repeat(1.0, 1000).ToArray();
        Assert.Equal((999 * 2) + 998, Clip.Polyline(x, y, z, new Vector3[3000], new int[3000]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Clip.Polyline(x, y, z, new Vector3[2999], new int[3000]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Clip.Polyline(x, y, z, new Vector3[3000], new int[2999]));
    }

    /// <summary>
    /// The camera, the faces and edges, and the clipping of a frame allocate nothing.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,072 rows, about half in the box; two cameras.
    ///
    /// Steps:
    /// - Interpolate the cameras, make the transform and its float form, choose the edges, project a corner, and clip the rows
    ///   as points and as a line, after a warm-up and a collection.
    ///
    /// Expected:
    /// - 0 bytes on the calling thread.
    /// </remarks>
    [Fact]
    public void Frame_AllocatesNothing()
    {
        var random = new Random(1);
        double[] Column(int axis) =>
            [.. Enumerable.Range(0, 131_072).Select(_ => Lower[axis] + (((random.NextDouble() * 1.26) - 0.13) * (Upper[axis] - Lower[axis])))];
        var (x, y, z) = (Column(0), Column(1), Column(2));
        var (points, rows, single) = (new Vector3[3 * x.Length], new int[3 * x.Length], new float[16]);
        var axis = new BoxTransform3D.Axis(new ScaleRange(0, -1, 1), Descending: false);
        var sum = 0.0;
        PerformanceAssert.DoesNotAllocate(
            () =>
            {
                var target = CameraMotion3D.Preset(PresetView3D.Top, Camera3D.Default);
                var camera = CameraMotion3D.Interpolate(Camera3D.Default, target, 0.3);
                var transform = BoxTransform3D.Create(camera, BoxExtent3D.FromRatio(4, 4, 3), axis, axis, axis, 0, 0, 1920, 1080);
                transform.CopyMatrixTo(single);
                var edge = AxisBox3D.Of(camera).Edge(2);
                sum += transform.Project(edge.Start).X + single[0];
                sum += Clip.Points(x, y, z, points, rows);
                sum += Clip.Polyline(x, y, z, points, rows);
            },
            warmUps: 2
        );
        Assert.True(sum > 0, "nothing was computed");
    }

    private static (Vector3[] Points, int[] Rows) Run(double[][] line)
    {
        var (points, rows) = (new Vector3[line.Length * BoxClip3D.VerticesPerRow], new int[line.Length * BoxClip3D.VerticesPerRow]);
        var count = Clip.Polyline([.. line.Select(p => p[0])], [.. line.Select(p => p[1])], [.. line.Select(p => p[2])], points, rows);
        return (points[..count], rows[..count]);
    }

    private static double[][] MakeLine(Random random, int length, bool nearby)
    {
        var line = new double[length][];
        double[] at = [0, 4, 1];
        for (var i = 0; i < length; i++)
        {
            for (var axis = 0; axis < 3; axis++)
            {
                var (low, high) = (Lower[axis] - 2, Upper[axis] + 2);
                at[axis] = nearby
                    ? Math.Clamp(at[axis] + ((random.Next(3) - 1) * 0.5), low, high)
                    : low + (random.Next((int)((high - low) * 2) + 1) * 0.5);
            }

            line[i] = [.. at];
            if (random.Next(20) == 0)
            {
                line[i][random.Next(3)] = random.Next(3) switch
                {
                    0 => double.NaN,
                    1 => double.PositiveInfinity,
                    _ => double.NegativeInfinity,
                };
            }
        }

        return line;
    }

    /// <summary>
    /// Returns the vertices a clipped line has: a point and its row, −1 for a cut, or no point for a break. A segment's piece
    /// is what the three axes' ranges leave of its parameters [0, 1].
    /// </summary>
    private static List<(Fraction[]? Point, int Row)> ExactParts(double[][] line, ref int touching)
    {
        // Each part with its place: its first row, or the half between two rows where a segment comes in.
        var parts = new List<(double Place, List<(Fraction[]? Point, int Row)> Vertices)>();
        var reached = new HashSet<int>();
        for (var i = 1; i < line.Length; i++)
        {
            if (!line[i - 1].All(double.IsFinite) || !line[i].All(double.IsFinite))
            {
                continue;
            }

            Fraction[] from = [.. line[i - 1].Select(Fraction.Of)];
            Fraction[] to = [.. line[i].Select(Fraction.Of)];
            var (enter, leave, misses) = (Fraction.Of(0), Fraction.Of(1), false);
            for (var axis = 0; axis < 3; axis++)
            {
                var (low, high, way) = (Fraction.Of(Lower[axis]), Fraction.Of(Upper[axis]), to[axis] - from[axis]);
                if (way.Sign == 0)
                {
                    misses |= from[axis] < low || from[axis] > high;
                    continue;
                }

                var (a, b) = ((low - from[axis]) / way, (high - from[axis]) / way);
                (a, b) = a < b ? (a, b) : (b, a);
                enter = a > enter ? a : enter;
                leave = b < leave ? b : leave;
            }

            touching += !misses && enter.CompareTo(leave) == 0 ? 1 : 0;
            if (misses || !(enter < leave))
            {
                continue;
            }

            var startsAtRow = enter.Sign == 0;
            var endsAtRow = leave.CompareTo(Fraction.Of(1)) == 0;
            if (!startsAtRow || !reached.Contains(i - 1))
            {
                parts.Add((startsAtRow ? i - 1 : i - 0.5, [(At(from, to, enter), startsAtRow ? i - 1 : -1)]));
            }

            parts[^1].Vertices.Add((At(from, to, leave), endsAtRow ? i : -1));
            if (startsAtRow)
            {
                reached.Add(i - 1);
            }

            if (endsAtRow)
            {
                reached.Add(i);
            }
        }

        for (var i = 0; i < line.Length; i++)
        {
            if (
                !reached.Contains(i)
                && line[i].All(double.IsFinite)
                && Enumerable.Range(0, 3).All(a => line[i][a] >= Lower[a] && line[i][a] <= Upper[a])
            )
            {
                parts.Add((i, [([.. line[i].Select(Fraction.Of)], i)]));
            }
        }

        var result = new List<(Fraction[]? Point, int Row)>();
        foreach (var (_, vertices) in parts.OrderBy(part => part.Place))
        {
            if (result.Count > 0)
            {
                result.Add((null, -1));
            }

            result.AddRange(vertices);
        }

        return result;
    }

    private static Fraction[] At(Fraction[] from, Fraction[] to, Fraction share) => [.. from.Zip(to, (a, b) => a + ((b - a) * share))];

    private static float Distance(Vector3 p, Vector3 from, Vector3 to)
    {
        var way = to - from;
        var share = way.LengthSquared() == 0 ? 0 : Math.Clamp(Vector3.Dot(p - from, way) / way.LengthSquared(), 0, 1);
        return Vector3.Distance(p, from + (way * share));
    }
}
