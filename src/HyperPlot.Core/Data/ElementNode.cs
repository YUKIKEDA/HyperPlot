using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// One 48-byte row of the table of an <see cref="ElementIndex"/> (design §3.4 "要素の索引"): a cell of a group, the box of its
/// elements, their range of the copy, and where its children are. The children that hold an element are next to each other
/// in the order of their keys; an empty one has no row.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ElementNode
{
    /// <summary>The least x of the elements as a share of the range of x, rounded down.</summary>
    public float X0;

    /// <summary>The least y of the elements as a share of the range of y, rounded down.</summary>
    public float Y0;

    /// <summary>The greatest x of the elements as a share of the range of x, rounded up.</summary>
    public float X1;

    /// <summary>The greatest y of the elements as a share of the range of y, rounded up.</summary>
    public float Y1;

    /// <summary>The position of the cell's first element in the copy.</summary>
    public long First;

    /// <summary>The number of the cell's elements.</summary>
    public long Count;

    /// <summary>The least key of the cell: its group and the upper bits of its elements' centers, with the bits below its level 0.</summary>
    public ulong Key;

    /// <summary>The row of the first child, and −1 in a leaf.</summary>
    public int FirstChild;

    /// <summary>The number of children: 2 to 4, and 0 in a leaf.</summary>
    public byte ChildCount;

    /// <summary>The cell's level in the quadtree of its group: the smallest cell that holds the centers of all its elements.</summary>
    public byte Level;

    /// <summary>The 2 bytes that fill the row, always 0, so that the same input gives the same bytes of the table.</summary>
    public ushort Reserved;

    /// <summary>Gets the row of no element, whose box holds nothing.</summary>
    public static ElementNode Empty =>
        new()
        {
            X0 = float.PositiveInfinity,
            Y0 = float.PositiveInfinity,
            X1 = float.NegativeInfinity,
            Y1 = float.NegativeInfinity,
            FirstChild = -1,
        };

    /// <summary>Widens the box by another row's.</summary>
    /// <param name="other">The other row.</param>
    public void Cover(in ElementNode other)
    {
        X0 = Math.Min(X0, other.X0);
        Y0 = Math.Min(Y0, other.Y0);
        X1 = Math.Max(X1, other.X1);
        Y1 = Math.Max(Y1, other.Y1);
    }

    /// <summary>Makes the row a leaf, or the parent of children that are set later.</summary>
    /// <param name="first">The position of the first element.</param>
    /// <param name="count">The number of elements.</param>
    /// <param name="low">A key of the cell.</param>
    /// <param name="high">A key of the cell that differs from <paramref name="low"/> in the highest bit that any two keys differ in.</param>
    public void Set(long first, long count, ulong low, ulong high)
    {
        First = first;
        Count = count;
        FirstChild = -1;
        ChildCount = 0;
        Level = (byte)ElementKey.CommonLevel(low, high);
        Key = ElementKey.CellOf(low, Level);
    }
}
