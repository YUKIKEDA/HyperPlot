namespace HyperPlot;

/// <summary>
/// Spike #517 (row R3d2), throwaway: an encoding column that the write stage of a spatial tile index puts in the copy's
/// order beside x and y, form (a). Null for the product's write stage.
/// </summary>
internal static class EncodingSpike
{
    /// <summary>Gets or sets the column the next build writes beside the copy: as long as x.</summary>
    public static Column<float>? Values { get; set; }

    /// <summary>Gets or sets the reordered values: one region of 4 bytes a point, made by the build's allocation job.</summary>
    public static SpatialCopy? Made { get; set; }
}
