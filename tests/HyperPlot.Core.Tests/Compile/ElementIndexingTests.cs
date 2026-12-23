using System.Collections.Concurrent;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The indexes of layers of more than 131,072 elements over the life of a plot (design §5.5.3 "行 R3e3 の大きなデータの道"):
/// made again for other bars, one for each series of each panel; and the parts of a picture that no small scene reaches.
/// </summary>
[Collection("Large data")]
public sealed class ElementIndexingTests
{
    private const int Size = GeomTesting.Size;
    private const int Over = LayerPlan.MaxElements + 1;

    /// <summary>
    /// Bars whose baseline, width, or x changes have their indexes made again, and draw what they drew until the new ones are
    /// there (Issue #504 Decision 5); the plot then is that of a new plan.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 bars colored by a number, in one panel or in the three of a facet, whose series share the order of their
    ///   builds. For the x, no width is given, so that the bars take theirs from the range of x.
    ///
    /// Steps:
    /// - Draw them; then set another baseline or another width, or write x anew, 3 times as wide, and invalidate it. Draw with
    ///   a plan that waits, and with an engine that does not, until its frame is not provisional. Twice, there and back.
    ///
    /// Expected:
    /// - No exception. Every frame of the engine holds elements or images in every panel. At the end both hold the commands,
    ///   the records, and the images of a new plan over the same columns.
    /// </remarks>
    [Theory]
    [InlineData("baseline", false)]
    [InlineData("baseline", true)]
    [InlineData("width", false)]
    [InlineData("width", true)]
    [InlineData("x", false)]
    [InlineData("x", true)]
    public void Bars_Changed_DrawTheOldOnesUntilTheNewIndexIsThere(string change, bool isFacet)
    {
        var random = new Random(4);
        double[] steps = [.. Enumerable.Range(0, Over).Select(_ => random.NextDouble() * 30).Order()];
        var values = (double[])steps.Clone();
        using var x = Column.Wrap(values);
        using var y = Column.Wrap(Enumerable.Range(0, Over).Select(_ => random.NextDouble() * 100).ToArray());
        using var v = Column.Wrap(Enumerable.Range(0, Over).Select(_ => random.NextDouble()).ToArray());
        string[] names = ["a", "b", "c"];
        var table = DataTable
            .Create()
            .Add("x", x)
            .Add("y", y)
            .Add("v", v)
            .Add("f", Column.Categorical([.. Enumerable.Range(0, Over).Select(i => names[(int)(i * 3L / Over)])], names))
            .Build();
        PlotSpec Spec(int turn) =>
            GeomTesting.Spec(
                table,
                new BarLayerSpec
                {
                    X = table.Col<double>("x").ToColumnRef(),
                    Y = table.Col<double>("y").ToColumnRef(),
                    ColorBy = table.Col<double>("v").ToColumnRef(),
                    Baseline = change == "baseline" && turn == 1 ? 40 : 10,
                    Width =
                        change == "x" ? null
                        : change == "width" && turn == 1 ? 0.9
                        : 0.3,
                }
            ) with
            {
                ScaleColor = Scale.Sequential(scale: Scale.Linear().WithDomain(0, 1)),
                Facet = isFacet ? new FacetWrapSpec { By = table.Cat("f").ToColumnRef(), ColumnCount = 3 } : null,
            };

        using var pool = new PlotWorkerPool(2);
        using var plan = TestPlans.Create(pool, 300, Size);
        using var engine = new PlotEngine(new NullBackend(), 300, Size, 1, pool);
        engine.WorkFailed += (in WorkFailure failure) => Assert.Fail($"The layer failed: {failure.Exception}");
        _ = plan.Render(Spec(0));
        engine.SetPlot(Spec(0));
        Settle(always: false);
        for (var turn = 1; turn >= 0; turn--)
        {
            if (change == "x")
            {
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = steps[i] * (1 + (2 * turn));
                }

                x.Invalidate();
            }
            else
            {
                engine.SetPlot(Spec(turn));
            }

            Settle(always: true);
            plan.Images.Sent();
            using var fresh = TestPlans.Create(pool, 300, Size);
            var expected = fresh.Render(Spec(turn));
            foreach (var list in (RenderList[])[plan.Render(Spec(turn)), engine.Plan!.List])
            {
                GeomTesting.AssertSameList(expected, list);
                Assert.Equal(expected.Images.Length, list.Images.Length);
            }

            foreach (var drawn in (PlotPlan[])[plan, engine.Plan])
            {
                foreach (var (a, b) in Pictures(fresh).Zip(Pictures(drawn)))
                {
                    AssertSame(a, b);
                }
            }
        }

        static IEnumerable<ViewPicture> Pictures(PlotPlan of) => of.Panels.Select(p => ((IndexedElementPlan)p.Layers[0]).Panel.Pictures.Shown!);

        void Settle(bool always) =>
            Eventually.True(
                () =>
                {
                    engine.RenderFrame();
                    engine.Plan!.Images.Sent();
                    Assert.True(
                        !always || engine.Plan.Panels.All(p => p.Layers[0].HasDrawing && p.Layers[0].Readiness != LayerReadiness.Pending),
                        "a frame without the bars"
                    );
                    return !engine.IsProvisional;
                },
                "a frame that is not provisional"
            );
    }

    /// <summary>
    /// The series of a layer are counted in each panel, 64 at most: the number of panels takes no layer away (design §5.5.3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 rows in 65 categories.
    ///
    /// Steps:
    /// - Draw bars and rules colored by a number in a facet of the 65; draw rects split by the 65 in one panel, and by their
    ///   first 64 in another table.
    ///
    /// Expected:
    /// - The facet draws every element of every panel, each panel a few, and its 65 indexes together take no more than 1.5
    ///   times the bytes of the one of the same layer without a facet. The split of 65 throws an InvalidOperationException
    ///   that says 64 series, and that of 64 draws.
    /// </remarks>
    [Fact]
    public void Series_AreCountedInEachPanel()
    {
        const int Panels = 65;
        using var pool = new PlotWorkerPool(4);
        using var scene = new ElementScene(Over);
        string[] names = [.. Enumerable.Range(0, Panels).Select(i => $"p{i}")];
        var table = Rows(Panels);
        foreach (var isBar in (bool[])[true, false])
        {
            LayerSpec layer = isBar
                ? new BarLayerSpec
                {
                    X = Ref("x"),
                    Y = Ref("y"),
                    Width = 0.3,
                    ColorBy = Ref("v"),
                }
                : new RuleLayerSpec { X = Ref("x"), ColorBy = Ref("v") };
            var spec = GeomTesting.Spec(table, layer);
            using var one = TestPlans.Create(pool, 1_300, 700);
            _ = one.Render(spec);
            using var plan = TestPlans.Create(pool, 1_300, 700);
            plan.Images.Unbounded = true;
            _ = plan.Render(
                spec with
                {
                    Facet = new FacetWrapSpec { By = table.Cat("k").ToColumnRef(), ColumnCount = 13 },
                }
            );
            Assert.Equal(Panels, plan.Panels.Count);
            var (rows, bytes) = (0L, 0L);
            foreach (var panel in plan.Panels)
            {
                var drawn = Assert.IsType<IndexedElementPlan>(panel.Layers[0]);
                Assert.True(drawn.HasDrawing);
                Assert.False(drawn.RecordedProvisional);
                var snapshot = drawn.PartOf(1).Snapshot!;
                (rows, bytes) = (rows + snapshot.ElementCount, bytes + snapshot.ByteCount);
            }

            Assert.Equal(Over, rows);
            var whole = ((IndexedElementPlan)one.Layers[0]).PartOf(1).Snapshot!.ByteCount;
            Assert.True(bytes < 1.5 * whole, $"{bytes} bytes in {Panels} indexes, {whole} in one");
        }

        ColumnRef Ref(string name) => table.Col<double>(name).ToColumnRef();
        DataTable Rows(int categories)
        {
            string[] used = names[..categories];
            return DataTable
                .Create()
                .Add("x", scene.Table.Col<double>("x").ToColumnRef().Column)
                .Add("y", scene.Table.Col<double>("y").ToColumnRef().Column)
                .Add("v", scene.Table.Col<double>("v").ToColumnRef().Column)
                .Add("k", Column.Categorical([.. Enumerable.Range(0, Over).Select(i => used[i % categories])], used))
                .Build();
        }

        PlotSpec Split(DataTable of)
        {
            var (x, y) = (of.Col<double>("x").ToColumnRef(), of.Col<double>("y").ToColumnRef());
            return GeomTesting.Spec(
                of,
                new RectLayerSpec
                {
                    XMin = x,
                    XMax = y,
                    YMin = y,
                    YMax = x,
                    ColorBy = of.Cat("k").ToColumnRef(),
                }
            );
        }

        using var many = TestPlans.Create(pool, Size, Size);
        var e = Assert.Throws<InvalidOperationException>(() => many.Render(Split(table)));
        Assert.Contains("more than 64 series", e.Message, StringComparison.Ordinal);
        using var most = TestPlans.Create(pool, Size, Size);
        Assert.True(most.Render(Split(Rows(64))).Images.Length > 0);
    }

    /// <summary>
    /// A strip of a picture with more than 2^20 elements is made in runs by several workers, and is the picture that one
    /// worker makes and that the sums of the clipped elements give (design §5.5.3 "絵がワーカーの数によらず同じ").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 2,400,000 rects over 100 pixels, so that the first strip of 64 pixels holds more than 1.5 million of them, colored by a
    ///   number, or split into five series in translucent colors.
    ///
    /// Steps:
    /// - Render them as a density with a pool of 1 worker and with one of 6, twice with the latter. Sum the area of every rect
    ///   in every pixel.
    ///
    /// Expected:
    /// - The three pictures hold the same pixels, series, and values, bit for bit. Colored by a number, each pixel's alpha is
    ///   the sum's within a step of 8 bits, and its value the sums' quotient within 1e-4. Split, the last series is the
    ///   greatest with an amount in the pixel.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StripOfManyElements_IsTheSameForAnyNumberOfWorkers(bool colored)
    {
        using var scene = new ElementScene(2_400_000);
        Assert.True(Enumerable.Range(0, scene.Rows).Count(row => scene.Pixels(ElementGeom.Rect, row).X0 < 64) > 1.4 * (1 << 20));
        var layer = scene.Layer(ElementGeom.Rect, colored, ElementDraw.Density);
        layer = colored ? layer : layer with { ColorBy = scene.Table.Cat("c").ToColumnRef() };
        var spec = scene.Spec(ElementGeom.Rect, layer) with
        {
            ScaleColor = colored ? Scale.Sequential(scale: Scale.Linear().WithDomain(0, 1)) : null,
        };
        using var pool = new PlotWorkerPool(1);
        using var many = new PlotWorkerPool(6);

        // The panel is of the scene's size beside the color bar, or beside the legend, as wide as the panel lacks without it.
        using var beside = TestPlans.Create(many, Size, Size);
        var width = colored ? ElementScene.ColoredWidth : (2 * Size) - Picture(beside).Width;
        using var plan = TestPlans.Create(pool, width, Size);
        var picture = Picture(plan);
        for (var turn = 0; turn < 2; turn++)
        {
            using var other = TestPlans.Create(many, width, Size);
            AssertSame(picture, Picture(other));
        }

        if (colored)
        {
            var (amounts, weighted) = ElementDensityTests.Sums(scene, Size, Size, ElementGeom.Rect, true, row => scene.Pixels(ElementGeom.Rect, row));
            for (var i = 0; i < amounts.Length; i++)
            {
                Assert.InRange((double)(picture.Pixels[i] >> 24), (255 * Math.Min(1, amounts[i])) - 1.01, (255 * Math.Min(1, amounts[i])) + 1.01);
                Assert.Equal(weighted[i] / amounts[i], picture.Values[i], 1e-4);
            }

            return;
        }

        var last = Enumerable.Repeat(ViewPicture.NoSeries, Size * Size).ToArray();
        for (var series = 0; series < 5; series++)
        {
            var number = series;
            var (amounts, _) = ElementDensityTests.Sums(scene, Size, Size, ElementGeom.Rect, false, row =>
                row % 5 == number ? scene.Pixels(ElementGeom.Rect, row) : (double.NaN, 0, 0, 0)
            );
            for (var i = 0; i < last.Length; i++)
            {
                last[i] = amounts[i] > AmountStrip.Least ? (byte)series : last[i];
            }
        }

        Assert.Equal(last, picture.Series.AsSpan(0, last.Length).ToArray());

        ViewPicture Picture(PlotPlan of)
        {
            _ = of.Render(spec);
            var drawn = of.Layers[0] is SplitPlan split ? split.Parts.First() : of.Layers[0];
            return ((IndexedElementPlan)drawn).Panel.Pictures.Shown!;
        }
    }

    /// <summary>
    /// The rows of a sample that lie in two chunks, those of a series that starts less than a block before a chunk's end, are
    /// read from both: a rule is drawn at its y, and none at 0 (Issue #504 Decision 19).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A column of a chunk and 4,096 rows more, 60.5 in each; a series of the rows from 32 before the chunk's end on; a panel
    ///   of 10 × 100 pixels over y in [0, 100].
    ///
    /// Steps:
    /// - Paint the rules at the column's y without an index.
    ///
    /// Expected:
    /// - The pixels at y = 60.5 are drawn, and no other, that of y = 0 included.
    /// </remarks>
    [Fact]
    public void Sample_RowsInTwoChunks_DrawTheirRules()
    {
        using var pool = new PlotWorkerPool(2);
        using var column = Column.Wrap(Enumerable.Repeat(60.5, Column.ChunkLength + 4_096).ToArray());
        var input = new ElementIndexInput
        {
            Kind = ElementKind.Segment,
            X0 = ElementEdge.At(0),
            X1 = ElementEdge.At(0),
            Y0 = ElementEdge.Of(column),
            Y1 = ElementEdge.Of(column),
            Rows = new RowRange(Column.ChunkLength - 32, long.MaxValue),
        };
        var view = new PictureView(
            new PictureAxis(default, false, 10, null, true),
            new PictureAxis(new ScaleRange(0, 0, 100), true, 100, null, false),
            false
        );
        var picture = new ViewPicture(view, hasValues: false, null);
        var part = new ElementPart(ElementForm.RuleAtY, false, input, null, new Color(0, 0, 0, 255), 1, 0);
        Eventually.Completes(new ElementPainter(pool, [part], null, new ConcurrentBag<AmountStrip>()).Paint(picture));
        for (var at = 0; at < 1_000; at++)
        {
            Assert.Equal(at / 10 == 39 ? 0 : ViewPicture.NoSeries, picture.Series[at]);
        }
    }

    /// <summary>
    /// An error bar outside the panel draws nothing, a cap that would reach into the panel neither, as in a layer of few error
    /// bars, whether the elements held are of the panel's view or of a wider one.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 sorted error bars over x in [0, 100], colored by a number, with caps of 20 pixels, over 100 × 100 pixels.
    ///
    /// Steps:
    /// - Render the views of x in [20, 30], whose view 1.5 times as wide holds 30,000, and in [20, 80], where it holds more
    ///   than 131,072 and the elements held are the view's own. Render the rows near each view as a small layer.
    ///
    /// Expected:
    /// - Every element, as many as in the small layer, at the same places, and each has its x in the panel.
    /// </remarks>
    [Theory]
    [InlineData(20, 30, true)]
    [InlineData(20, 80, false)]
    public void ErrorBar_OutsideThePanel_DrawsNoCap(double from, double to, bool isWider)
    {
        using var pool = new PlotWorkerPool(4);
        using var scene = new ElementScene(200_000);
        using var few = scene.Only([
            .. Enumerable.Range(0, scene.Rows).Where(r => scene.Pixels(ElementGeom.ErrorBar, r).X0 is var x && x > from - 1 && x < to + 1),
        ]);
        PlotSpec View(ElementScene of) =>
            of.Spec(ElementGeom.ErrorBar, (ErrorBarLayerSpec)of.Layer(ElementGeom.ErrorBar, colored: true) with { CapWidth = 20 }) with
            {
                ScaleX = Scale.Linear().WithDomain(from, to),
            };

        using var plan = TestPlans.Create(pool, ElementScene.ColoredWidth, Size);
        using var reference = TestPlans.Create(pool, ElementScene.ColoredWidth, Size);
        var lines = plan.Render(View(scene)).ElementLines;
        var expected = reference.Render(View(few)).ElementLines;
        var layer = (IndexedElementPlan)plan.Layers[0];
        Assert.IsNotType<IndexedElementPlan>(reference.Layers[0]);
        var held = layer.Panel.Set!.View.Along.Domain;
        Assert.Equal((isWider ? 1.5 : 1) * (to - from), held.Upper - held.Lower, 1e-6);
        Assert.Equal(expected.Length, lines.Length);
        Assert.True(lines.Length > 10_000);
        for (var i = 0; i < lines.Length; i++)
        {
            Assert.InRange(lines[i].A.X, 0, Size);
            Assert.Equal(expected[i].A.X, lines[i].A.X, 1e-3f);
        }
    }

    private static void AssertSame(ViewPicture expected, ViewPicture actual)
    {
        var length = expected.Width * expected.Height;
        Assert.Equal(expected.View, actual.View);
        Assert.True(expected.Pixels.AsSpan(0, length).SequenceEqual(actual.Pixels.AsSpan(0, length)), "the pixels");
        Assert.True(expected.Series.AsSpan(0, length).SequenceEqual(actual.Series.AsSpan(0, length)), "the series");
        Assert.True(expected.Values.AsSpan().SequenceEqual(actual.Values), "the values");
    }
}
