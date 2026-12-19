namespace HyperPlot;

/// <summary>
/// A range of the scale space as an integer origin and two <see cref="double"/> differences from it (design §3.6): a domain
/// of the compile (§4.8) and, from row I1, a view (§6.2). The one place that picks and moves the origin.
/// </summary>
/// <param name="Origin">The origin, an integer in the column's unit.</param>
/// <param name="Lower">The lower end, as a difference from <see cref="Origin"/>.</param>
/// <param name="Upper">The upper end, as a difference from <see cref="Origin"/>.</param>
internal readonly record struct ScaleRange(long Origin, double Lower, double Upper)
{
    private const double TwoToThe64 = 18446744073709551616.0;

    /// <summary>Gets the range that no domain equals: its ends are NaN.</summary>
    public static ScaleRange None => new(0, double.NaN, double.NaN);

    /// <summary>
    /// Gets a value indicating whether the width <see cref="Upper"/> − <see cref="Lower"/> is a finite double, as every domain
    /// and view range keeps (design §4.8 "範囲の幅").
    /// </summary>
    public bool HasFiniteWidth => IsFiniteWidth(Lower, Upper);

    /// <summary>
    /// Returns a difference moved by a share of the width, <paramref name="end"/> + <paramref name="share"/> · (Upper −
    /// Lower), finite whenever the value it stands for is (design §4.8 "範囲の幅"). A share past 1, as of a pixel outside the
    /// panel or a pan of more than the view, can overflow the product of a width near <see cref="double.MaxValue"/> though
    /// the sum fits; then the sum is taken in halves, which give the same double. Infinite only for a value past double.
    /// </summary>
    /// <param name="end">The difference moved: an end, or any difference from the origin.</param>
    /// <param name="share">The share of the width it moves by.</param>
    /// <returns>The difference moved.</returns>
    public double Moved(double end, double share)
    {
        var moved = end + (share * (Upper - Lower));
        return double.IsFinite(moved) ? moved : 2 * ((end / 2) + (share * ((Upper / 2) - (Lower / 2))));
    }

    /// <summary>
    /// Returns a difference's share of the range, (d − Lower) / (Upper − Lower): 0 at the low end, 1 at the high end, finite
    /// whenever it is a double (design §4.8 "範囲の幅"). A point outside the range by more than double.MaxValue overflows
    /// d − Lower; then both are halved, the half difference divided by the width, and the share doubled. Doubling the half
    /// difference before the division would overflow again. Without overflow the share is the same double as the plain form.
    /// </summary>
    /// <param name="difference">The difference from the origin.</param>
    /// <returns>The share.</returns>
    public double Share(double difference) => ShareOf(difference, Lower, Upper - Lower);

    /// <summary>Returns (d − lower) / width, or with halves when d − lower overflows, as <see cref="Share"/> does.</summary>
    /// <param name="difference">The difference from the origin.</param>
    /// <param name="lower">The range's lower difference.</param>
    /// <param name="width">The range's width, a finite double.</param>
    /// <returns>The share.</returns>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static double ShareOf(double difference, double lower, double width)
    {
        var apart = difference - lower;
        return double.IsFinite(apart) ? apart / width : ((difference / 2) - (lower / 2)) / width * 2;
    }

    /// <summary>
    /// Returns whether the width from one end to another is a finite double (design §4.8 "範囲の幅"): the one check of a range's
    /// width, which every entry of a domain or a view range calls. Ends that are finite can still be too far apart, as
    /// <see cref="double.MinValue"/> and <see cref="double.MaxValue"/> are.
    /// </summary>
    /// <param name="lower">The lower end.</param>
    /// <param name="upper">The upper end.</param>
    /// <returns>Whether <paramref name="upper"/> − <paramref name="lower"/> is finite; false when an end is NaN or infinite.</returns>
    public static bool IsFiniteWidth(double lower, double upper) => double.IsFinite(upper - lower);

    /// <summary>Returns the range of two values given as doubles, anchored (design §3.6).</summary>
    /// <param name="min">The lower end.</param>
    /// <param name="max">The upper end.</param>
    /// <returns>The range.</returns>
    public static ScaleRange FromDouble(double min, double max) => new ScaleRange(0, min, max).Anchor();

    /// <summary>Returns the range of two integers: the origin is <paramref name="min"/>, and the differences are exact before one rounding.</summary>
    /// <param name="min">The lower end.</param>
    /// <param name="max">The upper end.</param>
    /// <returns>The range.</returns>
    public static ScaleRange FromInteger(long min, long max) => new(min, 0, ScaleSpace.Difference(max, min));

    /// <summary>
    /// Moves the origin to the floor of the lower end, so that the lower difference lies in [0, 1) (design §3.6). An origin
    /// past the range of <see cref="long"/> is clamped to it. The rounding this brings is bounded in §3.6.
    /// </summary>
    /// <returns>The range with its origin moved.</returns>
    public ScaleRange Anchor()
    {
        // The ends are finite: a learned domain with an infinite end throws, and WithDomain checks its ends (design §4.2). An
        // origin clamped to long leaves the lower difference outside [0, 1), and a second anchoring keeps it (design §3.6).
        var shift = Math.Floor(Lower);

        // A shift of 2^64 or more moves any origin past the range of long; a smaller one is exact in Int128.
        var target =
            shift >= TwoToThe64 ? Int128.MaxValue
            : shift <= -TwoToThe64 ? Int128.MinValue
            : Origin + (Int128)shift;
        var origin = (long)Int128.Clamp(target, long.MinValue, long.MaxValue);
        var moved = (double)((Int128)origin - Origin);
        return new ScaleRange(origin, Lower - moved, Upper - moved);
    }
}
