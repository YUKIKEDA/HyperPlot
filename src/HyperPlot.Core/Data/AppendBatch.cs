using System.Numerics;

namespace HyperPlot;

/// <summary>
/// One append to an <see cref="AppendableTable"/> (design §3.5): the same number of rows in every column, all of them drawn
/// from the commit on or none. Open it with <see cref="AppendableTable.BeginAppend(int)"/>, on the thread that writes it.
/// </summary>
public readonly ref struct AppendBatch
{
    private readonly AppendableTable? _table;
    private readonly long _batch;

    internal AppendBatch(AppendableTable table, long batch, long firstRow, int rowCount) =>
        (_table, _batch, FirstRow, RowCount) = (table, batch, firstRow, rowCount);

    /// <summary>Gets the table's row that the append's first row becomes.</summary>
    public long FirstRow { get; }

    /// <summary>Gets the number of rows.</summary>
    public int RowCount { get; }

    /// <summary>
    /// Copies one stored column's values, and updates its statistics and LOD for them. Call it once a stored column; an evenly
    /// spaced column takes none.
    /// </summary>
    /// <typeparam name="T">The element type of the column.</typeparam>
    /// <param name="column">The column: a reference made from <see cref="AppendableTable.Table"/>.</param>
    /// <param name="values">The values: <see cref="RowCount"/> of them.</param>
    /// <exception cref="ArgumentException">
    /// The column is of another table or evenly spaced, or <paramref name="values"/> does not hold <see cref="RowCount"/> values.
    /// </exception>
    /// <exception cref="InvalidOperationException">The column was already written, or the append ended.</exception>
    public void Write<T>(ColumnRef<T> column, ReadOnlySpan<T> values)
        where T : unmanaged, INumber<T>
    {
        var table = Open();
        if (!ReferenceEquals(column.ToColumnRef().TableOrNull, table.Table))
        {
            throw new ArgumentException("The column belongs to another table than the append's.", nameof(column));
        }

        if (values.Length != RowCount)
        {
            throw new ArgumentException(
                $"The append has {RowCount} rows and the values are {values.Length}; every column gets the same rows.",
                nameof(values)
            );
        }

        table.Write(column.Index, FirstRow, values);
    }

    /// <summary>Makes the rows part of the table at once, and ends the append. The next frame draws them.</summary>
    /// <exception cref="InvalidOperationException">A stored column was not written (the append stays open), or the append ended.</exception>
    public void Commit() => Open().Commit(FirstRow + RowCount);

    /// <summary>Ends the append; without a <see cref="Commit"/> before, the table stays as it was.</summary>
    public void Dispose()
    {
        if (_table is not null && _table.Batch == _batch)
        {
            _table.Abandon();
        }
    }

    private AppendableTable Open() =>
        _table is not null && _table.Batch == _batch
            ? _table
            : throw new InvalidOperationException("The append has ended; open another with BeginAppend.");
}
