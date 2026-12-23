using System.Numerics;

namespace HyperPlot;

/// <summary>
/// What the choice of tiles knows of a tile (design §13.5, row K4): the bounds of its z, and how far the tile's triangles
/// are from the grid's, in z's scale space. A deviation is the greatest |z| difference at one x and y between the level's
/// triangles and the original grid's, over the whole tile, not only at the vertices left out. 64 bytes.
/// </summary>
internal struct SurfaceNode
{
    /// <summary>Gets the tile with no cell measured yet.</summary>
    public static SurfaceNode Empty => new() { ZLower = double.PositiveInfinity, ZUpper = double.NegativeInfinity };

    /// <summary>Gets or sets the least finite z of the original vertices of the tile; +∞ when there is none.</summary>
    public double ZLower { get; set; }

    /// <summary>Gets or sets the greatest finite z of the original vertices of the tile; −∞ when there is none.</summary>
    public double ZUpper { get; set; }

    /// <summary>Gets or sets the deviations of the triangles that stitch an edge to a coarser tile, one for each edge.</summary>
    public Vector4 EdgeDeviations { get; set; }

    /// <summary>Gets or sets the deviation of the tile's own cells.</summary>
    public float Deviation { get; set; }

    /// <summary>
    /// Gets or sets the largest cell of the level, in x, y, and z, that is drawn over a hole of the original grid or missing
    /// over a drawn cell of it; 0 when the level draws just what the grid draws.
    /// </summary>
    public Vector3 Hole { get; set; }

    /// <summary>Gets or sets what <see cref="Hole"/> is, for the triangles that stitch an edge.</summary>
    public Vector3 EdgeHole { get; set; }

    /// <summary>Gets or sets a value indicating whether an original cell under the tile is drawn: its four corners are finite.</summary>
    public bool DrawsCells { get; set; }

    /// <summary>Gets or sets a value indicating whether an original cell under the tile is left out: a corner of it is not finite.</summary>
    public bool LeavesOutCells { get; set; }

    /// <summary>
    /// Returns a difference as a <see cref="float"/> that is not below it. NaN, where differences of finite heights overflow,
    /// becomes +∞: every comparison with it would be false, and the error would pass for none.
    /// </summary>
    /// <param name="value">The difference, 0 or more.</param>
    public static float Up(double value)
    {
        var rounded = (float)value;
        return rounded >= value ? rounded
            : double.IsNaN(value) ? float.PositiveInfinity
            : MathF.BitIncrement(rounded);
    }

    /// <summary>Returns a size in x, y, and z that is not below the one given.</summary>
    public static Vector3 Up(double x, double y, double z) => new(Up(x), Up(y), Up(z));

    /// <summary>Takes in another part of the same tile.</summary>
    /// <param name="part">The part.</param>
    public void Add(in SurfaceNode part)
    {
        (ZLower, ZUpper) = (Math.Min(ZLower, part.ZLower), Math.Max(ZUpper, part.ZUpper));
        Deviation = Math.Max(Deviation, part.Deviation);
        EdgeDeviations = Vector4.Max(EdgeDeviations, part.EdgeDeviations);
        Hole = Vector3.Max(Hole, part.Hole);
        EdgeHole = Vector3.Max(EdgeHole, part.EdgeHole);
        (DrawsCells, LeavesOutCells) = (DrawsCells || part.DrawsCells, LeavesOutCells || part.LeavesOutCells);
    }
}
