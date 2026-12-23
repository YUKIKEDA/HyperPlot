using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The selections of a layer of more than 131,072 elements (design §6.4, §5.5.3 "行 R3e3 の大きなデータの道", Issue #504 Decision
/// 24): the rows, which the columns alone give whatever the frame draws, and a click on an element or on a pixel of the density.
/// </summary>
[Collection("Large data")]
public sealed class ElementSelectionTests
{
    private const int Rows = 140_000;

    private static readonly PanelId Panel = new(0, 0);

    /// <summary>
    /// A rectangle, an x range, and a lasso answer with the same rows over the elements and over their density: those that a
    /// layer of few elements answers with.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 140,000 rows of the scene, some without a y; an engine that waits, drawing the whole view as a density, or a view of x
    ///   in [40, 45], of y in [40, 42] over categories, as elements.
    ///
    /// Steps:
    /// - Select [41, 43] × [20, 60], or the positions [0.9, 2.9] of the bands × [20, 60]; the same x range; and over numbers the
    ///   triangle (30, 10), (60, 10), (45, 90). Ask the rows of layer 0.
    ///
    /// Expected:
    /// - The rectangle: a rect that meets it; a bar or an error bar whose x lies in it, or whose category is the second or the
    ///   third, and whose span from the baseline or to its other end meets it. The x range: as the rectangle without y. The
    ///   lasso: the elements whose middle, of the span for a bar and an error bar, lies in it. A segment and a rule: none.
    /// </remarks>
    [Theory]
    [InlineData(ElementGeom.Rect, false)]
    [InlineData(ElementGeom.Rect, true)]
    [InlineData(ElementGeom.Bar, false)]
    [InlineData(ElementGeom.Bar, true)]
    [InlineData(ElementGeom.ErrorBar, false)]
    [InlineData(ElementGeom.ErrorBar, true)]
    [InlineData(ElementGeom.CategoryBar, false)]
    [InlineData(ElementGeom.CategoryBar, true)]
    [InlineData(ElementGeom.CategoryErrorBar, false)]
    [InlineData(ElementGeom.CategoryErrorBar, true)]
    [InlineData(ElementGeom.Segment, false)]
    [InlineData(ElementGeom.Segment, true)]
    [InlineData(ElementGeom.Rule, false)]
    [InlineData(ElementGeom.Rule, true)]
    public void SelectedRows_AreTheColumns(ElementGeom geom, bool density)
    {
        using var scene = new ElementScene(Rows, gaps: true);
        using var fixture = Drawn(scene, geom, density);
        var engine = fixture.Engine;
        var bands = ElementScene.OverCategories(geom);
        var answers = geom is not (ElementGeom.Segment or ElementGeom.Rule);
        var (x, y) = (bands ? (0.9, 2.9) : (41.0, 43.0), (20.0, 60.0));
        var (rangeX, rangeY) = (ViewRange.FromValues(x.Item1, x.Item2), ViewRange.FromValues(20.0, 60.0));

        engine.Select(Selection2D.Rectangle(Panel, rangeX, rangeY));
        Same(engine, row => answers && Meets(scene, geom, row, x, y));

        engine.Select(Selection2D.XRange(Panel, rangeX));
        if (!bands && geom is ElementGeom.Bar or ElementGeom.ErrorBar)
        {
            // Over a sorted x the rows are a run, which the search of x alone finds: a row without a y is in it (design §6.4).
            var run = SelectedRows(engine);
            var held = Enumerable.Range(0, Rows).Where(row => Center(scene, row) is >= 41 and <= 43).ToArray();
            Assert.Equal([(held[0], held[^1] + 1L)], run.Ranges());
        }
        else
        {
            Same(engine, row => answers && Meets(scene, geom, row, x, (double.NegativeInfinity, double.PositiveInfinity)));
        }

        if (bands)
        {
            return;
        }

        Vector2[] triangle = [new(0, 0), new(1, 0), new(0.5f, 1)];
        engine.Select(Selection2D.Lasso(Panel, ViewRange.FromValues(30.0, 60.0), ViewRange.FromValues(10.0, 90.0), triangle));
        Same(engine, row =>
        {
            var (x0, y0, x1, y1) = Ends(scene, geom, row);
            var (u, v) = ((((x0 + x1) / 2) - 30) / 30, (((y0 + y1) / 2) - 10) / 80);
            return answers && v >= 0 && v <= 1 && u >= v / 2 && u <= 1 - (v / 2);
        });
    }

    /// <summary>
    /// A click on an element selects its row, and one on a pixel of the density the pixel's range, whose rows are those of the
    /// rectangle (Issue #504 Decision 24).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - As for the rows; the default tools, whose click with Shift selects points.
    ///
    /// Steps:
    /// - Click with Shift at 20 seeded pixels of the panel that a hit test finds something under, clearing the selection
    ///   between them.
    ///
    /// Expected:
    /// - Over elements, a selection of Points of the hit's row, whose rows are that row alone.
    /// - Over a density, a Rectangle of the range of the pixel, and the rows of its elements by the rules of a rectangle: every
    ///   rect that meets the pixel, one at least, and the bars whose x lies in it.
    /// </remarks>
    [Theory]
    [InlineData(ElementGeom.Rect, false)]
    [InlineData(ElementGeom.Rect, true)]
    [InlineData(ElementGeom.Bar, false)]
    [InlineData(ElementGeom.Bar, true)]
    public void Click_SelectsTheElementOrThePixel(ElementGeom geom, bool density)
    {
        using var scene = new ElementScene(Rows, gaps: true);
        using var fixture = Drawn(scene, geom, density);
        var engine = fixture.Engine;
        var random = new Random(4);
        var hits = new SeriesHit[4];
        var clicks = 0;
        for (var i = 0; i < 400 && clicks < 20; i++)
        {
            var at = new Vector2(
                fixture.Rect.Left + random.Next(fixture.Rect.Width) + 0.5f,
                fixture.Rect.Top + random.Next(fixture.Rect.Height) + 0.5f
            );
            if (engine.HitTest(at, 1, HitMode.XY, hits) == 0)
            {
                continue;
            }

            clicks++;
            engine.ClearSelection();
            engine.OnPointer(fixture.Pointer(PointerEventKind.Down, at, PointerButtons.Left, ModifierKeys.Shift));
            engine.OnPointer(fixture.Pointer(PointerEventKind.Up, at, PointerButtons.Left, ModifierKeys.Shift));
            fixture.Time.Advance(TimeSpan.FromSeconds(1));
            var selection = Assert.IsType<Selection2D>(engine.Selection(0));
            if (!density)
            {
                Assert.Equal(SelectionKind.Points, selection.Kind);
                var point = Assert.Single(selection.Points.ToArray());
                Assert.True(point.Row >= 0);
                Assert.Equal([(point.Row, point.Row + 1)], SelectedRows(engine).Ranges());
                continue;
            }

            Assert.Equal(SelectionKind.Rectangle, selection.Kind);
            Assert.True(engine.Plan!.HitBinRange(hits[0], out var x, out var y));
            Assert.Equal((x, y), (selection.X, selection.Y));
            Assert.Equal(100.0 / fixture.Rect.Width, x.Upper - x.Lower, 1e-9);
            Assert.Equal(100.0 / fixture.Rect.Height, y.Upper - y.Lower, 1e-9);
            var rows = Same(engine, row =>
                Meets(scene, geom, row, (x.Origin + x.Lower, x.Origin + x.Upper), (y.Origin + y.Lower, y.Origin + y.Upper))
            );
            Assert.True(rows > 0 || geom == ElementGeom.Bar);
        }

        Assert.Equal(20, clicks);
    }

    private static EngineFixture Drawn(ElementScene scene, ElementGeom geom, bool density)
    {
        var fixture = new EngineFixture();
        var engine = fixture.Engine;

        // The time to draw them is another test's (ElementBudgetTests): the number of the elements alone decides here.
        fixture.Backend.Tick.GpuTimeScale = 0.01;
        engine.SetPlot(scene.Spec(geom, scene.Layer(geom, colored: true)));
        engine.RenderFrame();
        if (!density)
        {
            var view = (PanelView2D)engine.CurrentView(Panel);
            var near = ElementScene.OverCategories(geom)
                ? new PanelView2D(view.X, ViewRange.FromValues(40.0, 42.0))
                : new PanelView2D(ViewRange.FromValues(40.0, 45.0), view.Y);
            engine.Views.SetView(Panel, near);
            engine.RenderFrame();
        }

        Assert.Equal(density, !((IndexedElementPlan)engine.Plan!.Layers[0]).Panel.ShowsElements);
        return fixture;
    }

    private static RowSelection SelectedRows(PlotEngine engine) => engine.SelectedRowsAsync(0, 0).AsTask().GetAwaiter().GetResult();

    // Checks the selected rows against every row of the scene, and returns their number.
    private static int Same(PlotEngine engine, Func<int, bool> holds)
    {
        var selected = SelectedRows(engine);
        Assert.False(selected.Derived);
        var expected = 0;
        for (var row = 0; row < Rows; row++)
        {
            var held = holds(row);
            Assert.True(held == selected.Contains(row), $"Row {row} is {(held ? "not " : string.Empty)}selected.");
            expected += held ? 1 : 0;
        }

        Assert.Equal(expected, selected.Count);
        return expected;
    }

    private static double Center(ElementScene scene, int row) => scene.Places(ElementGeom.Rule, row, static x => x, static y => y).X0;

    // The box a selection reads of an element: a bar is a line at its x. Over categories x is the middle of the band's position.
    private static (double X0, double Y0, double X1, double Y1) Ends(ElementScene scene, ElementGeom geom, int row)
    {
        var (x0, y0, x1, y1) = scene.Places(geom, row, static x => x, static y => y);
        return ElementScene.OverCategories(geom) ? ((row % 5) + 0.4, y0, (row % 5) + 0.4, y1)
            : geom == ElementGeom.Bar ? (Center(scene, row), y0, Center(scene, row), y1)
            : (x0, y0, x1, y1);
    }

    private static bool Meets(ElementScene scene, ElementGeom geom, int row, (double Low, double High) x, (double Low, double High) y)
    {
        var (x0, y0, x1, y1) = Ends(scene, geom, row);
        return Math.Max(x0, x1) >= x.Low && Math.Min(x0, x1) <= x.High && Math.Max(y0, y1) >= y.Low && Math.Min(y0, y1) <= y.High;
    }
}
