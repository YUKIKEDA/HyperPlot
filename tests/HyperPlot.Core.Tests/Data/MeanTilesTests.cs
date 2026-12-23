namespace HyperPlot.Tests;

/// <summary>
/// The tiles of the means of the color values against the brute force over every point: the bins, the points that are not
/// drawn, the agreement of the levels, the values far from 0, and the budget (design §5.5.2 "平均の色のタイル", Issue #499
/// decisions 8, 31, and 32).
/// </summary>
public sealed class MeanTilesTests
{
    /// <summary>The mean and the count of every bin of every tile are those of the drawn points in it.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Leaves of 16 points, a density split of 256 points, units of 256 points, 3 workers, and no limit of the memory.
    ///   20,000 nested points; "coincident" adds 3,000 points at one place, more than the split.
    /// - "plain": the value is a wave over x with seeded noise. "missing": one value in 7 is NaN or infinite. "sizes": every
    ///   value is there and one size in 5 is NaN. "constant": every value is 1,234.5. "times": whole nanoseconds within one hour
    ///   of the year 2026, near 1.8e18, whose float32 steps are 1.4e11 (2 minutes). "huge": values from −1.7e308 to 1.7e308,
    ///   whose range and sums are not doubles. "marker": values from 1 to 100 under a logarithmic color scale, which does not
    ///   map the −1e10 of one row and the −3.4e38 of another, so that they are not drawn.
    ///
    /// Steps:
    /// - Make the encodings. For each density tile, ask for the tile of the means of its cell, and compute the bins by a loop
    ///   over every point: its cell 7 levels below by the formula of the design, a bit at a time.
    ///
    /// Expected:
    /// - Each density tile has a tile of means, and there are at least 5, on 2 levels or more.
    /// - CountAt is the number of the drawn points of the bin. A bin without one has the mean NaN.
    /// - MeanAt is the mean of the loop within 2^-20 of the range of the values, 1/4,096 of a step of the color table, and the
    ///   rounding of the loop, 2^-53 of the value for each point it adds: under 1e-12 for the points here.
    /// </remarks>
    [Theory]
    [InlineData("plain")]
    [InlineData("coincident")]
    [InlineData("missing")]
    [InlineData("sizes")]
    [InlineData("constant")]
    [InlineData("times")]
    [InlineData("huge")]
    [InlineData("marker")]
    public void Tiles_OfEachKindOfValues_HoldTheMeanOfTheDrawnPointsOfEachBin(string kind)
    {
        var (xs, ys) = SpatialData.Nested(20_000, seed: 31, depth: 2);
        if (kind == "coincident")
        {
            xs = [.. xs, .. Enumerable.Repeat(0.3, 3_000)];
            ys = [.. ys, .. Enumerable.Repeat(0.4, 3_000)];
        }

        var random = new Random(31);
        var values = new double[xs.Length];
        for (var i = 0; i < values.Length; i++)
        {
            var share = (0.35 * (1 + Math.Sin(xs[i] * 9))) + (0.3 * random.NextDouble());
            values[i] = kind switch
            {
                "missing" when i % 7 == 0 => i % 2 == 0 ? double.NaN : double.PositiveInfinity,
                "constant" => 1_234.5,
                "times" => Math.Floor(1_798_000_000_000_000_000 + (share * 3.6e12)),
                "huge" => (share - 0.5) * 2 * 1.7e308,
                "marker" when i is 100 or 9_000 => i == 100 ? -1e10 : -3.4e38,
                "marker" => 1 + (99 * share),
                _ => share,
            };
        }

        var sizes = values.Select((_, i) => kind == "sizes" && i % 5 == 0 ? double.NaN : 1.0).ToArray();
        using var column = Column.Wrap(values);
        using var sizeColumn = Column.Wrap(sizes);
        using var rig = new EncodingRig(xs, ys);
        var color =
            kind == "marker" ? EncodingRig.ColorsOf(Scale.Sequential(scale: Scale.Log()), 0, 2) : EncodingRig.ColorsOf(Scale.Sequential(), 0, 1);
        var map = PointEncodingMap.Of(color, EncodingRig.SizesOf(Scale.Size(), 0, 1));
        var snapshot = rig.Build(new PointEncodingInput(column, sizeColumn, map)).Acquire();
        try
        {
            var points = Points(rig.Points, row => Mapped(values[row]) && double.IsFinite(sizes[row]) ? values[row] : double.NaN);
            var finite = values.Where(Mapped).ToArray();
            var tolerance = Math.ScaleB((finite.Max() / 2) - (finite.Min() / 2), -19) + (1e-12 * Math.Abs(finite.Max()));
            var means = snapshot.Means!;
            Assert.Equal(rig.Points.Tiles!.TileCount, means.TileCount);
            Assert.Equal(-1, means.StoppedLevel);
            var (tiles, levels, bytes) = (0, new HashSet<int>(), 0L);
            foreach (var row in rig.Points.Rows)
            {
                if (!rig.Points.Tiles.TryGetTile(row.Code, row.Level, out _))
                {
                    Assert.False(means.TryGetTile(row.Code, row.Level, out _));
                    continue;
                }

                Assert.True(means.TryGetTile(row.Code, row.Level, out var tile));
                tiles++;
                levels.Add(row.Level);
                var largest = 0UL;
                foreach (var (bin, (count, mean)) in Brute(points, row.Code, row.Level))
                {
                    var (x, y) = (bin % MeanTiles.Side, bin / MeanTiles.Side);
                    largest = Math.Max(largest, (ulong)count);
                    if (
                        tile.CountAt(x, y) != (ulong)count
                        || !(Math.Abs(tile.MeanAt(x, y) - mean) <= tolerance || (count == 0 && double.IsNaN(tile.MeanAt(x, y))))
                    )
                    {
                        Assert.Fail(
                            $"Bin ({x}, {y}) of the cell {row.Code} of level {row.Level} has {tile.CountAt(x, y)} points of the mean {tile.MeanAt(x, y):R}; the loop finds {count} of {mean:R}."
                        );
                    }
                }

                bytes +=
                    16
                    + (MeanTiles.BinCount * 4)
                    + (kind is "missing" or "sizes" or "marker" ? MeanTiles.BinCount * (long)DensityTiles.BytesPerBinFor(largest) : 0);
            }

            Assert.True(tiles >= 5 && levels.Count >= 2, $"{tiles} tiles on {levels.Count} levels.");

            // Where some point is not drawn, 257 largest counts of 8 B a tile too: of its 256 blocks and of the tile.
            bytes += kind is "missing" or "sizes" or "marker" ? 257 * 8 * tiles : 0;
            Assert.Equal(bytes, means.ByteCount);
            Assert.False(means.TryGetTile(ulong.MaxValue, 3, out _));
        }
        finally
        {
            snapshot.Release();
        }

        bool Mapped(double value) => double.IsFinite(value) && (kind != "marker" || value > 0);
    }

    /// <summary>A bin of a tile is the sum of the four bins of its child's tile: the levels agree as the counts do.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 20,000 nested points with seeded values, one in 7 NaN, and a density split of 256.
    ///
    /// Steps:
    /// - For each cell with a tile whose child has a tile, compare the quadrant of the child with the child's bins.
    ///
    /// Expected:
    /// - The count of a bin is the sum of the four counts, and its sum is the four sums added as doubles and rounded once to a
    ///   float. At least 4 children were compared.
    /// </remarks>
    [Fact]
    public void Tiles_OfAParentAndItsChild_Agree()
    {
        var (xs, ys) = SpatialData.Nested(20_000, seed: 32, depth: 2);
        var random = new Random(32);
        var values = xs.Select((_, i) => i % 7 == 0 ? double.NaN : random.NextDouble()).ToArray();
        using var column = Column.Wrap(values);
        using var rig = new EncodingRig(xs, ys);
        var map = PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), 0, 1), null);
        var snapshot = rig.Build(new PointEncodingInput(column, null, map)).Acquire();
        var compared = 0;
        foreach (var row in rig.Points.Rows)
        {
            if (!snapshot.Means!.TryGetTile(row.Code, row.Level, out var parent))
            {
                continue;
            }

            for (var quadrant = 0; quadrant < 4; quadrant++)
            {
                if (!snapshot.Means.TryGetTile((row.Code << 2) | (uint)quadrant, row.Level + 1, out var child))
                {
                    continue;
                }

                compared++;
                for (var bin = 0; bin < 64 * 64; bin++)
                {
                    var (x, y) = (bin % 64, bin / 64);
                    var (left, top) = ((quadrant & 1) * 64, (quadrant >> 1) * 64);
                    var (count, sum) = (0UL, 0.0);
                    foreach (var (dx, dy) in ((int, int)[])[(0, 0), (1, 0), (0, 1), (1, 1)])
                    {
                        count += child.CountAt((2 * x) + dx, (2 * y) + dy);
                        sum += child.Sums[(((2 * y) + dy) * MeanTiles.Side) + (2 * x) + dx];
                    }

                    Assert.Equal(count, parent.CountAt(left + x, top + y));
                    Assert.Equal((float)sum, parent.Sums[((top + y) * MeanTiles.Side) + left + x]);
                }
            }
        }

        snapshot.Release();
        Assert.True(compared >= 4, $"{compared} children were compared.");
    }

    /// <summary>The deepest levels are left out when the table, the density tiles, and the means pass their share of the source.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 20,000 nested points: 480,000 B of x, y, and the color column, all of doubles. The means have tiles on 3 levels or more
    ///   without a limit.
    /// - Shares that leave room for the first level alone, for all the levels but the last, for all of them, for all of them
    ///   without the last byte, and for less than the first level. They are computed from the bytes of each level: 16 B and
    ///   65,536 B a tile.
    /// - The same with a value in 7 NaN, where a tile has 16,384 counts more, whose width is taken from the largest bin of the
    ///   density tile, and 2,056 B of largest counts whether it stays or not; with a uniform column as the color, which stores
    ///   nothing; and with the layer's own x or y as the color, which P-8 counts once: the source of these three is 320,000 B.
    ///
    /// Steps:
    /// - Make the encodings with each share.
    ///
    /// Expected:
    /// - The means have every tile of the levels that fit and no other, StoppedLevel is the first level left out or −1, and
    ///   the table, the density tiles, and the means fit the share, but the first level stays whatever the share: the color of
    ///   every bin comes from it at least.
    /// - The tiles that stay are the same as without a limit.
    /// </remarks>
    [Theory]
    [InlineData("plain")]
    [InlineData("missing")]
    [InlineData("uniform")]
    [InlineData("x")]
    [InlineData("y")]
    public void Tiles_PastTheShareOfTheSource_LeaveOutTheDeepestLevels(string kind)
    {
        const int Count = 20_000;
        var (xs, ys) = SpatialData.Nested(Count, seed: 33, depth: 2);
        var random = new Random(33);
        using var own = Column.Wrap(xs.Select((_, i) => kind == "missing" && i % 7 == 0 ? double.NaN : random.NextDouble()).ToArray());
        using var rig = new EncodingRig(xs, ys);
        var column = kind switch
        {
            "uniform" => Column.Uniform(0.0, 1.0, Count),
            "x" => rig.Index.X,
            "y" => rig.Index.Y,
            _ => own,
        };
        var input = new PointEncodingInput(column, null, PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), 0, 1), null));
        var points = rig.Points;
        var perLevel = new SortedDictionary<int, (int Tiles, long Bytes)>();
        foreach (var row in points.Rows)
        {
            if (points.Tiles!.TryGetTile(row.Code, row.Level, out var density))
            {
                // A bin of the means holds no more points than four of the largest bin of the density tile.
                var most = Math.Min(4 * density.Largest, (ulong)row.Count);
                var counts = kind == "missing" ? MeanTiles.BinCount * (long)DensityTiles.BytesPerBinFor(most) : 0;
                var before = perLevel.GetValueOrDefault(row.Level);
                perLevel[row.Level] = (before.Tiles + 1, before.Bytes + 16 + 65_536 + counts);
            }
        }

        Assert.True(perLevel.Count >= 3, $"The tiles are on {perLevel.Count} levels.");
        long source = Count * (kind is "plain" or "missing" ? 24 : 16);
        var first = perLevel[0].Bytes;
        var largest = kind == "missing" ? 257 * 8 * points.Tiles!.TileCount : 0;
        var fixedBytes = (points.Rows.Length * 32L) + points.Tiles!.ByteCount + largest;
        var all = rig.Build(input).Acquire();
        Assert.Equal(points.Tiles.TileCount, all.Means!.TileCount);

        var total = perLevel.Values.Sum(level => level.Bytes);
        (long Bytes, int Levels)[] budgets =
        [
            (first, 1),
            (total - perLevel.Values.Last().Bytes, perLevel.Count - 1),
            (total, perLevel.Count),
            (total - 1, perLevel.Count - 1),
            (first - 1, 1),
        ];
        foreach (var (bytes, levels) in budgets)
        {
            // Half a byte more, so that the product of the share and the source rounds down to the bytes.
            var tuning = EncodingRig.Small with { TotalShare = (fixedBytes + bytes + 0.5) / source };
            var capped = rig.Build(input, tuning).Acquire();
            Assert.Equal(perLevel.Values.Take(levels).Sum(level => level.Tiles), capped.Means!.TileCount);
            Assert.Equal(levels == perLevel.Count ? -1 : levels, capped.Means.StoppedLevel);
            Assert.True(
                capped.Means.ByteCount - largest <= Math.Max(first, bytes),
                $"The means take {capped.Means.ByteCount - largest} B of {bytes} B."
            );
            foreach (var row in points.Rows)
            {
                var stays = points.Tiles.TryGetTile(row.Code, row.Level, out _) && row.Level < levels;
                Assert.Equal(stays, capped.Means.TryGetTile(row.Code, row.Level, out var kept));
                if (stays)
                {
                    Assert.True(all.Means.TryGetTile(row.Code, row.Level, out var whole));
                    for (var bin = 0; bin < MeanTiles.BinCount; bin++)
                    {
                        // A level whose children were left out reads their points: the last bits of a sum may differ.
                        var (x, y) = (bin % MeanTiles.Side, bin / MeanTiles.Side);
                        Assert.Equal(whole.CountAt(x, y), kept.CountAt(x, y));
                        Assert.Equal(whole.Sums[bin], kept.Sums[bin], 1e-6 * (1 + whole.CountAt(x, y)));
                    }
                }
            }

            capped.Release();
        }

        all.Release();
    }

    // The code of each point's grid cell and its value, or NaN for a point that is not drawn.
    private static (ulong Code, double Value)[] Points(SpatialSnapshot points, Func<long, double> valueOf)
    {
        var (x, y, rows) = SpatialReference.ReadAll(points);
        var (xr, yr) = (points.XRange, points.YRange);
        return
        [
            .. x.Select(
                (_, i) =>
                    (
                        SpatialReference.Code(SpatialReference.Cell(x[i], xr.Lower, xr.Upper), SpatialReference.Cell(y[i], yr.Lower, yr.Upper)),
                        valueOf(rows[i])
                    )
            ),
        ];
    }

    // The points and the mean of each of the 128 × 128 bins of a cell. The mean is taken of the values divided by their
    // number, so that the values near the ends of the doubles do not overflow.
    private static IEnumerable<(int Bin, (int Count, double Mean) Of)> Brute((ulong Code, double Value)[] points, ulong cell, int level)
    {
        var bins = new List<double>[MeanTiles.BinCount];
        foreach (var (code, value) in points)
        {
            if (double.IsNaN(value) || SpatialReference.CellAt(code, level) != cell)
            {
                continue;
            }

            var below = SpatialReference.CellAt(code, level + 7);
            var (x, y) = (0, 0);
            for (var bit = 0; bit < 7; bit++)
            {
                x |= (int)((below >> (2 * bit)) & 1) << bit;
                y |= (int)((below >> ((2 * bit) + 1)) & 1) << bit;
            }

            (bins[(y * 128) + x] ??= []).Add(value);
        }

        for (var bin = 0; bin < bins.Length; bin++)
        {
            var values = bins[bin] ?? [];
            yield return (bin, (values.Count, values.Count == 0 ? double.NaN : values.Sum(value => value / values.Count)));
        }
    }
}
