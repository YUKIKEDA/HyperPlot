using System.Numerics;
using HyperPlot.Interaction;

namespace HyperPlot.Tests;

/// <summary>
/// What the engine answers over a panel in three dimensions until row K1d brings its view, tools, and hits (design §13.2, Issue
/// #857): the calls of two dimensions refuse it or do nothing, and the plot still draws.
/// </summary>
public sealed class Space3DEngineTests
{
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>
    /// The calls that take a panel's x and y refuse a panel in three dimensions (Issue #509 Decision 27), and the ones that act
    /// on its axes do nothing.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine at 640 × 480 over three points in three dimensions, drawn once.
    ///
    /// Steps:
    /// - Call ViewToPixel, PixelToView, SetView, Select, and Measure; zoom, pan, and reset the panel; hit at its middle and at
    ///   its corner; draw.
    ///
    /// Expected:
    /// - ArgumentException from the first five. The view stays what it was, and no change is told. Both hits are the figure's.
    ///   The frame draws the three points.
    /// </remarks>
    [Fact]
    public void Calls_OfTwoDimensions_RefuseOrDoNothing()
    {
        using var f = new Fixture();
        var engine = f.Engine;
        var changes = 0;
        engine.ViewChanged += (in ViewChange _) => changes++;
        var before = engine.CurrentView(Panel);
        AssertRefused(engine);

        engine.Views.ZoomAt(Panel, new Vector2(320, 240), 2, animate: false);
        engine.Views.Pan(Panel, new Vector2(20, 10));
        engine.Views.ZoomToRect(Panel, new Vector2(100, 100), new Vector2(200, 200), animate: false);
        engine.Views.Reset(Panel, animate: false);
        engine.RenderFrame();
        Assert.Equal(before, engine.CurrentView(Panel));
        Assert.Equal(0, changes);
        Assert.Equal(3, engine.Plan!.List.Markers3D.Length);
        foreach (var pixel in (Vector2[])[new(320, 240), new(12, 470)])
        {
            Assert.Equal(new HitArea(HitAreaKind.Figure, Panel), engine.HitArea(pixel));
        }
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
    /// - ArgumentException from each. Every hit is the figure's: no panel and no axis. The larger frame draws the three points.
    /// </remarks>
    [Fact]
    public void Calls_PanelTooSmallForItsBox_AreRefused()
    {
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
                Assert.Equal(HitAreaKind.Figure, engine.HitArea(new Vector2((i % side) + 0.5f, (i / side) + 0.5f)).Kind);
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
    /// - Before the first frame of each, what the plot drawn before answers: ArgumentException, no change of the view, and the
    ///   figure; then the panel, and a value. After it, what the new one does.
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
        Assert.Equal(0, changes);
        Assert.Equal(HitAreaKind.Figure, engine.HitArea(middle).Kind);
        engine.RenderFrame();
        Assert.Equal(HitAreaKind.Panel, engine.HitArea(middle).Kind);
        var range = ViewRange.FromValues(1, 2);
        engine.Views.SetView(Panel, new PanelView2D(range, range), animate: false);

        engine.SetPlot(f.Spec);
        Assert.Equal(HitAreaKind.Panel, engine.HitArea(middle).Kind);
        _ = engine.PixelToView(Panel, middle);
        engine.RenderFrame();
        Assert.Equal(HitAreaKind.Figure, engine.HitArea(middle).Kind);
        AssertRefused(engine);
    }

    /// <summary>Between a figure of fewer plots and its first frame, a hit answers for the figure drawn, over every pixel.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A figure of three plots of two dimensions side by side, each with a title, at 640 × 480, drawn.
    ///
    /// Steps:
    /// - Hit every fourth pixel both ways; set a figure of the first two; hit the same pixels; draw.
    ///
    /// Expected:
    /// - The same areas before and after the figure is set, the third plot's panel, axes, and title among them. After the frame
    ///   no hit names a third plot.
    /// </remarks>
    [Fact]
    public void HitArea_BeforeTheFirstFrameOfFewerPlots_AnswersForTheFigureDrawn()
    {
        using var f = new Fixture();
        var (engine, x) = (f.Engine, f.Spec.Data.Col<double>("x"));
        var plot = Plot.Create(f.Spec.Data).Point(x, x).Title("Title").Build();
        engine.SetFigure(Figure.HConcat(plot, plot, plot));
        engine.RenderFrame();
        var drawn = Areas();
        Assert.Superset(
            new HashSet<HitAreaKind> { HitAreaKind.Panel, HitAreaKind.AxisX, HitAreaKind.AxisY, HitAreaKind.Title },
            drawn.Where(a => a.Panel.Plot == 2).Select(a => a.Kind).ToHashSet()
        );
        engine.SetFigure(Figure.HConcat(plot, plot));
        Assert.Equal(drawn, Areas());
        engine.RenderFrame();
        Assert.DoesNotContain(Areas(), a => a.Panel.Plot == 2);

        HitArea[] Areas() =>
            [.. Enumerable.Range(0, 160 * 120).Select(i => engine.HitArea(new Vector2(((i % 160) * 4) + 0.5f, ((i / 160) * 4) + 0.5f)))];
    }

    /// <summary>A link of views passes over a panel in three dimensions (Issue #373 Decision 2), and the panels of two dimensions share theirs.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A figure of a line in two dimensions, the fixture's plot, and the line again, over the same x and the same linear
    ///   scales; one group of View over all three.
    ///
    /// Steps:
    /// - Zoom the first; draw.
    ///
    /// Expected:
    /// - The third has the first's view. The second's is what it was, no change is told of it, and it draws its three points.
    /// </remarks>
    [Fact]
    public void Links_OfViews_PassOverThreeDimensions()
    {
        using var f = new Fixture();
        var t = f.Spec.Data;
        var flat = Plot.Create(t).Line(t.Col<double>("x"), t.Col<double>("z")).Build();
        using var engine = new PlotEngine(new NullBackend(), 900, 300) { WaitsForIndexes = true };
        engine.SetFigure(Figure.HConcat(flat, f.Spec, flat));
        engine.RenderFrame();
        var group = new LinkGroup(LinkKinds.View);
        for (var plot = 0; plot < 3; plot++)
        {
            _ = group.Add(new PanelId(plot, 0));
        }

        engine.Links.Add(group);
        var told = new List<int>();
        engine.ViewChanged += (in ViewChange change) => told.Add(change.Panel.Plot);
        var (full, space) = (engine.CurrentView(new PanelId(0, 0)), engine.CurrentView(new PanelId(1, 0)));
        engine.Views.ZoomAt(new PanelId(0, 0), new Vector2(150, 150), 2, animate: false);
        engine.RenderFrame();
        Assert.NotEqual(full, engine.CurrentView(new PanelId(0, 0)));
        Assert.Equal(engine.CurrentView(new PanelId(0, 0)), engine.CurrentView(new PanelId(2, 0)));
        Assert.Equal(space, engine.CurrentView(new PanelId(1, 0)));
        Assert.DoesNotContain(1, told);
        Assert.Equal(3, engine.Figure!.Plans[1].List.Markers3D.Length);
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
    /// - Three markers in three dimensions and a line each time; the hit is Figure in the first and Panel in the other; the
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
            Assert.Equal(new HitArea(HitAreaKind.Figure, new PanelId(spaceAt, 0)), engine.HitArea(new Vector2(200 + (400 * spaceAt), 200)));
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
    /// - Draw; append 100 rows more and draw; stop x and draw.
    ///
    /// Expected:
    /// - Every frame draws every row. The full ranges of x and y are 0 to 99, then 0 to 199. The stop does nothing.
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
        Assert.True(engine.Views.IsFollowing(Panel, ViewAxes.X));

        void Append()
        {
            var first = (int)table.Length;
            using var batch = table.BeginAppend(100);
            batch.Write(x, Enumerable.Range(first, 100).Select(i => (double)i).ToArray());
            batch.Write(z, Enumerable.Range(first, 100).Select(i => 2.0 * i).ToArray());
            batch.Commit();
        }

        void AssertAll(int rows)
        {
            _ = engine.CheckRows();
            engine.RenderFrame();
            Assert.Equal(rows, engine.Plan!.List.Markers3D.Length);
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
