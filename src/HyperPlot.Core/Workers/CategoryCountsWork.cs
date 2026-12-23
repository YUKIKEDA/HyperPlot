namespace HyperPlot;

/// <summary>
/// The number of rows of each category in a layer's run (design §5.5.3, row G5a's vertical rule over categories, Issue #798
/// Decisions 12, 15 and 16): made by the workers from one pass over the categories' numbers, in parts as row G7b's extremes when
/// the parts of every worker fit in <see cref="CategoryCountsWork.PartsBytes"/>, and otherwise by every worker adding into
/// these counts at once. A row whose number is −1 belongs to no category. A categorical column never changes, so the pass has
/// no version.
/// </summary>
internal sealed class CategoryCounts
{
    internal CategoryCounts(int categories) => Counts = new long[categories];

    /// <summary>Gets or sets a value indicating whether the workers added into the counts at once, with no parts.</summary>
    internal bool Shared { get; set; }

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
/// The pool's work of <see cref="CategoryCounts"/> (design §5.5.3, Issue #798 Decisions 12, 15 and 16): jobs that each take the
/// next chunk of the layer's run while one is left. When the pool's workers × the categories × 8 B is at most
/// <see cref="PartsBytes"/>, a job counts into its own part, as <see cref="CategoryParts.Count"/> says for cells of 8 B, and the
/// job that ends last adds the parts. Otherwise as many jobs as workers add into the shared counts with an atomic add a row:
/// with that many categories, the workers seldom touch the same cache line, and adding the parts would cost more than the
/// atomic adds save. On the reference machine at 1e8 rows, the parts were 3 times faster at 2e5 categories (24 MB of parts)
/// and the shared counts 1.3 times faster at 5e5 (60 MB), so the bound lies between.
/// </summary>
internal sealed class CategoryCountsWork : PoolWork
{
    /// <summary>The bytes the parts of every worker may take for the pass to count in parts: 33,554,432 B (32 MiB).</summary>
    internal const long PartsBytes = 32L << 20;

    private const int CellBytes = sizeof(long);

    private readonly PlotWorkerPool _pool;
    private readonly CategoricalColumn _x;
    private readonly CategoryCounts _result;
    private readonly RowRange _rows;
    private readonly int _endChunk;
    private readonly AlignedCells<long>?[] _parts;
    private readonly bool _shared;
    private int _next;
    private int _chunk;
    private int _remaining;
    private WorkFault _fault;

    /// <summary>Initializes a new instance of the <see cref="CategoryCountsWork"/> class.</summary>
    /// <param name="pool">The pool.</param>
    /// <param name="x">The categories.</param>
    /// <param name="result">The counts the pass fills.</param>
    /// <param name="rows">The layer's run of rows.</param>
    /// <param name="parts">
    /// The number of parts, or <see langword="null"/> for the design's choice between parts and the shared counts: tests choose it.
    /// </param>
    internal CategoryCountsWork(PlotWorkerPool pool, CategoricalColumn x, CategoryCounts result, RowRange rows, int? parts = null)
    {
        (_pool, _x, _result, _rows) = (pool, x, result, rows);
        (_chunk, _endChunk) = StatWork.ChunksOf(x, rows);
        var chunks = _endChunk - _chunk;
        _shared = parts is null && SharesCounts(pool.ThreadCount, x.CategoryCount);
        result.Shared = _shared;
        var count = parts
            ?? (
                _shared ? Math.Min(pool.ThreadCount, Math.Max(chunks, 1)) : CategoryParts.Count(x.CategoryCount, CellBytes, chunks, pool.ThreadCount)
            );
        _parts = new AlignedCells<long>?[Math.Max(count, 1)];
        _remaining = _parts.Length;
    }

    /// <summary>
    /// Returns whether a pass over <paramref name="categories"/> adds into the shared counts: when the parts of
    /// <paramref name="workers"/> would take more than <see cref="PartsBytes"/> (Issue #798 Decisions 15 and 16).
    /// </summary>
    internal static bool SharesCounts(int workers, int categories) => (long)Math.Max(workers, 1) * categories * CellBytes > PartsBytes;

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
            if (!_fault.Any)
            {
                Fill(chunk);
            }
        }
        catch (Exception exception)
        {
            _fault.Keep(exception);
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

        if (_shared)
        {
            AddShared(at);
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

    // Many categories: every job adds into the shared counts, a row an atomic add, from its first chunk on.
    private void AddShared(int at)
    {
        var counts = _result.Counts;
        for (; at < _endChunk; at = Interlocked.Increment(ref _chunk) - 1)
        {
            var (lo, hi) = StatWork.PartOf(_x, at, _rows);
            var codes = _x.GetCodes(at);
            for (var i = lo; i < hi; i++)
            {
                var code = codes[i];
                if (code >= 0)
                {
                    _ = Interlocked.Increment(ref counts[code]);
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
            if (!_fault.Any)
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
            _fault.Keep(exception);
        }
        finally
        {
            FreeParts();
        }

        _fault.End(_result.Source);
    }

    private void FreeParts()
    {
        for (var g = 0; g < _parts.Length; g++)
        {
            Interlocked.Exchange(ref _parts[g], null)?.Dispose();
        }
    }
}
