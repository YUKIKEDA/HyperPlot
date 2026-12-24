using System.Numerics;

namespace HyperPlot;

/// <summary>
/// A table whose rows are appended while it is drawn (design §3.5). It owns the memory of its columns;
/// <see cref="Table"/> is what a plot draws. Make one with <see cref="Create"/>.
/// </summary>
/// <remarks>
/// <para>
/// Any thread may append, one at a time: <see cref="BeginAppend(int)"/> throws while another append is open. Appending never
/// waits for a frame, and a frame never waits for an append. A frame draws the rows committed when it starts, the same number
/// in every layer.
/// </para>
/// <para>
/// A <see cref="HyperPlot.Interaction.PlotEngine"/> host that draws the table looks for new rows at each refresh of the
/// screen, so the application only appends.
/// </para>
/// <para>
/// Each stored column takes memory a chunk of <see cref="Column.ChunkLength"/> rows at a time. A table made with
/// <see cref="AppendableTableBuilder.KeepLatest"/> uses the memory of its oldest chunk again once every row of it is dropped
/// and no frame or selection still reads it. Dispose the table after every renderer that drew it.
/// </para>
/// </remarks>
public sealed class AppendableTable : IDisposable
{
    private readonly RowCounter _rows;
    private readonly TableMemory _memory;
    private readonly IAppendStorage?[] _storages;
    private readonly long _maxRows;

    // The rows each column got in the open append: written by the thread that holds _writing.
    private readonly bool[] _written;

    // 1 while an append is open or after Dispose; the next append takes it with a compare and exchange, whose barrier shows
    // that thread what the one before it wrote.
    private int _writing;
    private bool _disposed;

    internal AppendableTable(string[] names, Func<RowCounter, (Column Column, IAppendStorage? Storage)>[] columns, KeptRows? kept = null)
    {
        _memory = new TableMemory(FreeColumns);
        _rows = new RowCounter(0, kept, _memory);
        var made = columns.Select(make => make(_rows)).ToArray();
        _storages = [.. made.Select(c => c.Storage)];
        _written = new bool[made.Length];
        _maxRows = made.Select(c => c.Column is UniformColumn uniform ? uniform.MaxRows : long.MaxValue).DefaultIfEmpty(long.MaxValue).Min();
        Table = new DataTable(names, [.. made.Select(c => c.Column)], _rows);
    }

    /// <summary>Gets the table to draw: its <see cref="DataTable.Length"/> is <see cref="Length"/>.</summary>
    public DataTable Table { get; }

    /// <summary>
    /// Gets the number of committed rows, the dropped ones included: the number the next row will have. Any thread may read it.
    /// </summary>
    public long Length => _rows.Count;

    /// <summary>
    /// Gets the number of the oldest row that is kept: 0, or <see cref="Length"/> less the rows
    /// <see cref="AppendableTableBuilder.KeepLatest"/> keeps. Any thread may read it.
    /// </summary>
    public long FirstRow => _rows.First;

    /// <summary>Gets the number of the open append, which its <see cref="AppendBatch"/> holds: a batch used after it ended is told by it.</summary>
    internal long Batch { get; private set; }

    /// <summary>Starts a table that grows.</summary>
    /// <returns>A builder to add the columns to.</returns>
    public static AppendableTableBuilder Create() => new();

    /// <summary>
    /// Opens an append of a number of rows: write each stored column once with <see cref="AppendBatch.Write{T}"/>, then call
    /// <see cref="AppendBatch.Commit"/>. An append disposed without a commit leaves the table as it was. Allocates only when a
    /// chunk of the columns is full. In a table that keeps the latest rows, an append of more rows than it keeps is valid and
    /// leaves its last ones.
    /// </summary>
    /// <param name="rowCount">The number of rows, 0 or more.</param>
    /// <returns>The append, to dispose of with <c>using</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="rowCount"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">
    /// Another append is open, on this thread or another, or the last value of an integer uniform column would not fit in a
    /// <see cref="long"/>.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The table was disposed.</exception>
    public AppendBatch BeginAppend(int rowCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rowCount);
        Enter("an append is open; a table has one writer at a time.");
        try
        {
            var first = _rows.Count;
            if (rowCount > _maxRows - first)
            {
                throw new InvalidOperationException(
                    $"The table has room for {_maxRows} rows: past them an integer uniform column would not fit in a long."
                );
            }

            if (_rows.Kept is { } kept)
            {
                FreeDropped(kept);
                kept.Reserve(first + rowCount);
            }

            foreach (var storage in _storages)
            {
                storage?.Reserve(first + rowCount);
            }

            Array.Clear(_written);
            Batch++;
            return new AppendBatch(this, Batch, first, rowCount);
        }
        catch
        {
            Rollback();
            Volatile.Write(ref _writing, 0);
            throw;
        }
    }

    /// <summary>
    /// Frees the columns' memory, or leaves that to work a disposed renderer had begun, once it ends. Not beside a read of the
    /// application's; dispose every renderer that drew the table first.
    /// </summary>
    /// <exception cref="InvalidOperationException">An append is open.</exception>
    public void Dispose()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Enter("an append is open; commit or dispose it before the table.");
        Volatile.Write(ref _disposed, true);
        _memory.Leave();
    }

    /// <summary>Writes one column's values of the open append.</summary>
    internal void Write<T>(int column, long first, ReadOnlySpan<T> values)
        where T : unmanaged, INumber<T>
    {
        if (_storages[column] is not AppendColumnStorage<T> storage)
        {
            throw new ArgumentException(
                $"The column \"{Table.GetName(column)}\" is evenly spaced: it grows with the rows and takes no values.",
                nameof(column)
            );
        }

        if (_written[column])
        {
            throw new InvalidOperationException($"The column \"{Table.GetName(column)}\" was already written in this append.");
        }

        _written[column] = true;
        storage.Write(first, values);
    }

    /// <summary>Publishes the rows of the open append, after every column's values, statistics, and buckets.</summary>
    internal void Commit(long rows)
    {
        for (var i = 0; i < _storages.Length; i++)
        {
            if (_storages[i] is not null && !_written[i])
            {
                throw new InvalidOperationException(
                    $"The column \"{Table.GetName(i)}\" was not written in this append; every stored column gets the same rows."
                );
            }
        }

        _rows.Count = rows;

        // What a frame still reads waits for the next append; the rest need not.
        if (_rows.Kept is { } kept)
        {
            FreeDropped(kept);
        }

        End();
    }

    /// <summary>Gives the open append up: what it wrote lies past the committed rows, where nothing reads.</summary>
    internal void Abandon()
    {
        Rollback();
        End();
    }

    // Takes back the memory of the chunks whose rows are all dropped and that no reader holds.
    private void FreeDropped(KeptRows kept)
    {
        while (kept.TryFree(_rows.Count, out var chunk))
        {
            foreach (var storage in _storages)
            {
                storage?.Free(chunk);
            }
        }
    }

    private void FreeColumns()
    {
        foreach (var storage in _storages)
        {
            storage?.Dispose();
        }
    }

    private void Rollback()
    {
        foreach (var storage in _storages)
        {
            storage?.Rollback(_rows.Count);
        }

        _rows.Kept?.Rollback(_rows.Count);
    }

    private void End()
    {
        Batch++;
        Volatile.Write(ref _writing, 0);
    }

    private void Enter(string reason)
    {
        if (Interlocked.CompareExchange(ref _writing, 1, 0) != 0)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
            throw new InvalidOperationException($"The table cannot be changed: {reason}");
        }
    }
}
