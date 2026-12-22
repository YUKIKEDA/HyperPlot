namespace HyperPlot;

/// <summary>
/// How a <see cref="Camera3D"/> projects the axis box (design §13.2): in perspective, with a field of view, or
/// orthographic. The default value is orthographic. Internal until row K1c, which brings the spec that takes it.
/// </summary>
internal readonly record struct Projection3D
{
    private Projection3D(double fieldOfView) => FieldOfView = fieldOfView;

    /// <summary>Gets the orthographic projection.</summary>
    public static Projection3D Orthographic => default;

    /// <summary>
    /// Gets the angle of view across the shorter side of the panel, in radians; 0 for the orthographic projection.
    /// </summary>
    public double FieldOfView { get; }

    /// <summary>Gets a value indicating whether the projection is orthographic.</summary>
    public bool IsOrthographic => FieldOfView == 0;

    /// <summary>Returns a perspective projection.</summary>
    /// <param name="fieldOfView">The angle of view across the shorter side of the panel, in radians: in (0, π).</param>
    /// <returns>The projection.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fieldOfView"/> is not in (0, π).</exception>
    public static Projection3D Perspective(double fieldOfView)
    {
        // Written so that NaN is refused too.
        if (!(fieldOfView is > 0 and < Math.PI))
        {
            throw new ArgumentOutOfRangeException(nameof(fieldOfView), fieldOfView, "The field of view is greater than 0 and less than π radians.");
        }

        return new Projection3D(fieldOfView);
    }
}
