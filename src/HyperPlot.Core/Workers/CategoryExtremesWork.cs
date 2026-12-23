using System.Numerics;
using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// The least and greatest y of each category of a categorical x (design §5.5.3, row G7b), made by the workers from one pass
/// over the categories' numbers and the Y column, for the Y column's version it was started at. A category with no value
/// that is not NaN keeps NaN at both ends, and −1 for their rows. Each end keeps the row it came from, the first of the rows
/// of the same value (row I2c, Issue #355 Decision 3): a hit test answers with the row drawn.
/// </summary>
internal sealed class CategoryExtremes
{
    internal CategoryExtremes(int categories, long version)
    {
        Min = new double[categories];
        Max = new double[categories];
        MinRow = new long[categories];
        MaxRow = new long[categories];
        Min.AsSpan().Fill(double.NaN);
        Max.AsSpan().Fill(double.NaN);
        MinRow.AsSpan().Fill(-1);
        MaxRow.AsSpan().Fill(-1);
        Version = version;
    }

    /// <summary>Gets the least y of each category, by number.</summary>
    internal double[] Min { get; }

    /// <summary>Gets the greatest y of each category.</summary>
    internal double[] Max { get; }

    /// <summary>Gets the row of each category's least y, or −1.</summary>
    internal long[] MinRow { get; }

    /// <summary>Gets the row of each category's greatest y, or −1.</summary>
    internal long[] MaxRow { get; }

    /// <summary>Gets the Y column's version the pass read.</summary>
    internal long Version { get; }

    /// <summary>Gets the task that ends when every part is in, or faults with the first exception of a job.</summary>
    internal Task Completion => Source.Task;

    internal TaskCompletionSource Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Gets or sets the time the last job took to join the parts and free them, in ticks of <see cref="TimeProvider.System"/>:
    /// the second term of the pass's O(N + parts × cells), which design §9 times apart. Measurements only.
    /// </summary>
    internal long JoinTicks { get; set; }

    /// <summary>
    /// Folds a part into the whole: extremes join by min and max, and of two equal ones the earlier row stays, so
    /// that the whole does not depend on the parts, the chunks they took, or their order.
    /// </summary>
    internal void Merge(ReadOnlySpan<Cell> part)
    {
        for (var c = 0; c < part.Length; c++)
        {
            ref readonly var cell = ref part[c];
            if (double.IsNaN(cell.Min))
            {
                continue;
            }

            if (double.IsNaN(Min[c]) || cell.Min < Min[c] || (cell.Min == Min[c] && cell.MinRow < MinRow[c]))
            {
                (Min[c], MinRow[c]) = (cell.Min, cell.MinRow);
            }

            if (double.IsNaN(Max[c]) || cell.Max > Max[c] || (cell.Max == Max[c] && cell.MaxRow < MaxRow[c]))
            {
                (Max[c], MaxRow[c]) = (cell.Max, cell.MaxRow);
            }
        }
    }

    /// <summary>
    /// A category's least and greatest y and their rows in a part: 32 B, two to a cache line (design §5.5.3 "なめ方").
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Cell
    {
        /// <summary>The bytes of a cell, written out so that safe code reads it; a test checks it against the layout.</summary>
        internal const int Bytes = 32;

        /// <summary>A cell with no value: NaN at both ends, −1 for their rows.</summary>
        internal static readonly Cell Empty = new()
        {
            Min = double.NaN,
            Max = double.NaN,
            MinRow = -1,
            MaxRow = -1,
        };

        internal double Min;
        internal double Max;
        internal long MinRow;
        internal long MaxRow;
    }
}

/// <summary>
/// The pool's work of <see cref="CategoryExtremes"/> over a Y column of one element type (design §5.5.3 "なめ方", Issue #798
/// Decision 7): a job for each part, as <see cref="CategoryParts.Count"/> says, each taking the next chunk of the layer's
/// run while one is left and adding it into its own part, and the parts joined by the job that ends last.
/// </summary>
internal sealed class CategoryExtremesWork<T> : PoolWork
    where T : unmanaged, INumber<T>
{
    private readonly PlotWorkerPool _pool;
    private readonly CategoricalColumn _x;
    private readonly Column<T> _y;
    private readonly CategoryExtremes _result;
    private readonly RowRange _rows;
    private readonly int _endChunk;
    private readonly AlignedCells<CategoryExtremes.Cell>?[] _parts;
    private int _next;
    private int _chunk;
    private int _remaining;
    private WorkFault _fault;

    /// <summary>Initializes a new instance of the <see cref="CategoryExtremesWork{T}"/> class.</summary>
    /// <param name="pool">The pool.</param>
    /// <param name="x">The categories.</param>
    /// <param name="y">The values.</param>
    /// <param name="result">The extremes the pass fills.</param>
    /// <param name="rows">The layer's run of rows.</param>
    /// <param name="parts">The number of parts, or <see langword="null"/> for <see cref="CategoryParts.Count"/>'s: tests choose it.</param>
    internal CategoryExtremesWork(PlotWorkerPool pool, CategoricalColumn x, Column<T> y, CategoryExtremes result, RowRange rows, int? parts = null)
    {
        (_pool, _x, _y, _result, _rows) = (pool, x, y, result, rows);
        (_chunk, _endChunk) = StatWork.ChunksOf(y, rows);
        var count = parts ?? CategoryParts.Count(x.CategoryCount, CategoryExtremes.Cell.Bytes, _endChunk - _chunk, pool.ThreadCount);
        _parts = new AlignedCells<CategoryExtremes.Cell>?[Math.Max(count, 1)];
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

        var part = new AlignedCells<CategoryExtremes.Cell>(_x.CategoryCount, CategoryExtremes.Cell.Empty);
        Volatile.Write(ref _parts[index], part);
        var cells = part.Span;
        for (; at < _endChunk; at = Interlocked.Increment(ref _chunk) - 1)
        {
            var (lo, hi) = StatWork.PartOf(_y, at, _rows);
            var codes = _x.GetCodes(at);
            var values = _y.GetChunk(at);
            var start = (long)at << Column.ChunkShift;
            for (var i = lo; i < hi; i++)
            {
                var code = codes[i];
                var value = double.CreateTruncating(values[i]);
                if (code < 0 || double.IsNaN(value))
                {
                    continue;
                }

                // A job takes its chunks in order, so the rows go up within a part: a strict comparison keeps the first of
                // equal values.
                ref var cell = ref cells[code];
                if (double.IsNaN(cell.Min) || value < cell.Min)
                {
                    (cell.Min, cell.MinRow) = (value, start + i);
                }

                if (double.IsNaN(cell.Max) || value > cell.Max)
                {
                    (cell.Max, cell.MaxRow) = (value, start + i);
                }
            }
        }
    }

    // The last job: folds the parts that were made, frees them, and ends the pass.
    private void Join()
    {
        _pool.Unregister(this);
        var joining = TimeProvider.System.GetTimestamp();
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

        _result.JoinTicks = TimeProvider.System.GetTimestamp() - joining;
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
