namespace HyperPlot.Tests;

/// <summary>The lists of a tile's triangles for each shape of its edges (design §13.5 "辺を縫う", row K4).</summary>
public sealed class SurfaceStitchTests
{
    /// <summary>
    /// Each list covers the tile once, uses no odd vertex of a coarse edge and every other vertex, and has no more triangles
    /// than the plain tile.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The 16 shapes.
    ///
    /// Steps:
    /// - Count the triangles over a point in each half of each cell, off the diagonals; sum the areas; mark the vertices used.
    /// - Count each side of the triangles, by its two vertices.
    ///
    /// Expected:
    /// - Every point lies in one triangle; every triangle turns counterclockwise; the vertices left out are just the odd ones
    ///   of the coarse edges; each side is used once in each direction, but for the tile's outline, used once.
    /// - The plain tile has 8,192 triangles, and each coarse edge takes 32 away.
    /// </remarks>
    [Fact]
    public void Lists_CoverTheTileOnce()
    {
        for (var shape = 0; shape < 16; shape++)
        {
            var edges = (SurfaceEdges)shape;
            var (first, count) = SurfaceStitch.ListOf(edges);
            var used = new bool[65 * 65];
            var covered = new int[64, 64, 2];
            var sides = new HashSet<(int From, int To)>();
            foreach (var three in SurfaceStitch.Indices.Slice(first, count).ToArray().Chunk(3))
            {
                var p = Array.ConvertAll(three, i => (X: i % 65, Y: i / 65));
                Assert.True(Turn((p[0].X, p[0].Y), p[1], p[2]) > 0, $"shape {shape}: a triangle is turned or flat");
                for (var k = 0; k < 3; k++)
                {
                    used[three[k]] = true;
                    Assert.True(sides.Add((three[k], three[(k + 1) % 3])), $"shape {shape}: a side is used twice the same way");
                }

                for (var y = p.Min(v => v.Y); y < p.Max(v => v.Y); y++)
                {
                    for (var x = p.Min(v => v.X); x < p.Max(v => v.X); x++)
                    {
                        for (var half = 0; half < 2; half++)
                        {
                            // Off every line through two vertices near it.
                            var at = half == 0 ? (x + 0.31, y + 0.22) : (x + 0.72, y + 0.83);
                            covered[x, y, half] += Turn(at, p[0], p[1]) > 0 && Turn(at, p[1], p[2]) > 0 && Turn(at, p[2], p[0]) > 0 ? 1 : 0;
                        }
                    }
                }
            }

            Assert.All(covered.Cast<int>(), n => Assert.Equal(1, n));
            foreach (var (from, to) in sides)
            {
                var ((x0, y0), (x1, y1)) = ((from % 65, from / 65), (to % 65, to / 65));
                var outline = (x0 == x1 && (x0 is 0 or 64)) || (y0 == y1 && (y0 is 0 or 64));
                Assert.Equal(!outline, sides.Contains((to, from)));
            }

            var coarse = 0;
            for (var i = 0; i < used.Length; i++)
            {
                var (row, column) = Math.DivRem(i, 65);
                var left =
                    (row == 0 && edges.HasFlag(SurfaceEdges.FirstRow) && column % 2 == 1)
                    || (row == 64 && edges.HasFlag(SurfaceEdges.LastRow) && column % 2 == 1)
                    || (column == 0 && edges.HasFlag(SurfaceEdges.FirstColumn) && row % 2 == 1)
                    || (column == 64 && edges.HasFlag(SurfaceEdges.LastColumn) && row % 2 == 1);
                Assert.Equal(!left, used[i]);
                coarse += left ? 1 : 0;
            }

            Assert.Equal(8192 - coarse, count / 3);
        }

        static double Turn((double X, double Y) a, (double X, double Y) b, (double X, double Y) c) =>
            ((b.X - a.X) * (c.Y - a.Y)) - ((b.Y - a.Y) * (c.X - a.X));
    }

    /// <summary>
    /// Two tiles that share an edge use the same grid points on it, with the same heights bit for bit, whatever their levels
    /// and sides (Issue #482 Decision 4).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 460 × 331 vertices (ends that are no multiple of a tile at any level), 4 levels, levels 0 to 2 against the same level
    ///   and one coarser.
    ///
    /// Steps:
    /// - For every tile and each of its edges with a neighbor, of the same level or coarser, take the sides of its triangles
    ///   on the edge, in the shape of that neighbor; take the neighbor's plain sides on the part of the edge they share.
    /// - Copy both tiles and compare the heights of the edge's vertices.
    ///
    /// Expected:
    /// - The two sets of sides are equal and not empty, and the heights of each grid point are the same float.
    /// </remarks>
    [Fact]
    public void SharedEdges_UseTheSamePoints()
    {
        using var pool = new PlotWorkerPool(2);
        using var scene = new SurfaceScene(460, 331, even: false, seed: 3);
        scene.Levels.Update(pool, scene.Space, wait: true);
        var layout = scene.Levels.Layout;
        Assert.Equal(4, layout.LevelCount);
        var compared = 0;
        for (var level = 0; level < 3; level++)
        {
            for (var tile = 0; tile < layout.TileColumns(level) * layout.TileRows(level); tile++)
            {
                var (row, column) = Math.DivRem(tile, layout.TileColumns(level));
                for (var edge = 0; edge < 4; edge++)
                {
                    var (nextColumn, nextRow) = (
                        column
                            + (
                                edge == 1 ? 1
                                : edge == 3 ? -1
                                : 0
                            ),
                        row
                            + (
                                edge == 0 ? -1
                                : edge == 2 ? 1
                                : 0
                            )
                    );
                    if (nextColumn < 0 || nextRow < 0 || nextColumn >= layout.TileColumns(level) || nextRow >= layout.TileRows(level))
                    {
                        continue;
                    }

                    for (var up = 0; up < 2; up++)
                    {
                        // Two tiles under one of the next level have no coarser neighbor between them.
                        if (up == 1 && (column >> 1, row >> 1) == (nextColumn >> 1, nextRow >> 1))
                        {
                            continue;
                        }

                        var line = edge switch
                        {
                            0 => (row * 64) << level,
                            1 => ((column + 1) * 64) << level,
                            2 => ((row + 1) * 64) << level,
                            _ => (column * 64) << level,
                        };
                        var isRow = edge is 0 or 2;
                        var from = ((isRow ? column : row) * 64) << level;
                        var to = Math.Min(from + (64 << level), (isRow ? 460 : 331) - 1);
                        var mine = Sides(level, column, row, up == 1 ? (SurfaceEdges)(1 << edge) : SurfaceEdges.None);
                        var theirs = Sides(level + up, nextColumn >> up, nextRow >> up, SurfaceEdges.None);
                        Assert.NotEmpty(mine);
                        Assert.True(mine.SetEquals(theirs), $"level {level}, tile ({column}, {row}), edge {edge}, a neighbor {up} levels up");

                        var (heights, others) = (Heights(level, column, row), Heights(level + up, nextColumn >> up, nextRow >> up));
                        foreach (var point in mine.SelectMany(s => new[] { s.From, s.To }).Distinct())
                        {
                            var vertex = isRow ? (point, line) : (line, point);
                            Assert.Equal(BitConverter.SingleToInt32Bits(heights[vertex]), BitConverter.SingleToInt32Bits(others[vertex]));
                            compared++;
                        }

                        HashSet<(int From, int To)> Sides(int l, int c, int r, SurfaceEdges shape) =>
                            [
                                .. SurfaceReference
                                    .Triangles(layout, l, c, r, shape)
                                    .SelectMany(t => new[] { (t[0], t[1]), (t[1], t[2]), (t[2], t[0]) })
                                    .Where(s => isRow ? s.Item1.Row == line && s.Item2.Row == line : s.Item1.Column == line && s.Item2.Column == line)
                                    .Select(s => isRow ? (s.Item1.Column, s.Item2.Column) : (s.Item1.Row, s.Item2.Row))
                                    .Select(s => (From: Math.Min(s.Item1, s.Item2), To: Math.Max(s.Item1, s.Item2)))
                                    .Where(s => s.From >= from && s.To <= to),
                            ];
                    }
                }
            }
        }

        Assert.True(compared > 5000);

        Dictionary<(int Column, int Row), float> Heights(int level, int column, int row)
        {
            var slice = new float[260 * 260];
            scene.Levels.CopyTile(level, column, row, 0.123, slice, 5);
            var heights = new Dictionary<(int, int), float>();
            for (var i = 0; i < 65 * 65; i++)
            {
                var (j, k) = Math.DivRem(i, 65);
                heights[(Math.Min(((column * 64) + k) << level, 459), Math.Min(((row * 64) + j) << level, 330))] = slice[((65 + j) * 260) + 65 + k];
            }

            return heights;
        }
    }
}
