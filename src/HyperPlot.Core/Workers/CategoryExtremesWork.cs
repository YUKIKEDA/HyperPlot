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

    /// <summary>Gets the task that ends when every group is in, or faults with the first group's exception.</summary>
    internal Task Completion => Source.Task;

    internal TaskCompletionSource Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Folds a group's part into the whole: extremes join by min and max, and of two equal ones the earlier row stays, so
    /// that the whole does not depend on the groups or their order.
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
    /// A category's least and greatest y and their rows in a group's part: 32 B, two to a cache line (design §5.5.3 "なめ方").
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
/// Decision 1): the chunks of the layer's run in a fixed number of groups, a group a job that writes its own part, and the
/// parts joined in their order by the job that ends last.
/// </summary>
internal sealed class CategoryExtremesWork<T> : PoolWork
    where T : unmanaged, INumber<T>
{
    private readonly PlotWorkerPool _pool;
    private readonly CategoricalColumn _x;
    private readonly Column<T> _y;
    private readonly CategoryExtremes _result;
    private readonly RowRange _rows;
    private readonly int _firstChunk;
    private readonly int _endChunk;
    private readonly AlignedCells<CategoryExtremes.Cell>?[] _parts;
    private int _next;
    private int _remaining;

    /// <summary>Initializes a new instance of the <see cref="CategoryExtremesWork{T}"/> class.</summary>
    /// <param name="pool">The pool.</param>
    /// <param name="x">The categories.</param>
    /// <param name="y">The values.</param>
    /// <param name="result">The extremes the pass fills.</param>
    /// <param name="rows">The layer's run of rows.</param>
    /// <param name="groups">The number of groups, or <see langword="null"/> for <see cref="CategoryGroups.Count"/>'s: tests choose it.</param>
    internal CategoryExtremesWork(PlotWorkerPool pool, CategoricalColumn x, Column<T> y, CategoryExtremes result, RowRange rows, int? groups = null)
    {
        (_pool, _x, _y, _result, _rows) = (pool, x, y, result, rows);
        (_firstChunk, _endChunk) = StatWork.ChunksOf(y, rows);
        var count = groups ?? CategoryGroups.Count(x.CategoryCount, CategoryExtremes.Cell.Bytes, _endChunk - _firstChunk, pool.ThreadCount);
        _parts = new AlignedCells<CategoryExtremes.Cell>?[Math.Max(count, 1)];
        _remaining = _parts.Length;
    }

    /// <summary>Gets the number of groups the pass has.</summary>
    internal int Groups => _parts.Length;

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

        var group = Interlocked.Increment(ref _next) - 1;
        return group < _parts.Length ? group : -1;
    }

    // A job of this work is a group of chunks, not a chunk.
    private protected override void Build(int chunk)
    {
        var group = chunk;
        try
        {
            var part = new AlignedCells<CategoryExtremes.Cell>(_x.CategoryCount, CategoryExtremes.Cell.Empty);
            Volatile.Write(ref _parts[group], part);
            var cells = part.Span;
            var (first, end) = CategoryGroups.Chunks(group, _parts.Length, _firstChunk, _endChunk);
            for (var at = first; at < end; at++)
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

                    // The rows go up within a group: a strict comparison keeps the first of equal values.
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
        catch (Exception exception)
        {
            _result.Source.TrySetException(exception);
        }

        if (Interlocked.Decrement(ref _remaining) == 0)
        {
            Join();
        }
    }

    // The last job: folds the parts in their order, frees them, and ends the pass.
    private void Join()
    {
        _pool.Unregister(this);
        try
        {
            if (!_result.Completion.IsFaulted)
            {
                foreach (var part in _parts)
                {
                    _result.Merge(part!.Span);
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
