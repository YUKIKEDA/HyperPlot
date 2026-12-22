namespace HyperPlot;

/// <summary>
/// Where a three-dimensional panel is looked at from (design §13.2): a direction from the center of the axis box and a
/// projection. The camera always looks at the box's center, from the distance at which the box's bounding sphere fits the
/// field of view, so it holds neither a target nor a distance. The default value looks along the x axis, orthographic.
/// Internal until row K1c, which brings the spec that takes it.
/// </summary>
internal readonly record struct Camera3D
{
    /// <summary>Initializes a new instance of the <see cref="Camera3D"/> struct.</summary>
    /// <param name="azimuth">The camera's angle about the z axis, from x toward y, in radians: any finite value, kept as it is.</param>
    /// <param name="elevation">The camera's angle above the xy plane, in radians: in [−π/2, π/2].</param>
    /// <param name="projection">The projection.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="azimuth"/> is not finite, or <paramref name="elevation"/> is not in [−π/2, π/2].
    /// </exception>
    public Camera3D(double azimuth, double elevation, Projection3D projection)
    {
        if (!double.IsFinite(azimuth))
        {
            throw new ArgumentOutOfRangeException(nameof(azimuth), azimuth, "The azimuth is finite.");
        }

        // Written so that NaN is refused too.
        if (!(elevation is >= -Math.PI / 2 and <= Math.PI / 2))
        {
            throw new ArgumentOutOfRangeException(nameof(elevation), elevation, "The elevation is from -π/2 to π/2 radians.");
        }

        (Azimuth, Elevation, Projection) = (azimuth, elevation, projection);
    }

    /// <summary>Gets the isometric view: azimuth −π/4, elevation atan(1/√2), in perspective with a field of view of π/4.</summary>
    public static Camera3D Default { get; } = new(-Math.PI / 4, Math.Atan(1 / Math.Sqrt(2)), Projection3D.Perspective(Math.PI / 4));

    /// <summary>Gets the camera's angle about the z axis, from x toward y, in radians.</summary>
    public double Azimuth { get; }

    /// <summary>Gets the camera's angle above the xy plane, in radians.</summary>
    public double Elevation { get; }

    /// <summary>Gets the projection.</summary>
    public Projection3D Projection { get; }
}
