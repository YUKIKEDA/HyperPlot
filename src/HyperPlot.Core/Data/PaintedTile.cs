namespace HyperPlot;

/// <summary>
/// What a density draws of one cell of a layer with encodings (design §5.5.2 "数の色の層の密度"): the number of the drawn
/// points of each of the 256 × 256 bins of its density tile, and the mean of their color values. A view over the memory of the
/// index's snapshot and of the encodings'.
/// </summary>
/// <remarks>
/// The means have half the bins of a density tile on a side, or fewer where the budget left the cell's tile out and an
/// ancestor's answers. Where some point is not drawn, the count of a bin is its share of the drawn points of its bin of the
/// means: the points of the density's bin × the drawn points of the mean's bin ÷ the points of the mean's bin. So the counts of
/// the bins of one mean add up to its drawn points exactly.
/// </remarks>
internal readonly ref struct PaintedTile
{
    // A count of the largest ones is kept in 1/256 of a point: a bin's share of the drawn points is not a whole number.
    private const double Parts = 256;
    private const int Side = DensityTiles.Side;

    private readonly DensityTile _density;
    private readonly MeanTile _means;
    private readonly int _shift;
    private readonly long _left;
    private readonly long _bottom;
    private readonly ReadOnlySpan<ulong> _largest;

    /// <summary>Initializes a new instance of the <see cref="PaintedTile"/> struct.</summary>
    /// <param name="density">The density tile, or the default for a root that has none.</param>
    /// <param name="means">The tile of the means of the cell or of its nearest ancestor that has one.</param>
    /// <param name="up">The levels from the cell to that ancestor.</param>
    /// <param name="column">The cell's column among the cells of its level in the ancestor.</param>
    /// <param name="row">The cell's row among them.</param>
    /// <param name="largest">The largest count of each block of 16 × 16 bins and then of the tile, or empty when they are the density tile's own.</param>
    internal PaintedTile(DensityTile density, MeanTile means, int up, int column, int row, ReadOnlySpan<ulong> largest)
    {
        _density = density;
        _means = means;
        _shift = up + 1;
        _largest = largest;
        (_left, _bottom) = ((long)column * Side, (long)row * Side);
    }

    /// <summary>Gets a value indicating whether every bin's count is the density tile's own: every point is drawn.</summary>
    public bool CountsAll => !_means.HasCounts;

    /// <summary>Gets the bins of the density tile that one bin of the means covers on a side.</summary>
    public int BinsPerMean => 1 << Math.Min(_shift, DensityTiles.BinLevels);

    /// <summary>Gets the levels from the cell to a bin of the means: less than 0 when a bin is larger than the cell.</summary>
    public int MeanLevels => DensityTiles.BinLevels - _shift;

    /// <summary>Returns the number of the drawn points of a bin of the density tile.</summary>
    /// <param name="x">The bin's column, from 0 to 255.</param>
    /// <param name="y">The bin's row, from 0 to 255.</param>
    /// <returns>The number, which is not whole where some point near is not drawn.</returns>
    public double CountAt(int x, int y) => CountsAll ? _density[x, y] : Share(x, y, MeanColumn(x), MeanRow(y));

    /// <summary>Returns the mean of the color values of the drawn points around a bin of the density tile, and their number.</summary>
    /// <param name="x">The bin's column, from 0 to 255.</param>
    /// <param name="y">The bin's row, from 0 to 255.</param>
    /// <returns>The mean, NaN for no point or for a layer without a color column, and the number of the drawn points it is of.</returns>
    public (double Mean, ulong Count) MeanAt(int x, int y)
    {
        var (column, row) = (MeanColumn(x), MeanRow(y));
        return (_means.Sums.IsEmpty ? double.NaN : _means.MeanAt(column, row), _means.CountAt(column, row));
    }

    /// <summary>Returns the largest count of the drawn points of a bin in a part of the cell's box, as <see cref="DensityTile.LargestInBox"/> does.</summary>
    /// <param name="cornerX">The cell's box's least x, in the units of <paramref name="part"/>.</param>
    /// <param name="cornerY">The cell's box's least y.</param>
    /// <param name="extentX">The cell's box's width.</param>
    /// <param name="extentY">The cell's box's height.</param>
    /// <param name="part">The part, its least corner first.</param>
    /// <returns>The count.</returns>
    public double LargestInBox(double cornerX, double cornerY, double extentX, double extentY, in SpatialRect part)
    {
        if (CountsAll)
        {
            return _density.LargestInBox(cornerX, cornerY, extentX, extentY, part);
        }

        return new DensityTile(default, sizeof(ulong), _largest[^1], _largest[..^1]).LargestInBox(cornerX, cornerY, extentX, extentY, part) / Parts;
    }

    /// <summary>Finds the largest count of each block of 16 × 16 bins, and then of the tile, in 1/256 of a point.</summary>
    /// <param name="largest">Where they go: <see cref="MeanTiles.PaintedValues"/> of them.</param>
    public void FindLargest(Span<ulong> largest)
    {
        largest.Clear();
        Span<double> counts = stackalloc double[Side];
        for (var y = 0; y < Side; y++)
        {
            ReadCounts(y, counts);
            var blocks = largest.Slice(y / DensityTiles.BlockSide * DensityTiles.BlocksPerSide, DensityTiles.BlocksPerSide);
            for (var x = 0; x < counts.Length; x++)
            {
                blocks[x / DensityTiles.BlockSide] = Math.Max(blocks[x / DensityTiles.BlockSide], (ulong)Math.Ceiling(counts[x] * Parts));
            }
        }

        foreach (var most in largest[..^1])
        {
            largest[^1] = Math.Max(largest[^1], most);
        }
    }

    /// <summary>Reads the counts of the drawn points of a row of the bins.</summary>
    /// <param name="y">The row, from 0 to 255.</param>
    /// <param name="counts">Where they go: 256 of them.</param>
    public void ReadCounts(int y, Span<double> counts)
    {
        counts = counts[..Side];
        if (CountsAll)
        {
            _density.Read(0, y, counts);
            return;
        }

        // The bins of one mean follow one another, so its share is found once for them.
        var step = BinsPerMean;
        Span<double> shares = stackalloc double[MeanTiles.Side];
        shares = shares[..(Side / step)];
        ReadShares(y, shares);
        if (_density.Bins.IsEmpty)
        {
            counts.Fill(1);
        }
        else
        {
            _density.Read(0, y, counts);
        }

        for (var bin = 0; bin < shares.Length; bin++)
        {
            foreach (ref var count in counts.Slice(bin * step, step))
            {
                count *= shares[bin];
            }
        }
    }

    /// <summary>Reads the means of the color values around a row of the bins, one for each <see cref="BinsPerMean"/> bins.</summary>
    /// <param name="y">The row of the density tile's bins, from 0 to 255.</param>
    /// <param name="means">Where they go: 256 / <see cref="BinsPerMean"/> of them, NaN for no drawn point.</param>
    public void ReadMeans(int y, Span<double> means) => _means.ReadMeans(MeanColumn(0), MeanRow(y), means[..(Side / BinsPerMean)]);

    // The column and the row of the bin of the means that holds a bin of the density tile.
    private int MeanColumn(int x) => (int)((_left + x) >> _shift);

    private int MeanRow(int y) => (int)((_bottom + y) >> _shift);

    private double Share(int x, int y, int column, int row) => (_density.Bins.IsEmpty ? 1 : _density[x, y]) * ShareOf(column, row);

    // ShareOf for each bin of the means along a row of the bins.
    private void ReadShares(int y, Span<double> shares)
    {
        var (column, row) = (MeanColumn(0), MeanRow(y));
        _means.ReadCounts(column, row, shares);
        Span<double> points = stackalloc double[MeanTiles.Side];
        points = points[..shares.Length];
        if (_density.Bins.IsEmpty)
        {
            points.Fill(4);
        }
        else
        {
            _means.ReadPoints(column, row, points);
        }

        for (var bin = 0; bin < shares.Length; bin++)
        {
            shares[bin] = points[bin] == 0 ? 0 : shares[bin] / points[bin];
        }
    }

    // What a count of the density tile is multiplied by to be of the drawn points; without a density tile, the drawn points of
    // one of the four bins that the mean's bin is.
    private double ShareOf(int column, int row)
    {
        if (_density.Bins.IsEmpty)
        {
            return _means.CountAt(column, row) / 4.0;
        }

        var points = _means.PointsAt(column, row);
        return points == 0 ? 0 : _means.CountAt(column, row) / (double)points;
    }
}
