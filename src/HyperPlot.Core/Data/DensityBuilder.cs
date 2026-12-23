using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// Builds the density tiles of a full snapshot from its table and its copy (design §3.4 "密度タイル"), one level at a
/// time from the deepest. The units of one tile belong to one group (<see cref="TileLevels"/>), which counts them in a work
/// tile of 8-byte bins and then packs the tile at the width of its largest bin.
/// </summary>
/// <remarks>
/// The builder owns the packed tiles until <see cref="Finish"/> hands them over.
/// </remarks>
internal sealed unsafe class DensityBuilder : IDisposable
{
    private const int Groups = SpatialIndexTuning.GroupCount;
    private const int Half = DensityTiles.Side / 2;
    private const int Alignment = 64;
    private const int DeepestLevel = 32;

    private readonly SpatialSnapshot _snapshot;
    private readonly ulong[][] _work = new ulong[Groups][];
    private readonly ulong[][] _codes = new ulong[Groups][];

    // The packed bins of each tile, their width, and the points of the largest: 0 until the tile is packed.
    private readonly nint[] _bins;
    private readonly byte[] _widths;
    private readonly ulong[] _largest;

    /// <summary>Initializes a new instance of the <see cref="DensityBuilder"/> class and chooses the cells that get a tile.</summary>
    /// <param name="snapshot">The full snapshot, which stays borrowed while the builder runs.</param>
    /// <param name="densitySplit">The points above which a split cell has a tile.</param>
    /// <param name="rowsPerUnit">The most points of the copy that one unit reads of a quadrant with more points than <paramref name="densitySplit"/>.</param>
    /// <param name="sourceBytes">The bytes of the rows that the index reads in the two columns.</param>
    /// <param name="totalShare">The share of <paramref name="sourceBytes"/> that the table and the tiles may take together.</param>
    public DensityBuilder(SpatialSnapshot snapshot, long densitySplit, int rowsPerUnit, long sourceBytes, double totalShare)
    {
        _snapshot = snapshot;
        var budget = (long)Math.Min(Math.Floor(totalShare * sourceBytes), long.MaxValue / 2) - ((long)snapshot.Rows.Length * sizeof(SpatialRow));
        Levels = new TileLevels(
            snapshot,
            row => HasTile(snapshot.Rows[row], densitySplit),
            row =>
            {
                var bound = LargestBinBound(snapshot.Rows, row, snapshot.Rows[row].Level + DensityTiles.BinLevels);
                return DensityTiles.EntryBytes + ((long)DensityTiles.BinCount * DensityTiles.BytesPerBinFor(bound)) + DensityTiles.BlockBytes;
            },
            budget,
            rowsPerUnit,
            readsEveryPoint: false
        );
        _bins = new nint[Levels.TileCount];
        _widths = new byte[Levels.TileCount];
        _largest = new ulong[Levels.TileCount];
        if (Levels.TileCount > 0)
        {
            for (var group = 0; group < Groups; group++)
            {
                _work[group] = new ulong[DensityTiles.BinCount];
                _codes[group] = new ulong[rowsPerUnit];
            }
        }
    }

    /// <summary>Gets the tiles and the units of the level that is made now.</summary>
    public TileLevels Levels { get; }

    /// <summary>Runs one unit, and packs its tile when it is the tile's last.</summary>
    /// <param name="group">The group of the unit, which the calling worker has.</param>
    /// <param name="unit">The unit.</param>
    /// <param name="build">The build, whose stop ends a unit that reads the copy.</param>
    public void RunUnit(int group, long unit, SpatialBuild build)
    {
        var rows = _snapshot.Rows;
        var work = Levels.UnitAt(unit);
        var bins = _work[group].AsSpan();
        ref readonly var cell = ref rows[Levels.RowOf(work.Tile)];
        var child = cell.FirstChild + work.Quadrant;
        if (Levels.TileOf(child) is var below and >= 0)
        {
            AddChildTile(below, work.Quadrant, bins);
        }
        else
        {
            Count(rows, child, work.First, work.Count, cell.Level + DensityTiles.BinLevels, bins, _codes[group], build);
        }

        if (work.Last)
        {
            Pack(work.Tile, bins);
        }
    }

    /// <summary>Hands the tiles over. Every level is done.</summary>
    /// <returns>The tiles, which own the blocks from here on.</returns>
    public DensityTiles Finish()
    {
        var rows = _snapshot.Rows;
        var entries = new DensityTiles.Entry[Levels.TileCount];
        for (var tile = 0; tile < entries.Length; tile++)
        {
            ref readonly var cell = ref rows[Levels.RowOf(tile)];
            entries[tile] = new DensityTiles.Entry
            {
                Code = cell.Code,
                Level = cell.Level,
                Bins = _bins[tile],
                BytesPerBin = _widths[tile],
                Largest = _largest[tile],
            };
            _bins[tile] = 0;
        }

        return new DensityTiles(entries);
    }

    /// <summary>Frees the tiles that <see cref="Finish"/> has not handed over. No unit runs.</summary>
    public void Dispose()
    {
        for (var tile = 0; tile < _bins.Length; tile++)
        {
            NativeMemory.AlignedFree((void*)Interlocked.Exchange(ref _bins[tile], 0));
        }
    }

    private static bool HasTile(in SpatialRow row, long densitySplit) =>
        row.Kind == (byte)SpatialCellKind.Inner && row.Count > densitySplit && row.Level <= DensityTiles.DeepestTileLevel;

    // The most points that one bin of a tile can hold, read from the table alone: the points of a cell at the level of
    // the bins, and the points of a leaf that ends above that level, which may all lie in one bin.
    private static ulong LargestBinBound(ReadOnlySpan<SpatialRow> rows, int row, int binLevel)
    {
        ref readonly var cell = ref rows[row];
        if (cell.FirstChild < 0 || cell.Level >= binLevel)
        {
            return (ulong)cell.Count;
        }

        ulong largest = 0;
        for (var child = cell.FirstChild; child < cell.FirstChild + 4; child++)
        {
            largest = Math.Max(largest, LargestBinBound(rows, child, binLevel));
        }

        return largest;
    }

    // The bin of a cell at the level of a tile's bins: the lower 16 bits of its number are its place in the tile, x in
    // the even bits and y in the odd ones.
    private static int BinOf(ulong cell) => (int)((SpatialCode.Axis2(cell & 0xFFFF, 1) << 8) | SpatialCode.Axis2(cell & 0xFFFF, 0));

    // Adds the 2 × 2 sums of a child's tile to the quadrant of its parent's work tile.
    private void AddChildTile(int child, int quadrant, Span<ulong> bins)
    {
        var width = _widths[child];

        // The child was packed in the level before this one: BinCount bins of its width.
        var packed = new ReadOnlySpan<byte>((void*)_bins[child], DensityTiles.BinCount * width);
        var tile = new DensityTile(packed, width, _largest[child]);
        var left = (quadrant & 1) * Half;
        var top = (quadrant >> 1) * Half;
        for (var y = 0; y < Half; y++)
        {
            var row = bins.Slice(((top + y) * DensityTiles.Side) + left, Half);
            for (var x = 0; x < Half; x++)
            {
                row[x] += tile[2 * x, 2 * y] + tile[(2 * x) + 1, 2 * y] + tile[2 * x, (2 * y) + 1] + tile[(2 * x) + 1, (2 * y) + 1];
            }
        }
    }

    // Counts the points at the positions first to first + count − 1 of the copy, which lie in the cell of the row, into
    // the bins of the level binLevel.
    private void Count(
        ReadOnlySpan<SpatialRow> rows,
        int row,
        long first,
        long count,
        int binLevel,
        Span<ulong> bins,
        Span<ulong> codes,
        SpatialBuild build
    )
    {
        // A walk pops one cell and pushes its four children, so the stack grows by three a level.
        Span<int> stack = stackalloc int[1 + (3 * DeepestLevel)];
        var depth = 0;
        stack[depth++] = row;
        var end = first + count;
        var shift = 2 * (DeepestLevel - binLevel);
        while (depth > 0)
        {
            ref readonly var cell = ref rows[stack[--depth]];
            var from = Math.Max(first, cell.First);
            var to = Math.Min(end, cell.First + cell.Count);
            if (to <= from)
            {
                continue;
            }

            if (cell.Level >= binLevel)
            {
                // The cell lies in one bin: the table has its points.
                bins[BinOf(cell.Code >> (2 * (cell.Level - binLevel)))] += (ulong)(to - from);
                continue;
            }

            if (cell.FirstChild >= 0)
            {
                for (var child = cell.FirstChild + 3; child >= cell.FirstChild; child--)
                {
                    stack[depth++] = child;
                }

                continue;
            }

            if (cell.Kind == (byte)SpatialCellKind.CoincidentLeaf)
            {
                // Every point of the leaf lies in the grid cell of its first.
                _snapshot.ReadCodes(cell.First, codes[..1]);
                bins[BinOf(codes[0] >> shift)] += (ulong)(to - from);
                continue;
            }

            // A leaf that ends above the bins: the codes are made again from the stored values.
            while (from < to)
            {
                // A stopped build publishes no tile (a worker does not take a single job of a stopped build), and
                // Dispose waits for this unit.
                if (build.IsStopped)
                {
                    return;
                }

                var read = codes[..(int)Math.Min(codes.Length, to - from)];
                _snapshot.ReadCodes(from, read);
                foreach (var code in read)
                {
                    bins[BinOf(code >> shift)]++;
                }

                from += read.Length;
            }
        }
    }

    // Writes the work tile at the width of its largest bin, then the largest bin of each block of 16 × 16 bins (design
    // §5.5.2 "最大のビン", Issue #572), keeps the largest for the directory, and empties the work tile for the group's next tile.
    private void Pack(int tile, Span<ulong> bins)
    {
        Span<ulong> blocks = stackalloc ulong[DensityTiles.BlockCount];
        blocks.Clear();
        for (var y = 0; y < DensityTiles.Side; y++)
        {
            var row = bins.Slice(y * DensityTiles.Side, DensityTiles.Side);
            var blockRow = blocks.Slice(y / DensityTiles.BlockSide * DensityTiles.BlocksPerSide, DensityTiles.BlocksPerSide);
            for (var bx = 0; bx < DensityTiles.BlocksPerSide; bx++)
            {
                var most = blockRow[bx];
                foreach (var bin in row.Slice(bx * DensityTiles.BlockSide, DensityTiles.BlockSide))
                {
                    most = Math.Max(most, bin);
                }

                blockRow[bx] = most;
            }
        }

        ulong largest = 0;
        foreach (var most in blocks)
        {
            largest = Math.Max(largest, most);
        }

        var width = DensityTiles.BytesPerBinFor(largest);
        var block = NativeMemory.AlignedAlloc((nuint)((DensityTiles.BinCount * width) + DensityTiles.BlockBytes), Alignment);
        blocks.CopyTo(new Span<ulong>((byte*)block + (DensityTiles.BinCount * width), DensityTiles.BlockCount));

        // The block holds BinCount bins of the width.
        var packed = new Span<byte>(block, DensityTiles.BinCount * width);
        DensityTiles.WriteCounts(bins, width, packed);
        _widths[tile] = (byte)width;
        _largest[tile] = largest;
        _bins[tile] = (nint)block;
        bins.Clear();
    }
}
