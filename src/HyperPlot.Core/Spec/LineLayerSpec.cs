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

    /// <summary>
    /// Gets the categorical column whose categories split the layer into series, or null (design §4.1, row R3g): each series
    /// is a line of its own in the layer's one look, and the legend does not list them. With
    /// <see cref="LayerSpec.ColorBy"/>, each pair of a color category and a group is a series. Any number of categories; a
    /// row of a missing one is not drawn. Not taken beside a stat.
    /// </summary>
    /// <remarks>
    /// The rows of the groups are drawn as they are when each group's lie together. If any group's rows lie apart, the plot
    /// keeps a copy of the layer's X and Y in the groups' order, with 4 bytes a row beside it. Drawing takes time and memory a
    /// series: thousands of them are drawn, but not at the speed of one.
    /// </remarks>
    public ColumnRef? Group { get; init; }
}
