using System.Diagnostics;
using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// Layers of elements in the frame's budget (design §5.5.3 "塗る画素と記録の時間", §10 row R3e5, Issue #829): a layer whose
/// elements would take too long is a density, or thinned on a polar panel, whatever the number of its elements.
/// </summary>
/// <remarks>
/// The engines draw on a null backend at 640 × 360 without guides, so that a rectangle over the whole panel is 230,400
/// pixels, 2.1 µs on the GPU: 8,192 of them take 17 ms, and 4,096 of them 8.7 ms. A test that needs another time sets the
/// machine's scale of the GPU's times (<see cref="FrameTick.GpuTimeScale"/>).
/// </remarks>
[Collection("Large data")]
public sealed class ElementBudgetTests
{
    private const int Width = 640;

    // The room beside the panel that the color bar takes with the fake text of the tests.
    private const int Bar = ElementScene.ColoredWidth - GeomTesting.Size;
    private const int Height = 360;
    private const int Size = GeomTesting.Size;
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>
    /// Rects over the whole panel are drawn one by one while there is time and as a density above it, and the density holds
    /// every one of them.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Rects over [0, 100]² and more, in the order of their rows, colored by v = 0 to n − 1; engines that wait.
    ///
    /// Steps:
    /// - Draw one frame of 4,096 of them, and one of 8,192.
    ///
    /// Expected:
    /// - 4,096: a record each and no image. 8,192: images and no record; every pixel holds the mean value 4,095.5;
    ///   the frame is not provisional.
    /// </remarks>
    [Fact]
    public void WideRects_OverTheTime_AreADensity()
    {
        using var few = new Wide(4096);
        using var many = new Wide(8192);
        var (engine, backend) = Engine(waits: true);
        using (engine)
        {
            engine.SetPlot(few.Spec());
            engine.RenderFrame();
            Assert.Equal(0, backend.LastList!.Images.Length);
            Assert.Equal(4096, Records(engine, backend));

            engine.SetPlot(many.Spec());
            engine.RenderFrame();
            Assert.True(backend.LastList!.Images.Length > 0);
            Assert.Equal(0, Records(engine, backend));
            Assert.False(engine.IsProvisional);
            var picture = PanelOf(engine).Pictures.Shown!;
            Assert.All(picture.Values.AsSpan(0, picture.Width * picture.Height).ToArray().Distinct(), v => Assert.Equal(4095.5f, v, 0.01f));
        }
    }

    /// <summary>
    /// The density of a layer without an index is that of every element of it: the amounts that the reference sums, not a
    /// sample's, for every geom and for a table whose rows are no whole number of blocks.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,005 rows of the scene, colored by v, with gaps; 100 × 100 pixels; a machine 10,000 times slower than the
    ///   reference one.
    ///
    /// Steps:
    /// - Render each geom with a plan that waits.
    ///
    /// Expected:
    /// - A density whose mean value in every pixel is the reference's to 1e-4, and nothing where the reference has nothing.
    /// </remarks>
    [Theory]
    [InlineData(ElementGeom.Rect)]
    [InlineData(ElementGeom.Segment)]
    [InlineData(ElementGeom.Bar)]
    [InlineData(ElementGeom.CategoryBar)]
    [InlineData(ElementGeom.Rule)]
    [InlineData(ElementGeom.RuleY)]
    [InlineData(ElementGeom.CategoryRule)]
    [InlineData(ElementGeom.ErrorBar)]
    [InlineData(ElementGeom.CategoryErrorBar)]
    public void Density_OfFewElements_HoldsEveryOne(ElementGeom geom)
    {
        using var scene = new ElementScene(1005, gaps: true);
        var backend = new NullBackend();
        backend.Tick.GpuTimeScale = 10_000;
        using var engine = new PlotEngine(backend, ElementScene.ColoredWidth, Size) { WaitsForIndexes = true };
        engine.SetPlot(scene.Spec(geom, scene.Layer(geom, colored: true)));
        engine.RenderFrame();
        Assert.IsType<FewElementPlan>(engine.Plan!.Layers[0]);
        Assert.False(PanelOf(engine).ShowsElements);
        var picture = PanelOf(engine).Pictures.Shown!;
        Assert.Equal((Size, Size), (picture.Width, picture.Height));
        var (amounts, weighted) = ElementDensityTests.Sums(scene, Size, Size, geom, colored: true, row => scene.Pixels(geom, row));
        for (var at = 0; at < amounts.Length; at++)
        {
            // An amount near nothing is on neither side for certain.
            if (amounts[at] is > 1e-9 and < 1e-3)
            {
                continue;
            }

            Assert.Equal(amounts[at] > 0, picture.Series[at] != ViewPicture.NoSeries);
            if (amounts[at] > 0)
            {
                Assert.Equal(weighted[at] / amounts[at], picture.Values[at], 1e-4);
            }
        }
    }

    /// <summary>
    /// A time that rises over the threshold and falls back changes the drawing once each way, and a time that moves within the band changes
    /// nothing: the layer does not flicker.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 4,096 rects over the whole panel, 10.5 ms with the rest of the frame; an engine that waits.
    ///
    /// Steps:
    /// - Draw 120 frames, the machine's scale rising from 1 by steps of 2 % and falling back; then 60 frames whose scale goes to and
    ///   fro across the threshold by 5 %.
    ///
    /// Expected:
    /// - The rise and the fall change the drawing twice in all, and the change back is at 0.8 times the scale of the first or
    ///   less. The 60 frames change it at most once.
    /// </remarks>
    [Fact]
    public void Switch_DoesNotFlicker()
    {
        using var scene = new Wide(4096);
        var (engine, backend) = Engine(waits: true);
        using var owned = engine;
        engine.SetPlot(scene.Spec());
        bool Density(double scale)
        {
            backend.Tick.GpuTimeScale = scale;
            engine.RenderFrame();
            return !PanelOf(engine).ShowsElements;
        }

        double[] rise = [.. Enumerable.Range(0, 60).Select(i => Math.Pow(1.02, i))];
        var up = rise.Select(Density).ToArray();
        var down = rise.Reverse().Select(Density).ToArray();
        var (first, back) = (Array.IndexOf(up, true), Array.IndexOf(down, false));
        Assert.All(up[first..], Assert.True);
        Assert.All(down[back..], Assert.False);
        var (raised, lowered) = (rise[first], rise[^(back + 1)]);
        Assert.InRange(lowered / raised, 0.7, 0.8001);

        var seen = Enumerable.Range(0, 60).Select(i => Density(raised * (i % 2 == 0 ? 1.02 : 0.97))).ToArray();
        Assert.True(seen.Zip(seen.Skip(1)).Count(p => p.First != p.Second) <= 1);
    }

    /// <summary>The layers of a panel are summed, and of two that are over the time together the longer one is the density.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 4,096 rects over the whole panel, 8.8 ms, and as many over its lower half; engines that wait.
    ///
    /// Steps:
    /// - Draw each layer alone, and both, the longer one below and above.
    ///
    /// Expected:
    /// - Alone neither is a density. Together the one of the whole panel is, and the other is not, in either order.
    /// </remarks>
    [Fact]
    public void Layers_AreSummed_TheLongestFirst()
    {
        using var scene = new Wide(4096);
        var (longer, shorter) = (scene.Layer(), scene.Layer(isHalf: true));
        bool[] Densities(params LayerSpec[] layers)
        {
            var (engine, _) = Engine(waits: true);
            using (engine)
            {
                engine.SetPlot(scene.Spec(layers));
                engine.RenderFrame();
                return [.. engine.Plan!.Layers.ToArray().Select(l => !((ElementPlan)l).Panel.ShowsElements)];
            }
        }

        Assert.Equal([false], Densities(longer));
        Assert.Equal([false], Densities(shorter));
        Assert.Equal([true, false], Densities(longer, shorter));
        Assert.Equal([false, true], Densities(shorter, longer));
    }

    /// <summary>
    /// The time of the frame's own thread is in the sum: rects of no size, which cost the GPU next to nothing, are a density
    /// once recording them takes the rest of the frame.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,072 rects of the scene, a fraction of a pixel each; an engine that waits.
    ///
    /// Steps:
    /// - Draw one layer of them, and two over each other.
    ///
    /// Expected:
    /// - One is drawn one by one. Of two, one is a density. The layer's times are of the recording and the GPU apart, and the
    ///   recording's is the longer.
    /// </remarks>
    [Fact]
    public void Recording_IsInTheSum()
    {
        using var scene = new ElementScene(LayerPlan.MaxElements);
        var layer = scene.Layer(ElementGeom.Rect, colored: true);
        int Densities(params LayerSpec[] layers)
        {
            var (engine, _) = Engine(waits: true);
            using (engine)
            {
                engine.SetPlot(scene.Spec(ElementGeom.Rect, layer) with { Layers = layers });
                engine.RenderFrame();
                var choice = PanelOf(engine).Layer;
                Assert.True(choice.CpuTime > choice.Terms);
                return engine.Plan!.Layers.ToArray().Count(l => !((ElementPlan)l).Panel.ShowsElements);
            }
        }

        Assert.Equal(0, Densities(layer));
        Assert.Equal(1, Densities(layer, layer with { }));
    }

    /// <summary>
    /// A layer of more than 131,072 elements zoomed in to fewer is a density still when they take too long, for each way to
    /// draw that shows elements, and draws them where they do not.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 rects 20 units high and 0.2 wide over [0, 100]²; engines that wait and that do not, on a machine 7 times
    ///   slower than the reference one.
    ///
    /// Steps:
    /// - Draw a view of 0.45 of x, about 90,000 rects, until it settles; the same at 0.9 times the threshold; and on a machine of 0.01 times the time.
    ///
    /// Expected:
    /// - A density for its time, still one within the band of the way back, then the elements. The engine that does not wait ends as the one that does.
    /// </remarks>
    [Theory]
    [InlineData(ElementDraw.Auto, true)]
    [InlineData(ElementDraw.Auto, false)]
    [InlineData(ElementDraw.Elements, true)]
    [InlineData(ElementDraw.Elements, false)]
    public void ManyElements_InTimeOrNot(ElementDraw draw, bool waits)
    {
        using var scene = new Tall(200_000);
        var (engine, backend) = Engine(waits);
        using var owned = engine;
        backend.Tick.GpuTimeScale = 7;
        engine.SetPlot(scene.Spec(draw));
        engine.RenderFrame();
        engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(0.0, 45.0), ViewRange.FromValues(0.0, 100.0)));
        Settle(engine, backend);
        var layer = PanelOf(engine).Layer;
        Assert.False(PanelOf(engine).ShowsElements);
        Assert.Equal(BudgetLayer.Reason.Time, layer.Why);
        Assert.True(layer.LastTime > PredictedTime.Threshold);

        backend.Tick.GpuTimeScale = ((0.9 * PredictedTime.Threshold) - layer.CpuTime) / (PredictedTime.Fixed + layer.Terms);
        Settle(engine, backend);
        Assert.False(PanelOf(engine).ShowsElements);
        Assert.InRange(layer.LastTime, 0.85 * PredictedTime.Threshold, 0.95 * PredictedTime.Threshold);

        backend.Tick.GpuTimeScale = 0.01;
        Settle(engine, backend);
        Assert.True(PanelOf(engine).ShowsElements);
        Assert.InRange(backend.LastList!.Rects.Length, 85_000, 95_000);
    }

    /// <summary>
    /// A layer zoomed out past the most elements shows the picture there is, moved to the view, and not the elements of before
    /// until the view rests.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 rects 20 units high and 0.2 wide over [0, 100]², on a machine of 0.01 times the time; an engine that does not
    ///   wait.
    ///
    /// Steps:
    /// - Settle the whole view, then a tenth of x; then widen x in every frame from 80 to 100.
    ///
    /// Expected:
    /// - The whole view is a density, the tenth the elements, and every frame of the way out a density again.
    /// </remarks>
    [Fact]
    public void ZoomingOut_ShowsThePicture_NotTheElementsOfBefore()
    {
        using var scene = new Tall(200_000);
        var (engine, backend) = Engine(waits: false);
        using var owned = engine;
        backend.Tick.GpuTimeScale = 0.01;
        engine.SetPlot(scene.Spec(ElementDraw.Auto));
        Settle(engine, backend);
        Assert.False(PanelOf(engine).ShowsElements);

        engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(0.0, 10.0), ViewRange.FromValues(0.0, 100.0)));
        Settle(engine, backend);
        Assert.True(PanelOf(engine).ShowsElements);

        for (var width = 80.0; width <= 100; width += 2)
        {
            engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(0.0, width), ViewRange.FromValues(0.0, 100.0)));
            backend.Images.Sent();
            engine.RenderFrame();
            Assert.False(PanelOf(engine).ShowsElements);
            Assert.True(backend.LastList!.Images.Length > 0);
        }
    }

    /// <summary>
    /// An engine that does not wait never draws the elements of a layer of twice the time, not in the first frame either, and
    /// its frames at rest allocate nothing, as a density and as elements.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 65,536 rects over the whole panel, 140 ms of the GPU, and 1,024 of them; an engine that does not wait.
    ///
    /// Steps:
    /// - Draw the first on a machine of 0.01 times the time, then on the reference machine.
    /// - Draw frames of each until they settle, then 20 more, the view moved by a pixel to and fro for the 1,024.
    ///
    /// Expected:
    /// - The first is its elements, and from the first frame on the reference machine on, no frame holds a rect of the layer. The 20 frames allocate nothing.
    /// </remarks>
    [Fact]
    public void Frames_NeverDrawTwiceTheTime_AndAllocateNothing()
    {
        using var heavy = new Wide(65_536);
        using var light = new Wide(1024);
        var (engine, backend) = Engine(waits: false);
        using var owned = engine;
        backend.Tick.GpuTimeScale = 0.01;
        engine.SetPlot(heavy.Spec());
        Settle(engine, backend);
        Assert.True(PanelOf(engine).ShowsElements);
        backend.Tick.GpuTimeScale = 1;
        Settle(engine, backend, () => Assert.Equal(0, Records(engine, backend)));
        Assert.True(backend.LastList!.Images.Length > 0);
        Steady(static (_, _) => { });

        engine.SetPlot(light.Spec());
        Settle(engine, backend);
        Assert.True(PanelOf(engine).ShowsElements);
        PanelView2D[] views =
        [
            new(ViewRange.FromValues(0.0, 100.0), ViewRange.FromValues(0.0, 100.0)),
            new(ViewRange.FromValues(0.2, 100.2), ViewRange.FromValues(0.0, 100.0)),
        ];
        Steady((e, i) => e.Views.SetView(Panel, views[i % 2]));

        void Steady(Action<PlotEngine, int> change)
        {
            var until = Stopwatch.StartNew();
            while (until.Elapsed < TimeSpan.FromSeconds(1))
            {
                Frame(0);
                Frame(1);
            }

            PerformanceAssert.DoesNotAllocate(() =>
            {
                for (var i = 0; i < 20; i++)
                {
                    Frame(i);
                }
            });

            void Frame(int i)
            {
                change(engine, i);
                backend.Images.Sent();
                engine.RenderFrame();
            }
        }
    }

    /// <summary>
    /// On a polar panel, lines over the time are drawn at equal steps of their rows, and none that is not drawn answers a hit.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 20,000 error bars, over numbers and over the five categories, and rules and segments of the scene, colored by v; a
    ///   polar panel; an engine that waits.
    ///
    /// Steps:
    /// - Draw them, then on a machine 8.5 times slower, whose fixed term leaves 0.8 ms. Hit 100 places of the panel.
    ///
    /// Expected:
    /// - Every element is recorded first. Then as many as the rows that the step divides, a power of two above 1, no image, and
    ///   the ends and the colors are those rows'. No hit: the lines of a polar panel answer none.
    /// </remarks>
    [Theory]
    [InlineData(ElementGeom.ErrorBar)]
    [InlineData(ElementGeom.CategoryErrorBar)]
    [InlineData(ElementGeom.Rule)]
    [InlineData(ElementGeom.CategoryRule)]
    [InlineData(ElementGeom.Segment)]
    public void Polar_IsThinnedAtEqualSteps(ElementGeom geom)
    {
        const int Rows = 20_000;
        using var scene = new ElementScene(Rows);
        var (engine, backend) = Engine(waits: true);
        using var owned = engine;
        engine.SetPlot(scene.Spec(geom, scene.Layer(geom, colored: true)) with { Coord = Coord.Polar() });
        engine.RenderFrame();
        var whole = backend.LastList!.ElementLines.ToArray();
        Assert.InRange(whole.Length, Rows * 0.98, Rows);

        backend.Tick.GpuTimeScale = 8.5;
        engine.RenderFrame();
        var every = PanelOf(engine).Every;
        Assert.True(every > 1 && BitOperations.IsPow2(every));
        Assert.Equal(0, backend.LastList!.Images.Length);
        var thinned = backend.LastList.ElementLines.ToArray();
        Assert.InRange(thinned.Length, (Rows / every) - (Rows * 0.02), (Rows / every) + 1);
        if (whole.Length == Rows)
        {
            // A spiral's cap holds the number of its first chord, which counts those drawn.
            Assert.Equal(
                whole.Where((_, i) => i % every == 0).Select(static l => (l.A, l.B, l.Color)),
                thinned.Select(static l => (l.A, l.B, l.Color))
            );
        }

        var hits = new SeriesHit[4];
        for (var at = 0; at < 100; at++)
        {
            Assert.Equal(0, engine.HitTest(new Vector2(at * Width / 100f, at * Height / 100f), 20, HitMode.XY, hits));
        }
    }

    /// <summary>A table that starts with a few rows and grows is counted at every length: its layer becomes a density when it is over the time.</summary>
    /// <remarks>
    /// Preconditions:
    /// - An appendable table of rects over the whole panel, 10 of them at first; an engine that waits.
    ///
    /// Steps:
    /// - Draw; append 1,000; draw; append 8,000; draw; append 9,010 of the value 1 to those of 0.5; draw.
    ///
    /// Expected:
    /// - Elements, 10 and 1,010 of them, then a density of the mean 0.5, and one of 0.75.
    /// </remarks>
    [Fact]
    public void GrowingTable_IsCountedAtEveryLength()
    {
        using var table = AppendableTable.Create().Add<double>("x0").Add<double>("x1").Add<double>("v").Build();
        void Append(int count, double value = 0.5)
        {
            using var batch = table.BeginAppend(count);
            batch.Write(table.Table.Col<double>("x0"), Enumerable.Repeat(-10.0, count).ToArray());
            batch.Write(table.Table.Col<double>("x1"), Enumerable.Repeat(110.0, count).ToArray());
            batch.Write(table.Table.Col<double>("v"), Enumerable.Repeat(value, count).ToArray());
            batch.Commit();
        }

        ColumnRef Ref(string name) => table.Table.Col<double>(name).ToColumnRef();
        Append(10);
        var spec = GeomTesting.Spec(
            table.Table,
            new RectLayerSpec
            {
                XMin = Ref("x0"),
                XMax = Ref("x1"),
                YMin = Ref("x0"),
                YMax = Ref("x1"),
                ColorBy = Ref("v"),
            }
        ) with
        {
            ScaleColor = Scale.Sequential(scale: Scale.Linear().WithDomain(0, 1)),
        };
        var (engine, backend) = Engine(waits: true);
        using var owned = engine;
        engine.SetPlot(spec);
        engine.RenderFrame();
        Assert.True(PanelOf(engine).ShowsElements);
        Append(1000);
        engine.RenderFrame();
        Assert.True(PanelOf(engine).ShowsElements);
        Assert.Equal(1010, Records(engine, backend));
        Append(8000);
        engine.RenderFrame();
        Assert.False(PanelOf(engine).ShowsElements);
        Assert.Equal(0.5f, PanelOf(engine).Pictures.Shown!.Values[0], 1e-5f);
        Append(9010, value: 1);
        engine.RenderFrame();
        Assert.False(PanelOf(engine).ShowsElements);
        Assert.Equal(0.75f, PanelOf(engine).Pictures.Shown!.Values[0], 1e-5f);
    }

    /// <summary>A density of few elements follows values that change in place: the elements kept for its pictures are read again.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 8,192 rects over the whole panel, the values their rows' numbers; an engine that waits.
    ///
    /// Steps:
    /// - Draw; set every value to 1,000 and invalidate the column; draw.
    ///
    /// Expected:
    /// - A density of the mean 4,095.5, then of 1,000.
    /// </remarks>
    [Fact]
    public void ChangedValues_AreReadAgain()
    {
        const int Count = 8192;
        using var scene = new Wide(Count);
        var (engine, _) = Engine(waits: true);
        using var owned = engine;
        engine.SetPlot(scene.Spec());
        engine.RenderFrame();
        Assert.False(PanelOf(engine).ShowsElements);
        Assert.Equal((Count - 1) / 2f, PanelOf(engine).Pictures.Shown!.Values[0], 0.5f);

        scene.SetValues(1000);
        engine.RenderFrame();
        Assert.False(PanelOf(engine).ShowsElements);
        Assert.Equal(1000f, PanelOf(engine).Pictures.Shown!.Values[0], 0.01f);
    }

    /// <summary>The plots of a figure share the frame: together over the time, a layer of one of them is a density.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A figure of two plots of 4,096 rects over the whole of their panels; an engine that waits.
    ///
    /// Steps:
    /// - Draw; draw on a machine whose scale puts the two at 1.3 times the threshold, and twice more unchanged.
    ///
    /// Expected:
    /// - Both plots draw their elements first. Then one of the two is a density, the same one in every frame.
    /// </remarks>
    [Fact]
    public void Figure_SumsItsPlots()
    {
        using var scene = new Wide(4096);
        var (engine, backend) = Engine(waits: true);
        using var owned = engine;
        engine.SetFigure(Figure.HConcat(scene.Spec(), scene.Spec()));
        engine.RenderFrame();
        Assert.Equal([true, true], Shown());
        var terms = Enumerable.Range(0, 2).Sum(k => PanelAt(k).Layer.Terms);
        backend.Tick.GpuTimeScale = 1.3 * PredictedTime.Threshold / (PredictedTime.Fixed + terms);
        engine.RenderFrame();
        var first = Shown();
        Assert.Equal(1, first.Count(s => s));
        for (var frame = 0; frame < 2; frame++)
        {
            engine.RenderFrame();
            Assert.Equal(first, Shown());
        }

        bool[] Shown() => [.. Enumerable.Range(0, 2).Select(k => PanelAt(k).ShowsElements)];
        ElementPanel PanelAt(int plot) => ((ElementPlan)engine.Figure!.Plans[plot].Layers[0]).Panel;
    }

    /// <summary>
    /// The time that another plan's own thread takes to record its elements is in the tick's sum of a plan that shares its
    /// cache: the plan drawn later changes its layer.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two engines that wait on one null backend, of a hundredth of the reference machine's GPU times, each with 131,072
    ///   rects of the scene: 7.2 ms of recording, and next to nothing on the GPU.
    ///
    /// Steps:
    /// - Draw the first and then the second.
    ///
    /// Expected:
    /// - The first draws its elements. The second is a density for its time, though its own is half of the threshold.
    /// </remarks>
    [Fact]
    public void OtherPlansRecording_IsInTheSum()
    {
        using var scene = new ElementScene(LayerPlan.MaxElements);
        var backend = new NullBackend();
        backend.Tick.GpuTimeScale = 0.01;
        var spec = scene.Spec(ElementGeom.Rect, scene.Layer(ElementGeom.Rect, colored: true));
        using var first = new PlotEngine(backend, Width + Bar, Height) { WaitsForIndexes = true };
        using var second = new PlotEngine(backend, Width + Bar, Height) { WaitsForIndexes = true };
        first.SetPlot(spec);
        second.SetPlot(spec);
        first.RenderFrame();
        second.RenderFrame();
        Assert.True(PanelOf(first).ShowsElements);
        Assert.False(PanelOf(second).ShowsElements);
        Assert.Equal(BudgetLayer.Reason.Time, PanelOf(second).Layer.Why);
        Assert.InRange(PanelOf(second).Layer.LastTime, 7, 7.5);
    }

    /// <summary>
    /// A layer that holds no byte of the cache goes back from a density when there is time for it, whatever the points beside it
    /// need of the budget; one that needs bytes does not, without room for them.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A density of the last frame whose terms are 1 ms, that needs no byte or 1.
    ///
    /// Steps:
    /// - Ask for the layer to go back with the budget's room at −1, 0, and 2 bytes.
    ///
    /// Expected:
    /// - The one of no byte is returned each time, the one of a byte only for the room of 2.
    /// </remarks>
    [Theory]
    [InlineData(0, -1, true)]
    [InlineData(0, 0, true)]
    [InlineData(0, 2, true)]
    [InlineData(1, -1, false)]
    [InlineData(1, 0, false)]
    [InlineData(1, 2, true)]
    public void Nominate_ALayerOfNoBytes_NeedsNoRoom(long needed, double room, bool returns)
    {
        var layer = new HeldLayer(needed);
        Assert.Same(returns ? layer : null, PointBudget.Nominate([layer], 0, 0, room));
    }

    /// <summary>
    /// A layer made again for more rows takes the wait of the one it replaces, whichever kind it is: a table that grows does not
    /// try the elements or the points again at every replacement (design §4.8 "伸びる表", §5.5.2 "次に試すまでの間").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A layer of 1 ms on a clock moved by hand, which goes back from a density, and becomes one again by the time just after
    ///   its trial of 1.5 s: a miss.
    ///
    /// Steps:
    /// - Let a new layer follow it, half of the wait later, and ask both whether they may go back; ask again after the wait. Let
    ///   a layer of elements and one of points follow it.
    ///
    /// Expected:
    /// - Within the wait neither may, after it both may. All of them have a wait of 1.5 s.
    /// </remarks>
    [Fact]
    public void Follow_ALayerInItsWait_TakesTheWait()
    {
        var time = new ManualTime();
        var tick = new ResidencyCache().Tick;
        tick.Time = time;
        var drawn = new HeldLayer(0);
        drawn.Release();
        Assert.True(drawn.Follow(tick, tick.Now));
        drawn.Draw();
        time.Advance(tick.TrialTime);
        Assert.False(drawn.Follow(tick, tick.Now));
        drawn.Hold(BudgetLayer.Reason.Time);
        Assert.False(drawn.Follow(tick, tick.Now));
        drawn.Draw();
        Assert.Equal(tick.TrialTime, drawn.Wait);

        time.Advance(tick.TrialTime / 2);
        var next = new HeldLayer(0);
        next.Follow(drawn, 1);
        drawn.StayInWait(tick, tick.Now);
        next.StayInWait(tick, tick.Now);
        Assert.Equal((false, false), (drawn.MayReturn, next.MayReturn));
        time.Advance(tick.TrialTime);
        (drawn, next) = (drawn.Again(), next.Again());
        drawn.StayInWait(tick, tick.Now);
        next.StayInWait(tick, tick.Now);
        Assert.Equal((true, true), (drawn.MayReturn, next.MayReturn));

        using var pool = new PlotWorkerPool(1);
        foreach (var layer in (BudgetLayer[])[new ElementLayer(0, pool), new DensitySwitch(0)])
        {
            layer.Follow(drawn, 1);
            Assert.Equal(drawn.Wait, layer.Wait);
        }
    }

    /// <summary>
    /// The series of a split layer of few rows are judged together and lie in one picture as a density, whose pixels answer a
    /// hit with their series.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 5,000 opaque rects split into five categories, 1,000 each; a machine 10,000 times slower than the reference one.
    ///
    /// Steps:
    /// - Render them; hit every pixel of the panel.
    ///
    /// Expected:
    /// - Five series in one picture. A hit has no row, and the series of the pixel; a pixel of nothing has no hit.
    /// </remarks>
    [Fact]
    public void Split_IsOneDensity_AndAnswersItsPixels()
    {
        using var scene = new ElementScene(5000);
        var (engine, backend) = Engine(waits: true);
        using var owned = engine;
        backend.Tick.GpuTimeScale = 10_000;
        var layer = scene.Layer(ElementGeom.Rect, colored: false) with { ColorBy = scene.Table.Cat("c").ToColumnRef() };
        engine.SetPlot(scene.Spec(ElementGeom.Rect, layer) with { ScaleColor = null });
        engine.RenderFrame();
        var parts = ((SplitPlan)engine.Plan!.Layers[0]).Parts.Cast<FewElementPlan>().ToArray();
        Assert.Equal(5, parts.Length);
        Assert.All(parts, p => Assert.Same(parts[0].Panel, p.Panel));
        var picture = parts[0].Panel.Pictures.Shown!;

        // A tile of 256 pixels an image, once for all of the series.
        Assert.Equal(picture.Columns * picture.Rows, backend.LastList!.Images.Length);
        var hits = new SeriesHit[2];
        var seen = new HashSet<int>();
        for (var at = 0; at < picture.Width * picture.Height; at += 7)
        {
            var series = picture.Series[at];
            var found = engine.HitTest(new Vector2((at % picture.Width) + 0.5f, (at / picture.Width) + 0.5f), 1, HitMode.XY, hits);
            Assert.Equal(series == ViewPicture.NoSeries ? 0 : 1, found);
            if (found > 0)
            {
                Assert.Equal((-1L, (int)series), (hits[0].Row, hits[0].Series));
                _ = seen.Add(series);
            }
        }

        Assert.Equal(5, seen.Count);
    }

    /// <summary>The lines of a layer with an index that have no pixel in the panel are not recorded, and every other one is.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 error bars, or segments, of the scene, colored by v, 0.8 DIP wide; an engine that waits.
    ///
    /// Steps:
    /// - Draw a view of 30 to 40 of x and 30 to 60 of y.
    ///
    /// Expected:
    /// - The records are those of the error bars whose line touches the panel, whatever their caps reach, or of the segments
    ///   whose box is within half of their width and a pixel of it, and fewer than the worker read around the view.
    /// </remarks>
    [Theory]
    [InlineData(ElementGeom.ErrorBar, 0)]
    [InlineData(ElementGeom.Segment, 1.4)]
    public void Lines_OutsideThePanel_AreNotRecorded(ElementGeom geom, double reach)
    {
        using var scene = new ElementScene(200_000);
        var (engine, backend) = Engine(waits: true);
        using var owned = engine;
        engine.SetPlot(scene.Spec(geom, scene.Layer(geom, colored: true)));
        engine.RenderFrame();
        engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(30.0, 40.0), ViewRange.FromValues(30.0, 60.0)));
        Settle(engine, backend);
        Assert.True(PanelOf(engine).ShowsElements);
        var expected = 0;
        for (var row = 0; row < scene.Rows; row++)
        {
            var (x0, y0, x1, y1) = scene.Pixels(geom, row);
            var (left, right) = ((Math.Min(x0, x1) - 30) * (Width / 10.0), (Math.Max(x0, x1) - 30) * (Width / 10.0));
            var (top, bottom) = ((Math.Min(y0, y1) - 40) * (Height / 30.0), (Math.Max(y0, y1) - 40) * (Height / 30.0));
            expected += right >= -reach && left <= Width + reach && bottom >= -reach && top <= Height + reach ? 1 : 0;
        }

        Assert.InRange(backend.LastList!.ElementLines.Length, expected - 1, expected + 1);
        Assert.True(PanelOf(engine).Set!.Parts[0].Count > expected * 1.5);
    }

    /// <summary>
    /// The frames of a GPU whose clock is low raise the time of a layer of elements as they do a point layer's, and the layer
    /// becomes a density; the same frames without a tick's mark change nothing.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 4,096 rects over the whole panel, 10.3 ms with the rest of the frame; an engine that does not wait, on a null backend
    ///   whose frames are posted as taking 3 times their estimate.
    ///
    /// Steps:
    /// - Draw 30 frames with a mark each, and 30 without.
    ///
    /// Expected:
    /// - With marks the layer is a density for its time. Without, it draws its elements in every frame.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Clock_RaisesTheTime(bool marks)
    {
        using var scene = new Wide(4096);
        var (engine, backend) = Engine(waits: false);
        using var owned = engine;
        engine.SetPlot(scene.Spec());
        var density = false;
        for (var frame = 0; frame < 30; frame++)
        {
            backend.Images.Sent();
            engine.RenderFrame(marks ? TimeSpan.FromMilliseconds(16 * (frame + 1)) : null);
            backend.Deliver(backend.OuterFrame, 3 * 10.3);
            density |= PanelOf(engine).Layer.Density;
        }

        Assert.Equal(marks, density);
    }

    private static ElementPanel PanelOf(PlotEngine engine) => ((ElementPlan)engine.Plan!.Layers[0]).Panel;

    private static (PlotEngine Engine, NullBackend Backend) Engine(bool waits)
    {
        var backend = new NullBackend();
        return (new PlotEngine(backend, Width + Bar, Height) { WaitsForIndexes = waits }, backend);
    }

    // The rectangles that a frame drew for its layers, less the panel's and the color bar's.
    private static int Records(PlotEngine engine, NullBackend backend) => backend.LastList!.Rects.Length - 1 - engine.Plan!.Guides.ColorBarLength;

    private static void Settle(PlotEngine engine, NullBackend backend, Action? each = null)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "The view did not settle in 60 s.");
            backend.Images.Sent();
            engine.RenderFrame();
            each?.Invoke();
            if (!engine.IsProvisional)
            {
                return;
            }
        }
    }

    /// <summary>A density of the last frame that takes part in the frame's sum with 1 ms, and needs some bytes of the cache.</summary>
    private sealed class HeldLayer : BudgetLayer
    {
        public HeldLayer(long needed)
            : base(0) => (Role, Density, WasDensity, MayReturn, Terms, TermsAtFour, Needed) = (Share.Summed, true, true, true, 1, 1, needed);

        internal override Share Gather(long frame) => Role;

        internal override double? DrawnTerms(int perHalving) => Terms;

        /// <summary>Ends a frame: what was chosen is what was drawn.</summary>
        public void Draw() => WasDensity = Density;

        /// <summary>Begins the next frame's choice.</summary>
        public HeldLayer Again()
        {
            MayReturn = true;
            return this;
        }
    }

    /// <summary>Rects from −10 to 110 on both axes, wider than a panel of [0, 100]², colored by their row's number.</summary>
    private sealed class Wide : IDisposable
    {
        private readonly Column<double> _low;
        private readonly Column<double> _high;
        private readonly Column<double> _half;
        private readonly Column<double> _value;
        private readonly DataTable _table;
        private readonly double[] _values;

        public Wide(int count)
        {
            (_low, _high) = (Column.Wrap(Enumerable.Repeat(-10.0, count).ToArray()), Column.Wrap(Enumerable.Repeat(110.0, count).ToArray()));
            _half = Column.Wrap(Enumerable.Repeat(50.0, count).ToArray());
            _values = [.. Enumerable.Range(0, count).Select(i => (double)i)];
            _value = Column.Wrap(_values);
            _table = DataTable.Create().Add("a", _low).Add("b", _high).Add("h", _half).Add("v", _value).Build();
        }

        public void SetValues(double value)
        {
            Array.Fill(_values, value);
            _value.Invalidate();
        }

        public RectLayerSpec Layer(bool isHalf = false)
        {
            var (a, b) = (_table.Col<double>("a").ToColumnRef(), _table.Col<double>("b").ToColumnRef());
            return new RectLayerSpec
            {
                XMin = a,
                XMax = b,
                YMin = a,
                YMax = isHalf ? _table.Col<double>("h").ToColumnRef() : b,
                ColorBy = _table.Col<double>("v").ToColumnRef(),
            };
        }

        public PlotSpec Spec(params LayerSpec[] layers) =>
            GeomTesting.Spec(_table, layers.Length > 0 ? layers : [Layer()]) with
            {
                ScaleColor = Scale.Sequential(scale: Scale.Linear().WithDomain(0, 100_000)),
            };

        public void Dispose()
        {
            _low.Dispose();
            _high.Dispose();
            _half.Dispose();
            _value.Dispose();
        }
    }

    /// <summary>Rects 0.2 wide and 20 high at seeded places of [0, 100]², their x sorted.</summary>
    private sealed class Tall : IDisposable
    {
        private readonly List<Column<double>> _columns = [];
        private readonly DataTable _table;

        public Tall(int count)
        {
            var random = new Random(4);
            double[] x = [.. Enumerable.Range(0, count).Select(_ => random.NextDouble() * 100).Order()];
            double[] y = [.. x.Select(_ => random.NextDouble() * 80)];
            _table = DataTable
                .Create()
                .Add("x0", Own(x))
                .Add("x1", Own([.. x.Select(v => v + 0.2)]))
                .Add("y0", Own(y))
                .Add("y1", Own([.. y.Select(v => v + 20)]))
                .Build();
            Column<double> Own(double[] values)
            {
                _columns.Add(Column.Wrap(values));
                return _columns[^1];
            }
        }

        public PlotSpec Spec(ElementDraw draw) =>
            GeomTesting.Spec(
                _table,
                new RectLayerSpec
                {
                    XMin = _table.Col<double>("x0").ToColumnRef(),
                    XMax = _table.Col<double>("x1").ToColumnRef(),
                    YMin = _table.Col<double>("y0").ToColumnRef(),
                    YMax = _table.Col<double>("y1").ToColumnRef(),
                    Draw = draw,
                }
            );

        public void Dispose() => _columns.ForEach(static c => c.Dispose());
    }
}
