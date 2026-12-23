using System.Numerics;
using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// The density tiles of a full <see cref="SpatialSnapshot"/> (design §3.4 "密度タイル"): for each split cell with more
/// than the density split of points and a level of 24 or less, the number of points of each of its 256 × 256 bins,
/// which are the cells 8 levels below it. A tile's bins are 1, 2, 4, or 8 bytes wide, by its largest bin, so no count
/// is saturated.
/// </summary>
/// <remarks>
/// The tiles are blocks of native memory that the snapshot frees with its table and its copy: a tile is read only
/// between <see cref="WorkerIndex{TSnapshot, TBuild, TJob}.Acquire"/> and <see cref="IndexSnapshot.Release"/> of its snapshot.
/// </remarks>
internal sealed unsafe class DensityTiles : IDisposable
{
    /// <summary>The bins on one side of a tile.</summary>
    internal const int Side = 256;

    /// <summary>The bins of a tile.</summary>
    internal const int BinCount = Side * Side;

    /// <summary>The levels between a tile's cell and its bins.</summary>
    internal const int BinLevels = 8;

    /// <summary>The deepest level of a cell that has a tile: its bins are the grid cells of level 32.</summary>
    internal const int DeepestTileLevel = 24;

    /// <summary>The bytes of one tile's line in the directory: its code, its level, its width, its largest bin, and where its bins are.</summary>
    internal const int EntryBytes = 32;

    /// <summary>
    /// The bins on one side of a block, whose largest bin a tile keeps after its bins (design §5.5.2 "最大のビン", Issue
    /// #572): a tile at the edge of the view gives the largest of the blocks the view touches.
    /// </summary>
    internal const int BlockSide = 16;

    /// <summary>The blocks on one side of a tile.</summary>
    internal const int BlocksPerSide = Side / BlockSide;

    /// <summary>The blocks of a tile, whose largest bins it keeps as 8-byte counts after its bins.</summary>
    internal const int BlockCount = BlocksPerSide * BlocksPerSide;

    /// <summary>The bytes of a tile's largest bins of its blocks.</summary>
    internal const int BlockBytes = BlockCount * sizeof(ulong);

    // The directory, in the order of the level and then of the code. The blocks are owned from the constructor to Dispose.
    private readonly Entry[] _entries;
    private int _disposed;

    /// <summary>Initializes a new instance of the <see cref="DensityTiles"/> class, which owns the blocks from here on.</summary>
    /// <param name="entries">The tiles in the order of the level and then of the code.</param>
    internal DensityTiles(Entry[] entries)
    {
        _entries = entries;
        long bytes = (long)entries.Length * EntryBytes;
        foreach (var entry in entries)
        {
            bytes += ((long)BinCount * entry.BytesPerBin) + BlockBytes;
        }

        ByteCount = bytes;
    }

    /// <summary>Gets the number of tiles.</summary>
    public int TileCount => _entries.Length;

    /// <summary>Gets the bytes of the tiles and of their directory.</summary>
    public long ByteCount { get; }

    /// <summary>Returns the bytes of one bin of a tile whose largest bin holds a number of points.</summary>
    /// <param name="largest">The points of the largest bin.</param>
    /// <returns>1 up to 255 points, 2 up to 65,535, 4 up to 4,294,967,295, and 8 above.</returns>
    public static int BytesPerBinFor(ulong largest) =>
        largest <= byte.MaxValue ? sizeof(byte)
        : largest <= ushort.MaxValue ? sizeof(ushort)
        : largest <= uint.MaxValue ? sizeof(uint)
        : sizeof(ulong);

    /// <summary>Finds the tile of a cell. Neither allocates nor waits; its time grows with the logarithm of the number of tiles.</summary>
    /// <param name="code">The cell's number at its level: the upper 2 × <paramref name="level"/> bits of its points' codes.</param>
    /// <param name="level">The cell's level, from 0 to 32.</param>
    /// <param name="tile">The tile, when the cell has one.</param>
    /// <returns>Whether the cell has a tile.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is less than 0 or greater than 32.</exception>
    public bool TryGetTile(ulong code, int level, out DensityTile tile)
    {
        var found = IndexOf(code, level);
        if (found < 0)
        {
            tile = default;
            return false;
        }

        tile = TileAt(found);
        return true;
    }

    /// <summary>Returns the place of a cell's tile among the tiles, in the order of the level and then of the code.</summary>
    /// <param name="code">The cell's number at its level.</param>
    /// <param name="level">The cell's level, from 0 to 32.</param>
    /// <returns>The place, or −1 when the cell has no tile.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is less than 0 or greater than 32.</exception>
    internal int IndexOf(ulong code, int level)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(level);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, 32);
        var low = 0;
        var high = _entries.Length - 1;
        while (low <= high)
        {
            var middle = (int)(((uint)low + (uint)high) >> 1);
            ref readonly var entry = ref _entries[middle];
            var order = entry.Level != level ? entry.Level.CompareTo((byte)level) : entry.Code.CompareTo(code);
            if (order == 0)
            {
                return middle;
            }

            if (order < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return -1;
    }

    /// <summary>Returns the cell of a tile by its place.</summary>
    /// <param name="index">The place, from 0 below <see cref="TileCount"/>.</param>
    /// <returns>The cell's number at its level, and the level.</returns>
    internal (ulong Code, int Level) CellOf(int index) => (_entries[index].Code, _entries[index].Level);

    /// <summary>Returns a tile by its place.</summary>
    /// <param name="index">The place, which <see cref="IndexOf"/> returned.</param>
    /// <returns>The tile.</returns>
    internal DensityTile TileAt(int index)
    {
        ref readonly var entry = ref _entries[index];

        // The block holds BinCount bins of the entry's width until Dispose (see the remarks of the type).
        return new DensityTile(
            new ReadOnlySpan<byte>((void*)entry.Bins, BinCount * entry.BytesPerBin),
            entry.BytesPerBin,
            entry.Largest,
            new ReadOnlySpan<ulong>((void*)(entry.Bins + (BinCount * entry.BytesPerBin)), BlockCount)
        );
    }

    /// <summary>Writes counts at a width.</summary>
    /// <param name="counts">The counts, which fit the width.</param>
    /// <param name="width">The bytes of one count: 1, 2, 4, or 8.</param>
    /// <param name="packed">Where the counts go: as many of the width as <paramref name="counts"/> holds.</param>
    internal static void WriteCounts(ReadOnlySpan<ulong> counts, int width, Span<byte> packed)
    {
        switch (width)
        {
            case sizeof(byte):
                for (var i = 0; i < counts.Length; i++)
                {
                    packed[i] = (byte)counts[i];
                }

                break;
            case sizeof(ushort):
                var shorts = MemoryMarshal.Cast<byte, ushort>(packed);
                for (var i = 0; i < counts.Length; i++)
                {
                    shorts[i] = (ushort)counts[i];
                }

                break;
            case sizeof(uint):
                var ints = MemoryMarshal.Cast<byte, uint>(packed);
                for (var i = 0; i < counts.Length; i++)
                {
                    ints[i] = (uint)counts[i];
                }

                break;
            default:
                counts.CopyTo(MemoryMarshal.Cast<byte, ulong>(packed));
                break;
        }
    }

    /// <summary>Reads one of the counts that <see cref="WriteCounts"/> wrote.</summary>
    /// <param name="packed">The counts.</param>
    /// <param name="width">The bytes of one count.</param>
    /// <param name="index">The count's place.</param>
    /// <returns>The count.</returns>
    internal static ulong ReadCount(ReadOnlySpan<byte> packed, int width, int index) =>
        width switch
        {
            sizeof(byte) => packed[index],
            sizeof(ushort) => MemoryMarshal.Cast<byte, ushort>(packed)[index],
            sizeof(uint) => MemoryMarshal.Cast<byte, uint>(packed)[index],
            _ => MemoryMarshal.Cast<byte, ulong>(packed)[index],
        };

    /// <summary>Reads counts that <see cref="WriteCounts"/> wrote and that follow one another: the width is chosen once for them.</summary>
    /// <param name="packed">The counts.</param>
    /// <param name="width">The bytes of one count.</param>
    /// <param name="first">The first count's place.</param>
    /// <param name="counts">Where they go.</param>
    internal static void ReadCounts(ReadOnlySpan<byte> packed, int width, int first, Span<double> counts)
    {
        switch (width)
        {
            case sizeof(byte):
                Widen(packed.Slice(first, counts.Length), counts);
                break;
            case sizeof(ushort):
                Widen(MemoryMarshal.Cast<byte, ushort>(packed).Slice(first, counts.Length), counts);
                break;
            case sizeof(uint):
                Widen(MemoryMarshal.Cast<byte, uint>(packed).Slice(first, counts.Length), counts);
                break;
            default:
                Widen(MemoryMarshal.Cast<byte, ulong>(packed).Slice(first, counts.Length), counts);
                break;
        }

        static void Widen<T>(ReadOnlySpan<T> from, Span<double> to)
            where T : unmanaged, INumberBase<T>
        {
            for (var i = 0; i < from.Length; i++)
            {
                to[i] = double.CreateTruncating(from[i]);
            }
        }
    }

    /// <summary>Frees the tiles. Only the first call does it. Nothing reads a tile any more.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        for (var i = 0; i < _entries.Length; i++)
        {
            NativeMemory.AlignedFree((void*)_entries[i].Bins);
            _entries[i].Bins = 0;
        }
    }

    /// <summary>One tile of the directory.</summary>
    internal struct Entry
    {
        /// <summary>The number of the tile's cell at its level.</summary>
        public ulong Code;

        /// <summary>
        /// The block of the tile's bins: <see cref="BinCount"/> bins of <see cref="BytesPerBin"/> bytes, the row of the least y
        /// first, then the largest bin of each of its <see cref="BlockCount"/> blocks as 8 bytes, the row of the least y first.
        /// </summary>
        public nint Bins;

        /// <summary>The points of the tile's largest bin (row R3b1).</summary>
        public ulong Largest;

        /// <summary>The level of the tile's cell.</summary>
        public byte Level;

        /// <summary>The bytes of one bin: 1, 2, 4, or 8.</summary>
        public byte BytesPerBin;
    }
}

/// <summary>One density tile: the number of points of each of the 256 × 256 bins of a cell.</summary>
internal readonly ref struct DensityTile
{
    /// <summary>Initializes a new instance of the <see cref="DensityTile"/> struct.</summary>
    /// <param name="bins">The bins.</param>
    /// <param name="bytesPerBin">The bytes of one bin.</param>
    /// <param name="largest">The points of the largest bin.</param>
    /// <param name="blocks">The largest bin of each block of 16 × 16 bins, the row of the least y first; empty when only the whole tile's is known.</param>
    internal DensityTile(ReadOnlySpan<byte> bins, int bytesPerBin, ulong largest, ReadOnlySpan<ulong> blocks = default)
    {
        Bins = bins;
        BytesPerBin = bytesPerBin;
        Largest = largest;
        Blocks = blocks;
    }

    /// <summary>
    /// Gets the largest bin of each block of <see cref="DensityTiles.BlockSide"/> × <see cref="DensityTiles.BlockSide"/>
    /// bins, the row of the least y first (design §5.5.2 "最大のビン", Issue #572); empty for a tile that keeps none.
    /// </summary>
    public ReadOnlySpan<ulong> Blocks { get; }

    /// <summary>Gets the bytes of one bin: 1, 2, 4, or 8.</summary>
    public int BytesPerBin { get; }

    /// <summary>
    /// Gets the number of points of the tile's largest bin, at the tile's own level (design §5.5.2 "行 R3b1 の密度と切り替え",
    /// row R3b1): the top of a density's colors is taken from the tiles drawn without reading their bins.
    /// </summary>
    public ulong Largest { get; }

    /// <summary>
    /// Gets the bins as unsigned integers of <see cref="BytesPerBin"/> bytes in the byte order of the machine (little-endian
    /// on every target of the engine): 256 rows of 256 bins, the row of the least y first, so the bin of column x and row
    /// y is at y × 256 + x.
    /// </summary>
    public ReadOnlySpan<byte> Bins { get; }

    /// <summary>
    /// Returns the largest bin of the blocks that a part of the tile touches (design §5.5.2 "最大のビン", Issue #572): the
    /// bins from column <paramref name="left"/> below <paramref name="right"/> and from row <paramref name="bottom"/>
    /// below <paramref name="top"/>, widened to whole blocks of 16 bins. The whole tile's <see cref="Largest"/> when the
    /// part is the whole tile or the tile keeps no blocks; 0 for an empty part. Neither allocates nor reads a bin.
    /// </summary>
    /// <param name="left">The first column, clamped to 0 to 256.</param>
    /// <param name="right">The column past the last, clamped to 0 to 256.</param>
    /// <param name="bottom">The first row, clamped to 0 to 256.</param>
    /// <param name="top">The row past the last, clamped to 0 to 256.</param>
    /// <returns>The points of the largest bin of those blocks.</returns>
    public ulong LargestIn(int left, int right, int bottom, int top)
    {
        (left, right) = (Math.Clamp(left, 0, DensityTiles.Side), Math.Clamp(right, 0, DensityTiles.Side));
        (bottom, top) = (Math.Clamp(bottom, 0, DensityTiles.Side), Math.Clamp(top, 0, DensityTiles.Side));
        if (right <= left || top <= bottom)
        {
            return 0;
        }

        if (Blocks.IsEmpty || (left == 0 && bottom == 0 && right == DensityTiles.Side && top == DensityTiles.Side))
        {
            return Largest;
        }

        ulong largest = 0;
        for (var by = bottom / DensityTiles.BlockSide; by <= (top - 1) / DensityTiles.BlockSide; by++)
        {
            var row = Blocks.Slice(by * DensityTiles.BlocksPerSide, DensityTiles.BlocksPerSide);
            for (var bx = left / DensityTiles.BlockSide; bx <= (right - 1) / DensityTiles.BlockSide; bx++)
            {
                largest = Math.Max(largest, row[bx]);
            }
        }

        return largest;
    }

    /// <summary>
    /// Returns the largest bin of the blocks that a part of the tile's box touches (design §5.5.2 "最大のビン", Issue #572):
    /// the part's corners in the bins of the tile's box, the first column and row rounded down and the last up, then
    /// <see cref="LargestIn"/>. 0 for a part with no area inside the box.
    /// </summary>
    /// <param name="cornerX">The tile's box's least x, in the units of <paramref name="part"/>.</param>
    /// <param name="cornerY">The tile's box's least y.</param>
    /// <param name="extentX">The tile's box's width, above 0.</param>
    /// <param name="extentY">The tile's box's height, above 0.</param>
    /// <param name="part">The part, its least corner first.</param>
    /// <returns>The points of the largest bin of those blocks.</returns>
    public ulong LargestInBox(double cornerX, double cornerY, double extentX, double extentY, in SpatialRect part)
    {
        static int Bin(double value, double corner, double extent, bool up)
        {
            var at = Math.Clamp((value - corner) / extent * DensityTiles.Side, 0, DensityTiles.Side);
            return double.IsNaN(at) ? 0 : (int)(up ? Math.Ceiling(at) : Math.Floor(at));
        }

        return LargestIn(
            Bin(part.XMin, cornerX, extentX, up: false),
            Bin(part.XMax, cornerX, extentX, up: true),
            Bin(part.YMin, cornerY, extentY, up: false),
            Bin(part.YMax, cornerY, extentY, up: true)
        );
    }

    /// <summary>Returns the number of points of one bin.</summary>
    /// <param name="x">The bin's column, from 0 to 255.</param>
    /// <param name="y">The bin's row, from 0 to 255.</param>
    /// <returns>The number of points.</returns>
    public ulong this[int x, int y] => DensityTiles.ReadCount(Bins, BytesPerBin, (y * DensityTiles.Side) + x);

    /// <summary>Reads the numbers of points of bins that follow one another in a row.</summary>
    /// <param name="x">The first bin's column.</param>
    /// <param name="y">The row, from 0 to 255.</param>
    /// <param name="counts">Where they go: up to the end of the row at most.</param>
    public void Read(int x, int y, Span<double> counts) => DensityTiles.ReadCounts(Bins, BytesPerBin, (y * DensityTiles.Side) + x, counts);
}
