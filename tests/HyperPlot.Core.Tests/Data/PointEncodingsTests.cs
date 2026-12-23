using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The codes of a layer's points against the original columns and the scales of the CPU, a row at a time: the order, the
/// colors, the sizes, the points that are not drawn, and the mean of the squares of the diameters (design §5.5.2 "行 R3d2 の
/// エンコードの列", Issue #852).
/// </summary>
public sealed class PointEncodingsTests
{
    private const int Length = 20_000;

    /// <summary>The code of each point is the color and the diameter that the CPU gives the values of the row it came from.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 20,000 nested points, units of 256 points, and 3 workers. The index has the rows from 1,000 on.
    /// - The colors are whole numbers from 0 to 256 over the domain 0 to 256, so that every one lies on a boundary of the color
    ///   table, plus values past both ends; one row in 50 is NaN and one in 97 an infinity. The sizes are seeded over −1 to 5
    ///   with one NaN in 41 rows, over the domain 0 to 4 and the diameters 2 to 16.
    /// - The scales: "linear", "reverse", "diverging" (the middle at 100), "log" (the domain 10^0 to 10^3, where 0 and the
    ///   values below it do not map), "symlog", and "log size" (the colors of "linear", and the sizes over 10^−1 to 10^0.5,
    ///   where 0 and the values below it do not map).
    ///
    /// Steps:
    /// - Make the encodings and read the code of every point in runs of 1,000. Read the row of each point from the index.
    ///
    /// Expected:
    /// - A point is drawn exactly when ColorScale.Of is not transparent and SizeScale.Diameter is a number.
    /// - The color of the table at the code's place is ColorScale.Of of the row's value, and the diameter is SizeScale.Diameter
    ///   within a step of the size. The bits of the shape are 0.
    /// - DrawnCount is the number of the drawn points, and MeanSquaredDiameter the mean of the squares of their diameters.
    /// </remarks>
    [Theory]
    [InlineData("linear")]
    [InlineData("reverse")]
    [InlineData("diverging")]
    [InlineData("log")]
    [InlineData("symlog")]
    [InlineData("log size")]
    public void Codes_OfEachScale_AreTheColorsAndDiametersOfTheCpu(string kind)
    {
        var random = new Random(852);
        var (colors, sizes) = (new double[Length], new float[Length]);
        for (var i = 0; i < Length; i++)
        {
            colors[i] =
                i % 50 == 7 ? double.NaN
                : i % 97 == 3 ? double.NegativeInfinity
                : i % 97 == 4 ? double.PositiveInfinity
                : random.Next(-5, 262);
            sizes[i] = i % 41 == 0 ? float.NaN : (float)((random.NextDouble() * 6) - 1);
        }

        var map = EncodingRig.Places;
        var color = kind switch
        {
            "linear" or "log size" => EncodingRig.ColorsOf(Scale.Sequential(map), 0, 256),
            "reverse" => EncodingRig.ColorsOf(Scale.Sequential(map, Scale.Linear() with { Reverse = true }), 0, 256),
            "diverging" => EncodingRig.ColorsOf(Scale.Diverging(map, 100, Scale.Linear() with { Reverse = true }), 0, 256),
            "log" => EncodingRig.ColorsOf(Scale.Sequential(map, Scale.Log()), 0, 3),
            _ => EncodingRig.ColorsOf(Scale.Sequential(map, Scale.Symlog(2)), -1, 2),
        };
        var size = kind == "log size" ? EncodingRig.SizesOf(Scale.Size(Scale.Log()), -1, 0.5) : EncodingRig.SizesOf(Scale.Size(), 0, 4);

        var (xs, ys) = SpatialData.Nested(Length, seed: 1);
        using var rig = new EncodingRig(xs, ys, rows: new RowRange(1_000, long.MaxValue));
        using var colorColumn = Column.Wrap(colors);
        using var sizeColumn = Column.Wrap(sizes);
        var made = rig.Build(new PointEncodingInput(colorColumn, sizeColumn, PointEncodingMap.Of(color, size)));
        var snapshot = made.Acquire();
        try
        {
            Assert.False(snapshot.IsProvisional);
            var rows = RowsOf(rig.Points);
            Assert.Equal(Length - 1_000, rows.Length);
            var codes = CodesOf(snapshot, rows.Length);
            var (drawn, squares) = (0L, 0.0);
            var reverse = color.Inner!.Reverse;
            for (var i = 0; i < rows.Length; i++)
            {
                var expected = color.Of(colors[rows[i]]);
                var diameter = size.Diameter(sizes[rows[i]]);
                var shown = expected != default && !float.IsNaN(diameter);
                if (PointCode.IsDrawn(codes[i]) != shown)
                {
                    Assert.Fail($"The point {i} of row {rows[i]} is drawn: {!shown}; the CPU's color is {expected} and its diameter {diameter}.");
                }

                if (!shown)
                {
                    continue;
                }

                Assert.Equal(0U, codes[i] & 0xFE00);
                Assert.Equal(expected, map[PointCode.ColorOf(codes[i], reverse)]);
                Assert.Equal(diameter, PointCode.DiameterOf(codes[i], 2, 16), 14.0 / 65_534);
                drawn++;
                squares += (double)diameter * diameter;
            }

            Assert.InRange(drawn, 1, rows.Length - 1);
            Assert.Equal(drawn, snapshot.DrawnCount);
            Assert.Equal(squares / drawn, snapshot.MeanSquaredDiameter!.Value, 1e-4);
        }
        finally
        {
            snapshot.Release();
        }
    }

    /// <summary>A color or a size alone, and columns of every type, give the codes of the CPU.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 5,000 nested points. The value of row i is i mod 251, in a column of float, double, int, long, and byte; and a uniform
    ///   column whose value of row i is i. The domain is 0 to 250, and 0 to 4,999 for the uniform column.
    ///
    /// Steps:
    /// - Make the encodings with each column as the color alone, and as the size alone.
    ///
    /// Expected:
    /// - The color of each point is the CPU's color of its row's value, every point has the size 1, and there is no mean of the
    ///   diameters.
    /// - The diameter of each point is the CPU's, its color bits are 0, and there are no tiles of means.
    /// </remarks>
    [Theory]
    [InlineData("float")]
    [InlineData("double")]
    [InlineData("int")]
    [InlineData("long")]
    [InlineData("byte")]
    [InlineData("uniform")]
    public void Codes_OfOneColumnOfEachType_AreThoseOfTheCpu(string type)
    {
        const int Count = 5_000;
        var values = Enumerable.Range(0, Count).Select(i => i % 251).ToArray();
        Column column = type switch
        {
            "float" => Column.Wrap(values.Select(v => (float)v).ToArray()),
            "double" => Column.Wrap(values.Select(v => (double)v).ToArray()),
            "int" => Column.Wrap(values),
            "long" => Column.Wrap(values.Select(v => (long)v).ToArray()),
            "byte" => Column.Wrap(values.Select(v => (byte)v).ToArray()),
            _ => Column.Uniform(0.0, 1.0, Count),
        };
        using var owned = column as IDisposable;
        var uniform = type == "uniform";
        var high = uniform ? Count - 1 : 250;
        var color = EncodingRig.ColorsOf(Scale.Sequential(), 0, high);
        var size = EncodingRig.SizesOf(Scale.Size(), 0, high);
        var (xs, ys) = SpatialData.Nested(Count, seed: 2);
        using var rig = new EncodingRig(xs, ys);
        var colored = rig.Build(new PointEncodingInput(column, null, PointEncodingMap.Of(color, null))).Acquire();
        var sized = rig.Build(new PointEncodingInput(null, column, PointEncodingMap.Of(null, size))).Acquire();
        try
        {
            var rows = RowsOf(rig.Points);
            var (colorCodes, sizeCodes) = (CodesOf(colored, Count), CodesOf(sized, Count));
            for (var i = 0; i < Count; i++)
            {
                double value = uniform ? rows[i] : values[rows[i]];
                Assert.Equal(color.Of(value), color.Map![PointCode.ColorOf(colorCodes[i], reverse: false)]);
                Assert.Equal(1U, colorCodes[i] >> 16);
                Assert.Equal(size.Diameter(value), PointCode.DiameterOf(sizeCodes[i], 2, 16), 14.0 / 65_534);
                Assert.Equal(0U, sizeCodes[i] & 0xFFFF);
            }

            Assert.Null(colored.MeanSquaredDiameter);
            Assert.NotNull(colored.Means);
            Assert.NotNull(sized.MeanSquaredDiameter);
            Assert.Null(sized.Means);
        }
        finally
        {
            colored.Release();
            sized.Release();
        }
    }

    /// <summary>A constant column, a column of NaN, and an index without a point have their codes.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 2,000 points. A column that holds 7 in each row, with the domain 7 to 7 and with the domain 6.5 to 7.5; a column of NaN.
    /// - An index whose rows all have a NaN x, so that it has no point.
    ///
    /// Steps:
    /// - Make the encodings with the column as the color and as the size, and those of the index without a point.
    ///
    /// Expected:
    /// - Over 7 to 7 no point is drawn, for ColorScale.Of gives no color there; over 6.5 to 7.5 every point has the color 128
    ///   and the diameter of the middle size, √((2² + 16²) / 2).
    /// - With the column of NaN no point is drawn, and the mean of the squares is 0.
    /// - The encodings of no point end, hold no code, and refuse to read one.
    /// </remarks>
    [Fact]
    public void Codes_OfConstantAndMissingValues_FollowTheCpu()
    {
        const int Count = 2_000;
        var (xs, ys) = SpatialData.Nested(Count, seed: 3);
        using var rig = new EncodingRig(xs, ys);
        using var constant = Column.Wrap(Enumerable.Repeat(7.0, Count).ToArray());
        using var missing = Column.Wrap(Enumerable.Repeat(double.NaN, Count).ToArray());

        PointEncodingSnapshot Made(Column column, double low, double high)
        {
            var map = PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), low, high), EncodingRig.SizesOf(Scale.Size(), low, high));
            return rig.Build(new PointEncodingInput(column, column, map)).Acquire();
        }

        Assert.Equal(default, EncodingRig.ColorsOf(Scale.Sequential(), 7, 7).Of(7));
        var narrow = Made(constant, 7, 7);
        var wide = Made(constant, 6.5, 7.5);
        var none = Made(missing, 0, 1);
        Assert.Equal(0, narrow.DrawnCount);
        Assert.Equal(0, none.DrawnCount);
        Assert.Equal(0.0, none.MeanSquaredDiameter);
        Assert.All(CodesOf(none, Count), code => Assert.Equal(0U, code));
        Assert.Equal(Count, wide.DrawnCount);
        Assert.Equal(130, wide.MeanSquaredDiameter!.Value, 1e-9);
        Assert.All(CodesOf(wide, Count), code => Assert.Equal(128, PointCode.ColorOf(code, reverse: false)));
        narrow.Release();
        wide.Release();
        none.Release();

        using var empty = new EncodingRig(Enumerable.Repeat(double.NaN, Count).ToArray(), ys);
        var scales = PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), 0, 1), null);
        var nothing = empty.Build(new PointEncodingInput(constant, null, scales)).Acquire();
        Assert.True(nothing.IsFull);
        Assert.True(nothing.Read(0, 0).IsEmpty);
        Assert.Equal(0, nothing.CodeBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => nothing.Read(0, 1).Length);
        nothing.Release();
    }

    /// <summary>The codes, the mean of the squares, and the tiles are the same bytes whatever the number of workers.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 20,000 nested points with a seeded value each, one row in 13 NaN, and units of 256 points.
    ///
    /// Steps:
    /// - Make the encodings with 1, 3, and 8 workers.
    ///
    /// Expected:
    /// - The codes, the bits of MeanSquaredDiameter, and the sums and the counts of every tile are the same.
    /// </remarks>
    [Fact]
    public void Encodings_MadeByOneThreeAndEightWorkers_AreTheSameBytes()
    {
        var (xs, ys) = SpatialData.Nested(Length, seed: 4);
        var random = new Random(4);
        var values = Enumerable.Range(0, Length).Select(i => i % 13 == 0 ? double.NaN : (random.NextDouble() * 3) - 1).ToArray();
        var map = PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), -1, 2), EncodingRig.SizesOf(Scale.Size(), -1, 2));
        (uint[] Codes, double Squares, float[] Sums, ulong[] Counts)? first = null;
        foreach (var workers in (int[])[1, 3, 8])
        {
            using var rig = new EncodingRig(xs, ys, workers);
            using var column = Column.Wrap(values);
            var snapshot = rig.Build(new PointEncodingInput(column, column, map)).Acquire();
            var (sums, counts) = (new List<float>(), new List<ulong>());
            foreach (var row in rig.Points.Rows)
            {
                if (snapshot.Means!.TryGetTile(row.Code, row.Level, out var tile))
                {
                    sums.AddRange(tile.Sums);
                    for (var bin = 0; bin < MeanTiles.BinCount; bin++)
                    {
                        counts.Add(tile.CountAt(bin % MeanTiles.Side, bin / MeanTiles.Side));
                    }
                }
            }

            (uint[] Codes, double Squares, float[] Sums, ulong[] Counts) now = (
                CodesOf(snapshot, Length),
                snapshot.MeanSquaredDiameter!.Value,
                [.. sums],
                [.. counts]
            );
            snapshot.Release();
            if (first is not { } one)
            {
                first = now;
                Assert.True(sums.Count > 4 * MeanTiles.BinCount);
                continue;
            }

            Assert.True(one.Codes.AsSpan().SequenceEqual(now.Codes), $"The codes of {workers} workers differ.");
            Assert.Equal(one.Squares, now.Squares);
            Assert.True(one.Sums.AsSpan().SequenceEqual(now.Sums), $"The sums of {workers} workers differ.");
            Assert.True(one.Counts.AsSpan().SequenceEqual(now.Counts), $"The counts of {workers} workers differ.");
        }
    }

    /// <summary>Borrowing a snapshot, reading its codes, and reading its tiles allocates nothing.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The complete encodings of 5,000 points with tiles.
    ///
    /// Steps:
    /// - Borrow the snapshot, read the codes in runs of 500, find the tile of every row of the table and read a mean, and give
    ///   the snapshot back, 20 times as a warm-up; collect; 20 times more, counting the bytes this thread allocates.
    ///
    /// Expected:
    /// - The calls allocate 0 B, and each of the 40 rounds reads every code and finds a tile.
    /// </remarks>
    [Fact]
    public void Read_OfWarmEncodings_AllocatesNothing()
    {
        const int Count = 5_000;
        var (xs, ys) = SpatialData.Nested(Count, seed: 5);
        using var rig = new EncodingRig(xs, ys);
        using var column = Column.Wrap(xs);
        var made = rig.Build(
            new PointEncodingInput(
                column,
                column,
                PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), 0, 1), EncodingRig.SizesOf(Scale.Size(), 0, 1))
            )
        );
        var rows = rig.Points.Rows.ToArray();
        var (read, found) = (0L, 0);
        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var round = 0; round < 20; round++)
            {
                var snapshot = made.Acquire();
                for (var first = 0; first < Count; first += 500)
                {
                    foreach (var code in snapshot.Read(first, 500))
                    {
                        read += PointCode.IsDrawn(code) ? 1 : 0;
                    }
                }

                foreach (var row in rows)
                {
                    found += snapshot.Means!.TryGetTile(row.Code, row.Level, out var tile) && tile.MeanAt(3, 4) is not 1e9 ? 1 : 0;
                }

                snapshot.Release();
            }
        });
        Assert.Equal(40 * Count, read);
        Assert.True(found >= 40 && found % 40 == 0, $"{found} tiles were found.");
    }

    /// <summary>Encodings are refused without a column, a scale for each column, or a complete index.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A complete index of 1,000 points, a column of 1,000 values, and one of 999.
    ///
    /// Steps:
    /// - Ask for encodings without a column, with the short column, with a column and no scale, with a scale and no column, and
    ///   with units of 100 points; then for those of the empty snapshot an index lends before its build ends.
    ///
    /// Expected:
    /// - The five calls throw ArgumentException, and the last one InvalidOperationException.
    /// </remarks>
    [Fact]
    public void Build_WithInputThatDoesNotFit_Throws()
    {
        var (xs, ys) = SpatialData.Nested(1_000, seed: 6);
        using var rig = new EncodingRig(xs, ys);
        using var column = Column.Wrap(xs);
        using var shorter = Column.Wrap(xs[..999]);
        var scaled = PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), 0, 1), null);
        var plain = PointEncodingMap.Of(null, null);
        Assert.Throws<ArgumentException>(() => rig.Start(new PointEncodingInput(null, null, plain)));
        Assert.Throws<ArgumentException>(() => rig.Start(new PointEncodingInput(shorter, null, scaled)));
        Assert.Throws<ArgumentException>(() => rig.Start(new PointEncodingInput(column, null, plain)));
        Assert.Throws<ArgumentException>(() => rig.Start(new PointEncodingInput(null, column, scaled)));
        Assert.ThrowsAny<ArgumentException>(() => rig.Start(new PointEncodingInput(column, null, scaled), new PointEncodingTuning(100)));

        using var waiting = new SpatialRig();
        waiting.XStorage.Hold(0);
        var early = waiting.Start().Acquire();
        try
        {
            Assert.Throws<InvalidOperationException>(() => waiting.Pool.BuildPointEncodings(early, new PointEncodingInput(waiting.X, null, scaled)));
        }
        finally
        {
            early.Release();
            waiting.XStorage.Release(0);
        }
    }

    /// <summary>Returns the row of each point of an index.</summary>
    internal static long[] RowsOf(SpatialSnapshot points)
    {
        var rows = new long[points.PointCount];
        points.ReadRows(0, rows);
        return rows;
    }

    /// <summary>Returns the codes of a snapshot, read in runs of 1,000.</summary>
    internal static uint[] CodesOf(PointEncodingSnapshot snapshot, int count)
    {
        var codes = new uint[count];
        for (var first = 0; first < count; first += 1_000)
        {
            var length = Math.Min(1_000, count - first);
            snapshot.Read(first, length).CopyTo(codes.AsSpan(first));
        }

        return codes;
    }
}
