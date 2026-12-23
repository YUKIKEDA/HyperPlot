namespace HyperPlot;

/// <summary>The edges of a run of elements, as differences from an origin on each axis, and their color values.</summary>
/// <param name="x0">The first edges on x.</param>
/// <param name="y0">The first edges on y.</param>
/// <param name="x1">The second edges on x.</param>
/// <param name="y1">The second edges on y.</param>
/// <param name="values">The values, or nothing for elements without them.</param>
internal readonly ref struct ElementEdges(
    ReadOnlySpan<double> x0,
    ReadOnlySpan<double> y0,
    ReadOnlySpan<double> x1,
    ReadOnlySpan<double> y1,
    ReadOnlySpan<double> values
)
{
    /// <summary>Gets the number of elements.</summary>
    public int Count => X0.Length;

    /// <summary>Gets the first edges on x.</summary>
    public ReadOnlySpan<double> X0 { get; } = x0;

    /// <summary>Gets the first edges on y.</summary>
    public ReadOnlySpan<double> Y0 { get; } = y0;

    /// <summary>Gets the second edges on x.</summary>
    public ReadOnlySpan<double> X1 { get; } = x1;

    /// <summary>Gets the second edges on y.</summary>
    public ReadOnlySpan<double> Y1 { get; } = y1;

    /// <summary>Gets the values, or nothing.</summary>
    public ReadOnlySpan<double> Values { get; } = values;

    /// <summary>Returns whether an element has a color: one whose value is NaN has none and is not drawn (design §4.1).</summary>
    public bool HasColor(int at) => Values.Length == 0 || !double.IsNaN(Values[at]);
}
