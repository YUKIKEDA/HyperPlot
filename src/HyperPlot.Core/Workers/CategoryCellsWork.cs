using System.Numerics;
using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// The four points of each category of a line or a step over a categorical x (design §5.5.3 "カテゴリの x の line と step",
/// row R3e1, Issue #504 Decision 9): of the category's rows in row order, the first and the last row with their y, and the
/// least and the greatest y that is not NaN with their rows, the M4 tuple of the category. Made by the workers from one pass
/// over the categories' numbers and the Y column, in parts as row G7b's extremes (Issue #798 Decision 7), for the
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

    /// <summary>Gets the task that ends when every part is in, or faults with the first exception of a job.</summary>
    internal Task Completion => Source.Task;

    internal TaskCompletionSource Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Gets or sets the time the last job took to join the parts and free them, in ticks of <see cref="TimeProvider.System"/>:
    /// the second term of the pass's O(N + parts × cells), which design §9 times apart. Measurements only.
    /// </summary>
    internal long JoinTicks { get; set; }

    /// <summary>
    /// Folds a part into the whole: the earlier first row and the later last row stay, extremes join by min and
    /// max, and of two equal extremes the earlier row stays, so that the whole does not depend on the parts, the chunks they took, or their order.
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

    /// <summary>A category's four rows and their y in a part: 64 B, one cache line (design §5.5.3 "なめ方").</summary>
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
/// Decision 7): a job for each part, as <see cref="CategoryParts.Count"/> says, each taking the next chunk of the layer's
/// run while one is left and adding it into its own part, and the parts joined by the job that ends last.
/// </summary>
internal sealed class CategoryCellsWork<T> : PoolWork
    where T : unmanaged, INumber<T>
{
    private readonly PlotWorkerPool _pool;
    private readonly CategoricalColumn _x;
    private readonly Column<T> _y;
    private readonly CategoryCells _result;
    private readonly RowRange _rows;
    private readonly int _endChunk;
    private readonly AlignedCells<CategoryCells.Cell>?[] _parts;
    private int _next;
    private int _chunk;
    private int _remaining;
    private WorkFault _fault;

    /// <summary>Initializes a new instance of the <see cref="CategoryCellsWork{T}"/> class.</summary>
    /// <param name="pool">The pool.</param>
    /// <param name="x">The categories.</param>
    /// <param name="y">The values.</param>
    /// <param name="result">The cells the pass fills.</param>
    /// <param name="rows">The layer's run of rows.</param>
    /// <param name="parts">The number of parts, or <see langword="null"/> for <see cref="CategoryParts.Count"/>'s: tests choose it.</param>
    internal CategoryCellsWork(PlotWorkerPool pool, CategoricalColumn x, Column<T> y, CategoryCells result, RowRange rows, int? parts = null)
    {
        (_pool, _x, _y, _result, _rows) = (pool, x, y, result, rows);
        (_chunk, _endChunk) = StatWork.ChunksOf(y, rows);
        var count = parts ?? CategoryParts.Count(x.CategoryCount, CategoryCells.Cell.Bytes, _endChunk - _chunk, pool.ThreadCount);
        _parts = new AlignedCells<CategoryCells.Cell>?[Math.Max(count, 1)];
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

        var part = new AlignedCells<CategoryCells.Cell>(_x.CategoryCount, CategoryCells.Cell.Empty);
        Volatile.Write(ref _parts[index], part);
        var cells = part.Span;
        for (; at < _endChunk; at = Interlocked.Increment(ref _chunk) - 1)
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

                // A job takes its chunks in order, so the rows go up within a part: the first row is set once, the last each
                // time, and a strict comparison keeps the first of equal extremes. The cell is one cache line.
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
