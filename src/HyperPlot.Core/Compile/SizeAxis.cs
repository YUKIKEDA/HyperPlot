namespace HyperPlot;

/// <summary>
/// The map of a size scale from its space to the squares of the diameters (design §4.2 "行 R3f の大きさと形のスケール"): the
/// area is linear from the domain's low end to its high end, and a value outside takes the end's size.
/// </summary>
/// <param name="Low">The low end of the domain.</param>
/// <param name="High">The high end of the domain.</param>
/// <param name="Least">The diameter at the low end, in DIPs.</param>
/// <param name="Greatest">The diameter at the high end, in DIPs.</param>
internal readonly record struct SizeAxis(double Low, double High, double Least, double Greatest)
{
    /// <summary>Returns the square of the diameter of a value of the scale's space, in DIPs squared.</summary>
    /// <param name="s">The value: finite.</param>
    /// <returns>The square.</returns>
    public double SquareAt(double s)
    {
        // A domain of no width has no low and high: every value takes the middle size.
        var t = High > Low ? Math.Clamp((s - Low) / (High - Low), 0, 1) : 0.5;
        var least = Least * Least;
        return least + (t * ((Greatest * Greatest) - least));
    }
}
