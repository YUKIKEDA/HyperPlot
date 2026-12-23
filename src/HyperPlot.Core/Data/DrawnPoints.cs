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

    // The points' codes, in whose order the copy is, and the radii of the sizes in physical pixels (row R3d2).
    private readonly PointEncodingSnapshot? _codes;
    private readonly double _least;
    private readonly double _greatest;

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

    /// <summary>Initializes a new instance of the <see cref="DrawnPoints"/> struct of points with a color or a size of their own (row R3d2).</summary>
    /// <param name="drawn">The points of the copy drawn at the layer's step.</param>
    /// <param name="codes">The points' codes, which the caller borrows: a point of no color or no size is not drawn.</param>
    /// <param name="least">The radius of the least size, in physical pixels.</param>
    /// <param name="greatest">The radius of the greatest size.</param>
    public DrawnPoints(in DrawnPoints drawn, PointEncodingSnapshot codes, double least, double greatest)
    {
        this = drawn;
        (_codes, _least, _greatest) = (codes, least, greatest);
    }

    /// <summary>Gets a value indicating whether some points may not be drawn: the step is above 0, or the points have codes.</summary>
    public bool Thins => _step > 0 || _codes is not null;

    /// <summary>Gets a value indicating whether the points have a size of their own.</summary>
    public bool Sized => _greatest > _least;

    /// <summary>
    /// Returns how much less than the greatest the radius of a drawn point is: 0 where every point has one size, which is
    /// then the greatest.
    /// </summary>
    public double Shortfall(long position) => Sized ? _greatest - PointCode.DiameterOf(_codes!.Read(position, 1)[0], _least, _greatest) : 0;

    /// <summary>Returns whether the point at a position of the copy is drawn.</summary>
    public bool Draws(long position)
    {
        if (_codes is not null && !PointCode.IsDrawn(_codes.Read(position, 1)[0]))
        {
            return false;
        }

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
    /// <param name="first">The first position.</param>
    /// <param name="end">The end.</param>
    /// <param name="most">The greatest shortfall of the radius (<see cref="Shortfall"/>) to take.</param>
    public long First(long first, long end, double most = double.PositiveInfinity)
    {
        for (var position = first; position < end; position++)
        {
            if (Draws(position) && (!Sized || Shortfall(position) <= most))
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
