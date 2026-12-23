using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>Where a step layer turns between two points (design §5.5.3).</summary>
public enum StepMode
{
    /// <summary>Across to the next point's x first, then up or down to its y.</summary>
    After,

    /// <summary>Up or down to the next point's y first, then across to its x.</summary>
    Before,

    /// <summary>Across to the middle of the two points' x, up or down, then across.</summary>
    Middle,
}

/// <summary>A step line through the points of two columns, drawn through M4 (design §4.1, §5.5.3).</summary>
public sealed record StepLayerSpec : LayerSpec
{
    /// <summary>Gets the X column: a <see cref="UniformColumn"/>, or a non-decreasing <see cref="Column{T}"/> with no NaN.</summary>
    public required ColumnRef X { get; init; }

    /// <summary>Gets the Y column: a <see cref="Column{T}"/>. NaN breaks the line. A layer binned by its stat has none (row G5b).</summary>
    public ColumnRef Y { get; init; }

    /// <summary>Gets the stroke, in DIPs: by default the layer's series color (design §4.1), 1 wide, solid.</summary>
    public StrokeSpec Style { get; init; } = new(null);

    /// <summary>Gets where the line turns between two points: <see cref="StepMode.After"/> by default.</summary>
    public StepMode Mode { get; init; }

    /// <summary>
    /// Gets the categorical column whose categories split the layer into series, or null (design §4.1, row R3g): each series
    /// is a step line of its own in the layer's one look, and the legend does not list them. With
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

/// <summary>The region between a line through two columns and a baseline, filled (design §4.1, §5.5.3).</summary>
public sealed record AreaLayerSpec : LayerSpec
{
    /// <summary>Gets the X column: a <see cref="UniformColumn"/>, or a non-decreasing <see cref="Column{T}"/> with no NaN.</summary>
    public required ColumnRef X { get; init; }

    /// <summary>Gets the Y column: a <see cref="Column{T}"/>. A layer binned by its stat has none (row G5b).</summary>
    public ColumnRef Y { get; init; }

    /// <summary>Gets the fill, or null for the layer's series color at alpha 128 (design §4.1): it lies over other layers.</summary>
    public Color? Fill { get; init; }

    /// <summary>Gets the y the fill reaches, in data units: finite, 0 by default. Mapped outside the panel, it is the panel's edge.</summary>
    public double Baseline { get; init; }

    /// <summary>Gets the line along y, in DIPs, or null for none. Without a color, it takes the layer's series color, opaque.</summary>
    public StrokeSpec? Outline { get; init; }
}

/// <summary>The region between two columns, filled (design §4.1, §5.5.3).</summary>
public sealed record BandLayerSpec : LayerSpec
{
    /// <summary>Gets the X column: a <see cref="UniformColumn"/>, or a non-decreasing <see cref="Column{T}"/> with no NaN.</summary>
    public required ColumnRef X { get; init; }

    /// <summary>Gets the lower column: a <see cref="Column{T}"/>.</summary>
    public required ColumnRef YMin { get; init; }

    /// <summary>Gets the upper column: a <see cref="Column{T}"/>.</summary>
    public required ColumnRef YMax { get; init; }

    /// <summary>Gets the fill, or null for the layer's series color at alpha 128 (design §4.1): it lies over other layers.</summary>
    public Color? Fill { get; init; }

    /// <summary>Gets the lines along both columns, in DIPs, or null for none. Without a color, they take the series color, opaque.</summary>
    public StrokeSpec? Outline { get; init; }
}

/// <summary>Bars from a baseline to the values of a column (design §4.1, §5.5.3).</summary>
public sealed record BarLayerSpec : LayerSpec
{
    /// <summary>Gets the X column: a <see cref="UniformColumn"/>, or a non-decreasing <see cref="Column{T}"/> with no NaN.</summary>
    public required ColumnRef X { get; init; }

    /// <summary>
    /// Gets the Y column: a <see cref="Column{T}"/>. A layer binned or counted by its stat has none; a summary's are the values
    /// it summarizes (row G5b).
    /// </summary>
    public ColumnRef Y { get; init; }

    /// <summary>Gets the fill, or null for the layer's series color, opaque (design §4.1).</summary>
    public Color? Fill { get; init; }

    /// <summary>Gets the y the bars start at, in data units: finite, 0 by default.</summary>
    public double Baseline { get; init; }

    /// <summary>
    /// Gets the bars' width in data units, finite and above 0, or null for 0.9 times the step of a uniform X or the mean
    /// spacing of a stored one (design §5.5.3).
    /// </summary>
    public double? Width { get; init; }

    /// <summary>
    /// Gets how the layer draws more than 131,072 elements (design §5.5.3, row R3e3): <see cref="ElementDraw.Auto"/> by default.
    /// Only a layer colored by a number reads it: bars in one color are drawn a pixel column at a time. A value that is not named throws <see cref="ArgumentOutOfRangeException"/> when the plot is compiled.
    /// </summary>
    public ElementDraw Draw { get; init; } = ElementDraw.Auto;
}

/// <summary>Rectangles whose corners are the values of four columns (design §4.1, §5.5.3).</summary>
public sealed record RectLayerSpec : LayerSpec
{
    /// <summary>
    /// Gets the column of the left edges. Not required since row G5c: a layer with 2D bins holds its x here; a layer without
    /// a stat has all four, or the compile throws.
    /// </summary>
    public ColumnRef XMin { get; init; }

    /// <summary>Gets the column of the right edges: the default or <see cref="XMin"/> with 2D bins.</summary>
    public ColumnRef XMax { get; init; }

    /// <summary>Gets the column of the lower edges. A layer with 2D bins holds its y here.</summary>
    public ColumnRef YMin { get; init; }

    /// <summary>Gets the column of the upper edges: the default or <see cref="YMin"/> with 2D bins.</summary>
    public ColumnRef YMax { get; init; }

    /// <summary>Gets the fill, or null for the layer's series color, opaque (design §4.1).</summary>
    public Color? Fill { get; init; }

    /// <summary>
    /// Gets how the layer draws more than 131,072 elements (design §5.5.3, row R3e3): <see cref="ElementDraw.Auto"/> by default.
    /// A layer of at most as many, and one of a polar plot, draws each element whatever it holds. A value that is not named throws <see cref="ArgumentOutOfRangeException"/> when the plot is compiled.
    /// </summary>
    public ElementDraw Draw { get; init; } = ElementDraw.Auto;
}

/// <summary>Vertical lines at the values of an x column, or horizontal ones at a y column (design §4.1, §5.5.3).</summary>
public sealed record RuleLayerSpec : LayerSpec
{
    /// <summary>Gets the column of the vertical lines' x, non-decreasing; exactly one of X and Y is not default.</summary>
    public ColumnRef X { get; init; }

    /// <summary>Gets the column of the horizontal lines' y, non-decreasing; exactly one of X and Y is not default.</summary>
    public ColumnRef Y { get; init; }

    /// <summary>Gets the stroke, in DIPs: by default the layer's series color (design §4.1), 1 wide, solid.</summary>
    public StrokeSpec Style { get; init; } = new(null);

    /// <summary>
    /// Gets how the layer draws more than 131,072 elements (design §5.5.3, row R3e3): <see cref="ElementDraw.Auto"/> by default.
    /// Only a layer colored by a number reads it: rules in one color are drawn a pixel column at a time. A value that is not named throws <see cref="ArgumentOutOfRangeException"/> when the plot is compiled.
    /// </summary>
    public ElementDraw Draw { get; init; } = ElementDraw.Auto;
}

/// <summary>Segments from (X, Y) to (XEnd, YEnd) (design §4.1, §5.5.3).</summary>
public sealed record SegmentLayerSpec : LayerSpec
{
    /// <summary>Gets the column of the starts' x.</summary>
    public required ColumnRef X { get; init; }

    /// <summary>Gets the column of the starts' y.</summary>
    public required ColumnRef Y { get; init; }

    /// <summary>Gets the column of the ends' x.</summary>
    public required ColumnRef XEnd { get; init; }

    /// <summary>Gets the column of the ends' y.</summary>
    public required ColumnRef YEnd { get; init; }

    /// <summary>Gets the stroke, in DIPs: by default the layer's series color (design §4.1), 1 wide, solid.</summary>
    public StrokeSpec Style { get; init; } = new(null);

    /// <summary>
    /// Gets how the layer draws more than 131,072 elements (design §5.5.3, row R3e3): <see cref="ElementDraw.Auto"/> by default.
    /// A layer of at most as many, and one of a polar plot, draws each element whatever it holds. A value that is not named throws <see cref="ArgumentOutOfRangeException"/> when the plot is compiled.
    /// </summary>
    public ElementDraw Draw { get; init; } = ElementDraw.Auto;
}

/// <summary>Vertical bars from YMin to YMax at each x, with caps (design §4.1, §5.5.3).</summary>
public sealed record ErrorBarLayerSpec : LayerSpec
{
    /// <summary>Gets the X column: a <see cref="UniformColumn"/>, or a non-decreasing <see cref="Column{T}"/> with no NaN.</summary>
    public required ColumnRef X { get; init; }

    /// <summary>Gets the lower column: a <see cref="Column{T}"/>.</summary>
    public required ColumnRef YMin { get; init; }

    /// <summary>Gets the upper column: a <see cref="Column{T}"/>.</summary>
    public required ColumnRef YMax { get; init; }

    /// <summary>Gets the stroke, in DIPs: by default the layer's series color (design §4.1), 1 wide, solid.</summary>
    public StrokeSpec Style { get; init; } = new(null);

    /// <summary>Gets the width of the caps in DIPs: finite and at least 0, 6 by default; 0 draws none.</summary>
    public float CapWidth { get; init; } = 6;

    /// <summary>
    /// Gets how the layer draws more than 131,072 elements (design §5.5.3, row R3e3): <see cref="ElementDraw.Auto"/> by default.
    /// Only a layer colored by a number reads it: error bars in one color are drawn a pixel column at a time. A value that is not named throws <see cref="ArgumentOutOfRangeException"/> when the plot is compiled.
    /// </summary>
    public ElementDraw Draw { get; init; } = ElementDraw.Auto;
}

/// <summary>A layer that a user's <see cref="IGeom"/> learns and records (design §4.1, §5.5.3).</summary>
public sealed record CustomLayerSpec : LayerSpec
{
    /// <summary>Initializes a new instance of the <see cref="CustomLayerSpec"/> class with a new <see cref="SpecNode.Id"/>.</summary>
    /// <param name="geom">The geom.</param>
    /// <exception cref="ArgumentNullException"><paramref name="geom"/> is null.</exception>
    public CustomLayerSpec(IGeom geom)
    {
        ArgumentNullException.ThrowIfNull(geom);
        Geom = geom;
    }

    /// <summary>
    /// Gets the geom. The plan does not see inside it: when its content changes, make a new node, of the same geom or a new
    /// one, and the plot learns and records it again.
    /// </summary>
    public IGeom Geom { get; }
}

/// <summary>
/// A label a row at the point of two columns (design §4.1, §5.5.3, row G8): a category's name or a number written by a
/// format. The text layers of a plot draw at most 4,096 rows together.
/// </summary>
public sealed record TextLayerSpec : LayerSpec
{
    /// <summary>Gets the column of the points' x: numbers, or categories put at the middle of their band. Unordered.</summary>
    public required ColumnRef X { get; init; }

    /// <summary>Gets the column of the points' y: numbers.</summary>
    public required ColumnRef Y { get; init; }

    /// <summary>
    /// Gets the column of the labels: categories, whose names are drawn, or numbers, written by <see cref="Format"/>. Integer
    /// columns are written as doubles: a long past 2^53 is rounded, and a long time is written as a number.
    /// </summary>
    public required ColumnRef Text { get; init; }

    /// <summary>
    /// Gets the format of numeric labels, or null for "G6" in the invariant culture; categories take none. A format is the
    /// same while it is the same delegate: pass a static lambda or a method group, since a new delegate each frame writes
    /// every label again each frame.
    /// </summary>
    public TickFormatter? Format { get; init; }

    /// <summary>Gets the labels' color, or null for the layer's series color (design §4.1).</summary>
    public Color? Color { get; init; }

    /// <summary>Gets the labels' size in DIPs: finite, above 0, and at most 512; 12 by default.</summary>
    public float Size { get; init; } = 12;

    /// <summary>Gets the point of the label's box put at its point, across: its center by default.</summary>
    public TextAlign Horizontal { get; init; } = TextAlign.Center;

    /// <summary>Gets the point of the label's box put at its point, down: its middle by default.</summary>
    public TextBaseline Vertical { get; init; } = TextBaseline.Middle;

    /// <summary>Gets how far the label moves right of its point, in DIPs: finite.</summary>
    public float OffsetX { get; init; }

    /// <summary>Gets how far the label moves up from its point, in DIPs: finite.</summary>
    public float OffsetY { get; init; }

    /// <summary>Gets the label's rotation.</summary>
    public TextRotation Rotation { get; init; }
}

/// <summary>
/// Points at the values of two columns, each drawn as a marker (design §4.1, §5.5.2, row R3a): a scatter plot's layer.
/// </summary>
public sealed record PointLayerSpec : LayerSpec
{
    /// <summary>Gets the column of the points' x.</summary>
    public required ColumnRef X { get; init; }

    /// <summary>Gets the column of the points' y.</summary>
    public required ColumnRef Y { get; init; }

    /// <summary>
    /// Gets the column of the points' z (design §13.2, row K1). A <see cref="Cartesian3DCoordSpec"/> needs one, on a layer of
    /// at most 131,072 rows; every other coordinate system takes null.
    /// </summary>
    public ColumnRef? Z { get; init; }

    /// <summary>Gets the points' color, or null for the layer's series color (design §4.1).</summary>
    public Color? Color { get; init; }

    /// <summary>Gets the points' size in DIPs, above 0 and at most 512: the diameter of a disc, and the side of the box any other shape fits in.</summary>
    public float Size { get; init; } = 6;

    /// <summary>Gets the points' shape.</summary>
    public MarkerShape Shape { get; init; } = MarkerShape.Circle;

    /// <summary>Gets the opacity, from 0 to 1, which multiplies the alpha of each point's color.</summary>
    public double Opacity { get; init; } = 1;

    /// <summary>
    /// Gets the numeric column that gives each point its size through <see cref="PlotSpec.ScaleSize"/>, or null (design
    /// §5.5.2 "大きさと形のチャネル", row R3f). With it, <see cref="Size"/> does not size the points. A layer on the
    /// index path is drawn in one size, <see cref="Size"/>, in the provisional frames until its sizes are made (row R3d2).
    /// </summary>
    public ColumnRef? SizeBy { get; init; }

    /// <summary>
    /// Gets the categorical column that gives each point its shape through <see cref="PlotSpec.ScaleShape"/>, or null
    /// (design §5.5.2 "大きさと形のチャネル", row R3f). With it, <see cref="Shape"/> does not shape the points.
    /// </summary>
    public ColumnRef? ShapeBy { get; init; }

    /// <summary>
    /// Gets how the layer draws its points on the index path, more than 131,072 rows (design §5.5.2 "行 R3b1 の密度と切り替え",
    /// row R3b1): <see cref="PointDraw.Auto"/> by default. A layer of at most 131,072 rows draws raw points whatever it holds.
    /// So does a layer of a polar plot (design §5.5.2 "索引の道の polar（行 R3e2）"): it has no density, and the budget thins
    /// it whatever it holds; an Auto or a Density one is thinned by its predicted time too.
    /// A value that is not named throws <see cref="ArgumentOutOfRangeException"/> when the plot is compiled.
    /// </summary>
    public PointDraw Draw { get; init; } = PointDraw.Auto;

    /// <summary>
    /// Gets the most points in the view that <see cref="PointDraw.Auto"/> draws as raw points (design §5.5.2 "点の数の上限"):
    /// above it, the layer draws a density whatever the predicted time; at or below it, the predicted time decides. On an axis
    /// that clamps, the points outside the view that the raw points draw at its ends count too (§5.5.2 "クランプする軸").
    /// 10,000,000 by default, and 1 or more. A value below 1 throws <see cref="ArgumentOutOfRangeException"/> when the plot
    /// is compiled.
    /// </summary>
    public long DensityThreshold { get; init; } = 10_000_000;

    /// <summary>
    /// Gets how a density maps the number of points of a bin to its colors: <see cref="DensityNorm.Log"/> by default. A value
    /// that is not named throws <see cref="ArgumentOutOfRangeException"/> when the plot is compiled.
    /// </summary>
    public DensityNorm DensityNorm { get; init; } = DensityNorm.Log;

    /// <summary>
    /// Gets the colors of a density, from the emptiest bin to the fullest, or null for shades from transparent to the
    /// layer's color (its <see cref="Color"/>, or its series color), or, with a numeric <see cref="LayerSpec.ColorBy"/>, to
    /// the color of the mean of each bin's values (row R3d2). The density of a layer split by a categorical
    /// <see cref="LayerSpec.ColorBy"/> is drawn in the mean of the categories' colors by their counts; a map there throws
    /// <see cref="ArgumentException"/> when the plot is compiled.
    /// </summary>
    public ColorMap? DensityMap { get; init; }
}
