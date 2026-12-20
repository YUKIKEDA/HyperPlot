using HyperPlot.Interaction;
using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>
/// The raw points a clamping axis draws at the view's edges, in the count and the predicted time of an Auto point layer
/// (design §5.5.2 "クランプする軸" "数え方" "端の山", §10 R3b3 row, Issue #712).
/// </summary>
[Collection("Large data")]
public sealed class ClampPileTests
{
    private const int Count = 200_000;
    private const double Low = 30;
    private const double High = 60;

    /// <summary>
    /// The four counts of a part bound the reference that sorts the points one by one: the view's points, the edge piles,
    /// and the corner piles, on every axis that clamps, over uniform points and over points that pile at one corner.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 seeded points: uniform over [0, 100)², or half of them a normal blob of σ 2 around (90, 90) and half
    ///   uniform. An Auto layer at 1 DIP whose view is [30, 60]², clamping no axis, x, y, or both; an engine of 640 × 360
    ///   that waits for its indexes, over an index of leaves of 16 points.
    ///
    /// Steps:
    /// - Draw the layer, and draw it again with no axis clamping.
    /// - Sort the points: in the view, outside on x alone, outside on y alone, outside on both.
    ///
    /// Expected:
    /// - The count of the view is no less than the points in it, at most 2 % of the points more, and the same as the
    ///   count of the layer that clamps no axis.
    /// - The edge piles are no less than the points outside on a clamping axis alone, at most 5 % of the points more; 0
    ///   when no axis clamps.
    /// - The corner piles are no less than the points outside on both axes, at most 5 % of the points more, when both
    ///   axes clamp; 0 otherwise.
    /// - The count is the snapshot's points when both axes clamp, the view's and the edge piles' otherwise.
    /// - The switch's counts are the part's.
    /// </remarks>
    [Theory]
    [InlineData("none", false)]
    [InlineData("x", false)]
    [InlineData("y", false)]
    [InlineData("both", false)]
    [InlineData("x", true)]
    [InlineData("y", true)]
    [InlineData("both", true)]
    public void Count_OnTheAxesThatClamp_BoundsThePointsSortedOneByOne(string clamp, bool corner)
    {
        var (xs, ys) = Points(corner, seed: 712);
        using var scene = new Scene(xs, ys);
        var (clampX, clampY) = (clamp is "x" or "both", clamp is "y" or "both");
        var part = scene.Draw(1, clampX, clampY);
        var (inView, edge, cornerPile, drawn) = (part.ScannedInView, part.ScannedEdge, part.ScannedCorner, part.ScannedCount);
        var counts = part.Switch.LastCounts;
        var free = scene.Draw(1, false, false).ScannedCount;
        var (inside, alongX, alongY, both) = Sort(xs, ys);
        var edgeReference = (clampX ? alongX : 0) + (clampY ? alongY : 0);

        Assert.InRange(inView, inside, inside + (0.02 * Count));
        Assert.Equal(free, inView);
        Assert.InRange(edge, edgeReference, edgeReference + (0.05 * Count));
        if (clampX && clampY)
        {
            Assert.InRange(cornerPile, both, both + (0.05 * Count));
            Assert.Equal(Count, drawn);
        }
        else
        {
            Assert.Equal(0, cornerPile);
            Assert.Equal(inView + edge, drawn);
        }

        Assert.Equal((inView, cornerPile, edge), counts);
    }

    /// <summary>
    /// A band whose view's end lies past the data's on its side is not counted: a view panned past the data's left end
    /// has the right band's points alone as its edge piles (design §5.5.2 "クランプする軸" "数え方").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 seeded points uniform over [0, 100)²; an Auto layer at 1 DIP clamping x alone, whose view is x in
    ///   [−10, 50] and y in [0, 100].
    ///
    /// Steps:
    /// - Draw the layer.
    ///
    /// Expected:
    /// - The edge piles are no less than the points right of 50 and at most 1 % of the points more.
    /// </remarks>
    [Fact]
    public void Count_ViewPastTheDatasEnd_CountsTheOtherBandAlone()
    {
        var (xs, ys) = Points(corner: false, seed: 713);
        using var scene = new Scene(xs, ys);
        var part = scene.Draw(1, true, false, (-10, 50), (0, 100));
        var right = xs.Count(x => x > 50);
        Assert.InRange(part.ScannedEdge, right, right + (0.01 * Count));
    }

    /// <summary>
    /// A band's level is the deepest at which its long edges cut no more cells than the view's pixels along them, and no
    /// deeper than the view's (design §5.5.2 "クランプする軸" "数え方"): the example of a 100 × zoom, a view a 1e-4 of the
    /// data's range, and bands of every length.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A root extent of 1; views of 1,920 and 640 pixels; band lengths from 1e-6 to 2.
    ///
    /// Steps:
    /// - Take the level of a band 0.495 of the range long beside a view 0.01 of it wide, of one 0.5 long beside a view 1e-4
    ///   wide, and of every length beside views of levels 0 to 32.
    ///
    /// Expected:
    /// - 11 for the example, and 11 for the view 1e-4 wide.
    /// - For every band: no deeper than the view's level, its long edge cuts no more cells than the view's pixels, and one
    ///   level deeper would cut more unless the level is the view's. A band past the pixels' length is level 0.
    /// </remarks>
    [Fact]
    public void BandLevel_IsTheDeepestWithinTheViewsPixels()
    {
        Assert.Equal(18, DensityMath.PixelLevel(1_920 / 0.01, 1_080 / 0.01));
        Assert.Equal(11, DensityMath.BandLevel(1_920, 1, 0.495, DensityMath.PixelLevel(1_920 / 0.01, 1_080 / 0.01)));
        Assert.Equal(11, DensityMath.BandLevel(1_920, 1, 0.5, DensityMath.PixelLevel(1_920 / 1e-4, 1_080 / 1e-4)));
        Assert.Equal(0, DensityMath.BandLevel(640, 1, 1_000, 10));
        foreach (var pixels in (double[])[1_920, 640])
        {
            for (var view = 0; view <= 32; view++)
            {
                for (var length = 1e-6; length <= 2; length *= 1.37)
                {
                    var level = DensityMath.BandLevel(pixels, 1, length, view);
                    Assert.InRange(level, 0, view);
                    Assert.True(length * Math.ScaleB(1.0, level) <= pixels, $"Level {level} over {length} at {pixels} px.");
                    Assert.True(level == view || length * Math.ScaleB(1.0, level + 1) > pixels, $"Level {level} over {length} at {pixels} px.");
                }
            }
        }
    }

    /// <summary>
    /// The predicted time takes the corner and edge piles as their own terms, and the overlap term the view's points alone
    /// (design §5.5.2 "予測時間" "端の山"); a layer that no axis clamps keeps the formula of row R3b2.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 4e6 points drawn, 1e6 of them in the view, 2e6 at the corners and 1e6 along the edges; 6 px; ρ of 30.
    ///
    /// Steps:
    /// - Compute the terms, at ρ and at 4 ρ, and the terms with no pile.
    ///
    /// Expected:
    /// - 6.11 · 0.4 + 0.0690 · 0.1 · A · 30^0.37 + 41.17 · 0.2 + 0.2107 · 0.1 · A, A = 9π, to within 1e-12; not the value
    ///   with the overlap term on the 4e6 points.
    /// - At 4 ρ, only the overlap term is 4^0.37 times greater.
    /// - With no pile, the formula of row R3b2: 6.11 n + 0.0690 n A ρ^0.37.
    /// </remarks>
    [Fact]
    public void Terms_TakeThePilesAndTheOverlapOfTheViewAlone()
    {
        var area = Math.PI * 9;
        var overlap = 0.0690 * 0.1 * area * Math.Pow(30, 0.37);
        var expected = (6.11 * 0.4) + overlap + (41.17 * 0.2) + (0.2107 * 0.1 * area);
        Assert.Equal(expected, PredictedTime.Terms(4_000_000, 1_000_000, 2_000_000, 1_000_000, 6, 30), 1e-12);
        Assert.NotEqual(expected + (3 * overlap), PredictedTime.Terms(4_000_000, 1_000_000, 2_000_000, 1_000_000, 6, 30), 1e-6);
        Assert.Equal(expected + (overlap * (Math.Pow(4, 0.37) - 1)), PredictedTime.Terms(4_000_000, 1_000_000, 2_000_000, 1_000_000, 6, 120), 1e-12);
        Assert.Equal((6.11 * 0.4) + (0.0690 * 0.4 * area * Math.Pow(30, 0.37)), PredictedTime.Terms(4_000_000, 4_000_000, 0, 0, 6, 30), 1e-12);
    }

    /// <summary>
    /// A layer with both axes clamping whose view holds few points and whose piles are heavy: on raw points, the tick's sum
    /// takes its pile terms; at a diameter whose counts predict 15 ms, it draws a density by the time, where the formula before
    /// the fix kept raw points (design §5.5.2 "端の山", "tick の時間の和", §10 R3b3 row).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 seeded points uniform over [0, 100)²; an Auto layer whose view is [30, 60]² with both axes clamping; an
    ///   engine of 640 × 360 that waits for its indexes, over an index of leaves of 16 points.
    ///
    /// Steps:
    /// - Draw at 1 DIP; take the markers' diameters whose counts predict 10 ms and 15 ms; draw at each.
    ///
    /// Expected:
    /// - The diameters are taken back from the formula's coefficients (<see cref="PredictedTime.Corner"/> and the others),
    ///   whose values <see cref="Terms_TakeThePilesAndTheOverlapOfTheViewAlone"/> fixes by number.
    /// - At 10 ms, the layer draws raw points, and the tick's time is the fixed term and the formula of the counts, more than
    ///   the formula with the view's count alone.
    /// - At 15 ms, the time is 15 ms to within 1e-4, and the formula of the counts; the layer draws a density. The formula
    ///   before the fix, with the view's count alone, is under 14.1 ms.
    /// </remarks>
    [Fact]
    public void Switch_HeavyPilesAndFewPointsInView_DrawsADensity()
    {
        var (xs, ys) = Points(corner: false, seed: 714);
        using var scene = new Scene(xs, ys);
        var choice = scene.Draw(1, true, true).Switch;
        var (count, (inView, corner, edge), bin) = (choice.LastCount, choice.LastCounts, choice.LastLargestBin);
        Assert.True(corner > 0 && edge > 0 && inView < count / 2, $"{inView} of {count} in view, {corner} at the corners, {edge} along the edges.");
        float DiameterFor(double time)
        {
            var unit = PredictedTime.PointsUnit;
            var rest = time - PredictedTime.Fixed - (PredictedTime.PerPoints * count / unit) - (PredictedTime.Corner * corner / unit);
            var perArea = (PredictedTime.Overlap * inView / unit * Math.Pow(bin, PredictedTime.Exponent)) + (PredictedTime.Edge * edge / unit);
            return (float)Math.Sqrt(rest / perArea * 4 / Math.PI);
        }

        var (raw, dense) = (DiameterFor(10), DiameterFor(15));
        var part = scene.Draw(raw, true, true);
        choice = part.Switch;
        Assert.Equal((count, (inView, corner, edge)), (choice.LastCount, choice.LastCounts));
        Assert.False(part.DrewDensity);
        var terms = PredictedTime.Terms(count, inView, corner, edge, raw, bin);
        Assert.Equal(10, PredictedTime.Fixed + terms, 1e-5);
        Assert.Equal(PredictedTime.Fixed + terms, scene.Engine.Plan!.Budget.LastTickTime, 1e-9);
        Assert.True(PredictedTime.Terms(inView, inView, 0, 0, raw, bin) < terms);

        part = scene.Draw(dense, true, true);
        choice = part.Switch;
        Assert.Equal(15, choice.LastTime, 1e-4);
        Assert.Equal(PredictedTime.Fixed + PredictedTime.Terms(count, inView, corner, edge, dense, bin), choice.LastTime, 1e-9);
        Assert.True(PredictedTime.Fixed + PredictedTime.Terms(inView, inView, 0, 0, dense, bin) < PredictedTime.Threshold);
        Assert.True(part.DrewDensity);
    }

    /// <summary>
    /// A layer whose view's points are under its threshold and whose points with the edge piles are over it draws a
    /// density by the count when its axis clamps, and raw points when it does not (design §5.5.2 "クランプする軸" "生の点の数").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 seeded points uniform over [0, 100)²; an Auto layer at 1 DIP whose view is [30, 60]², with a threshold of
    ///   40,000; an engine of 640 × 360 that waits for its indexes, over an index of leaves of 16 points.
    ///
    /// Steps:
    /// - Draw with x clamping, twice; draw with no axis clamping, twice.
    ///
    /// Expected:
    /// - Clamping: the count is over 40,000 and the layer draws a density. Not clamping: the count is under 40,000 and the
    ///   layer draws raw points.
    /// </remarks>
    [Fact]
    public void Switch_PilesPastTheThreshold_DrawsADensity()
    {
        var (xs, ys) = Points(corner: false, seed: 715);
        using var scene = new Scene(xs, ys) { Threshold = 40_000 };
        _ = scene.Draw(1, true, false);
        var clamped = scene.Draw(1, true, false);
        Assert.True(clamped.Switch.LastCount > 40_000 && clamped.DrewDensity, $"Count: {clamped.Switch.LastCount}.");
        _ = scene.Draw(1, false, false);
        var free = scene.Draw(1, false, false);
        Assert.True(free.Switch.LastCount < 40_000 && !free.DrewDensity, $"Count: {free.Switch.LastCount}.");
    }

    private static (double[] X, double[] Y) Points(bool corner, int seed)
    {
        var random = new Random(seed);
        var (xs, ys) = (new double[Count], new double[Count]);
        for (var i = 0; i < Count; i++)
        {
            if (corner && i % 2 == 0)
            {
                // A normal blob of σ 2 around (90, 90), by Box-Muller.
                var (u, v) = (1 - random.NextDouble(), random.NextDouble());
                var r = 2 * Math.Sqrt(-2 * Math.Log(u));
                (xs[i], ys[i]) = (90 + (r * Math.Cos(2 * Math.PI * v)), 90 + (r * Math.Sin(2 * Math.PI * v)));
            }
            else
            {
                (xs[i], ys[i]) = (random.NextDouble() * 100, random.NextDouble() * 100);
            }
        }

        return (xs, ys);
    }

    /// <summary>Sorts the points against the view [30, 60]²: in it, outside on x alone, outside on y alone, outside on both.</summary>
    private static (long Inside, long AlongX, long AlongY, long Both) Sort(double[] xs, double[] ys)
    {
        var (inside, alongX, alongY, both) = (0L, 0L, 0L, 0L);
        for (var i = 0; i < xs.Length; i++)
        {
            var (inX, inY) = (xs[i] is >= Low and <= High, ys[i] is >= Low and <= High);
            (inside, alongX, alongY, both) = (inX, inY) switch
            {
                (true, true) => (inside + 1, alongX, alongY, both),
                (false, true) => (inside, alongX + 1, alongY, both),
                (true, false) => (inside, alongX, alongY + 1, both),
                _ => (inside, alongX, alongY, both + 1),
            };
        }

        return (inside, alongX, alongY, both);
    }

    /// <summary>An engine of 640 × 360 over one table of points, which waits for its indexes, of leaves of 16 points.</summary>
    private sealed class Scene : IDisposable
    {
        private readonly Column<double> _xs;
        private readonly Column<double> _ys;
        private readonly DataTable _table;
        private readonly NullBackend _backend = new();

        // Leaves of 16 points, so that the cells the view's and the bands' edges cut hold a few points: the counts' bounds
        // are then near the reference, and the test sees a band counted at too coarse a level.
        private readonly PlotWorkerPool _pool = new(4) { IndexTuning = SpatialIndexTuning.Default with { LeafCapacity = 16, TableShare = 1 } };

        public Scene(double[] xs, double[] ys)
        {
            (_xs, _ys) = (Column.Wrap(xs), Column.Wrap(ys));
            _table = DataTable.Create().Add("x", _xs).Add("y", _ys).Build();
            Engine = new PlotEngine(_backend, 640, 360, pool: _pool) { WaitsForIndexes = true };
        }

        public PlotEngine Engine { get; }

        public long Threshold { get; init; } = 10_000_000;

        /// <summary>Draws the layer at a diameter over a view, [30, 60]² unless given, and returns its plan.</summary>
        public IndexedPointPlan Draw(float size, bool clampX, bool clampY, (double Low, double High)? x = null, (double Low, double High)? y = null)
        {
            var (xl, xh) = x ?? (Low, High);
            var (yl, yh) = y ?? (Low, High);
            var spec = GeomTesting.Spec(
                _table,
                new PointLayerSpec
                {
                    X = _table.Col<double>("x"),
                    Y = _table.Col<double>("y"),
                    Size = size,
                    DensityThreshold = Threshold,
                }
            ) with
            {
                ScaleX = Scale.Linear().WithDomain(xl, xh) with { Clamp = clampX },
                ScaleY = Scale.Linear().WithDomain(yl, yh) with { Clamp = clampY },
            };
            Engine.SetPlot(spec);
            _backend.Images.Sent();
            Engine.RenderFrame();
            return (IndexedPointPlan)Engine.Plan!.Layers[0];
        }

        public void Dispose()
        {
            Engine.Dispose();
            _pool.Dispose();
            _xs.Dispose();
            _ys.Dispose();
        }
    }
}
