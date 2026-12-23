namespace HyperPlot;

/// <summary>The constants of a build of <see cref="PointEncodings"/>. The tests pass small values to get many units from few points.</summary>
/// <param name="RowsPerUnit">The points of one unit of work: a power of two.</param>
internal readonly record struct PointEncodingTuning(int RowsPerUnit)
{
    /// <summary>Gets the constants that <see cref="PlotWorkerPool"/> builds the encodings with.</summary>
    public static PointEncodingTuning Default => new(RowsPerUnit: 1 << 14);

    /// <summary>
    /// Gets the share of the bytes of x, y, and the color column that the table, the density tiles, and the tiles of the
    /// means may take together (requirement P-8).
    /// </summary>
    public double TotalShare { get; init; } = 0.10;

    /// <summary>Gets what a worker calls after each job of a build that did not throw, with the job and its time in the ticks of the system's time provider.</summary>
    public Action<PointEncodingJob, long>? JobEnded { get; init; }
}
