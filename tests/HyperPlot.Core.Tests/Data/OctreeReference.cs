namespace HyperPlot.Tests;

/// <summary>
/// The octree as the design defines it (design §13.3), made from the top down with lists: no keys, no buckets, no
/// sorting. It takes the points of <see cref="OctreeData"/>, whose values are their shares of the range.
/// </summary>
internal sealed class OctreeReference
{
    private const int DeepestLevel = 21;

    private readonly OctreeData _data;
    private readonly OctreeTuning _tuning;

    private OctreeReference(OctreeData data, OctreeTuning tuning) => (_data, _tuning) = (data, tuning);

    /// <summary>Gets the nodes: a node before those below it, and the halves of a cube by z, then y, then x.</summary>
    public List<Node> Nodes { get; } = [];

    /// <summary>Makes the octree.</summary>
    public static OctreeReference Of(OctreeData data, OctreeTuning tuning)
    {
        var reference = new OctreeReference(data, tuning);
        var rows = Enumerable.Range(0, data.Count).Where(data.IsFinite).ToList();
        if (rows.Count > 0)
        {
            reference.Add(rows, 0);
        }

        return reference;
    }

    /// <summary>Returns the number, along each axis, of the cube of a level that holds a row.</summary>
    public static (long X, long Y, long Z) CubeOf(OctreeData data, int row, int level)
    {
        return (Along(data.X[row]), Along(data.Y[row]), Along(data.Z[row]));

        // The upper end of the range is in the last cube. An axis with one value has one cube.
        long Along(double share) => Math.Min((long)Math.Floor(Math.ScaleB(share, level)), (1L << level) - 1);
    }

    private void Add(List<int> rows, int level)
    {
        var cube = CubeOf(_data, rows[0], level);
        var node = new Node(level, cube, rows);
        Nodes.Add(node);
        if (rows.Count > _tuning.LeafCapacity)
        {
            if (level == DeepestLevel)
            {
                // The points that one node does not hold go to more nodes of the cube, below the first one.
                var parts = rows.Chunk(_tuning.MostKept).ToList();
                node.Rows = [.. parts[0]];
                foreach (var part in parts.Skip(1))
                {
                    Nodes.Add(new Node(level, cube, [.. part]) { End = Nodes.Count + 1 });
                }
            }
            else
            {
                Split(node, rows);
            }
        }

        node.End = Nodes.Count;
    }

    private void Split(Node node, List<int> rows)
    {
        var cells = Math.Min(node.Level + _tuning.ThinningBits, DeepestLevel);
        node.Rows = [.. rows.GroupBy(row => CubeOf(_data, row, cells)).Select(cell => cell.MinBy(row => _tuning.PriorityOf((uint)row))).Order()];
        foreach (
            var child in rows.Except(node.Rows)
                .GroupBy(row => CubeOf(_data, row, node.Level + 1))
                .OrderBy(child => child.Key.Z)
                .ThenBy(child => child.Key.Y)
                .ThenBy(child => child.Key.X)
        )
        {
            Add([.. child], node.Level + 1);
        }
    }

    /// <summary>A node: its level, and its cube.</summary>
    internal sealed class Node(int level, (long X, long Y, long Z) cube, List<int> rows)
    {
        /// <summary>Gets the level.</summary>
        public int Level { get; } = level;

        /// <summary>Gets the cube.</summary>
        public (long X, long Y, long Z) Cube { get; } = cube;

        /// <summary>Gets or sets the node's own rows, in ascending order.</summary>
        public List<int> Rows { get; set; } = rows;

        /// <summary>Gets or sets the place in the list after the last node below this one.</summary>
        public int End { get; set; }
    }
}
