namespace HyperPlot;

/// <summary>
/// The number of rows of each category in a layer's run (design §5.5.3, row G5a's vertical rule over categories, Issue #798
/// Decision 12): made by the workers from one pass over the categories' numbers, in parts as row G7b's extremes. A row whose
/// number is −1 belongs to no category. A categorical column never changes, so the pass has no version.
/// </summary>
internal sealed class CategoryCounts
{
    internal CategoryCounts(int categories) => Counts = new long[categories];

    /// <summary>Gets the rows of each category, by number.</summary>
    internal long[] Counts { get; }

    /// <summary>Gets the task that ends when every part is in, or faults with the first exception of a job.</summary>
    internal Task Completion => Source.Task;

    internal TaskCompletionSource Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Adds a part's counts into the whole: sums of integers, so the whole does not depend on the parts or their order.</summary>
    internal void Merge(ReadOnlySpan<long> part)
    {
        for (var c = 0; c < part.Length; c++)
        {
            Counts[c] += part[c];
        }
    }
}

/// <summary>
/// The pool's work of <see cref="CategoryCounts"/> (design §5.5.3, Issue #798 Decision 12): a job for each part, as
/// <see cref="CategoryParts.Count"/> says for cells of 8 B, each taking the next chunk of the layer's run while one is left and
/// counting it into its own part, and the parts joined by the job that ends last.
/// </summary>
internal sealed class CategoryCountsWork : PoolWork
{
    private const int CellBytes = sizeof(long);

    private readonly PlotWorkerPool _pool;
    private readonly CategoricalColumn _x;
    private readonly CategoryCounts _result;
    private readonly RowRange _rows;
    private readonly int _endChunk;
    private readonly AlignedCells<long>?[] _parts;
    private int _next;
    private int _chunk;
    private int _remaining;

    /// <summary>Initializes a new instance of the <see cref="CategoryCountsWork"/> class.</summary>
    /// <param name="pool">The pool.</param>
    /// <param name="x">The categories.</param>
    /// <param name="result">The counts the pass fills.</param>
    /// <param name="rows">The layer's run of rows.</param>
    /// <param name="parts">The number of parts, or <see langword="null"/> for <see cref="CategoryParts.Count"/>'s: tests choose it.</param>
    internal CategoryCountsWork(PlotWorkerPool pool, CategoricalColumn x, CategoryCounts result, RowRange rows, int? parts = null)
    {
        (_pool, _x, _result, _rows) = (pool, x, result, rows);
        (_chunk, _endChunk) = StatWork.ChunksOf(x, rows);
        var count = parts ?? CategoryParts.Count(x.CategoryCount, CellBytes, _endChunk - _chunk, pool.ThreadCount);
        _parts = new AlignedCells<long>?[Math.Max(count, 1)];
        _remaining = _parts.Length;
    }

    internal override void OnPoolDisposed()
    {
        // The pool's threads have stopped: no job reads a part any more.
        FreeParts();
        _result.Source.TrySetException(new ObjectDisposedException(nameof(PlotWorkerPool)));
    }

    private protected override int TryTake(bool requestedOnly)
    {
        if (requestedOnly)
        {
            return -1;
        }

        var index = Interlocked.Increment(ref _next) - 1;
        return index < _parts.Length ? index : -1;
    }

    // A job of this work is a part, not a chunk: it takes the next chunk of the pass while one is left, so that a worker
    // held up by another process leaves its chunks to the others. A job that finds none left makes no part.
    private protected override void Build(int chunk)
    {
        try
        {
            Fill(chunk);
        }
        catch (Exception exception)
        {
            _result.Source.TrySetException(exception);
        }

        if (Interlocked.Decrement(ref _remaining) == 0)
        {
            Join();
        }
    }

    private void Fill(int index)
    {
        var at = Interlocked.Increment(ref _chunk) - 1;
        if (at >= _endChunk)
        {
            return;
        }

        var part = new AlignedCells<long>(_x.CategoryCount, 0);
        Volatile.Write(ref _parts[index], part);
        var counts = part.Span;
        for (; at < _endChunk; at = Interlocked.Increment(ref _chunk) - 1)
        {
            var (lo, hi) = StatWork.PartOf(_x, at, _rows);
            var codes = _x.GetCodes(at);
            for (var i = lo; i < hi; i++)
            {
                var code = codes[i];
                if (code >= 0)
                {
                    counts[code]++;
                }
            }
        }
    }

    // The last job: adds the parts that were made, frees them, and ends the pass.
    private void Join()
    {
        _pool.Unregister(this);
        try
        {
            if (!_result.Completion.IsFaulted)
            {
                foreach (var part in _parts)
                {
                    if (part is not null)
                    {
                        _result.Merge(part.Span);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            _result.Source.TrySetException(exception);
        }
        finally
        {
            FreeParts();
        }

        _result.Source.TrySetResult();
    }

    private void FreeParts()
    {
        for (var g = 0; g < _parts.Length; g++)
        {
            Interlocked.Exchange(ref _parts[g], null)?.Dispose();
        }
    }
}
