using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// The points of a snapshot's copy that a <see cref="PointDraw.Points"/> layer over the budget draws (design §5.5.2 "`Points`
/// と予算", §6.3 "間引いている `Points` の層"): of each block, the first points of its order on the GPU at the layer's step.
/// Point k of a block of n points on the GPU is the block's point k × <see cref="PointPages.Stride"/> modulo n in the copy's
/// order, so the point at j in the copy is drawn when j times the inverse of the stride modulo n is under the step's kept
/// points. The default draws every point.
/// </summary>
internal readonly struct DrawnPoints
{
    private readonly long _count;
    private readonly int _block;
    private readonly int _step;
    private readonly int _perHalving;

    // The inverse of the stride modulo a whole block, and that block's kept points: every block but a copy's last.
    private readonly long _inverse;
    private readonly int _kept;

    /// <summary>Initializes a new instance of the <see cref="DrawnPoints"/> struct.</summary>
    /// <param name="count">The points of the copy.</param>
    /// <param name="block">The points of a block (<see cref="PointPages.BlockPoints"/>).</param>
    /// <param name="step">The layer's step, 0 for every point, up to <see cref="PointPages.LeastStep"/>.</param>
    /// <param name="perHalving">The steps a halving (<see cref="ResidencyCache.StepsPerHalving"/>).</param>
    public DrawnPoints(long count, int block, int step, int perHalving)
    {
        (_count, _block, _step, _perHalving) = (count, block, step, perHalving);
        _inverse = step > 0 ? Inverse(block) : 0;
        _kept = PointPages.Kept(block, step, perHalving);
    }

    /// <summary>Gets a value indicating whether some points are not drawn: the step is above 0.</summary>
    public bool Thins => _step > 0;

    /// <summary>Returns whether the point at a position of the copy is drawn.</summary>
    public bool Draws(long position)
    {
        if (_step == 0)
        {
            return true;
        }

        // The block of the position in its page: a block's size divides a page's, so only a copy's last block is shorter.
        var page = position / PointPages.PagePoints;
        var at = (int)(position - (page * PointPages.PagePoints));
        var points = (int)Math.Min(PointPages.PagePoints, _count - (page * PointPages.PagePoints));
        var start = at / _block * _block;
        var length = Math.Min(_block, points - start);
        var (kept, inverse) = length == _block ? (_kept, _inverse) : (PointPages.Kept(length, _step, _perHalving), Inverse(length));
        return kept >= length || (kept > 0 && (((at - start) * inverse) % length) < kept);
    }

    /// <summary>Returns the first position from a first one up to an end, the end excluded, whose point is drawn; −1 for none.</summary>
    public long First(long first, long end)
    {
        for (var position = first; position < end; position++)
        {
            if (Draws(position))
            {
                return position;
            }
        }

        return -1;
    }

    // The inverse of the stride modulo a block's points, by the extended algorithm of Euclid: the stride is a prime above
    // every block's points, so the two have no common factor.
    private static long Inverse(int length)
    {
        if (length <= 1)
        {
            return 0;
        }

        var (r0, r1) = ((long)length, (long)PointPages.Stride % length);
        var (t0, t1) = (0L, 1L);
        while (r1 != 0)
        {
            var q = r0 / r1;
            (r0, r1) = (r1, r0 - (q * r1));
            (t0, t1) = (t1, t0 - (q * t1));
        }

        return t0 < 0 ? t0 + length : t0;
    }
}
