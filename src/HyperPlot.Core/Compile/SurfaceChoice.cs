using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// Chooses the tiles of a surface for a view (design §13.5, row K4). From the one tile of the top level, the tile with the
/// largest screen error is split first, until none is above the limit or the budget is reached. Neighbors never differ by
/// more than one level: a tile whose neighbor is already coarser waits for the neighbor to be split. A tile outside the axis
/// box or the panel is neither drawn nor split. The result depends on the levels, the view, the limit, and the budget only.
/// </summary>
/// <remarks>
/// A tile's screen error covers the triangles that stitch it, too: where a stitched edge is above the limit, the coarser
/// neighbor is split, so that a choice without a budget is within the limit everywhere. Its arrays are made for the levels it
/// is given, and a choice over the same levels allocates nothing.
/// </remarks>
internal sealed class SurfaceChoice
{
    private readonly int[] _splitting = new int[32];
    private readonly int[] _pending = new int[(3 * 32) + 1];
    private SurfaceLayout? _layout;
    private SurfaceNode[] _nodes = [];
    private Place[] _places = [];
    private Seen[] _seen = [];
    private ulong[] _heap = [];
    private SurfaceTile[] _tiles = [];
    private int _heapCount;
    private int _drawn;
    private double _limit;

    /// <summary>What a choice has made of a tile.</summary>
    private enum Place : byte
    {
        /// <summary>Not looked at: a tile above it is drawn or out of view.</summary>
        Under,

        /// <summary>Drawn.</summary>
        Drawn,

        /// <summary>Its four tiles stand for it.</summary>
        Split,

        /// <summary>Outside the axis box or the panel.</summary>
        Outside,
    }

    /// <summary>Gets the tiles to draw, in an order that depends on the tiles alone.</summary>
    public ReadOnlySpan<SurfaceTile> Tiles => _tiles.AsSpan(0, _drawn);

    /// <summary>Gets the greatest screen error of the tiles, in physical pixels: above the limit only when the budget was reached.</summary>
    public double GreatestError { get; private set; }

    /// <summary>Gets a value indicating whether a tile above the limit was left because of the budget.</summary>
    public bool ReachedBudget { get; private set; }

    /// <summary>Gets the number of tiles split only so that a finer neighbor could be.</summary>
    public int NeighborSplits { get; private set; }

    /// <summary>Chooses the tiles for a view.</summary>
    /// <param name="levels">The levels, built once.</param>
    /// <param name="transform">The panel's transform.</param>
    /// <param name="x">The x range the axis box shows.</param>
    /// <param name="y">The y range the axis box shows.</param>
    /// <param name="z">The z range the axis box shows.</param>
    /// <param name="limit">The greatest screen error allowed, in physical pixels, greater than 0.</param>
    /// <param name="budget">
    /// The most tiles to draw, 1 or more, those split for a neighbor included; null for a view that stands still or a headless
    /// one, which reaches the limit.
    /// </param>
    /// <exception cref="InvalidOperationException">The levels have not been built.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is not above 0, or <paramref name="budget"/> is below 1.</exception>
    public void Choose(SurfaceLevels levels, in Transform3D transform, in ScaleRange x, in ScaleRange y, in ScaleRange z, double limit, int? budget)
    {
        if (!(limit > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "The greatest screen error allowed is above 0 pixels.");
        }

        var most = budget ?? int.MaxValue;
        ArgumentOutOfRangeException.ThrowIfLessThan(most, 1, nameof(budget));
        if (levels.Nodes is not { } nodes)
        {
            throw new InvalidOperationException("The levels of the surface have not been built.");
        }

        Reset(levels.Layout, nodes.Items);
        _limit = limit;
        var view = new SurfaceView(transform, x, y, z, nodes.Space);
        var top = levels.Layout.LevelCount - 1;
        if (view.IsEmpty || !Look(view, nodes.Space, top, 0, 0))
        {
            return;
        }

        _drawn = 1;
        Enter(top, 0, 0);
        while (_heapCount > 0)
        {
            var node = Pop();
            if (_places[node] == Place.Drawn && !SplitWithNeighbors(view, nodes.Space, node, most))
            {
                ReachedBudget = true;
                break;
            }
        }

        Collect(top);
        _nodes = [];
    }

    private static uint OrderOf(double error) => BitConverter.SingleToUInt32Bits((float)error);

    private void Reset(SurfaceLayout layout, SurfaceNode[] nodes)
    {
        if (!ReferenceEquals(layout, _layout))
        {
            _layout = layout;
            _places = new Place[layout.NodeCount];
            _seen = new Seen[layout.NodeCount];
            _tiles = new SurfaceTile[layout.TileColumns(0) * layout.TileRows(0)];

            // A tile is queued at most once for its own error, and twice, for its two outer edges, on behalf of a neighbor.
            _heap = new ulong[3 * layout.NodeCount];
        }

        _nodes = nodes;
        _places.AsSpan().Clear();
        (_heapCount, _drawn, GreatestError, ReachedBudget, NeighborSplits) = (0, 0, 0, false, 0);
    }

    /// <summary>Places a tile as drawn or outside, and keeps its pixels for a move of 1.</summary>
    private bool Look(in SurfaceView view, SurfaceSpace space, int level, int column, int row)
    {
        var layout = _layout!;
        var node = layout.Node(level, column, row);
        const int cells = SurfaceLayout.TileCells;
        var (x0, x1) = (space.X[layout.GridColumn(level, column * cells)], space.X[layout.GridColumn(level, (column + 1) * cells)]);
        var (y0, y1) = (space.Y[layout.GridRow(level, row * cells)], space.Y[layout.GridRow(level, (row + 1) * cells)]);
        ref readonly var known = ref _nodes[node];
        var seen = view.TryLook(
            new Double3(Math.Min(x0, x1), Math.Min(y0, y1), known.ZLower),
            new Double3(Math.Max(x0, x1), Math.Max(y0, y1), known.ZUpper),
            known.Hole != default || known.EdgeHole != default,
            out var pixels
        );
        _places[node] = seen ? Place.Drawn : Place.Outside;
        if (seen)
        {
            _seen[node] = new Seen(pixels.Z, SizeOf(known.Hole, pixels), SizeOf(known.EdgeHole, pixels));
        }

        return seen;
    }

    /// <summary>Queues a drawn tile above the limit, and its coarser neighbors where stitching to them is.</summary>
    private void Enter(int level, int column, int row)
    {
        var node = _layout!.Node(level, column, row);
        ref readonly var known = ref _nodes[node];
        ref readonly var seen = ref _seen[node];
        var error = seen.Error(known.Deviation);
        if (level > 0 && error > _limit)
        {
            Push(error, node);
        }

        var outer = OuterEdges(column, row);
        for (var i = 0; i < 2; i++)
        {
            var edge = i == 0 ? outer.OfRow : outer.OfColumn;
            var stitched = seen.EdgeError(known.EdgeDeviations[edge]);
            if (stitched > _limit && CoarserAt(level, column, row, edge) is >= 0 and var neighbor)
            {
                Push(stitched, neighbor);
            }
        }
    }

    /// <summary>
    /// Returns the two edges of a tile past which a coarser one can lie: past the other two lie tiles of the same four.
    /// </summary>
    private static (int OfRow, int OfColumn) OuterEdges(int column, int row) => (row % 2 == 0 ? 0 : 2, column % 2 == 0 ? 3 : 1);

    /// <summary>Returns the pixels a hole's size takes at most.</summary>
    private static double SizeOf(in Vector3 hole, in Double3 pixels) => (hole.X * pixels.X) + (hole.Y * pixels.Y) + (hole.Z * pixels.Z);

    /// <summary>Returns the drawn tile one level coarser past an edge, or −1.</summary>
    private int CoarserAt(int level, int column, int row, int edge)
    {
        var layout = _layout!;
        (column, row) = edge switch
        {
            0 => (column, row - 1),
            1 => (column + 1, row),
            2 => (column, row + 1),
            _ => (column - 1, row),
        };
        if (level == layout.LevelCount - 1 || (uint)column >= (uint)layout.TileColumns(level) || (uint)row >= (uint)layout.TileRows(level))
        {
            return -1;
        }

        // The neighbor's own level was not reached only when a tile above it is drawn or outside.
        var coarser = layout.Node(level + 1, column >> 1, row >> 1);
        return _places[coarser] == Place.Drawn ? coarser : -1;
    }

    /// <summary>
    /// Splits a tile, after each coarser neighbor that would then be two levels coarser. Each split alone keeps neighbors
    /// within one level, so that the budget can stop between two of them.
    /// </summary>
    /// <returns>Whether the budget had room.</returns>
    private bool SplitWithNeighbors(in SurfaceView view, SurfaceSpace space, int node, int most)
    {
        // Each neighbor waited for is a level coarser than the one before it, so that the levels bound the depth.
        var depth = 1;
        _splitting[0] = node;
        while (depth > 0)
        {
            var next = _splitting[depth - 1];
            var (level, column, row) = _layout!.TileOf(next);
            var outer = OuterEdges(column, row);
            var neighbor = CoarserAt(level, column, row, outer.OfRow);
            neighbor = neighbor >= 0 ? neighbor : CoarserAt(level, column, row, outer.OfColumn);

            if (neighbor >= 0)
            {
                _splitting[depth++] = neighbor;
                continue;
            }

            if (!Split(view, space, next, level, column, row, most))
            {
                return false;
            }

            depth--;
            NeighborSplits += depth > 0 ? 1 : 0;
        }

        return true;
    }

    /// <summary>Puts a tile's four tiles in its place, or leaves it when they do not fit in the budget.</summary>
    private bool Split(in SurfaceView view, SurfaceSpace space, int node, int level, int column, int row, int most)
    {
        var layout = _layout!;
        level--;
        var (first, firstRow) = (2 * column, 2 * row);
        var (end, endRow) = (Math.Min(first + 2, layout.TileColumns(level)), Math.Min(firstRow + 2, layout.TileRows(level)));
        var seen = 0;
        for (var r = firstRow; r < endRow; r++)
        {
            for (var c = first; c < end; c++)
            {
                seen += Look(view, space, level, c, r) ? 1 : 0;
            }
        }

        if (_drawn - 1 + seen > most)
        {
            for (var r = firstRow; r < endRow; r++)
            {
                _places.AsSpan(layout.Node(level, first, r), end - first).Clear();
            }

            return false;
        }

        _places[node] = Place.Split;
        _drawn += seen - 1;
        for (var r = firstRow; r < endRow; r++)
        {
            for (var c = first; c < end; c++)
            {
                if (_places[layout.Node(level, c, r)] == Place.Drawn)
                {
                    Enter(level, c, r);
                }
            }
        }

        return true;
    }

    /// <summary>Writes the drawn tiles, depth first from the top, with their coarse edges, and takes the greatest error.</summary>
    private void Collect(int top)
    {
        var layout = _layout!;
        var (count, depth) = (0, 1);
        _pending[0] = layout.Node(top, 0, 0);
        while (depth > 0)
        {
            var node = _pending[--depth];
            if (_places[node] == Place.Outside)
            {
                continue;
            }

            var (level, column, row) = layout.TileOf(node);
            if (_places[node] == Place.Split)
            {
                for (var r = Math.Min((2 * row) + 1, layout.TileRows(level - 1) - 1); r >= 2 * row; r--)
                {
                    for (var c = Math.Min((2 * column) + 1, layout.TileColumns(level - 1) - 1); c >= 2 * column; c--)
                    {
                        _pending[depth++] = layout.Node(level - 1, c, r);
                    }
                }

                continue;
            }

            ref readonly var known = ref _nodes[node];
            ref readonly var seen = ref _seen[node];
            var error = seen.Error(known.Deviation);
            var edges = SurfaceEdges.None;
            var outer = OuterEdges(column, row);
            for (var i = 0; i < 2; i++)
            {
                var edge = i == 0 ? outer.OfRow : outer.OfColumn;
                if (CoarserAt(level, column, row, edge) >= 0)
                {
                    edges |= (SurfaceEdges)(1 << edge);
                    error = Math.Max(error, seen.EdgeError(known.EdgeDeviations[edge]));
                }
            }

            GreatestError = Math.Max(GreatestError, error);
            _tiles[count++] = new SurfaceTile(level, column, row, edges);
        }
    }

    // A heap of (error, tile) in one number: the largest error first, and among equal ones the largest tile number, which is
    // the coarsest level's. A positive float's bits order as the float does.
    private void Push(double error, int node)
    {
        // A tile that is in the heap for as large an error comes no sooner for this one.
        var order = OrderOf(error);
        ref var queued = ref _seen[node].Queued;
        if (order <= queued)
        {
            return;
        }

        queued = order;
        var item = ((ulong)order << 32) | (uint)node;
        var at = _heapCount++;
        while (at > 0 && _heap[(at - 1) / 2] < item)
        {
            _heap[at] = _heap[(at - 1) / 2];
            at = (at - 1) / 2;
        }

        _heap[at] = item;
    }

    private int Pop()
    {
        var top = _heap[0];
        var item = _heap[--_heapCount];
        var at = 0;
        while (true)
        {
            var child = (2 * at) + 1;
            if (child >= _heapCount)
            {
                break;
            }

            child += child + 1 < _heapCount && _heap[child + 1] > _heap[child] ? 1 : 0;
            if (_heap[child] <= item)
            {
                break;
            }

            _heap[at] = _heap[child];
            at = child;
        }

        _heap[at] = item;
        return (int)(uint)top;
    }

    /// <summary>What a view makes of a tile, besides its place.</summary>
    private struct Seen(double pixels, double hole, double edgeHole)
    {
        /// <summary>The largest error the tile has been queued for, as <see cref="OrderOf"/>, or 0.</summary>
        public uint Queued;

        /// <summary>Returns the screen error of the tile's own triangles, from their deviation along z.</summary>
        /// <remarks>A piece too much or too little is no farther from the surface's edge than the size of the cell it is a part of.</remarks>
        public readonly double Error(float deviation) => Math.Max(deviation * pixels, hole);

        /// <summary>Returns the screen error of the triangles that stitch an edge, from their deviation along z.</summary>
        public readonly double EdgeError(float deviation) => Math.Max(deviation * pixels, edgeHole);
    }
}
