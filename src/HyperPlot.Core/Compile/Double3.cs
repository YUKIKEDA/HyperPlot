namespace HyperPlot;

/// <summary>Three <see cref="double"/> components, one for each axis of a three-dimensional panel (design §13.2).</summary>
/// <param name="X">The x component.</param>
/// <param name="Y">The y component.</param>
/// <param name="Z">The z component.</param>
internal readonly record struct Double3(double X, double Y, double Z)
{
    /// <summary>Gets the component of an axis: 0 is x, 1 is y, and 2 is z.</summary>
    /// <param name="axis">The axis, 0 to 2.</param>
    public double this[int axis] =>
        axis switch
        {
            0 => X,
            1 => Y,
            _ => Z,
        };

    /// <summary>Returns the vector with one component replaced.</summary>
    /// <param name="axis">The axis, 0 to 2.</param>
    /// <param name="value">The component's new value.</param>
    /// <returns>The vector.</returns>
    public Double3 With(int axis, double value) =>
        axis switch
        {
            0 => this with { X = value },
            1 => this with { Y = value },
            _ => this with { Z = value },
        };
}
