namespace HyperPlot.Tests;

/// <summary>The preset views and the cameras between two (design §13.8, §10 row K1).</summary>
public sealed class CameraMotion3DTests
{
    /// <summary>
    /// The azimuth turns the short way, and the ends are the cameras given.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Pairs of azimuths: 0.1 to 6.2, −3 to 3, three turns past 0.5 to 0.4, half a turn both ways, and two large ones that
    ///   are 1e6 turns apart.
    ///
    /// Steps:
    /// - Read the camera at the shares 0, 0.5, and 1, and past the ends.
    ///
    /// Expected:
    /// - The middle is half the short turn from the start: worked out by hand for each pair; half a turn goes +π.
    /// - At 0 and below it is the start, and at 1 and above the end, bit for bit, whole turns included.
    /// </remarks>
    [Theory]
    [InlineData(0.1, 6.2, (6.1 - Math.Tau) / 2)]
    [InlineData(-3, 3, (6 - Math.Tau) / 2)]
    [InlineData(0.5 + (3 * Math.Tau), 0.4, -0.05)]
    [InlineData(0, Math.PI, Math.PI / 2)]
    [InlineData(Math.PI, 0, Math.PI / 2)]
    [InlineData(1, 1 + (1e6 * Math.Tau) + 0.5, 0.25)]
    public void Interpolate_Azimuth_TurnsTheShortWay(double from, double to, double halfTurn)
    {
        var (start, end) = (new Camera3D(from, -0.5, Projection3D.Perspective(1)), new Camera3D(to, 0.9, Projection3D.Perspective(2)));
        var middle = CameraMotion3D.Interpolate(start, end, 0.5);
        Assert.Equal(from + halfTurn, middle.Azimuth, 1e-8);
        Assert.Equal(0.2, middle.Elevation, 1e-15);
        Assert.Equal(1.5, middle.Projection.FieldOfView, 1e-15);
        foreach (var share in (double[])[0, -1])
        {
            Assert.Equal(start, CameraMotion3D.Interpolate(start, end, share));
        }

        foreach (var share in (double[])[1, 1.5])
        {
            Assert.Equal(end, CameraMotion3D.Interpolate(start, end, share));
        }
    }

    /// <summary>
    /// Between a perspective and an orthographic camera the box's corners move without a step, in both directions.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A camera at (−0.7, 0.4) with a field of view of 2 and one at (0.5, 1.1) that is orthographic; a panel of
    ///   3,840 × 2,160 pixels; 1,000 even steps, then the shares 1 − 1e-6, 1 − 1e-9, 1 − 1e-12, and the one next to 1.
    ///
    /// Steps:
    /// - Project the box's corners with each camera on the way, there and back.
    ///
    /// Expected:
    /// - Each camera before the end is in perspective, and the end one is orthographic (the start one, on the way back).
    /// - No corner moves by more than 8 pixels in an even step (the largest is measured at about 3).
    /// - At a rest r of the way, the corners are within 5,000 · r pixels of the orthographic end's: a corner moves by at most
    ///   1,247 pixels a radian of the turns (√3 / √3 of half the height, on two axes) and about 270 a radian of the field
    ///   of view near 0, over 1.2, 0.7, and 2 radians. The change of the projection itself moves nothing.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Interpolate_BetweenProjections_MovesTheCornersWithoutAStep(bool toOrthographic)
    {
        var perspective = new Camera3D(-0.7, 0.4, Projection3D.Perspective(2));
        var orthographic = new Camera3D(0.5, 1.1, Projection3D.Orthographic);
        var (from, to) = toOrthographic ? (perspective, orthographic) : (orthographic, perspective);
        var corners = BoxTransform3DTests.Corners().ToArray();
        var last = Pixels(from);
        for (var i = 1; i <= 1000; i++)
        {
            var camera = CameraMotion3D.Interpolate(from, to, i / 1000.0);
            Assert.Equal(toOrthographic && i == 1000, camera.Projection.IsOrthographic);
            var pixels = Pixels(camera);
            Assert.True(Farthest(last, pixels) < 8, $"step {i} moves a corner by {Farthest(last, pixels)} pixels");
            last = pixels;
        }

        var end = Pixels(orthographic);
        foreach (var (rest, most) in ((double, double)[])[(1e-6, 0.005), (1e-9, 5e-6), (1e-12, 1e-8), (Math.BitIncrement(1.0) - 1, 1e-8)])
        {
            var camera = CameraMotion3D.Interpolate(from, to, toOrthographic ? 1 - rest : rest);
            Assert.False(camera.Projection.IsOrthographic, "the projection changed before the end");
            Assert.True(Farthest(end, Pixels(camera)) < most, $"{rest} before the end a corner is {Farthest(end, Pixels(camera))} pixels off");
        }

        Double3[] Pixels(Camera3D camera)
        {
            var axis = new BoxTransform3D.Axis(new ScaleRange(0, -1, 1), Descending: false);
            var transform = BoxTransform3D.Create(camera, BoxExtent3D.Cube, axis, axis, axis, 0, 0, 3840, 2160);
            return [.. corners.Select(c => transform.Project(new Double3(c.X + 1, c.Y + 1, c.Z + 1)))];
        }

        static double Farthest(Double3[] a, Double3[] b) => a.Zip(b, (p, q) => Math.Max(Math.Abs(p.X - q.X), Math.Abs(p.Y - q.Y))).Max();
    }

    /// <summary>
    /// A camera between two is valid at the ends of the angles' ranges.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two cameras at the elevation π/2, one at −π/2, the smallest field of view a double has, and azimuths of
    ///   ±<see cref="double.MaxValue"/>.
    ///
    /// Steps:
    /// - Interpolate between them at 1,000 shares.
    ///
    /// Expected:
    /// - No share throws; between two elevations of π/2 it stays π/2.
    /// - The smallest field of view goes to the orthographic projection where its share rounds to 0.
    /// </remarks>
    [Fact]
    public void Interpolate_EndsOfTheRanges_StaysValid()
    {
        var top = new Camera3D(double.MaxValue, Math.PI / 2, Projection3D.Perspective(double.Epsilon));
        var other = new Camera3D(-double.MaxValue, Math.PI / 2, Projection3D.Orthographic);
        var bottom = new Camera3D(-1, -Math.PI / 2, Projection3D.Perspective(Math.BitDecrement(Math.PI)));
        for (var i = 1; i < 1000; i++)
        {
            Assert.Equal(Math.PI / 2, CameraMotion3D.Interpolate(top, other, i / 1000.0).Elevation);
            Assert.InRange(CameraMotion3D.Interpolate(top, bottom, i / 1000.0).Elevation, -Math.PI / 2, Math.PI / 2);
            Assert.InRange(CameraMotion3D.Interpolate(bottom, top, i / 1000.0).Elevation, -Math.PI / 2, Math.PI / 2);
        }

        Assert.True(CameraMotion3D.Interpolate(top, other, 0.75).Projection.IsOrthographic, "a field of view that rounds to 0 is not orthographic");
    }

    /// <summary>
    /// A preset view keeps the projection, and its azimuth is the one nearest to the current azimuth.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The current azimuths 0, 4π + 0.1, −20, and π/2, half a turn from the front view.
    ///
    /// Steps:
    /// - Ask for each view, and go half the way to it.
    ///
    /// Expected:
    /// - The elevations are 90°, 0°, 0°, and 35.2644°, and the azimuths −90°, −90°, 0°, and −45°, plus whole turns.
    /// - No whole turn more or less is nearer, and the way there goes straight between the two azimuths.
    /// - From 4π + 0.1, the top view is at −π/2 + 4π.
    /// </remarks>
    [Fact]
    public void Preset_KeepsTheProjectionAndTurnsTheLeast()
    {
        (PresetView3D View, double Azimuth, double Elevation)[] views =
        [
            (PresetView3D.Top, -90, 90),
            (PresetView3D.Front, -90, 0),
            (PresetView3D.Side, 0, 0),
            (PresetView3D.Isometric, -45, 35.264389682754654),
        ];
        foreach (var azimuth in (double[])[0, (4 * Math.PI) + 0.1, -20, Math.PI / 2])
        {
            var current = new Camera3D(azimuth, 0.3, Projection3D.Perspective(1.25));
            foreach (var view in views)
            {
                var camera = CameraMotion3D.Preset(view.View, current);
                Assert.Equal(current.Projection, camera.Projection);
                Assert.Equal(view.Elevation, camera.Elevation * 180 / Math.PI, 1e-12);
                var turns = ((camera.Azimuth * 180 / Math.PI) - view.Azimuth) / 360;
                Assert.Equal(Math.Round(turns), turns, 1e-12);
                Assert.True(Math.Abs(camera.Azimuth - azimuth) <= Math.PI + 1e-12, $"{view.View} from {azimuth} is {camera.Azimuth}");
                Assert.Equal((camera.Azimuth + azimuth) / 2, CameraMotion3D.Interpolate(current, camera, 0.5).Azimuth, 1e-12);
            }
        }

        Assert.Equal(
            (4 * Math.PI) - (Math.PI / 2),
            CameraMotion3D.Preset(PresetView3D.Top, new Camera3D((4 * Math.PI) + 0.1, 0, default)).Azimuth,
            1e-14
        );
        Assert.Equal(-Math.PI / 2, CameraMotion3D.Preset(PresetView3D.Front, default).Azimuth);
    }
}
