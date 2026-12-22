using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HyperPlot;

/// <summary>
/// The keys of an <see cref="ElementIndex"/> (design §3.4 "要素の索引"): the group of an element's size in the upper 8 bits,
/// and the Morton code of its center on a grid of 2^28 × 2^28 cells below them. The keys of a group are the leaves of a
/// quadtree: the upper 2L bits below the group are the cell of level L.
/// </summary>
/// <remarks>
/// All sizes and places are shares of the axes' ranges. The level of a size is the deepest level whose cells are at least as
/// large, at most <see cref="DeepestSize"/>; a group takes two levels of each axis together, so an element reaches at most
/// half a cell of its group's level beyond the cell of its center.
/// </remarks>
internal static class ElementKey
{
    /// <summary>The bits of a center on one axis, and the deepest level of a group's quadtree.</summary>
    public const int Bits = 28;

    /// <summary>The deepest level of a size: smaller elements, and those of no size, are of this level.</summary>
    public const int DeepestSize = 26;

    /// <summary>The number of groups of one axis: the levels 0 to <see cref="DeepestSize"/>, two together.</summary>
    public const int GroupsPerAxis = (DeepestSize / 2) + 1;

    /// <summary>The number of groups.</summary>
    public const int GroupCount = GroupsPerAxis * GroupsPerAxis;

    /// <summary>Where the group begins in a key.</summary>
    public const int GroupShift = 2 * Bits;

    private const double Cells = 1 << Bits;
    private const double LeastSize = 1.0 / (1 << DeepestSize);

    /// <summary>Returns the key of an element.</summary>
    /// <param name="x0">One edge on x, as a share of the range.</param>
    /// <param name="y0">One edge on y.</param>
    /// <param name="x1">The other edge on x.</param>
    /// <param name="y1">The other edge on y.</param>
    /// <returns>The key: of a group below <see cref="GroupCount"/> whatever the values.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Of(double x0, double y0, double x1, double y1)
    {
        var group = (GroupOf(x1 - x0) * GroupsPerAxis) + GroupOf(y1 - y0);
        return ((ulong)(uint)group << GroupShift) | SpatialCode.Interleave(CenterOf(x0, x1), CenterOf(y0, y1));
    }

    /// <summary>Makes the keys of a run of elements, four at a time where the processor can: each is what <see cref="Of"/> returns.</summary>
    /// <param name="x0">The first edges on x. The five spans are of one length.</param>
    /// <param name="y0">The first edges on y.</param>
    /// <param name="x1">The second edges on x.</param>
    /// <param name="y1">The second edges on y.</param>
    /// <param name="keys">Where the keys go.</param>
    public static void Fill(ReadOnlySpan<double> x0, ReadOnlySpan<double> y0, ReadOnlySpan<double> x1, ReadOnlySpan<double> y1, Span<ulong> keys)
    {
        var i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            var left = MemoryMarshal.Cast<double, Vector128<double>>(x0);
            var low = MemoryMarshal.Cast<double, Vector128<double>>(y0);
            var right = MemoryMarshal.Cast<double, Vector128<double>>(x1);
            var high = MemoryMarshal.Cast<double, Vector128<double>>(y1);
            var made = MemoryMarshal.Cast<ulong, Vector128<ulong>>(keys);
            for (var n = 0; n < made.Length; n++)
            {
                // The group of x times GroupsPerAxis, 14, as two shifts: there is no 64-bit product in AVX2.
                var x = GroupOf(right[n] - left[n]);
                var group = (x << 4) - (x << 1) + GroupOf(high[n] - low[n]);
                made[n] = (group << GroupShift) | Spread(CenterOf(left[n], right[n])) | (Spread(CenterOf(low[n], high[n])) << 1);
            }

            i = made.Length * Vector128<ulong>.Count;
        }

        for (; i < keys.Length; i++)
        {
            keys[i] = Of(x0[i], y0[i], x1[i], y1[i]);
        }
    }

    /// <summary>Returns the greatest reach on x of a group's elements beyond the cells of their centers: half a cell of the group's level.</summary>
    /// <param name="key">A key of the group.</param>
    /// <returns>The reach, as a share of the range of x.</returns>
    public static double ReachX(ulong key) => Reach((int)(key >> GroupShift) / GroupsPerAxis);

    /// <summary>Returns the greatest reach on y of a group's elements beyond the cells of their centers.</summary>
    /// <param name="key">A key of the group.</param>
    /// <returns>The reach, as a share of the range of y.</returns>
    public static double ReachY(ulong key) => Reach((int)(key >> GroupShift) % GroupsPerAxis);

    /// <summary>Returns the level of the smallest cell that holds two keys of one group.</summary>
    /// <param name="a">One key.</param>
    /// <param name="b">The other key.</param>
    /// <returns>The level, <see cref="Bits"/> for equal keys.</returns>
    public static int CommonLevel(ulong a, ulong b) => a == b ? Bits : Bits - 1 - (BitOperations.Log2(a ^ b) >> 1);

    /// <summary>Returns the least key of the cell of a level that holds a key.</summary>
    /// <param name="key">The key.</param>
    /// <param name="level">The level, from 0 to <see cref="Bits"/>.</param>
    /// <returns>The key with the bits below the level 0.</returns>
    public static ulong CellOf(ulong key, int level) => key >> (2 * (Bits - level)) << (2 * (Bits - level));

    /// <summary>Returns the lower corner of a cell and its side, as shares of the ranges.</summary>
    /// <param name="cell">The least key of the cell.</param>
    /// <param name="level">The level.</param>
    /// <returns>The corner and the side.</returns>
    public static (double X, double Y, double Side) PlaceOf(ulong cell, int level)
    {
        var center = cell & ((1UL << GroupShift) - 1);
        return (SpatialCode.Axis2(center, 0) / Cells, SpatialCode.Axis2(center, 1) / Cells, 1.0 / (1 << level));
    }

    // The deepest level L with 2^−L ≥ size is −⌈log2(size)⌉, and it lies in the bits of the size minus one: the subtraction
    // takes one from the exponent of a power of two and leaves every other's.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GroupOf(double size)
    {
        size = Math.Abs(size);
        size = size > LeastSize ? size : LeastSize;
        var level = 1022 - (int)((BitConverter.DoubleToInt64Bits(size) - 1) >> 52);
        return (level > 0 ? level : 0) >> 1;
    }

    // A center is held to the grid: rounding may put a share a little past 1. A NaN, of a column that changed under the
    // build, is cell 0.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CenterOf(double a, double b)
    {
        var cell = ((a * 0.5) + (b * 0.5)) * Cells;
        return cell >= Cells ? (1u << Bits) - 1
            : cell > 0 ? (uint)(long)cell
            : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> GroupOf(Vector128<double> size)
    {
        var least = Vector128.Create(LeastSize);
        size = Vector128.Abs(size);
        size = Vector128.ConditionalSelect(Vector128.GreaterThan(size, least), size, least);
        var level = Vector128.Create(1022L) - ((size.AsInt64() - Vector128<long>.One) >>> 52);
        return (Vector128.ConditionalSelect(Vector128.GreaterThan(level, Vector128<long>.Zero), level, Vector128<long>.Zero) >>> 1).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> CenterOf(Vector128<double> a, Vector128<double> b)
    {
        var half = Vector128.Create(0.5);
        var cell = ((a * half) + (b * half)) * Vector128.Create(Cells);
        cell = Vector128.ConditionalSelect(Vector128.GreaterThan(cell, Vector128<double>.Zero), Vector128.Floor(cell), Vector128<double>.Zero);
        cell = Vector128.ConditionalSelect(Vector128.LessThan(cell, Vector128.Create(Cells)), cell, Vector128.Create(Cells - 1));

        // A whole number below 2^52 lies in the lower bits of its sum with 2^52.
        const double Shift = 1L << 52;
        return (cell + Vector128.Create(Shift)).AsUInt64() ^ Vector128.Create(Shift).AsUInt64();
    }

    // The bits of a center at the even places, as SpatialCode does for a uint.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Spread(Vector128<ulong> v)
    {
        v = (v | (v << 16)) & Vector128.Create(0x0000_FFFF_0000_FFFFUL);
        v = (v | (v << 8)) & Vector128.Create(0x00FF_00FF_00FF_00FFUL);
        v = (v | (v << 4)) & Vector128.Create(0x0F0F_0F0F_0F0F_0F0FUL);
        v = (v | (v << 2)) & Vector128.Create(0x3333_3333_3333_3333UL);
        return (v | (v << 1)) & Vector128.Create(0x5555_5555_5555_5555UL);
    }

    private static double Reach(int group) => 0.5 / (1 << (2 * group));
}
