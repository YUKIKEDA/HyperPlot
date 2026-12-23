using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// Builds a <see cref="PlotSpec"/> (design §4.1). It makes the immutable spec only and reads no data. Make one with
/// <see cref="Plot.Create(DataTable)"/>.
/// </summary>
public sealed class PlotBuilder
{
    private readonly DataTable _data;
    private readonly List<LayerSpec> _layers = [];
    private readonly List<AnnotationSpec> _annotations = [];
    private ScaleSpec? _scaleX;
    private ScaleSpec? _scaleY;
    private ScaleSpec? _scaleZ;
    private string? _title;
    private string? _subtitle;
    private string? _caption;
    private Theme? _theme;
    private CoordSpec? _coord;
    private ColorScaleSpec? _scaleColor;
    private SizeScaleSpec? _scaleSize;
    private ShapeScaleSpec? _scaleShape;
    private ContinuousScaleSpec? _scaleX2;
    private ContinuousScaleSpec? _scaleY2;
    private FacetSpec? _facet;
    private bool _built;

    internal PlotBuilder(DataTable data) => _data = data;

    /// <summary>Adds a line layer, drawn after the layers added before it.</summary>
    /// <typeparam name="TX">The element type of the X column.</typeparam>
    /// <typeparam name="TY">The element type of the Y column.</typeparam>
    /// <param name="x">The X column of the plot's table: evenly spaced, or stored, non-decreasing, and without NaN.</param>
    /// <param name="y">The Y column of the plot's table: a stored <see cref="Column{T}"/>.</param>
    /// <param name="configure">Sets the stroke; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A reference is <see langword="default"/> or names another table, <paramref name="y"/> is not a <see cref="Column{T}"/>,
    /// or the stroke is out of range (design §5.1).
    /// </exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Line<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, Action<LineBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY> => AddLine(x, y, configure);

    /// <summary>
    /// Adds a line layer over categories (design §4.2, §5.5.3, row R3e1): its points joined in the order of the categories'
    /// numbers, the rows of one category in row order, each at the middle of its category's band. Put a band scale on x
    /// (<see cref="Scale.Band"/>).
    /// </summary>
    /// <typeparam name="TY">The element type of the Y column.</typeparam>
    /// <param name="x">The categorical X column.</param>
    /// <param name="y">The Y column: a stored <see cref="Column{T}"/>.</param>
    /// <param name="configure">Sets the stroke; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A reference is <see langword="default"/> or names another table, <paramref name="y"/> is not a <see cref="Column{T}"/>,
    /// or the stroke is out of range (design §5.1).
    /// </exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Line<TY>(CategoryRef x, ColumnRef<TY> y, Action<LineBuilder>? configure = null)
        where TY : unmanaged, INumber<TY> => AddLine(x.ToColumnRef(), y, configure);

    /// <summary>
    /// Adds a line layer in three dimensions (design §13.2, row K1): the rows joined in their order, whatever the order of
    /// their x. Set the coordinate system with <see cref="HyperPlot.Coord.Cartesian3D()"/>.
    /// </summary>
    /// <typeparam name="TX">The element type of the X column.</typeparam>
    /// <typeparam name="TY">The element type of the Y column.</typeparam>
    /// <typeparam name="TZ">The element type of the Z column.</typeparam>
    /// <param name="x">The X column of the plot's table.</param>
    /// <param name="y">The Y column of the plot's table.</param>
    /// <param name="z">The Z column of the plot's table. NaN in a column breaks the line.</param>
    /// <param name="configure">Sets the stroke; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A reference is <see langword="default"/> or names another table, or the stroke is out of range (design §5.1).
    /// </exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Line<TX, TY, TZ>(ColumnRef<TX> x, ColumnRef<TY> y, ColumnRef<TZ> z, Action<LineBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY>
        where TZ : unmanaged, INumber<TZ>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        CheckReference(y, nameof(y));
        CheckReference(z, nameof(z));
        return AddLine(x, y, z, configure);
    }

    /// <summary>Adds a step layer, drawn after the layers added before it (design §5.5.3).</summary>
    /// <typeparam name="TX">The element type of the X column.</typeparam>
    /// <typeparam name="TY">The element type of the Y column.</typeparam>
    /// <param name="x">The X column of the plot's table: evenly spaced, or stored, non-decreasing, and without NaN.</param>
    /// <param name="y">The Y column of the plot's table: a stored <see cref="Column{T}"/>.</param>
    /// <param name="mode">Where the line turns between two points.</param>
    /// <param name="configure">Sets the stroke and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A reference is <see langword="default"/> or names another table, <paramref name="y"/> is not a <see cref="Column{T}"/>,
    /// or the stroke is out of range (design §5.1).
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a named value.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Step<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, StepMode mode = StepMode.After, Action<LineBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY> => AddStep(x, y, mode, configure);

    /// <summary>
    /// Adds a step layer over categories (design §4.2, §5.5.3, row R3e1): its points in the order of the categories' numbers,
    /// the rows of one category in row order, each at the middle of its category's band, and the turns between them. Put a
    /// band scale on x (<see cref="Scale.Band"/>).
    /// </summary>
    /// <typeparam name="TY">The element type of the Y column.</typeparam>
    /// <param name="x">The categorical X column.</param>
    /// <param name="y">The Y column: a stored <see cref="Column{T}"/>.</param>
    /// <param name="mode">Where the line turns between two points.</param>
    /// <param name="configure">Sets the stroke and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A reference is <see langword="default"/> or names another table, <paramref name="y"/> is not a <see cref="Column{T}"/>,
    /// or the stroke is out of range (design §5.1).
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a named value.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Step<TY>(CategoryRef x, ColumnRef<TY> y, StepMode mode = StepMode.After, Action<LineBuilder>? configure = null)
        where TY : unmanaged, INumber<TY> => AddStep(x.ToColumnRef(), y, mode, configure);

    /// <summary>Adds an area layer: the region between y and a baseline, filled (design §5.5.3).</summary>
    /// <typeparam name="TX">The element type of the X column.</typeparam>
    /// <typeparam name="TY">The element type of the Y column.</typeparam>
    /// <param name="x">The X column: evenly spaced, or stored, non-decreasing, and without NaN.</param>
    /// <param name="y">The Y column: a stored <see cref="Column{T}"/>.</param>
    /// <param name="baseline">The y the fill reaches, in data units: finite.</param>
    /// <param name="configure">Sets the fill, the outline, and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A reference is <see langword="default"/> or names another table, <paramref name="y"/> is not a <see cref="Column{T}"/>,
    /// or the outline is out of range (design §5.1).
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="baseline"/> is not finite.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Area<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, double baseline = 0, Action<AreaBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        CheckStored(y, nameof(y), "an area's Y");
        CheckFinite(baseline, nameof(baseline));
        var area = Filled(configure);
        _layers.Add(
            new AreaLayerSpec
            {
                X = x,
                Y = y,
                Baseline = baseline,
                Fill = area.FillColor,
                Outline = area.OutlineStyle,
                Label = area.LabelText,
                ColorBy = Channel(area.ColorByRef),
                Position = area.PositionValue,
                FillBy = Channel(area.FillByRef),
            }
        );
        Secondary(area.SecondaryXValue, area.SecondaryYValue);
        return this;
    }

    /// <summary>Adds a band layer: the region between two columns, filled (design §5.5.3).</summary>
    /// <typeparam name="TX">The element type of the X column.</typeparam>
    /// <typeparam name="TY">The element type of the two columns.</typeparam>
    /// <param name="x">The X column: evenly spaced, or stored, non-decreasing, and without NaN.</param>
    /// <param name="yMin">The lower column: a stored <see cref="Column{T}"/>.</param>
    /// <param name="yMax">The upper column: a stored <see cref="Column{T}"/>.</param>
    /// <param name="configure">Sets the fill, the outline, and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A reference is <see langword="default"/> or names another table, a Y column is not a <see cref="Column{T}"/>, or the
    /// outline is out of range (design §5.1).
    /// </exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Band<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> yMin, ColumnRef<TY> yMax, Action<AreaBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        CheckStored(yMin, nameof(yMin), "a band's YMin");
        CheckStored(yMax, nameof(yMax), "a band's YMax");
        var area = Filled(configure);
        _layers.Add(
            new BandLayerSpec
            {
                X = x,
                YMin = yMin,
                YMax = yMax,
                Fill = area.FillColor,
                Outline = area.OutlineStyle,
                Label = area.LabelText,
                ColorBy = Channel(area.ColorByRef),
                Position = area.PositionValue,
                FillBy = Channel(area.FillByRef),
            }
        );
        Secondary(area.SecondaryXValue, area.SecondaryYValue);
        return this;
    }

    /// <summary>
    /// Adds a bar layer over categories (design §4.2, §5.5.3, row G7b): for each category, bars a band wide from the baseline
    /// to the greatest and to the least y of its rows. Put a band scale on x (<see cref="Scale.Band"/>).
    /// </summary>
    /// <typeparam name="TY">The element type of the Y column.</typeparam>
    /// <param name="x">The categorical X column.</param>
    /// <param name="y">The Y column: a stored <see cref="Column{T}"/>.</param>
    /// <param name="baseline">The y the bars start at, in data units: finite.</param>
    /// <param name="configure">Sets the fill and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A reference is <see langword="default"/> or names another table, or <paramref name="y"/> is not a <see cref="Column{T}"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="baseline"/> is not finite.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Bar<TY>(CategoryRef x, ColumnRef<TY> y, double baseline = 0, Action<FillBuilder>? configure = null)
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x.ToColumnRef(), nameof(x));
        CheckStored(y, nameof(y), "a bar's Y");
        CheckFinite(baseline, nameof(baseline));
        var fill = new FillBuilder();
        configure?.Invoke(fill);
        _layers.Add(
            new BarLayerSpec
            {
                X = x.ToColumnRef(),
                Y = y,
                Baseline = baseline,
                Fill = fill.FillColor,
                Label = fill.LabelText,
                ColorBy = Channel(fill.ColorByRef),
                Position = fill.PositionValue,
                Draw = fill.DrawValue,
            }
        );
        Secondary(fill.SecondaryXValue, fill.SecondaryYValue);
        return this;
    }

    /// <summary>Adds a bar layer: bars from a baseline to y (design §5.5.3).</summary>
    /// <typeparam name="TX">The element type of the X column.</typeparam>
    /// <typeparam name="TY">The element type of the Y column.</typeparam>
    /// <param name="x">The X column: evenly spaced, or stored, non-decreasing, and without NaN.</param>
    /// <param name="y">The Y column: a stored <see cref="Column{T}"/>.</param>
    /// <param name="baseline">The y the bars start at, in data units: finite.</param>
    /// <param name="width">The bars' width in data units, finite and above 0, or null for the default (design §5.5.3).</param>
    /// <param name="configure">Sets the fill and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A reference is <see langword="default"/> or names another table, or <paramref name="y"/> is not a <see cref="Column{T}"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="baseline"/> is not finite, or <paramref name="width"/> is not finite and above 0.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Bar<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, double baseline = 0, double? width = null, Action<FillBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        CheckStored(y, nameof(y), "a bar's Y");
        CheckFinite(baseline, nameof(baseline));
        if (width is { } w && (!double.IsFinite(w) || w <= 0))
        {
            throw new ArgumentOutOfRangeException(nameof(width), w, "The width is finite and above 0.");
        }

        var fill = new FillBuilder();
        configure?.Invoke(fill);
        _layers.Add(
            new BarLayerSpec
            {
                X = x,
                Y = y,
                Baseline = baseline,
                Width = width,
                Fill = fill.FillColor,
                Label = fill.LabelText,
                ColorBy = Channel(fill.ColorByRef),
                Position = fill.PositionValue,
                Draw = fill.DrawValue,
            }
        );
        Secondary(fill.SecondaryXValue, fill.SecondaryYValue);
        return this;
    }

    /// <summary>Adds a point layer: a marker at each pair of an x and a y (design §5.5.2, row R3a).</summary>
    /// <typeparam name="TX">The element type of the x column.</typeparam>
    /// <typeparam name="TY">The element type of the y column.</typeparam>
    /// <param name="x">The column of the points' x.</param>
    /// <param name="y">The column of the points' y.</param>
    /// <param name="configure">Sets the color, the size, the shape, the opacity, the label, and the density; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">A reference is <see langword="default"/> or names another table.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Point<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, Action<PointBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY> => AddPoint(x, y, configure);

    /// <summary>
    /// Adds a point layer over categories (design §4.2, §5.5.2, row R3e1): a marker at the middle of each row's category's
    /// band and its y. Put a band scale on x (<see cref="Scale.Band"/>).
    /// </summary>
    /// <typeparam name="TY">The element type of the y column.</typeparam>
    /// <param name="x">The categorical column of the points' x.</param>
    /// <param name="y">The column of the points' y.</param>
    /// <param name="configure">Sets the color, the size, the shape, the opacity, the label, and the density; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">A reference is <see langword="default"/> or names another table.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Point<TY>(CategoryRef x, ColumnRef<TY> y, Action<PointBuilder>? configure = null)
        where TY : unmanaged, INumber<TY> => AddPoint(x.ToColumnRef(), y, configure);

    /// <summary>
    /// Adds a point layer in three dimensions (design §13.2, row K1): a marker at each x, y, and z, facing the viewer. Set the
    /// coordinate system with <see cref="HyperPlot.Coord.Cartesian3D()"/>.
    /// </summary>
    /// <typeparam name="TX">The element type of the x column.</typeparam>
    /// <typeparam name="TY">The element type of the y column.</typeparam>
    /// <typeparam name="TZ">The element type of the z column.</typeparam>
    /// <param name="x">The column of the points' x.</param>
    /// <param name="y">The column of the points' y.</param>
    /// <param name="z">The column of the points' z.</param>
    /// <param name="configure">Sets the color, the size, the shape, the opacity, and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">A reference is <see langword="default"/> or names another table.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Point<TX, TY, TZ>(ColumnRef<TX> x, ColumnRef<TY> y, ColumnRef<TZ> z, Action<PointBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY>
        where TZ : unmanaged, INumber<TZ> => AddPoint(x, y, configure, z);

    /// <summary>Adds a point layer over an x of any kind; <see cref="Point{TX, TY}"/> says what it checks.</summary>
    private PlotBuilder AddPoint(ColumnRef x, ColumnRef y, Action<PointBuilder>? configure, ColumnRef? z = null)
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        CheckReference(y, nameof(y));
        if (z is { } depth)
        {
            CheckReference(depth, nameof(z));
        }

        var point = new PointBuilder();
        configure?.Invoke(point);
        _layers.Add(
            new PointLayerSpec
            {
                X = x,
                Y = y,
                Z = z,
                Color = point.ColorValue,
                Size = point.SizeValue,
                Shape = point.ShapeValue,
                Opacity = point.OpacityValue,
                Label = point.LabelText,
                ColorBy = Channel(point.ColorByRef),
                SizeBy = Channel(point.SizeByRef),
                ShapeBy = Channel(point.ShapeByRef),
                Draw = point.DrawValue,
                DensityThreshold = point.DensityThresholdValue,
                DensityNorm = point.DensityNormValue,
                DensityMap = point.DensityMapValue,
            }
        );
        Secondary(point.SecondaryXValue, point.SecondaryYValue);
        return this;
    }

    /// <summary>Adds a rect layer: rectangles from four columns (design §5.5.3).</summary>
    /// <typeparam name="TX">The element type of the x columns.</typeparam>
    /// <typeparam name="TY">The element type of the y columns.</typeparam>
    /// <param name="xMin">The column of the left edges.</param>
    /// <param name="xMax">The column of the right edges.</param>
    /// <param name="yMin">The column of the lower edges.</param>
    /// <param name="yMax">The column of the upper edges.</param>
    /// <param name="configure">Sets the fill and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">A reference is <see langword="default"/> or names another table.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Rect<TX, TY>(
        ColumnRef<TX> xMin,
        ColumnRef<TX> xMax,
        ColumnRef<TY> yMin,
        ColumnRef<TY> yMax,
        Action<FillBuilder>? configure = null
    )
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(xMin, nameof(xMin));
        CheckReference(xMax, nameof(xMax));
        CheckReference(yMin, nameof(yMin));
        CheckReference(yMax, nameof(yMax));
        var fill = new FillBuilder();
        configure?.Invoke(fill);
        _layers.Add(
            new RectLayerSpec
            {
                XMin = xMin,
                XMax = xMax,
                YMin = yMin,
                YMax = yMax,
                Fill = fill.FillColor,
                Label = fill.LabelText,
                ColorBy = Channel(fill.ColorByRef),
                Position = fill.PositionValue,
                Draw = fill.DrawValue,
            }
        );
        Secondary(fill.SecondaryXValue, fill.SecondaryYValue);
        return this;
    }

    /// <summary>Adds vertical lines at the values of an x column (design §5.5.3).</summary>
    /// <typeparam name="T">The element type of the column.</typeparam>
    /// <param name="x">The column: evenly spaced, or stored, non-decreasing, and without NaN.</param>
    /// <param name="configure">Sets the stroke and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The reference is <see langword="default"/> or names another table, or the stroke is out of range.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder VRule<T>(ColumnRef<T> x, Action<LineBuilder>? configure = null)
        where T : unmanaged, INumber<T>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        var style = Stroke(configure);
        _layers.Add(
            new RuleLayerSpec
            {
                X = x,
                Style = style.Style,
                Label = style.LabelText,
                ColorBy = Channel(style.ColorByRef),
                Position = style.PositionValue,
                Draw = style.DrawValue,
            }
        );
        Secondary(style.SecondaryXValue, style.SecondaryYValue);
        return this;
    }

    /// <summary>Adds horizontal lines at the values of a y column (design §5.5.3).</summary>
    /// <typeparam name="T">The element type of the column.</typeparam>
    /// <param name="y">The column: evenly spaced, or stored, non-decreasing, and without NaN.</param>
    /// <param name="configure">Sets the stroke and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The reference is <see langword="default"/> or names another table, or the stroke is out of range.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder HRule<T>(ColumnRef<T> y, Action<LineBuilder>? configure = null)
        where T : unmanaged, INumber<T>
    {
        ThrowIfBuilt();
        CheckReference(y, nameof(y));
        var style = Stroke(configure);
        _layers.Add(
            new RuleLayerSpec
            {
                Y = y,
                Style = style.Style,
                Label = style.LabelText,
                ColorBy = Channel(style.ColorByRef),
                Position = style.PositionValue,
                Draw = style.DrawValue,
            }
        );
        Secondary(style.SecondaryXValue, style.SecondaryYValue);
        return this;
    }

    /// <summary>Adds segments from (x, y) to (xEnd, yEnd) (design §5.5.3).</summary>
    /// <typeparam name="TX">The element type of the x columns.</typeparam>
    /// <typeparam name="TY">The element type of the y columns.</typeparam>
    /// <param name="x">The column of the starts' x.</param>
    /// <param name="y">The column of the starts' y.</param>
    /// <param name="xEnd">The column of the ends' x.</param>
    /// <param name="yEnd">The column of the ends' y.</param>
    /// <param name="configure">Sets the stroke and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">A reference is <see langword="default"/> or names another table, or the stroke is out of range.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Segment<TX, TY>(
        ColumnRef<TX> x,
        ColumnRef<TY> y,
        ColumnRef<TX> xEnd,
        ColumnRef<TY> yEnd,
        Action<LineBuilder>? configure = null
    )
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        CheckReference(y, nameof(y));
        CheckReference(xEnd, nameof(xEnd));
        CheckReference(yEnd, nameof(yEnd));
        var style = Stroke(configure);
        _layers.Add(
            new SegmentLayerSpec
            {
                X = x,
                Y = y,
                XEnd = xEnd,
                YEnd = yEnd,
                Style = style.Style,
                Label = style.LabelText,
                ColorBy = Channel(style.ColorByRef),
                Position = style.PositionValue,
                Draw = style.DrawValue,
            }
        );
        Secondary(style.SecondaryXValue, style.SecondaryYValue);
        return this;
    }

    /// <summary>Adds error bars from yMin to yMax at each x, with caps (design §5.5.3).</summary>
    /// <typeparam name="TX">The element type of the X column.</typeparam>
    /// <typeparam name="TY">The element type of the two columns.</typeparam>
    /// <param name="x">The X column: evenly spaced, or stored, non-decreasing, and without NaN.</param>
    /// <param name="yMin">The lower column: a stored <see cref="Column{T}"/>.</param>
    /// <param name="yMax">The upper column: a stored <see cref="Column{T}"/>.</param>
    /// <param name="capWidth">The width of the caps in DIPs: finite and at least 0; 0 draws none.</param>
    /// <param name="configure">Sets the stroke and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A reference is <see langword="default"/> or names another table, a Y column is not a <see cref="Column{T}"/>, or the
    /// stroke is out of range.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capWidth"/> is not finite and at least 0.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder ErrorBar<TX, TY>(
        ColumnRef<TX> x,
        ColumnRef<TY> yMin,
        ColumnRef<TY> yMax,
        float capWidth = 6,
        Action<LineBuilder>? configure = null
    )
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        CheckStored(yMin, nameof(yMin), "an error bar's YMin");
        CheckStored(yMax, nameof(yMax), "an error bar's YMax");
        if (!float.IsFinite(capWidth) || capWidth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capWidth), capWidth, "The cap width is finite and at least 0.");
        }

        var style = Stroke(configure);
        _layers.Add(
            new ErrorBarLayerSpec
            {
                X = x,
                YMin = yMin,
                YMax = yMax,
                CapWidth = capWidth,
                Style = style.Style,
                Label = style.LabelText,
                ColorBy = Channel(style.ColorByRef),
                Position = style.PositionValue,
                Draw = style.DrawValue,
            }
        );
        Secondary(style.SecondaryXValue, style.SecondaryYValue);
        return this;
    }

    /// <summary>
    /// Adds an error bar a category, from the least yMin of its rows to the greatest yMax, in the middle of its band (design
    /// §5.5.3, row G5a).
    /// </summary>
    /// <typeparam name="TY">The element type of the two columns.</typeparam>
    /// <param name="x">The categorical column of the plot's table, on a band scale.</param>
    /// <param name="yMin">The lower column: a stored <see cref="Column{T}"/>.</param>
    /// <param name="yMax">The upper column: a stored <see cref="Column{T}"/>.</param>
    /// <param name="capWidth">The width of the caps in DIPs: finite and at least 0; 0 draws none.</param>
    /// <param name="configure">Sets the stroke, the label, the color channel, and the position; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A reference is <see langword="default"/> or names another table, a Y column is not a <see cref="Column{T}"/>, or the
    /// stroke is out of range.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capWidth"/> is not finite and at least 0.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder ErrorBar<TY>(CategoryRef x, ColumnRef<TY> yMin, ColumnRef<TY> yMax, float capWidth = 6, Action<LineBuilder>? configure = null)
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x.ToColumnRef(), nameof(x));
        CheckStored(yMin, nameof(yMin), "an error bar's YMin");
        CheckStored(yMax, nameof(yMax), "an error bar's YMax");
        if (!float.IsFinite(capWidth) || capWidth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capWidth), capWidth, "The cap width is finite and at least 0.");
        }

        var style = Stroke(configure);
        _layers.Add(
            new ErrorBarLayerSpec
            {
                X = x.ToColumnRef(),
                YMin = yMin,
                YMax = yMax,
                CapWidth = capWidth,
                Style = style.Style,
                Label = style.LabelText,
                ColorBy = Channel(style.ColorByRef),
                Position = style.PositionValue,
                Draw = style.DrawValue,
            }
        );
        Secondary(style.SecondaryXValue, style.SecondaryYValue);
        return this;
    }

    /// <summary>
    /// Adds a vertical line in the middle of the band of each category that has a row (design §5.5.3, row G5a).
    /// </summary>
    /// <param name="x">The categorical column of the plot's table, on a band scale.</param>
    /// <param name="configure">Sets the stroke, the label, the color channel, and the position; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The reference is <see langword="default"/> or names another table, or the stroke is out of range.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder VRule(CategoryRef x, Action<LineBuilder>? configure = null)
    {
        ThrowIfBuilt();
        CheckReference(x.ToColumnRef(), nameof(x));
        var style = Stroke(configure);
        _layers.Add(
            new RuleLayerSpec
            {
                X = x.ToColumnRef(),
                Style = style.Style,
                Label = style.LabelText,
                ColorBy = Channel(style.ColorByRef),
                Position = style.PositionValue,
                Draw = style.DrawValue,
            }
        );
        Secondary(style.SecondaryXValue, style.SecondaryYValue);
        return this;
    }

    /// <summary>Adds a histogram: bars of the bins of a numeric x (design §4.1, row G5b).</summary>
    /// <typeparam name="TX">The element type of the column.</typeparam>
    /// <param name="x">The values: a column of the plot's table.</param>
    /// <param name="bin">The bins, or null for <see cref="Stat.Bin"/>'s defaults.</param>
    /// <param name="configure">Sets the fill, the label, the color channel, and the position; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The reference is <see langword="default"/> or names another table.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Histogram<TX>(ColumnRef<TX> x, BinStatSpec? bin = null, Action<FillBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        var fill = new FillBuilder();
        configure?.Invoke(fill);
        _layers.Add(
            new BarLayerSpec
            {
                X = x,
                Fill = fill.FillColor,
                Label = fill.LabelText,
                ColorBy = Channel(fill.ColorByRef),
                Position = fill.PositionValue,
                Stat = bin ?? HyperPlot.Stat.Bin(),
            }
        );
        Secondary(fill.SecondaryXValue, fill.SecondaryYValue);
        return this;
    }

    /// <summary>Adds a bar of the number of rows of each category (design §4.1, row G5b).</summary>
    /// <param name="x">The categorical column of the plot's table, on a band scale.</param>
    /// <param name="configure">Sets the fill, the label, the color channel, and the position; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The reference is <see langword="default"/> or names another table.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Count(CategoryRef x, Action<FillBuilder>? configure = null)
    {
        ThrowIfBuilt();
        CheckReference(x.ToColumnRef(), nameof(x));
        var fill = new FillBuilder();
        configure?.Invoke(fill);
        _layers.Add(
            new BarLayerSpec
            {
                X = x.ToColumnRef(),
                Fill = fill.FillColor,
                Label = fill.LabelText,
                ColorBy = Channel(fill.ColorByRef),
                Position = fill.PositionValue,
                Stat = HyperPlot.Stat.Count,
            }
        );
        Secondary(fill.SecondaryXValue, fill.SecondaryYValue);
        return this;
    }

    /// <summary>Adds a bar of a summary of each category's y values (design §4.1, row G5b).</summary>
    /// <typeparam name="TY">The element type of the column.</typeparam>
    /// <param name="x">The categorical column of the plot's table, on a band scale.</param>
    /// <param name="y">The values: a stored <see cref="Column{T}"/>.</param>
    /// <param name="value">The summary, or null for the mean.</param>
    /// <param name="configure">Sets the fill, the label, the color channel, and the position; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">A reference is <see langword="default"/> or names another table, or the Y column is not a <see cref="Column{T}"/>.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Summary<TY>(CategoryRef x, ColumnRef<TY> y, SummaryOp? value = null, Action<FillBuilder>? configure = null)
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x.ToColumnRef(), nameof(x));
        CheckStored(y, nameof(y), "a summary's Y");
        var fill = new FillBuilder();
        configure?.Invoke(fill);
        _layers.Add(
            new BarLayerSpec
            {
                X = x.ToColumnRef(),
                Y = y,
                Fill = fill.FillColor,
                Label = fill.LabelText,
                ColorBy = Channel(fill.ColorByRef),
                Position = fill.PositionValue,
                Stat = HyperPlot.Stat.Summary(value),
            }
        );
        Secondary(fill.SecondaryXValue, fill.SecondaryYValue);
        return this;
    }

    /// <summary>Adds an error bar between two summaries of each category's y values (design §4.1, row G5b).</summary>
    /// <typeparam name="TY">The element type of the column.</typeparam>
    /// <param name="x">The categorical column of the plot's table, on a band scale.</param>
    /// <param name="y">The values: a stored <see cref="Column{T}"/>.</param>
    /// <param name="low">The lower end, or null for the least value.</param>
    /// <param name="high">The upper end, or null for the greatest value.</param>
    /// <param name="capWidth">The width of the caps in DIPs: finite and at least 0; 0 draws none.</param>
    /// <param name="configure">Sets the stroke, the label, the color channel, and the position; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// A reference is <see langword="default"/> or names another table, the Y column is not a <see cref="Column{T}"/>, or
    /// the stroke is out of range.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capWidth"/> is not finite and at least 0.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder SummaryRange<TY>(
        CategoryRef x,
        ColumnRef<TY> y,
        SummaryOp? low = null,
        SummaryOp? high = null,
        float capWidth = 6,
        Action<LineBuilder>? configure = null
    )
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x.ToColumnRef(), nameof(x));
        CheckStored(y, nameof(y), "a summary's Y");
        if (!float.IsFinite(capWidth) || capWidth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capWidth), capWidth, "The cap width is finite and at least 0.");
        }

        var style = Stroke(configure);
        _layers.Add(
            new ErrorBarLayerSpec
            {
                X = x.ToColumnRef(),
                YMin = y,
                YMax = y,
                CapWidth = capWidth,
                Style = style.Style,
                Label = style.LabelText,
                ColorBy = Channel(style.ColorByRef),
                Position = style.PositionValue,
                Stat = HyperPlot.Stat.Summary(low ?? SummaryOp.Min, high ?? SummaryOp.Max),
            }
        );
        Secondary(style.SecondaryXValue, style.SecondaryYValue);
        return this;
    }

    /// <summary>Adds a line of a kernel density estimate of a numeric x (design §4.1, row G5c), a line a group of its color column.</summary>
    /// <typeparam name="TX">The element type of the column.</typeparam>
    /// <param name="x">The values: a numeric column of the plot's table.</param>
    /// <param name="density">The stat, or null for <see cref="Stat.Density"/>'s default.</param>
    /// <param name="configure">Sets the stroke, the label, and the color channel; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The reference is <see langword="default"/> or names another table, or the stroke is out of range.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Density<TX>(ColumnRef<TX> x, DensityStatSpec? density = null, Action<LineBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        var style = Stroke(configure);
        _layers.Add(
            new LineLayerSpec
            {
                X = x,
                Style = style.Style,
                Label = style.LabelText,
                ColorBy = Channel(style.ColorByRef),
                Position = style.PositionValue,
                Stat = density ?? HyperPlot.Stat.Density(),
            }
        );
        Secondary(style.SecondaryXValue, style.SecondaryYValue);
        return this;
    }

    /// <summary>Adds a line of a moving average of a numeric y over a numeric x (design §4.1, row G5c), a line a group of its color column.</summary>
    /// <typeparam name="TX">The element type of the x column.</typeparam>
    /// <typeparam name="TY">The element type of the y column.</typeparam>
    /// <param name="x">The x: a numeric column of the plot's table, in any order.</param>
    /// <param name="y">The values averaged: a stored <see cref="Column{T}"/>.</param>
    /// <param name="window">The window's width in the x scale's space: finite and above 0.</param>
    /// <param name="points">The number of points: from 2 to 131,072.</param>
    /// <param name="configure">Sets the stroke, the label, and the color channel; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">A reference is <see langword="default"/> or names another table, the Y column is not a <see cref="Column{T}"/>, or the stroke is out of range.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="window"/> or <paramref name="points"/> is out of range.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Smooth<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, double window, int points = 512, Action<LineBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        CheckStored(y, nameof(y), "a moving average's Y");
        var stat = HyperPlot.Stat.Smooth(window, points);
        var style = Stroke(configure);
        _layers.Add(
            new LineLayerSpec
            {
                X = x,
                Y = y,
                Style = style.Style,
                Label = style.LabelText,
                ColorBy = Channel(style.ColorByRef),
                Position = style.PositionValue,
                Stat = stat,
            }
        );
        Secondary(style.SecondaryXValue, style.SecondaryYValue);
        return this;
    }

    /// <summary>
    /// Adds rects of the cells of 2D bins of a numeric x and a numeric y (design §4.1, row G5c), filled by their counts or
    /// densities through the color scale. It takes no configure: the cells' values color them, and the layer has no row in
    /// the legend.
    /// </summary>
    /// <typeparam name="TX">The element type of the x column.</typeparam>
    /// <typeparam name="TY">The element type of the y column.</typeparam>
    /// <param name="x">The x: a numeric column of the plot's table.</param>
    /// <param name="y">The y: a numeric column of the plot's table.</param>
    /// <param name="bin">The stat, or null for <see cref="Stat.Bin2D"/>'s default.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">A reference is <see langword="default"/> or names another table.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Bin2D<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, Bin2DStatSpec? bin = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        CheckReference(y, nameof(y));
        _layers.Add(
            new RectLayerSpec
            {
                XMin = x,
                YMin = y,
                Stat = bin ?? HyperPlot.Stat.Bin2D(),
            }
        );
        return this;
    }

    /// <summary>Adds a user's geom (design §5.5.3).</summary>
    /// <param name="geom">The geom.</param>
    /// <param name="label">The legend's label; null or empty leaves the layer out of the legend.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="geom"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Custom(IGeom geom, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(geom);
        ThrowIfBuilt();
        _layers.Add(new CustomLayerSpec(geom) { Label = label });
        return this;
    }

    /// <summary>Adds a text layer: a number a row at the point (x, y), written by a format (design §5.5.3, row G8).</summary>
    /// <typeparam name="TX">The element type of the X column.</typeparam>
    /// <typeparam name="TY">The element type of the Y column.</typeparam>
    /// <typeparam name="TL">The element type of the label column.</typeparam>
    /// <param name="x">The X column.</param>
    /// <param name="y">The Y column.</param>
    /// <param name="text">The column of the numbers written as labels.</param>
    /// <param name="configure">Sets the looks, the format, and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">A reference is <see langword="default"/> or names another table.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The configure gives a size, an offset, an alignment, or a rotation out of range.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Text<TX, TY, TL>(ColumnRef<TX> x, ColumnRef<TY> y, ColumnRef<TL> text, Action<TextBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY>
        where TL : unmanaged, INumber<TL> => AddText(x, y, text, configure);

    /// <summary>Adds a text layer: a category's name a row at the point (x, y) (design §5.5.3, row G8).</summary>
    /// <typeparam name="TX">The element type of the X column.</typeparam>
    /// <typeparam name="TY">The element type of the Y column.</typeparam>
    /// <param name="x">The X column.</param>
    /// <param name="y">The Y column.</param>
    /// <param name="text">The categorical column of the names drawn.</param>
    /// <param name="configure">Sets the looks and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">A reference is <see langword="default"/> or names another table, or the configure gives a format.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The configure gives a size, an offset, an alignment, or a rotation out of range.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Text<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, CategoryRef text, Action<TextBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY> => AddText(x, y, text.ToColumnRef(), configure);

    /// <summary>Adds a text layer over categories of x: a number a row at the middle of its category's band (design §5.5.3, row G8).</summary>
    /// <typeparam name="TY">The element type of the Y column.</typeparam>
    /// <typeparam name="TL">The element type of the label column.</typeparam>
    /// <param name="x">The categorical X column.</param>
    /// <param name="y">The Y column.</param>
    /// <param name="text">The column of the numbers written as labels.</param>
    /// <param name="configure">Sets the looks, the format, and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">A reference is <see langword="default"/> or names another table.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The configure gives a size, an offset, an alignment, or a rotation out of range.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Text<TY, TL>(CategoryRef x, ColumnRef<TY> y, ColumnRef<TL> text, Action<TextBuilder>? configure = null)
        where TY : unmanaged, INumber<TY>
        where TL : unmanaged, INumber<TL> => AddText(x.ToColumnRef(), y, text, configure);

    /// <summary>Adds a text layer over categories of x: a category's name a row at the middle of its band (design §5.5.3, row G8).</summary>
    /// <typeparam name="TY">The element type of the Y column.</typeparam>
    /// <param name="x">The categorical X column.</param>
    /// <param name="y">The Y column.</param>
    /// <param name="text">The categorical column of the names drawn.</param>
    /// <param name="configure">Sets the looks and the label; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">A reference is <see langword="default"/> or names another table, or the configure gives a format.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The configure gives a size, an offset, an alignment, or a rotation out of range.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Text<TY>(CategoryRef x, ColumnRef<TY> y, CategoryRef text, Action<TextBuilder>? configure = null)
        where TY : unmanaged, INumber<TY> => AddText(x.ToColumnRef(), y, text.ToColumnRef(), configure);

    /// <summary>Sets the scale of x.</summary>
    /// <param name="scale">The scale.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scale"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder ScaleX(ScaleSpec scale)
    {
        ArgumentNullException.ThrowIfNull(scale);
        ThrowIfBuilt();
        _scaleX = scale;
        return this;
    }

    /// <summary>Sets the scale of y.</summary>
    /// <param name="scale">The scale.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scale"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder ScaleY(ScaleSpec scale)
    {
        ArgumentNullException.ThrowIfNull(scale);
        ThrowIfBuilt();
        _scaleY = scale;
        return this;
    }

    /// <summary>Sets the scale of z (design §13.2, row K1). Only a <see cref="Cartesian3DCoordSpec"/> takes one.</summary>
    /// <param name="scale">The scale.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scale"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder ScaleZ(ScaleSpec scale)
    {
        ArgumentNullException.ThrowIfNull(scale);
        ThrowIfBuilt();
        _scaleZ = scale;
        return this;
    }

    /// <summary>Sets the title above the plot.</summary>
    /// <param name="title">The title; null or empty for none.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Title(string? title)
    {
        ThrowIfBuilt();
        _title = title;
        return this;
    }

    /// <summary>Sets the subtitle below the title (design §4.6, row I4a).</summary>
    /// <param name="subtitle">The subtitle; null or empty for none.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Subtitle(string? subtitle)
    {
        ThrowIfBuilt();
        _subtitle = subtitle;
        return this;
    }

    /// <summary>Sets the caption at the plot's lower right (design §4.6, row I4a).</summary>
    /// <param name="caption">The caption; null or empty for none.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Caption(string? caption)
    {
        ThrowIfBuilt();
        _caption = caption;
        return this;
    }

    /// <summary>Adds an annotation (design §4.1, row I4a): drawn after the ones added before.</summary>
    /// <param name="annotation">The annotation, made with <see cref="Annotation"/>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="annotation"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Annotate(AnnotationSpec annotation)
    {
        ArgumentNullException.ThrowIfNull(annotation);
        ThrowIfBuilt();
        _annotations.Add(annotation);
        return this;
    }

    /// <summary>Sets the theme of the guides.</summary>
    /// <param name="theme">The theme.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="theme"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Theme(Theme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        ThrowIfBuilt();
        _theme = theme;
        return this;
    }

    /// <summary>Sets the coordinate system (design §4.4): <see cref="HyperPlot.Coord.Cartesian(bool)"/> with flip swaps x and y.</summary>
    /// <param name="coord">The coordinate system.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="coord"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Coord(CoordSpec coord)
    {
        ArgumentNullException.ThrowIfNull(coord);
        ThrowIfBuilt();
        _coord = coord;
        return this;
    }

    /// <summary>
    /// Sets the color scale that the layers' <see cref="LayerSpec.ColorBy"/> and <see cref="LayerSpec.FillBy"/> share (design
    /// §4.2, row G7c). Without one, the compile takes an ordinal scale for categories and a sequential one for numbers.
    /// </summary>
    /// <param name="scale">The scale.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scale"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder ScaleColor(ColorScaleSpec scale)
    {
        ArgumentNullException.ThrowIfNull(scale);
        ThrowIfBuilt();
        _scaleColor = scale;
        return this;
    }

    /// <summary>Sets the size scale that the point layers' SizeBy share (design §4.2, row R3f).</summary>
    /// <param name="scale">The scale, from <see cref="Scale.Size"/>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scale"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder ScaleSize(SizeScaleSpec scale)
    {
        ArgumentNullException.ThrowIfNull(scale);
        ThrowIfBuilt();
        _scaleSize = scale;
        return this;
    }

    /// <summary>Sets the shape scale that the point layers' ShapeBy share (design §4.2, row R3f).</summary>
    /// <param name="scale">The scale, from <see cref="Scale.Shape"/>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scale"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder ScaleShape(ShapeScaleSpec scale)
    {
        ArgumentNullException.ThrowIfNull(scale);
        ThrowIfBuilt();
        _scaleShape = scale;
        return this;
    }

    /// <summary>Makes the spec. A plot of no layers draws nothing. The builder cannot be used afterwards.</summary>
    /// <returns>The spec.</returns>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called before.</exception>
    public PlotSpec Build()
    {
        ThrowIfBuilt();
        _built = true;
        return new PlotSpec
        {
            Data = _data,
            Layers = [.. _layers],
            ScaleX = _scaleX ?? Scale.Linear(),
            ScaleY = _scaleY ?? Scale.Linear(),
            ScaleZ = _scaleZ,
            Title = _title,
            Subtitle = _subtitle,
            Caption = _caption,
            Annotations = [.. _annotations],
            Theme = _theme ?? HyperPlot.Theme.Light,
            Coord = _coord ?? HyperPlot.Coord.Cartesian(),
            ScaleColor = _scaleColor,
            ScaleSize = _scaleSize,
            ScaleShape = _scaleShape,
            ScaleX2 = _scaleX2,
            ScaleY2 = _scaleY2,
            Facet = _facet,
        };
    }

    /// <summary>Adds an image layer: a raster put on a rectangle (design §5.5.3, row G9).</summary>
    /// <param name="raster">The raster: numbers, painted through the plot's color scale, or an RGBA image.</param>
    /// <param name="configure">Sets the extent, the origin, the reading, and the opacity; called once, here.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="raster"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The configure gives an extent, an origin, a reading, or an opacity out of range.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder Image(Raster raster, Action<ImageBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(raster);
        ThrowIfBuilt();
        var image = new ImageBuilder();
        configure?.Invoke(image);
        _layers.Add(
            new ImageLayerSpec
            {
                Raster = raster,
                Extent = image.ExtentValue,
                Origin = image.OriginValue,
                Interpolation = image.InterpolationValue,
                Opacity = image.OpacityValue,
            }
        );
        Secondary(image.SecondaryXValue, image.SecondaryYValue);
        return this;
    }

    private PlotBuilder AddText(ColumnRef x, ColumnRef y, ColumnRef text, Action<TextBuilder>? configure)
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        CheckReference(y, nameof(y));
        CheckReference(text, nameof(text));
        var looks = new TextBuilder();
        configure?.Invoke(looks);
        if (text.Column is CategoricalColumn && looks.FormatValue is not null)
        {
            throw new ArgumentException("The labels are categories, whose names are drawn as they are; a format writes numbers.", nameof(configure));
        }

        _layers.Add(
            new TextLayerSpec
            {
                X = x,
                Y = y,
                Text = text,
                Format = looks.FormatValue,
                Color = looks.ColorValue,
                Size = looks.SizeValue,
                Horizontal = looks.HorizontalValue,
                Vertical = looks.VerticalValue,
                OffsetX = looks.OffsetValue.X,
                OffsetY = looks.OffsetValue.Y,
                Rotation = looks.RotationValue,
                Label = looks.LabelText,
                ColorBy = Channel(looks.ColorByRef),
            }
        );
        Secondary(looks.SecondaryXValue, looks.SecondaryYValue);
        return this;
    }

    private static void CheckFinite(double value, string name)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(name, value, "The value is finite.");
        }
    }

    /// <summary>Adds a line layer over an x of any kind; <see cref="Line{TX, TY}"/> says what it checks.</summary>
    private PlotBuilder AddLine<TY>(ColumnRef x, ColumnRef<TY> y, Action<LineBuilder>? configure)
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        CheckReference(y, nameof(y));
        if (y.Column is not Column<TY>)
        {
            throw new ArgumentException(
                $"The Y column \"{_data.GetName(y.Index)}\" is a {y.Column.KindName}; a line's Y is a stored column.",
                nameof(y)
            );
        }

        return AddLine(x, y, null, configure);
    }

    /// <summary>Adds a line layer over checked columns, with a Z or without.</summary>
    private PlotBuilder AddLine(ColumnRef x, ColumnRef y, ColumnRef? z, Action<LineBuilder>? configure)
    {
        var style = Stroke(configure, groups: true);
        _layers.Add(
            new LineLayerSpec
            {
                X = x,
                Y = y,
                Z = z,
                Style = style.Style,
                Label = style.LabelText,
                ColorBy = Channel(style.ColorByRef),
                Group = Channel(style.GroupRef),
                Position = style.PositionValue,
            }
        );
        Secondary(style.SecondaryXValue, style.SecondaryYValue);
        return this;
    }

    /// <summary>Adds a step layer over an x of any kind; <see cref="Step{TX, TY}"/> says what it checks.</summary>
    private PlotBuilder AddStep<TY>(ColumnRef x, ColumnRef<TY> y, StepMode mode, Action<LineBuilder>? configure)
        where TY : unmanaged, INumber<TY>
    {
        ThrowIfBuilt();
        CheckReference(x, nameof(x));
        CheckStored(y, nameof(y), "a step's Y");
        if ((uint)mode > (uint)StepMode.Middle)
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "The mode is a named value.");
        }

        var style = Stroke(configure, groups: true);
        _layers.Add(
            new StepLayerSpec
            {
                X = x,
                Y = y,
                Style = style.Style,
                Mode = mode,
                Label = style.LabelText,
                ColorBy = Channel(style.ColorByRef),
                Group = Channel(style.GroupRef),
                Position = style.PositionValue,
            }
        );
        Secondary(style.SecondaryXValue, style.SecondaryYValue);
        return this;
    }

    /// <summary>Returns the stroke a configure sets; throws for a Group on a geom that is not split into lines (row R3g).</summary>
    private static LineBuilder Stroke(Action<LineBuilder>? configure, bool groups = false)
    {
        var style = new LineBuilder();
        configure?.Invoke(style);
        if (!groups && style.GroupRef is not null)
        {
            throw new ArgumentException(
                "Group splits a line or a step into series; rules, segments, error bars, densities, and moving averages have none (design §4.1).",
                nameof(configure)
            );
        }

        RenderList.ValidateStyle(style.Style.Resolve(default));
        return style;
    }

    private static AreaBuilder Filled(Action<AreaBuilder>? configure)
    {
        var area = new AreaBuilder();
        configure?.Invoke(area);
        if (area.OutlineStyle is { } outline)
        {
            RenderList.ValidateStyle(outline.Resolve(default));
        }

        return area;
    }

    private void CheckStored<T>(ColumnRef<T> reference, string name, string what)
        where T : unmanaged, INumber<T>
    {
        CheckReference(reference, name);
        if (reference.Column is not Column<T>)
        {
            throw new ArgumentException(
                $"The column \"{_data.GetName(reference.Index)}\" is a {reference.Column.KindName}; {what} is a stored column.",
                name
            );
        }
    }

    /// <summary>Checks a color channel set in a configure (row G7c): the same checks as a channel's.</summary>
    private ColumnRef? Channel(ColumnRef? reference)
    {
        if (reference is { } channel)
        {
            CheckReference(channel, "configure");
        }

        return reference;
    }

    private void CheckReference(ColumnRef reference, string name)
    {
        if (reference.IsDefault)
        {
            throw new ArgumentException("The reference is default and names no column.", name);
        }

        if (!ReferenceEquals(reference.Table, _data))
        {
            throw new ArgumentException("The column belongs to another table than the plot's.", name);
        }
    }

    private void ThrowIfBuilt()
    {
        if (_built)
        {
            throw new InvalidOperationException("The plot was built; start another with Plot.Create.");
        }
    }

    /// <summary>Sets the secondary x scale, independent of the primary one (design §4.1, row G6a): the layers put on it with <c>SecondaryX</c> are mapped by it.</summary>
    /// <param name="scale">The scale.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scale"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder ScaleX2(ContinuousScaleSpec scale)
    {
        ThrowIfBuilt();
        ArgumentNullException.ThrowIfNull(scale);
        _scaleX2 = scale;
        return this;
    }

    /// <summary>Sets the secondary y scale, independent of the primary one (design §4.1, row G6a): the layers put on it with <c>SecondaryY</c> are mapped by it.</summary>
    /// <param name="scale">The scale.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scale"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder ScaleY2(ContinuousScaleSpec scale)
    {
        ThrowIfBuilt();
        ArgumentNullException.ThrowIfNull(scale);
        _scaleY2 = scale;
        return this;
    }

    /// <summary>
    /// Splits the plot into a panel for each category of a column, wrapped into rows (design §4.5, row G6b), as
    /// <see cref="Facet.Wrap"/> does.
    /// </summary>
    /// <param name="by">The categorical column of the plot's table.</param>
    /// <param name="columns">The number of columns of panels: at least 1, or null to take R's <c>n2mfrow</c>.</param>
    /// <param name="scales">Which position scales the panels share.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="by"/> is <see langword="default"/> or names another table.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="columns"/> is below 1, or <paramref name="scales"/> is not a named value.
    /// </exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder FacetWrap(CategoryRef by, int? columns = null, FacetScales scales = FacetScales.Fixed)
    {
        ThrowIfBuilt();
        var facet = Facet.Wrap(by, columns, scales);
        CheckReference(facet.By, nameof(by));
        _facet = facet;
        return this;
    }

    /// <summary>
    /// Splits the plot into a panel for each pair of a row category and a column category, laid out on a grid (design §4.5,
    /// row G6b), as <see cref="Facet.Grid"/> does.
    /// </summary>
    /// <param name="rows">The categorical column whose categories make the rows, or null for one row.</param>
    /// <param name="columns">The categorical column whose categories make the columns, or null for one column.</param>
    /// <param name="scales">Which position scales the panels share.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// Both <paramref name="rows"/> and <paramref name="columns"/> are null, or one is <see langword="default"/> or names
    /// another table.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="scales"/> is not a named value.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public PlotBuilder FacetGrid(CategoryRef? rows = null, CategoryRef? columns = null, FacetScales scales = FacetScales.Fixed)
    {
        ThrowIfBuilt();
        var facet = Facet.Grid(rows, columns, scales);
        if (facet.Rows is { } r)
        {
            CheckReference(r, nameof(rows));
        }

        if (facet.Columns is { } c)
        {
            CheckReference(c, nameof(columns));
        }

        _facet = facet;
        return this;
    }

    /// <summary>Puts the layer just added on the secondary scales its builder asked for (row G6a).</summary>
    private void Secondary(bool x, bool y)
    {
        if (x || y)
        {
            _layers[^1] = _layers[^1] with { SecondaryX = x, SecondaryY = y };
        }
    }
}
