using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>
/// The camera's matrix, the box's ratio, and a panel's transform (design §13.2, §10 row K1), against a product of
/// matrices in <see cref="decimal"/> (<see cref="CameraReference"/>).
/// </summary>
public sealed class BoxTransform3DTests
{
    private static readonly double[] Azimuths = [-Math.PI / 2, -Math.PI / 4, 0, 0.3, 2.5, Math.PI, 40];

    private static readonly double[] Elevations = [-Math.PI / 2, -1.2, 0, 0.6, (Math.PI / 2) - 1e-6, Math.PI / 2];

    // 0 stands for the orthographic projection.
    private static readonly double[] FieldsOfView = [0, 1e-12, 1e-6, 0.01, Math.PI / 4, 2, 0.99 * Math.PI];

    /// <summary>
    /// A corner of the box lands on the pixel and the depth that the design's camera gives it, from every direction, with
    /// every field of view.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 7 azimuths and 6 elevations, ±π/2 included, with the orthographic projection and 6 fields of view from 1e-12 to
    ///   0.99π; panels of 3,840 × 2,160 and 700 × 1,300 pixels.
    ///
    /// Steps:
    /// - Project the cube's 8 corners through the transform of the ranges [−1, 1], and through its float form, as the GPU
    ///   does.
    /// - Project them with the reference: turn, tilt, look, move to √3 / sin(θ/2), and the frustum of near and far at
    ///   d ∓ √3 whose field of view spans the shorter side.
    ///
    /// Expected:
    /// - Up to a field of view of 2, the pixels differ by at most 1e-9 and the depths by at most 1e-12 in double, and by at
    ///   most 0.01 and 1e-6 in the float form.
    /// - At 0.99π, where the near plane is 1.2e-4 of the distance from the camera, a corner near it takes the rounding of
    ///   its distance some 10,000 times larger: 1e-6 and 1e-9 in double, and 1 and 0.01 in the float form.
    /// - Every corner's depth is in [0, 1].
    /// </remarks>
    [Theory]
    [InlineData(3840, 2160)]
    [InlineData(700, 1300)]
    public void Create_BoxCorners_LandWhereTheReferencePutsThem(int width, int height)
    {
        var single = new float[16];
        foreach (var camera in Cameras())
        {
            var axis = new BoxTransform3D.Axis(new ScaleRange(0, -1, 1), Descending: false);
            var transform = BoxTransform3D.Create(camera, BoxExtent3D.Cube, axis, axis, axis, 0, 0, width, height);
            transform.CopyMatrixTo(single);
            var (most, mostDepth, mostSingle, mostSingleDepth) =
                camera.Projection.FieldOfView > 2 ? (1e-6, 1e-9, 1, 0.01) : (1e-9, 1e-12, 0.01, 1e-6);
            foreach (var corner in Corners())
            {
                var expected = CameraReference.Project(camera, width, height, [(decimal)corner.X, (decimal)corner.Y, (decimal)corner.Z]);
                var position = new Double3(corner.X + 1, corner.Y + 1, corner.Z + 1);
                var actual = transform.Project(position);
                var where = $"{camera}, corner {corner}";
                AssertNear(expected.X, actual.X, most, where);
                AssertNear(expected.Y, actual.Y, most, where);
                AssertNear(expected.Depth, actual.Z, mostDepth, where);
                Assert.True(actual.Z is > -1e-10 and < 1 + 1e-10, $"{where}: the depth {actual.Z} is outside [0, 1]");

                var pixel = ProjectSingle(single, new Vector3((float)position.X, (float)position.Y, (float)position.Z), width, height);
                AssertNear(expected.X, pixel.X, mostSingle, where);
                AssertNear(expected.Y, pixel.Y, mostSingle, where);
                AssertNear(expected.Depth, pixel.Z, mostSingleDepth, where);
            }
        }
    }

    /// <summary>
    /// The near and the far plane touch the box's bounding sphere, and the sphere just fits the shorter side of the panel.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The cameras of the test above, a wide, a tall, and a square panel.
    ///
    /// Steps:
    /// - Project the sphere's points nearest to and farthest from the camera.
    /// - Project a ring of 3,600 points of the sphere where a line from the camera touches it (its great circle for the
    ///   orthographic projection), and take the most and the least pixel on each axis.
    ///
    /// Expected:
    /// - The nearest point's depth is 0 and the farthest's 1, within 1e-10, also at 0.99π.
    /// - The ring spans the whole shorter side and the same length on the longer one, about the panel's center, within 0.01
    ///   pixels.
    /// </remarks>
    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(500, 1200)]
    [InlineData(800, 800)]
    public void Create_BoundingSphere_TouchesThePlanesAndTheShorterSide(int width, int height)
    {
        var axis = new BoxTransform3D.Axis(new ScaleRange(0, -1, 1), Descending: false);
        foreach (var camera in Cameras())
        {
            var transform = BoxTransform3D.Create(camera, BoxExtent3D.Cube, axis, axis, axis, 0, 0, width, height);
            var (right, up, toward) = CameraBasis3D.Of(camera);
            Double3 At(double alongRight, double alongUp, double alongToward) =>
                new(
                    1 + (alongRight * right.X) + (alongUp * up.X) + (alongToward * toward.X),
                    1 + (alongRight * right.Y) + (alongUp * up.Y) + (alongToward * toward.Y),
                    1 + (alongRight * right.Z) + (alongUp * up.Z) + (alongToward * toward.Z)
                );

            Assert.Equal(0, transform.Project(At(0, 0, Math.Sqrt(3))).Z, 1e-10);
            Assert.Equal(1, transform.Project(At(0, 0, -Math.Sqrt(3))).Z, 1e-10);

            var (sin, cos) = Math.SinCos(camera.Projection.FieldOfView / 2);
            var (lowX, highX, lowY, highY) = (double.MaxValue, double.MinValue, double.MaxValue, double.MinValue);
            for (var i = 0; i < 3600; i++)
            {
                var (y, x) = Math.SinCos(i * Math.Tau / 3600);
                var pixel = transform.Project(At(Math.Sqrt(3) * cos * x, Math.Sqrt(3) * cos * y, Math.Sqrt(3) * sin));
                (lowX, highX) = (Math.Min(lowX, pixel.X), Math.Max(highX, pixel.X));
                (lowY, highY) = (Math.Min(lowY, pixel.Y), Math.Max(highY, pixel.Y));
            }

            var half = Math.Min(width, height) / 2.0;
            Assert.Equal((width / 2.0) - half, lowX, 0.01);
            Assert.Equal((width / 2.0) + half, highX, 0.01);
            Assert.Equal((height / 2.0) - half, lowY, 0.01);
            Assert.Equal((height / 2.0) + half, highY, 0.01);
        }
    }

    /// <summary>
    /// The screen's directions are orthonormal from every camera, and continuous where the camera stands above or below.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The azimuths of the test above and the elevations ±π/2 and ±(π/2 − 1e-6).
    ///
    /// Steps:
    /// - Read the basis of each camera.
    ///
    /// Expected:
    /// - Each vector has the length 1, each pair is perpendicular, and right × up is the direction to the camera.
    /// - The basis at ±(π/2 − 1e-6) is within 1e-5 of the one at ±π/2.
    /// - From above at the azimuth −π/2, x points right and y up; from the front, x right and z up; from the side, y right
    ///   and z up.
    /// </remarks>
    [Fact]
    public void Basis_AtThePoles_IsOrthonormalAndContinuous()
    {
        foreach (var azimuth in Azimuths)
        {
            foreach (var sign in (int[])[-1, 1])
            {
                var pole = CameraBasis3D.Of(new Camera3D(azimuth, sign * Math.PI / 2, default));
                var near = CameraBasis3D.Of(new Camera3D(azimuth, sign * ((Math.PI / 2) - 1e-6), default));
                foreach (var (right, up, toward) in (CameraBasis3D[])[pole, near])
                {
                    Assert.Equal(1, Dot(right, right), 1e-14);
                    Assert.Equal(1, Dot(up, up), 1e-14);
                    AssertVector(toward, Cross(right, up), 1e-14);
                    Assert.Equal(0, Dot(right, up), 1e-14);
                }

                AssertVector(pole.Right, near.Right, 1e-5);
                AssertVector(pole.Up, near.Up, 1e-5);
                AssertVector(pole.Toward, near.Toward, 1e-5);
            }
        }

        var top = CameraBasis3D.Of(new Camera3D(-Math.PI / 2, Math.PI / 2, default));
        AssertVector(new Double3(1, 0, 0), top.Right, 1e-15);
        AssertVector(new Double3(0, 1, 0), top.Up, 1e-15);
        var front = CameraBasis3D.Of(new Camera3D(-Math.PI / 2, 0, default));
        AssertVector(new Double3(1, 0, 0), front.Right, 1e-15);
        AssertVector(new Double3(0, 0, 1), front.Up, 1e-15);
        var side = CameraBasis3D.Of(new Camera3D(0, 0, default));
        AssertVector(new Double3(0, 1, 0), side.Right, 1e-15);
        AssertVector(new Double3(0, 0, 1), side.Up, 1e-15);
    }

    /// <summary>
    /// A box of any ratio has its corners on the sphere of radius √3 and keeps the ratio.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The ratios 1:1:1, 4:4:3, 1:2:3, 1e-3:1:1, and 1e200:2e200:1e200, whose squares are past a double.
    ///
    /// Steps:
    /// - Make each box.
    ///
    /// Expected:
    /// - Its half diagonal is √3 and its sides have the ratio; equal shares give the cube exactly.
    /// - A share of 0, −1, NaN, or ∞ on any side throws <see cref="ArgumentOutOfRangeException"/>.
    /// </remarks>
    [Fact]
    public void FromRatio_KeepsTheRatioAndTheSphere()
    {
        foreach (var (x, y, z) in ((double, double, double)[])[(1, 1, 1), (4, 4, 3), (1, 2, 3), (1e-3, 1, 1), (1e200, 2e200, 1e200)])
        {
            var half = BoxExtent3D.FromRatio(x, y, z).Half;
            Assert.Equal(Math.Sqrt(3), Math.Sqrt(Dot(half, half)), 1e-14);
            Assert.Equal(x / y, half.X / half.Y, 1e-14);
            Assert.Equal(z / y, half.Z / half.Y, 1e-14);
        }

        Assert.Equal(new Double3(1, 1, 1), BoxExtent3D.FromRatio(0.7, 0.7, 0.7).Half);
        foreach (var share in (double[])[0, -1, double.NaN, double.PositiveInfinity])
        {
            Assert.Throws<ArgumentOutOfRangeException>("x", () => BoxExtent3D.FromRatio(share, 1, 1));
            Assert.Throws<ArgumentOutOfRangeException>("y", () => BoxExtent3D.FromRatio(1, share, 1));
            Assert.Throws<ArgumentOutOfRangeException>("z", () => BoxExtent3D.FromRatio(1, 1, share));
        }
    }

    /// <summary>
    /// A panel's transform puts each axis's range on its side of the box, the low end at the low side or at the high one on a
    /// descending axis.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The ranges [1000.25, 1002.25] from the origin 1000, [5, 45] from 0, and [−3, −2] from −3; the y axis descending; a
    ///   box of 4:4:3; a panel at (30, 40) of 640 × 480 pixels.
    ///
    /// Steps:
    /// - Project the points at the shares 0, 0.25, and 1 of the ranges, in every combination.
    /// - Project with the reference the points of the box the shares stand for.
    ///
    /// Expected:
    /// - The pixels agree within 1e-9.
    /// - The start point is each range's origin and low end, and the panel is the one given.
    /// </remarks>
    [Fact]
    public void Create_RangesAndADescendingAxis_FillTheBox()
    {
        var x = new BoxTransform3D.Axis(new ScaleRange(1000, 0.25, 2.25), Descending: false);
        var y = new BoxTransform3D.Axis(new ScaleRange(0, 5, 45), Descending: true);
        var z = new BoxTransform3D.Axis(new ScaleRange(-3, 0, 1), Descending: false);
        var box = BoxExtent3D.FromRatio(4, 4, 3);
        var camera = Camera3D.Default;
        var transform = BoxTransform3D.Create(camera, box, x, y, z, 30, 40, 640, 480);
        double[] shares = [0, 0.25, 1];
        foreach (var a in shares)
        {
            foreach (var b in shares)
            {
                foreach (var c in shares)
                {
                    var pixel = transform.Project(new Double3(a * 2, b * 40, c));

                    // 4:4:3 on the sphere of radius √3: the shares over √41 times √3.
                    var unit = (decimal)Math.Sqrt(3.0 / 41);
                    decimal[] point = [(((decimal)a * 2) - 1) * 4 * unit, (1 - ((decimal)b * 2)) * 4 * unit, (((decimal)c * 2) - 1) * 3 * unit];
                    var expected = CameraReference.Project(camera, 640, 480, point);
                    AssertNear(expected.X + 30, pixel.X, 1e-9, $"{a}, {b}, {c}");
                    AssertNear(expected.Y + 40, pixel.Y, 1e-9, $"{a}, {b}, {c}");
                }
            }
        }

        Assert.Equal((1000L, 0L, -3L), (transform.OriginX, transform.OriginY, transform.OriginZ));
        Assert.Equal((0.25, 5.0, 0.0), (transform.OffsetX, transform.OffsetY, transform.OffsetZ));
        Assert.Equal((30, 40, 640, 480), (transform.Left, transform.Top, transform.Width, transform.Height));
    }

    /// <summary>
    /// A range the box cannot be divided by is refused on every axis.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The range [0, 1] on two axes. On the third, in turn: a width of 0, a width of 5e-324, whose reciprocal overflows,
    ///   finite ends whose width overflows, an infinite end, and NaN ends; ascending and descending.
    ///
    /// Steps:
    /// - Make the transform with the range on x, on y, and on z.
    ///
    /// Expected:
    /// - Each throws <see cref="ArgumentException"/>.
    /// </remarks>
    /// <param name="lower">The range's lower difference.</param>
    /// <param name="upper">The range's upper difference.</param>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(0, double.Epsilon)]
    [InlineData(-1e308, 1e308)]
    [InlineData(0, double.PositiveInfinity)]
    [InlineData(double.NaN, double.NaN)]
    public void Create_RangeWithoutAUsableWidth_Throws(double lower, double upper)
    {
        var good = new BoxTransform3D.Axis(new ScaleRange(0, 0, 1), Descending: false);
        foreach (var descending in (bool[])[false, true])
        {
            var bad = new BoxTransform3D.Axis(new ScaleRange(0, lower, upper), descending);
            Assert.Throws<ArgumentException>(() => BoxTransform3D.Create(Camera3D.Default, BoxExtent3D.Cube, bad, good, good, 0, 0, 1, 1));
            Assert.Throws<ArgumentException>(() => BoxTransform3D.Create(Camera3D.Default, BoxExtent3D.Cube, good, bad, good, 0, 0, 1, 1));
            Assert.Throws<ArgumentException>(() => BoxTransform3D.Create(Camera3D.Default, BoxExtent3D.Cube, good, good, bad, 0, 0, 1, 1));
        }
    }

    /// <summary>
    /// A deep zoom keeps the float positions and the float matrix within a hundredth of a pixel (design §13.2 "精度").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Values in [0, 1], and a view of the width 1e-6 whose low end is 0.5000003, on each axis; a panel of 1,920 × 1,920.
    ///
    /// Steps:
    /// - Take 1,001 values across the view, measure each from the low end in double, round it to float, and project it with
    ///   the float matrix in float arithmetic, as the vertex shader does.
    /// - Project the same positions in double.
    ///
    /// Expected:
    /// - The pixels agree within 0.01.
    /// </remarks>
    [Fact]
    public void Create_DeepZoom_KeepsFloatPixels()
    {
        const double Low = 0.5000003;
        var axis = new BoxTransform3D.Axis(ScaleRange.FromDouble(Low, Low + 1e-6), Descending: false);
        var transform = BoxTransform3D.Create(Camera3D.Default, BoxExtent3D.Cube, axis, axis, axis, 0, 0, 1920, 1920);
        var single = new float[16];
        transform.CopyMatrixTo(single);
        for (var i = 0; i <= 1000; i++)
        {
            var x = Low + (i * 1e-9) - transform.OffsetX;
            var y = Low + (((i * 7) % 1001) * 1e-9) - transform.OffsetY;
            var z = Low + (((i * 13) % 1001) * 1e-9) - transform.OffsetZ;
            var expected = transform.Project(new Double3(x, y, z));
            var pixel = ProjectSingle(single, new Vector3((float)x, (float)y, (float)z), 1920, 1920);
            Assert.True(expected.X is > 0 and < 1920 && expected.Y is > 0 and < 1920, "the point is not in the panel");
            Assert.Equal(expected.X, pixel.X, 0.01);
            Assert.Equal(expected.Y, pixel.Y, 0.01);
        }
    }

    /// <summary>
    /// An empty panel and a position behind the camera do not fail.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Panels of 0 × 100, 100 × 0, and 0 × 0 pixels; a perspective camera on the x axis.
    ///
    /// Steps:
    /// - Make the transforms, and project a position far behind the camera.
    ///
    /// Expected:
    /// - The transforms are made. The position behind the camera gives NaN.
    /// </remarks>
    [Fact]
    public void Create_EmptyPanelOrBehindTheCamera_GivesNoPixel()
    {
        var axis = new BoxTransform3D.Axis(new ScaleRange(0, 0, 1), Descending: false);
        var camera = new Camera3D(0, 0, Projection3D.Perspective(1));
        foreach (var (width, height) in ((int, int)[])[(0, 100), (100, 0), (0, 0)])
        {
            var empty = BoxTransform3D.Create(camera, BoxExtent3D.Cube, axis, axis, axis, 0, 0, width, height);
            Assert.Equal((width, height), (empty.Width, empty.Height));
        }

        var behind = BoxTransform3D.Create(camera, BoxExtent3D.Cube, axis, axis, axis, 0, 0, 100, 100).Project(new Double3(100, 0, 0));
        Assert.True(double.IsNaN(behind.X) && double.IsNaN(behind.Y) && double.IsNaN(behind.Z), "a position behind the camera has a pixel");
    }

    internal static IEnumerable<Double3> Corners()
    {
        for (var i = 0; i < 8; i++)
        {
            yield return new Double3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1);
        }
    }

    private static IEnumerable<Camera3D> Cameras() =>
        from azimuth in Azimuths
        from elevation in Elevations
        from fieldOfView in FieldsOfView
        select new Camera3D(azimuth, elevation, fieldOfView == 0 ? Projection3D.Orthographic : Projection3D.Perspective(fieldOfView));

    private static Vector3 ProjectSingle(float[] m, Vector3 p, int width, int height)
    {
        float Row(int row) => (m[row * 4] * p.X) + (m[(row * 4) + 1] * p.Y) + (m[(row * 4) + 2] * p.Z) + m[(row * 4) + 3];
        var w = Row(3);
        return new Vector3(((Row(0) / w) + 1) / 2 * width, (1 - (Row(1) / w)) / 2 * height, Row(2) / w);
    }

    private static void AssertNear(decimal expected, double actual, double tolerance, string where) =>
        Assert.True(Math.Abs((double)(expected - (decimal)actual)) <= tolerance, $"{where}: expected {expected}, got {actual}");

    private static void AssertVector(Double3 expected, Double3 actual, double tolerance)
    {
        Assert.Equal(expected.X, actual.X, tolerance);
        Assert.Equal(expected.Y, actual.Y, tolerance);
        Assert.Equal(expected.Z, actual.Z, tolerance);
    }

    private static double Dot(Double3 a, Double3 b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);

    private static Double3 Cross(Double3 a, Double3 b) => new((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X));
}
