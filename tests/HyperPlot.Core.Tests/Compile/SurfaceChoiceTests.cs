using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>The choice of a surface's tiles for a view (design §13.5, row K4).</summary>
public sealed class SurfaceChoiceTests : IDisposable
{
    private const int Width = 1200;
    private const int Height = 900;

    private readonly PlotWorkerPool _pool = new(3);

    public void Dispose() => _pool.Dispose();

    /// <summary>
    /// The tiles of a view that shows the whole surface cover it once, without a crack, with neighbors within one level.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,000 × 777 vertices, 4 levels and more, even and uneven, with spikes that ask for level 0 beside flat parts; limits
    ///   of 0.3, 3, and 30 pixels, with no budget and with budgets of 20 and 60 tiles.
    ///
    /// Steps:
    /// - Take the triangles of every tile in its shape, as corners of the grid. Count, for two points off the diagonals in
    ///   each original cell, the triangles over them; count each side of the triangles.
    /// - Paint each tile's level over the blocks of 64 × 64 original cells.
    ///
    /// Expected:
    /// - One triangle over every point; each side is shared by just two triangles, but for the grid's outline: a vertex that
    ///   only one of two neighbors had on their edge would leave sides with one.
    /// - Blocks side by side are within one level, and a tile's coarse edges are those beside a coarser block.
    /// - At least two levels are used in the choices with a limit of 3.
    /// </remarks>
    [Theory]
    [InlineData(true, 0.3, null)]
    [InlineData(true, 3.0, null)]
    [InlineData(false, 3.0, null)]
    [InlineData(false, 30.0, null)]
    [InlineData(false, 0.3, 20)]
    [InlineData(true, 0.3, 60)]
    public void Tiles_CoverTheSurfaceOnceWithoutCracks(bool even, double limit, int? budget)
    {
        using var scene = new SurfaceScene(1000, 777, even, seed: 21);
        scene.Levels.Update(_pool, scene.Space, wait: true);
        var layout = scene.Levels.Layout;
        var choice = new SurfaceChoice();
        Choose(choice, scene, Camera3D.Default, limit, budget);
        var covered = new byte[999, 776, 2];
        var sides = new Dictionary<((int, int), (int, int)), int>();
        var blocks = new int[layout.TileColumns(0), layout.TileRows(0)];
        foreach (var tile in choice.Tiles)
        {
            foreach (var t in SurfaceReference.Triangles(layout, tile.Level, tile.Column, tile.Row, tile.Coarser))
            {
                for (var k = 0; k < 3; k++)
                {
                    var (a, b) = (t[k], t[(k + 1) % 3]);
                    var key = a.CompareTo(b) < 0 ? (a, b) : (b, a);
                    sides[key] = sides.GetValueOrDefault(key) + 1;
                }

                for (var j = t.Min(v => v.Row); j < t.Max(v => v.Row); j++)
                {
                    for (var i = t.Min(v => v.Column); i < t.Max(v => v.Column); i++)
                    {
                        covered[i, j, 0] += Holds(t, i + 0.3013, j + 0.2077) ? (byte)1 : (byte)0;
                        covered[i, j, 1] += Holds(t, i + 0.7171, j + 0.8093) ? (byte)1 : (byte)0;
                    }
                }
            }

            for (var j = tile.Row << tile.Level; j < Math.Min((tile.Row + 1) << tile.Level, blocks.GetLength(1)); j++)
            {
                for (var i = tile.Column << tile.Level; i < Math.Min((tile.Column + 1) << tile.Level, blocks.GetLength(0)); i++)
                {
                    blocks[i, j] = tile.Level;
                }
            }
        }

        Assert.All(covered.Cast<byte>(), n => Assert.Equal(1, n));
        foreach (var (((c0, r0), (c1, r1)), count) in sides)
        {
            var outline = (c0 == c1 && (c0 is 0 or 999)) || (r0 == r1 && (r0 is 0 or 776));
            Assert.True(count == (outline ? 1 : 2), $"the side ({c0}, {r0}) to ({c1}, {r1}) is used {count} times");
        }

        for (var j = 0; j < blocks.GetLength(1); j++)
        {
            for (var i = 0; i < blocks.GetLength(0); i++)
            {
                Assert.True(i == 0 || Math.Abs(blocks[i, j] - blocks[i - 1, j]) <= 1);
                Assert.True(j == 0 || Math.Abs(blocks[i, j] - blocks[i, j - 1]) <= 1);
            }
        }

        foreach (var tile in choice.Tiles)
        {
            var (i, j, size) = (tile.Column << tile.Level, tile.Row << tile.Level, 1 << tile.Level);
            int Beside(int column, int row) =>
                column < 0 || row < 0 || column >= blocks.GetLength(0) || row >= blocks.GetLength(1) ? -1 : blocks[column, row];
            var expected =
                (Beside(i, j - 1) > tile.Level ? SurfaceEdges.FirstRow : 0)
                | (Beside(i + size, j) > tile.Level ? SurfaceEdges.LastColumn : 0)
                | (Beside(i, j + size) > tile.Level ? SurfaceEdges.LastRow : 0)
                | (Beside(i - 1, j) > tile.Level ? SurfaceEdges.FirstColumn : 0);
            Assert.Equal(expected, tile.Coarser);
        }

        if (limit == 3)
        {
            Assert.True(choice.Tiles.ToArray().Select(t => t.Level).Distinct().Count() > 1);
        }

        static bool Holds((int Column, int Row)[] t, double x, double y)
        {
            double Side((int Column, int Row) a, (int Column, int Row) b) =>
                ((b.Column - a.Column) * (y - a.Row)) - ((b.Row - a.Row) * (x - a.Column));
            return Side(t[0], t[1]) > 0 && Side(t[1], t[2]) > 0 && Side(t[2], t[0]) > 0;
        }
    }

    /// <summary>
    /// What is drawn is nowhere farther from the original surface on the screen than the greatest error the choice reports,
    /// which is within the limit when there is no budget (Issue #849's acceptance, requirement P-12).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The surface of the test above; cameras near and far, a wide field of view and the orthographic projection; the whole
    ///   ranges and a zoom on each axis; limits of 1 pixel, where the noise asks for level 0, and 5
    ///   without a budget, and 0.2 with a budget of 5 tiles.
    ///
    /// Steps:
    /// - In every drawn triangle take 12 points, the middles of its sides and seeded ones; project the triangle's height and
    ///   the original's at the same x and y.
    ///
    /// Expected:
    /// - Where both are in the axis box and one is on the panel, the pixels between them are at most
    ///   <see cref="SurfaceChoice.GreatestError"/>.
    /// - Without a budget it is at most the limit; with it, it is above, the budget is reported, and no more tiles are drawn.
    /// - Every original vertex in the axis box and on the panel is under a drawn tile.
    /// - The greatest distance found is more than a fifth of the reported error in every view of the whole ranges
    ///   (in a zoom, a tile's error also counts what the axis box cuts off), and in the last two cases an error is left in
    ///   more than half of the 8 views.
    /// </remarks>
    [Theory]
    [InlineData(1.0, null)]
    [InlineData(5.0, null)]
    [InlineData(0.2, 5)]
    public void GreatestError_IsNotBelowTheOriginals(double limit, int? budget)
    {
        using var scene = new SurfaceScene(600, 500, even: false, seed: 22);
        scene.Levels.Update(_pool, scene.Space, wait: true);
        var layout = scene.Levels.Layout;
        var reference = scene.Reference();
        var choice = new SurfaceChoice();
        var random = new Random(3);
        var inexact = 0;
        foreach (
            var camera in new[]
            {
                Camera3D.Default,
                new Camera3D(2.1, 0.05, Projection3D.Perspective(2.8)),
                new Camera3D(4, -0.7, Projection3D.Orthographic),
                new Camera3D(1, 1.4, Projection3D.Perspective(1)),
            }
        )
        {
            foreach (var zoom in new[] { 1.0, 0.3 })
            {
                var (x, y, z) = Ranges(scene, zoom);
                var transform = Transform(camera, x, y, z);
                choice.Choose(scene.Levels, transform, x, y, z, limit, budget);
                var greatest = 0.0;
                var drawn = new bool[layout.TileColumns(0), layout.TileRows(0)];
                foreach (var tile in choice.Tiles)
                {
                    for (var j = tile.Row << tile.Level; j < Math.Min((tile.Row + 1) << tile.Level, drawn.GetLength(1)); j++)
                    {
                        for (var i = tile.Column << tile.Level; i < Math.Min((tile.Column + 1) << tile.Level, drawn.GetLength(0)); i++)
                        {
                            drawn[i, j] = true;
                        }
                    }

                    var triangles = SurfaceReference.Triangles(layout, tile.Level, tile.Column, tile.Row, tile.Coarser);
                    foreach (var t in tile.Level == 0 && tile.Coarser == SurfaceEdges.None ? [] : triangles)
                    {
                        for (var n = 0; n < 12; n++)
                        {
                            var (a, b) = n < 3 ? (n == 0 ? 0 : 0.5, n == 1 ? 0 : 0.5) : (random.NextDouble(), random.NextDouble());
                            (a, b) = a + b > 1 ? (1 - a, 1 - b) : (a, b);
                            var px =
                                scene.X[t[0].Column]
                                + (a * (scene.X[t[1].Column] - scene.X[t[0].Column]))
                                + (b * (scene.X[t[2].Column] - scene.X[t[0].Column]));
                            var py =
                                scene.Y[t[0].Row] + (a * (scene.Y[t[1].Row] - scene.Y[t[0].Row])) + (b * (scene.Y[t[2].Row] - scene.Y[t[0].Row]));
                            var (is0, is1) = (Seen(px, py, reference.On(t, px, py), out var p0), Seen(px, py, reference.At(px, py), out var p1));
                            if ((is0 || is1) && double.IsFinite(p0.X) && double.IsFinite(p1.X))
                            {
                                greatest = Math.Max(greatest, Math.Sqrt(((p0.X - p1.X) * (p0.X - p1.X)) + ((p0.Y - p1.Y) * (p0.Y - p1.Y))));
                            }
                        }
                    }
                }

                var where = $"{camera}, zoom {zoom}: {greatest} found, {choice.GreatestError} reported, {choice.Tiles.Length} tiles";
                Assert.True(greatest <= choice.GreatestError + 1e-9, where);
                Assert.True(zoom < 1 || choice.GreatestError == 0 || greatest > choice.GreatestError / 5, where);
                inexact += choice.GreatestError > 0 ? 1 : 0;
                Assert.Equal(budget is not null, choice.ReachedBudget);
                if (budget is { } most)
                {
                    Assert.True(choice.GreatestError > limit && choice.Tiles.Length <= most, where);
                }
                else
                {
                    Assert.True(choice.GreatestError <= limit, where);
                }

                for (var j = 0; j < 500; j++)
                {
                    for (var i = 0; i < 600; i++)
                    {
                        if (Seen(scene.X[i], scene.Y[j], reference.Z[i, j], out _))
                        {
                            Assert.True(
                                drawn[Math.Min(i / 64, drawn.GetLength(0) - 1), Math.Min(j / 64, drawn.GetLength(1) - 1)],
                                $"({i}, {j}) is not drawn: {where}"
                            );
                        }
                    }
                }

                // NaN outside the axis box, which cuts the surface there.
                bool Seen(double px, double py, double pz, out Double3 pixel)
                {
                    pixel = new Double3(double.NaN, 0, 0);
                    if (px < x.Lower || px > x.Upper || py < y.Lower || py > y.Upper || pz < z.Lower || pz > z.Upper)
                    {
                        return false;
                    }

                    pixel = transform.Project(new Double3(px - x.Lower, py - y.Lower, pz - z.Lower));
                    return pixel.X >= 0 && pixel.X <= Width && pixel.Y >= 0 && pixel.Y <= Height;
                }
            }
        }

        Assert.True(limit == 1 || inexact > 4, $"{inexact} views with an error left");
    }

    /// <summary>
    /// Beside and over holes too, what is drawn is nowhere farther from the original surface on the screen than the reported
    /// error, and no piece drawn too much or too little is larger; without a budget the error is within the limit.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The holes of <see cref="SurfaceScene.Punch"/>, along the columns and along the rows: a mask beside a jagged line, one
    ///   NaN at a corner of cells wider than a block of 64 cells (8 levels), and seeded holes (9 levels). A camera with
    ///   perspective and one without.
    /// - Limits of 1 and 40 pixels without a budget, and budgets of 1 and 5 tiles, where levels 7 and 8 are drawn.
    ///
    /// Steps:
    /// - In every drawn triangle with finite corners, project its height and the original's at each original vertex.
    /// - For each cell of a drawn tile whose own drawing differs from the grid's, project the original heights under it.
    ///
    /// Expected:
    /// - The pixels between the two heights, and the width and the height of the piece on the panel, are at most
    ///   <see cref="SurfaceChoice.GreatestError"/>, which is a number, and at most the limit without a budget.
    /// - With a budget of 1, the one tile is of the top level, but for the mask, whose tiles without a height take no budget.
    /// </remarks>
    [Theory]
    [InlineData("mask", 129, 129, true, 0)]
    [InlineData("mask", 129, 130, false, 0)]
    [InlineData("corner", 8193, 70, true, 0)]
    [InlineData("corner", 70, 8193, false, 0)]
    [InlineData("random", 8300, 70, false, 1)]
    [InlineData("random", 70, 8300, true, 2)]
    public void GreatestError_BesideHoles_IsNotBelowTheOriginals(string holes, int columns, int rows, bool even, int seed)
    {
        using var scene = new SurfaceScene(columns, rows, even, seed: 40 + seed);
        scene.Punch(holes, seed);
        scene.Levels.Update(_pool, scene.Space, wait: true);
        var layout = scene.Levels.Layout;
        var reference = scene.Reference();
        var choice = new SurfaceChoice();
        var (x, y, _) = Ranges(scene, 1);
        var z = holes == "mask" ? new ScaleRange(0, -10, 110) : new ScaleRange(0, -2, 4);
        foreach (var camera in new[] { Camera3D.Default, new Camera3D(4, 0.3, Projection3D.Orthographic) })
        {
            var transform = Transform(camera, x, y, z);
            foreach (var (limit, budget) in new (double, int?)[] { (1, null), (40, null), (1, 1), (1, 5) })
            {
                choice.Choose(scene.Levels, transform, x, y, z, limit, budget);
                var where = $"{camera}, limit {limit}, budget {budget}: {choice.GreatestError} reported, {choice.Tiles.Length} tiles";
                Assert.NotEqual(0, choice.Tiles.Length);
                Assert.True(budget != 1 || holes == "mask" || choice.Tiles[0].Level == layout.LevelCount - 1, where);
                Assert.True(budget is not null || choice.GreatestError <= limit, where);
                var refined = choice.Tiles.ToArray().Where(t => t.Level > 0 || t.Coarser != SurfaceEdges.None);
                var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = TestContext.Current.CancellationToken };
                Parallel.ForEach(refined, options, tile => CheckTile(tile, $"{where}; {tile}"));
            }

            void CheckTile(SurfaceTile tile, string where)
            {
                foreach (var t in SurfaceReference.Triangles(layout, tile.Level, tile.Column, tile.Row, tile.Coarser))
                {
                    CheckTriangle(t, where);
                }

                for (var j = tile.Row * 64; j < Math.Min((tile.Row + 1) * 64, layout.RowsOf(tile.Level) - 1); j++)
                {
                    for (var i = tile.Column * 64; i < Math.Min((tile.Column + 1) * 64, layout.ColumnsOf(tile.Level) - 1); i++)
                    {
                        CheckCell(
                            (layout.GridColumn(tile.Level, i), layout.GridColumn(tile.Level, i + 1)),
                            (layout.GridRow(tile.Level, j), layout.GridRow(tile.Level, j + 1)),
                            where
                        );
                    }
                }
            }

            void CheckTriangle((int Column, int Row)[] t, string where)
            {
                if (!t.All(v => double.IsFinite(reference.Z[v.Column, v.Row])))
                {
                    return;
                }

                for (var j = t.Min(v => v.Row); j <= t.Max(v => v.Row); j++)
                {
                    for (var i = t.Min(v => v.Column); i <= t.Max(v => v.Column); i++)
                    {
                        if (
                            IsIn(t, scene.X[i], scene.Y[j])
                            && Seen(i, j, reference.On(t, scene.X[i], scene.Y[j])) is { } p
                            && Seen(i, j, reference.At(scene.X[i], scene.Y[j])) is { } q
                        )
                        {
                            var pixels = Math.Sqrt(((p.X - q.X) * (p.X - q.X)) + ((p.Y - q.Y) * (p.Y - q.Y)));

                            // A vertex on the slanted side may be past it by a rounding of its place.
                            Assert.True(pixels <= choice.GreatestError + 1e-6, $"{pixels} pixels at ({i}, {j}): {where}");
                        }
                    }
                }
            }

            bool IsIn((int Column, int Row)[] t, double px, double py)
            {
                double Side((int Column, int Row) a, (int Column, int Row) b) =>
                    ((scene.X[b.Column] - scene.X[a.Column]) * (py - scene.Y[a.Row]))
                    - ((scene.Y[b.Row] - scene.Y[a.Row]) * (px - scene.X[a.Column]));
                var (a, b, c) = (Side(t[0], t[1]), Side(t[1], t[2]), Side(t[2], t[0]));
                return Math.Min(a, Math.Min(b, c)) >= -1e-9 * (a + b + c);
            }

            void CheckCell((int First, int Last) across, (int First, int Last) down, string where)
            {
                if (reference.IsWhole(across, down) || !(reference.HasCorners(across, down) || reference.SizeOf(across, down).Draws))
                {
                    return;
                }

                var (left, right, low, high) = (double.MaxValue, double.MinValue, double.MaxValue, double.MinValue);
                for (var j = down.First; j <= down.Last; j++)
                {
                    for (var i = across.First; i <= across.Last; i++)
                    {
                        if (Seen(i, j, reference.Z[i, j]) is { } p)
                        {
                            (left, right, low, high) = (Math.Min(left, p.X), Math.Max(right, p.X), Math.Min(low, p.Y), Math.Max(high, p.Y));
                        }
                    }
                }

                var size = Math.Max(right - left, high - low);
                Assert.True(size <= choice.GreatestError + 1e-9, $"a piece of {size} pixels at {across}, {down}: {where}");
            }

            // Null outside the axis box or the panel, and for a height that is not finite.
            Double3? Seen(int i, int j, double height)
            {
                if (!(height >= z.Lower && height <= z.Upper))
                {
                    return null;
                }

                var pixel = transform.Project(new Double3(scene.X[i] - x.Lower, scene.Y[j] - y.Lower, height - z.Lower));
                return pixel.X >= 0 && pixel.X <= Width && pixel.Y >= 0 && pixel.Y <= Height ? pixel : null;
            }
        }
    }

    /// <summary>
    /// Heights whose differences overflow a double are drawn from level 0, though no pixel count can be given to their errors.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 130 × 130 heights of ±1e308 with seeded signs, and a z range of ±0.8e308, whose square of pixels per unit is 0.
    ///
    /// Steps:
    /// - Choose without a budget, and with a budget of 1 tile.
    ///
    /// Expected:
    /// - Every tile is of level 0 and no error is left; with the budget, the error left is +∞, not NaN and not 0.
    /// </remarks>
    [Fact]
    public void Choose_OfHeightsThatOverflow_DrawsTheGrid()
    {
        var random = new Random(27);
        using var heights = Column.Wrap([.. Enumerable.Range(0, 130 * 130).Select(_ => random.Next(2) == 0 ? 1e308 : -1e308)]);
        using var levels = SurfaceLevels.Of(heights, 130);
        var axis = new SurfaceAxis(Column.Uniform(0, 1, 130), 0, null);
        levels.Update(_pool, new SurfaceSpace(axis, axis, 0, null), wait: true);
        var (x, z) = (new ScaleRange(0, 0, 129), new ScaleRange(0, -0.8e308, 0.8e308));
        var transform = Transform(Camera3D.Default, x, x, z);
        var choice = new SurfaceChoice();
        choice.Choose(levels, transform, x, x, z, 1, null);
        Assert.Equal(9, choice.Tiles.Length);
        Assert.All(choice.Tiles.ToArray(), t => Assert.Equal(0, t.Level));
        Assert.Equal(0, choice.GreatestError);
        choice.Choose(levels, transform, x, x, z, 1, 1);
        Assert.Equal((1, double.PositiveInfinity, true), (choice.Tiles.Length, choice.GreatestError, choice.ReachedBudget));
    }

    /// <summary>
    /// A zoom leaves out the tiles outside the axis box, and a surface wholly outside it, or a panel without pixels, has none.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,000 × 777 vertices.
    ///
    /// Steps:
    /// - Choose for a tenth of x and y; for a z range above the surface; for a panel 0 pixels wide.
    ///
    /// Expected:
    /// - Every tile of the first overlaps the ranges, and there is one; none in the others.
    /// </remarks>
    [Fact]
    public void Choose_LeavesOutWhatIsOutside()
    {
        using var scene = new SurfaceScene(1000, 777, even: true, seed: 23);
        scene.Levels.Update(_pool, scene.Space, wait: true);
        var choice = new SurfaceChoice();
        var (x, y, z) = Ranges(scene, 0.1);
        choice.Choose(scene.Levels, Transform(Camera3D.Default, x, y, z), x, y, z, 1, null);
        Assert.NotEmpty(choice.Tiles.ToArray());
        foreach (var tile in choice.Tiles)
        {
            var (left, right) = (scene.X[(tile.Column * 64) << tile.Level], scene.X[Math.Min(((tile.Column + 1) * 64) << tile.Level, 999)]);
            var (first, last) = (scene.Y[(tile.Row * 64) << tile.Level], scene.Y[Math.Min(((tile.Row + 1) * 64) << tile.Level, 776)]);
            Assert.True(right >= x.Lower && left <= x.Upper && last >= y.Lower && first <= y.Upper, $"{tile} is outside");
        }

        var above = new ScaleRange(0, 50, 60);
        choice.Choose(scene.Levels, Transform(Camera3D.Default, x, y, above), x, y, above, 1, null);
        Assert.Equal((0, 0.0), (choice.Tiles.Length, choice.GreatestError));
        var empty = BoxTransform3D.Create(Camera3D.Default, BoxExtent3D.Cube, new(x, false), new(y, false), new(z, false), 0, 0, 0, 500);
        choice.Choose(scene.Levels, empty, x, y, z, 1, null);
        Assert.Equal(0, choice.Tiles.Length);
    }

    /// <summary>The budget goes to the largest screen error first, and holds the tiles split for a neighbor.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A flat surface of 2,049 × 2,049 vertices with a spike of 1 near one corner and one of 0.1 near the opposite one, at
    ///   odd columns and rows, seen from above at a slant by the orthographic projection, where every tile has the same pixels.
    ///
    /// Steps:
    /// - Choose at 0.01 pixels with every budget from 1 to 40, and without one.
    ///
    /// Expected:
    /// - Never more tiles than the budget; the error is that of the tall spike until its tile is of level 0, and only then
    ///   does a tile over the small one go below the level that the neighbors ask for.
    /// - Without a budget, tiles of level 0 lie over both spikes, with splits for neighbors, and no error is left.
    /// </remarks>
    [Fact]
    public void Budget_GoesToTheLargestErrorFirst()
    {
        var values = new float[2049 * 2049];
        values[(101 * 2049) + 101] = 1;
        values[(1901 * 2049) + 1901] = 0.1f;
        using var heights = Column.Wrap(values);
        using var levels = SurfaceLevels.Of(heights, 2049);
        var axis = new SurfaceAxis(Column.Uniform(0, 1, 2049), 0, null);
        levels.Update(_pool, new SurfaceSpace(axis, axis, 0, null), wait: true);
        var (x, z) = (new ScaleRange(0, 0, 2048), new ScaleRange(0, 0, 2));
        var transform = Transform(new Camera3D(0.4, 0.5, Projection3D.Orthographic), x, x, z);
        var choice = new SurfaceChoice();
        double? tall = null;
        var turned = 0;
        for (var budget = 1; budget <= 40; budget++)
        {
            choice.Choose(levels, transform, x, x, z, 0.01, budget);
            Assert.InRange(choice.Tiles.Length, 1, budget);
            Assert.True(choice.ReachedBudget);
            tall ??= choice.GreatestError;
            var (atTall, atSmall) = (LevelAt(101), LevelAt(1901));
            if (atTall > 0)
            {
                Assert.Equal(tall.Value, choice.GreatestError, 1e-6);
                Assert.True(atSmall >= 4, $"budget {budget}: level {atSmall} at the small spike, {atTall} at the tall one");
            }
            else
            {
                Assert.Equal(tall.Value / 10, choice.GreatestError, 1e-6);
                turned++;
            }
        }

        Assert.InRange(turned, 1, 39);
        choice.Choose(levels, transform, x, x, z, 0.01, null);
        Assert.Equal((0, 0, false, 0.0), (LevelAt(101), LevelAt(1901), choice.ReachedBudget, choice.GreatestError));

        int LevelAt(int vertex) =>
            choice.Tiles.ToArray().Single(t => (vertex / 64) >> t.Level == t.Column && (vertex / 64) >> t.Level == t.Row).Level;
    }

    /// <summary>Among tiles of the same error, the coarser is split first, and in one level the one with the largest number.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A flat surface of 257 × 257 vertices, 3 levels, with a spike of 1 at the same place in each of the four tiles of level
    ///   1, off every coarse vertex, seen by the orthographic projection, where every tile has the same pixels.
    ///
    /// Steps:
    /// - Choose at 0.01 pixels with budgets of 4, 7, 10, 13, and 16 tiles, room for one more split each time.
    ///
    /// Expected:
    /// - The first budget gives the four tiles of level 1; then they are split from the last to the first, row by row.
    /// </remarks>
    [Fact]
    public void Budget_AmongEqualErrors_GoesToTheLargestTileNumber()
    {
        var values = new float[257 * 257];
        foreach (var (column, row) in new[] { (41, 41), (169, 41), (41, 169), (169, 169) })
        {
            values[(row * 257) + column] = 1;
        }

        using var heights = Column.Wrap(values);
        using var levels = SurfaceLevels.Of(heights, 257);
        var axis = new SurfaceAxis(Column.Uniform(0, 1, 257), 0, null);
        levels.Update(_pool, new SurfaceSpace(axis, axis, 0, null), wait: true);
        var (x, z) = (new ScaleRange(0, 0, 256), new ScaleRange(0, 0, 2));
        var transform = Transform(new Camera3D(0.4, 0.5, Projection3D.Orthographic), x, x, z);
        var choice = new SurfaceChoice();
        for (var split = 0; split <= 4; split++)
        {
            choice.Choose(levels, transform, x, x, z, 0.01, 4 + (3 * split));
            var coarse = choice.Tiles.ToArray().Where(t => t.Level == 1).Select(t => (2 * t.Row) + t.Column).Order();
            Assert.Equal(Enumerable.Range(0, 4 - split), coarse);
            Assert.Equal(4 + (3 * split), choice.Tiles.Length);
        }
    }

    /// <summary>
    /// Where only the stitching of an edge is above the limit, the coarser neighbor is split, and otherwise the error of the
    /// stitching is reported.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A flat surface of 257 × 257 vertices with a spike of 1 at (129, 40), one column inside the first column of tiles of
    ///   level 0 past column 128. Stitching that column turns the cut of the cell beside the spike: at the cell's middle, the
    ///   original cut has 0.5 and the turned one 0.
    ///
    /// Steps:
    /// - Choose without a budget at 0.7 and at 0.3 of the pixels of the spike's height.
    ///
    /// Expected:
    /// - At 0.7, the flat tile of level 1 beside it stays, and the error reported is 0.5 of the spike's pixels.
    /// - At 0.3, the flat tile is split, though it has no error of its own, and no error is left.
    /// </remarks>
    [Fact]
    public void StitchedEdge_AboveTheLimit_SplitsTheNeighbor()
    {
        var values = new float[257 * 257];
        values[(40 * 257) + 129] = 1;
        using var heights = Column.Wrap(values);
        using var levels = SurfaceLevels.Of(heights, 257);
        var axis = new SurfaceAxis(Column.Uniform(0, 1, 257), 0, null);
        levels.Update(_pool, new SurfaceSpace(axis, axis, 0, null), wait: true);
        var (x, z) = (new ScaleRange(0, 0, 256), new ScaleRange(0, -1, 2));
        var transform = Transform(new Camera3D(0.4, 0.5, Projection3D.Orthographic), x, x, z);
        var (foot, tip) = (transform.Project(new Double3(129, 40, 1)), transform.Project(new Double3(129, 40, 2)));
        var spike = Math.Sqrt(((foot.X - tip.X) * (foot.X - tip.X)) + ((foot.Y - tip.Y) * (foot.Y - tip.Y)));
        var choice = new SurfaceChoice();
        choice.Choose(levels, transform, x, x, z, 0.7 * spike, null);
        Assert.Contains(new SurfaceTile(1, 0, 0, SurfaceEdges.None), choice.Tiles.ToArray());
        Assert.Contains(new SurfaceTile(0, 2, 0, SurfaceEdges.FirstColumn), choice.Tiles.ToArray());
        Assert.Equal(spike / 2, choice.GreatestError, 1e-6 * spike);

        choice.Choose(levels, transform, x, x, z, 0.3 * spike, null);
        Assert.DoesNotContain(choice.Tiles.ToArray(), t => t.Level == 1 && (t.Column, t.Row) == (0, 0));
        Assert.Contains(new SurfaceTile(0, 2, 0, SurfaceEdges.None), choice.Tiles.ToArray());
        Assert.Equal(0, choice.GreatestError);
    }

    /// <summary>
    /// The tiles and what is known of them do not depend on the number of workers, nor on the views chosen before
    /// (design §11, invariant 11).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,000 × 777 vertices with NaN, built by pools of 1, 2, and 7 workers.
    ///
    /// Steps:
    /// - Compare the levels bit by bit. Choose for 8 views in turn with one object, and each with a new one, with a budget and
    ///   without.
    ///
    /// Expected:
    /// - The same bytes; the same tiles in the same order, and the same error.
    /// </remarks>
    [Fact]
    public void Choose_IsDeterministic()
    {
        using var scene = new SurfaceScene(1000, 777, even: false, seed: 24);
        Array.Fill(scene.Values, float.NaN, 300_000, 40);
        scene.Levels.Update(_pool, scene.Space, wait: true);
        var used = new SurfaceChoice();
        foreach (var workers in new[] { 1, 2, 7 })
        {
            using var pool = new PlotWorkerPool(workers);
            using var levels = SurfaceLevels.Of(scene.Heights, 1000);
            levels.Update(pool, scene.Space, wait: true);
            SurfaceLevelsTests.AssertSame(scene.Levels, levels);
            for (var view = 0; view < 8; view++)
            {
                var (x, y, z) = Ranges(scene, 1 - (0.1 * view));
                var transform = Transform(new Camera3D(view, 0.6, Projection3D.Perspective(0.8)), x, y, z);
                var fresh = new SurfaceChoice();
                int? budget = view % 2 == 0 ? 50 : null;
                used.Choose(scene.Levels, transform, x, y, z, 0.5, budget);
                fresh.Choose(levels, transform, x, y, z, 0.5, budget);
                Assert.True(used.Tiles.SequenceEqual(fresh.Tiles), $"view {view}, {workers} workers");
                Assert.Equal(used.GreatestError, fresh.GreatestError);
            }
        }
    }

    /// <summary>
    /// Holes are drawn as the grid has them once the limit asks for it, and a surface of NaN alone draws nothing.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A flat surface of 600 × 500 vertices with seeded NaN: single ones, and a block of 90 × 70.
    ///
    /// Steps:
    /// - Choose at 0.001 pixels, where a cell of any level above 0 is larger. For each original cell find the tile over it.
    /// - Choose at 20 pixels. Choose over a surface of NaN.
    ///
    /// Expected:
    /// - The level's cell has a NaN corner just where the original cell has one, and tiles without NaN near stay above level 0.
    /// - At 20 pixels fewer tiles are drawn, and the error reported is within the limit and above 0.
    /// - No tile over the surface of NaN.
    /// </remarks>
    [Fact]
    public void Choose_RefinesUntilTheHolesAreTheGrids()
    {
        var random = new Random(5);
        var values = new float[600 * 500];
        for (var n = 0; n < 6; n++)
        {
            values[(random.Next(200) * 600) + random.Next(250)] = float.NaN;
        }

        for (var j = 211; j < 281; j++)
        {
            Array.Fill(values, float.NaN, (j * 600) + 33, 90);
        }

        using var heights = Column.Wrap(values);
        using var levels = SurfaceLevels.Of(heights, 600);
        var space = new SurfaceSpace(
            new SurfaceAxis(Column.Uniform(0, 1, 600), 0, null),
            new SurfaceAxis(Column.Uniform(0, 1, 500), 0, null),
            0,
            null
        );
        levels.Update(_pool, space, wait: true);
        var (x, y, z) = (new ScaleRange(0, 0, 599), new ScaleRange(0, 0, 499), new ScaleRange(0, -1, 1));
        var transform = Transform(Camera3D.Default, x, y, z);
        var choice = new SurfaceChoice();
        choice.Choose(levels, transform, x, y, z, 0.001, null);
        var fine = choice.Tiles.Length;
        Assert.Contains(choice.Tiles.ToArray(), t => t.Level > 0);
        foreach (var tile in choice.Tiles)
        {
            var step = 1 << tile.Level;
            for (var j = tile.Row * 64 * step; j < Math.Min((tile.Row + 1) * 64 * step, 499); j++)
            {
                for (var i = tile.Column * 64 * step; i < Math.Min((tile.Column + 1) * 64 * step, 599); i++)
                {
                    Assert.Equal(Whole(i, j, 1), Whole((i / step) * step, (j / step) * step, step));
                }
            }
        }

        choice.Choose(levels, transform, x, y, z, 20, null);
        Assert.True(choice.Tiles.Length < fine);
        Assert.InRange(choice.GreatestError, 0.001, 20);

        using var none = Column.Wrap(Enumerable.Repeat(float.NaN, 600 * 500).ToArray());
        using var empty = SurfaceLevels.Of(none, 600);
        empty.Update(_pool, space, wait: true);
        choice.Choose(empty, transform, x, y, z, 1, null);
        Assert.Equal(0, choice.Tiles.Length);

        bool Whole(int column, int row, int step)
        {
            var (right, last) = (Math.Min(column + step, 599), Math.Min(row + step, 499));
            return !float.IsNaN(
                values[(row * 600) + column] + values[(row * 600) + right] + values[(last * 600) + column] + values[(last * 600) + right]
            );
        }
    }

    /// <summary>A choice over levels it has seen, and a copy of a tile, allocate nothing (design §11, invariant 3).</summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,000 × 777 vertices; one choice made.
    ///
    /// Steps:
    /// - Choose for 60 cameras, with a budget and without; copy tiles of level 0 and 1.
    ///
    /// Expected:
    /// - No byte is allocated, though each camera's tiles are new.
    /// </remarks>
    [Fact]
    public void Choose_Warm_AllocatesNothing()
    {
        using var scene = new SurfaceScene(1000, 777, even: false, seed: 25);
        scene.Levels.Update(_pool, scene.Space, wait: true);
        var choice = new SurfaceChoice();
        var (x, y, z) = Ranges(scene, 0.8);
        var slice = new float[260 * 260];
        var angle = 0.0;
        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var frame = 0; frame < 60; frame++)
            {
                angle += 0.11;
                var transform = Transform(new Camera3D(angle, 0.5, Projection3D.Perspective(0.8)), x, y, z);
                choice.Choose(scene.Levels, transform, x, y, z, 0.5, frame % 2 == 0 ? 100 : null);
                scene.Levels.CopyTile(frame % 2, frame % 3, 1, 0, slice, frame % 16);
            }
        });
    }

    /// <summary>A choice checks its arguments.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Levels that have been built, and some that have not.
    ///
    /// Steps:
    /// - Choose with limits of 0 and NaN, a budget of 0, and the levels without a build.
    ///
    /// Expected:
    /// - ArgumentOutOfRangeException, and InvalidOperationException for the last.
    /// </remarks>
    [Fact]
    public void Choose_ChecksItsArguments()
    {
        using var scene = new SurfaceScene(100, 100, even: true, seed: 26);
        var choice = new SurfaceChoice();
        _ = Assert.Throws<InvalidOperationException>(() => Choose(choice, scene, Camera3D.Default, 1, null));
        scene.Levels.Update(_pool, scene.Space, wait: true);
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => Choose(choice, scene, Camera3D.Default, 0, null));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => Choose(choice, scene, Camera3D.Default, double.NaN, null));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => Choose(choice, scene, Camera3D.Default, 1, 0));
    }

    private static void Choose(SurfaceChoice choice, SurfaceScene scene, Camera3D camera, double limit, int? budget)
    {
        var (x, y, z) = Ranges(scene, 1);
        choice.Choose(scene.Levels, Transform(camera, x, y, z), x, y, z, limit, budget);
    }

    /// <summary>Returns the middle share of the surface's x and y, and of z from −2 to 4.</summary>
    private static (ScaleRange X, ScaleRange Y, ScaleRange Z) Ranges(SurfaceScene scene, double share)
    {
        return (Middle(scene.X[0], scene.X[scene.Columns - 1]), Middle(scene.Y[0], scene.Y[scene.Rows - 1]), Middle(-2, 4));
        ScaleRange Middle(double low, double high) => new(0, low + ((high - low) * (1 - share) / 2), high - ((high - low) * (1 - share) / 2));
    }

    private static Transform3D Transform(Camera3D camera, ScaleRange x, ScaleRange y, ScaleRange z) =>
        BoxTransform3D.Create(camera, BoxExtent3D.Cube, new(x, false), new(y, false), new(z, false), 0, 0, Width, Height);
}
