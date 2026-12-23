namespace HyperPlot.Interaction;

/// <summary>
/// Fits the y range to the rows the x range shows (design §6.2, row I1a): each proposal's y becomes the least and the
/// greatest y of the lines, steps, and areas between its x ends, read from their pyramids in O(log n). A proposal over x
/// with no such row, or a plot whose x has a transform, keeps its y. Rows of one value show half a unit of the scale's space on
/// each side of it. Layers on a secondary scale do not count. Not on by default: add it to <see cref="PlotEngine.Constraints"/>.
/// </summary>
/// <remarks>
/// A y with no view fits the rows of the x drawn in each frame (design §6.2 "追従", row C4b), widened by nice and zero as its
/// scale says: the latest range x follows (<see cref="XFollow"/>), or the view x has. Over a table that grows, an operation gives
/// such a y no view, so that it goes on fitting the rows that come; a move of y alone then changes nothing. A y with a domain
/// given keeps that domain. The panels of a facet and a plot in polar coordinates or in three dimensions are not fitted: their y with no view shows the
/// range of all the rows, and a facet's panel keeps the y of every proposal.
/// </remarks>
/// <param name="engine">The engine whose plot it reads.</param>
public sealed class AutoRangeY(PlotEngine engine) : IViewConstraint
{
    private readonly PlotEngine _engine = engine ?? throw new ArgumentNullException(nameof(engine));

    /// <inheritdoc />
    public bool Constrain(ViewProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (proposal.TryGet2D(out var x, out _) && _engine.TryVisibleY(proposal.Panel, x, out var y))
        {
            proposal.Set2D(x, y);
        }

        return true;
    }
}
