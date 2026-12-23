using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// Builds the tiles of the means (design §5.5.2 "平均の色のタイル") over the density tiles of a full snapshot, one level at a
/// time from the deepest. A quadrant with a tile of its own is the 2 × 2 sums of it as they are stored, so that the levels
/// agree; the points of any other quadrant are read. The units of one tile belong to one group and run in their order, so the
/// sums do not depend on the number of workers.
/// </summary>
/// <remarks>The builder owns the tiles until <see cref="Finish"/> hands them over.</remarks>
internal sealed unsafe class MeanBuilder : IDisposable
{
    private const int Groups = SpatialIndexTuning.GroupCount;
    private const int Half = MeanTiles.Side / 2;
    private const int Alignment = 64;
    private const int DeepestLevel = 32;

    private readonly SpatialSnapshot _snapshot;

    // The color column, or null for a layer whose tiles only count the drawn points.
    private readonly Column? _values;
    private readonly double _center;
    private readonly double _half;

    // Whether the tiles have counts of their own: some point is not drawn, so that the density tiles count points that the
    // means leave out, or the root has no density tile.
    private readonly bool _counts;
    private readonly double[][] _sumWork = new double[Groups][];
    private readonly ulong[][] _countWork = new ulong[Groups][];
    private readonly MeanTiles.Entry[] _entries;
    private ulong[]? _largest;

    /// <summary>Initializes a new instance of the <see cref="MeanBuilder"/> class and chooses the levels that get tiles.</summary>
    /// <param name="snapshot">The full snapshot with its density tiles, which stays borrowed while the builder runs.</param>
    /// <param name="values">The color column, or <see langword="null"/> for tiles that only count the drawn points.</param>
    /// <param name="build">The build, after every code is written.</param>
    /// <param name="rowsPerUnit">The most points of a unit.</param>
    /// <param name="budget">The bytes that the table, the density tiles, and the tiles of the means may take together.</param>
    public MeanBuilder(SpatialSnapshot snapshot, Column? values, PointEncodingBuild build, int rowsPerUnit, long budget)
    {
        _snapshot = snapshot;
        _values = values;
        var totals = build.Join();
        if (totals.Least <= totals.Greatest)
        {
            // In halves: the width of a range of doubles may not be a double.
            _center = (totals.Least / 2) + (totals.Greatest / 2);
            _half = (totals.Greatest / 2) - (totals.Least / 2);
        }

        var density = snapshot.Tiles!;
        _counts = totals.Drawn < snapshot.PointCount || density.TileCount == 0;
        var taken =
            ((long)snapshot.Rows.Length * sizeof(SpatialRow))
            + density.ByteCount
            + (_counts ? MeanTiles.PaintedBytes * (long)Math.Max(1, density.TileCount) : 0);
        Levels = new TileLevels(
            snapshot,
            row => density.IndexOf(snapshot.Rows[row].Code, snapshot.Rows[row].Level) >= 0,
            row => MeanTiles.EntryBytes + SumBytes + (_counts ? MeanTiles.BinCount * (long)CountBytesBound(row) : 0),
            budget - taken,
            rowsPerUnit,
            readsEveryPoint: true,
            keepsRoot: true
        );
        _entries = new MeanTiles.Entry[Levels.TileCount];
        if (_entries.Length > 0)
        {
            for (var group = 0; group < Groups; group++)
            {
                _sumWork[group] = new double[MeanTiles.BinCount];
                _countWork[group] = _counts ? new ulong[MeanTiles.BinCount] : [];
            }
        }
    }

    private int SumBytes => _values is null ? 0 : MeanTiles.SumBytes;

    /// <summary>Gets the tiles and the units of the level that is made now.</summary>
    public TileLevels Levels { get; }

    /// <summary>Runs one unit, and stores its tile when it is the tile's last.</summary>
    /// <param name="group">The group of the unit, which the calling worker has.</param>
    /// <param name="unit">The unit.</param>
    /// <param name="build">The build, which has the codes.</param>
    public void RunUnit(int group, long unit, PointEncodingBuild build)
    {
        var work = Levels.UnitAt(unit);
        ref readonly var cell = ref _snapshot.Rows[Levels.RowOf(work.Tile)];
        var (sums, counts) = (_sumWork[group], _countWork[group]);
        if (cell.FirstChild >= 0 && Levels.TileOf(cell.FirstChild + work.Quadrant) is var below and >= 0)
        {
            AddChildTile(below, work.Quadrant, sums, counts);
        }
        else
        {
            AddPoints(work.First, (int)work.Count, cell.Level + MeanTiles.BinLevels, sums, counts, build, build.ScratchOf(group));
        }

        if (work.Last)
        {
            Store(work.Tile, sums, counts);
        }
    }

    /// <summary>
    /// Finds the largest counts of the drawn points in each block of 16 × 16 bins of every density tile, when the tiles
    /// have counts of their own: after the last level, whose tiles they are read from.
    /// </summary>
    /// <param name="build">The build, whose stop ends the work.</param>
    public void FindLargest(PointEncodingBuild build)
    {
        if (!_counts)
        {
            return;
        }

        var density = _snapshot.Tiles!;
        var tiles = new MeanTiles(density, _entries, _center, _half, Levels.StoppedLevel, SumBytes, null);
        var largest = new ulong[Math.Max(1, density.TileCount) * MeanTiles.PaintedValues];
        for (var tile = 0; tile < Math.Max(1, density.TileCount) && !build.IsStopped; tile++)
        {
            var (code, level) = density.TileCount > 0 ? density.CellOf(tile) : (0, 0);
            tiles.TryGetPainted(code, level, out var painted);
            painted.FindLargest(largest.AsSpan(tile * MeanTiles.PaintedValues, MeanTiles.PaintedValues));
        }

        _largest = largest;
    }

    /// <summary>Hands the tiles over. Every level is done.</summary>
    /// <returns>The tiles, which own the blocks from here on.</returns>
    public MeanTiles Finish()
    {
        var made = new MeanTiles(_snapshot.Tiles!, [.. _entries], _center, _half, Levels.StoppedLevel, SumBytes, _largest);
        Array.Clear(_entries);
        return made;
    }

    /// <summary>Frees the tiles that <see cref="Finish"/> has not handed over. No unit runs.</summary>
    public void Dispose()
    {
        for (var tile = 0; tile < _entries.Length; tile++)
        {
            NativeMemory.AlignedFree((void*)Interlocked.Exchange(ref _entries[tile].Bins, 0));
        }
    }

    // A bin of the means is four bins of the density tile.
    private int CountBytesBound(int row)
    {
        ref readonly var cell = ref _snapshot.Rows[row];
        var most = _snapshot.Tiles!.TryGetTile(cell.Code, cell.Level, out var tile) ? 4 * tile.Largest : ulong.MaxValue;
        return DensityTiles.BytesPerBinFor(Math.Min(most, (ulong)cell.Count));
    }

    private void AddChildTile(int child, int quadrant, Span<double> sums, Span<ulong> counts)
    {
        // The child was stored in the level before this one: BinCount sums, and as many counts of its width.
        var entry = _entries[child];
        var below = new ReadOnlySpan<float>((void*)entry.Bins, SumBytes / sizeof(float));
        var belowCounts = new ReadOnlySpan<byte>((void*)(entry.Bins + SumBytes), MeanTiles.BinCount * entry.CountBytes);
        var corner = ((quadrant >> 1) * Half * MeanTiles.Side) + ((quadrant & 1) * Half);
        for (var y = 0; y < Half; y++)
        {
            for (var x = 0; x < Half; x++)
            {
                var to = corner + (y * MeanTiles.Side) + x;
                var from = (2 * y * MeanTiles.Side) + (2 * x);
                if (!below.IsEmpty)
                {
                    sums[to] += (double)below[from] + below[from + 1] + below[from + MeanTiles.Side] + below[from + MeanTiles.Side + 1];
                }

                if (_counts)
                {
                    counts[to] +=
                        DensityTiles.ReadCount(belowCounts, entry.CountBytes, from)
                        + DensityTiles.ReadCount(belowCounts, entry.CountBytes, from + 1)
                        + DensityTiles.ReadCount(belowCounts, entry.CountBytes, from + MeanTiles.Side)
                        + DensityTiles.ReadCount(belowCounts, entry.CountBytes, from + MeanTiles.Side + 1);
                }
            }
        }
    }

    private void AddPoints(
        long first,
        int count,
        int binLevel,
        Span<double> sums,
        Span<ulong> counts,
        PointEncodingBuild build,
        PointEncodingBuild.Scratch scratch
    )
    {
        if (count == 0)
        {
            return;
        }

        var rows = scratch.Rows.AsSpan(0, count);
        var values = scratch.Colors.AsSpan(0, count);
        var cells = scratch.Cells.AsSpan(0, count);
        if (_values is not null)
        {
            _snapshot.ReadRows(first, rows);
            _values.ReadRows(rows, values);
        }

        _snapshot.ReadCodes(first, cells);
        var codes = build.Codes!.GetRegion<uint>(0).Read(first, count);

        // The lower 14 bits of a cell at the level of the bins are its place in the tile, x in the even bits and y in the odd ones.
        const ulong InTile = MeanTiles.BinCount - 1;
        var shift = 2 * (DeepestLevel - binLevel);
        for (var i = 0; i < values.Length; i++)
        {
            if (!PointCode.IsDrawn(codes[i]))
            {
                continue;
            }

            var cell = (cells[i] >> shift) & InTile;
            var bin = (int)((SpatialCode.Axis2(cell, 1) * MeanTiles.Side) + SpatialCode.Axis2(cell, 0));
            if (_counts)
            {
                counts[bin]++;
            }

            if (_values is null)
            {
                continue;
            }

            // A value that changed since its code was written may not be finite now: the build is made again, and until then
            // it does not take the rest of its bin with it.
            var scaled = _half > 0 ? (values[i] - _center) / _half : 0;
            sums[bin] += double.IsFinite(scaled) ? scaled : 0;
        }
    }

    // Writes the work tile, and empties it for the group's next one.
    private void Store(int tile, Span<double> sums, Span<ulong> counts)
    {
        ulong largest = 0;
        foreach (var count in counts)
        {
            largest = Math.Max(largest, count);
        }

        var width = _counts ? DensityTiles.BytesPerBinFor(largest) : 0;

        // The block holds BinCount sums, if the tiles have any, and BinCount counts of the width.
        var block = NativeMemory.AlignedAlloc((nuint)(SumBytes + (MeanTiles.BinCount * width)), Alignment);
        var stored = new Span<float>(block, SumBytes / sizeof(float));
        for (var bin = 0; bin < stored.Length; bin++)
        {
            stored[bin] = (float)sums[bin];
        }

        if (_counts)
        {
            DensityTiles.WriteCounts(counts, width, new Span<byte>((byte*)block + SumBytes, MeanTiles.BinCount * width));
        }

        _entries[tile] = new MeanTiles.Entry { Bins = (nint)block, CountBytes = width };
        sums.Clear();
        counts.Clear();
    }
}
