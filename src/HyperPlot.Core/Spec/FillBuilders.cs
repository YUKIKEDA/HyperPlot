using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>Sets the fill, the outline, and the label of an area or a band layer (design §4.1).</summary>
public sealed class AreaBuilder
{
    internal AreaBuilder() { }

    /// <summary>Gets the position set so far: null for the geom's default (row G5a).</summary>
    internal PositionSpec? PositionValue { get; private set; }

    /// <summary>Sets how the layer places its elements against each other (design §4.1, row G5a): a stack or a fill of areas.</summary>
    /// <param name="position">The position, made with <see cref="HyperPlot.Position"/>. The compile checks it against the geom.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="position"/> is null.</exception>
    public AreaBuilder Position(PositionSpec position)
    {
        ArgumentNullException.ThrowIfNull(position);
        PositionValue = position;
        return this;
    }

    /// <summary>Gets the fill set so far: null for the layer's series color (design §4.1).</summary>
    internal Color? FillColor { get; private set; }

    /// <summary>Gets the outline set so far.</summary>
    internal StrokeSpec? OutlineStyle { get; private set; }

    /// <summary>Gets the label set so far.</summary>
    internal string? LabelText { get; private set; }

    /// <summary>Sets the fill.</summary>
    /// <param name="color">The color.</param>
    /// <returns>This builder.</returns>
    public AreaBuilder Fill(Color color)
    {
        FillColor = color;
        return this;
    }

    /// <summary>Sets the outline.</summary>
    /// <param name="outline">The stroke in DIPs, or null for none. Without a color, it takes the layer's series color.</param>
    /// <returns>This builder.</returns>
    public AreaBuilder Outline(StrokeSpec? outline)
    {
        OutlineStyle = outline;
        return this;
    }

    /// <summary>Sets the legend's label.</summary>
    /// <param name="label">The label; null or empty leaves the layer out of the legend.</param>
    /// <returns>This builder.</returns>
    public AreaBuilder Label(string? label)
    {
        LabelText = label;
        return this;
    }

    /// <summary>Gets the column set so far to split the fill and the outline by (row G7c).</summary>
    internal ColumnRef? ColorByRef { get; private set; }

    /// <summary>Gets the column set so far to split the fill by (row G7c).</summary>
    internal ColumnRef? FillByRef { get; private set; }

    /// <summary>Splits the fill and the outline into a series a category, in the color scale's colors (design §4.1, row G7c).</summary>
    /// <param name="category">The categorical column of the plot's table.</param>
    /// <returns>This builder.</returns>
    public AreaBuilder ColorBy(CategoryRef category)
    {
        ColorByRef = category.ToColumnRef();
        return this;
    }

    /// <summary>Splits the fill only into a series a category, before <see cref="ColorBy"/> (design §4.1, row G7c).</summary>
    /// <param name="category">The categorical column of the plot's table.</param>
    /// <returns>This builder.</returns>
    public AreaBuilder FillBy(CategoryRef category)
    {
        FillByRef = category.ToColumnRef();
        return this;
    }

    /// <summary>Gets a value indicating whether the layer's x goes on the secondary x scale (row G6a).</summary>
    internal bool SecondaryXValue { get; private set; }

    /// <summary>Gets a value indicating whether the layer's y goes on the secondary y scale (row G6a).</summary>
    internal bool SecondaryYValue { get; private set; }

    /// <summary>Puts the layer's x on <see cref="PlotSpec.ScaleX2"/> (design §4.1, row G6a).</summary>
    /// <returns>This builder.</returns>
    public AreaBuilder SecondaryX()
    {
        SecondaryXValue = true;
        return this;
    }

    /// <summary>Puts the layer's y on <see cref="PlotSpec.ScaleY2"/> (design §4.1, row G6a).</summary>
    /// <returns>This builder.</returns>
    public AreaBuilder SecondaryY()
    {
        SecondaryYValue = true;
        return this;
    }
}

/// <summary>Sets the fill and the label of a bar or a rect layer (design §4.1).</summary>
public sealed class FillBuilder
{
    internal FillBuilder() { }

    /// <summary>Gets the position set so far: null for the geom's default (row G5a).</summary>
    internal PositionSpec? PositionValue { get; private set; }

    /// <summary>Sets how the layer places its elements against each other (design §4.1, row G5a): a stack, a fill, or a dodge of bars.</summary>
    /// <param name="position">The position, made with <see cref="HyperPlot.Position"/>. The compile checks it against the geom.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="position"/> is null.</exception>
    public FillBuilder Position(PositionSpec position)
    {
        ArgumentNullException.ThrowIfNull(position);
        PositionValue = position;
        return this;
    }

    /// <summary>Gets the fill set so far: null for the layer's series color (design §4.1).</summary>
    internal Color? FillColor { get; private set; }

    /// <summary>Gets the label set so far.</summary>
    internal string? LabelText { get; private set; }

    /// <summary>Sets the fill.</summary>
    /// <param name="color">The color.</param>
    /// <returns>This builder.</returns>
    public FillBuilder Fill(Color color)
    {
        FillColor = color;
        return this;
    }

    /// <summary>Sets the legend's label.</summary>
    /// <param name="label">The label; null or empty leaves the layer out of the legend.</param>
    /// <returns>This builder.</returns>
    public FillBuilder Label(string? label)
    {
        LabelText = label;
        return this;
    }

    /// <summary>Gets the column set so far to color the fill by (row G7c).</summary>
    internal ColumnRef? ColorByRef { get; private set; }

    /// <summary>Splits the layer into a series a category, in the color scale's colors (design §4.1, row G7c).</summary>
    /// <param name="category">The categorical column of the plot's table.</param>
    /// <returns>This builder.</returns>
    public FillBuilder ColorBy(CategoryRef category)
    {
        ColorByRef = category.ToColumnRef();
        return this;
    }

    /// <summary>
    /// Colors each bar or rect by a number, through a sequential or a diverging color scale (design §4.1, row G7c). More
    /// than 131,072 in view, or fewer that take longer to draw than a frame has, are drawn as a density in the color of their
    /// mean (rows R3e3 and R3e5, <see cref="Draw"/>).
    /// </summary>
    /// <typeparam name="T">The element type of the column.</typeparam>
    /// <param name="values">The numeric column of the plot's table, as long as the layer's elements.</param>
    /// <returns>This builder.</returns>
    public FillBuilder ColorBy<T>(ColumnRef<T> values)
        where T : unmanaged, INumber<T>
    {
        ColorByRef = values;
        return this;
    }

    /// <summary>Gets the way of drawing set so far (row R3e3).</summary>
    internal ElementDraw DrawValue { get; private set; } = ElementDraw.Auto;

    /// <summary>
    /// Sets how the layer draws more than 131,072 rects or bars (design §5.5.3, row R3e3): each one, a density, or by the ones in
    /// view, the default.
    /// </summary>
    /// <param name="draw">The way of drawing.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="draw"/> is not a named value.</exception>
    /// <remarks>Bars read it only when a number colors them: bars in one color are drawn a pixel column at a time.</remarks>
    public FillBuilder Draw(ElementDraw draw)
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
    public FillBuilder SecondaryX()
    {
        SecondaryXValue = true;
        return this;
    }

    /// <summary>Puts the layer's y on <see cref="PlotSpec.ScaleY2"/> (design §4.1, row G6a).</summary>
    /// <returns>This builder.</returns>
    public FillBuilder SecondaryY()
    {
        SecondaryYValue = true;
        return this;
    }
}
