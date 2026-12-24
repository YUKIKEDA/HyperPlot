using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// A column with stored values, read one chunk at a time (design §3.1, §3.2). Make one with <see cref="Column.Wrap{T}(T[])"/>,
/// <see cref="Column.Wrap{T}(T*, long)"/>, <see cref="Column.CopyToNative{T}(ReadOnlySpan{T})"/>,
/// <see cref="Column.CreateNative{T}(long, NativeChunkFiller{T})"/>, or <see cref="Column.MapFile{T}(string, long, long?)"/>.
/// An <see cref="AppendableTable"/> makes the ones that grow (design §3.5).
/// </summary>
/// <typeparam name="T">The element type: <see cref="float"/>, <see cref="double"/>, <see cref="int"/>, <see cref="long"/>, or <see cref="byte"/>.</typeparam>
/// <remarks>
/// Reads may run on any number of threads at once. <see cref="Invalidate(long, long)"/> may run beside them; a read that
/// overlaps the change sees the old or the new values. <see cref="Dispose"/> must not run beside a read. The columns of an
/// <see cref="AppendableTable"/> are freed by the table: <see cref="Dispose"/> does nothing to them.
/// </remarks>
public sealed class Column<T> : Column, IDisposable, IPyramidColumn, ISpatialColumn
    where T : unmanaged, INumber<T>
{
    /// <summary>The sign bit of a 64-bit key (row G5b).</summary>
    private const ulong SignBit = 0x8000_0000_0000_0000UL;

    private readonly ColumnStorage<T> _storage;
    private readonly StatsEntry?[] _stats;
    private readonly long[] _generations;

    internal Column(ColumnStorage<T> storage, long length)
        : base(length)
    {
        _storage = storage;
        _stats = new StatsEntry?[ChunkCount];
        _generations = new long[ChunkCount];
    }

    internal Column(AppendColumnStorage<T> storage, RowCounter rows)
        : base(rows)
    {
        // The storage holds the statistics, and its values never change once committed: no generation moves.
        (_storage, Appended) = (storage, storage);
        (_stats, _generations) = ([], []);
    }

    /// <summary>Gets the storage of a column that grows (design §3.5), or null.</summary>
    internal AppendColumnStorage<T>? Appended { get; }

    /// <summary>Gets where the values live.</summary>
    public ColumnStorageKind StorageKind => _storage.Kind;

    /// <summary>Returns one chunk's values. Does not allocate.</summary>
    /// <param name="chunkIndex">The chunk, from 0 to <see cref="Column.ChunkCount"/> - 1.</param>
    /// <returns><see cref="Column.ChunkLength"/> values, or fewer for the last chunk.</returns>
    /// <exception cref="InvalidOperationException">
    /// The column is of a table that keeps its latest rows only: an append may use the chunk's memory again while the span is
    /// read. Use <see cref="GetValue(long)"/>.
    /// </exception>
    public ReadOnlySpan<T> GetChunk(int chunkIndex)
    {
        ThrowIfLive();
        CheckChunkIndex(chunkIndex);
        return _storage.GetChunk(chunkIndex, ChunkLengthOf(chunkIndex));
    }

    /// <summary>Returns one element. For many elements, read chunks with <see cref="GetChunk(int)"/>.</summary>
    /// <param name="index">The element, from <see cref="Column.FirstRow"/> to <see cref="Column.Length"/> - 1.</param>
    /// <returns>The value.</returns>
    public T GetValue(long index)
    {
        if (IsLive)
        {
            return LiveValue(index);
        }

        return Read(index);
    }

    /// <summary>
    /// Returns one element for a frame's loops, as <see cref="GetValue(long)"/> does, without its look at whether the table may
    /// drop the row: the column is no table's own (<see cref="Column.IsLive"/>), which the caller checked once.
    /// </summary>
    internal T Read(long index)
    {
        if ((ulong)index >= (ulong)Length)
        {
            ThrowHelper.ThrowIndexOutOfRange(index, Length);
        }

        var chunk = (int)(index >> ChunkShift);
        return _storage.GetChunk(chunk, ChunkLengthOf(chunk))[(int)(index & (ChunkLength - 1))];
    }

    /// <summary>
    /// Returns a chunk's statistics. The first call for a chunk computes them with one SIMD pass over the chunk; later calls
    /// return the stored result until the chunk is invalidated. Does not allocate after the first call. In a table that keeps
    /// its latest rows only, the statistics are those of the chunk's rows that are kept, and each call allocates.
    /// </summary>
    /// <param name="chunkIndex">The chunk, from 0 to <see cref="Column.ChunkCount"/> - 1.</param>
    /// <returns>The statistics.</returns>
    public ChunkStats<T> GetStats(int chunkIndex)
    {
        if (IsLive)
        {
            using var pin = new RowPin(Rows!);
            return Pinned(pin).GetStats(chunkIndex);
        }

        CheckChunkIndex(chunkIndex);
        if (Appended is not null)
        {
            return AppendedStats(chunkIndex);
        }

        var generation = Volatile.Read(ref _generations[chunkIndex]);
        var entry = Volatile.Read(ref _stats[chunkIndex]);
        if (entry is not null && entry.Generation == generation)
        {
            return entry.Stats;
        }

        var stats = ChunkStatsKernel.Compute(_storage.GetChunk(chunkIndex, ChunkLengthOf(chunkIndex)));

        // Two threads may compute the same chunk; both results are equal. A result computed from values that changed
        // meanwhile carries the old generation, so the next read computes again.
        Volatile.Write(ref _stats[chunkIndex], new StatsEntry(generation, stats));
        return stats;
    }

    /// <summary>Returns the statistics of the whole column, of the rows there are, combined from every chunk's.</summary>
    /// <returns>The statistics. For an empty column, <see cref="ChunkStats{T}.Count"/> is 0.</returns>
    public ChunkStats<T> GetTotalStats()
    {
        if (IsLive)
        {
            using var pin = new RowPin(Rows!);
            return Pinned(pin).GetTotalStats();
        }

        if (Appended is not null && Rows!.Kept is null)
        {
            return Appended.TotalStats(Length);
        }

        var total = ChunkStats<T>.Empty;
        var first = (int)(FirstRow >> ChunkShift);
        for (var chunk = first; chunk < ChunkCount; chunk++)
        {
            total = chunk == first ? GetStats(chunk) : ChunkStats<T>.Combine(total, GetStats(chunk));
        }

        return total;
    }

    /// <summary>
    /// Gets whether every value is at most the next one, with no NaN: what a time series' X needs (design §3.3). Reads the
    /// statistics of every chunk.
    /// </summary>
    /// <returns><see langword="true"/> for an empty column.</returns>
    public bool IsNonDecreasing()
    {
        if (IsLive)
        {
            using var pin = new RowPin(Rows!);
            return Pinned(pin).IsNonDecreasing();
        }

        return Appended is null ? ChunkCount == 0 || GetTotalStats().IsNonDecreasing : AppendedInOrder(FirstRow, Length);
    }

    /// <summary>
    /// Tells the column that values in a range changed, so that statistics computed before are not returned again. Call it
    /// after writing to an array that <see cref="Column.Wrap{T}(T[])"/> wrapped. The committed rows of an
    /// <see cref="AppendableTable"/> do not change, so for its columns the call only raises <see cref="Column.Version"/>.
    /// </summary>
    /// <param name="start">The first changed element.</param>
    /// <param name="length">The number of changed elements.</param>
    public void Invalidate(long start, long length)
    {
        if (start < 0 || length < 0 || start > Length - length)
        {
            ThrowHelper.ThrowRangeOutOfColumn(start, length, Length);
        }

        if (length == 0)
        {
            return;
        }

        var first = (int)(start >> ChunkShift);
        var last = (int)((start + length - 1) >> ChunkShift);
        for (var chunk = first; chunk <= last && Appended is null; chunk++)
        {
            Interlocked.Increment(ref _generations[chunk]);
        }

        IncrementVersion();
    }

    /// <summary>Tells the column that any of its values may have changed.</summary>
    public void Invalidate() => Invalidate(0, Length);

    /// <summary>
    /// Releases native memory or the mapped file. A wrapped array is left as it is, and so is a column of an
    /// <see cref="AppendableTable"/>, whose table frees it.
    /// </summary>
    public void Dispose()
    {
        if (Appended is null)
        {
            _storage.Dispose();
        }
    }

    /// <inheritdoc />
    internal override Column Pin(RowCounter rows) => Appended is null ? base.Pin(rows) : new Column<T>(Appended, rows);

    /// <summary>
    /// Returns a chunk's last value if its statistics are there, without computing any: what the search for an X reads
    /// (design §5.5.1). A column that grows reads the value itself, which its appends just wrote.
    /// </summary>
    internal bool TryGetStoredLast(int chunkIndex, out T last)
    {
        if (Appended is not null)
        {
            last = GetChunk(chunkIndex)[^1];
            return true;
        }

        var stored = TryGetStoredStats(chunkIndex, out var stats);
        last = stats.Last;
        return stored;
    }

    /// <summary>Returns a chunk's statistics if they were computed for its current values; never computes them.</summary>
    internal bool TryGetStoredStats(int chunkIndex, out ChunkStats<T> stats)
    {
        if (Appended is not null)
        {
            ThrowIfLive();
            stats = AppendedStats(chunkIndex);
            return true;
        }

        var generation = Volatile.Read(ref _generations[chunkIndex]);
        var entry = Volatile.Read(ref _stats[chunkIndex]);
        if (entry is not null && entry.Generation == generation)
        {
            stats = entry.Stats;
            return true;
        }

        stats = default;
        return false;
    }

    /// <summary>
    /// Stores a chunk's statistics that a pyramid build computed from the chunk's values (design §3.3), as
    /// <see cref="GetStats(int)"/> would store them. <paramref name="generation"/> is the chunk's generation read before the
    /// values were, so that statistics of values that changed meanwhile are not returned.
    /// </summary>
    internal void StoreStats(int chunkIndex, long generation, in ChunkStats<T> stats) =>
        Volatile.Write(ref _stats[chunkIndex], new StatsEntry(generation, stats));

    /// <summary>
    /// Tells whether the column is non-decreasing from statistics already computed, without computing any: false when a
    /// chunk's statistics are missing (design §5.5.1).
    /// </summary>
    internal bool TryIsNonDecreasing(out bool nonDecreasing)
    {
        if (Appended is not null)
        {
            nonDecreasing = AppendedInOrder(FirstRow, Length);
            return true;
        }

        nonDecreasing = true;
        var total = ChunkStats<T>.Empty;
        for (var chunk = 0; chunk < ChunkCount; chunk++)
        {
            if (!TryGetStoredStats(chunk, out var stats))
            {
                return false;
            }

            total = chunk == 0 ? stats : ChunkStats<T>.Combine(total, stats);
        }

        nonDecreasing = ChunkCount == 0 || total.IsNonDecreasing;
        return true;
    }

    /// <summary>
    /// Gets whether a run's values are non-decreasing with no NaN (row G6b): the statistics of the chunks it covers and a pass
    /// over its rows in the chunks at its ends; false when a covered chunk's statistics are not computed.
    /// </summary>
    internal override bool TryIsNonDecreasing(RowRange rows, out bool nonDecreasing)
    {
        var (start, end) = (Math.Clamp(rows.Start, FirstRow, Length), rows.EndIn(Length));
        if (start == 0 && end == Length)
        {
            return TryIsNonDecreasing(out nonDecreasing);
        }

        if (Rows?.Kept is not null)
        {
            nonDecreasing = AppendedInOrder(start, end);
            return true;
        }

        nonDecreasing = true;
        var total = ChunkStats<T>.Empty;
        var first = true;
        while (start < end)
        {
            var chunk = (int)(start >> ChunkShift);
            var chunkStart = (long)chunk << ChunkShift;
            var stop = Math.Min(end, chunkStart + ChunkLengthOf(chunk));
            ChunkStats<T> stats;
            if (start == chunkStart && stop == chunkStart + ChunkLengthOf(chunk))
            {
                if (!TryGetStoredStats(chunk, out stats))
                {
                    return false;
                }
            }
            else
            {
                stats = ChunkStatsKernel.Compute(GetChunk(chunk)[(int)(start - chunkStart)..(int)(stop - chunkStart)]);
            }

            total = first ? stats : ChunkStats<T>.Combine(total, stats);
            (first, start) = (false, stop);
        }

        nonDecreasing = total.IsNonDecreasing;
        return true;
    }

    /// <inheritdoc />
    internal override string KindName => $"Column<{typeof(T).Name}>";

    /// <inheritdoc />
    internal override bool IsMapped => StorageKind == ColumnStorageKind.MemoryMapped;

    /// <inheritdoc />
    internal override StoredKind StoredKind =>
        typeof(T) == typeof(float) ? StoredKind.Single
        : typeof(T) == typeof(double) ? StoredKind.Double
        : typeof(T) == typeof(int) ? StoredKind.Int32
        : typeof(T) == typeof(long) ? StoredKind.Int64
        : StoredKind.Byte;

    /// <inheritdoc />
    internal override ReadOnlySpan<byte> GetChunkBytes(int chunk) => MemoryMarshal.AsBytes(GetChunk(chunk));

    /// <inheritdoc />
    internal override bool TryGetRange(out ScaleEnd min, out ScaleEnd max)
    {
        if (Rows?.Kept is not null)
        {
            return TryGetRange(RowRange.All, out min, out max);
        }

        if (Appended is not null)
        {
            var found = Appended.TryGetRange(Length, out var low, out var high);
            (min, max) = (End(low), End(high));
            return found;
        }

        var total = GetTotalStats();
        (min, max) = ScaleSpace.IsInteger<T>()
            ? (ScaleEnd.Of(long.CreateTruncating(total.Min)), ScaleEnd.Of(long.CreateTruncating(total.Max)))
            : (ScaleEnd.Of(double.CreateTruncating(total.Min)), ScaleEnd.Of(double.CreateTruncating(total.Max)));
        return total.Count > 0;
    }

    /// <inheritdoc />
    internal override bool TryGetRange(RowRange rows, out ScaleEnd min, out ScaleEnd max)
    {
        var (start, end) = Kept(rows);
        if (start == 0 && end == Length && Rows?.Kept is null)
        {
            return TryGetRange(out min, out max);
        }

        if (Appended is not null)
        {
            ThrowIfLive();
            var found = Appended.TryGetRange(start, end, out var low, out var high);
            (min, max) = (End(low), End(high));
            return found;
        }

        var total = ChunkStats<T>.Empty;
        var first = true;
        while (start < end)
        {
            // A whole chunk reads its statistics; a part of one at an end of the run is passed over.
            var chunk = (int)(start >> ChunkShift);
            var chunkStart = (long)chunk << ChunkShift;
            var stop = Math.Min(end, chunkStart + ChunkLengthOf(chunk));
            var stats =
                start == chunkStart && stop == chunkStart + ChunkLengthOf(chunk)
                    ? GetStats(chunk)
                    : ChunkStatsKernel.Compute(GetChunk(chunk)[(int)(start - chunkStart)..(int)(stop - chunkStart)]);
            total = first ? stats : ChunkStats<T>.Combine(total, stats);
            (first, start) = (false, stop);
        }

        (min, max) = ScaleSpace.IsInteger<T>()
            ? (ScaleEnd.Of(long.CreateTruncating(total.Min)), ScaleEnd.Of(long.CreateTruncating(total.Max)))
            : (ScaleEnd.Of(double.CreateTruncating(total.Min)), ScaleEnd.Of(double.CreateTruncating(total.Max)));
        return total.Count > 0;
    }

    /// <inheritdoc />
    internal override Task? PrecomputeStatsIfMissing(PlotWorkerPool pool) => TryIsNonDecreasing(out _) ? null : pool.PrecomputeStats(this);

    /// <inheritdoc />
    internal override bool HasAllStats => TryIsNonDecreasing(out _);

    /// <inheritdoc />
    internal override bool TryGetStoredRange(RowRange rows, out ScaleEnd min, out ScaleEnd max, out bool complete)
    {
        if (Appended is not null)
        {
            // The appends made the statistics with the rows: they are always there.
            complete = true;
            return TryGetRange(rows, out min, out max);
        }

        var (start, end) = (Math.Max(rows.Start, 0), rows.EndIn(Length));
        var total = ChunkStats<T>.Empty;
        var first = true;
        complete = true;
        while (start < end)
        {
            // A whole chunk reads its stored statistics; those of its values before an Invalidate stand in until they are
            // computed again, as a pyramid's older chunk does (Issue #291 Decision 4), and a chunk with none is left out. A
            // part of one at an end of the run is passed over.
            var chunk = (int)(start >> ChunkShift);
            var chunkStart = (long)chunk << ChunkShift;
            var stop = Math.Min(end, chunkStart + ChunkLengthOf(chunk));
            ChunkStats<T> stats;
            if (start == chunkStart && stop == chunkStart + ChunkLengthOf(chunk))
            {
                var entry = Volatile.Read(ref _stats[chunk]);
                if (entry is null || entry.Generation != Volatile.Read(ref _generations[chunk]))
                {
                    complete = false;
                }

                if (entry is null)
                {
                    start = stop;
                    continue;
                }

                stats = entry.Stats;
            }
            else
            {
                stats = ChunkStatsKernel.Compute(GetChunk(chunk)[(int)(start - chunkStart)..(int)(stop - chunkStart)]);
            }

            total = first ? stats : ChunkStats<T>.Combine(total, stats);
            (first, start) = (false, stop);
        }

        (min, max) = ScaleSpace.IsInteger<T>()
            ? (ScaleEnd.Of(long.CreateTruncating(total.Min)), ScaleEnd.Of(long.CreateTruncating(total.Max)))
            : (ScaleEnd.Of(double.CreateTruncating(total.Min)), ScaleEnd.Of(double.CreateTruncating(total.Max)));
        return total.Count > 0;
    }

    /// <inheritdoc />
    internal override int AddSeries<TY>(M4Batch batch, MinMaxPyramid<TY> y, M4Point[] destination, RowRange rows) =>
        batch.AddRun(this, y, destination, rows);

    /// <inheritdoc />
    internal override double DifferenceAt(long index, long origin) => ScaleSpace.Difference(GetValue(index), origin);

    /// <inheritdoc />
    internal override void ReadDifferences(Span<double> destination, long origin, long first = 0)
    {
        while (!destination.IsEmpty)
        {
            var at = (int)(first & (ChunkLength - 1));
            var count = Math.Min(destination.Length, ChunkLength - at);
            ReadChunk((int)(first >> ChunkShift), at, destination[..count], origin);
            destination = destination[count..];
            first += count;
        }
    }

    /// <inheritdoc />
    internal override void ReadRows(ReadOnlySpan<long> rows, Span<double> destination)
    {
        destination = destination[..rows.Length];
        ref readonly var first = ref _storage.Contiguous();
        if (!Unsafe.IsNullRef(in first))
        {
            var length = (ulong)Length;
            for (var i = 0; i < destination.Length; i++)
            {
                var row = rows[i];
                if ((ulong)row >= length)
                {
                    ThrowHelper.ThrowIndexOutOfRange(row, Length);
                }

                // The row is in the column, whose Length elements follow the first one.
                destination[i] = ScaleSpace.Difference(Unsafe.Add(ref Unsafe.AsRef(in first), (nint)row), 0);
            }

            return;
        }

        var values = ReadOnlySpan<T>.Empty;
        var chunk = -1;
        for (var i = 0; i < destination.Length; i++)
        {
            var row = rows[i];
            var of = (int)(row >> ChunkShift);
            if (of != chunk)
            {
                values = GetChunk(of);
                chunk = of;
            }

            destination[i] = ScaleSpace.Difference(values[(int)(row & (ChunkLength - 1))], 0);
        }
    }

    /// <inheritdoc />
    internal override int KeyBytes => System.Runtime.CompilerServices.Unsafe.SizeOf<T>();

    /// <inheritdoc />
    internal override void ReadKeys(int chunk, int offset, Span<ulong> destination)
    {
        var values = GetChunk(chunk).Slice(offset, destination.Length);
        for (var i = 0; i < values.Length; i++)
        {
            destination[i] = KeyOf(values[i]);
        }
    }

    /// <inheritdoc />
    internal override double ValueOfKey(ulong key)
    {
        if (typeof(T) == typeof(double))
        {
            var bits = (key & SignBit) != 0 ? key & ~SignBit : ~key;
            return BitConverter.UInt64BitsToDouble(bits);
        }

        if (typeof(T) == typeof(float))
        {
            var high = (uint)(key >> 32);
            var bits = (high & 0x8000_0000u) != 0 ? high & 0x7FFF_FFFFu : ~high;
            return BitConverter.UInt32BitsToSingle(bits);
        }

        if (typeof(T) == typeof(long))
        {
            return (long)(key ^ SignBit);
        }

        if (typeof(T) == typeof(int))
        {
            return (int)((uint)(key >> 32) ^ 0x8000_0000u);
        }

        return (byte)(key >> 56);
    }

    /// <inheritdoc />
    internal override ulong KeyOfValue(double value) => KeyOf(T.CreateTruncating(value));

    /// <summary>
    /// Returns a value's key: an unsigned integer in the values' order, left-aligned to 64 bits. A float's sign bit is set for
    /// a positive value and all bits are flipped for a negative one; an integer's sign bit is flipped. NaN is the greatest key.
    /// </summary>
    private static ulong KeyOf(T value)
    {
        if (typeof(T) == typeof(double))
        {
            var v = double.CreateTruncating(value);
            if (double.IsNaN(v))
            {
                return ulong.MaxValue;
            }

            var bits = BitConverter.DoubleToUInt64Bits(v);
            return (bits & SignBit) != 0 ? ~bits : bits | SignBit;
        }

        if (typeof(T) == typeof(float))
        {
            var v = float.CreateTruncating(value);
            if (float.IsNaN(v))
            {
                return ulong.MaxValue;
            }

            var bits = BitConverter.SingleToUInt32Bits(v);
            return (ulong)((bits & 0x8000_0000u) != 0 ? ~bits : bits | 0x8000_0000u) << 32;
        }

        if (typeof(T) == typeof(long))
        {
            return (ulong)long.CreateTruncating(value) ^ SignBit;
        }

        if (typeof(T) == typeof(int))
        {
            return (ulong)((uint)int.CreateTruncating(value) ^ 0x8000_0000u) << 32;
        }

        return (ulong)byte.CreateTruncating(value) << 56;
    }

    /// <inheritdoc />
    internal override void ReadChunk(int chunk, int offset, Span<double> destination, long origin)
    {
        var values = GetChunk(chunk).Slice(offset, destination.Length);
        if (ScaleSpace.IsInteger<T>())
        {
            for (var i = 0; i < values.Length; i++)
            {
                destination[i] = ScaleSpace.Difference(long.CreateTruncating(values[i]), origin);
            }

            return;
        }

        for (var i = 0; i < values.Length; i++)
        {
            destination[i] = double.CreateTruncating(values[i]) - origin;
        }
    }

    /// <inheritdoc />
    internal override long LowerBound(double boundary, long origin) => LowerBound(boundary, origin, RowRange.All);

    /// <inheritdoc />
    internal override long LowerBound(double boundary, long origin, RowRange rows)
    {
        ThrowIfLive();
        return new M4.ColumnX<T>(this, origin).LowerBound(boundary, Math.Clamp(rows.Start, FirstRow, Length), rows.EndIn(Length));
    }

    /// <inheritdoc />
    internal override bool IsNonDecreasing(PlotWorkerPool pool, RowRange rows)
    {
        PrecomputeStatsIfMissing(pool)?.GetAwaiter().GetResult();
        return TryIsNonDecreasing(rows, out var nonDecreasing) && nonDecreasing;
    }

    /// <inheritdoc />
    internal override bool IsNonDecreasing(PlotWorkerPool pool)
    {
        PrecomputeStatsIfMissing(pool)?.GetAwaiter().GetResult();
        return TryIsNonDecreasing(out var nonDecreasing) && nonDecreasing;
    }

    /// <inheritdoc />
    PlotPyramid IPyramidColumn.BuildPlotPyramid(PlotWorkerPool pool) => new PlotPyramid<T>(pool.BuildPyramid(this));

    /// <inheritdoc />
    SpatialIndex ISpatialColumn.BuildSpatialIndex(PlotWorkerPool pool, Column y, in SpatialIndexInput input) =>
        ((ISpatialColumn)y).BuildSpatialIndexAsY(pool, this, input);

    /// <inheritdoc />
    SpatialIndex ISpatialColumn.BuildSpatialIndexAsY<TX>(PlotWorkerPool pool, Column<TX> x, in SpatialIndexInput input) =>
        pool.BuildSpatialIndex(x, this, input);

    /// <inheritdoc />
    internal override CategoryExtremes StartCategoryExtremes(CategoricalColumn x, PlotWorkerPool pool, RowRange rows) =>
        pool.StartCategoryExtremes(x, this, rows);

    /// <inheritdoc />
    internal override CategoryCells StartCategoryCells(CategoricalColumn x, PlotWorkerPool pool, RowRange rows) =>
        pool.StartCategoryCells(x, this, rows);

    /// <inheritdoc />
    internal override GatherChannel MakeGather(ReadOnlySpan<long> counts) => new GatherChannel.StoredGather<T>(this, counts);

    /// <inheritdoc />
    internal override OrderGather MakeOrderGather(int count) => new OrderGather.Stored<T>(this, count);

    /// <summary>Returns a chunk's generation, which <see cref="Invalidate(long, long)"/> raises (design §3.2).</summary>
    internal long GetGeneration(int chunkIndex) => Appended is null ? Volatile.Read(ref _generations[chunkIndex]) : 0;

    private static ScaleEnd End(T value) =>
        ScaleSpace.IsInteger<T>() ? ScaleEnd.Of(long.CreateTruncating(value)) : ScaleEnd.Of(double.CreateTruncating(value));

    /// <summary>Returns the statistics of the rows of a chunk that there are.</summary>
    private ChunkStats<T> AppendedStats(int chunkIndex) =>
        Appended!.StatsOf(chunkIndex, (int)Math.Max(FirstRow - ((long)chunkIndex << ChunkShift), 0), ChunkLengthOf(chunkIndex));

    private bool AppendedInOrder(long start, long end)
    {
        ThrowIfLive();
        return Rows!.Kept is null ? Appended!.IsNonDecreasing(end) : Appended!.IsNonDecreasing(start, end);
    }

    /// <summary>Returns the column read through a pin.</summary>
    private Column<T> Pinned(RowPin pin) => new(Appended!, pin);

    /// <summary>Reads an element of a table that may drop it: holds its chunk for the read.</summary>
    private T LiveValue(long index)
    {
        var (rows, chunk) = (Rows!, (int)(index >> ChunkShift));
        var kept = rows.Kept!;
        while (true)
        {
            // Refused, the row was dropped, and the count read again shows it.
            var length = rows.Count;
            if (index < kept.FirstOf(length) || index >= length)
            {
                ThrowHelper.ThrowRowDropped(index, kept.FirstOf(length), length);
            }

            if (!kept.TryHold(chunk, chunk + 1, 0, 0))
            {
                continue;
            }

            try
            {
                return _storage.GetChunk(chunk, ChunkLength)[(int)(index & (ChunkLength - 1))];
            }
            finally
            {
                kept.Drop(chunk, chunk + 1, 0, 0);
            }
        }
    }

    /// <summary>Throws when the memory may be used again while a caller reads it: the engine reads such a table through a pin.</summary>
    private void ThrowIfLive()
    {
        if (IsLive)
        {
            ThrowHelper.ThrowReadOfLiveRows();
        }
    }

    private int ChunkLengthOf(int chunkIndex) => (int)Math.Min(ChunkLength, Length - ((long)chunkIndex << ChunkShift));

    private sealed class StatsEntry(long generation, ChunkStats<T> stats)
    {
        public long Generation { get; } = generation;

        public ChunkStats<T> Stats { get; } = stats;
    }
}
