using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// The tiles of the means of a layer's color values (design §5.5.2 "平均の色のタイル"): for the cells of the upper levels of
/// the density tiles, the sum of the values of the drawn points in each of 128 × 128 bins, which are 2 × 2 bins of the cell's
/// density tile. The number of the drawn points of a bin comes from the density tile, or from a count of its own when some
/// point is not drawn.
/// </summary>
/// <remarks>
/// A sum is a <see cref="float"/> of the values moved and scaled to −1 to 1 over their range, so that values far from 0
/// beside their range, as times are, keep their differences, and no sum overflows. The tiles are blocks of native memory
/// that the snapshot of the encodings frees; it also borrows the snapshot of the index, which has the density tiles.
/// </remarks>
internal sealed unsafe class MeanTiles : IDisposable
{
    /// <summary>The bins on one side of a tile: half those of a density tile.</summary>
    internal const int Side = DensityTiles.Side / 2;

    /// <summary>The bins of a tile.</summary>
    internal const int BinCount = Side * Side;

    /// <summary>The levels between a tile's cell and its bins.</summary>
    internal const int BinLevels = DensityTiles.BinLevels - 1;

    /// <summary>The bytes of the sums of a tile.</summary>
    internal const int SumBytes = BinCount * sizeof(float);

    /// <summary>The bytes of one tile's line in the directory: where its bins are, and the width of its counts.</summary>
    internal const int EntryBytes = 16;

    private readonly DensityTiles _density;

    // The tiles are the first ones of the density tiles, in the same order: whole levels from the root.
    private readonly Entry[] _entries;
    private int _disposed;

    /// <summary>Initializes a new instance of the <see cref="MeanTiles"/> class, which owns the blocks from here on.</summary>
    /// <param name="density">The density tiles.</param>
    /// <param name="entries">The tiles, in the order of the density tiles.</param>
    /// <param name="center">The value whose scaled value is 0.</param>
    /// <param name="half">Half the range of the values: the width of 1 of the scaled values.</param>
    /// <param name="stoppedLevel">The first level that the budget left out, or −1.</param>
    internal MeanTiles(DensityTiles density, Entry[] entries, double center, double half, int stoppedLevel)
    {
        _density = density;
        _entries = entries;
        (Center, Half, StoppedLevel) = (center, half, stoppedLevel);
        foreach (var entry in entries)
        {
            ByteCount += EntryBytes + SumBytes + (BinCount * (long)entry.CountBytes);
        }
    }

    /// <summary>Gets the number of tiles.</summary>
    public int TileCount => _entries.Length;

    /// <summary>Gets the bytes of the tiles and their directory.</summary>
    public long ByteCount { get; }

    /// <summary>Gets the first level whose density tiles have no tile of means, because the budget left them out, or −1.</summary>
    public int StoppedLevel { get; }

    /// <summary>Gets the value, in the units of the column, that a scaled value of 0 stands for.</summary>
    public double Center { get; }

    /// <summary>Gets the difference from <see cref="Center"/> that a scaled value of 1 stands for.</summary>
    public double Half { get; }

    /// <summary>Finds the tile of a cell. Neither allocates nor waits.</summary>
    /// <param name="code">The cell's number at its level.</param>
    /// <param name="level">The cell's level, from 0 to 32.</param>
    /// <param name="tile">The tile, when the cell has one.</param>
    /// <returns>Whether the cell has a tile.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is less than 0 or greater than 32.</exception>
    public bool TryGetTile(ulong code, int level, out MeanTile tile)
    {
        var found = _density.IndexOf(code, level);
        if (found < 0 || found >= _entries.Length)
        {
            tile = default;
            return false;
        }

        // The block holds the sums and then the counts of the entry's width until Dispose (see the remarks of the type).
        ref readonly var entry = ref _entries[found];
        tile = new MeanTile(
            new ReadOnlySpan<float>((void*)entry.Bins, BinCount),
            new ReadOnlySpan<byte>((void*)(entry.Bins + SumBytes), BinCount * entry.CountBytes),
            entry.CountBytes,
            _density.TileAt(found),
            Center,
            Half
        );
        return true;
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
        /// <summary>The block of native memory: the sums, then the counts.</summary>
        public nint Bins;

        /// <summary>The bytes of one count, or 0 when the density tile has the counts.</summary>
        public int CountBytes;
    }
}
