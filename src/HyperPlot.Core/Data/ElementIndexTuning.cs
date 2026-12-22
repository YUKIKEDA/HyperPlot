namespace HyperPlot;

/// <summary>
/// The constants of the build of an <see cref="ElementIndex"/> (design §3.4 "要素の索引"). The tests pass small values to
/// reach every shape of the table with few elements.
/// </summary>
/// <param name="LeafCapacity">The most elements of a leaf whose elements do not all have one key.</param>
/// <param name="RowsPerUnit">The rows of one unit of work: a power of two no greater than a chunk's length.</param>
/// <param name="BucketTarget">The elements a bucket is meant to hold at the most: as many as a worker sorts in its cache.</param>
internal readonly record struct ElementIndexTuning(int LeafCapacity, int RowsPerUnit, int BucketTarget)
{
    /// <summary>Gets the constants that <see cref="PlotWorkerPool"/> builds an index with.</summary>
    public static ElementIndexTuning Default => new(LeafCapacity: 256, RowsPerUnit: 1 << 16, BucketTarget: 1 << 15);

    /// <summary>
    /// Gets what a worker calls after each job of a build that did not throw, with the job and its time in the ticks of
    /// <see cref="TimeProvider.GetTimestamp"/> of <see cref="TimeProvider.System"/>, before the jobs that follow it can
    /// be taken. The benchmarks time the stages with it, and the tests stop a build at a stage.
    /// </summary>
    public Action<ElementJob, long>? JobEnded { get; init; }
}
