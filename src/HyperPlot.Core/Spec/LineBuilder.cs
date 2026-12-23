using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// Sets the stroke of a line layer inside <see cref="PlotBuilder.Line{TX, TY}(ColumnRef{TX}, ColumnRef{TY}, Action{LineBuilder}?)"/>
/// (design §4.1). The stroke is checked when the layer is added (design §5.1).
/// </summary>
public sealed class LineBuilder
{
    internal LineBuilder() { }

    /// <summary>Gets the position set so far: null for the geom's default (row G5a).</summary>
    internal PositionSpec? PositionValue { get; private set; }

    /// <summary>Sets how the layer places its elements against each other (design §4.1, row G5a): a dodge of error bars and vertical rules over a categorical x.</summary>
    /// <param name="position">The position, made with <see cref="HyperPlot.Position"/>. The compile checks it against the geom.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="position"/> is null.</exception>
    public LineBuilder Position(PositionSpec position)
    {
        ArgumentNullException.ThrowIfNull(position);
        PositionValue = position;
        return this;
    }

    /// <summary>Gets the stroke set so far: by default the layer's series color (design §4.1), 1 wide, solid.</summary>
    internal StrokeSpec Style { get; private set; } = new(null);

    /// <summary>Gets the column set so far that colors the layer (rows G7c and R3e6).</summary>
    internal ColumnRef? ColorByRef { get; private set; }

    /// <summary>Splits the layer into a series a category, each in the color scale's color (design §4.1, row G7c).</summary>
    /// <param name="category">The categorical column of the plot's table.</param>
    /// <returns>This builder.</returns>
    public LineBuilder ColorBy(CategoryRef category)
    {
        ColorByRef = category.ToColumnRef();
        return this;
    }

    /// <summary>
    /// Colors each rule, segment, or error bar by a number, through a sequential or a diverging color scale (design §4.1,
    /// row R3e6). More than 131,072 in view, or fewer that take longer to draw than a frame has, are drawn as a density in the
    /// color of their mean (rows R3e3 and R3e5, <see cref="Draw"/>), or thinned on a polar panel.
    /// </summary>
    /// <typeparam name="T">The element type of the column.</typeparam>
    /// <param name="values">The numeric column of the plot's table, as long as the layer's elements.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// Lines, steps, and the layers of a stat (a density, a moving average, a summary's range) have no element to color one
    /// by one: the compile refuses a numeric column on them with an <see cref="ArgumentException"/>.
    /// </remarks>
    public LineBuilder ColorBy<T>(ColumnRef<T> values)
        where T : unmanaged, INumber<T>
    {
        ColorByRef = values;
        return this;
    }

    /// <summary>Gets the column set so far whose categories are series of one look (row R3g).</summary>
    internal ColumnRef? GroupRef { get; private set; }

    /// <summary>
    /// Splits a line or a step into a series a category, all in the layer's one look (design §4.1, row R3g): the legend does
    /// not list them, and there may be any number of them. With <see cref="ColorBy(CategoryRef)"/>, each pair of a color
    /// category and a group is a series.
    /// </summary>
    /// <param name="category">The categorical column of the plot's table. A row of a missing category is not drawn.</param>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// Rules, segments, error bars, and the lines of a density or a moving average take no group: the method that adds them
    /// throws an <see cref="ArgumentException"/>.
    /// </remarks>
    public LineBuilder Group(CategoryRef category)
    {
        GroupRef = category.ToColumnRef();
        return this;
    }

    /// <summary>Sets the color.</summary>
    /// <param name="color">The color.</param>
    /// <returns>This builder.</returns>
    public LineBuilder Color(Color color)
    {
        Style = Style with { Color = color };
        return this;
    }

    /// <summary>Sets the width.</summary>
    /// <param name="width">The width in DIPs, times the renderer's scale (design §4.6): finite and at least 0.</param>
    /// <returns>This builder.</returns>
    public LineBuilder Width(float width)
    {
        Style = Style with { Width = width };
        return this;
    }

    /// <summary>Gets the label set so far.</summary>
    internal string? LabelText { get; private set; }

    /// <summary>Sets the legend's label.</summary>
    /// <param name="label">The label; null or empty leaves the layer out of the legend.</param>
    /// <returns>This builder.</returns>
    public LineBuilder Label(string? label)
    {
        LabelText = label;
        return this;
    }

    /// <summary>Sets the dash pattern.</summary>
    /// <param name="dash">The pattern in DIPs, or null for a solid line. Up to 8 intervals through <see cref="LineDash.Of"/>.</param>
    /// <returns>This builder.</returns>
    public LineBuilder Dash(LineDash? dash)
    {
        Style = Style with { Dash = dash };
        return this;
    }

    /// <summary>Sets how the line turns at a point between two segments (design §5.1).</summary>
    /// <param name="join">The join.</param>
    /// <returns>This builder.</returns>
    public LineBuilder Join(LineJoin join)
    {
        Style = Style with { Join = join };
        return this;
    }

    /// <summary>Sets how the line ends, at each end of a run and of each dash (design §5.1).</summary>
    /// <param name="cap">The cap.</param>
    /// <returns>This builder.</returns>
    public LineBuilder Cap(LineCap cap)
    {
        Style = Style with { Cap = cap };
        return this;
    }

    /// <summary>Sets the most a miter may reach past its point, as a multiple of half the width (design §5.1).</summary>
    /// <param name="limit">Finite and at least 1 when the join is a miter; a ratio, so the renderer's scale does not change it.</param>
    /// <returns>This builder.</returns>
    public LineBuilder MiterLimit(float limit)
    {
        Style = Style with { MiterLimit = limit };
        return this;
    }

    /// <summary>Gets the way of drawing set so far (row R3e3).</summary>
    internal ElementDraw DrawValue { get; private set; } = ElementDraw.Auto;

    /// <summary>
    /// Sets how the layer draws more than 131,072 segments, rules, or error bars (design §5.5.3, row R3e3): each one, a density, or by the ones in
    /// view, the default.
    /// </summary>
    /// <param name="draw">The way of drawing.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="draw"/> is not a named value.</exception>
    /// <remarks>Rules and error bars read it only when a number colors them, and lines and steps never.</remarks>
    public LineBuilder Draw(ElementDraw draw)
    {
        if ((uint)draw > (uint)ElementDraw.Density)
        {
            throw new ArgumentOutOfRangeException(nameof(draw), draw, "The way of drawing is a named ElementDraw value.");
        }

        DrawValue = draw;
        return this;
    }

    /// <summary>Gets a value indicating whether the layer's x goes on the secondary x scale (row G6a).</summary>
    internal bool SecondaryXValue { get; private set; }

    /// <summary>Gets a value indicating whether the layer's y goes on the secondary y scale (row G6a).</summary>
    internal bool SecondaryYValue { get; private set; }

    /// <summary>Puts the layer's x on <see cref="PlotSpec.ScaleX2"/> (design §4.1, row G6a).</summary>
    /// <returns>This builder.</returns>
    public LineBuilder SecondaryX()
    {
        SecondaryXValue = true;
        return this;
    }

    /// <summary>Puts the layer's y on <see cref="PlotSpec.ScaleY2"/> (design §4.1, row G6a).</summary>
    /// <returns>This builder.</returns>
    public LineBuilder SecondaryY()
    {
        SecondaryYValue = true;
        return this;
    }
}
