namespace HyperPlot.Tests;

/// <summary>
/// What a density draws of a cell of a layer with encodings, against a loop over every point: the counts of the drawn points in
/// the density tile's bins, and the means from the cell's tile or an ancestor's (design §5.5.2 "数の色の層の密度", row R3d2).
/// </summary>
public sealed class PaintedTileTests
{
    /// <summary>
    /// A bin's count is its points' share of the drawn points of its bin of the means, and its mean is that of those points,
    /// whichever level the budget left the means at.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 20,000 nested points, a density split of 256 points, units of 256 points. A color column, one value in 7 NaN; the same
    ///   with a share of the memory that leaves the root's means alone; a color column whose values are all there; and sizes
    ///   alone, one in 5 NaN.
    ///
    /// Steps:
    /// - For each cell with a density tile, ask for what is drawn of it, and count the points and the drawn points of the bin
    ///   of the means above each bin by a loop over the codes: a bin of the means is 2^s × 2^s bins of the density, s one more
    ///   than the levels up to the nearest cell with a tile of means.
    ///
    /// Expected:
    /// - Each count, read alone or with its row, is the points of the bin × the drawn ÷ the points of its bin of the means; the
    ///   mean and its count are the loop's, and the mean read with its row is the same.
    /// - The largest count of the whole cell is that of the loop, at most 1/256 of a point more.
    /// - With the small share a cell of level 2 or more reads the root's means.
    /// </remarks>
    [Theory]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    [InlineData("whole", false)]
    [InlineData("whole", true)]
    [InlineData("sizes", false)]
    public void Painted_OfEveryTile_IsTheShareOfTheDrawnPoints(string kind, bool capped)
    {
        var (xs, ys) = SpatialData.Nested(20_000, seed: 41, depth: 2);
        var random = new Random(41);
        var values = xs.Select((_, i) => kind == "missing" && i % 7 == 0 ? double.NaN : random.NextDouble()).ToArray();
        var sizes = xs.Select((_, i) => kind == "sizes" && i % 5 == 0 ? double.NaN : 1.0).ToArray();
        using var colors = Column.Wrap(values);
        using var sizeColumn = Column.Wrap(sizes);
        using var rig = new EncodingRig(xs, ys);
        var input =
            kind == "sizes"
                ? new PointEncodingInput(null, sizeColumn, PointEncodingMap.Of(null, EncodingRig.SizesOf(Scale.Size(), 0, 1)))
                : new PointEncodingInput(colors, null, PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), 0, 1), null));
        var snapshot = rig.Build(input, EncodingRig.Small with { TotalShare = capped ? 1e-9 : 1e6 }).Acquire();
        var means = snapshot.Means!;
        Assert.Equal(kind != "sizes", means.HasMeans);
        Assert.Equal(kind == "whole", means.CountsAll);
        var (_, _, rows) = SpatialReference.ReadAll(rig.Points);
        var points = Codes(rig.Points)
            .Select((code, i) => (Code: code, Drawn: double.IsFinite(values[rows[i]]) && double.IsFinite(sizes[rows[i]]), Value: values[rows[i]]))
            .ToArray();
        var (tiles, deepest) = (0, 0);
        var line = new double[DensityTiles.Side];
        var rowOfMeans = new double[MeanTiles.Side];
        foreach (var cell in rig.Points.Rows)
        {
            if (!rig.Points.Tiles!.TryGetTile(cell.Code, cell.Level, out var density))
            {
                continue;
            }

            Assert.True(means.TryGetPainted(cell.Code, cell.Level, out var tile));
            tiles++;
            var up = 0;
            while (!means.TryGetTile(cell.Code >> (2 * up), cell.Level - up, out _))
            {
                up++;
            }

            deepest = Math.Max(deepest, up);
            Assert.Equal(Math.Min(DensityTiles.Side, 2 << up), tile.BinsPerMean);
            var level = cell.Level - up + 7;
            var bins = points
                .GroupBy(p => SpatialReference.CellAt(p.Code, level))
                .ToDictionary(
                    g => g.Key,
                    g =>
                        (
                            All: g.Count(),
                            Drawn: g.Count(p => p.Drawn),
                            Mean: g.Where(p => p.Drawn).Select(p => p.Value).DefaultIfEmpty(double.NaN).Average()
                        )
                );
            var most = 0.0;
            for (var y = 0; y < DensityTiles.Side; y++)
            {
                tile.ReadCounts(y, line);
                if (kind != "sizes")
                {
                    tile.ReadMeans(y, rowOfMeans);
                }

                for (var x = 0; x < DensityTiles.Side; x++)
                {
                    var code = (cell.Code << 16) | SpatialCode.Interleave((uint)x, (uint)y);
                    var bin = bins.GetValueOrDefault(code >> (2 * (cell.Level + 8 - level)), (All: 1, Drawn: 0, Mean: double.NaN));
                    var count = density[x, y] * (bin.Drawn / (double)bin.All);
                    most = Math.Max(most, count);
                    var (mean, drawn) = tile.MeanAt(x, y);
                    if (
                        Math.Abs(line[x] - count) > 1e-9 * (1 + count)
                        || line[x] != tile.CountAt(x, y)
                        || drawn != (ulong)bin.Drawn
                        || (kind != "sizes" && !rowOfMeans[x / tile.BinsPerMean].Equals(mean))
                        || !(kind == "sizes" || bin.Drawn == 0 ? double.IsNaN(mean) : Math.Abs(mean - bin.Mean) < 1e-6)
                    )
                    {
                        Assert.Fail(
                            $"Bin ({x}, {y}) of the cell {cell.Code} of level {cell.Level} is {line[x]} points, {drawn} of the mean {mean}; the loop finds {count}, {bin}."
                        );
                    }
                }
            }

            var largest = tile.LargestInBox(0, 0, 1, 1, new SpatialRect(0, 1, 0, 1));
            Assert.InRange(largest, most - 1e-9, most + (1 / 256.0) + 1e-9);
        }

        snapshot.Release();
        Assert.True(tiles >= 5, $"{tiles} tiles.");
        Assert.True(!capped || deepest >= 2, $"The means were at most {deepest} levels up.");
    }

    /// <summary>A layer of no density tile has its root's means: a bin of the density is a quarter of the drawn points of a bin of them.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 5,000 nested points under a density split of 1e6 points, so that no cell has a density tile; a color column with one
    ///   value in 7 NaN.
    ///
    /// Steps:
    /// - Ask for what is drawn of the root and of a cell of level 1.
    ///
    /// Expected:
    /// - The root's bins are 2 × 2 to a bin of the means and add up to the drawn points; the other cell has nothing.
    /// </remarks>
    [Fact]
    public void Painted_WithoutADensityTile_IsOfTheRootsMeans()
    {
        var (xs, ys) = SpatialData.Nested(5_000, seed: 42, depth: 2);
        var random = new Random(42);
        using var colors = Column.Wrap(xs.Select((_, i) => i % 7 == 0 ? double.NaN : random.NextDouble()).ToArray());
        using var rig = new EncodingRig(xs, ys, split: 1_000_000);
        var map = PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), 0, 1), null);
        var snapshot = rig.Build(new PointEncodingInput(colors, null, map)).Acquire();

        Assert.Equal(0, rig.Points.Tiles!.TileCount);
        Assert.False(snapshot.Means!.TryGetPainted(0, 1, out _));
        Assert.True(snapshot.Means.TryGetPainted(0, 0, out var tile));
        var sum = 0.0;
        var most = 0.0;
        var line = new double[DensityTiles.Side];
        for (var y = 0; y < DensityTiles.Side; y++)
        {
            tile.ReadCounts(y, line);
            for (var x = 0; x < DensityTiles.Side; x++)
            {
                Assert.Equal(tile.MeanAt(x, y).Count / 4.0, tile.CountAt(x, y));
                Assert.Equal(tile.CountAt(x, y), line[x]);
                sum += tile.CountAt(x, y);
                most = Math.Max(most, tile.CountAt(x, y));
            }
        }

        Assert.Equal(snapshot.DrawnCount, sum);
        Assert.Equal(most, tile.LargestInBox(0, 0, 1, 1, new SpatialRect(0, 1, 0, 1)));
        snapshot.Release();
    }

    // The code of each point's grid cell, in the copy's order.
    private static ulong[] Codes(SpatialSnapshot points)
    {
        var (x, y, _) = SpatialReference.ReadAll(points);
        var (xr, yr) = (points.XRange, points.YRange);
        return
        [
            .. x.Select(
                (_, i) => SpatialReference.Code(SpatialReference.Cell(x[i], xr.Lower, xr.Upper), SpatialReference.Cell(y[i], yr.Lower, yr.Upper))
            ),
        ];
    }
}
