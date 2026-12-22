using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>The axes that the elements are drawn on.</summary>
public enum ElementAxes
{
    /// <summary>x up the screen and y across it.</summary>
    Flipped,

    /// <summary>x from right to left.</summary>
    ReversedX,

    /// <summary>y from top to bottom.</summary>
    ReversedY,

    /// <summary>A logarithmic x.</summary>
    LogX,

    /// <summary>A logarithmic y, on which the bars' baseline, 10, has a place.</summary>
    LogY,

    /// <summary>A logarithmic y and bars from 0, which has no place on it.</summary>
    LogYFromZero,

    /// <summary>Flipped, with a logarithmic x from its far end and a logarithmic y.</summary>
    FlippedLogReversedX,
}

/// <summary>
/// Layers of more than 131,072 elements on the axes and in the panels that the layers of fewer have (design §5.5.3 "行 R3e3 の
/// 大きなデータの道", §4.2, §4.4, §4.5): flipped, reversed, and logarithmic axes, and facets.
/// </summary>
[Collection("Large data")]
public sealed class ElementAxesTests
{
    private const int Size = GeomTesting.Size;
    private const int Rows = 140_000;

    /// <summary>Gets the geoms of each axes: those over categories only where x stays as it is.</summary>
    public static TheoryData<ElementAxes, ElementGeom> Cases
    {
        get
        {
            var data = new TheoryData<ElementAxes, ElementGeom>();
            foreach (var axes in Enum.GetValues<ElementAxes>())
            {
                foreach (var geom in Enum.GetValues<ElementGeom>())
                {
                    var isBar = geom is ElementGeom.Bar or ElementGeom.CategoryBar;
                    var isOnX = axes is ElementAxes.ReversedX or ElementAxes.LogX or ElementAxes.FlippedLogReversedX;
                    if ((axes == ElementAxes.LogYFromZero && !isBar) || (isOnX && ElementScene.OverCategories(geom)))
                    {
                        continue;
                    }

                    data.Add(axes, geom);
                }
            }

            return data;
        }
    }

    /// <summary>Gets the cases that a view can show some elements of alone: every rule over categories is in every view.</summary>
    public static TheoryData<ElementAxes, ElementGeom> NearCases => [.. Cases.Where(static row => row.Data.Item2 != ElementGeom.CategoryRule)];

    /// <summary>The density's pixels hold the amounts of the elements at their places on the axes.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 140,000 rows of the scene, a hundredth without a y and another without a v; domains of [0, 100], or [1, 100] on a
    ///   logarithmic axis, where rows below 1 lie outside the panel and those of 0 or less, and an x edge of such a bar, have
    ///   no place.
    ///
    /// Steps:
    /// - Render with Density, colored by v. Take each element's ends to pixels with the axes' formulas alone, and sum its area
    ///   or its length times 0.8 in each pixel.
    ///
    /// Expected:
    /// - Each pixel's alpha is min(1, the sum) within a step of 8 bits, and its value the weighted mean within 1e-4. A bar from
    ///   a baseline without a place reaches the panel's edge.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Cases))]
    public void Density_LiesOnTheAxes(ElementAxes axes, ElementGeom geom)
    {
        using var pool = new PlotWorkerPool(4);
        using var scene = new ElementScene(Rows, gaps: true);
        using var plan = TestPlans.Create(pool, ElementScene.ColoredWidth, Size);
        var (x, y) = (Whole(OnLogX(axes)), Whole(OnLogY(axes)));
        _ = plan.Render(Spec(axes, scene, geom, ElementDraw.Density, x, y));
        var picture = ((IndexedElementPlan)plan.Layers[0]).Panel.Pictures.Shown!;
        Assert.Equal((Size, Size), (picture.Width, picture.Height));
        var (amounts, weighted) = ElementDensityTests.Sums(scene, Size, Size, geom, true, row => Pixels(axes, scene, geom, row, x, y));
        Assert.True(amounts.Count(static w => w > 0.01) > 300);
        Same(picture, amounts, weighted);
    }

    /// <summary>
    /// In a view of few elements the layer records and hits those in it as a layer of only those rows, which takes the path of
    /// the few elements.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 140,000 rows as for the density; a view of x in [40, 45], or of y in [40, 42] for the rules at a y and the geoms over
    ///   categories; a second scene of the rows whose place on that axis is in the view, those without a place on the other
    ///   axis included, and for bars and error bars of those in the panel on both axes.
    ///
    /// Steps:
    /// - Render both, colored by v, and hit both at 100 seeded pixels in both modes, with a radius of 4.
    ///
    /// Expected:
    /// - No image. The records in the panel are equal within 2e-3 of a pixel, their colors equal, and the hits have the same
    ///   rows, values, and distances.
    /// </remarks>
    [Theory]
    [MemberData(nameof(NearCases))]
    public void Elements_LieOnTheAxes(ElementAxes axes, ElementGeom geom)
    {
        using var pool = new PlotWorkerPool(4);
        using var scene = new ElementScene(Rows, gaps: true);
        var onY = geom is ElementGeom.RuleY || ElementScene.OverCategories(geom);
        var (x, y) = onY ? (Whole(OnLogX(axes)), (40.0, 42.0)) : ((40.0, 45.0), Whole(OnLogY(axes)));
        var near = Enumerable
            .Range(0, scene.Rows)
            .Where(row =>
            {
                var (a0, c0, a1, c1) = Places(axes, scene, geom, row, x, y);
                var isAlong = Meets(a0, a1);
                var isAcross = Meets(c0, c1);

                // A layer of few bars answers for those off the panel on the value axis too; one of many does not.
                return geom is ElementGeom.Segment or ElementGeom.Rect or ElementGeom.Rule or ElementGeom.RuleY
                    ? (onY ? isAcross : isAlong)
                    : isAlong && isAcross;
                static bool Meets(double from, double to) => Math.Max(from, to) >= 0 && Math.Min(from, to) <= 100;
            })
            .ToArray();
        Assert.InRange(near.Length, 1_000, LayerPlan.MaxElements);
        using var few = scene.Only(near);

        using var plan = TestPlans.Create(pool, ElementScene.ColoredWidth, Size);
        using var reference = TestPlans.Create(pool, ElementScene.ColoredWidth, Size);
        var list = plan.Render(Spec(axes, scene, geom, ElementDraw.Auto, x, y));
        var expected = reference.Render(Spec(axes, few, geom, ElementDraw.Auto, x, y));
        Assert.IsNotType<IndexedElementPlan>(reference.Layers[0]);
        Assert.True(((IndexedElementPlan)plan.Layers[0]).Panel.ShowsElements);
        Assert.Equal(0, list.Images.Length);
        var (a, b) = (ElementDensityTests.Records(expected, reference), ElementDensityTests.Records(list, plan));
        Assert.True(a.Length > 100);
        Assert.Equal(a.Length, b.Length);
        for (var i = 0; i < a.Length; i++)
        {
            Assert.Equal(a[i].Color, b[i].Color);
            Assert.True(Vector4.Distance(a[i].Box, b[i].Box) < 2e-3f, $"{i}: {a[i].Box} {b[i].Box}");
        }

        var answers = SameHits(plan, reference, 0, near, 0, 0, Size, Size);
        Assert.Equal(geom is ElementGeom.Segment or ElementGeom.Rule or ElementGeom.RuleY, answers == 0);
    }

    /// <summary>Each panel of a facet draws the density of its own rows over its own ranges.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 140,000 rows, a panel for each fifth of them, so 28,000 rows of a fifth of the x range in each: the layer is over the
    ///   limit and no panel is. Free scales that learn their domains.
    ///
    /// Steps:
    /// - Render rects, bars, and error bars with Density. Sum each panel's own elements in the pixels of its own domain.
    ///
    /// Expected:
    /// - Five pictures of five x domains. Each holds its rows, is under 25 wide, and its pixels are the sums', an element
    ///   on the far edge of a domain in the last pixel.
    /// </remarks>
    [Theory]
    [InlineData(ElementGeom.Rect)]
    [InlineData(ElementGeom.Bar)]
    [InlineData(ElementGeom.ErrorBar)]
    public void Facets_DrawADensityOfTheirRows(ElementGeom geom)
    {
        using var pool = new PlotWorkerPool(4);
        using var scene = new ElementScene(Rows, gaps: true);
        using var plan = TestPlans.Create(pool, 900, 200);
        var spec = scene.Spec(geom, scene.Layer(geom, colored: true, ElementDraw.Density)) with
        {
            ScaleX = Scale.Linear(),
            ScaleY = Scale.Linear(),
            Facet = new FacetWrapSpec
            {
                By = scene.Table.Cat("f").ToColumnRef(),
                ColumnCount = 5,
                Scales = FacetScales.Free,
            },
        };
        _ = plan.Render(spec);
        Assert.Equal(5, plan.Panels.Count);
        var starts = new HashSet<double>();
        for (var at = 0; at < 5; at++)
        {
            var panel = at;
            var picture = ((IndexedElementPlan)plan.Panels[at].Layers[0]).Panel.Pictures.Shown!;
            var (x, y) = (Ends(picture.View.Along.Domain), Ends(picture.View.Across.Domain));
            Assert.True(starts.Add(x.Low));
            Assert.InRange(x.High - x.Low, 19, 25);
            Assert.InRange(20.0 * at, x.Low - 0.5, x.Low + 3);
            var (amounts, weighted) = ElementDensityTests.Sums(scene, picture.Width, picture.Height, geom, true, row =>
                row * 5L / Rows != panel
                    ? (double.NaN, 0, 0, 0)
                    : Scaled(scene.Places(geom, row, Share(x, isLog: false), Share(y, isLog: false)), picture.Width, picture.Height)
            );
            Assert.True(amounts.Count(static w => w > 0.01) > 1_000);
            Same(picture, amounts, weighted);
        }

        static (double Low, double High) Ends(ScaleRange domain) => (domain.Origin + domain.Lower, domain.Origin + domain.Upper);

        static (double, double, double, double) Scaled((double X0, double Y0, double X1, double Y1) e, int width, int height) =>
            (Pixel(e.X0, width), Pixel(100 - e.Y0, height), Pixel(e.X1, width), Pixel(100 - e.Y1, height));

        // The largest value of a learned domain lies on the panel's far edge, and its element is in the last pixel.
        static double Pixel(double share, int size) =>
            Math.Abs(share - 100) < 1e-9 ? size - 1e-6 : Math.Max(share, share > -1e-9 ? 0 : share) / 100 * size;
    }

    /// <summary>In a view of few elements each panel of a facet records its own, and a hit has the row of the plot's table.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 140,000 rows, a panel for each category of the row's number mod 5, whose rows are gathered; x in [40, 45]; a second
    ///   scene of only the rows in that view, and for the rects of those near it.
    ///
    /// Steps:
    /// - Render rects, bars, and error bars of both, and hit each panel at 100 seeded pixels in both modes.
    ///
    /// Expected:
    /// - No image. The hits are equal, the small scene's rows mapped to the large one's, and some are in every panel; the rows
    ///   of panel p end in p or p + 5.
    /// </remarks>
    [Theory]
    [InlineData(ElementGeom.Rect)]
    [InlineData(ElementGeom.Bar)]
    [InlineData(ElementGeom.ErrorBar)]
    public void Facets_HitTheRowsOfTheTable(ElementGeom geom)
    {
        using var pool = new PlotWorkerPool(4);
        using var scene = new ElementScene(Rows, gaps: true);
        var near = Enumerable
            .Range(0, scene.Rows)
            .Where(row =>
            {
                var (x0, _, x1, _) = scene.Pixels(geom, row);

                // A layer of few rects answers for those outside the panel too, when the radius reaches them.
                var margin = geom == ElementGeom.Rect ? 1 : 0;
                return Math.Max(x0, x1) >= 40 - margin && Math.Min(x0, x1) <= 45 + margin;
            })
            .ToArray();
        using var few = scene.Only(near);
        PlotSpec Of(ElementScene of) =>
            of.Spec(geom, of.Layer(geom, colored: true)) with
            {
                ScaleX = Scale.Linear().WithDomain(40, 45),
                Facet = new FacetWrapSpec { By = of.Table.Cat("c").ToColumnRef(), ColumnCount = 5 },
            };

        using var plan = TestPlans.Create(pool, 900, 200);
        using var reference = TestPlans.Create(pool, 900, 200);
        var list = plan.Render(Of(scene));
        _ = reference.Render(Of(few));
        Assert.Equal(0, list.Images.Length);
        Assert.IsNotType<IndexedElementPlan>(reference.Panels[0].Layers[0]);
        var hits = new SeriesHit[4];
        for (var panel = 0; panel < 5; panel++)
        {
            var (x, y) = (plan.Panels[panel].Frames.X, plan.Panels[panel].Frames.Y);
            Assert.True(SameHits(plan, reference, panel, near, (float)x.Offset, (float)y.Offset, x.Size, y.Size) > 0);
            var found = plan.HitTest(0, panel, new Vector2((float)x.Offset + (x.Size / 2f), (float)y.Offset + (y.Size / 2f)), 20, HitMode.X, hits);
            Assert.True(geom == ElementGeom.Rect || found > 0);
            for (var h = 0; h < found; h++)
            {
                Assert.Equal(panel, hits[h].Row % 5);
            }
        }
    }

    // Hits two plans at 100 seeded pixels of a panel in both modes, and returns the number of answers.
    private static int SameHits(PlotPlan plan, PlotPlan reference, int panel, int[] near, float left, float top, int width, int height)
    {
        var random = new Random(8);
        var (hits, wanted) = (new SeriesHit[4], new SeriesHit[4]);
        var answers = 0;
        for (var i = 0; i < 100; i++)
        {
            var at = new Vector2(left + (random.NextSingle() * width), top + (random.NextSingle() * height));
            foreach (var mode in (HitMode[])[HitMode.XY, HitMode.X])
            {
                var found = plan.HitTest(0, panel, at, 4, mode, hits);
                Assert.Equal(reference.HitTest(0, panel, at, 4, mode, wanted), found);
                answers += found;
                for (var h = 0; h < found; h++)
                {
                    Assert.True(near[wanted[h].Row] == hits[h].Row, $"{at} {mode}: {wanted[h]} is row {near[wanted[h].Row]}, not {hits[h]}.");
                    Assert.Equal(wanted[h].Series, hits[h].Series);
                    Assert.Equal((wanted[h].X, wanted[h].Y), (hits[h].X, hits[h].Y));
                    Assert.Equal(wanted[h].Distance, hits[h].Distance, 1e-3f);
                }
            }
        }

        return answers;
    }

    private static void Same(ViewPicture picture, double[] amounts, double[] weighted)
    {
        for (var i = 0; i < amounts.Length; i++)
        {
            var w = amounts[i];
            var expected = 255 * Math.Min(1, w);
            Assert.InRange((double)(picture.Pixels[i] >> 24), expected - 1.01, expected + 1.01);
            if (w > 0.01)
            {
                Assert.Equal(weighted[i] / w, picture.Values[i], 1e-4);
            }
        }
    }

    private static bool OnLogX(ElementAxes axes) => axes is ElementAxes.LogX or ElementAxes.FlippedLogReversedX;

    private static bool OnLogY(ElementAxes axes) => axes is ElementAxes.LogY or ElementAxes.LogYFromZero or ElementAxes.FlippedLogReversedX;

    private static bool IsFlipped(ElementAxes axes) => axes is ElementAxes.Flipped or ElementAxes.FlippedLogReversedX;

    private static bool ReversesX(ElementAxes axes) => axes is ElementAxes.ReversedX or ElementAxes.FlippedLogReversedX;

    private static double BaselineOf(ElementAxes axes) => axes == ElementAxes.LogYFromZero ? 0 : 10;

    private static (double Low, double High) Whole(bool isLog) => (isLog ? 1 : 0, 100);

    private static PlotSpec Spec(
        ElementAxes axes,
        ElementScene scene,
        ElementGeom geom,
        ElementDraw draw,
        (double Low, double High) x,
        (double Low, double High) y
    )
    {
        var spec = scene.Spec(geom, scene.Layer(geom, colored: true, draw, baseline: BaselineOf(axes)));
        return spec with
        {
            Coord = Coord.Cartesian(flip: IsFlipped(axes)),
            ScaleX = ElementScene.OverCategories(geom) ? spec.ScaleX : Of(OnLogX(axes), x, ReversesX(axes)),
            ScaleY = Of(OnLogY(axes), y, axes == ElementAxes.ReversedY),
        };

        static ScaleSpec Of(bool isLog, (double Low, double High) domain, bool reverse) =>
            isLog
                ? Scale.Log().WithDomain(domain.Low, domain.High) with
                {
                    Reverse = reverse,
                }
                : Scale.Linear().WithDomain(domain.Low, domain.High) with
                {
                    Reverse = reverse,
                };
    }

    // The place on an axis of 0 to 100 of a value; NaN for one that a logarithm does not take.
    private static Func<double, double> Share((double Low, double High) domain, bool isLog) =>
        isLog
            ? value => value > 0 ? 100 * Math.Log(value / domain.Low) / Math.Log(domain.High / domain.Low) : double.NaN
            : value => 100 * (value - domain.Low) / (domain.High - domain.Low);

    private static (double X0, double Y0, double X1, double Y1) Places(
        ElementAxes axes,
        ElementScene scene,
        ElementGeom geom,
        int row,
        (double Low, double High) x,
        (double Low, double High) y
    ) => scene.Places(geom, row, Share(x, OnLogX(axes)), Share(y, OnLogY(axes)), BaselineOf(axes));

    // An element's ends in the 100 × 100 pixels of the screen, y down.
    private static (double X0, double Y0, double X1, double Y1) Pixels(
        ElementAxes axes,
        ElementScene scene,
        ElementGeom geom,
        int row,
        (double Low, double High) x,
        (double Low, double High) y
    )
    {
        var (a0, c0, a1, c1) = Places(axes, scene, geom, row, x, y);
        (a0, a1) = ReversesX(axes) ? (100 - a0, 100 - a1) : (a0, a1);
        (c0, c1) = axes == ElementAxes.ReversedY ? (100 - c0, 100 - c1) : (c0, c1);
        return IsFlipped(axes) ? (c0, 100 - a0, c1, 100 - a1) : (a0, 100 - c0, a1, 100 - c1);
    }
}
