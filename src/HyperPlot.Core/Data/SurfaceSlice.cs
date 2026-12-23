namespace HyperPlot;

/// <summary>
/// How the tiles of a surface lie in a slice of the resident cache's 260 × 260 array (design §5.2, §13.5): 4 × 4 tiles of
/// 65 × 65 heights, side by side with nothing between them.
/// </summary>
internal static class SurfaceSlice
{
    /// <summary>The side of a slice, in heights.</summary>
    public const int Side = TilesPerSide * SurfaceLayout.TileSide;

    /// <summary>The tiles along a side of a slice.</summary>
    public const int TilesPerSide = 4;

    /// <summary>The tiles of a slice.</summary>
    public const int Places = TilesPerSide * TilesPerSide;

    /// <summary>Returns the column and the row of the first height of a place, row by row from place 0.</summary>
    /// <param name="place">The place, 0 to 15.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="place"/> is not from 0 to 15.</exception>
    public static (int Column, int Row) CornerOf(int place)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)place, (uint)Places, nameof(place));
        return ((place % TilesPerSide) * SurfaceLayout.TileSide, (place / TilesPerSide) * SurfaceLayout.TileSide);
    }

    /// <summary>Returns the element of a slice that the first height of a place is.</summary>
    /// <param name="place">The place, 0 to 15.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="place"/> is not from 0 to 15.</exception>
    public static int OffsetOf(int place)
    {
        var (column, row) = CornerOf(place);
        return (row * Side) + column;
    }
}
