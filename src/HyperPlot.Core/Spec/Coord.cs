namespace HyperPlot;

/// <summary>
/// The base of a coordinate system: how the scales' two positions are placed on the panel (design §4.1, §4.4):
/// <see cref="CartesianCoordSpec"/>, <see cref="PolarCoordSpec"/>, or <see cref="Cartesian3DCoordSpec"/>.
/// </summary>
public abstract record CoordSpec : SpecNode
{
    /// <summary>Initializes a new instance of the <see cref="CoordSpec"/> class with a new <see cref="SpecNode.Id"/>.</summary>
    private protected CoordSpec() { }
}

/// <summary>The cartesian coordinate system (design §4.4): x along one side of the panel, y along the other.</summary>
public sealed record CartesianCoordSpec : CoordSpec
{
    /// <summary>
    /// Gets a value indicating whether x and y swap sides: when true, the x data runs on the left axis, bottom to top, and
    /// the y data on the bottom axis, left to right. The scales stay with their data, reverse and clamp included.
    /// </summary>
    public bool Flip { get; init; }
}

/// <summary>
/// The polar coordinate system (design §4.4, row G11): one data axis runs around a circle in the panel's center, and the
/// other from the circle's inner radius out to its outer one. A full turn is drawn. The scales stay with their data, reverse
/// and clamp included. A point layer of more than 131,072 rows is drawn from a spatial index, as raw points, up to
/// 10,000,000 rows (requirement G-7, design §5.5.2 "索引の道の polar（行 R3e2）"); a layer of more rows throws
/// <see cref="InvalidOperationException"/> when the plot is compiled.
/// </summary>
public sealed record PolarCoordSpec : CoordSpec
{
    /// <summary>Gets the data axis that runs around the circle: <see cref="PolarTheta.X"/> by default.</summary>
    public PolarTheta Theta { get; init; }

    /// <summary>
    /// Gets where the angle starts, in radians from 12 o'clock, in the direction of <see cref="Clockwise"/>: finite, 0 by
    /// default.
    /// </summary>
    public double Start { get; init; }

    /// <summary>Gets a value indicating whether the angle runs clockwise; true by default.</summary>
    public bool Clockwise { get; init; } = true;

    /// <summary>
    /// Gets the radius of the hole in the middle, as a share of the outer radius: at least 0 and below 1, 0 by default.
    /// </summary>
    public double InnerRadius { get; init; }

    /// <summary>Throws unless the members are in range (design §4.8): a spec made with <c>with</c> is checked when it is drawn.</summary>
    /// <exception cref="ArgumentException">A member is out of its range.</exception>
    internal void Validate()
    {
        if ((uint)Theta > (uint)PolarTheta.Y)
        {
            throw new ArgumentException($"The polar coordinate system's Theta is {Theta}, not a named PolarTheta value.");
        }

        if (!double.IsFinite(Start))
        {
            throw new ArgumentException($"The polar coordinate system's Start is {Start}; it is finite.");
        }

        if (!(InnerRadius >= 0 && InnerRadius < 1))
        {
            throw new ArgumentException($"The polar coordinate system's InnerRadius is {InnerRadius}; it is at least 0 and below 1.");
        }
    }
}

/// <summary>Which data axis a polar coordinate system runs around the circle (design §4.4, row G11).</summary>
public enum PolarTheta
{
    /// <summary>x is the angle and y the radius.</summary>
    X,

    /// <summary>y is the angle and x the radius.</summary>
    Y,
}

/// <summary>
/// The three-dimensional cartesian coordinate system (design §13.2, row K1): x, y, and z along the sides of a box that a
/// camera looks at, z up. The z scale is <see cref="PlotSpec.ScaleZ"/>.
/// </summary>
/// <remarks>
/// It takes point and line layers with a Z, of at most 131,072 rows each, in one panel or in the panels of a facet, which
/// share the camera. A flip, secondary axes, a position other than the identity, a stat, annotations, and a
/// <see cref="CustomLayerSpec"/> throw <see cref="ArgumentException"/> when the plot is compiled.
/// </remarks>
public sealed record Cartesian3DCoordSpec : CoordSpec
{
    /// <summary>Gets where the box is looked at from: <see cref="Camera3D.Default"/>, the isometric view, by default.</summary>
    public Camera3D Camera { get; init; } = Camera3D.Default;

    /// <summary>
    /// Gets the ratio of the box's sides along x, y, and z: each finite and greater than 0, a cube by default. Only the
    /// ratio counts: a box of any ratio fits in the same sphere, so it neither leaves the panel nor changes the camera.
    /// </summary>
    public (double X, double Y, double Z) BoxRatio { get; init; } = (1, 1, 1);

    /// <summary>Throws unless the members are in range (design §4.8): a spec made with <c>with</c> is checked when it is drawn.</summary>
    /// <exception cref="ArgumentException">A side of <see cref="BoxRatio"/> is not finite or not greater than 0.</exception>
    internal void Validate()
    {
        var (x, y, z) = BoxRatio;
        if (!(x > 0 && y > 0 && z > 0 && double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z)))
        {
            throw new ArgumentException($"The 3D coordinate system's BoxRatio is {x} : {y} : {z}; each side is finite and greater than 0.");
        }
    }
}

/// <summary>Makes the coordinate systems of a plot (design §4.4).</summary>
public static class Coord
{
    /// <summary>Returns the cartesian coordinate system.</summary>
    /// <param name="flip">Whether the x data runs on the left axis and the y data on the bottom axis.</param>
    /// <returns>The coordinate system.</returns>
    public static CartesianCoordSpec Cartesian(bool flip = false) => new() { Flip = flip };

    /// <summary>Returns the three-dimensional cartesian coordinate system (row K1), seen from <see cref="Camera3D.Default"/>.</summary>
    /// <returns>The coordinate system.</returns>
    public static Cartesian3DCoordSpec Cartesian3D() => new();

    /// <summary>Returns the three-dimensional cartesian coordinate system (row K1).</summary>
    /// <param name="camera">Where the box is looked at from.</param>
    /// <returns>The coordinate system.</returns>
    public static Cartesian3DCoordSpec Cartesian3D(Camera3D camera) => new() { Camera = camera };

    /// <summary>Returns the polar coordinate system (row G11).</summary>
    /// <param name="theta">The data axis that runs around the circle.</param>
    /// <param name="start">Where the angle starts, in radians from 12 o'clock in the direction of <paramref name="clockwise"/>: finite.</param>
    /// <param name="clockwise">Whether the angle runs clockwise.</param>
    /// <param name="innerRadius">The radius of the hole in the middle, as a share of the outer radius: at least 0 and below 1.</param>
    /// <returns>The coordinate system.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="theta"/> is not a named value, <paramref name="start"/> is not finite, or
    /// <paramref name="innerRadius"/> is below 0, at least 1, or NaN.
    /// </exception>
    public static PolarCoordSpec Polar(PolarTheta theta = PolarTheta.X, double start = 0, bool clockwise = true, double innerRadius = 0)
    {
        if ((uint)theta > (uint)PolarTheta.Y)
        {
            throw new ArgumentOutOfRangeException(nameof(theta), theta, "Theta is a named PolarTheta value.");
        }

        if (!double.IsFinite(start))
        {
            throw new ArgumentOutOfRangeException(nameof(start), start, "The start is finite.");
        }

        if (!(innerRadius >= 0 && innerRadius < 1))
        {
            throw new ArgumentOutOfRangeException(nameof(innerRadius), innerRadius, "The inner radius is at least 0 and below 1.");
        }

        return new()
        {
            Theta = theta,
            Start = start,
            Clockwise = clockwise,
            InnerRadius = innerRadius,
        };
    }
}
