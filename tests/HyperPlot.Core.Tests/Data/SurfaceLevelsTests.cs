using System.Runtime.InteropServices;

namespace HyperPlot.Tests;

/// <summary>The levels of a surface and what they know of their tiles (design §13.5, row K4).</summary>
public sealed class SurfaceLevelsTests : IDisposable
{
    private readonly PlotWorkerPool _pool = new(3);

    public void Dispose() => _pool.Dispose();

    /// <summary>
    /// A tile's deviations are the greatest |z| differences of its triangles from the original grid, neither below nor above:
    /// of its own cells, and of the triangles that stitch each edge (design §13.5).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A surface of waves, noise, and 5 spikes on 200 × 139 vertices (no multiple of 64 cells), 3 levels, with even steps,
    ///   with steps that differ up to 9 times, and with those and x falling.
    ///
    /// Steps:
    /// - Build the levels. For every tile of every level, take the triangles of its list without a coarse edge, and those that
    ///   the list of one coarse edge adds.
    /// - Try every original vertex in each triangle and every crossing of its sides with the original edges.
    ///
    /// Expected:
    /// - The tile's deviation, and each edge's that has a neighbor, equal the greatest found: at least it, less 1e-12, and at
    ///   most a float's step above.
    /// - The bounds of z are the least and the greatest original height under the tile.
    /// </remarks>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Deviations_AreTheGreatestDifferencesFromTheOriginalGrid(bool even, bool xFalls)
    {
        using var scene = new SurfaceScene(200, 139, even, seed: 4, xFalls);
        scene.Levels.Update(_pool, scene.Space, wait: true);
        var layout = scene.Levels.Layout;
        var reference = scene.Reference();
        Assert.Equal(3, layout.LevelCount);
        for (var level = 0; level < layout.LevelCount; level++)
        {
            for (var row = 0; row < layout.TileRows(level); row++)
            {
                for (var column = 0; column < layout.TileColumns(level); column++)
                {
                    var node = scene.Levels.Nodes!.Items[layout.Node(level, column, row)];
                    var own = SurfaceReference.Triangles(layout, level, column, row, SurfaceEdges.None);
                    var where = $"level {level}, tile ({column}, {row})";
                    AssertBounds(own.Max(reference.Deviation), node.Deviation, where);
                    Assert.Equal(own.SelectMany(t => t).Select(v => v.Column).Max(), Math.Min(((column + 1) * 64) << level, 199));

                    var (lower, upper) = (double.MaxValue, double.MinValue);
                    for (var j = (row * 64) << level; j <= Math.Min(((row + 1) * 64) << level, 138); j++)
                    {
                        for (var i = (column * 64) << level; i <= Math.Min(((column + 1) * 64) << level, 199); i++)
                        {
                            (lower, upper) = (Math.Min(lower, reference.Z[i, j]), Math.Max(upper, reference.Z[i, j]));
                        }
                    }

                    Assert.Equal((lower, upper), (node.ZLower, node.ZUpper));
                    var known = own.Select(Key).ToHashSet();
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
                            var stitched = SurfaceReference
                                .Triangles(layout, level, column, row, (SurfaceEdges)(1 << edge))
                                .Where(t => !known.Contains(Key(t)))
                                .ToList();
                            Assert.NotEmpty(stitched);
                            AssertBounds(stitched.Max(reference.Deviation), node.EdgeDeviations[edge], $"{where}, edge {edge}");
                        }
                    }
                }
            }
        }

        static string Key((int Column, int Row)[] triangle) => string.Join(' ', triangle.Order());

        static void AssertBounds(double greatest, float actual, string where)
        {
            Assert.True(actual >= greatest - 1e-12, $"{where}: {actual} is below {greatest}");
            Assert.True(actual <= (greatest * 1.0000003) + 1e-12, $"{where}: {actual} is above {greatest}");
        }
    }

    /// <summary>
    /// Under any shape of its edges, no triangle of a tile is farther from the original grid than the tile's deviation and
    /// those of its coarse edges.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The surface of the test above with uneven steps; the tile in the middle of level 0 and one of level 1.
    ///
    /// Steps:
    /// - For each of the 16 shapes, take the greatest difference of all its triangles.
    ///
    /// Expected:
    /// - At most the greatest of the tile's deviation and the coarse edges', within 1e-12.
    /// </remarks>
    [Fact]
    public void Deviations_CoverEveryShape()
    {
        using var scene = new SurfaceScene(200, 139, even: false, seed: 8);
        scene.Levels.Update(_pool, scene.Space, wait: true);
        var layout = scene.Levels.Layout;
        var reference = scene.Reference();
        foreach (var (level, column, row) in new[] { (0, 1, 1), (1, 1, 0) })
        {
            var node = scene.Levels.Nodes!.Items[layout.Node(level, column, row)];
            for (var shape = 0; shape < SurfaceStitch.Shapes; shape++)
            {
                if (level == 1 && (shape & (int)(SurfaceEdges.FirstRow | SurfaceEdges.LastColumn)) != 0)
                {
                    // Edges of the grid: no neighbor.
                    continue;
                }

                var bound = (double)node.Deviation;
                for (var edge = 0; edge < 4; edge++)
                {
                    bound = (shape & (1 << edge)) != 0 ? Math.Max(bound, node.EdgeDeviations[edge]) : bound;
                }

                var greatest = SurfaceReference.Triangles(layout, level, column, row, (SurfaceEdges)shape).Max(reference.Deviation);
                Assert.True(greatest <= bound + 1e-12, $"level {level}, shape {shape}: {greatest} is above {bound}");
            }
        }
    }

    /// <summary>
    /// A cell of a level that spans several blocks of 64 × 64 original cells is measured over all of them.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 8,300 × 9 vertices on uneven steps, flat but for one spike of 1 at column 5,001 and row 4: 9 levels, whose cells of
    ///   level 8 span 256 columns.
    ///
    /// Steps:
    /// - Build the levels, and read the top tile's deviation and that of every tile of level 0 to 8 over the spike.
    ///
    /// Expected:
    /// - At every level whose cells leave the spike out, the deviation of its tile is 1, and that of the tiles away from it 0.
    /// </remarks>
    [Fact]
    public void Deviations_OfCellsWiderThanABlock_SeeAllTheirBlocks()
    {
        var values = new float[8300 * 9];
        values[(4 * 8300) + 5000 + 1] = 1;
        using var heights = Column.Wrap(values);
        using var x = Column.Wrap([.. Enumerable.Range(0, 8300).Select(i => i + (0.3 * Math.Sin(i)))]);
        using var levels = SurfaceLevels.Of(heights, 8300);
        levels.Update(_pool, new SurfaceSpace(new SurfaceAxis(x, 0, null), new SurfaceAxis(Column.Uniform(0, 1, 9), 0, null), 0, null), wait: true);
        Assert.Equal(9, levels.Layout.LevelCount);
        for (var level = 0; level < 9; level++)
        {
            for (var column = 0; column < levels.Layout.TileColumns(level); column++)
            {
                var spike = level > 0 && column == (5001 >> (level + 6));
                Assert.Equal(spike ? 1 : 0, levels.Nodes!.Items[levels.Layout.Node(level, column, 0)].Deviation, 1e-6f);
            }
        }
    }

    /// <summary>A vertex on the edge of two tiles counts in both, and one on the grid's last row or column in its tile.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A flat surface of 257 × 257 vertices with one spike of 1: on column 128, on row 128, on the last column, and on the
    ///   last row, at an odd place along the line.
    ///
    /// Steps:
    /// - Build the levels, and read the deviations of the four tiles of level 1.
    ///
    /// Expected:
    /// - 1 for the tiles that the line of the spike bounds beside the spike, and 0 for the others.
    /// </remarks>
    [Theory]
    [InlineData(128, 41, new[] { 1f, 1f, 0f, 0f })]
    [InlineData(41, 128, new[] { 1f, 0f, 1f, 0f })]
    [InlineData(256, 41, new[] { 0f, 1f, 0f, 0f })]
    [InlineData(41, 256, new[] { 0f, 0f, 1f, 0f })]
    public void Deviations_OnAnEdge_CountInEveryTileThere(int column, int row, float[] expected)
    {
        var values = new float[257 * 257];
        values[(row * 257) + column] = 1;
        using var heights = Column.Wrap(values);
        using var levels = SurfaceLevels.Of(heights, 257);
        var axis = new SurfaceAxis(Column.Uniform(0, 1, 257), 0, null);
        levels.Update(_pool, new SurfaceSpace(axis, axis, 0, null), wait: true);
        var actual = Enumerable.Range(0, 4).Select(i => levels.Nodes!.Items[levels.Layout.Node(1, i % 2, i / 2)].Deviation);
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// The tiles copied for the GPU hold every second vertex of the level under theirs, at their place of the slice, and the
    /// last vertex past the grid's end.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200 × 139 vertices with one NaN; heights less an origin of 0.5, and the same through log10.
    ///
    /// Steps:
    /// - Copy every tile of every level into the places of slices filled with 77, one tile a slice, the place going round.
    ///
    /// Expected:
    /// - Each of the 65 × 65 heights is the original one at 2^level times its place in the level, the last row and column
    ///   repeated; NaN where the height is NaN or its logarithm is not finite; every other element is still 77.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopyTile_WritesTheOriginalVertices(bool log)
    {
        using var scene = new SurfaceScene(200, 139, even: true, seed: 5);
        scene.Values[(64 * 200) + 64] = float.NaN;
        var levels = scene.Levels;
        levels.Update(_pool, new SurfaceSpace(scene.X, scene.Y, 0, log ? LogTransform.Instance : null), wait: true);
        var slice = new float[260 * 260];
        var place = 0;
        for (var level = 0; level < levels.Layout.LevelCount; level++)
        {
            for (var row = 0; row < levels.Layout.TileRows(level); row++)
            {
                for (var column = 0; column < levels.Layout.TileColumns(level); column++)
                {
                    Array.Fill(slice, 77);
                    levels.CopyTile(level, column, row, 0.5, slice, place);
                    var (left, top) = ((place % 4) * 65, (place / 4) * 65);
                    for (var j = 0; j < 260; j++)
                    {
                        for (var i = 0; i < 260; i++)
                        {
                            var expected = 77f;
                            if (i >= left && i < left + 65 && j >= top && j < top + 65)
                            {
                                var from = Math.Min(((column * 64) + i - left) << level, 199);
                                var fromRow = Math.Min(((row * 64) + j - top) << level, 138);
                                var z = (double)scene.Values[(fromRow * 200) + from];
                                z = log ? Math.Log10(z) : z;
                                expected = double.IsFinite(z) ? (float)(z - 0.5) : float.NaN;
                            }

                            Assert.Equal(expected, slice[(j * 260) + i]);
                        }
                    }

                    place = (place + 1) % 16;
                }
            }
        }

        _ = Assert.Throws<ArgumentOutOfRangeException>(() => SurfaceSlice.OffsetOf(16));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => SurfaceSlice.OffsetOf(-1));
    }

    /// <summary>
    /// The levels above the grid take a third of its memory, and what the tiles know little beside it (design §13.5,
    /// requirement P-8's exception).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 2,049 × 2,049 heights of float.
    ///
    /// Steps:
    /// - Read the bytes of the levels and of the tiles.
    ///
    /// Expected:
    /// - The levels are between 33.2 % and 33.5 % of the heights' bytes, and with the tiles below 35 %.
    /// </remarks>
    [Fact]
    public void Bytes_AreAThirdOfTheGrid()
    {
        using var heights = Column.Wrap(new float[2049 * 2049]);
        using var levels = SurfaceLevels.Of(heights, 2049);
        var grid = 2049.0 * 2049 * 4;
        Assert.InRange(levels.LevelBytes / grid, 0.332, 0.335);
        Assert.InRange(levels.Bytes / grid, levels.LevelBytes / grid, 0.35);
    }

    /// <summary>
    /// After a change of some rows, the levels equal ones built from the start, and only the blocks and the stamps the rows
    /// reach are made again (design §13.5: the levels follow the values).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 2,049 × 2,100 vertices, 5 chunks and 7 levels (cells of the top level 64 rows high), built once.
    ///
    /// Steps:
    /// - Change a height in the fourth chunk (row 1,700) and invalidate its row; update; build fresh levels of the same values.
    ///
    /// Expected:
    /// - Every tile's knowledge and copied heights equal the fresh ones; fewer rows of blocks were measured than there are;
    ///   the stamp of row 0 of tiles stands and that of the changed row moves, at level 0; an update without a change
    ///   starts nothing.
    /// </remarks>
    [Fact]
    public void Update_AfterAChange_EqualsAFreshBuild()
    {
        using var scene = new SurfaceScene(2049, 2100, even: true, seed: 6);
        var levels = scene.Levels;
        levels.Update(_pool, scene.Space, wait: true);
        Assert.Equal(33, levels.BlockRowsMeasured);
        var (still, moves) = (levels.Stamp(0, 0), levels.Stamp(0, 1700 / 64));
        scene.Values[(1700 * 2049) + 700] = 9;
        scene.Heights.Invalidate(1700L * 2049, 2049);
        levels.Update(_pool, scene.Space, wait: true);
        Assert.InRange(levels.BlockRowsMeasured, 1, 20);
        Assert.Equal(still, levels.Stamp(0, 0));
        Assert.NotEqual(moves, levels.Stamp(0, 1700 / 64));

        AssertSameAsFresh(scene, scene.Space);
        levels.Update(_pool, scene.Space, wait: true);
        Assert.Equal(2, levels.UpdatesStarted);
    }

    /// <summary>
    /// A changed height that a coarse level keeps changes that level's cells beyond the changed chunk, and what is known of
    /// them there is measured again.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 257 × 16,500 heights of 0, 5 chunks, 10 levels: the cells of the top level are 512 rows high. The fourth chunk starts
    ///   in row 12,240, inside the cell of rows 11,776 to 12,288. The height at column 0 of row 12,288 is 50, so that the top
    ///   tile's deviation is greatest there: 50 · 511 / 512.
    ///
    /// Steps:
    /// - Build; set the height to 0; invalidate its row; update.
    ///
    /// Expected:
    /// - The top tile's deviation is 0: the part of the cell in the third chunk was measured again too. Not every row of
    ///   blocks was.
    /// </remarks>
    [Fact]
    public void Update_AfterAChange_MeasuresTheCellsAcrossChunks()
    {
        var values = new float[257 * 16_500];
        values[12_288 * 257] = 50;
        using var heights = Column.Wrap(values);
        using var levels = SurfaceLevels.Of(heights, 257);
        var axis = new SurfaceAxis(Column.Uniform(0, 1, 257), 0, null);
        var space = new SurfaceSpace(axis, new SurfaceAxis(Column.Uniform(0, 1, 16_500), 0, null), 0, null);
        levels.Update(_pool, space, wait: true);
        Assert.Equal(10, levels.Layout.LevelCount);
        var top = levels.Layout.Node(9, 0, 0);
        Assert.Equal(50.0 * 511 / 512, levels.Nodes!.Items[top].Deviation, 1e-4);

        values[12_288 * 257] = 0;
        heights.Invalidate(12_288L * 257, 257);
        levels.Update(_pool, space, wait: true);
        Assert.Equal(0, levels.Nodes!.Items[top].Deviation);
        Assert.InRange(levels.BlockRowsMeasured, 1, 200);
    }

    /// <summary>
    /// Another scale space measures every tile again, and the tiles' heights count as changed only when z is mapped another way.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200 × 139 vertices, built with even steps.
    ///
    /// Steps:
    /// - Update with uneven columns; then with z through symlog too.
    ///
    /// Expected:
    /// - Each time the levels equal fresh ones; the stamps stand after the first and move after the second.
    /// </remarks>
    [Fact]
    public void Update_WithAnotherSpace_MeasuresAgain()
    {
        using var scene = new SurfaceScene(200, 139, even: true, seed: 7);
        using var uneven = new SurfaceScene(200, 139, even: false, seed: 7);
        scene.Levels.Update(_pool, scene.Space, wait: true);
        var stamp = scene.Levels.Stamp(1, 0);
        var other = new SurfaceSpace(uneven.X, scene.Y, 0, null);
        scene.Levels.Update(_pool, other, wait: true);
        AssertSameAsFresh(scene, other);
        Assert.Equal(stamp, scene.Levels.Stamp(1, 0));

        var mapped = new SurfaceSpace(uneven.X, scene.Y, 0, new Cubed());
        scene.Levels.Update(_pool, mapped, wait: true);
        AssertSameAsFresh(scene, mapped);
        Assert.NotEqual(stamp, scene.Levels.Stamp(1, 0));
    }

    /// <summary>
    /// A failed build leaves the tiles of the one before it, is not tried again until something changes, and spoils nothing.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200 × 700 vertices, built; a z transform that throws for heights above 4, which one in the last rows is.
    ///
    /// Steps:
    /// - Update with the transform, twice; then with the first space again.
    ///
    /// Expected:
    /// - The first update throws the transform's exception and Nodes are the old ones; the second throws it without another
    ///   start; the last measures every tile, though the space is the one Nodes hold, and equals a fresh build.
    /// </remarks>
    [Fact]
    public void Update_ThatFails_KeepsTheTilesAndRecovers()
    {
        using var scene = new SurfaceScene(200, 700, even: true, seed: 9);
        scene.Values[(690 * 200) + 3] = 5;
        scene.Levels.Update(_pool, scene.Space, wait: true);
        var before = scene.Levels.Nodes;
        var failing = new SurfaceSpace(scene.X, scene.Y, 0, new ThrowsAbove(4));
        Assert.Equal("above", Assert.Throws<InvalidOperationException>(() => scene.Levels.Update(_pool, failing, wait: true)).Message);
        Assert.Same(before, scene.Levels.Nodes);
        _ = Assert.Throws<InvalidOperationException>(() => scene.Levels.Update(_pool, failing, wait: true));
        Assert.Equal(2, scene.Levels.UpdatesStarted);
        scene.Levels.Update(_pool, scene.Space, wait: true);
        Assert.Equal(11, scene.Levels.BlockRowsMeasured);
        AssertSameAsFresh(scene, scene.Space);
    }

    /// <summary>
    /// After a failed build, a change of one chunk builds every tile again for the same space, for the failure stopped the
    /// others before they were measured.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 2,049 × 1,100 vertices, 3 chunks, built; a z transform that doubles the heights and throws above 4, and a height of 5
    ///   in row 3.
    ///
    /// Steps:
    /// - Update with the transform, which fails; set the height to 0 and invalidate its row; update with the same transform.
    ///
    /// Expected:
    /// - Every row of blocks is measured, not only the changed chunk's, and the levels equal a fresh build.
    /// </remarks>
    [Fact]
    public void Update_AfterAFailureAndAChange_MeasuresEverything()
    {
        using var scene = new SurfaceScene(2049, 1100, even: true, seed: 10);
        scene.Levels.Update(_pool, scene.Space, wait: true);
        scene.Values[(3 * 2049) + 8] = 5;
        scene.Heights.Invalidate(3L * 2049, 2049);
        var doubled = new SurfaceSpace(scene.X, scene.Y, 0, new ThrowsAbove(4));
        _ = Assert.Throws<InvalidOperationException>(() => scene.Levels.Update(_pool, doubled, wait: true));
        scene.Values[(3 * 2049) + 8] = 0;
        scene.Heights.Invalidate(3L * 2049, 2049);
        scene.Levels.Update(_pool, doubled, wait: true);
        Assert.Equal(18, scene.Levels.BlockRowsMeasured);
        AssertSameAsFresh(scene, doubled);
    }

    /// <summary>
    /// Disposing the levels while the workers build them does not wait, stops the build early, and frees the memory once the
    /// build has ended (design §3.7, §13.5).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200 × 6,400 vertices, 100 rows of blocks, a pool of 1 worker, and a z transform that holds its caller.
    ///
    /// Steps:
    /// - Start the build without waiting; once the worker is in the transform, dispose the levels; then let it go on.
    ///
    /// Expected:
    /// - The memory is not freed while the worker is held, and is freed after; the transform is called for one block (65
    ///   rows, and a few corners of wide cells), not for the four of a row or the 400 of the surface.
    /// </remarks>
    [Fact]
    public void Dispose_DuringABuild_StopsItAndFreesAfter()
    {
        using var pool = new PlotWorkerPool(1);
        using var scene = new SurfaceScene(200, 6400, even: true, seed: 2);
        using var held = new Held();
        scene.Levels.Update(pool, new SurfaceSpace(scene.X, scene.Y, 0, held), wait: false);
        Assert.True(held.Entered.Wait(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken));
        Assert.True(scene.Levels.Updating);
        Assert.Null(scene.Levels.Nodes);
        scene.Levels.Dispose();
        Assert.False(scene.Levels.Freed);
        held.Release.Set();
        Assert.True(SpinWait.SpinUntil(() => scene.Levels.Freed, TimeSpan.FromSeconds(60)));
        Assert.InRange(held.Calls, 65, 200);
    }

    /// <summary>
    /// A hole of the grid is known at every level: a level that draws over it, or misses a drawn cell, has the size of its
    /// cell there, and one that draws the same cells as the grid has none (design §13.5, provisional).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 257 × 257 vertices, 3 levels, even steps of 1, z = the column; a NaN at (101, 50), which level 1 leaves out, and
    ///   all of columns 128 to 256 of rows 128 to 256 NaN.
    ///
    /// Steps:
    /// - Build the levels and read the holes.
    ///
    /// Expected:
    /// - Level 0 has none. Level 1's tile (0, 0) has 2 × 2 cells, z spanning 2 (the hole drawn over). Tile (0, 1) misses its
    ///   last cells before the NaN square, where only columns 126 and 127 are finite: z spans 1. Tile (1, 0) misses its last
    ///   cells above the square, z spanning 2. Tile (1, 1), which neither the level nor the grid draws, has none. Level 2 has
    ///   4 × 4 cells, and z spans 4 over them.
    /// - The tile of level 0 in the square has no finite height, and so an empty z.
    /// - Level 0's tile (2, 0), which touches neither, has no hole on its edges, and tile (1, 1) has 2 × 2:
    ///   a pair along the last row and one along the last column.
    /// </remarks>
    [Fact]
    public void Holes_AreTheSizeOfTheLevelsCell()
    {
        var values = new float[257 * 257];
        for (var i = 0; i < values.Length; i++)
        {
            var (row, column) = Math.DivRem(i, 257);
            values[i] = (column >= 128 && row >= 128) || (column, row) == (101, 50) ? float.NaN : column;
        }

        using var heights = Column.Wrap(values);
        using var levels = SurfaceLevels.Of(heights, 257);
        var axis = new SurfaceAxis(Column.Uniform(0, 1, 257), 0, null);
        levels.Update(_pool, new SurfaceSpace(axis, axis, 0, null), wait: true);
        SurfaceNode At(int level, int column, int row) => levels.Nodes!.Items[levels.Layout.Node(level, column, row)];
        for (var tile = 0; tile < 16; tile++)
        {
            Assert.Equal(default, At(0, tile % 4, tile / 4).Hole);
        }

        Assert.Equal(new System.Numerics.Vector3(2, 2, 2), At(1, 0, 0).Hole);
        Assert.Equal(new System.Numerics.Vector3(2, 2, 1), At(1, 0, 1).Hole);
        Assert.Equal(new System.Numerics.Vector3(2, 2, 2), At(1, 1, 0).Hole);
        Assert.Equal(default, At(1, 1, 1).Hole);
        Assert.Equal(new System.Numerics.Vector3(4, 4, 4), At(2, 0, 0).Hole);
        var empty = At(0, 3, 3);
        Assert.True(empty.ZLower > empty.ZUpper);
        Assert.Equal(default, At(0, 2, 0).EdgeHole);

        // Pairs along the last column are 1 wide and 2 high, those along the last row 2 wide and 1 high; both touch a hole at
        // the tile's last corner.
        Assert.Equal(new System.Numerics.Vector3(2, 2, 2), At(0, 1, 1).EdgeHole);
        Assert.Equal(0, At(2, 0, 0).Deviation);
    }

    /// <summary>The sizes and the positions of a surface are checked.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A column of 12 heights.
    ///
    /// Steps:
    /// - Make levels of rows of 5, 1, and 12; update with 5 positions for 4 columns; make axes of positions that stand still,
    ///   turn back, and are NaN.
    ///
    /// Expected:
    /// - ArgumentException, or ArgumentOutOfRangeException for the rows of 1 and the single row.
    /// </remarks>
    [Fact]
    public void Construction_ChecksTheSizes()
    {
        using var heights = Column.Wrap(new float[12]);
        _ = Assert.Throws<ArgumentException>(() => SurfaceLevels.Of(heights, 5));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => SurfaceLevels.Of(heights, 1));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => SurfaceLevels.Of(heights, 12));
        using var levels = SurfaceLevels.Of(heights, 4);
        var space = new SurfaceSpace(new SurfaceAxis(Column.Uniform(0, 1, 5), 0, null), new SurfaceAxis(Column.Uniform(0, 1, 3), 0, null), 0, null);
        _ = Assert.Throws<ArgumentException>(() => levels.Update(_pool, space, wait: true));
        foreach (var positions in new double[][] { [0, 1, 1], [0, 1, 0.5], [2, 1, 1.5], [0, double.NaN, 2] })
        {
            using var column = Column.Wrap(positions);
            _ = Assert.Throws<ArgumentException>(() => new SurfaceAxis(column, 0, null));
        }
    }

    private void AssertSameAsFresh(SurfaceScene scene, SurfaceSpace space)
    {
        using var fresh = SurfaceLevels.Of(scene.Heights, scene.Columns);
        fresh.Update(_pool, space, wait: true);
        AssertSame(fresh, scene.Levels);
    }

    /// <summary>Compares what two levels know of every tile, and the heights of every tile above level 0, bit by bit.</summary>
    internal static void AssertSame(SurfaceLevels expected, SurfaceLevels actual)
    {
        Assert.True(MemoryMarshal.AsBytes<SurfaceNode>(expected.Nodes!.Items).SequenceEqual(MemoryMarshal.AsBytes<SurfaceNode>(actual.Nodes!.Items)));
        var (a, b) = (new float[260 * 260], new float[260 * 260]);
        for (var level = 1; level < expected.Layout.LevelCount; level++)
        {
            for (var tile = 0; tile < expected.Layout.TileColumns(level) * expected.Layout.TileRows(level); tile++)
            {
                var (row, column) = Math.DivRem(tile, expected.Layout.TileColumns(level));
                expected.CopyTile(level, column, row, 0, a, tile % 16);
                actual.CopyTile(level, column, row, 0, b, tile % 16);
                Assert.True(MemoryMarshal.AsBytes<float>(a).SequenceEqual(MemoryMarshal.AsBytes<float>(b)), $"level {level}, tile {tile}");
            }
        }
    }

    private sealed class Cubed : IScale
    {
        public void Forward(ReadOnlySpan<double> values, Span<double> destination)
        {
            for (var i = 0; i < values.Length; i++)
            {
                destination[i] = values[i] * values[i] * values[i];
            }
        }

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination) => throw new NotSupportedException();
    }

    private sealed class ThrowsAbove(double most) : IScale
    {
        public void Forward(ReadOnlySpan<double> values, Span<double> destination)
        {
            for (var i = 0; i < values.Length; i++)
            {
                destination[i] = values[i] <= most ? 2 * values[i] : throw new InvalidOperationException("above");
            }
        }

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination) => throw new NotSupportedException();
    }

    private sealed class Held : IScale, IDisposable
    {
        private int _calls;

        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public int Calls => Volatile.Read(ref _calls);

        public void Forward(ReadOnlySpan<double> values, Span<double> destination)
        {
            _ = Interlocked.Increment(ref _calls);
            Entered.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(120)))
            {
                throw new TimeoutException("The test did not release the worker.");
            }

            values.CopyTo(destination);
        }

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination) => throw new NotSupportedException();

        public void Dispose()
        {
            Entered.Dispose();
            Release.Dispose();
        }
    }
}
