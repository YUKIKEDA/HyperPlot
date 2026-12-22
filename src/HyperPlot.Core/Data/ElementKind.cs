namespace HyperPlot;

/// <summary>What the four edges of an element of an <see cref="ElementIndex"/> are.</summary>
internal enum ElementKind
{
    /// <summary>A rectangle: the edges are its sides, the two of an axis in either order. A bar is one.</summary>
    Rect,

    /// <summary>A segment from (x0, y0) to (x1, y1).</summary>
    Segment,
}
