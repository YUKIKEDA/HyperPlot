using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// The place of one point of an octree's copy (design §13.3 "写しの位置"): on each axis, the units from the low corner of the
/// point's node, whose side is 2^31 units.
/// </summary>
/// <remarks>
/// The build works with places on the whole range, integers of <see cref="PlaceBits"/> bits whose upper
/// <see cref="GridBits"/> bits are the grid cell of the Morton key. Until its bucket is split, the copy holds 32 bits of a
/// place below the bucket's cell; the split turns them into the units of a node.
/// </remarks>
/// <param name="X">The units on x.</param>
/// <param name="Y">The units on y.</param>
/// <param name="Z">The units on z.</param>
[StructLayout(LayoutKind.Sequential, Size = Size)]
internal readonly record struct OctreePosition(int X, int Y, int Z)
{
    /// <summary>The bytes of a position.</summary>
    public const int Size = 3 * sizeof(int);

    /// <summary>The bits of the grid on an axis: the deepest level of the octree.</summary>
    public const int GridBits = 21;

    /// <summary>The bits of a place on the whole range.</summary>
    public const int PlaceBits = GridBits + 32;

    /// <summary>The units of a node's side, as a power of two.</summary>
    public const int UnitBits = 31;

    /// <summary>Returns the 32 bits of a place below a cell that holds it.</summary>
    /// <param name="place">The place.</param>
    /// <param name="level">The level of the cell.</param>
    /// <returns>The bits.</returns>
    public static uint BelowCell(ulong place, int level) => (uint)(place >> (GridBits - level));

    /// <summary>Returns the place of a cell and the 32 bits below it: the point's place, cut to those bits.</summary>
    /// <param name="cell">The cell's number on the axis at its level.</param>
    /// <param name="level">The level of the cell.</param>
    /// <param name="below">The bits below it.</param>
    /// <returns>The place.</returns>
    public static ulong PlaceOf(uint cell, int level, uint below) => ((ulong)cell << (PlaceBits - level)) | ((ulong)below << (GridBits - level));

    /// <summary>Returns the units of a place from the low corner of the node of a level that holds it.</summary>
    /// <param name="place">The place.</param>
    /// <param name="level">The level of the node.</param>
    /// <returns>The units, from 0 to 2^31 − 1.</returns>
    public static int InNode(ulong place, int level) => (int)((place >> (PlaceBits - UnitBits - level)) & int.MaxValue);
}
