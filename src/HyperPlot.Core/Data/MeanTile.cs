namespace HyperPlot;

/// <summary>
/// The tile of the means of one cell (design §5.5.2 "平均の色のタイル"), a view over memory that the snapshot of the encodings
/// owns: bin (x, y) has the least x and the least y at (0, 0).
/// </summary>
internal readonly ref struct MeanTile
{
    private readonly DensityTile _density;
    private readonly ReadOnlySpan<byte> _counts;
    private readonly int _countBytes;
    private readonly double _center;
    private readonly double _half;

    /// <summary>Initializes a new instance of the <see cref="MeanTile"/> struct.</summary>
    /// <param name="sums">The sums of the scaled values.</param>
    /// <param name="counts">The counts of the drawn points, or empty when the density tile has them.</param>
    /// <param name="countBytes">The bytes of one count, or 0.</param>
    /// <param name="density">The cell's density tile, or the default when the cell has none and the counts are the tile's own.</param>
    /// <param name="center">The value of a scaled value of 0.</param>
    /// <param name="half">The width of a scaled value of 1.</param>
    internal MeanTile(ReadOnlySpan<float> sums, ReadOnlySpan<byte> counts, int countBytes, DensityTile density, double center, double half)
    {
        Sums = sums;
        _counts = counts;
        _countBytes = countBytes;
        _density = density;
        _center = center;
        _half = half;
    }

    /// <summary>Gets a value indicating whether the tile counts the drawn points itself, rather than the density tile.</summary>
    public bool HasCounts => _countBytes > 0;

    /// <summary>Returns the number of the points of a bin, drawn or not. The cell has a density tile.</summary>
    /// <param name="x">The bin's column, from 0 to 127.</param>
    /// <param name="y">The bin's row, from 0 to 127.</param>
    /// <returns>The number.</returns>
    public ulong PointsAt(int x, int y) =>
        _density[2 * x, 2 * y] + _density[(2 * x) + 1, 2 * y] + _density[2 * x, (2 * y) + 1] + _density[(2 * x) + 1, (2 * y) + 1];

    /// <summary>Gets the sums of the scaled values of the drawn points of each bin, the row of the least y first.</summary>
    public ReadOnlySpan<float> Sums { get; }

    /// <summary>Returns the number of the drawn points of a bin.</summary>
    /// <param name="x">The bin's column, from 0 to 127.</param>
    /// <param name="y">The bin's row, from 0 to 127.</param>
    /// <returns>The number.</returns>
    public ulong CountAt(int x, int y) =>
        _countBytes > 0
            ? DensityTiles.ReadCount(_counts, _countBytes, (y * MeanTiles.Side) + x)
            : _density[2 * x, 2 * y] + _density[(2 * x) + 1, 2 * y] + _density[2 * x, (2 * y) + 1] + _density[(2 * x) + 1, (2 * y) + 1];

    /// <summary>Returns the mean of the color values of the drawn points of a bin, in the units of the column.</summary>
    /// <param name="x">The bin's column, from 0 to 127.</param>
    /// <param name="y">The bin's row, from 0 to 127.</param>
    /// <returns>The mean, or NaN for a bin without a drawn point.</returns>
    public double MeanAt(int x, int y)
    {
        var count = CountAt(x, y);
        return count == 0 ? double.NaN : _center + (_half * (Sums[(y * MeanTiles.Side) + x] / (double)count));
    }
}
