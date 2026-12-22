using System.Runtime.CompilerServices;

namespace HyperPlot.Tests;

/// <summary>The values of a three-dimensional camera and its projection (design §13.2, §10 row K1).</summary>
public sealed class Camera3DTests
{
    /// <summary>
    /// A camera refuses an angle outside its range.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An azimuth of NaN, ∞, and −∞; an elevation of NaN, ±∞, and one step of a double past ±π/2.
    ///
    /// Steps:
    /// - Make a camera of each.
    ///
    /// Expected:
    /// - Each throws <see cref="ArgumentOutOfRangeException"/> that names the argument.
    /// </remarks>
    [Theory]
    [InlineData(double.NaN, 0, "azimuth")]
    [InlineData(double.PositiveInfinity, 0, "azimuth")]
    [InlineData(double.NegativeInfinity, 0, "azimuth")]
    [InlineData(0, double.NaN, "elevation")]
    [InlineData(0, double.PositiveInfinity, "elevation")]
    [InlineData(0, double.NegativeInfinity, "elevation")]
    [InlineData(0, 1.5707963267948968, "elevation")]
    [InlineData(0, -1.5707963267948968, "elevation")]
    public void Constructor_AngleOutsideItsRange_Throws(double azimuth, double elevation, string name)
    {
        var thrown = Assert.Throws<ArgumentOutOfRangeException>(() => new Camera3D(azimuth, elevation, Projection3D.Orthographic));
        Assert.Equal(name, thrown.ParamName);
    }

    /// <summary>
    /// A camera keeps its angles as they are given, the ends of the elevation and whole turns of the azimuth included.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The elevations −π/2 and π/2, and the azimuth 100.
    ///
    /// Steps:
    /// - Make the cameras and read their values.
    ///
    /// Expected:
    /// - The values are the ones given, bit for bit.
    /// </remarks>
    [Theory]
    [InlineData(-Math.PI / 2)]
    [InlineData(Math.PI / 2)]
    public void Constructor_EndsOfTheRange_KeepsTheValues(double elevation)
    {
        var camera = new Camera3D(100, elevation, Projection3D.Perspective(1));
        Assert.Equal(100, camera.Azimuth);
        Assert.Equal(elevation, camera.Elevation);
        Assert.Equal(1, camera.Projection.FieldOfView);
    }

    /// <summary>
    /// A perspective projection refuses a field of view outside (0, π).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The fields of view 0, −1, π, 4, NaN, and ∞.
    ///
    /// Steps:
    /// - Make a perspective projection of each.
    ///
    /// Expected:
    /// - Each throws <see cref="ArgumentOutOfRangeException"/>.
    /// </remarks>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(Math.PI)]
    [InlineData(4)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Perspective_FieldOfViewOutsideItsRange_Throws(double fieldOfView) =>
        Assert.Throws<ArgumentOutOfRangeException>(nameof(fieldOfView), () => Projection3D.Perspective(fieldOfView));

    /// <summary>
    /// The default values are valid orthographic ones, and the default camera is the isometric perspective of the design.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - None.
    ///
    /// Steps:
    /// - Read default(Projection3D), default(Camera3D), a perspective projection, and <see cref="Camera3D.Default"/>.
    ///
    /// Expected:
    /// - The default projection equals Orthographic, with a field of view of 0; the default camera has it and angles of 0.
    /// - Camera3D.Default has the azimuth −45°, the elevation 35.2644°, and a field of view of 45°.
    /// </remarks>
    [Fact]
    public void Defaults_AreOrthographicAndIsometric()
    {
        Assert.Equal(Projection3D.Orthographic, default);
        Assert.True(default(Projection3D).IsOrthographic);
        Assert.Equal(0, default(Projection3D).FieldOfView);
        Assert.Equal(new Camera3D(0, 0, Projection3D.Orthographic), default);
        Assert.False(Projection3D.Perspective(1e-300).IsOrthographic);

        Assert.Equal(-45, Camera3D.Default.Azimuth * 180 / Math.PI, 10);
        Assert.Equal(35.264389682754654, Camera3D.Default.Elevation * 180 / Math.PI, 10);
        Assert.Equal(45, Camera3D.Default.Projection.FieldOfView * 180 / Math.PI, 10);
        Assert.True(Unsafe.SizeOf<Camera3D>() == 24, "the camera holds more than its three values");
    }
}
