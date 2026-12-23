using System.Numerics;
using HyperPlot.Interaction;

namespace HyperPlot.Tests;

/// <summary>
/// A panel in three dimensions among the calls and the plots of two (design §13.2, §13.8, row K1): the calls that take another
/// kind of panel refuse it, and a figure mixes both.
/// </summary>
public sealed class Space3DEngineTests
{
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>
    /// The calls that take one kind of panel refuse the other (design §13.8, Issue #509 Decision 27): those of an x and a y, a
    /// panel in three dimensions, and those of a camera, one in two.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine at 640 × 480 over three points in three dimensions, and one over a line, each drawn once.
    ///
    /// Steps:
    /// - On the panel in three dimensions, call ViewToPixel, PixelToView (the engine's and a tool's), SetView with a view of two
    ///   dimensions, ZoomToRect, Select, and Measure. On the one in two, call SetView with a view of three, and Rotate.
    ///
    /// Expected:
    /// - ArgumentException from each. Both views stay what they were, and no change is told.
    /// </remarks>
    [Fact]
    public void Calls_OfTheOtherKindOfPanel_Throw()
    {
        using var f = new Fixture();
        var engine = f.Engine;
        var changes = 0;
        engine.ViewChanged += (in ViewChange _) => changes++;
        var before = engine.CurrentView(Panel);
        AssertRefused(engine);
        _ = Assert.Throws<ArgumentException>(() => engine.Views.ZoomToRect(Panel, new Vector2(100, 100), new Vector2(200, 200)));
        _ = Assert.Throws<ArgumentException>(() => new ToolContext(engine).PixelToView(Panel, new Vector2(320, 240)));
        engine.RenderFrame();
        Assert.Equal(before, engine.CurrentView(Panel));
        Assert.Equal(0, changes);

        var range = ViewRange.FromValues(0, 1);
        using var flat = new EngineFixture();
        var shown = flat.View();
        _ = Assert.Throws<ArgumentException>(() =>
            flat.Engine.Views.SetView(EngineFixture.Panel, new PanelView3D(range, range, range, Camera3D.Default))
        );
        _ = Assert.Throws<ArgumentException>(() => flat.Engine.Views.Rotate(EngineFixture.Panel, new Vector2(10, 10)));
        flat.Settle();
        Assert.Equal(shown, flat.View());
        Assert.Empty(flat.Changes);
    }

    /// <summary>A panel in three dimensions answers no hit, and a move over it asks for no frame (design §13.8, provisional).</summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over 1,000 points in three dimensions with the default bindings.
    ///
    /// Steps:
    /// - Test a hit over the whole panel in both modes; move the pointer over it.
    ///
    /// Expected:
    /// - No hit, and no frame asked for.
    /// </remarks>
    [Fact]
    public void Hover_AnswersNothing()
    {
        using var f = Space3DViewTests.Space();
        Assert.Equal(0, f.Engine.HitTest(f.Middle, 500, HitMode.X, new SeriesHit[4]));
        Assert.Equal(0, f.Engine.HitTest(f.Middle, 500, HitMode.XY, new SeriesHit[4]));
        f.Requests = 0;
        _ = f.Engine.OnPointer(f.Pointer(PointerEventKind.Move, f.Middle));
        _ = f.Engine.OnPointer(f.Pointer(PointerEventKind.Move, f.Middle + new Vector2(20, 5)));
        Assert.Equal(0, f.Requests);
    }

    /// <summary>A panel too small for its box refuses the calls of two dimensions as well: its spec makes it three-dimensional, not its box.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The fixture's engine resized to 8 × 8, where its panel has no box, and drawn; then to each square of 1 to 48 pixels.
    ///
    /// Steps:
    /// - Call ViewToPixel, PixelToView, SetView, Select, and Measure; hit every pixel of each square; resize to 640 × 480 and draw.
    ///
    /// Expected:
    /// - ArgumentException from each. No pixel is one of a panel in two dimensions, nor of a secondary axis: each is the
    ///   figure's, the panel's in three dimensions, or that of its x, y, or z axis. The larger frame draws the three points.
    /// </remarks>
    [Fact]
    public void Calls_PanelTooSmallForItsBox_AreRefused()
    {
        const HitAreaKind OnPanel = HitAreaKind.Panel | HitAreaKind.Panel3D;
        using var f = new Fixture();
        var engine = f.Engine;
        engine.Resize(8, 8, 1);
        engine.RenderFrame();
        Assert.Null(engine.Plan!.Guides.PanelAt(0).Box);
        AssertRefused(engine);
        for (var side = 1; side <= 48; side++)
        {
            engine.Resize(side, side, 1);
            engine.RenderFrame();
            for (var i = 0; i < side * side; i++)
            {
                var kind = engine.HitArea(new Vector2((i % side) + 0.5f, (i / side) + 0.5f)).Kind;
                Assert.True(
                    kind is HitAreaKind.Figure or OnPanel or HitAreaKind.AxisX or HitAreaKind.AxisY or HitAreaKind.AxisZ,
                    $"{side}, pixel {i}: {kind}"
                );
            }
        }

        engine.Resize(640, 480, 1);
        engine.RenderFrame();
        Assert.Equal(3, engine.Plan!.List.Markers3D.Length);
    }

    /// <summary>
    /// Between a new plot and its first frame the calls answer for the plot drawn (design §7.1): its layout is what the pixels
    /// are read by.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The fixture's plot in three dimensions, drawn, and the same points in two dimensions.
    ///
    /// Steps:
    /// - Set the plot of two dimensions; call ViewToPixel, PixelToView, SetView, Select, and Measure, zoom, and hit the middle.
    /// - Draw; hit the middle, and set a view. Set the plot of three dimensions; hit the middle, and call PixelToView. Draw.
    ///
    /// Expected:
    /// - Before the first frame of each, what the plot drawn before answers: ArgumentException, a zoom of its view, and the
    ///   panel in three dimensions; then the panel in two, and a value. After it, what the new one does.
    /// </remarks>
    [Fact]
    public void Calls_BeforeTheFirstFrameOfANewPlot_AnswerForTheOneDrawn()
    {
        using var f = new Fixture();
        var (engine, middle) = (f.Engine, new Vector2(320, 240));
        var x = f.Spec.Data.Col<double>("x");
        var changes = 0;
        engine.ViewChanged += (in ViewChange _) => changes++;
        engine.SetPlot(Plot.Create(f.Spec.Data).Point(x, x).Build());
        AssertRefused(engine);
        engine.Views.ZoomAt(Panel, middle, 2, animate: false);
        Assert.Equal(1, changes);
        Assert.Equal(HitAreaKind.Panel | HitAreaKind.Panel3D, engine.HitArea(middle).Kind);
        engine.RenderFrame();
        Assert.Equal(HitAreaKind.Panel, engine.HitArea(middle).Kind);
        var range = ViewRange.FromValues(1, 2);
        engine.Views.SetView(Panel, new PanelView2D(range, range), animate: false);

        engine.SetPlot(f.Spec);
        Assert.Equal(HitAreaKind.Panel, engine.HitArea(middle).Kind);
        _ = engine.PixelToView(Panel, middle);
        engine.RenderFrame();
        Assert.Equal(HitAreaKind.Panel | HitAreaKind.Panel3D, engine.HitArea(middle).Kind);
        AssertRefused(engine);
    }

    /// <summary>The summary for the accessibility API names the z axis, its title, and its range (requirement N-10).</summary>
    /// <remarks>
    /// Preconditions:
    /// - Three points of z 10 to 30, the z axis titled "height" and then with no z scale at all.
    ///
    /// Steps:
    /// - Describe each.
    ///
    /// Expected:
    /// - The text has the z axis with its title, and without one, from 10 to 30.
    /// </remarks>
    [Fact]
    public void Describe_NamesZ()
    {
        using var f = new Fixture();
        Assert.Contains("Z axis: from 10 to 30.", f.Engine.Describe(), StringComparison.Ordinal);
        f.Engine.SetPlot(f.Spec with { ScaleZ = Scale.Linear().WithTitle("height") });
        f.Engine.RenderFrame();
        Assert.Contains("Z axis \"height\": from 10 to 30.", f.Engine.Describe(), StringComparison.Ordinal);
    }

    /// <summary>A figure draws a plot in three dimensions beside one of two dimensions, whichever comes first, and the latter keeps its tools.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The fixture's plot and a line over the same x in two dimensions, side by side in both orders.
    ///
    /// Steps:
    /// - Draw the figure; hit both cells' middles; zoom the plot of two dimensions; draw.
    ///
    /// Expected:
    /// - Three markers in three dimensions and a line each time; the hit is Panel3D in the first and Panel in the other; the
    ///   zoom changes the view of the plot of two dimensions.
    /// </remarks>
    [Fact]
    public void Figure_MixesTwoAndThreeDimensions()
    {
        using var f = new Fixture();
        var t = f.Spec.Data;
        var flat = Plot.Create(t).Line(t.Col<double>("x"), t.Col<double>("z")).Build();
        foreach (var flatAt in (int[])[0, 1])
        {
            using var engine = new PlotEngine(new NullBackend(), 800, 400) { WaitsForIndexes = true };
            engine.SetFigure(flatAt == 0 ? Figure.HConcat(flat, f.Spec) : Figure.HConcat(f.Spec, flat));
            engine.RenderFrame();
            var spaceAt = 1 - flatAt;
            Assert.Equal(3, engine.Figure!.Plans[spaceAt].List.Markers3D.Length);
            Assert.NotEqual(0, engine.Figure!.Plans[flatAt].List.Polylines.Length);
            Assert.Equal(
                new HitArea(HitAreaKind.Panel | HitAreaKind.Panel3D, new PanelId(spaceAt, 0)),
                engine.HitArea(new Vector2(200 + (400 * spaceAt), 200))
            );
            Assert.Equal(new HitArea(HitAreaKind.Panel, new PanelId(flatAt, 0)), engine.HitArea(new Vector2(200 + (400 * flatAt), 200)));
            var before = engine.CurrentView(new PanelId(flatAt, 0));
            engine.Views.ZoomAt(new PanelId(flatAt, 0), new Vector2(200 + (400 * flatAt), 200), 2, animate: false);
            engine.RenderFrame();
            Assert.NotEqual(before, engine.CurrentView(new PanelId(flatAt, 0)));
        }
    }

    /// <summary>
    /// A plot in three dimensions over a growing table shows all its rows, whatever its x is told to follow and with y told to
    /// fit (design §6.2 "追従").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An appendable table of 100 rows, x and y 0 to 99 and z 0 to 198; points in three dimensions; AutoRangeY; the full view,
    ///   the latest 10 of x, and the latest 10 rows.
    ///
    /// Steps:
    /// - Draw; append 100 rows more and draw; stop x and draw; append 100 rows more and draw; reset and draw.
    ///
    /// Expected:
    /// - Every frame draws every row while x follows. The full ranges of x and y are 0 to 99, then 0 to 199, then 0 to 299.
    ///   x follows until the stop, which leaves it from 0 to 199 with the last rows outside, and y and z following; it follows
    ///   again after the reset.
    /// </remarks>
    [Theory]
    [InlineData("full")]
    [InlineData("width")]
    [InlineData("rows")]
    public void SetFollow_ThreeDimensions_ShowsAllTheRows(string kind)
    {
        using var table = AppendableTable.Create().Add<double>("x").Add<double>("z").Build();
        var (x, z) = (table.Table.Col<double>("x"), table.Table.Col<double>("z"));
        Append();
        using var engine = new PlotEngine(new NullBackend(), 640, 480) { WaitsForIndexes = true };
        engine.Constraints.Add(new AutoRangeY(engine));
        engine.SetPlot(Plot.Create(table.Table).Point(x, x, z).Coord(Coord.Cartesian3D()).Build());
        engine.Views.SetFollow(
            kind switch
            {
                "full" => XFollow.Full,
                "width" => XFollow.LatestWidth(10),
                _ => XFollow.LatestRows(10),
            }
        );
        AssertAll(100);
        Append();
        AssertAll(200);
        engine.Views.StopFollowing(Panel, ViewAxes.X);
        AssertAll(200);
        Append();
        AssertAll(300, drawn: 200);
        Assert.False(engine.Views.IsFollowing(Panel, ViewAxes.X));
        Assert.True(engine.Views.IsFollowing(Panel, ViewAxes.Y | ViewAxes.Z));
        engine.Views.Reset(Panel, animate: false);
        AssertAll(300);
        Assert.True(engine.Views.IsFollowing(Panel));

        void Append()
        {
            var first = (int)table.Length;
            using var batch = table.BeginAppend(100);
            batch.Write(x, Enumerable.Range(first, 100).Select(i => (double)i).ToArray());
            batch.Write(z, Enumerable.Range(first, 100).Select(i => 2.0 * i).ToArray());
            batch.Commit();
        }

        void AssertAll(int rows, int? drawn = null)
        {
            _ = engine.CheckRows();
            engine.RenderFrame();
            Assert.Equal(drawn ?? rows, engine.Plan!.List.Markers3D.Length);
            foreach (var axis in (ViewAxes[])[ViewAxes.X, ViewAxes.Y])
            {
                var full = engine.FullRange(Panel, axis);
                Assert.Equal((0.0, rows - 1.0), (full.LowValue, full.HighValue));
            }
        }
    }

    private static void AssertRefused(PlotEngine engine)
    {
        var range = ViewRange.FromValues(0, 1);
        _ = Assert.Throws<ArgumentException>(() => engine.ViewToPixel(Panel, range, range));
        _ = Assert.Throws<ArgumentException>(() => engine.PixelToView(Panel, new Vector2(4, 4)));
        _ = Assert.Throws<ArgumentException>(() => engine.Views.SetView(Panel, new PanelView2D(range, range)));
        _ = Assert.Throws<ArgumentException>(() => engine.Select(Selection2D.Rectangle(Panel, range, range)));
        _ = Assert.Throws<ArgumentException>(() => engine.Measure(Measurement2D.OfRange(Panel, range)));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Column<double> _x = Column.Wrap(new double[] { 1, 2, 3 });
        private readonly Column<double> _z = Column.Wrap(new double[] { 10, 30, 20 });

        public Fixture()
        {
            var table = DataTable.Create().Add("x", _x).Add("z", _z).Build();
            Spec = Plot.Create(table)
                .Point(table.Col<double>("x"), table.Col<double>("x"), table.Col<double>("z"))
                .Coord(Coord.Cartesian3D())
                .Build();
            Engine = new PlotEngine(new NullBackend(), 640, 480) { WaitsForIndexes = true };
            Engine.SetPlot(Spec);
            Engine.RenderFrame();
        }

        public PlotSpec Spec { get; }

        public PlotEngine Engine { get; }

        public void Dispose()
        {
            Engine.Dispose();
            _x.Dispose();
            _z.Dispose();
        }
    }
}
