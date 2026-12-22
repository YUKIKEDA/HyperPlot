using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>A line through the points of two columns, drawn through M4 (design §4.1, §5.5.1).</summary>
public sealed record LineLayerSpec : LayerSpec
{
    /// <summary>Gets the X column: a <see cref="UniformColumn"/>, or a non-decreasing <see cref="Column{T}"/> with no NaN.</summary>
    public required ColumnRef X { get; init; }

    /// <summary>
    /// Gets the Y column: a <see cref="Column{T}"/>. NaN breaks the line. Not required since row G5c: a layer with a density
    /// stat has none; a layer without a stat has one, or the compile throws.
    /// </summary>
    public ColumnRef Y { get; init; }

    /// <summary>
    /// Gets the Z column (design §13.2, row K1). A <see cref="Cartesian3DCoordSpec"/> needs one; every other coordinate system
    /// takes null. With it, X, Y, and Z are columns of any numbers or categories in any order, of at most 131,072 rows: the
    /// line joins its rows in their order, and breaks at a row with a value that is not finite or a missing category.
    /// </summary>
    public ColumnRef? Z { get; init; }

    /// <summary>
    /// Gets the stroke: by default the layer's series color from the theme's palette (design §4.1), 1 wide, solid. The width
    /// and the dash lengths are in DIPs, times the renderer's scale (design §4.6).
    /// </summary>
    public StrokeSpec Style { get; init; } = new(null);
}
