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
    /// - On the panel in three dimensions, call ViewToPixel, a tool's PixelToView, SetView with a view of two dimensions,
    ///   ZoomToRect, and Select. On the one in two, call SetView with a view of three, and Rotate.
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
        var range = ViewRange.FromValues(0, 1);
        _ = Assert.Throws<ArgumentException>(() => engine.ViewToPixel(Panel, range, range));
        _ = Assert.Throws<ArgumentException>(() => engine.Views.SetView(Panel, new PanelView2D(range, range)));
        _ = Assert.Throws<ArgumentException>(() => engine.Views.ZoomToRect(Panel, new Vector2(100, 100), new Vector2(200, 200)));
        _ = Assert.Throws<ArgumentException>(() => engine.Select(Selection2D.Rectangle(Panel, range, range)));
        _ = Assert.Throws<ArgumentException>(() => new ToolContext(engine).PixelToView(Panel, new Vector2(320, 240)));
        engine.RenderFrame();
        Assert.Equal(before, engine.CurrentView(Panel));
        Assert.Equal(0, changes);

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
