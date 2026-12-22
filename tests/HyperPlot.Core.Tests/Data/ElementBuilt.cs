namespace HyperPlot.Tests;

/// <summary>
/// A finished element index with its pool, its columns, and its borrowed snapshot. Disposing it gives the snapshot back and
/// disposes the index before the columns and the pool.
/// </summary>
internal sealed class ElementBuilt : IDisposable
{
    /// <summary>The constants of the tests: every stage has several units with a few thousand rows, and the buckets are many.</summary>
    public static readonly ElementIndexTuning Small = new(LeafCapacity: 8, RowsPerUnit: 512, BucketTarget: 200);

    private readonly PlotWorkerPool _pool;
    private readonly Column[] _columns;

    private ElementBuilt(PlotWorkerPool pool, Column[] columns, ElementIndex index)
    {
        _pool = pool;
        _columns = columns;
        Index = index;
        Eventually.Completes(index.Completion);
        Snapshot = index.Acquire();
    }

    /// <summary>Gets the index, whose first build has ended.</summary>
    public ElementIndex Index { get; }

    /// <summary>Gets the snapshot that was current when the first build ended.</summary>
    public ElementSnapshot Snapshot { get; }

    /// <summary>Builds the index of elements in four columns of double.</summary>
    public static ElementBuilt Of(ElementData data, ElementIndexTuning? tuning = null, int workers = 3)
    {
        Column[] columns = [Column.Wrap(data.X0), Column.Wrap(data.Y0), Column.Wrap(data.X1), Column.Wrap(data.Y1)];
        return Over(columns, InputOf(data.Kind, columns), tuning, workers);
    }

    /// <summary>Returns the input of four columns: x0, y0, x1, and y1.</summary>
    public static ElementIndexInput InputOf(ElementKind kind, Column[] columns) =>
        new()
        {
            Kind = kind,
            X0 = ElementEdge.Of(columns[0]),
            Y0 = ElementEdge.Of(columns[1]),
            X1 = ElementEdge.Of(columns[2]),
            Y1 = ElementEdge.Of(columns[3]),
            Rows = RowRange.All,
        };

    /// <summary>Builds the index of an input whose columns the result owns.</summary>
    public static ElementBuilt Over(
        Column[] columns,
        ElementIndexInput input,
        ElementIndexTuning? tuning = null,
        int workers = 3,
        SpatialCopyAllocator? allocator = null
    )
    {
        var pool = new PlotWorkerPool(workers);
        return new ElementBuilt(pool, columns, pool.BuildElementIndex(input, tuning ?? Small, allocator ?? SpatialCopyAllocator.Default));
    }

    /// <summary>Returns the rows of the elements in the order of the copy.</summary>
    public static long[] RowsOf(ElementSnapshot snapshot)
    {
        var rows = new long[snapshot.ElementCount];
        snapshot.ReadRows(0, rows);
        return rows;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Snapshot.Release();
        Index.Dispose();
        foreach (var column in _columns)
        {
            (column as IDisposable)?.Dispose();
        }

        _pool.Dispose();
    }
}
