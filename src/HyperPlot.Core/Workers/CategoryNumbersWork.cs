namespace HyperPlot;

/// <summary>
/// The numbers of a column of categories as a numeric column (design §5.5.2 "行 R3e1 のカテゴリの x", Issue #800 Decision
/// 2): each element's category number, NaN for a missing one (−1), so that the index path takes them as a numeric x and
/// leaves the missing rows out, as it leaves out a NaN. Written by the workers a chunk a turn, once a column: the column's
/// numbers never change. A float holds each number exactly: the compile keeps such a column to 2^24 categories (Issue #800
/// Decision 5). 4 bytes a row.
/// </summary>
internal sealed class CategoryNumbers
{
    private readonly float[] _values;

    internal CategoryNumbers(long length)
    {
        _values = new float[length];
        Column = HyperPlot.Column.Wrap(_values);
    }

    /// <summary>Gets the numbers as a column, to be read once <see cref="Completion"/> has ended.</summary>
    internal Column<float> Column { get; }

    /// <summary>Gets the task that ends when every chunk is in, or faults with the first chunk's exception.</summary>
    internal Task Completion => Source.Task;

    internal TaskCompletionSource Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets the array the workers write.</summary>
    internal float[] Values => _values;
}

/// <summary>The pool's work of <see cref="CategoryNumbers"/>: a chunk of numbers a turn.</summary>
internal sealed class CategoryNumbersWork : PoolWork
{
    private readonly PlotWorkerPool _pool;
    private readonly CategoricalColumn _x;
    private readonly CategoryNumbers _result;
    private int _next;
    private int _remaining;
    private WorkFault _fault;

    internal CategoryNumbersWork(PlotWorkerPool pool, CategoricalColumn x, CategoryNumbers result)
    {
        (_pool, _x, _result) = (pool, x, result);
        _remaining = x.ChunkCount;
    }

    internal override void OnPoolDisposed() => _result.Source.TrySetException(new ObjectDisposedException(nameof(PlotWorkerPool)));

    private protected override int TryTake(bool requestedOnly)
    {
        if (requestedOnly)
        {
            return -1;
        }

        var chunk = Interlocked.Increment(ref _next) - 1;
        return chunk < _x.ChunkCount ? chunk : -1;
    }

    private protected override void Build(int chunk)
    {
        try
        {
            var codes = _x.GetCodes(chunk);
            var values = _result.Values.AsSpan((int)((long)chunk << Column.ChunkShift), codes.Length);
            for (var i = 0; i < codes.Length; i++)
            {
                values[i] = codes[i] < 0 ? float.NaN : codes[i];
            }
        }
        catch (Exception exception)
        {
            _fault.Keep(exception);
        }

        if (Interlocked.Decrement(ref _remaining) == 0)
        {
            _pool.Unregister(this);
            _fault.End(_result.Source);
        }
    }
}
