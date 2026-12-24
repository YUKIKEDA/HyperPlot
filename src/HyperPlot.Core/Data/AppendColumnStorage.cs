using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>What a table that grows does with a stored column, without its element type (design §3.5).</summary>
internal interface IAppendStorage : IDisposable
{
    /// <summary>Makes room for rows up to a count: the only step of an append that allocates, before any row is written.</summary>
    /// <param name="rows">The rows appended ever that the column shall hold the newest of, or all.</param>
    void Reserve(long rows);

    /// <summary>Takes a chunk's memory back, which no reader holds (<see cref="KeptRows.TryFree"/>), for a chunk to come or to free it.</summary>
    /// <param name="chunk">The chunk.</param>
    void Free(int chunk);

    /// <summary>Forgets what an append that was not committed wrote past the committed rows.</summary>
    /// <param name="committed">The committed rows.</param>
    void Rollback(long committed);
}

/// <summary>
/// The values, the statistics, and the LOD buckets of a column that grows at its end (design §3.5). One thread at a time
/// writes, past the committed rows; any number of threads read below the count each of them read, and wait for nothing.
/// </summary>
/// <remarks>
/// <para>
/// A bucket is written once, by the append that fills it, before the count that covers it is published; a reader takes only
/// buckets that lie whole below its own count, and the raw values for the rest, fewer than 64. So nothing a reader looks at
/// is written again, and a read needs no check like a pyramid's sequence (§3.3).
/// </para>
/// <para>
/// A chunk's memory is made whole when its first row is reserved and does not move. The list of chunks is copied when it
/// changes; a reader keeps the list it took, whose chunks are the same.
/// </para>
/// <para>
/// A table that drops rows takes the memory of a chunk no reader holds and gives it to the next one (<see cref="KeptRows"/>).
/// The object of a chunk stays with its rows: without memory it throws, and never shows another chunk's rows.
/// </para>
/// </remarks>
internal sealed unsafe class AppendColumnStorage<T>(KeptRows? kept = null) : ColumnStorage<T>, IAppendStorage
    where T : unmanaged, INumber<T>
{
    /// <summary>The layout of every chunk's block: a whole chunk's, whatever rows it holds.</summary>
    internal static readonly PyramidLayout Layout = new(Column.ChunkLength, sizeof(T));

    /// <summary>What <see cref="Chunk.Disorder"/> holds while the chunk's values are non-decreasing with no NaN.</summary>
    private const int Ordered = int.MaxValue;

    /// <summary>
    /// The rows copied and aggregated at a time: a multiple of the bucket of sums, small enough that the values are still in
    /// the L1 or L2 cache when their buckets are made.
    /// </summary>
    private const int PieceRows = 8_192;

    // The chunks with memory, in ascending order. Every reader's count covers only chunks that were added before it.
    private Chunk[] _chunks = [];

    // The first row that breaks the column's order, or long.MaxValue. Written before the count that covers the row, so a
    // reader compares it with its own count. Of a table that drops rows, the last one, or -1: the first is dropped some day.
    private long _disorder = kept is null ? long.MaxValue : -1;

    // The last row that breaks the order among the committed ones, while an append is open.
    private long _committedDisorder = -1;

    // The first row the open append writes: the ones before it are dropped when it commits, and their chunks have no memory.
    private long _writeFrom;

    // The memory of a freed chunk, for the next one.
    private Memory _spare;

    /// <inheritdoc />
    public override ColumnStorageKind Kind => ColumnStorageKind.Native;

    /// <summary>Gets the number of chunks that native memory is allocated for, the spare one included. Tests only.</summary>
    public int ChunksAllocated => Volatile.Read(ref _chunks).Length + (_spare.Values == 0 ? 0 : 1);

    /// <inheritdoc />
    public override ReadOnlySpan<T> GetChunk(int chunkIndex, int length)
    {
        // The column computed length from a count of rows that was published after this chunk's block, of a whole chunk's
        // length, was allocated. The block lives until Dispose, which the table's contract keeps from running beside a read.
        return new ReadOnlySpan<T>((void*)ChunkAt(chunkIndex).Values, length);
    }

    /// <summary>Returns the block of a chunk's buckets; only the buckets whole below the reader's count hold values.</summary>
    public nint BlockOf(int chunkIndex) => ChunkAt(chunkIndex).Buckets;

    /// <summary>Returns whether the rows below a count are non-decreasing with no NaN. Reads one field. Only for a table that keeps every row.</summary>
    public bool IsNonDecreasing(long rows) => Volatile.Read(ref _disorder) >= rows;

    /// <summary>
    /// Returns whether the rows [start, end), all below the reader's count, are non-decreasing with no NaN, in a table that
    /// drops rows. Reads one value while the last break lies at or before the first row or inside the rows; a break that the
    /// writer has written past them hides the ones before it, and then the chunks that have one are passed over.
    /// </summary>
    public bool IsNonDecreasing(long start, long end)
    {
        if (start >= end)
        {
            return true;
        }

        // A NaN at the first row breaks no order between two rows, but it is one in itself.
        if (T.IsNaN(ValueAt(start)))
        {
            return false;
        }

        // Every break below the reader's count was written before the count was published.
        var last = Volatile.Read(ref _disorder);
        if (last < end)
        {
            return last <= start;
        }

        for (var from = start; from < end; )
        {
            var index = (int)(from >> Column.ChunkShift);
            var first = (long)index << Column.ChunkShift;
            var stop = Math.Min(end, first + Column.ChunkLength);
            var chunk = ChunkAt(index);
            if (from > start && !(ValueAt(from - 1) <= ValueAt(from)))
            {
                return false;
            }

            var disorder = chunk.Disorder;
            if (disorder < stop - first)
            {
                // Its first break lies inside the rows, or before them with others after it.
                if (disorder > from - first)
                {
                    return false;
                }

                // The block holds the chunk's values up to the reader's count, and the reader holds the chunk.
                if (!ChunkStatsKernel.IsNonDecreasing(new ReadOnlySpan<T>((void*)chunk.Values, (int)(stop - first))[(int)(from - first)..]))
                {
                    return false;
                }
            }

            from = stop;
        }

        return true;
    }

    /// <summary>Returns the statistics of a chunk's rows [from, to): from its buckets when they start with the chunk, else by one pass.</summary>
    public ChunkStats<T> StatsOf(int chunkIndex, int from, int to) =>
        // The block holds the chunk's values up to the reader's count.
        from == 0
            ? StatsOf(chunkIndex, to)
            : ChunkStatsKernel.Compute(new ReadOnlySpan<T>((void*)ChunkAt(chunkIndex).Values, to)[from..]);

    /// <summary>Returns the statistics of a chunk's first <paramref name="length"/> values: stored for a whole chunk, else from its buckets and at most 4,095 values.</summary>
    public ChunkStats<T> StatsOf(int chunkIndex, int length)
    {
        var chunk = ChunkAt(chunkIndex);
        return length == Column.ChunkLength ? chunk.Stats : chunk.StatsBelow(length);
    }

    /// <summary>Returns the statistics of the column's first <paramref name="rows"/> values, whatever their number: the chunks before the last are one stored value.</summary>
    public ChunkStats<T> TotalStats(long rows)
    {
        if (rows == 0)
        {
            return ChunkStats<T>.Empty;
        }

        var last = (int)((rows - 1) >> Column.ChunkShift);
        var stats = StatsOf(last, (int)(rows - ((long)last << Column.ChunkShift)));
        return last == 0 ? stats : ChunkStats<T>.Combine(ChunkAt(last - 1).Total, stats);
    }

    /// <summary>Returns the least and the greatest of the column's first <paramref name="rows"/> values that are not NaN; false when there is none.</summary>
    public bool TryGetRange(long rows, out T min, out T max)
    {
        (min, max) = (default, default);
        if (rows == 0)
        {
            return false;
        }

        var last = (int)((rows - 1) >> Column.ChunkShift);
        var length = (int)(rows - ((long)last << Column.ChunkShift));
        var found = ChunkAt(last).ExtremesBelow(length, out min, out max) > 0;
        if (last > 0 && ChunkAt(last - 1).Total is { Count: > 0 } before)
        {
            (min, max) = found ? (T.Min(min, before.Min), T.Max(max, before.Max)) : (before.Min, before.Max);
            found = true;
        }

        return found;
    }

    /// <summary>
    /// Returns the least and the greatest of the values of the rows [start, end) that are not NaN, all below the reader's count;
    /// false when there is none. Reads buckets, not the run's rows: a frame asks for the latest rows (design §6.2 "追従").
    /// </summary>
    public bool TryGetRange(long start, long end, out T min, out T max)
    {
        (min, max) = (default, default);
        var found = false;
        while (start < end)
        {
            var index = (int)(start >> Column.ChunkShift);
            var first = (long)index << Column.ChunkShift;
            var stop = Math.Min(end, first + Column.ChunkLength);
            var chunk = ChunkAt(index);
            T low,
                high;
            long count;
            if (stop - start == Column.ChunkLength)
            {
                var stats = chunk.Stats;
                (low, high, count) = (stats.Min, stats.Max, stats.Count);
            }
            else
            {
                count = chunk.Extremes((int)(start - first), (int)(stop - first), out low, out high);
            }

            if (count > 0)
            {
                (min, max) = found ? (T.Min(min, low), T.Max(max, high)) : (low, high);
                found = true;
            }

            start = stop;
        }

        return found;
    }

    /// <inheritdoc />
    public void Reserve(long rows)
    {
        var low = kept is null ? 0 : kept.ChunksOf(rows).Low;
        var needed = (int)((rows + Column.ChunkLength - 1) >> Column.ChunkShift);
        (_writeFrom, _committedDisorder) = ((long)low << Column.ChunkShift, _disorder);
        for (var index = _chunks.Length == 0 ? low : Math.Max(low, _chunks[^1].Index + 1); index < needed; index++)
        {
            // The chunk is one that no reader's count covers yet.
            var memory = _spare.Values == 0 ? Memory.Allocate() : _spare;
            _spare = default;
            Volatile.Write(ref _chunks, [.. _chunks, new Chunk(index, memory)]);
        }
    }

    /// <summary>
    /// Writes values from a row on and makes the buckets they fill. The table's writer calls it, for rows past the
    /// committed ones that <see cref="Reserve"/> made room for.
    /// </summary>
    public void Write(long start, ReadOnlySpan<T> values)
    {
        if (start < _writeFrom)
        {
            values = values[(int)(_writeFrom - start)..];
            start = _writeFrom;
        }

        while (!values.IsEmpty)
        {
            var index = (int)(start >> Column.ChunkShift);
            var at = (int)(start & (Column.ChunkLength - 1));
            var count = Math.Min(values.Length, PieceRows - (at & (PieceRows - 1)));
            var chunk = _chunks[ChunkList.Find(_chunks, index)];

            // The piece ends inside the chunk: its length is a multiple of the piece's.
            values[..count].CopyTo(new Span<T>((void*)chunk.Values, Column.ChunkLength)[at..]);
            chunk.Aggregate(at, at + count);
            CheckOrder(chunk, at, at + count);
            if (at + count == Column.ChunkLength)
            {
                chunk.Stats = chunk.StatsBelow(Column.ChunkLength);
                if (kept is null)
                {
                    chunk.Total = index == 0 ? chunk.Stats : ChunkStats<T>.Combine(_chunks[index - 1].Total, chunk.Stats);
                }
            }

            values = values[count..];
            start += count;
        }
    }

    /// <inheritdoc />
    public void Rollback(long committed)
    {
        if (_disorder >= committed)
        {
            Volatile.Write(ref _disorder, kept is null ? long.MaxValue : _committedDisorder);
        }

        while (kept is not null && _chunks.Length > 0 && (long)_chunks[^1].Index << Column.ChunkShift >= committed)
        {
            // The next append may need other chunks than this one did.
            Free(_chunks[^1].Index);
        }

        for (var at = _chunks.Length - 1; at >= 0 && ((long)_chunks[at].Index + 1) << Column.ChunkShift > committed; at--)
        {
            if (((long)_chunks[at].Index << Column.ChunkShift) + _chunks[at].Disorder >= committed)
            {
                _chunks[at].Disorder = Ordered;
            }
        }
    }

    /// <inheritdoc />
    public void Free(int chunk)
    {
        var at = ChunkList.Find(_chunks, chunk);
        if (at < 0)
        {
            // An append that failed to reserve gave the chunk back already.
            return;
        }

        var memory = _chunks[at].Take();
        Volatile.Write(ref _chunks, ChunkList.Without(_chunks, at));
        if (_spare.Values == 0)
        {
            _spare = memory;
        }
        else
        {
            memory.Free();
        }
    }

    /// <summary>Frees every chunk's memory. The table calls it, not beside an append or a read.</summary>
    public override void Dispose()
    {
        foreach (var chunk in _chunks)
        {
            chunk.Take().Free();
        }

        _spare.Free();
        _spare = default;
    }

    /// <summary>
    /// Finds the first of the rows [from, to) of a chunk that breaks the order, once a chunk, and the column's first, once, or
    /// its last when the table drops rows.
    /// </summary>
    private void CheckOrder(Chunk chunk, int from, int to)
    {
        var values = new ReadOnlySpan<T>((void*)chunk.Values, to);
        var disorder = chunk.Disorder;
        if (disorder == Ordered)
        {
            var row = FirstDisorder(values, from);
            if (row < to)
            {
                chunk.Disorder = disorder = row;
            }
        }

        if (kept is null && _disorder != long.MaxValue)
        {
            return;
        }

        // The chunk before has no memory when the open append drops its rows: then this row is the first one kept, or lies
        // before it, and breaks nothing.
        var start = (long)chunk.Index << Column.ChunkShift;
        var before = from == 0 ? ChunkList.Find(_chunks, chunk.Index - 1) : -1;
        var breaks = before >= 0 && !(new ReadOnlySpan<T>((void*)_chunks[before].Values, Column.ChunkLength)[^1] <= values[0]);
        if (kept is not null)
        {
            var last = disorder == Ordered ? -1 : LastDisorder(values, from);
            if (last >= 0 || breaks)
            {
                Volatile.Write(ref _disorder, start + Math.Max(last, 0));
            }
        }
        else if (breaks)
        {
            Volatile.Write(ref _disorder, start);
        }
        else if (disorder != Ordered)
        {
            Volatile.Write(ref _disorder, start + disorder);
        }
    }

    /// <summary>Returns the last index from <paramref name="from"/> on whose value is NaN or below the one before it, or -1.</summary>
    private static int LastDisorder(ReadOnlySpan<T> values, int from)
    {
        var first = Math.Max(from, 1);
        if (first < values.Length && !ChunkStatsKernel.IsNonDecreasing(values[(first - 1)..]))
        {
            for (var i = values.Length - 1; i >= first; i--)
            {
                if (!(values[i - 1] <= values[i]))
                {
                    return i;
                }
            }
        }

        return from == 0 && T.IsNaN(values[0]) ? 0 : -1;
    }

    /// <summary>Returns the first index from <paramref name="from"/> on whose value is NaN or below the one before it, or the length.</summary>
    private static int FirstDisorder(ReadOnlySpan<T> values, int from)
    {
        if (from == 0 && T.IsNaN(values[0]))
        {
            return 0;
        }

        var first = Math.Max(from, 1);
        if (ChunkStatsKernel.IsNonDecreasing(values[(first - 1)..]))
        {
            return values.Length;
        }

        while (values[first - 1] <= values[first])
        {
            first++;
        }

        return first;
    }

    private T ValueAt(long row) =>
        // The chunk's block holds a whole chunk, and the row is below the reader's count.
        ((T*)ChunkAt((int)(row >> Column.ChunkShift)).Values)[row & (Column.ChunkLength - 1)];

    // A frame looks a chunk up with each value and bucket it reads: the way of a table that keeps every row, which has each
    // chunk at its number, is one load, and the other is out of line so that it stays small enough to inline.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Chunk ChunkAt(int index)
    {
        var chunk = kept is null ? Volatile.Read(ref _chunks)[index] : KeptChunkAt(index);
        if (chunk.Values == 0)
        {
            ThrowHelper.ThrowColumnDisposed();
        }

        return chunk;
    }

    private Chunk KeptChunkAt(int index)
    {
        var chunks = Volatile.Read(ref _chunks);
        var at = ChunkList.Find(chunks, index);
        if (at < 0)
        {
            ThrowHelper.ThrowChunkDropped(index);
        }

        return chunks[at];
    }

    /// <summary>The native memory of a chunk: its values and its buckets, both of a whole chunk's size.</summary>
    private readonly record struct Memory(nint Values, nint Buckets)
    {
        private const nuint Alignment = 64;

        public static Memory Allocate()
        {
            var values = NativeMemory.AlignedAlloc((nuint)Column.ChunkLength * (nuint)sizeof(T), Alignment);
            try
            {
                return new Memory((nint)values, (nint)NativeMemory.AlignedAlloc((nuint)Layout.ByteCount, Alignment));
            }
            catch
            {
                NativeMemory.AlignedFree(values);
                throw;
            }
        }

        public void Free()
        {
            NativeMemory.AlignedFree((void*)Values);
            NativeMemory.AlignedFree((void*)Buckets);
        }
    }

    /// <summary>One chunk: its values and its buckets, in native memory of a whole chunk's size, and what was found about its rows.</summary>
    private sealed class Chunk(int index, Memory memory) : ChunkOfRows(index)
    {
        private int _disorder = Ordered;

        public nint Values { get; private set; } = memory.Values;

        public nint Buckets { get; private set; } = memory.Buckets;

        /// <summary>Gets or sets the statistics of the whole chunk, set before the count that covers its last row.</summary>
        public ChunkStats<T> Stats { get; set; }

        /// <summary>Gets or sets the statistics of this chunk and all before it, set with <see cref="Stats"/>.</summary>
        public ChunkStats<T> Total { get; set; }

        /// <summary>Gets or sets the first index in the chunk whose value is NaN or below the one before it in the chunk, or <see cref="Ordered"/>.</summary>
        public int Disorder
        {
            get => Volatile.Read(ref _disorder);
            set => Volatile.Write(ref _disorder, value);
        }

        /// <summary>Makes the buckets of every level that the rows [from, to) fill.</summary>
        public void Aggregate(int from, int to)
        {
            var (first, end) = (from >> PyramidLayout.FirstShift, to >> PyramidLayout.FirstShift);
            if (first == end)
            {
                return;
            }

            var values = new ReadOnlySpan<T>((void*)Values, Column.ChunkLength);
            var block = new PyramidBlock<T>(Buckets, Layout);
            PyramidKernel.Level1(
                values[(first << PyramidLayout.FirstShift)..(end << PyramidLayout.FirstShift)],
                block.Mins(0)[first..end],
                block.Maxs(0)[first..end],
                block.Numbers<byte>(0)[first..end]
            );
            for (var level = 1; level < PyramidLayout.LevelCount; level++)
            {
                (first, end) = (from >> PyramidLayout.Shift(level), to >> PyramidLayout.Shift(level));
                if (first == end)
                {
                    return;
                }

                block.Combine(level, first, end);
                if (level == PyramidLayout.SumLevel)
                {
                    var sums = block.Sums;
                    for (var bucket = first; bucket < end; bucket++)
                    {
                        sums[bucket] = ChunkStatsKernel.Sum(values.Slice(bucket << PyramidLayout.SumShift, PyramidLayout.SumBucket));
                    }
                }
            }
        }

        /// <summary>Returns the number of the first <paramref name="length"/> values that are not NaN, and their least and greatest.</summary>
        public int ExtremesBelow(int length, out T min, out T max) => Extremes(0, length, out min, out max);

        /// <summary>
        /// Returns the number of the values of the rows [from, to) that are not NaN, and their least and greatest: from the
        /// buckets that lie whole in the run, the coarsest that fits at each place, and at most 63 values at each end.
        /// </summary>
        public int Extremes(int from, int to, out T min, out T max)
        {
            var block = new PyramidBlock<T>(Buckets, Layout);
            var (position, numbers) = (from, 0);
            (min, max) = (default, default);
            while (position < to)
            {
                var level = PyramidLayout.LevelCount - 1;
                while (level >= 0 && ((position & (PyramidLayout.BucketSize(level) - 1)) != 0 || position + PyramidLayout.BucketSize(level) > to))
                {
                    level--;
                }

                if (level >= 0)
                {
                    var bucket = position >> PyramidLayout.Shift(level);
                    Merge(block.NumberOf(level, bucket), block.Mins(level)[bucket], block.Maxs(level)[bucket], ref min, ref max);
                    position += PyramidLayout.BucketSize(level);
                    continue;
                }

                // The raw values up to the next finest bucket, or to the end.
                var stop = Math.Min(to, ((position >> PyramidLayout.FirstShift) + 1) << PyramidLayout.FirstShift);
                Merge(
                    PyramidKernel.MinMax(new ReadOnlySpan<T>((void*)Values, stop)[position..], out var low, out var high),
                    low,
                    high,
                    ref min,
                    ref max
                );
                position = stop;
            }

            return numbers;

            void Merge(int count, T low, T high, ref T min, ref T max)
            {
                if (count > 0)
                {
                    (min, max) = numbers == 0 ? (low, high) : (T.Min(min, low), T.Max(max, high));
                    numbers += count;
                }
            }
        }

        /// <summary>Returns the statistics of the chunk's first <paramref name="length"/> values, 1 or more.</summary>
        public ChunkStats<T> StatsBelow(int length)
        {
            var values = new ReadOnlySpan<T>((void*)Values, length);
            var count = ExtremesBelow(length, out var min, out var max);
            var whole = length >> PyramidLayout.SumShift;
            double sum = 0;
            foreach (var part in new PyramidBlock<T>(Buckets, Layout).Sums[..whole])
            {
                sum += part;
            }

            sum += PyramidKernel.Sum(values[(whole << PyramidLayout.SumShift)..]);
            return new ChunkStats<T>(min, max, values[0], values[^1], sum, count, length - count, Disorder >= length);
        }

        /// <summary>Takes the memory from the chunk, whose rows are gone from then on.</summary>
        public Memory Take()
        {
            var taken = new Memory(Values, Buckets);
            (Values, Buckets) = (0, 0);
            return taken;
        }
    }
}
