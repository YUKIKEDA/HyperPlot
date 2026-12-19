using System.Buffers;
using System.Numerics;

namespace HyperPlot;

/// <summary>
/// The four points of each category of a line or a step over a categorical x (design §5.5.3 "カテゴリの x の line と step",
/// row R3e1, Issue #504 Decision 9): of the category's rows in row order, the first and the last row with their y, and the
/// least and the greatest y that is not NaN with their rows, the M4 tuple of the category. Made by the workers from one pass
/// over the categories' numbers and the Y column, a chunk a turn, for the Y column's version it was started at. A row whose
/// number is −1 belongs to no category. A category with no row keeps −1 for every row and NaN for every value; one whose rows
/// are all NaN keeps its first and last rows with NaN, and no least or greatest. Of two equal extremes the earlier row stays.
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

    /// <summary>Gets the task that ends when every chunk is in, or faults with the first chunk's exception.</summary>
    internal Task Completion => Source.Task;

    internal TaskCompletionSource Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Folds a chunk's cells into the whole, under a lock: the earlier first row and the later last row stay, extremes join by
    /// min and max, and of two equal extremes the earlier row stays, whatever order the chunks come in.
    /// </summary>
    internal void Merge(in Part part)
    {
        lock (FirstRow)
        {
            for (var c = 0; c < part.FirstRow.Length; c++)
            {
                if (part.FirstRow[c] < 0)
                {
                    continue;
                }

                if (FirstRow[c] < 0 || part.FirstRow[c] < FirstRow[c])
                {
                    (FirstRow[c], First[c]) = (part.FirstRow[c], part.First[c]);
                }

                if (part.LastRow[c] > LastRow[c])
                {
                    (LastRow[c], Last[c]) = (part.LastRow[c], part.Last[c]);
                }

                var (min, max) = (part.Min[c], part.Max[c]);
                if (double.IsNaN(min))
                {
                    continue;
                }

                if (double.IsNaN(Min[c]) || min < Min[c] || (min == Min[c] && part.MinRow[c] < MinRow[c]))
                {
                    (Min[c], MinRow[c]) = (min, part.MinRow[c]);
                }

                if (double.IsNaN(Max[c]) || max > Max[c] || (max == Max[c] && part.MaxRow[c] < MaxRow[c]))
                {
                    (Max[c], MaxRow[c]) = (max, part.MaxRow[c]);
                }
            }
        }
    }

    /// <summary>One chunk's cells, in spans of the category count over buffers the chunk's work rents.</summary>
    internal readonly ref struct Part(
        Span<long> firstRow,
        Span<long> lastRow,
        Span<long> minRow,
        Span<long> maxRow,
        Span<double> first,
        Span<double> last,
        Span<double> min,
        Span<double> max
    )
    {
        public Span<long> FirstRow { get; } = firstRow;

        public Span<long> LastRow { get; } = lastRow;

        public Span<long> MinRow { get; } = minRow;

        public Span<long> MaxRow { get; } = maxRow;

        public Span<double> First { get; } = first;

        public Span<double> Last { get; } = last;

        public Span<double> Min { get; } = min;

        public Span<double> Max { get; } = max;
    }
}

/// <summary>The pool's work of <see cref="CategoryCells"/> over a Y column of one element type.</summary>
internal sealed class CategoryCellsWork<T> : PoolWork
    where T : unmanaged, INumber<T>
{
    private readonly PlotWorkerPool _pool;
    private readonly CategoricalColumn _x;
    private readonly Column<T> _y;
    private readonly CategoryCells _result;
    private readonly RowRange _rows;
    private int _next;
    private int _remaining;

    internal CategoryCellsWork(PlotWorkerPool pool, CategoricalColumn x, Column<T> y, CategoryCells result, RowRange rows)
    {
        (_pool, _x, _y, _result, _rows) = (pool, x, y, result, rows);
        _remaining = y.ChunkCount;
    }

    internal override void OnPoolDisposed() => _result.Source.TrySetException(new ObjectDisposedException(nameof(PlotWorkerPool)));

    private protected override int TryTake(bool requestedOnly)
    {
        if (requestedOnly)
        {
            return -1;
        }

        var chunk = Interlocked.Increment(ref _next) - 1;
        return chunk < _y.ChunkCount ? chunk : -1;
    }

    private protected override void Build(int chunk)
    {
        var count = _x.CategoryCount;
        var rows = ArrayPool<long>.Shared.Rent(4 * count);
        var values = ArrayPool<double>.Shared.Rent(4 * count);
        try
        {
            var part = new CategoryCells.Part(
                rows.AsSpan(0, count),
                rows.AsSpan(count, count),
                rows.AsSpan(2 * count, count),
                rows.AsSpan(3 * count, count),
                values.AsSpan(0, count),
                values.AsSpan(count, count),
                values.AsSpan(2 * count, count),
                values.AsSpan(3 * count, count)
            );
            rows.AsSpan(0, 4 * count).Fill(-1);
            values.AsSpan(0, 4 * count).Fill(double.NaN);
            var codes = _x.GetCodes(chunk);
            var ys = _y.GetChunk(chunk);

            // The rows of the chunk inside the layer's run (row G7c): all of them unless split by color.
            var start = (long)chunk << Column.ChunkShift;
            var (from, to) = ((int)Math.Clamp(_rows.Start - start, 0, ys.Length), (int)Math.Clamp(_rows.EndIn(_y.Length) - start, 0, ys.Length));
            for (var i = from; i < to; i++)
            {
                var code = codes[i];
                if (code < 0)
                {
                    continue;
                }

                // The rows go up within a chunk: the first row is set once, the last each time, and a strict comparison keeps
                // the first of equal extremes.
                var (row, value) = (start + i, double.CreateTruncating(ys[i]));
                if (part.FirstRow[code] < 0)
                {
                    (part.FirstRow[code], part.First[code]) = (row, value);
                }

                (part.LastRow[code], part.Last[code]) = (row, value);
                if (double.IsNaN(value))
                {
                    continue;
                }

                if (double.IsNaN(part.Min[code]) || value < part.Min[code])
                {
                    (part.Min[code], part.MinRow[code]) = (value, row);
                }

                if (double.IsNaN(part.Max[code]) || value > part.Max[code])
                {
                    (part.Max[code], part.MaxRow[code]) = (value, row);
                }
            }

            _result.Merge(part);
        }
        catch (Exception exception)
        {
            _result.Source.TrySetException(exception);
        }
        finally
        {
            ArrayPool<long>.Shared.Return(rows);
            ArrayPool<double>.Shared.Return(values);
        }

        if (Interlocked.Decrement(ref _remaining) == 0)
        {
            _pool.Unregister(this);
            _result.Source.TrySetResult();
        }
    }
}
