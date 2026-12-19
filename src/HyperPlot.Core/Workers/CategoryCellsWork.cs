using System.Numerics;
using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// The four points of each category of a line or a step over a categorical x (design §5.5.3 "カテゴリの x の line と step",
/// row R3e1, Issue #504 Decision 9): of the category's rows in row order, the first and the last row with their y, and the
/// least and the greatest y that is not NaN with their rows, the M4 tuple of the category. Made by the workers from one pass
/// over the categories' numbers and the Y column, in groups of chunks as row G7b's extremes (Issue #798 Decision 1), for the
/// Y column's version it was started at. A row whose number is −1 belongs to no category. A category with no row keeps −1
/// for every row and NaN for every value; one whose rows are all NaN keeps its first and last rows with NaN, and no least or
/// greatest. Of two equal extremes the earlier row stays.
/// </summary>
internal sealed class CategoryCells
{
    internal CategoryCells(int categories, long version)
    {
        FirstRow = new long[categories];
        LastRow = new long[categories];
        MinRow = new long[categories];
        MaxRow = new long[categories];
        First = new double[categories];
        Last = new double[categories];
        Min = new double[categories];
        Max = new double[categories];
        FirstRow.AsSpan().Fill(-1);
        LastRow.AsSpan().Fill(-1);
        MinRow.AsSpan().Fill(-1);
        MaxRow.AsSpan().Fill(-1);
        First.AsSpan().Fill(double.NaN);
        Last.AsSpan().Fill(double.NaN);
        Min.AsSpan().Fill(double.NaN);
        Max.AsSpan().Fill(double.NaN);
        Version = version;
    }

    /// <summary>Gets the first row of each category, by number, or −1.</summary>
    internal long[] FirstRow { get; }

    /// <summary>Gets the last row of each category, or −1.</summary>
    internal long[] LastRow { get; }

    /// <summary>Gets the row of each category's least y, or −1.</summary>
    internal long[] MinRow { get; }

    /// <summary>Gets the row of each category's greatest y, or −1.</summary>
    internal long[] MaxRow { get; }

    /// <summary>Gets the y of each category's first row: NaN when the row's y is NaN or there is no row.</summary>
    internal double[] First { get; }

    /// <summary>Gets the y of each category's last row.</summary>
    internal double[] Last { get; }

    /// <summary>Gets the least y of each category that is not NaN, or NaN.</summary>
    internal double[] Min { get; }

    /// <summary>Gets the greatest y of each category that is not NaN, or NaN.</summary>
    internal double[] Max { get; }

    /// <summary>Gets the Y column's version the pass read.</summary>
    internal long Version { get; }

    /// <summary>Gets the task that ends when every group is in, or faults with the first group's exception.</summary>
    internal Task Completion => Source.Task;

    internal TaskCompletionSource Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Folds a group's part into the whole: the earlier first row and the later last row stay, extremes join by min and
    /// max, and of two equal extremes the earlier row stays, so that the whole does not depend on the groups or their order.
    /// </summary>
    internal void Merge(ReadOnlySpan<Cell> part)
    {
        for (var c = 0; c < part.Length; c++)
        {
            ref readonly var cell = ref part[c];
            if (cell.FirstRow < 0)
            {
                continue;
            }

            if (FirstRow[c] < 0 || cell.FirstRow < FirstRow[c])
            {
                (FirstRow[c], First[c]) = (cell.FirstRow, cell.First);
            }

            if (cell.LastRow > LastRow[c])
            {
                (LastRow[c], Last[c]) = (cell.LastRow, cell.Last);
            }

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

    /// <summary>A category's four rows and their y in a group's part: 64 B, one cache line (design §5.5.3 "なめ方").</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Cell
    {
        /// <summary>The bytes of a cell, written out so that safe code reads it; a test checks it against the layout.</summary>
        internal const int Bytes = 64;

        /// <summary>A cell with no row: −1 for every row, NaN for every value.</summary>
        internal static readonly Cell Empty = new()
        {
            FirstRow = -1,
            LastRow = -1,
            MinRow = -1,
            MaxRow = -1,
            First = double.NaN,
            Last = double.NaN,
            Min = double.NaN,
            Max = double.NaN,
        };

        internal long FirstRow;
        internal long LastRow;
        internal long MinRow;
        internal long MaxRow;
        internal double First;
        internal double Last;
        internal double Min;
        internal double Max;
    }
}

/// <summary>
/// The pool's work of <see cref="CategoryCells"/> over a Y column of one element type (design §5.5.3 "なめ方", Issue #798
/// Decision 1): the chunks of the layer's run in a fixed number of groups, a group a job that writes its own part, and the
/// parts joined in their order by the job that ends last.
/// </summary>
internal sealed class CategoryCellsWork<T> : PoolWork
    where T : unmanaged, INumber<T>
{
    private readonly PlotWorkerPool _pool;
    private readonly CategoricalColumn _x;
    private readonly Column<T> _y;
    private readonly CategoryCells _result;
    private readonly RowRange _rows;
    private readonly int _firstChunk;
    private readonly int _endChunk;
    private readonly AlignedCells<CategoryCells.Cell>?[] _parts;
    private int _next;
    private int _remaining;

    /// <summary>Initializes a new instance of the <see cref="CategoryCellsWork{T}"/> class.</summary>
    /// <param name="pool">The pool.</param>
    /// <param name="x">The categories.</param>
    /// <param name="y">The values.</param>
    /// <param name="result">The cells the pass fills.</param>
    /// <param name="rows">The layer's run of rows.</param>
    /// <param name="groups">The number of groups, or <see langword="null"/> for <see cref="CategoryGroups.Count"/>'s: tests choose it.</param>
    internal CategoryCellsWork(PlotWorkerPool pool, CategoricalColumn x, Column<T> y, CategoryCells result, RowRange rows, int? groups = null)
    {
        (_pool, _x, _y, _result, _rows) = (pool, x, y, result, rows);
        (_firstChunk, _endChunk) = StatWork.ChunksOf(y, rows);
        var count = groups ?? CategoryGroups.Count(x.CategoryCount, CategoryCells.Cell.Bytes, _endChunk - _firstChunk, pool.ThreadCount);
        _parts = new AlignedCells<CategoryCells.Cell>?[Math.Max(count, 1)];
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
            var part = new AlignedCells<CategoryCells.Cell>(_x.CategoryCount, CategoryCells.Cell.Empty);
            Volatile.Write(ref _parts[group], part);
            var cells = part.Span;
            var (first, end) = CategoryGroups.Chunks(group, _parts.Length, _firstChunk, _endChunk);
            for (var at = first; at < end; at++)
            {
                var (lo, hi) = StatWork.PartOf(_y, at, _rows);
                var codes = _x.GetCodes(at);
                var ys = _y.GetChunk(at);
                var start = (long)at << Column.ChunkShift;
                for (var i = lo; i < hi; i++)
                {
                    var code = codes[i];
                    if (code < 0)
                    {
                        continue;
                    }

                    // The rows go up within a group: the first row is set once, the last each time, and a strict comparison
                    // keeps the first of equal extremes. The cell is one cache line.
                    var (row, value) = (start + i, double.CreateTruncating(ys[i]));
                    ref var cell = ref cells[code];
                    if (cell.FirstRow < 0)
                    {
                        (cell.FirstRow, cell.First) = (row, value);
                    }

                    (cell.LastRow, cell.Last) = (row, value);
                    if (double.IsNaN(value))
                    {
                        continue;
                    }

                    if (double.IsNaN(cell.Min) || value < cell.Min)
                    {
                        (cell.Min, cell.MinRow) = (value, row);
                    }

                    if (double.IsNaN(cell.Max) || value > cell.Max)
                    {
                        (cell.Max, cell.MaxRow) = (value, row);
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
