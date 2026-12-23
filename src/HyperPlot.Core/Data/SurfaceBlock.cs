using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HyperPlot;

/// <summary>
/// Measures a block of 64 × 64 original cells against every level (design §13.5, row K4): a worker loads the block once and
/// compares it with the triangles that each level, and each stitched edge, draws over it. Every deviation is against the
/// original vertices, so that a level's bound does not add up the levels under it.
/// </summary>
/// <remarks>
/// Both surfaces are flat between the lines of the two grids, so that their difference is greatest where two lines meet: at
/// an original vertex, or where a slanted edge of the level crosses an edge of the original grid. On an even grid the
/// diagonal of a square cell runs through original vertices and has no other crossing; on an uneven one, and for the
/// diagonal that stitching turns, the crossings are walked.
/// </remarks>
internal sealed class SurfaceBlock
{
    private const int Cells = SurfaceLayout.TileCells;
    private const int Side = SurfaceLayout.TileSide;

    // The heights of the block's vertices, row by row, and the drawn cells before each vertex in both directions, filled
    // when a height is not finite.
    private readonly double[] _z = new double[Side * Side];
    private readonly int[] _drawnBefore = new int[Side * Side];

    private readonly SurfaceHeights _source;
    private readonly SurfaceLayout _layout;
    private readonly double[] _x;
    private readonly double[] _y;
    private readonly bool _even;

    // The block's first and last vertex of the grid.
    private int _firstColumn;
    private int _lastColumn;
    private int _firstRow;
    private int _lastRow;
    private bool _whole;
    private bool _draws;
    private double _lower;
    private double _upper;

    /// <summary>Initializes a new instance of the <see cref="SurfaceBlock"/> class.</summary>
    /// <param name="layout">The grid's sizes.</param>
    /// <param name="space">The scale space to measure in.</param>
    /// <param name="source">Where the original heights are read.</param>
    public SurfaceBlock(SurfaceLayout layout, SurfaceSpace space, SurfaceHeights source)
    {
        (_layout, _source) = (layout, source);
        (_x, _y) = (space.X.Rising, space.Y.Rising);
        _even = space.X.IsEven && space.Y.IsEven;
    }

    /// <summary>Loads the block at a tile of level 0.</summary>
    /// <param name="tileColumn">The tile's column.</param>
    /// <param name="tileRow">The tile's row.</param>
    public void Load(int tileColumn, int tileRow)
    {
        (_firstColumn, _firstRow) = (tileColumn * Cells, tileRow * Cells);
        _lastColumn = Math.Min(_firstColumn + Cells, _layout.Columns - 1);
        _lastRow = Math.Min(_firstRow + Cells, _layout.Rows - 1);
        (_whole, _lower, _upper) = (true, double.PositiveInfinity, double.NegativeInfinity);
        for (var row = _firstRow; row <= _lastRow; row++)
        {
            var heights = _z.AsSpan((row - _firstRow) * Side, _lastColumn - _firstColumn + 1);
            _source.Read(row, _firstColumn, heights);
            foreach (var z in heights)
            {
                if (double.IsFinite(z))
                {
                    (_lower, _upper) = (Math.Min(_lower, z), Math.Max(_upper, z));
                }
                else
                {
                    _whole = false;
                }
            }
        }

        if (!_whole)
        {
            CountDrawnCells();
        }

        _draws = _whole || _drawnBefore[((_lastRow - _firstRow) * Side) + _lastColumn - _firstColumn] > 0;
    }

    /// <summary>Takes the block into the tile of a level that it lies in.</summary>
    /// <param name="level">The level.</param>
    /// <param name="node">The tile, or the part of it that the block's row of blocks holds.</param>
    public void Measure(int level, ref SurfaceNode node)
    {
        (node.ZLower, node.ZUpper) = (Math.Min(node.ZLower, _lower), Math.Max(node.ZUpper, _upper));
        (node.DrawsCells, node.LeavesOutCells) = (node.DrawsCells || _draws, node.LeavesOutCells || !_whole);
        if (level > 0)
        {
            for (var row = _firstRow >> level; row <= (_lastRow - 1) >> level; row++)
            {
                for (var column = _firstColumn >> level; column <= (_lastColumn - 1) >> level; column++)
                {
                    MeasureCell(level, column, row, ref node);
                }
            }
        }

        if (level < _layout.LevelCount - 1)
        {
            MeasureEdges(level, ref node);
        }
    }

    /// <summary>
    /// Returns the greatest of <paramref name="most"/> and |z − (value + slope · (x − from))| over a run of vertices.
    /// </summary>
    private static double Deviation(ReadOnlySpan<double> z, ReadOnlySpan<double> x, double value, double slope, double from, double most)
    {
        x = x[..z.Length];
        var i = 0;
        if (z.Length >= Vector128<double>.Count * 2)
        {
            var (values, slopes, froms) = (Vector128.Create(value), Vector128.Create(slope), Vector128.Create(from));
            var greatest = Vector128.CreateScalar(most);
            ref var firstZ = ref MemoryMarshal.GetReference(z);
            ref var firstX = ref MemoryMarshal.GetReference(x);
            for (; i <= z.Length - Vector128<double>.Count; i += Vector128<double>.Count)
            {
                // Both loads end at or before z.Length, which is x's length too.
                var plane = values + (slopes * (Vector128.LoadUnsafe(ref firstX, (nuint)i) - froms));
                greatest = Vector128.MaxNative(greatest, Vector128.Abs(Vector128.LoadUnsafe(ref firstZ, (nuint)i) - plane));
            }

            most = Math.Max(greatest[0], greatest[1]);
        }

        for (; i < z.Length; i++)
        {
            most = Math.Max(most, Math.Abs(z[i] - (value + (slope * (x[i] - from)))));
        }

        return most;
    }

    /// <summary>Counts the original cells with four finite corners before each vertex, to answer for any part of the block.</summary>
    private void CountDrawnCells()
    {
        _drawnBefore.AsSpan(0, Side).Clear();
        for (var row = 1; row <= _lastRow - _firstRow; row++)
        {
            var at = row * Side;
            _drawnBefore[at] = 0;
            var before = 0;
            for (var column = 1; column <= _lastColumn - _firstColumn; column++)
            {
                var corner = at + column;
                before +=
                    double.IsFinite(_z[corner])
                    && double.IsFinite(_z[corner - 1])
                    && double.IsFinite(_z[corner - Side])
                    && double.IsFinite(_z[corner - Side - 1])
                        ? 1
                        : 0;
                _drawnBefore[corner] = _drawnBefore[corner - Side] + before;
            }
        }
    }

    /// <summary>Returns the height of a vertex of the grid, in the block or outside it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double At(int column, int row) =>
        column >= _firstColumn && column <= _lastColumn && row >= _firstRow && row <= _lastRow
            ? _z[((row - _firstRow) * Side) + column - _firstColumn]
            : _source.Read(row, column);

    /// <summary>
    /// Returns whether a rectangle of the grid has no hole in the block, how many of its cells there are drawn, and the
    /// bounds of its finite heights there; the bounds are empty for a rectangle without a hole.
    /// </summary>
    private (bool Whole, int Drawn, double Lower, double Upper) Look(int left, int right, int first, int last)
    {
        (left, right) = (Math.Max(left, _firstColumn) - _firstColumn, Math.Min(right, _lastColumn) - _firstColumn);
        (first, last) = (Math.Max(first, _firstRow) - _firstRow, Math.Min(last, _lastRow) - _firstRow);
        var drawn =
            _drawnBefore[(last * Side) + right]
            - _drawnBefore[(first * Side) + right]
            - _drawnBefore[(last * Side) + left]
            + _drawnBefore[(first * Side) + left];
        if (drawn == (right - left) * (last - first))
        {
            return (true, drawn, double.PositiveInfinity, double.NegativeInfinity);
        }

        var (lower, upper) = (double.PositiveInfinity, double.NegativeInfinity);
        for (var row = first; row <= last; row++)
        {
            foreach (var z in _z.AsSpan((row * Side) + left, right - left + 1))
            {
                if (double.IsFinite(z))
                {
                    (lower, upper) = (Math.Min(lower, z), Math.Max(upper, z));
                }
            }
        }

        return (false, drawn, lower, upper);
    }

    /// <summary>Measures one cell of a level, or its part in the block, against the original cells under it.</summary>
    private void MeasureCell(int level, int column, int row, ref SurfaceNode node)
    {
        var (i0, i1) = (column << level, _layout.GridColumn(level, column + 1));
        var (j0, j1) = (row << level, _layout.GridRow(level, row + 1));
        var (z00, z10, z01, z11) = (At(i0, j0), At(i1, j0), At(i0, j1), At(i1, j1));
        var (x0, x1, y0, y1) = (_x[i0], _x[i1], _y[j0], _y[j1]);
        if (!_whole)
        {
            // The holes of a cell as wide as the block or wider are found from all its blocks (SurfaceHoles).
            if (level >= SurfaceHoles.FirstLevel)
            {
                return;
            }

            var (whole, drawn, lower, upper) = Look(i0, i1, j0, j1);
            if (!whole)
            {
                var cell = double.IsFinite(z00) && double.IsFinite(z10) && double.IsFinite(z01) && double.IsFinite(z11);
                if (cell || drawn > 0)
                {
                    node.Hole = Vector3.Max(node.Hole, SurfaceNode.Up(x1 - x0, y1 - y0, upper - lower));
                }

                return;
            }
        }

        // The last column and row are the next cell's too, which measures them when it is in the block and has no hole.
        var (left, right) = (Math.Max(i0, _firstColumn), i1 >= _lastColumn || !_whole ? Math.Min(i1, _lastColumn) + 1 : i1);
        var (first, end) = (Math.Max(j0, _firstRow), j1 >= _lastRow || !_whole ? Math.Min(j1, _lastRow) + 1 : j1);
        var (acrossX, acrossY) = (1 / (x1 - x0), 1 / (y1 - y0));
        var (slope0, slope1) = ((z10 - z00) * acrossX, (z11 - z01) * acrossX);
        var (rise0, rise1) = (z01 - z00, z11 - z10);
        if (!double.IsFinite(slope0 + slope1 + rise0 + rise1))
        {
            // A corner outside the block is not finite, and the cell is not drawn (SurfaceHoles has its hole); or heights near
            // the end of double, or steps near 0, overflow, and no plane can be compared with them.
            var drawn = double.IsFinite(z00) && double.IsFinite(z10) && double.IsFinite(z01) && double.IsFinite(z11);
            node.Deviation = drawn ? float.PositiveInfinity : node.Deviation;
            return;
        }

        var most = 0.0;
        var split = right;
        for (var j = first; j < end; j++)
        {
            // The cut from (i1, j0) to (i0, j1): the triangle of (i0, j0) lies left of it, that of (i1, j1) right of it.
            var share = (_y[j] - y0) * acrossY;
            var cut = x1 - (share * (x1 - x0));
            while (split > left && _x[split - 1] > cut)
            {
                split--;
            }

            var z = _z.AsSpan(((j - _firstRow) * Side) + left - _firstColumn, right - left);
            var x = _x.AsSpan(left, right - left);
            most = Deviation(z[..(split - left)], x, z00 + (share * rise0), slope0, x0, most);
            most = Deviation(z[(split - left)..], x[(split - left)..], z10 + (share * rise1), slope1, x1, most);
        }

        if (!(_even && i1 - i0 == j1 - j0))
        {
            most = MeasureSlant(i1, j0, z10, i0, j1, z01, most);
        }

        node.Deviation = Math.Max(node.Deviation, SurfaceNode.Up(most));
    }

    /// <summary>
    /// Walks a slanted edge of a level through the block and returns the greatest of <paramref name="most"/> and its |z|
    /// differences from the original grid where it crosses the original edges, the diagonals included.
    /// </summary>
    private double MeasureSlant(int fromColumn, int fromRow, double fromZ, int toColumn, int toRow, double toZ, double most)
    {
        var (x0, y0) = (_x[fromColumn], _y[fromRow]);
        var (dx, dy, dz) = (_x[toColumn] - x0, _y[toRow] - y0, toZ - fromZ);
        var left = Math.Max(Math.Min(fromColumn, toColumn), _firstColumn);
        var right = Math.Min(Math.Max(fromColumn, toColumn), _lastColumn);
        for (var j = Math.Max(fromRow, _firstRow); j < Math.Min(toRow, _lastRow); j++)
        {
            // The part of the edge between the rows j and j + 1, as shares of its length.
            var (start, stop) = ((_y[j] - y0) / dy, (_y[j + 1] - y0) / dy);
            var (low, high) = (x0 + (start * dx), x0 + (stop * dx));
            (low, high) = low <= high ? (low, high) : (high, low);
            var i = left;
            while (i < right && _x[i + 1] < low)
            {
                i++;
            }

            for (; i < right && _x[i] <= high; i++)
            {
                var (enter, leave) = ((_x[i] - x0) / dx, (_x[i + 1] - x0) / dx);
                (enter, leave) = enter <= leave ? (enter, leave) : (leave, enter);
                (enter, leave) = (Math.Max(enter, start), Math.Min(leave, stop));
                if (!(enter <= leave))
                {
                    continue;
                }

                var corner = ((j - _firstRow) * Side) + i - _firstColumn;
                var (z00, z10, z01, z11) = (_z[corner], _z[corner + 1], _z[corner + Side], _z[corner + Side + 1]);
                var (width, height) = (_x[i + 1] - _x[i], _y[j + 1] - _y[j]);
                var (u0, v0) = ((x0 + (enter * dx) - _x[i]) / width, (y0 + (enter * dy) - _y[j]) / height);
                var (u1, v1) = ((x0 + (leave * dx) - _x[i]) / width, (y0 + (leave * dy) - _y[j]) / height);
                most = Math.Max(most, Math.Abs(Original(u0, v0) - (fromZ + (enter * dz))));
                most = Math.Max(most, Math.Abs(Original(u1, v1) - (fromZ + (leave * dz))));

                // Where it crosses the original cell's own diagonal, u + v = 1.
                var (side0, side1) = (u0 + v0 - 1, u1 + v1 - 1);
                if ((side0 < 0 && side1 > 0) || (side0 > 0 && side1 < 0))
                {
                    var at = side0 / (side0 - side1);
                    var v = v0 + (at * (v1 - v0));
                    var share = enter + (at * (leave - enter));
                    most = Math.Max(most, Math.Abs(z10 + (v * (z01 - z10)) - (fromZ + (share * dz))));
                }

                double Original(double u, double v) =>
                    u + v <= 1 ? z00 + (u * (z10 - z00)) + (v * (z01 - z00)) : z11 + ((1 - u) * (z01 - z11)) + ((1 - v) * (z10 - z11));
            }
        }

        return most;
    }

    /// <summary>Measures the triangles that stitch the tile's edges to a tile one level coarser, where the block touches them.</summary>
    private void MeasureEdges(int level, ref SurfaceNode node)
    {
        var step = 1 << level;
        var (tileColumn, tileRow) = ((_firstColumn / Cells) >> level, (_firstRow / Cells) >> level);
        var (left, top) = (tileColumn * Cells * step, tileRow * Cells * step);
        var (right, bottom) = (left + (Cells * step), top + (Cells * step));
        var deviations = node.EdgeDeviations;
        if (SurfaceHoles.HasNeighbor(_layout, level, tileColumn, tileRow, 0) && _firstRow < top + step)
        {
            deviations[0] = MeasureEdge(level, top, 1, alongColumns: true, deviations[0], ref node);
        }

        if (SurfaceHoles.HasNeighbor(_layout, level, tileColumn, tileRow, 1) && _lastColumn > right - step)
        {
            deviations[1] = MeasureEdge(level, right, -1, alongColumns: false, deviations[1], ref node);
        }

        if (SurfaceHoles.HasNeighbor(_layout, level, tileColumn, tileRow, 2) && _lastRow > bottom - step)
        {
            deviations[2] = MeasureEdge(level, bottom, -1, alongColumns: true, deviations[2], ref node);
        }

        if (SurfaceHoles.HasNeighbor(_layout, level, tileColumn, tileRow, 3) && _firstColumn < left + step)
        {
            deviations[3] = MeasureEdge(level, left, 1, alongColumns: false, deviations[3], ref node);
        }

        node.EdgeDeviations = deviations;
    }

    /// <summary>
    /// Measures the pairs of cells along an edge (design §13.5 "辺を縫う"): the wide triangle from the edge's two kept vertices
    /// to the vertex between them one cell inward, and the triangle beside it whose cut the stitching turned. The other
    /// triangles are the level's own.
    /// </summary>
    /// <param name="level">The level.</param>
    /// <param name="edge">The row or the column of the grid the edge lies on.</param>
    /// <param name="inward">1 when the tile lies past the edge, −1 when it lies before it.</param>
    /// <param name="alongColumns">Whether the edge is a row, which runs along the columns.</param>
    /// <param name="most">The edge's deviation so far.</param>
    /// <param name="node">The tile, whose <see cref="SurfaceNode.EdgeHole"/> takes the holes.</param>
    private float MeasureEdge(int level, int edge, int inward, bool alongColumns, float most, ref SurfaceNode node)
    {
        var step = 1 << level;
        var (first, last) = alongColumns ? (_firstColumn, _lastColumn) : (_firstRow, _lastRow);
        var end = (alongColumns ? _layout.Columns : _layout.Rows) - 1;

        // The one cell of a tile that the grid's end cuts off can be shorter than a step.
        var inner = Math.Min(edge + (inward * step), (alongColumns ? _layout.Rows : _layout.Columns) - 1);
        for (var pair = first >> (level + 1); pair <= (last - 1) >> (level + 1); pair++)
        {
            var from = pair << (level + 1);
            var middle = Math.Min(from + step, end);
            var to = Math.Min(from + (2 * step), end);

            // The turned cut runs to the kept vertex that the vertex left out moved onto: the first one at the first row and
            // column, the second one at the last.
            var (kept, other) = inward > 0 ? (from, to) : (to, from);
            most = MeasurePair(level, new Pair(kept, middle, other, edge, inner, alongColumns), most, ref node);
        }

        return most;
    }

    private float MeasurePair(int level, in Pair pair, float edgeMost, ref SurfaceNode node)
    {
        var (kept, middle, other) = (pair.Kept, pair.Middle, pair.Other);
        double AtVertex(in Pair p, int along, int across) => p.AlongColumns ? At(along, across) : At(across, along);
        var (zKept, zOther) = (AtVertex(pair, kept, pair.Edge), AtVertex(pair, other, pair.Edge));
        var (zApex, zInner) = (AtVertex(pair, middle, pair.Inner), AtVertex(pair, kept, pair.Inner));
        var (alongs, acrosses) = pair.AlongColumns ? (_x, _y) : (_y, _x);
        var (low, high) = (Math.Min(kept, other), Math.Max(kept, other));
        var (near, far) = (Math.Min(pair.Edge, pair.Inner), Math.Max(pair.Edge, pair.Inner));
        if (!_whole && level < SurfaceHoles.FirstLevel)
        {
            var (whole, _, lower, upper) = pair.AlongColumns ? Look(low, high, near, far) : Look(near, far, low, high);
            if (!whole)
            {
                // Whichever triangles of a pair with a hole are drawn, a piece of it too much or too little is no larger.
                if (lower <= upper)
                {
                    var (along, across) = (alongs[high] - alongs[low], acrosses[far] - acrosses[near]);
                    var (x, y) = pair.AlongColumns ? (along, across) : (across, along);
                    node.EdgeHole = Vector3.Max(node.EdgeHole, SurfaceNode.Up(x, y, upper - lower));
                }

                return edgeMost;
            }
        }
        else if (!_whole || !(double.IsFinite(zKept) && double.IsFinite(zOther) && double.IsFinite(zApex) && double.IsFinite(zInner)))
        {
            // A hole of a pair wider than the block, here or at a corner outside it, is found from all its blocks (SurfaceHoles).
            return edgeMost;
        }

        // At a share of the way from the edge to the apex's row, the wide triangle lies between its two slanted sides and the
        // turned one between the kept vertex's line and the wide one. A pair cut off at the grid's end has its middle at an end.
        double most = 0;
        var (firstAcross, lastAcross) = pair.AlongColumns ? (_firstRow, _lastRow) : (_firstColumn, _lastColumn);
        var (firstAlong, lastAlong) = pair.AlongColumns ? (_firstColumn, _lastColumn) : (_firstRow, _lastRow);
        var (strideAlong, strideAcross) = pair.AlongColumns ? (1, Side) : (Side, 1);
        var (start, height) = (acrosses[pair.Edge], acrosses[pair.Inner] - acrosses[pair.Edge]);
        var (pKept, pApex, pOther) = (alongs[kept], alongs[middle], alongs[other]);
        var wide = (zOther - zKept) / (pOther - pKept);
        var turned = middle == kept ? 0 : (zApex - zInner) / (pApex - pKept);
        for (var across = Math.Max(near, firstAcross); across <= Math.Min(far, lastAcross); across++)
        {
            var share = (acrosses[across] - start) / height;
            var (turn, side) = (pKept + (share * (pApex - pKept)), pOther + (share * (pApex - pOther)));
            var (zTurn, zLine) = (zKept + (share * (zApex - zKept)), zKept + (share * (zInner - zKept)));
            for (var along = Math.Max(low, firstAlong); along <= Math.Min(high, lastAlong); along++)
            {
                var p = alongs[along];
                double plane;
                if (kept < other ? p < turn : p > turn)
                {
                    plane = zLine + (turned * (p - pKept));
                }
                else if (kept < other ? p <= side : p >= side)
                {
                    plane = zTurn + (wide * (p - turn));
                }
                else
                {
                    continue;
                }

                var z = _z[((across - firstAcross) * strideAcross) + ((along - firstAlong) * strideAlong)];
                most = Math.Max(most, Math.Abs(z - plane));
            }
        }

        if (middle != kept)
        {
            most = MeasureSide(pair, kept, zKept, zApex, most);
        }

        if (middle != other && !(_even && Math.Abs(other - middle) == far - near))
        {
            most = MeasureSide(pair, other, zOther, zApex, most);
        }

        return Math.Max(edgeMost, SurfaceNode.Up(most));
    }

    /// <summary>Walks a side of a pair's wide triangle, from its end on the edge to the apex, with its rows rising.</summary>
    private double MeasureSide(in Pair pair, int along, double z, double zApex, double most)
    {
        var (column, row, apexColumn, apexRow) = pair.AlongColumns
            ? (along, pair.Edge, pair.Middle, pair.Inner)
            : (pair.Edge, along, pair.Inner, pair.Middle);
        return row < apexRow
            ? MeasureSlant(column, row, z, apexColumn, apexRow, zApex, most)
            : MeasureSlant(apexColumn, apexRow, zApex, column, row, z, most);
    }

    /// <summary>Two cells of a level along an edge, by their vertices of the grid.</summary>
    /// <param name="Kept">The kept vertex the one left out moved onto, along the edge.</param>
    /// <param name="Middle">The vertex left out, along the edge; the apex stands at it one cell inward.</param>
    /// <param name="Other">The other kept vertex, along the edge.</param>
    /// <param name="Edge">The edge's row or column.</param>
    /// <param name="Inner">The row or the column one cell inward.</param>
    /// <param name="AlongColumns">Whether the edge is a row.</param>
    private readonly record struct Pair(int Kept, int Middle, int Other, int Edge, int Inner, bool AlongColumns);
}
