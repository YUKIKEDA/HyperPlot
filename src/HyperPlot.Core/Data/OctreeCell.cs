using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// A cube inside a node of an <see cref="OctreeIndex"/> (design §13.3 "節点の中のセル"): where the node's own points in it
/// begin, and the least of their rows. They end where those of the next cube of its depth begin.
/// </summary>
/// <param name="Start">The first point, from the node's first.</param>
/// <param name="LeastRow">The least row, from the first row of the octree. <see cref="uint.MaxValue"/> without a point.</param>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct OctreeCell(int Start, uint LeastRow)
{
    /// <summary>The most points of a cube of the last depth, on average over the node's cubes.</summary>
    private const int MostPoints = 128;

    /// <summary>Returns how many times the cube of a node is halved for its cells. The cube itself is the cell of depth 0.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The depth, which goes no deeper than the grid of the keys that order the points.</returns>
    public static int DepthOf(in OctreeNode node)
    {
        var depth = 0;
        while (node.Count > MostPoints << (3 * depth) && node.Level + depth < OctreePosition.GridBits)
        {
            depth++;
        }

        return depth;
    }

    /// <summary>Returns the number of cells above a depth: the place of its first cell among those of the node.</summary>
    /// <param name="depth">The depth.</param>
    /// <returns>The number.</returns>
    public static int CountAbove(int depth) => ((1 << (3 * depth)) - 1) / 7;

    /// <summary>Makes the cells of a node.</summary>
    /// <param name="positions">The positions of the node's own points, in the order of the keys.</param>
    /// <param name="rows">Their rows.</param>
    /// <param name="depth">The last depth.</param>
    /// <param name="cells">Where the cells go: those of depth 0, then those of depth 1, and so on, each in the order of the keys.</param>
    public static void Fill(ReadOnlySpan<OctreePosition> positions, ReadOnlySpan<uint> rows, int depth, Span<OctreeCell> cells)
    {
        rows = rows[..positions.Length];
        var last = cells[CountAbove(depth)..CountAbove(depth + 1)];
        var (next, start, least) = (0, 0, uint.MaxValue);
        for (var i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            var shift = OctreePosition.UnitBits - depth;
            var cell = (int)SpatialCode.Interleave((uint)p.X >> shift, (uint)p.Y >> shift, (uint)p.Z >> shift);
            if (cell > next)
            {
                last[next] = new OctreeCell(start, least);
                last[(next + 1)..cell].Fill(new OctreeCell(i, uint.MaxValue));
                (next, start, least) = (cell, i, uint.MaxValue);
            }

            least = Math.Min(least, rows[i]);
        }

        last[next] = new OctreeCell(start, least);
        last[(next + 1)..].Fill(new OctreeCell(positions.Length, uint.MaxValue));
        for (var above = depth - 1; above >= 0; above--)
        {
            var halves = cells[CountAbove(above + 1)..CountAbove(above + 2)];
            var level = cells[CountAbove(above)..CountAbove(above + 1)];
            for (var cell = 0; cell < level.Length; cell++)
            {
                var eight = halves.Slice(8 * cell, 8);
                least = uint.MaxValue;
                foreach (var half in eight)
                {
                    least = Math.Min(least, half.LeastRow);
                }

                level[cell] = new OctreeCell(eight[0].Start, least);
            }
        }
    }
}
