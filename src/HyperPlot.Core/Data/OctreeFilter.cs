using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HyperPlot;

/// <summary>
/// Tells of four points of a node at a time which may lie within some pixels of a pixel (design §13.3 "レイのヒットテストの探し方"):
/// it works in <see cref="float"/> with a slack for the rounding, so that it lets through every point that does, and the
/// caller tests what it lets through in <see cref="double"/>. So the answer is that of a test of every point.
/// </summary>
internal readonly struct OctreeFilter
{
    /// <summary>The points of one call.</summary>
    public const int Points = 4;

    // The rounding of a sum of three products and a constant is below 2^-20 of the sum of their greatest sizes: the units,
    // the factors, the products, and the sums each round by 2^-24. The other half is for the comparison itself.
    private const double Rounding = 1.0 / (1 << 19);

    private readonly Vector128<float> _acrossX;
    private readonly Vector128<float> _acrossY;
    private readonly Vector128<float> _acrossZ;
    private readonly Vector128<float> _acrossConstant;
    private readonly Vector128<float> _downX;
    private readonly Vector128<float> _downY;
    private readonly Vector128<float> _downZ;
    private readonly Vector128<float> _downConstant;
    private readonly Vector128<float> _wX;
    private readonly Vector128<float> _wY;
    private readonly Vector128<float> _wZ;
    private readonly Vector128<float> _wConstant;
    private readonly double _slack;
    private readonly double _slackOfRadius;

    /// <summary>Initializes a new instance of the <see cref="OctreeFilter"/> struct.</summary>
    /// <param name="across">The pixels to the right of the pixel times w, as a function of the units of a position.</param>
    /// <param name="down">The pixels below it times w.</param>
    /// <param name="w">The homogeneous coordinate.</param>
    public OctreeFilter(in OctreeFrame.Linear across, in OctreeFrame.Linear down, in OctreeFrame.Linear w)
    {
        _acrossX = Vector128.Create((float)across.X);
        _acrossY = Vector128.Create((float)across.Y);
        _acrossZ = Vector128.Create((float)across.Z);
        _acrossConstant = Vector128.Create((float)across.Constant);
        _downX = Vector128.Create((float)down.X);
        _downY = Vector128.Create((float)down.Y);
        _downZ = Vector128.Create((float)down.Z);
        _downConstant = Vector128.Create((float)down.Constant);
        _wX = Vector128.Create((float)w.X);
        _wY = Vector128.Create((float)w.Y);
        _wZ = Vector128.Create((float)w.Z);
        _wConstant = Vector128.Create((float)w.Constant);
        _slack = (Size(across) + Size(down)) * Rounding;
        _slackOfRadius = Size(w) * Rounding;
    }

    /// <summary>Returns the slack of the comparisons with a radius, in pixels times w.</summary>
    /// <param name="radius">The radius, in pixels.</param>
    /// <returns>The slack.</returns>
    public Vector128<float> SlackOf(double radius) => Vector128.Create((float)(_slack + (radius * _slackOfRadius)));

    /// <summary>Returns which of four points may lie within a radius of the pixel.</summary>
    /// <param name="positions">Four positions, or more, of which the first four count.</param>
    /// <param name="radius">The radius, in pixels.</param>
    /// <param name="slack">What <see cref="SlackOf"/> returned for it.</param>
    /// <returns>Bit i for the point i. A NaN, from numbers past those of a <see cref="float"/>, sets the bit.</returns>
    public uint Near(ReadOnlySpan<OctreePosition> positions, Vector128<float> radius, Vector128<float> slack)
    {
        // x0 y0 z0 x1 | y1 z1 x2 y2 | z2 x3 y3 z3. An index past the vector gives 0.
        var units = MemoryMarshal.Cast<OctreePosition, int>(positions[..Points]);
        var first = Vector128.Create(units[..4]);
        var second = Vector128.Create(units.Slice(4, 4));
        var third = Vector128.Create(units.Slice(8, 4));
        var x = Vector128.ConvertToSingle(
            Vector128.Shuffle(first, Vector128.Create(0, 3, 4, 4))
                | Vector128.Shuffle(second, Vector128.Create(4, 4, 2, 4))
                | Vector128.Shuffle(third, Vector128.Create(4, 4, 4, 1))
        );
        var y = Vector128.ConvertToSingle(
            Vector128.Shuffle(first, Vector128.Create(1, 4, 4, 4))
                | Vector128.Shuffle(second, Vector128.Create(4, 0, 3, 4))
                | Vector128.Shuffle(third, Vector128.Create(4, 4, 4, 2))
        );
        var z = Vector128.ConvertToSingle(
            Vector128.Shuffle(first, Vector128.Create(2, 4, 4, 4))
                | Vector128.Shuffle(second, Vector128.Create(4, 1, 4, 4))
                | Vector128.Shuffle(third, Vector128.Create(4, 4, 0, 3))
        );
        var across = (x * _acrossX) + (y * _acrossY) + (z * _acrossZ) + _acrossConstant;
        var down = (x * _downX) + (y * _downY) + (z * _downZ) + _downConstant;
        var limit = (((x * _wX) + (y * _wY) + (z * _wZ) + _wConstant) * radius) + slack;
        var away = Vector128.GreaterThan(Vector128.Abs(across), limit) | Vector128.GreaterThan(Vector128.Abs(down), limit);
        return ~away.ExtractMostSignificantBits() & 0b1111;
    }

    // The greatest that the terms of a function add up to over the units of a node.
    private static double Size(in OctreeFrame.Linear function) =>
        ((Math.Abs(function.X) + Math.Abs(function.Y) + Math.Abs(function.Z)) * (1L << OctreePosition.UnitBits)) + Math.Abs(function.Constant);
}
