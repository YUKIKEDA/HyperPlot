using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// What an <see cref="OctreeIndex"/> answers from at one moment (design §13.3): the table of nodes, the cells inside
/// them, and the copy of the points, node by node. <see cref="OctreeSelection"/> chooses the nodes of a view, and <see cref="OctreeSearch"/> finds
/// the point at a pixel.
/// </summary>
internal sealed unsafe class OctreeSnapshot : IndexSnapshot
{
    // The nodes whose cells one unit of the build makes.
    private const int NodesPerUnit = 16;

    private readonly OctreeIndex _owner;
    private readonly long[] _versions;
    private readonly long _start;
    private readonly SpatialCopy? _copy;

    // The table, which this snapshot owns until FreeCore. Every read goes through Nodes.
    private OctreeNode* _nodes;
    private int _nodeCount;

    // The cells of all nodes, and for each node the place of its first one, with the number of all after the last.
    private OctreeCell* _cells;
    private long* _cellStarts;

    /// <summary>Initializes a new instance of the <see cref="OctreeSnapshot"/> class that holds nothing.</summary>
    /// <param name="owner">The index.</param>
    internal OctreeSnapshot(OctreeIndex owner)
        : base(owner.Pool)
    {
        _owner = owner;
        _versions = [];
        (XRange, YRange, ZRange) = (ScaleRange.None, ScaleRange.None, ScaleRange.None);
    }

    private OctreeSnapshot(OctreeIndex owner, OctreeBuild build, OctreeNode* nodes, int nodeCount, OctreeCell* cells, long* cellStarts)
        : base(owner.Pool)
    {
        _owner = owner;
        _versions = build.Versions;
        _start = build.Start;
        (XRange, YRange, ZRange) = (build.Ranges[0], build.Ranges[1], build.Ranges[2]);
        IsFull = true;
        PointCount = build.Table!.PointCount;
        ExcludedCount = build.Table.ExcludedCount;

        // Nothing here throws: the blocks and the copy go to the snapshot once.
        _nodes = nodes;
        _nodeCount = nodeCount;
        _cells = cells;
        _cellStarts = cellStarts;
        _copy = build.Copy;
        build.Copy = null;
        CellBytes = nodeCount == 0 ? 0 : (cellStarts[nodeCount] * sizeof(OctreeCell)) + ((nodeCount + 1L) * sizeof(long));
        ByteCount = (nodeCount * (long)sizeof(OctreeNode)) + CellBytes + (_copy?.ByteCount ?? 0);
    }

    /// <summary>
    /// Gets a value indicating whether the snapshot may differ from the columns: the first build has not ended, or a
    /// column's version has moved since its build began. Each read compares the versions again.
    /// </summary>
    public bool IsProvisional => !IsFull || !MatchesColumns;

    /// <summary>Gets the number of points of the octree: the rows whose three values are finite.</summary>
    public long PointCount { get; }

    /// <summary>Gets the number of rows that are not in the octree because a value of theirs is not finite.</summary>
    public long ExcludedCount { get; }

    /// <summary>Gets the range of x in the scale space, which the cube of level 0 spans. A snapshot that holds nothing has <see cref="ScaleRange.None"/>.</summary>
    public ScaleRange XRange { get; }

    /// <summary>Gets the range of y in the scale space.</summary>
    public ScaleRange YRange { get; }

    /// <summary>Gets the range of z in the scale space.</summary>
    public ScaleRange ZRange { get; }

    /// <summary>Gets the bytes of the table, the cells, and the copy.</summary>
    public long ByteCount { get; }

    /// <summary>Gets the bytes of the cells inside the nodes, among <see cref="ByteCount"/>.</summary>
    public long CellBytes { get; }

    /// <summary>Gets the nodes in pre-order: the one of the whole range first. Empty when the octree has no point.</summary>
    public ReadOnlySpan<OctreeNode> Nodes => new(_nodes, _nodeCount);

    /// <summary>Gets the number of units that <see cref="FillCells"/> makes the cells in.</summary>
    internal int CellUnitCount => (int)((_nodeCount + NodesPerUnit - 1L) / NodesPerUnit);

    /// <inheritdoc />
    internal override bool IsFull { get; }

    /// <inheritdoc />
    internal override bool MatchesColumns => IsFull && _owner.HasVersions(_versions);

    /// <inheritdoc />
    private protected override bool OwnsMemory => _nodes != null || _copy != null;

    /// <summary>Returns the positions of a run of points, each in the units of its node.</summary>
    /// <param name="first">The place of the first point in the copy.</param>
    /// <param name="count">The number of points.</param>
    /// <returns>The positions. In a node they are in the order of the Morton keys.</returns>
    public ReadOnlySpan<OctreePosition> Positions(long first, int count) =>
        count == 0 ? [] : _copy!.GetRegion<OctreePosition>(OctreeBuild.PositionRegion).Read(first, count);

    /// <summary>Returns the rows of a run of points.</summary>
    /// <param name="first">The place of the first point in the copy.</param>
    /// <param name="count">The number of points.</param>
    /// <returns>The rows from the first row of the octree, which <see cref="RowOf"/> makes rows of the columns.</returns>
    public ReadOnlySpan<uint> Rows(long first, int count) => count == 0 ? [] : _copy!.GetRegion<uint>(OctreeBuild.RowRegion).Read(first, count);

    /// <summary>Returns the cells inside a node (<see cref="OctreeCell.Fill"/>).</summary>
    /// <param name="node">The node's row in <see cref="Nodes"/>.</param>
    /// <returns>The cells of depth 0, then those of depth 1, and so on.</returns>
    public ReadOnlySpan<OctreeCell> Cells(int node) => CellsOf(node);

    /// <summary>Returns the row of the columns that a row of the octree is.</summary>
    /// <param name="row">The row from the first row of the octree.</param>
    /// <returns>The row of the columns.</returns>
    public long RowOf(uint row) => _start + row;

    /// <summary>Makes the snapshot of a build whose buckets are split. Its cells are not set until each unit of <see cref="FillCells"/> has run.</summary>
    /// <param name="owner">The index.</param>
    /// <param name="build">The build, whose copy the snapshot takes.</param>
    /// <returns>The snapshot, or <see langword="null"/> when the build was stopped.</returns>
    internal static OctreeSnapshot? Make(OctreeIndex owner, OctreeBuild build)
    {
        var count = OctreeJoiner.CountNodes(build);
        OctreeNode* nodes = null;
        OctreeCell* cells = null;
        long* cellStarts = null;
        try
        {
            if (count > 0)
            {
                nodes = (OctreeNode*)NativeMemory.AlignedAlloc(checked((nuint)count * (nuint)sizeof(OctreeNode)), 64);
                cellStarts = (long*)NativeMemory.AlignedAlloc(((nuint)count + 1) * sizeof(long), 64);
            }

            // The two allocations have `count` nodes and one start more, and every access is checked against them.
            var table = new Span<OctreeNode>(nodes, count);
            if (!new OctreeJoiner(build, table).Join())
            {
                return null;
            }

            var starts = new Span<long>(cellStarts, count == 0 ? 0 : count + 1);
            var total = 0L;
            for (var node = 0; node < table.Length; node++)
            {
                starts[node] = total;
                total += OctreeCell.CountAbove(OctreeCell.DepthOf(table[node]) + 1);
            }

            if (count > 0)
            {
                starts[count] = total;
                cells = (OctreeCell*)NativeMemory.AlignedAlloc(checked((nuint)total * (nuint)sizeof(OctreeCell)), 64);
            }

            var made = new OctreeSnapshot(owner, build, nodes, count, cells, cellStarts);
            nodes = null;
            cells = null;
            cellStarts = null;
            return made;
        }
        finally
        {
            NativeMemory.AlignedFree(nodes);
            NativeMemory.AlignedFree(cells);
            NativeMemory.AlignedFree(cellStarts);
        }
    }

    /// <summary>Makes the cells of some nodes, before the snapshot is published.</summary>
    /// <param name="unit">The unit, below <see cref="CellUnitCount"/>. Units may run at once.</param>
    internal void FillCells(int unit)
    {
        var nodes = Nodes;
        var end = (int)Math.Min(nodes.Length, (unit + 1L) * NodesPerUnit);
        for (var row = unit * NodesPerUnit; row < end; row++)
        {
            ref readonly var node = ref nodes[row];
            OctreeCell.Fill(Positions(node.First, node.Count), Rows(node.First, node.Count), OctreeCell.DepthOf(node), CellsOf(row));
        }
    }

    /// <inheritdoc />
    private protected override void FreeCore()
    {
        _nodeCount = 0;
        NativeMemory.AlignedFree(_nodes);
        NativeMemory.AlignedFree(_cells);
        NativeMemory.AlignedFree(_cellStarts);
        _nodes = null;
        _cells = null;
        _cellStarts = null;
        _copy?.Dispose();
    }

    private Span<OctreeCell> CellsOf(int node)
    {
        if ((uint)node >= (uint)_nodeCount)
        {
            ThrowHelper.ThrowIndexOutOfBlock(node, _nodeCount);
        }

        // There are _nodeCount + 1 starts, which rise to the number of cells allocated. A node has no more cells than points.
        return new Span<OctreeCell>(_cells + _cellStarts[node], (int)(_cellStarts[node + 1] - _cellStarts[node]));
    }
}
