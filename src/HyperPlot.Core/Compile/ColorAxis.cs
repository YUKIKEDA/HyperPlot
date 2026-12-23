namespace HyperPlot;

/// <summary>
/// The map of a color scale from its space to positions from 0 to 1, before the inner scale's Reverse (design §4.2): the one
/// formula of the colors on the CPU and of the color numbers of a layer's points.
/// </summary>
/// <param name="Low">The low end of the domain.</param>
/// <param name="High">The high end of the domain.</param>
/// <param name="Middle">The middle of a diverging scale, or <see langword="null"/> for a sequential one.</param>
internal readonly record struct ColorAxis(double Low, double High, double? Middle)
{
    /// <summary>Returns the position of a value of the scale's space.</summary>
    /// <param name="s">The value: finite.</param>
    /// <returns>The position: below 0 or above 1 outside the domain, and NaN at the one value of a domain without a width.</returns>
    public double Position(double s) =>
        Middle is { } middle
            ? (s <= middle ? 0.5 * (s - Low) / (middle - Low) : 0.5 + (0.5 * (s - middle) / (High - middle)))
            : (s - Low) / (High - Low);
}
