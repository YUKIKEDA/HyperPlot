using System.Diagnostics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>
/// What the frames of an engine that does not wait draw of a layer of elements while its picture, its places, or its
/// replacement is being made (design §5.5.3 "塗る画素と記録の時間" "替わる間", §4.8 "伸びる表", Issue #829): a frame over the time does
/// not go back to every element.
/// </summary>
/// <remarks>The engines draw on a null backend at 640 × 360 without guides, as those of <see cref="ElementBudgetTests"/>.</remarks>
[Collection("Large data")]
public sealed class ElementStandInTests
{
    private const int Width = 640;
    private const int Height = 360;

    /// <summary>
    /// A layer whose table grows before every frame draws its elements until the first picture of its density is there, and
    /// never after: the picture of fewer rows stands for the one of the frame's.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 2,000 rows of an appendable table, a layer of each geom over the whole panel colored by v; a pool of one thread,
    ///   which the test holds, so that no picture is made in fewer than three frames.
    ///
    /// Steps:
    /// - Draw; set the machine's scale so that the elements take 1.2 times the threshold.
    /// - 10 times: hold the thread, append 10 rows and draw, twice; let the thread go, wait for the picture, append 10 rows, and
    ///   draw.
    ///
    /// Expected:
    /// - The elements first. The layer is a density from the first frame of the slower machine on; the two frames before the
    ///   first picture draw the elements, every one after it images and no element, and all of them are provisional.
    /// </remarks>
    [Theory]
    [InlineData(ElementGeom.Rect)]
    [InlineData(ElementGeom.Segment)]
    [InlineData(ElementGeom.Bar)]
    [InlineData(ElementGeom.Rule)]
    [InlineData(ElementGeom.RuleY)]
    [InlineData(ElementGeom.ErrorBar)]
    public void GrowingTable_OverTheTime_DrawsThePictureOfFewerRows(ElementGeom geom)
    {
        using var pool = new PlotWorkerPool(1);
        using var table = new Growing(2000);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, Width, Height, 1, pool);
        engine.SetPlot(table.Spec(table.Layer(geom)));
        Settle(engine, backend);
        var panel = PanelOf(engine, 0);
        Assert.True(panel.ShowsElements);
        SetTime(backend, panel.Layer, 1.2);
        for (var round = 0; round < 10; round++)
        {
            using (new HeldThread(pool))
            {
                for (var frame = 0; frame < 2; frame++)
                {
                    Grow();
                    Assert.True(panel.Layer.Density);
                    Assert.Equal(round == 0, panel.ShowsElements);
                }
            }

            panel.Pictures.Wait();
            Grow();
            Assert.True(panel.Layer.Density);
            Assert.False(panel.ShowsElements);
            Assert.True(backend.LastList!.Images.Length > 0);
        }

        void Grow()
        {
            table.Append(10);
            Draw(engine, backend);
            Assert.Same(panel, PanelOf(engine, 0));
            Assert.True(engine.IsProvisional);
        }
    }

    /// <summary>
    /// A layer that drew its elements since a picture was made does not show that picture when it becomes a density again: it is
    /// of rows that the elements have replaced.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 2,000 rows of an appendable table as rects over the whole panel, colored by v; a pool of one thread.
    ///
    /// Steps:
    /// - Settle as a density of 1.2 times the threshold, then as elements of a tenth of it.
    /// - Append 10 rows and draw; go back to 1.2 times the threshold, hold the thread, append 10 rows, and draw.
    ///
    /// Expected:
    /// - The last frame is a density that draws its elements, not the picture of 2,000 rows.
    /// </remarks>
    [Fact]
    public void Density_AfterTheElements_DoesNotShowThePictureBeforeThem()
    {
        using var pool = new PlotWorkerPool(1);
        using var table = new Growing(2000);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, Width, Height, 1, pool);
        engine.SetPlot(table.Spec(table.Layer(ElementGeom.Rect)));
        Settle(engine, backend);
        var panel = PanelOf(engine, 0);
        SetTime(backend, panel.Layer, 1.2);
        Settle(engine, backend);
        Assert.False(panel.ShowsElements);
        backend.Tick.GpuTimeScale = 0.01;
        Settle(engine, backend);
        table.Append(10);
        Draw(engine, backend);
        Assert.True(panel.ShowsElements);

        using var held = new HeldThread(pool);
        SetTime(backend, panel.Layer, 1.2);
        table.Append(10);
        Draw(engine, backend);
        Assert.True(panel.Layer.Density);
        Assert.True(panel.ShowsElements);
    }

    /// <summary>
    /// A layer whose places come from the workers, the numbers of its categories or the width of its bars, is counted before
    /// its first drawing: over the time, no frame holds an element of it.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 100,000 rows of the scene, colored by v, on a machine 10,000 times slower than the reference one; the bars once without
    ///   a width of their own.
    ///
    /// Steps:
    /// - Draw until the frame is not provisional, on cartesian and on polar axes.
    ///
    /// Expected:
    /// - No frame records an element on cartesian axes, and the last one is a density. On polar ones no frame records more than
    ///   the first that is not provisional.
    /// </remarks>
    [Theory]
    [InlineData(ElementGeom.CategoryBar, false, false)]
    [InlineData(ElementGeom.CategoryRule, false, false)]
    [InlineData(ElementGeom.CategoryErrorBar, false, false)]
    [InlineData(ElementGeom.Bar, true, false)]
    [InlineData(ElementGeom.CategoryRule, false, true)]
    [InlineData(ElementGeom.CategoryErrorBar, false, true)]
    public void Places_FromTheWorkers_AreCountedBeforeTheFirstDrawing(ElementGeom geom, bool isDefaultWidth, bool isPolar)
    {
        using var scene = new ElementScene(100_000);
        var layer = scene.Layer(geom, colored: true);
        layer = isDefaultWidth ? (BarLayerSpec)layer with { Width = null } : layer;
        var backend = new NullBackend();
        backend.Tick.GpuTimeScale = isPolar ? 8.5 : 10_000;
        using var engine = new PlotEngine(backend, Width, Height);
        engine.SetPlot(scene.Spec(geom, layer) with { Coord = isPolar ? Coord.Polar() : new CartesianCoordSpec() });
        var most = 0;
        Settle(engine, backend, () => most = Math.Max(most, Elements(engine, backend)));
        var last = Elements(engine, backend);
        Assert.Equal(isPolar, last > 0);
        Assert.Equal(last, most);
    }

    /// <summary>
    /// A layer that is a density only for its sum with another one stays one while a growing table makes it again and again:
    /// the layer that stands by does not go back to its elements by its own time.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 145,000 rows of an appendable table, more than are drawn without an index: rects over the whole panel in the first
    ///   4,096 of them for one layer, 10.7 ms, and in the first 2,500 for the other, 7.1 ms. The rest lie outside.
    ///
    /// Steps:
    /// - Draw until the frame is not provisional; then append 500 rows outside before every second frame, until the first
    ///   layer was replaced four times.
    ///
    /// Expected:
    /// - In every frame the first layer is drawn as a density, and was one before the frame chose, a replacement's first frame
    ///   too; the second one is drawn as its elements.
    /// </remarks>
    [Fact]
    public void GrowingLayers_OverTheTimeTogether_DoNotGoBackAndForth()
    {
        using var table = new Growing(145_000, inside: 4096, insideSecond: 2500);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, Width, Height);
        engine.SetPlot(table.Spec(table.Layer(ElementGeom.Rect), table.Second()));
        Settle(engine, backend);
        Assert.Equal((false, true), (PanelOf(engine, 0).ShowsElements, PanelOf(engine, 1).ShowsElements));
        Assert.True(PanelOf(engine, 0).Layer.LastTime < BudgetLayer.Back * PredictedTime.Threshold);

        var (replaced, drawn, frames) = (0, engine.Plan!.Layers[0], 0);
        Eventually.True(
            () =>
            {
                if (frames++ % 2 == 0)
                {
                    table.Append(500, inside: 0, insideSecond: 0);
                }

                Draw(engine, backend);
                (replaced, drawn) = (replaced + (ReferenceEquals(drawn, engine.Plan.Layers[0]) ? 0 : 1), engine.Plan.Layers[0]);
                Assert.True(PanelOf(engine, 0).Layer.WasDensity, $"frame {frames}, replaced {replaced} times: it came as its elements");
                Assert.True(
                    !PanelOf(engine, 0).ShowsElements && PanelOf(engine, 1).ShowsElements,
                    $"frame {frames}, replaced {replaced} times: elements {PanelOf(engine, 0).ShowsElements}, {PanelOf(engine, 1).ShowsElements}"
                );
                return replaced == 4;
            },
            "four replacements"
        );
    }

    /// <summary>
    /// The elements stand in for the first picture until all of its tiles are sent: no frame shows a part of the picture.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 2,000 rects over the whole panel of 1,920 × 1,080 pixels, whose picture has more tiles than a frame sends,
    ///   on a machine of 0.01 times the time.
    ///
    /// Steps:
    /// - Settle as elements; set the machine's scale so that they take 1.2 times the threshold, and draw until the view
    ///   settles.
    ///
    /// Expected:
    /// - Every frame that does not draw the elements has all tiles of the picture, and the last one does not draw them.
    /// </remarks>
    [Fact]
    public void FirstPicture_SentOverSomeFrames_IsShownWhole()
    {
        using var pool = new PlotWorkerPool(1);
        using var table = new Growing(2000);
        var backend = new NullBackend();
        backend.Tick.GpuTimeScale = 0.01;
        using var engine = new PlotEngine(backend, 1920, 1080, 1, pool);
        engine.SetPlot(table.Spec(table.Layer(ElementGeom.Rect)));
        Settle(engine, backend);
        var panel = PanelOf(engine, 0);
        Assert.True(panel.ShowsElements);
        SetTime(backend, panel.Layer, 1.2);
        Settle(engine, backend, () => Assert.True(panel.ShowsElements || !panel.Pictures.IsMissing));
        Assert.False(panel.ShowsElements);
    }

    /// <summary>
    /// A frame that draws the elements of a density in place of its picture gives the clock no ratio: its GPU time holds elements
    /// that its estimate does not.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two layers of 2,000 rects over the whole panel, together 1.2 times the threshold; a clock that takes every estimate;
    ///   a pool of one thread, which the test holds.
    ///
    /// Steps:
    /// - Draw 4 frames with a mark, each posted as taking 100 ms. Let the thread go, draw until the picture is there, and draw
    ///   4 more.
    ///
    /// Expected:
    /// - One layer is a density that draws its elements, and no frame gives a ratio. With the picture, the frames give one.
    /// </remarks>
    [Fact]
    public void Clock_TakesNoFrameOfElementsInPlaceOfAPicture()
    {
        using var pool = new PlotWorkerPool(1);
        using var table = new Growing(2000);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, Width, Height, 1, pool);
        engine.SetPlot(table.Spec(table.Layer(ElementGeom.Rect), table.Layer(ElementGeom.Rect)));
        Settle(engine, backend);
        backend.Tick.ClockFloor = 0.01;
        var (first, second) = (PanelOf(engine, 0), PanelOf(engine, 1));
        backend.Tick.GpuTimeScale = ((1.2 * PredictedTime.Threshold) - (2 * first.Layer.CpuTime)) / (PredictedTime.Fixed + (2 * first.Layer.Terms));
        var mark = 0;
        using (new HeldThread(pool))
        {
            for (var frame = 0; frame < 4; frame++)
            {
                Marked();
                Assert.Equal((true, false), (first.Layer.Density, second.Layer.Density));
                Assert.Equal((true, true), (first.ShowsElements, second.ShowsElements));
                Assert.Equal(double.NaN, backend.Tick.LastFed);
            }
        }

        Settle(engine, backend);
        Assert.Equal((false, true), (first.ShowsElements, second.ShowsElements));
        for (var frame = 0; frame < 4; frame++)
        {
            Marked();
        }

        Assert.True(backend.Tick.LastFed > 1);

        void Marked()
        {
            backend.Images.Sent();
            engine.RenderFrame(TimeSpan.FromMilliseconds(16 * ++mark));
            backend.Deliver(backend.OuterFrame, 100);
        }
    }

    // The one thread of a pool, which makes nothing until the end of the scope, a failed assertion's too: the pool would wait for it.
    private sealed class HeldThread : IDisposable
    {
        private readonly ManualResetEventSlim _let = new();
        private readonly Task _hold;

        public HeldThread(PlotWorkerPool pool) => _hold = pool.RunChunks(1, _ => _let.Wait(), first: true);

        public void Dispose()
        {
            _let.Set();
            Eventually.Completes(_hold);
            _let.Dispose();
        }
    }

    private static int Elements(PlotEngine engine, NullBackend backend)
    {
        var list = backend.LastList!;
        return Math.Max(0, list.Rects.Length - 1 - engine.Plan!.Guides.ColorBarLength) + list.ElementLines.Length;
    }

    private static ElementPanel PanelOf(PlotEngine engine, int layer) => ((ElementPlan)engine.Plan!.Layers[layer]).Panel;

    // Sets the machine's scale so that a layer's elements take a share of the threshold.
    private static void SetTime(NullBackend backend, ElementLayer layer, double share) =>
        backend.Tick.GpuTimeScale = ((share * PredictedTime.Threshold) - layer.CpuTime) / (PredictedTime.Fixed + layer.Terms);

    private static void Draw(PlotEngine engine, NullBackend backend)
    {
        backend.Images.Sent();
        engine.RenderFrame();
    }

    private static void Settle(PlotEngine engine, NullBackend backend, Action? each = null)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "The view did not settle in 60 s.");
            Draw(engine, backend);
            each?.Invoke();
            if (!engine.IsProvisional)
            {
                return;
            }
        }
    }

    /// <summary>
    /// A table that grows: x rises by 0.001 from 0, v is 0.5, and low and high are −10 and 110, across the panel of [0, 100]²,
    /// or 200 and 210, outside of it. The columns low2 and high2 are the same for a second layer.
    /// </summary>
    private sealed class Growing : IDisposable
    {
        private static readonly string[] _names = ["x", "low", "high", "low2", "high2", "v"];

        private readonly AppendableTable _table = _names
            .Aggregate(AppendableTable.Create(), static (builder, name) => builder.Add<double>(name))
            .Build();

        public Growing(int rows, int inside = int.MaxValue, int insideSecond = int.MaxValue) => Append(rows, inside, insideSecond);

        /// <summary>Appends rows, of which the first ones are across the panel.</summary>
        public void Append(int count, int inside = int.MaxValue, int insideSecond = int.MaxValue)
        {
            var first = _table.Length;
            using var batch = _table.BeginAppend(count);
            batch.Write(Of("x"), Values(i => (first + i) * 0.001));
            batch.Write(Of("low"), Values(i => i < inside ? -10 : 200));
            batch.Write(Of("high"), Values(i => i < inside ? 110 : 210));
            batch.Write(Of("low2"), Values(i => i < insideSecond ? -10 : 200));
            batch.Write(Of("high2"), Values(i => i < insideSecond ? 110 : 210));
            batch.Write(Of("v"), Values(static _ => 0.5));
            batch.Commit();

            double[] Values(Func<int, double> value) => [.. Enumerable.Range(0, count).Select(value)];
        }

        /// <summary>Returns a layer across the panel.</summary>
        public LayerSpec Layer(ElementGeom geom)
        {
            var (x, low, high, v) = (Ref("x"), Ref("low"), Ref("high"), Ref("v"));
            return geom switch
            {
                ElementGeom.Rect => Rects(low, high),
                ElementGeom.Segment => new SegmentLayerSpec
                {
                    X = low,
                    Y = low,
                    XEnd = high,
                    YEnd = high,
                    ColorBy = v,
                },
                ElementGeom.Bar => new BarLayerSpec
                {
                    X = x,
                    Y = high,
                    Width = 200,
                    ColorBy = v,
                },
                ElementGeom.Rule => new RuleLayerSpec { X = x, ColorBy = v },
                ElementGeom.RuleY => new RuleLayerSpec { Y = x, ColorBy = v },
                _ => new ErrorBarLayerSpec
                {
                    X = x,
                    YMin = low,
                    YMax = high,
                    ColorBy = v,
                },
            };
        }

        /// <summary>Returns the rects of the second pair of columns.</summary>
        public RectLayerSpec Second() => Rects(Ref("low2"), Ref("high2"));

        public PlotSpec Spec(params LayerSpec[] layers) =>
            GeomTesting.Spec(_table.Table, layers) with
            {
                ScaleColor = Scale.Sequential(scale: Scale.Linear().WithDomain(0, 1)),
            };

        public void Dispose() => _table.Dispose();

        private RectLayerSpec Rects(ColumnRef low, ColumnRef high) =>
            new()
            {
                XMin = low,
                XMax = high,
                YMin = low,
                YMax = high,
                ColorBy = Ref("v"),
            };

        private ColumnRef<double> Of(string name) => _table.Table.Col<double>(name);

        private ColumnRef Ref(string name) => Of(name).ToColumnRef();
    }
}
