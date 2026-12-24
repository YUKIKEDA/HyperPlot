namespace HyperPlot;

/// <summary>
/// The number of rows the columns of one table hold (design §3.5): a table that grows publishes one, and a pin of the table
/// has one of its own, which its plan moves. Columns that share a counter always have the same length and the same first row.
/// </summary>
internal class RowCounter(long count, KeptRows? kept = null, TableMemory? memory = null)
{
    private long _count = count;

    /// <summary>
    /// Gets or sets the number of rows appended ever. The write is a release and the read an acquire: a thread that reads a
    /// count also sees every value, bucket, and block written for the rows below it before the count was set.
    /// </summary>
    public long Count
    {
        get => Volatile.Read(ref _count);
        set => Volatile.Write(ref _count, value);
    }

    /// <summary>Gets the first row that is kept at the count: 0 for a table that keeps every row.</summary>
    public long First => kept is null ? 0 : kept.FirstOf(Count);

    /// <summary>Gets what the table's writer and its readers agree on about the chunks they may free, or null for a table that keeps every row.</summary>
    public KeptRows? Kept => kept;

    /// <summary>Gets the users of the table's memory, or null for a counter of no table.</summary>
    public TableMemory? Memory => memory;
}
