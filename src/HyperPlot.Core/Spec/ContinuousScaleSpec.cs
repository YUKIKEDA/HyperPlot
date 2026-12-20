namespace HyperPlot;

/// <summary>
/// The base of the continuous position scales of row G2 (design §4.1, §4.2): linear, log, symlog, pow, time, and a user's
/// <see cref="IScale"/>. Every one can reverse its mapping and clamp values to its domain.
/// </summary>
public abstract record ContinuousScaleSpec : ScaleSpec
{
    /// <summary>Initializes a new instance of the <see cref="ContinuousScaleSpec"/> class with a new <see cref="SpecNode.Id"/>.</summary>
    private protected ContinuousScaleSpec() { }

    /// <summary>Gets a value indicating whether the mapping runs the other way: x from right to left, y from top to bottom.</summary>
    public bool Reverse { get; init; }

    /// <summary>
    /// Gets a value indicating whether values outside the domain are drawn at its nearer end, so that a line runs along the
    /// edge; otherwise the line goes on past the edge and the target cuts it.
    /// </summary>
    public bool Clamp { get; init; }

    /// <summary>Gets the axis title; null or empty for none (design §4.6).</summary>
    public string? Title { get; init; }

    /// <summary>
    /// Gets a value indicating whether a learned domain is widened to the outer ticks, so that the axis starts and ends on a
    /// tick (design §4.6). A given domain is kept as it is. False by default.
    /// </summary>
    public bool Nice { get; init; }

    /// <summary>
    /// Gets the side of the panel the scale's axis lies on (row G6a): <see cref="AxisSide.Bottom"/> or <see cref="AxisSide.Top"/>
    /// for x, <see cref="AxisSide.Left"/> or <see cref="AxisSide.Right"/> for y; null for the default, the bottom and the left
    /// for a primary scale and the side opposite its primary for a secondary one.
    /// </summary>
    public AxisSide? Side { get; init; }

    /// <summary>
    /// Gets an axis on the side opposite this primary scale's that shows a transform of its values (row G6a), or null for
    /// none. A time scale takes none.
    /// </summary>
    public SecondaryAxisSpec? SecondaryAxis { get; init; }

    /// <summary>Gets the tick format of a numeric scale, or null for the default; a time scale's is <see cref="TimeScaleSpec.TickFormat"/>.</summary>
    internal abstract TickFormatter? NumericFormat { get; }

    /// <summary>Gets a value indicating whether a learned domain is widened to hold 0 (design §4.2). Linear, symlog, and pow.</summary>
    internal abstract bool ZeroOption { get; }

    /// <summary>Gets the domain given in data units, or null; a time scale's is in <see cref="TimeScaleSpec.Domain"/>.</summary>
    internal abstract (double Min, double Max)? GivenDomain { get; }

    /// <summary>Returns the transform to the scale space, or null for a scale that maps data units linearly (linear, time).</summary>
    internal abstract IScale? CreateTransform();

    /// <summary>Throws unless a domain set with <c>with</c> meets the conditions of the kind's <c>WithDomain</c> (design §4.8).</summary>
    internal abstract void CheckGivenDomain();

    /// <summary>Throws unless a domain is finite with its min below its max and a finite width (design §4.8 "範囲の幅").</summary>
    private protected static void CheckRange(double min, double max)
    {
        if (!double.IsFinite(min) || !double.IsFinite(max) || !(min < max))
        {
            throw new ArgumentException($"A domain is finite with its min below its max; [{min}, {max}] is not.");
        }

        if (!ScaleRange.IsFiniteWidth(min, max))
        {
            throw new ArgumentException($"A domain has a width max - min that is a finite double; [{min}, {max}] does not.");
        }
    }

    /// <summary>Throws unless both ends of a domain map to finite values of the scale space, a finite width apart (design §4.2, §4.8).</summary>
    private protected static void CheckMapped(IScale transform, double min, double max)
    {
        CheckRange(min, max);
        Span<double> ends = [min, max];
        Span<double> mapped = stackalloc double[2];
        transform.Forward(ends, mapped);
        if (!double.IsFinite(mapped[0]) || !double.IsFinite(mapped[1]))
        {
            throw new ArgumentException($"The domain [{min}, {max}] maps to [{mapped[0]}, {mapped[1]}], whose ends are not both finite.");
        }

        if (!ScaleRange.IsFiniteWidth(mapped[0], mapped[1]))
        {
            throw new ArgumentException(
                $"The domain [{min}, {max}] maps to [{mapped[0]}, {mapped[1]}], whose width is not a finite double (design §4.8)."
            );
        }
    }
}
