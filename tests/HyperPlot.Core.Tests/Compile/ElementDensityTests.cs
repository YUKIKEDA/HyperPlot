using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// Layers of more than 131,072 elements (design §5.5.3 "行 R3e3 の大きなデータの道", Issue #504 Decisions 4 to 31): the path, the
/// density's amounts and colors, the choice between elements and density, the hits, and the frames before the index is there.
/// </summary>
[Collection("Large data")]
public sealed class ElementDensityTests
{
    private const int Size = GeomTesting.Size;
    private const int Over = LayerPlan.MaxElements + 1;

    private static readonly PanelId Panel = new(0, 0);

    /// <summary>
    /// A layer of 131,072 elements draws each one whatever its Draw is, and one of 131,073 takes the index path without an
    /// exception and draws a density of its whole view (Issue #504 Decisions 4 and 7).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The scene's rows, 131,072 and 131,073 of them, all in view, colored by v; a plan that waits.
    ///
    /// Steps:
    /// - Render each geom: 131,072 rows with Density, 131,073 with Auto.
    ///
    /// Expected:
    /// - 131,072: no image and no plan of the index path. 131,073: images, no record an element, and a frame that is not
    ///   provisional.
    /// </remarks>
    [Fact]
    public void Path_ChangesPast131072Elements()
    {
        using var pool = new PlotWorkerPool(4);
        using var few = new ElementScene(LayerPlan.MaxElements);
        using var many = new ElementScene(Over);
        foreach (var geom in Enum.GetValues<ElementGeom>())
        {
            using (var plan = TestPlans.Create(pool, Size, Size))
            {
                var list = plan.Render(few.Spec(geom, few.Layer(geom, colored: true, ElementDraw.Density)));
                Assert.IsNotType<IndexedElementPlan>(plan.Layers[0]);
                Assert.Equal(0, list.Images.Length);
                Assert.True(list.Rects.Length + list.ElementLines.Length > 100_000, $"{geom}: {list.Rects.Length} {list.ElementLines.Length}");
            }

            using (var plan = TestPlans.Create(pool, Size, Size))
            {
                var list = plan.Render(many.Spec(geom, many.Layer(geom, colored: true)));
                var layer = Assert.IsType<IndexedElementPlan>(plan.Layers[0]);
                Assert.True(list.Images.Length > 0, $"{geom}");
                Assert.True(list.Rects.Length + list.ElementLines.Length < 1_000);
                Assert.False(layer.RecordedProvisional);
            }
        }
    }

    /// <summary>
    /// Polar coordinates keep the exceptions past 131,072 elements (Issue #504 Decision 7): rects, segments, and elements over
    /// categories by their rows, the others by the ones in view; and the same layer draws again in cartesian ones.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 rows, all in view, colored by v.
    ///
    /// Steps:
    /// - Render rects, segments, and error bars in polar coordinates; then the error bars in cartesian ones on the same plan.
    ///
    /// Expected:
    /// - An InvalidOperationException that holds "polar" and the count, 131073 or more than 131,072 of those in view. The
    ///   cartesian frame draws a density.
    /// </remarks>
    [Fact]
    public void Polar_KeepsTheExceptions()
    {
        using var pool = new PlotWorkerPool(4);
        using var scene = new ElementScene(Over);
        foreach (var geom in (ElementGeom[])[ElementGeom.Rect, ElementGeom.Segment, ElementGeom.ErrorBar])
        {
            using var plan = TestPlans.Create(pool, Size, Size);
            var spec = scene.Spec(geom, scene.Layer(geom, colored: true));
            var e = Assert.Throws<InvalidOperationException>(() => plan.Render(spec with { Coord = Coord.Polar() }));
            Assert.Contains("polar", e.Message, StringComparison.Ordinal);
            Assert.Contains("131073", e.Message, StringComparison.Ordinal);
            Assert.True(plan.Render(spec).Images.Length > 0);
        }
    }

    /// <summary>
    /// The density's pixel holds the amount of the elements in it, W, as the alpha a · W up to 1 and 1 − (1 − a)^W above, and
    /// the mean of their values weighted by their amounts (Issue #504 Decisions 6, 16, 17), for every geom.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 rows of the scene over a 100 × 100 panel; lines 0.8 pixels wide; a NaN value in one row of a hundred and a NaN
    ///   y in another.
    ///
    /// Steps:
    /// - Render each geom with Density, colored by v; rects and segments also in one color of alpha 40.
    /// - Clip every element to every pixel it may reach and sum its area, or its length times 0.8.
    ///
    /// Expected:
    /// - Each pixel's alpha is that of the sum within a step of 8 bits, and its value the sums' quotient within 1e-4 where the
    ///   sum is over 0.01; a pixel without an element is empty, and one that a small element alone touches is not.
    /// </remarks>
    [Theory]
    [InlineData(ElementGeom.Rect, true)]
    [InlineData(ElementGeom.Rect, false)]
    [InlineData(ElementGeom.Segment, true)]
    [InlineData(ElementGeom.Segment, false)]
    [InlineData(ElementGeom.Bar, true)]
    [InlineData(ElementGeom.CategoryBar, true)]
    [InlineData(ElementGeom.Rule, true)]
    [InlineData(ElementGeom.RuleY, true)]
    [InlineData(ElementGeom.CategoryRule, true)]
    [InlineData(ElementGeom.ErrorBar, true)]
    [InlineData(ElementGeom.CategoryErrorBar, true)]
    public void Density_HoldsTheAmountOfEveryPixel(ElementGeom geom, bool colored)
    {
        using var pool = new PlotWorkerPool(4);
        using var scene = new ElementScene(Over, gaps: true);
        using var plan = TestPlans.Create(pool, colored ? ElementScene.ColoredWidth : Size, Size);
        Color? color = colored ? null : new Color(200, 100, 50, 40);
        _ = plan.Render(scene.Spec(geom, scene.Layer(geom, colored, ElementDraw.Density, color)));
        var picture = ((IndexedElementPlan)plan.Layers[0]).Panel.Pictures.Shown!;
        Assert.Equal((Size, Size), (picture.Width, picture.Height));

        var (amounts, weighted) = Sums(scene, Size, Size, geom, colored, row => scene.Pixels(geom, row));
        var alpha = colored ? 1 : 40 / 255.0;
        for (var i = 0; i < amounts.Length; i++)
        {
            var w = amounts[i];
            var expected = 255 * (w <= 1 ? alpha * w : 1 - Math.Pow(1 - alpha, w));
            Assert.InRange((double)(picture.Pixels[i] >> 24), expected - 1.01, expected + 1.01);
            Assert.Equal(w > AmountStrip.Least * 2, picture.Series[i] == 0);
            if (colored && w > 0.01)
            {
                Assert.Equal(weighted[i] / w, picture.Values[i], 1e-4);
            }
        }
    }

    /// <summary>
    /// In a view of few elements the layer records exactly those in it, in the order of their rows, as a layer of those rows
    /// alone does, and the hits answer with the same rows (Issue #504 Decisions 21 and 22).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 140,000 rows of the scene; a view of x in [40, 45], or of y for the rules at a y, and all five bands for a geom
    ///   over categories with y in [40, 42]; a second scene of only the rows near the view, or in it for
    ///   the categories, whose small layer answers for rows outside the view too.
    ///
    /// Steps:
    /// - Render both, colored by v, and hit both at 200 seeded pixels in both modes, with a radius of 4.
    ///
    /// Expected:
    /// - No image, not provisional. The records in the panel are equal within 1e-3 of a pixel, and their colors equal.
    /// - The hits are equal, the small scene's rows mapped to the large one's; a segment and a rule answer none.
    /// </remarks>
    [Theory]
    [InlineData(ElementGeom.Rect)]
    [InlineData(ElementGeom.Segment)]
    [InlineData(ElementGeom.Bar)]
    [InlineData(ElementGeom.Rule)]
    [InlineData(ElementGeom.RuleY)]
    [InlineData(ElementGeom.ErrorBar)]
    [InlineData(ElementGeom.CategoryErrorBar)]
    public void Elements_AreThoseOfTheViewInRowOrder(ElementGeom geom)
    {
        using var pool = new PlotWorkerPool(4);
        using var scene = new ElementScene(140_000, gaps: true);
        var onY = geom is ElementGeom.RuleY || ElementScene.OverCategories(geom);
        var near = Enumerable
            .Range(0, scene.Rows)
            .Where(row =>
            {
                var (x0, y0, x1, y1) = scene.Pixels(geom, row);
                if (ElementScene.OverCategories(geom))
                {
                    // The small layer answers for every row it holds, so it holds only the rows in view: y in [40, 42].
                    return Math.Max(y0, y1) >= 58 && Math.Min(y0, y1) <= 60;
                }

                return onY ? Math.Max(y0, y1) >= 50 && Math.Min(y0, y1) <= 65 : Math.Max(x0, x1) >= 39 && Math.Min(x0, x1) <= 46;
            })
            .ToArray();
        using var few = scene.Only(near);
        PlotSpec View(ElementScene of)
        {
            var spec = of.Spec(geom, of.Layer(geom, colored: true));
            return onY ? spec with { ScaleY = Scale.Linear().WithDomain(40, 42) } : spec with { ScaleX = Scale.Linear().WithDomain(40, 45) };
        }

        using var plan = TestPlans.Create(pool, ElementScene.ColoredWidth, Size);
        using var reference = TestPlans.Create(pool, ElementScene.ColoredWidth, Size);
        var list = plan.Render(View(scene));
        var expected = reference.Render(View(few));
        Assert.IsNotType<IndexedElementPlan>(reference.Layers[0]);
        Assert.False(((IndexedElementPlan)plan.Layers[0]).RecordedProvisional);
        Assert.Equal(0, list.Images.Length);
        var (a, b) = (Records(expected, reference), Records(list, plan));
        Assert.True(a.Length > 100);
        Assert.Equal(a.Length, b.Length);
        for (var i = 0; i < a.Length; i++)
        {
            Assert.Equal(a[i].Color, b[i].Color);
            Assert.True(Vector4.Distance(a[i].Box, b[i].Box) < 2e-3f, $"{i}: {a[i].Box} {b[i].Box}");
        }

        var random = new Random(8);
        var (hits, wanted) = (new SeriesHit[4], new SeriesHit[4]);
        var answers = 0;
        for (var i = 0; i < 200; i++)
        {
            var at = new Vector2(random.NextSingle() * Size, random.NextSingle() * Size);
            foreach (var mode in (HitMode[])[HitMode.XY, HitMode.X])
            {
                var found = plan.HitTest(0, 0, at, 4, mode, hits);
                Assert.Equal(reference.HitTest(0, 0, at, 4, mode, wanted), found);
                answers += found;
                for (var h = 0; h < found; h++)
                {
                    Assert.Equal((wanted[h].Series, (long)near[wanted[h].Row]), (hits[h].Series, hits[h].Row));
                    Assert.Equal((wanted[h].X, wanted[h].Y), (hits[h].X, hits[h].Y));
                    Assert.Equal(wanted[h].Distance, hits[h].Distance, 1e-4f);
                    Assert.Null(hits[h].MeanValue);
                }
            }
        }

        Assert.Equal(geom is ElementGeom.Segment or ElementGeom.Rule or ElementGeom.RuleY, answers == 0);
    }

    /// <summary>
    /// Auto draws a density above 131,072 elements in view and the elements again at 0.8 times that; Elements goes by the exact
    /// count alone; Density is always one (Issue #504 Decisions 7, 13, 26).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 sorted error bars over [0, 100], colored, in an engine that waits.
    ///
    /// Steps:
    /// - With Auto, view shares of x of 0.9, 0.6, 0.45, 0.6, 0.7 from 0 on; with Elements 0.7, 0.6, 0.7; with Density 0.01.
    ///
    /// Expected:
    /// - About 180,000, 120,000, 90,000, 120,000, and 140,000 are in view: density, density (within the band), elements,
    ///   elements, density. Elements: density, elements, density. Density: a density.
    /// </remarks>
    [Fact]
    public void Draw_ChoosesByTheElementsInView()
    {
        using var scene = new ElementScene(200_000);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        bool Density(double share)
        {
            engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(0, 100 * share), ViewRange.FromValues(0.0, 100.0)));
            backend.Images.Sent();
            engine.RenderFrame();
            var layer = (IndexedElementPlan)engine.Plan!.Layers[0];
            Assert.False(layer.RecordedProvisional);
            Assert.Equal(layer.Panel.ShowsElements, backend.LastList!.Images.Length == 0);
            return !layer.Panel.ShowsElements;
        }

        void Set(ElementDraw draw)
        {
            engine.SetPlot(scene.Spec(ElementGeom.ErrorBar, scene.Layer(ElementGeom.ErrorBar, colored: true, draw)));
            engine.RenderFrame();
        }

        Set(ElementDraw.Auto);
        Assert.Equal([true, true, false, false, true], ((double[])[0.9, 0.6, 0.45, 0.6, 0.7]).Select(Density).ToArray());
        Set(ElementDraw.Elements);
        Assert.Equal([true, false, true], ((double[])[0.7, 0.6, 0.7]).Select(Density).ToArray());
        Set(ElementDraw.Density);
        Assert.True(Density(0.01));
    }

    /// <summary>
    /// A hit on a density answers with the pixel under the cursor, and a click on it is the pixel's range (Issue #504 Decisions
    /// 23 and 24).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 rects, bars over categories, and segments drawn as a density over 100 × 100 pixels, colored by v; rects in
    ///   one color too.
    ///
    /// Steps:
    /// - Hit 100 seeded pixels at a place inside them; read the hit's box and its range; write its tooltip.
    ///
    /// Expected:
    /// - A row of −1, a count of 0, a distance of 0, and the picture's value there, null in one color; the box is the pixel.
    ///   Over numbers, x and y are its middle and its range one unit of each axis around it. No hit where nothing is drawn.
    ///   The tooltip holds "mean" and not "n =".
    /// </remarks>
    [Theory]
    [InlineData(ElementGeom.Rect, true)]
    [InlineData(ElementGeom.Rect, false)]
    [InlineData(ElementGeom.Segment, true)]
    [InlineData(ElementGeom.CategoryBar, true)]
    public void Hit_OnADensity_IsThePixel(ElementGeom geom, bool colored)
    {
        using var pool = new PlotWorkerPool(4);
        using var scene = new ElementScene(Over, gaps: true);
        using var plan = TestPlans.Create(pool, colored ? ElementScene.ColoredWidth : Size, Size);
        _ = plan.Render(scene.Spec(geom, scene.Layer(geom, colored, ElementDraw.Density)));
        var picture = ((IndexedElementPlan)plan.Layers[0]).Panel.Pictures.Shown!;
        var random = new Random(9);
        var hits = new SeriesHit[2];
        var text = new char[256];
        var answers = 0;
        for (var i = 0; i < 100; i++)
        {
            var (px, py) = (random.Next(Size), random.Next(Size));
            var found = plan.HitTest(0, 0, new Vector2(px + 0.3f, py + 0.6f), 4, HitMode.XY, hits);
            var at = (py * Size) + px;
            Assert.Equal(picture.Series[at] == ViewPicture.NoSeries ? 0 : 1, found);
            if (found == 0)
            {
                continue;
            }

            answers++;
            var hit = hits[0];
            Assert.Equal((-1L, 0L, 0f, false), (hit.Row, hit.Count, hit.Distance, hit.Provisional));
            Assert.Equal(colored ? (double)picture.Values[at] : null, hit.MeanValue);
            Assert.True(plan.HitBin(hit, out var box));
            Assert.Equal((px, py, 1, 1), (box.Left, box.Top, box.Width, box.Height), Near);
            Assert.True(plan.HitBinRange(hit, out var x, out var y));
            if (!ElementScene.OverCategories(geom))
            {
                Assert.Equal((px + 0.5, 99.5 - py), (hit.X, hit.Y), NearPair);
                Assert.Equal((px, px + 1.0), (x.Origin + x.Lower, x.Origin + x.Upper), NearPair);
            }

            Assert.Equal((99.0 - py, 100.0 - py), (y.Origin + y.Lower, y.Origin + y.Upper), NearPair);
            var tooltip = text.AsSpan(0, plan.WriteTooltip(hits.AsSpan(0, 1), text)).ToString();
            Assert.Equal(colored, tooltip.Contains("mean = ", StringComparison.Ordinal));
            Assert.DoesNotContain(", n = ", tooltip, StringComparison.Ordinal);
        }

        Assert.True(answers > 50);
        static bool Near((float, float, float, float) a, (float, float, float, float) b) =>
            Vector4.Distance(new(a.Item1, a.Item2, a.Item3, a.Item4), new(b.Item1, b.Item2, b.Item3, b.Item4)) < 1e-3f;
        static bool NearPair((double, double) a, (double, double) b) => Math.Abs(a.Item1 - b.Item1) + Math.Abs(a.Item2 - b.Item2) < 1e-6;
    }

    /// <summary>
    /// An engine that does not wait shows a picture made of a sample until the index is there (Issue #504 Decision 19), the last
    /// picture while the view moves (Decision 28), and at rest the picture that a render that waits makes; the frames at rest
    /// allocate nothing.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,000,000 rects over [0, 100]², colored by v; an engine of 640 × 360 that does not wait, and one that does.
    ///
    /// Steps:
    /// - Draw frames until an image is there, then until the frame is not provisional; move the view and draw one frame; draw
    ///   until it is not provisional again; draw 20 more and count the allocations. Do the same view in the other engine.
    ///
    /// Expected:
    /// - The first image comes in a provisional frame. The frame after the move draws images and is provisional. At rest both
    ///   engines hold the same pixels, and 20 frames allocate nothing.
    /// </remarks>
    [Fact]
    public void Frames_ShowAStandInUntilThePictureIsMade()
    {
        using var scene = new ElementScene(1_000_000);
        var spec = scene.Spec(ElementGeom.Rect, scene.Layer(ElementGeom.Rect, colored: true, ElementDraw.Density));
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Draw(Func<bool> until, string what)
        {
            var done = false;
            while (!done)
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"{what} did not come in 60 s.");
                backend.Images.Sent();
                engine.RenderFrame();
                done = until();
            }
        }

        engine.SetPlot(spec);
        Draw(() => backend.LastList!.Images.Length > 0, "The first image");
        Assert.True(engine.IsProvisional);
        Draw(() => !engine.IsProvisional, "The whole view");
        var view = new PanelView2D(ViewRange.FromValues(20.0, 60.0), ViewRange.FromValues(30.0, 70.0));
        engine.Views.SetView(Panel, view);
        backend.Images.Sent();
        engine.RenderFrame();
        Assert.True(engine.IsProvisional);
        Assert.True(backend.LastList!.Images.Length > 0);
        Draw(() => !engine.IsProvisional, "The view at rest");
        var picture = ((IndexedElementPlan)engine.Plan!.Layers[0]).Panel.Pictures.Shown!;

        var other = new NullBackend();
        using var waiting = new PlotEngine(other, 640, 360) { WaitsForIndexes = true };
        waiting.SetPlot(spec);
        waiting.RenderFrame();
        waiting.Views.SetView(Panel, view);
        waiting.RenderFrame();
        var expected = ((IndexedElementPlan)waiting.Plan!.Layers[0]).Panel.Pictures.Shown!;
        Assert.Equal(expected.View, picture.View);
        var length = expected.Width * expected.Height;
        Assert.True(expected.Pixels.AsSpan(0, length).SequenceEqual(picture.Pixels.AsSpan(0, length)));

        // The picture of the whole data, which is made at rest, has ended by then.
        Draw(() => clock.Elapsed > TimeSpan.FromSeconds(1), "A second");
        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var i = 0; i < 20; i++)
            {
                backend.Images.Sent();
                engine.RenderFrame();
            }
        });
    }

    /// <summary>
    /// The series of a split layer lie over one another in their order in one picture, and each answers its own pixels.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 rects split into five categories, opaque.
    ///
    /// Steps:
    /// - Render them with Density; hit every pixel of the panel.
    ///
    /// Expected:
    /// - One picture. Its series are of 0 to 4, more than one of them, and a hit has the series of the pixel.
    /// </remarks>
    [Fact]
    public void Split_LiesInOnePicture()
    {
        using var pool = new PlotWorkerPool(4);
        using var scene = new ElementScene(Over);
        using var plan = TestPlans.Create(pool, Size, Size);
        var layer = scene.Layer(ElementGeom.Rect, colored: false, ElementDraw.Density) with { ColorBy = scene.Table.Cat("c").ToColumnRef() };
        var list = plan.Render(scene.Spec(ElementGeom.Rect, layer) with { ScaleColor = null });
        var parts = ((SplitPlan)plan.Layers[0]).Parts.Cast<IndexedElementPlan>().ToArray();
        Assert.Equal(5, parts.Length);
        Assert.Equal(1, list.Images.Length);
        var picture = parts[0].Panel.Pictures.Shown!;
        var hits = new SeriesHit[2];
        var seen = new HashSet<int>();
        for (var at = 0; at < picture.Width * picture.Height; at++)
        {
            var series = picture.Series[at];
            var pixel = new Vector2((at % picture.Width) + 0.5f, (at / picture.Width) + 0.5f);
            var found = plan.HitTest(0, 0, pixel, 1, HitMode.XY, hits);
            Assert.Equal(series == ViewPicture.NoSeries ? 0 : 1, found);
            if (found > 0)
            {
                Assert.Equal(series, hits[0].Series);
                _ = seen.Add(series);
            }
        }

        Assert.True(seen.Count > 1);
    }

    /// <summary>A layer of 131,073 elements that are all NaN draws nothing, answers nothing, and settles.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 rects whose YMax is NaN.
    ///
    /// Steps:
    /// - Render them with each value of Draw and hit the middle.
    ///
    /// Expected:
    /// - No image, no rectangle but the panel's, no hit, and a frame that is not provisional.
    /// </remarks>
    [Fact]
    public void AllNaN_DrawsNothing()
    {
        using var pool = new PlotWorkerPool(2);
        using var scene = new ElementScene(Over);
        using var none = Column.Wrap(Enumerable.Repeat(double.NaN, Over).ToArray());
        using var one = Column.Wrap(new double[Over]);
        var table = DataTable.Create().Add("n", none).Add("o", one).Build();
        var (n, o) = (table.Col<double>("n").ToColumnRef(), table.Col<double>("o").ToColumnRef());
        foreach (var draw in Enum.GetValues<ElementDraw>())
        {
            using var plan = TestPlans.Create(pool, Size, Size);
            var list = plan.Render(
                GeomTesting.Spec(
                    table,
                    new RectLayerSpec
                    {
                        XMin = o,
                        XMax = o,
                        YMin = o,
                        YMax = n,
                        Draw = draw,
                    }
                )
            );
            Assert.Equal((0, 1), (list.Images.Length, list.Rects.Length));
            Assert.Equal(0, plan.HitTest(0, 0, new Vector2(50, 50), 10, HitMode.XY, new SeriesHit[1]));
            Assert.False(plan.Layers[0].RecordedProvisional);
        }
    }

    /// <summary>A Draw that is not a named value throws, from the builder and from the compile.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A scene of 10 rows.
    ///
    /// Steps:
    /// - Set a Draw of 3 on a builder; render every geom's layer with it.
    ///
    /// Expected:
    /// - ArgumentOutOfRangeException each time.
    /// </remarks>
    [Fact]
    public void Draw_NotNamed_Throws()
    {
        using var pool = new PlotWorkerPool(1);
        using var scene = new ElementScene(10);
        foreach (var geom in Enum.GetValues<ElementGeom>())
        {
            using var plan = TestPlans.Create(pool, Size, Size);
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => plan.Render(scene.Spec(geom, scene.Layer(geom, true, (ElementDraw)3))));
        }

        _ = Assert.Throws<ArgumentOutOfRangeException>(() =>
            Plot.Create(scene.Table).VRule(scene.Table.Col<double>("x"), s => s.Draw((ElementDraw)3))
        );
    }

    /// <summary>
    /// Returns the amount in every pixel of a panel and its sum with the values, by clipping each element to each pixel it may
    /// reach; an element with a NaN end or value adds nothing.
    /// </summary>
    internal static (double[] Amounts, double[] Weighted) Sums(
        ElementScene scene,
        int width,
        int height,
        ElementGeom geom,
        bool colored,
        Func<int, (double X0, double Y0, double X1, double Y1)> pixels
    )
    {
        var (amounts, weighted) = (new double[width * height], new double[width * height]);
        for (var row = 0; row < scene.Rows; row++)
        {
            var (x0, y0, x1, y1) = pixels(row);
            var value = colored ? scene.Values[row] : 0;
            if (double.IsNaN(x0 + y0 + x1 + y1 + value))
            {
                continue;
            }

            var (left, right) = (Math.Max(0, (int)Math.Floor(Math.Min(x0, x1))), Math.Min(width - 1, (int)Math.Floor(Math.Max(x0, x1))));
            var (top, bottom) = (Math.Max(0, (int)Math.Floor(Math.Min(y0, y1))), Math.Min(height - 1, (int)Math.Floor(Math.Max(y0, y1))));
            for (var y = top; y <= bottom; y++)
            {
                for (var x = left; x <= right; x++)
                {
                    var amount = ElementScene.IsArea(geom)
                        ? AmountStripTests.Area((x0, y0, x1, y1, 0), x, y)
                        : 0.8 * AmountStripTests.Length((x0, y0, x1, y1, 0), x, y);
                    amounts[(y * width) + x] += amount;
                    weighted[(y * width) + x] += amount * value;
                }
            }
        }

        return (amounts, weighted);
    }

    /// <summary>Returns the elements that a list holds in the panel, their ends clamped to it.</summary>
    internal static (Vector4 Box, uint Color)[] Records(RenderList list, PlotPlan of) =>
        [
            .. list.Rects[1..^of.Guides.ColorBarLength]
                .ToArray()
                .Select(r => (Clamped(r.X, r.Y, r.X + r.Width, r.Y + r.Height), BitConverter.SingleToUInt32Bits(r.Color.X + (r.Color.Y * 7))))
                .Where(r => r.Item1.X < r.Item1.Z && r.Item1.Y < r.Item1.W),
            .. list
                .ElementLines.ToArray()
                .Where(l =>
                    Math.Max(l.A.X, l.B.X) > 0 && Math.Min(l.A.X, l.B.X) < Size && Math.Max(l.A.Y, l.B.Y) > 0 && Math.Min(l.A.Y, l.B.Y) < Size
                )
                .Select(l => (new Vector4(l.A, l.B.X, l.B.Y), l.Color)),
        ];

    private static Vector4 Clamped(float x0, float y0, float x1, float y1) =>
        Vector4.Clamp(new Vector4(x0, y0, x1, y1), Vector4.Zero, new Vector4(Size));
}
