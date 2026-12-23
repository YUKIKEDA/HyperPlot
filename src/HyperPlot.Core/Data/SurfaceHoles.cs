using System.Numerics;

namespace HyperPlot;

/// <summary>
/// Finds the holes of the levels whose cells are a block of 64 × 64 original cells or wider (design §13.5 "欠け", row K4).
/// What such a cell draws depends on all the blocks under it and on its corners outside each of them, so that no block alone
/// can tell it, nor the cell's size along z.
/// </summary>
/// <param name="layout">The grid's sizes.</param>
/// <param name="space">The scale space the blocks were measured in.</param>
/// <param name="heights">Where the original heights are read.</param>
/// <param name="blocks">What is known of each block, row by row: the tiles of level 0.</param>
internal sealed class SurfaceHoles(SurfaceLayout layout, SurfaceSpace space, SurfaceHeights heights, SurfaceNode[] blocks)
{
    /// <summary>The first level whose cells are not smaller than a block.</summary>
    public const int FirstLevel = 6;

    private const int Cells = SurfaceLayout.TileCells;

    /// <summary>Returns whether a tile's edge has a tile past it, in the grid.</summary>
    /// <param name="layout">The grid's sizes.</param>
    /// <param name="level">The tile's level.</param>
    /// <param name="tileColumn">The tile's column.</param>
    /// <param name="tileRow">The tile's row.</param>
    /// <param name="edge">The edge's place in <see cref="SurfaceNode.EdgeDeviations"/>.</param>
    public static bool HasNeighbor(SurfaceLayout layout, int level, int tileColumn, int tileRow, int edge) =>
        edge switch
        {
            0 => tileRow > 0,
            1 => tileColumn < layout.TileColumns(level) - 1,
            2 => tileRow < layout.TileRows(level) - 1,
            _ => tileColumn > 0,
        };

    /// <summary>Takes the holes of a tile's cells, and of the triangles that stitch its edges, into the tile.</summary>
    /// <param name="level">The tile's level, <see cref="FirstLevel"/> or above.</param>
    /// <param name="tileColumn">The tile's column.</param>
    /// <param name="tileRow">The tile's row.</param>
    /// <param name="node">The tile, put together from its blocks.</param>
    public void Measure(int level, int tileColumn, int tileRow, ref SurfaceNode node)
    {
        // Without an original cell left out, every height under the tile is finite, and every cell is drawn.
        if (!node.LeavesOutCells)
        {
            return;
        }

        var (column, row) = (tileColumn * Cells, tileRow * Cells);
        var (columns, rows) = (layout.ColumnsOf(level) - 1, layout.RowsOf(level) - 1);
        for (var j = row; j < Math.Min(row + Cells, rows); j++)
        {
            for (var i = column; i < Math.Min(column + Cells, columns); i++)
            {
                var (size, under) = Look(level, i, i + 1, j, j + 1);
                if (under.LeavesOutCells && (under.DrawsCells || IsDrawn(level, i, j)))
                {
                    node.Hole = Vector3.Max(node.Hole, size);
                }
            }
        }

        for (var edge = 0; edge < 4 && level < layout.LevelCount - 1; edge++)
        {
            if (!HasNeighbor(layout, level, tileColumn, tileRow, edge))
            {
                continue;
            }

            var inward = edge is 1 or 2 ? Cells - 1 : 0;
            for (var pair = 0; pair < Cells; pair += 2)
            {
                var (left, first) = edge is 0 or 2 ? (column + pair, row + inward) : (column + inward, row + pair);
                var (right, end) = edge is 0 or 2 ? (left + 2, first + 1) : (left + 1, first + 2);
                if (left >= columns || first >= rows)
                {
                    break;
                }

                var (size, under) = Look(level, left, right, first, end);
                if (under.LeavesOutCells && under.ZLower <= under.ZUpper)
                {
                    node.EdgeHole = Vector3.Max(node.EdgeHole, size);
                }
            }
        }
    }

    /// <summary>Returns the size of a rectangle of a level's cells in x, y, and z, and its blocks put together.</summary>
    private (Vector3 Size, SurfaceNode Under) Look(int level, int left, int right, int first, int end)
    {
        var (i0, i1) = (layout.GridColumn(level, left), layout.GridColumn(level, right));
        var (j0, j1) = (layout.GridRow(level, first), layout.GridRow(level, end));
        var under = SurfaceNode.Empty;
        for (var j = j0 / Cells; j <= (j1 - 1) / Cells; j++)
        {
            for (var i = i0 / Cells; i <= (i1 - 1) / Cells; i++)
            {
                under.Add(blocks[(j * layout.TileColumns(0)) + i]);
            }
        }

        var (x, y) = (space.X.Rising, space.Y.Rising);
        return (SurfaceNode.Up(x[i1] - x[i0], y[j1] - y[j0], under.ZUpper - under.ZLower), under);
    }

    private bool IsDrawn(int level, int column, int row)
    {
        var (i0, i1) = (layout.GridColumn(level, column), layout.GridColumn(level, column + 1));
        var (j0, j1) = (layout.GridRow(level, row), layout.GridRow(level, row + 1));
        return double.IsFinite(heights.Read(j0, i0))
            && double.IsFinite(heights.Read(j0, i1))
            && double.IsFinite(heights.Read(j1, i0))
            && double.IsFinite(heights.Read(j1, i1));
    }
}
