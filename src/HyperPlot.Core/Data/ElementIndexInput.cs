namespace HyperPlot;

/// <summary>What decides an <see cref="ElementIndex"/> (design §3.4 "要素の索引"): the elements' edges, their rows, and each axis's transform.</summary>
internal readonly record struct ElementIndexInput
{
    /// <summary>Gets what the edges are.</summary>
    public required ElementKind Kind { get; init; }

    /// <summary>Gets the first edge on x: one side of a rectangle, or the x of a segment's start.</summary>
    public required ElementEdge X0 { get; init; }

    /// <summary>Gets the second edge on x.</summary>
    public required ElementEdge X1 { get; init; }

    /// <summary>Gets the first edge on y: one side of a rectangle, or the y of a segment's start.</summary>
    public required ElementEdge Y0 { get; init; }

    /// <summary>Gets the second edge on y.</summary>
    public required ElementEdge Y1 { get; init; }

    /// <summary>
    /// Gets the column of the elements' color values, which the copy holds beside the edges, or <see langword="null"/>. Its
    /// values decide nothing of the index: an element whose value is NaN is in it.
    /// </summary>
    public Column? Values { get; init; }

    /// <summary>Gets the rows the index holds. The index holds the rows that are in the columns when it is made.</summary>
    public required RowRange Rows { get; init; }

    /// <summary>Gets the transform of x, or <see langword="null"/> for none. The build calls it from worker threads, several at once.</summary>
    public IScale? XTransform { get; init; }

    /// <summary>Gets the transform of y, or <see langword="null"/> for none. The build calls it from worker threads, several at once.</summary>
    public IScale? YTransform { get; init; }

    /// <summary>
    /// Gets the folder of the temporary file that holds the copy of memory-mapped columns, or <see langword="null"/> for
    /// <see cref="Path.GetTempPath"/>.
    /// </summary>
    public string? TempFolder { get; init; }
}
