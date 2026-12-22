namespace HyperPlot;

/// <summary>
/// The test of one element against a view (design §3.4 "要素の索引"): whether the element and the view, both with their
/// edges, have a point in common. It takes differences from the origins of the snapshot's ranges, as the view does.
/// </summary>
internal static class ElementHit
{
    /// <summary>Tests an element.</summary>
    /// <param name="kind">What the edges are.</param>
    /// <param name="x0">The first edge on x.</param>
    /// <param name="y0">The first edge on y.</param>
    /// <param name="x1">The second edge on x.</param>
    /// <param name="y1">The second edge on y.</param>
    /// <param name="view">The view. An end may be infinite.</param>
    /// <returns>Whether the element has a point in the view.</returns>
    public static bool Test(ElementKind kind, double x0, double y0, double x1, double y1, in SpatialRect view)
    {
        var (left, right) = x0 < x1 ? (x0, x1) : (x1, x0);
        var (low, high) = y0 < y1 ? (y0, y1) : (y1, y0);
        if (right < view.XMin || left > view.XMax || high < view.YMin || low > view.YMax)
        {
            return false;
        }

        return kind == ElementKind.Rect || Crosses(x0, y0, x1, y1, view, left, right, low, high);
    }

    // Whether a segment whose box touches the view touches it too. The view is first cut to the segment's box, which holds
    // every point the two can share, so an infinite end of the view is gone. The segment misses the cut view only when all
    // of its corners lie strictly on one side of the segment's line, and the two corners across the line's slope are the
    // farthest on either side. No division: a segment that ends on the view's edge gives 0 and is a hit.
    private static bool Crosses(double x0, double y0, double x1, double y1, in SpatialRect view, double left, double right, double low, double high)
    {
        left = Math.Max(left, view.XMin);
        right = Math.Min(right, view.XMax);
        low = Math.Max(low, view.YMin);
        high = Math.Min(high, view.YMax);
        var dx = x1 - x0;
        var dy = y1 - y0;
        var (atLeft, atRight) = dx > 0 == dy > 0 ? (high, low) : (low, high);
        var a = (dx * (atLeft - y0)) - (dy * (left - x0));
        var b = (dx * (atRight - y0)) - (dy * (right - x0));

        // Products past the range of double make NaN, which counts as a hit: a miss is only answered when it is sure.
        return !((a > 0 && b > 0) || (a < 0 && b < 0));
    }
}
