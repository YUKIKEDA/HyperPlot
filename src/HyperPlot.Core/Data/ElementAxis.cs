using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HyperPlot;

/// <summary>
/// The map of one axis of an <see cref="ElementIndex"/> from a difference from the range's origin to a share of the range
/// (design §3.4 "要素の索引"). It never decreases, so that shares compared stand for the values compared.
/// </summary>
internal readonly struct ElementAxis
{
    private readonly double _scale;
    private readonly double _low;
    private readonly double _inverse;

    /// <summary>Initializes a new instance of the <see cref="ElementAxis"/> struct.</summary>
    /// <param name="range">The range: finite ends, the lower no greater than the upper.</param>
    public ElementAxis(ScaleRange range)
    {
        Range = range;

        // Ends whose difference is not a double are halved first, as SpatialAxis does.
        _scale = ScaleRange.IsFiniteWidth(range.Lower, range.Upper) ? 1 : 0.5;
        _low = range.Lower * _scale;
        var width = (range.Upper * _scale) - _low;

        // One value: its share is 0, and an end of a view on either side of it keeps its side. A width whose inverse is not
        // a double takes the greatest double, and its shares stay below 1.
        _inverse = width > 0 ? Math.Min(1 / width, double.MaxValue) : 1;
    }

    /// <summary>Gets the range, whose origin the differences are from.</summary>
    public ScaleRange Range { get; }

    /// <summary>Returns the share of a difference: 0 at the lower end, and 1, to a rounding, at the upper end.</summary>
    /// <param name="difference">The difference from the range's origin.</param>
    /// <returns>The share. Infinite for an infinite difference.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double ShareOf(double difference) => ((difference * _scale) - _low) * _inverse;

    /// <summary>Turns differences into their shares, each the same double as <see cref="ShareOf"/>.</summary>
    /// <param name="values">The differences, which the shares replace.</param>
    public void ToShares(Span<double> values)
    {
        var i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            var (scale, low, inverse) = (Vector128.Create(_scale), Vector128.Create(_low), Vector128.Create(_inverse));
            foreach (ref var part in MemoryMarshal.Cast<double, Vector128<double>>(values))
            {
                part = ((part * scale) - low) * inverse;
            }

            i = values.Length - (values.Length % Vector128<double>.Count);
        }

        for (; i < values.Length; i++)
        {
            values[i] = ShareOf(values[i]);
        }
    }

    /// <summary>
    /// Returns the ends of a view as shares. An end at or past the range's end is infinite: every element lies inside it, and
    /// a cell at the range's end does not count as crossing it.
    /// </summary>
    /// <param name="low">The view's lower end, as a difference.</param>
    /// <param name="high">The view's upper end.</param>
    /// <returns>The shares.</returns>
    public (double Low, double High) SharesOf(double low, double high) =>
        (low <= Range.Lower ? double.NegativeInfinity : ShareOf(low), high >= Range.Upper ? double.PositiveInfinity : ShareOf(high));

    /// <summary>Returns the share of a length.</summary>
    /// <param name="length">The length, as a difference.</param>
    /// <returns>The share.</returns>
    public double LengthOf(double length) => length * _scale * _inverse;
}
