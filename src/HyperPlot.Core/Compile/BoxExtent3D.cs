namespace HyperPlot;

/// <summary>
/// Half the axis box's size on each axis, in the units of the camera (design §13.2, Issue #509 Decision 35): the box keeps
/// the ratio asked for and always has the bounding sphere of radius √3, so that the camera's distance and its near and far
/// planes do not depend on the ratio.
/// </summary>
internal readonly record struct BoxExtent3D
{
    /// <summary>The radius of the box's bounding sphere, √3: half the diagonal of the cube [−1, 1]³.</summary>
    public const double Radius = 1.7320508075688772;

    private BoxExtent3D(Double3 half) => Half = half;

    /// <summary>Gets the cube [−1, 1]³, the box when no ratio is asked for.</summary>
    public static BoxExtent3D Cube { get; } = new(new Double3(1, 1, 1));

    /// <summary>Gets half the box's size on each axis.</summary>
    public Double3 Half { get; }

    /// <summary>Returns the box whose sides are in a ratio.</summary>
    /// <param name="x">The x side's share: finite and greater than 0.</param>
    /// <param name="y">The y side's share: finite and greater than 0.</param>
    /// <param name="z">The z side's share: finite and greater than 0.</param>
    /// <returns>The box.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A share is not finite or not greater than 0.</exception>
    public static BoxExtent3D FromRatio(double x, double y, double z)
    {
        Check(x, nameof(x));
        Check(y, nameof(y));
        Check(z, nameof(z));
        if (x == y && y == z)
        {
            return Cube;
        }

        // Divided by the largest first, so that the squares do not overflow.
        var largest = Math.Max(x, Math.Max(y, z));
        (x, y, z) = (x / largest, y / largest, z / largest);
        var scale = Radius / Math.Sqrt((x * x) + (y * y) + (z * z));
        return new BoxExtent3D(new Double3(x * scale, y * scale, z * scale));
    }

    private static void Check(double share, string name)
    {
        if (!(share > 0 && double.IsFinite(share)))
        {
            throw new ArgumentOutOfRangeException(name, share, "A side's share of the axis box is finite and greater than 0.");
        }
    }
}
