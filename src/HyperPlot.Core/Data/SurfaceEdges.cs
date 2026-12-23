namespace HyperPlot;

/// <summary>
/// The edges of a surface's tile that meet a tile one level coarser (design §13.5): the shape that picks the list of
/// indices. The bit of an edge is its place in <see cref="SurfaceNode.EdgeDeviations"/>.
/// </summary>
[Flags]
internal enum SurfaceEdges : byte
{
    /// <summary>No edge.</summary>
    None = 0,

    /// <summary>The edge at the tile's first row.</summary>
    FirstRow = 1,

    /// <summary>The edge at the tile's last column.</summary>
    LastColumn = 2,

    /// <summary>The edge at the tile's last row.</summary>
    LastRow = 4,

    /// <summary>The edge at the tile's first column.</summary>
    FirstColumn = 8,

    /// <summary>All four edges.</summary>
    All = FirstRow | LastColumn | LastRow | FirstColumn,
}
