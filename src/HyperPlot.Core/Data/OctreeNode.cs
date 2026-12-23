using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// One 32-byte row of the table of an <see cref="OctreeIndex"/> (design §13.3 "節点の表"). The rows are in pre-order: the first
/// child of a node is the next row, and the child after a child is the row at its <see cref="SubtreeEnd"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct OctreeNode
{
    /// <summary>The cube: the upper 3 × <see cref="Level"/> bits of the Morton keys in it.</summary>
    public ulong Code;

    /// <summary>The position in the copy of the first of the node's own points.</summary>
    public long First;

    /// <summary>The number of the node's own points: at least 1.</summary>
    public int Count;

    /// <summary>The row after the node's last descendant.</summary>
    public int SubtreeEnd;

    /// <summary>The least row of the points of the node and its descendants, from the first row of the octree.</summary>
    public uint LeastRow;

    /// <summary>The level: 0 for the cube of the whole range.</summary>
    public byte Level;

    /// <summary>
    /// How far the points' units are cut, as a power of two: a point lies less than 2^Coarseness units above the position in
    /// the copy, on each axis. 0 except in a node more than a level below its bucket (design §13.3 "写しの位置").
    /// </summary>
    public byte Coarseness;

    /// <summary>The 2 bytes that fill the row, always 0, so that the same input gives the same bytes of the table.</summary>
    public ushort Reserved;
}
