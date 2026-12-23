namespace HyperPlot.Tests;

/// <summary>
/// A finished octree with its pool, its columns, and its borrowed snapshot. Disposing it gives the snapshot back and
/// disposes the index before the columns and the pool.
/// </summary>
internal sealed class OctreeBuilt : IDisposable
{
    /// <summary>The constants of the tests: a few thousand points make many buckets and nodes at every depth.</summary>
    public static readonly OctreeTuning Small = new(LeafCapacity: 8, ThinningBits: 2, BucketTarget: 48, RowsPerUnit: 256, Seed: 5);

    private readonly PlotWorkerPool _pool;
    private readonly Column[] _columns;

    private OctreeBuilt(PlotWorkerPool pool, Column[] columns, OctreeIndex index)
    {
        _pool = pool;
        _columns = columns;
        Index = index;
        Eventually.Completes(index.Completion);
        Snapshot = index.Acquire();
    }

    /// <summary>Gets the index, whose first build has ended.</summary>
    public OctreeIndex Index { get; }

    /// <summary>Gets the snapshot that was current when the first build ended.</summary>
    public OctreeSnapshot Snapshot { get; }

    /// <summary>Builds the octree of seeded points in three columns of double.</summary>
    public static OctreeBuilt Of(OctreeData data, OctreeTuning? tuning = null, int workers = 3) =>
        Over([Column.Wrap(data.X), Column.Wrap(data.Y), Column.Wrap(data.Z)], tuning, workers);

    /// <summary>Builds the octree of the x, y, and z columns, which the result owns.</summary>
    public static OctreeBuilt Over(Column[] columns, OctreeTuning? tuning = null, int workers = 3, OctreeInput? input = null)
    {
        var pool = new PlotWorkerPool(workers);
        return new OctreeBuilt(pool, columns, pool.BuildOctree(input ?? InputOf(columns), tuning ?? Small, SpatialCopyAllocator.Default));
    }

    /// <summary>Returns the input of the x, y, and z columns.</summary>
    public static OctreeInput InputOf(Column[] columns) =>
        new()
        {
            X = columns[0],
            Y = columns[1],
            Z = columns[2],
            Rows = RowRange.All,
        };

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
