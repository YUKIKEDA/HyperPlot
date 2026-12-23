namespace HyperPlot.Tests;

/// <summary>What the levels of a surface know of their tiles where heights are not finite (design §13.5 "欠け", row K4).</summary>
public sealed class SurfaceHolesTests : IDisposable
{
    private readonly PlotWorkerPool _pool = new(3);

    public void Dispose() => _pool.Dispose();

    /// <summary>
    /// Beside, under, and over holes, a tile's deviations and holes are those of the full reference: no difference of a drawn
    /// cell is left out or lost in a NaN, and each cell that draws other than the grid counts with its whole size.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Surfaces of waves, noise, and spikes, along the columns and along the rows: 129 × 129 vertices with a straight mask
    ///   beside a jagged line (a hole's cell shares the line, and no cell under it is drawn); 8,193 × 70 with a NaN at a
    ///   corner of cells wider than a block and one at a corner of a stitched edge between such cells, 8 levels; 8,300 × 70
    ///   and 1,100 × 700 with seeded holes at any place and at the
    ///   vertices that coarse levels keep, 9 and 6 levels. Even and uneven steps, and x falling.
    ///
    /// Steps:
    /// - For every cell of every tile, take whether the level draws it, whether the grid draws the cells under it, and the
    ///   greatest difference of its triangles from the grid at every vertex and every crossing of edges. The same for each two
    ///   cells along an edge, with the triangles that only stitching draws.
    ///
    /// Expected:
    /// - Deviation and EdgeDeviations are at least the greatest difference of the cells without a hole, and at most that of
    ///   all places where both are drawn, within a float's step.
    /// - Hole is the largest cell that draws other than the grid, z over all finite heights under it; EdgeHole the same for the
    ///   two cells along an edge that have a height that is not finite and one that is. Both are 0 without such a cell.
    /// </remarks>
    [Theory]
    [InlineData("mask", 129, 129, true, false, 0, 2)]
    [InlineData("mask", 129, 130, true, false, 0, 3)]
    [InlineData("mask", 130, 129, false, true, 0, 3)]
    [InlineData("mask", 129, 130, false, false, 0, 3)]
    [InlineData("corner", 8193, 70, true, false, 0, 8)]
    [InlineData("corner", 70, 8193, false, false, 0, 8)]
    [InlineData("random", 8300, 70, true, false, 1, 9)]
    [InlineData("random", 70, 8300, true, false, 2, 9)]
    [InlineData("random", 8300, 70, false, true, 3, 9)]
    [InlineData("random", 70, 8300, false, false, 4, 9)]
    [InlineData("random", 1100, 700, true, false, 5, 6)]
    [InlineData("random", 700, 1100, false, false, 6, 6)]
    public void Tiles_KnowWhatTheReferenceFinds(string holes, int columns, int rows, bool even, bool xFalls, int seed, int levelCount)
    {
        using var scene = new SurfaceScene(columns, rows, even, seed: 30 + seed, xFalls);
        scene.Punch(holes, seed);
        scene.Levels.Update(_pool, scene.Space, wait: true);
        var layout = scene.Levels.Layout;
        var reference = scene.Reference();
        var (measured, found) = (0, 0);
        Assert.Equal(levelCount, layout.LevelCount);
        Parallel.For(
            0,
            layout.NodeCount,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = TestContext.Current.CancellationToken },
            at =>
            {
                var (level, column, row) = layout.TileOf(at);
                var node = scene.Levels.Nodes!.Items[at];
                var where = $"level {level}, tile ({column}, {row})";
                var own = SurfaceReference.Triangles(layout, level, column, row, SurfaceEdges.None);
                var expected = Expect(own, 1, 1, onlyMismatch: true);
                AssertKnown(expected, node.Deviation, node.Hole, where);
                Interlocked.Add(ref measured, expected.Least > 0 && expected.Hole != default ? 1 : 0);
                Interlocked.Add(ref found, node.Hole != default ? 1 : 0);

                var known = own.Select(Key).ToHashSet();
                var edgeHole = default((double X, double Y, double Z));
                for (var edge = 0; edge < 4; edge++)
                {
                    var hasNeighbor = edge switch
                    {
                        0 => row > 0,
                        1 => column < layout.TileColumns(level) - 1,
                        2 => row < layout.TileRows(level) - 1,
                        _ => column > 0,
                    };
                    if (hasNeighbor)
                    {
                        // Where the grid's end cuts the last two cells to one, the triangle on the edge can be the level's own.
                        var line = edge switch
                        {
                            0 => layout.GridRow(level, row * 64),
                            1 => layout.GridColumn(level, (column + 1) * 64),
                            2 => layout.GridRow(level, (row + 1) * 64),
                            _ => layout.GridColumn(level, column * 64),
                        };
                        bool OnEdge((int Column, int Row) v) => (edge % 2 == 0 ? v.Row : v.Column) == line;
                        var stitched = SurfaceReference
                            .Triangles(layout, level, column, row, (SurfaceEdges)(1 << edge))
                            .Where(t => !known.Contains(Key(t)) || t.Count(OnEdge) == 2)
                            .ToList();
                        var pairs = Expect(stitched, edge % 2 == 0 ? 2 : 1, edge % 2 == 0 ? 1 : 2, onlyMismatch: false);
                        AssertKnown(pairs with { Hole = default }, node.EdgeDeviations[edge], default, $"{where}, edge {edge}");
                        edgeHole = Larger(edgeHole, pairs.Hole);
                    }
                }

                AssertSize(edgeHole, node.EdgeHole, $"{where}, edges");

                // The triangles of cells, or of pairs of cells wide × high, by the rectangle of the grid they lie in.
                Expected Expect(List<(int Column, int Row)[]> triangles, int wide, int high, bool onlyMismatch)
                {
                    var (least, most, hole) = (0.0, 0.0, default((double, double, double)));
                    foreach (var cell in triangles.GroupBy(t => ((t.Min(v => v.Column) >> level) / wide, (t.Min(v => v.Row) >> level) / high)))
                    {
                        var (i, j) = (cell.Key.Item1 * wide, cell.Key.Item2 * high);
                        var (across, down) = (
                            (layout.GridColumn(level, i), layout.GridColumn(level, i + wide)),
                            (layout.GridRow(level, j), layout.GridRow(level, j + high))
                        );
                        var isWhole = reference.IsWhole(across, down);
                        foreach (var t in cell)
                        {
                            var difference = reference.Deviation(t, gaps: !isWhole);
                            (least, most) = (isWhole ? Math.Max(least, difference) : least, Math.Max(most, difference));
                        }

                        if (!isWhole)
                        {
                            var size = reference.SizeOf(across, down);
                            var counts = onlyMismatch ? size.Draws || reference.HasCorners(across, down) : size.Z >= 0;
                            hole = counts ? Larger(hole, (size.X, size.Y, size.Z)) : hole;
                        }
                    }

                    return new Expected(least, most, hole);
                }
            }
        );
        Assert.True(holes == "mask" || found > 0, "no hole found");
        Assert.True(holes != "random" || measured > 0, "no tile with a hole and a deviation");
    }

    /// <summary>
    /// Heights whose differences or slopes overflow a double give an infinite deviation, not NaN, which no limit would be below.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 8,193 × 70 heights of ±1e308 with seeded signs, on even and on uneven columns: 8 levels.
    /// - Heights of ±1 on columns 1e-310 apart, whose differences are small and whose slopes overflow.
    ///
    /// Steps:
    /// - Build the levels and read every tile above level 0.
    ///
    /// Expected:
    /// - Deviation is +∞; no EdgeDeviation is NaN; no tile has a hole.
    /// </remarks>
    [Theory]
    [InlineData(true, 1e308, null)]
    [InlineData(false, 1e308, null)]
    [InlineData(false, 1.0, 1e-310)]
    public void Deviations_OfHeightsThatOverflow_AreInfinite(bool even, double height, double? step)
    {
        var random = new Random(11);
        using var heights = Column.Wrap([.. Enumerable.Range(0, 8193 * 70).Select(_ => random.Next(2) == 0 ? height : -height)]);
        using var levels = SurfaceLevels.Of(heights, 8193);
        using var scene = new SurfaceScene(8193, 70, even, seed: 12);
        using var positions = Column.Wrap([.. Enumerable.Range(0, 8193).Select(i => i * (step ?? 1))]);
        var space = step is null ? scene.Space : new SurfaceSpace(new SurfaceAxis(positions, 0, null), scene.Y, 0, null);
        levels.Update(_pool, space, wait: true);
        for (var at = levels.Layout.Node(1, 0, 0); at < levels.Layout.NodeCount; at++)
        {
            var node = levels.Nodes!.Items[at];
            Assert.Equal(float.PositiveInfinity, node.Deviation);
            Assert.All(Enumerable.Range(0, 4), edge => Assert.False(float.IsNaN(node.EdgeDeviations[edge])));
            Assert.Equal((default, default), (node.Hole, node.EdgeHole));
        }
    }

    /// <summary>A change that makes a hole, or fills one, leaves the levels as a fresh build has them, wide cells included.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 139 × 16,500 vertices, 3 chunks, 10 levels whose cells are up to 512 rows high.
    ///
    /// Steps:
    /// - Build; set the height at (0, 12,288), a corner of cells of every level, to NaN and update; set it back and update.
    ///
    /// Expected:
    /// - After each update the levels equal fresh ones byte by byte, and not every row of blocks was measured; the top tile has
    ///   a hole after the first and none after the second.
    /// </remarks>
    [Fact]
    public void Update_OfAHole_EqualsAFreshBuild()
    {
        using var scene = new SurfaceScene(139, 16_500, even: true, seed: 13);
        var levels = scene.Levels;
        levels.Update(_pool, scene.Space, wait: true);
        Assert.Equal(10, levels.Layout.LevelCount);
        var before = scene.Values[12_288 * 139];
        foreach (var height in new[] { float.NaN, before })
        {
            scene.Values[12_288 * 139] = height;
            scene.Heights.Invalidate(12_288L * 139, 139);
            levels.Update(_pool, scene.Space, wait: true);
            Assert.InRange(levels.BlockRowsMeasured, 1, levels.Layout.TileRows(0) - 1);
            using var fresh = SurfaceLevels.Of(scene.Heights, scene.Columns);
            fresh.Update(_pool, scene.Space, wait: true);
            SurfaceLevelsTests.AssertSame(fresh, levels);
            Assert.Equal(float.IsNaN(height), levels.Nodes!.Items[levels.Layout.Node(9, 0, 0)].Hole != default);
        }
    }

    private static string Key((int Column, int Row)[] triangle) => string.Join(' ', triangle.Order());

    private static (double X, double Y, double Z) Larger((double X, double Y, double Z) a, (double X, double Y, double Z) b) =>
        (Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));

    private static void AssertKnown(Expected expected, float deviation, System.Numerics.Vector3 hole, string where)
    {
        Assert.True(deviation >= expected.Least - 1e-12, $"{where}: the deviation {deviation} is below {expected.Least}");
        Assert.True(deviation <= (expected.Most * 1.0000003) + 1e-12, $"{where}: the deviation {deviation} is above {expected.Most}");
        AssertSize(expected.Hole, hole, where);
    }

    // A float is at most a step above the double it stands for.
    private static void AssertSize((double X, double Y, double Z) expected, System.Numerics.Vector3 actual, string where)
    {
        foreach (var (size, known) in new[] { (expected.X, actual.X), (expected.Y, actual.Y), (expected.Z, actual.Z) })
        {
            Assert.True(known >= size && known <= size * 1.0000003, $"{where}: the hole {actual} is not {expected}");
        }
    }

    /// <summary>What the reference finds of a tile's cells.</summary>
    /// <param name="Least">The greatest difference of the cells without a hole.</param>
    /// <param name="Most">The greatest difference where both surfaces are drawn.</param>
    /// <param name="Hole">The largest cell that draws other than the grid.</param>
    private sealed record Expected(double Least, double Most, (double X, double Y, double Z) Hole);
}
