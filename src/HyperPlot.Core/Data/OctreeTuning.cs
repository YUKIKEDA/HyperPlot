namespace HyperPlot;

/// <summary>
/// The constants of the build of an <see cref="OctreeIndex"/> (design §13.3). The tests pass small values to reach every
/// shape of the table with few points.
/// </summary>
/// <param name="LeafCapacity">The most points that reach a node without children above the deepest level.</param>
/// <param name="ThinningBits">The cells of the thinning's grid along a side of a node, as a power of two.</param>
/// <param name="BucketTarget">The most points of a bucket, which one worker sorts in its scratch memory, unless they all share a grid cell.</param>
/// <param name="RowsPerUnit">The rows of one unit of work: a power of two no greater than a chunk's length.</param>
/// <param name="Seed">The seed of the shuffle.</param>
internal readonly record struct OctreeTuning(int LeafCapacity, int ThinningBits, int BucketTarget, int RowsPerUnit, ulong Seed)
{
    /// <summary>The greatest <see cref="ThinningBits"/>: a grid of 2^24 cells.</summary>
    public const int MostThinningBits = 8;

    /// <summary>Gets the constants that <see cref="PlotWorkerPool"/> builds an octree with.</summary>
    public static OctreeTuning Default => new(LeafCapacity: 10_000, ThinningBits: 6, BucketTarget: 1 << 20, RowsPerUnit: 1 << 14, Seed: 1);

    /// <summary>Gets the most points a node with children keeps, one a cell of its grid.</summary>
    public int MostKept => 1 << (3 * ThinningBits);

    /// <summary>
    /// Gets the least target of a bucket with which the cells above the buckets are the nodes that have children, as they
    /// are without buckets. The ancestors of a cube take from it at most a grid's cells / 8 + / 64 + … and one point a level;
    /// more than a leaf holds must be left.
    /// </summary>
    public int LeastBucketTarget => LeafCapacity + (MostKept / 7) + OctreePosition.GridBits + 1;

    /// <summary>
    /// Gets what a worker calls after each job of a build that did not throw, with the job and its time in the ticks of
    /// <see cref="TimeProvider.GetTimestamp"/> of <see cref="TimeProvider.System"/>, before the jobs that follow it can
    /// be taken. The benchmarks time the stages with it, and the tests stop a build at a stage.
    /// </summary>
    public Action<OctreeJob, long>? JobEnded { get; init; }

    /// <summary>
    /// Returns the place of a point in the shuffled order (design §13.3 "間引き"): of the points in a grid cell the one
    /// with the least takes the cell. Two rows never have one place.
    /// </summary>
    /// <param name="row">The point's row, from the first row of the octree.</param>
    /// <returns>The place.</returns>
    public ulong PriorityOf(uint row) => SplitMix64.Mix(row ^ SplitMix64.Mix(Seed));
}
