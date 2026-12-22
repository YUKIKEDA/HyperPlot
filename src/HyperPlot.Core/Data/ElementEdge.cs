namespace HyperPlot;

/// <summary>
/// One edge of the elements of an <see cref="ElementIndex"/>: a column's values moved by a constant (the left side of a bar
/// is x − width / 2), or one value for every element (a bar's baseline).
/// </summary>
/// <param name="Column">The column, or <see langword="null"/> for one value.</param>
/// <param name="Offset">What is added to the column's values, or the one value, in data units: finite.</param>
internal readonly record struct ElementEdge(Column? Column, double Offset)
{
    /// <summary>Returns the edge at a column's values moved by a constant.</summary>
    /// <param name="column">The column.</param>
    /// <param name="offset">What is added to its values.</param>
    /// <returns>The edge.</returns>
    public static ElementEdge Of(Column column, double offset = 0) => new(column, offset);

    /// <summary>Returns the edge at one value.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The edge.</returns>
    public static ElementEdge At(double value) => new(null, value);
}
