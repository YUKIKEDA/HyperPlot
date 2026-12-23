namespace HyperPlot;

/// <summary>
/// The number of rows the columns of one table hold (design §3.5): a table that grows publishes one, and a pin of the table
/// has one of its own, which its plan moves. Columns that share a counter always have the same length.
/// </summary>
internal sealed class RowCounter(long count)
{
    private long _count = count;

    /// <summary>
    /// Gets or sets the number of rows. The write is a release and the read an acquire: a thread that reads a count also sees
    /// every value, bucket, and block written for the rows below it before the count was set.
    /// </summary>
    public long Count
    {
        get => Volatile.Read(ref _count);
        set => Volatile.Write(ref _count, value);
    }
}
