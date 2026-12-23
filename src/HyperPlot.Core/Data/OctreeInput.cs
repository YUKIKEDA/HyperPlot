namespace HyperPlot;

/// <summary>What decides an <see cref="OctreeIndex"/> besides its constants (design §13.3): the columns, the rows, and each axis's transform.</summary>
internal readonly record struct OctreeInput
{
    /// <summary>The most rows of an octree: a row takes 4 bytes in the copy, and <see cref="uint.MaxValue"/> stands for no row.</summary>
    public const long MostRows = uint.MaxValue;

    /// <summary>Gets the x column, a column of numbers.</summary>
    public required Column X { get; init; }

    /// <summary>Gets the y column.</summary>
    public required Column Y { get; init; }

    /// <summary>Gets the z column.</summary>
    public required Column Z { get; init; }

    /// <summary>Gets the rows the octree holds: those that the columns have, at most <see cref="MostRows"/>.</summary>
    public required RowRange Rows { get; init; }

    /// <summary>Gets the transform of x, or <see langword="null"/> for none. The build calls it from worker threads, several at once.</summary>
    public IScale? XTransform { get; init; }

    /// <summary>Gets the transform of y, or <see langword="null"/> for none.</summary>
    public IScale? YTransform { get; init; }

    /// <summary>Gets the transform of z, or <see langword="null"/> for none.</summary>
    public IScale? ZTransform { get; init; }

    /// <summary>
    /// Gets the folder of the temporary file that holds the copy of memory-mapped columns, or <see langword="null"/> for
    /// <see cref="Path.GetTempPath"/>.
    /// </summary>
    public string? TempFolder { get; init; }
}
