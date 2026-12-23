using System.Numerics;
using HyperPlot.Interaction;

namespace HyperPlot.Tests;

/// <summary>
/// The calls between a plot, or a figure of as many plots, set and its first frame (design §7.1, §13.8): the pixels and the views are of the
/// layout drawn, so they answer as if nothing were set. The reference is a second engine that nothing is set to.
/// </summary>
public sealed class Space3DSetTests
{
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>A plot of the other number of dimensions changes no answer until its frame, which then shows it whole.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Two engines that draw the same plot, of three dimensions or of two, with a view of its own; no animation.
    ///
    /// Steps:
    /// - Set the plot of the other kind to one of them. Make the same calls to both: hit every eighth pixel, read the view and
    ///   the full ranges, and rotate, pan, zoom, turn the wheel, set a view, stop following, and go back.
    /// - Draw the one set.
    ///
    /// Expected:
    /// - The same answers, exceptions, and views after each call. After the frame, what an engine that draws only the new plot
    ///   answers: its full view with nothing in the places of z and the camera, or of the secondary scales.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Calls_BeforeTheFrameOfAnotherKind_AnswerForThePlotDrawn(bool space)
    {
        using var f = Drawn(space);
        using var twin = Drawn(space);
        using var other = Drawn(!space);
        foreach (var engine in (PlotEngine[])[f.Engine, twin.Engine])
        {
            engine.Views.ZoomAt(Panel, f.Middle, 2, animate: false);
            engine.RenderFrame();
        }

        f.Engine.SetPlot(other.Spec);
        AssertSame(f, twin, plots: 1);
        f.Engine.RenderFrame();
        Assert.Equal(other.Engine.TargetView(Panel), f.Engine.TargetView(Panel));
        AssertSame(f, other, plots: 1);
    }

    /// <summary>A figure of as many plots of the other kinds changes no answer until its frame, over the links between them as well.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Two engines that draw the same figure of three plots side by side, of three, two, and three dimensions, their views
    ///   and cameras linked; no animation.
    ///
    /// Steps:
    /// - Set a figure of plots of two, three, and two dimensions to one of the engines, and make the calls of the other test to
    ///   every plot of both. Draw the one set.
    ///
    /// Expected:
    /// - The same answers, exceptions, and views after each call. After the frame, what an engine that draws only the new
    ///   figure answers.
    /// </remarks>
    [Fact]
    public void Calls_BeforeTheFrameOfAFigureOfOtherKinds_AnswerForTheFigureDrawn()
    {
        using var f = Drawn(true);
        using var twin = Drawn(true);
        using var other = Drawn(true);
        Show(f, first: true);
        Show(twin, first: true);
        Show(other, first: false);
        f.Engine.SetFigure(FigureOf(f, first: false));
        AssertSame(f, twin, plots: 3);
        f.Engine.RenderFrame();
        AssertSame(f, other, plots: 3);

        static void Show(EngineFixture f, bool first)
        {
            f.Engine.SetFigure(FigureOf(f, first));
            f.Engine.RenderFrame();
            var group = new LinkGroup(LinkKinds.View | LinkKinds.Camera);
            for (var k = 0; k < 3; k++)
            {
                _ = group.Add(new PanelId(k, 0));
            }

            f.Engine.Links.Add(group);
        }
    }

    /// <summary>A drag of the camera turns the plot drawn until the frame of a plot without one, which ends it (design §6.1).</summary>
    /// <remarks>
    /// Preconditions:
    /// - A plot in three dimensions, dragged with the left button held.
    ///
    /// Steps:
    /// - Set a plot of two dimensions; move the pointer; draw; move it and release it.
    ///
    /// Expected:
    /// - The first move turns the camera. After the frame no tool holds the pointer, and the moves throw nothing and leave the
    ///   full view of an engine that draws only the new plot.
    /// </remarks>
    [Fact]
    public void Drag_AcrossAPlotOfTwoDimensions_EndsAtItsFrame()
    {
        using var f = Drawn(true);
        using var other = Drawn(false);
        var at = f.Middle;
        Assert.True(f.Engine.OnPointer(f.Pointer(PointerEventKind.Down, at, PointerButtons.Left)));
        Move(new Vector2(20, 10));
        var turned = Space3DViewTests.View(f).Camera;
        Assert.NotEqual(Camera3D.Default, turned);
        f.Engine.SetPlot(other.Spec);
        Move(new Vector2(40, 20));
        Assert.NotEqual(turned, Space3DViewTests.View(f).Camera);
        f.Engine.RenderFrame();
        Assert.Null(f.Engine.Captured);
        Move(new Vector2(60, 30));
        _ = f.Engine.OnPointer(f.Pointer(PointerEventKind.Up, at, PointerButtons.Left));
        Assert.Equal(other.Engine.TargetView(Panel), f.Engine.TargetView(Panel));

        void Move(Vector2 by) => f.Engine.OnPointer(f.Pointer(PointerEventKind.Move, at + by) with { Buttons = PointerButtons.Left });
    }

    /// <summary>
    /// A plot of the other number of dimensions keeps nothing of the one before while no layout of it is there yet: its layers
    /// are being made, or the target is too small (design §6.2, §13.8).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A plot of two dimensions with a secondary y, or of three, zoomed; no animation. The next plot, of the other kind, is
    ///   a line of groups, which a frame that does not wait makes off the frame, with both workers held; or the target is
    ///   shrunk to 12 × 12.
    ///
    /// Steps:
    /// - Set the next plot and draw. Read the full range and the view; rotate, pan, zoom, press the keys of a preset and of a
    ///   zoom, drag, and draw.
    /// - Reset the view, let the workers go on or give the target its size back, and draw until the layers are there.
    ///
    /// Expected:
    /// - The first frame has the mapping changed, a view told dropped, no full range, and the view of the next plot's spec:
    ///   its camera, or none. No call throws but a rotation of two dimensions, and no frame does.
    /// - At the end the view is the one of an engine that draws only the next plot.
    /// </remarks>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void OtherKind_BeforeItsFirstLayout_KeepsNothingOfThePlotBefore(bool space, bool making)
    {
        using var f = Drawn(space);
        var groups = Grouped();
        using var release = new ManualResetEventSlim();
        var next = Lines(groups, !space);
        using var other = new EngineFixture(make: _ => next);
        if (!space)
        {
            f.Engine.SetPlot(Lines(groups, space: false, grouped: false));
            f.Engine.RenderFrame();
        }

        f.Engine.Views.ZoomAt(Panel, f.Middle, 2, animate: false);
        f.Engine.RenderFrame();
        f.Changes.Clear();
        var held = Task.CompletedTask;
        try
        {
            if (making)
            {
                f.Engine.WaitsForIndexes = false;
                held = f.Pool.RunChunks(2, _ => release.Wait(TimeSpan.FromSeconds(60)), first: true);
            }
            else
            {
                f.Engine.Resize(12, 12, 1);
            }

            f.Engine.SetPlot(next);
            f.Engine.RenderFrame();
            Assert.True(f.Engine.Plan!.MappingChanged);
            Assert.Equal(!space, f.Engine.Plan.InSpace);
            Assert.Contains(f.Changes, change => change.Reason == ViewChangeReason.Spec);
            Assert.True(double.IsNaN(f.Engine.FullRange(Panel, ViewAxes.X).Lower));
            Assert.Equal(space ? null : Camera3D.Default, (f.Engine.CurrentView(Panel) as PanelView3D)?.Camera);

            var middle = new Vector2(f.Engine.Width / 2f, f.Engine.Height / 2f);
            if (space)
            {
                _ = Assert.Throws<ArgumentException>(() => f.Engine.Views.Rotate(Panel, new Vector2(3, 2)));
            }
            else
            {
                f.Engine.Views.Rotate(Panel, new Vector2(3, 2));
            }

            f.Engine.RenderFrame();
            Assert.False(f.Engine.Plan.MappingChanged);
            f.Engine.Views.Pan(Panel, new Vector2(3, 2));
            f.Engine.Views.ZoomAt(Panel, middle, 2, animate: false);
            _ = f.Key(PlotKey.D1);
            _ = f.Key(PlotKey.Plus);
            f.Drag(middle, middle + new Vector2(4, 3));
            f.Engine.RenderFrame();
            f.Engine.Views.Reset(Panel, animate: false);
        }
        finally
        {
            release.Set();
        }

        Assert.True(SpinWait.SpinUntil(() => held.IsCompleted, TimeSpan.FromSeconds(60)));
        f.Engine.Resize(EngineFixture.Width, EngineFixture.Height, 1);
        Eventually.True(
            () =>
            {
                f.Engine.RenderFrame();
                return !f.Engine.IsProvisional && !double.IsNaN(f.Engine.FullRange(Panel, ViewAxes.X).Lower);
            },
            "the layers"
        );
        Assert.Equal(other.Engine.CurrentView(Panel), f.Engine.CurrentView(Panel));
        Assert.Equal(other.Engine.FullRange(Panel, ViewAxes.X), f.Engine.FullRange(Panel, ViewAxes.X));
    }

    /// <summary>
    /// A drag held when the mapping changes ends at that frame though no view was dropped: the next moves and the release reach
    /// no tool of the kind before (design §6.1).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A plot of two dimensions at its full view, a rectangle zoom dragged with the right button; or one of three seen from
    ///   above, the camera dragged with the left button up past the top, where it stays. No view on either.
    ///
    /// Steps:
    /// - Set a plot of the other kind and draw; move the pointer and release it.
    ///
    /// Expected:
    /// - No tool holds the pointer after the frame, nothing throws, and the view is the full one of an engine that draws only
    ///   the new plot.
    /// </remarks>
    [Theory]
    [InlineData(false, PointerButtons.Right)]
    [InlineData(true, PointerButtons.Left)]
    public void Drag_WithNoView_EndsAtTheFrameOfTheOtherKind(bool space, PointerButtons button)
    {
        using var f = Drawn(space);
        using var other = Drawn(!space);
        if (space)
        {
            f.Engine.SetPlot(Space3DViewTests.Points(f.Table, new Camera3D(0, Math.PI / 2, Camera3D.Default.Projection)));
            f.Engine.RenderFrame();
        }

        var at = f.Middle;
        _ = f.Engine.OnPointer(f.Pointer(PointerEventKind.Down, at, button));
        Move(space ? new Vector2(0, 30) : new Vector2(40, 30));
        Assert.NotNull(f.Engine.Captured);
        f.Changes.Clear();
        f.Engine.SetPlot(other.Spec);
        f.Engine.RenderFrame();
        Assert.Empty(f.Changes);
        Assert.Null(f.Engine.Captured);
        Move(new Vector2(60, 40));
        _ = f.Engine.OnPointer(f.Pointer(PointerEventKind.Up, at + new Vector2(60, 40), button));
        f.Engine.RenderFrame();
        Assert.Equal(other.Engine.TargetView(Panel), f.Engine.TargetView(Panel));

        void Move(Vector2 by) => f.Engine.OnPointer(f.Pointer(PointerEventKind.Move, at + by) with { Buttons = button });
    }

    /// <summary>Another number of plots keeps no camera and no range of the plots before (design §6.2, §13.8).</summary>
    /// <remarks>
    /// Preconditions:
    /// - A figure of three plots in three dimensions, the first turned, panned, and zoomed.
    ///
    /// Steps:
    /// - Set a figure of two; ask for the first plot's view; draw; go back.
    ///
    /// Expected:
    /// - InvalidOperationException before the frame. After it, the view of an engine that draws only the new figure, and
    ///   nothing to go back to.
    /// </remarks>
    [Fact]
    public void AnotherNumberOfPlots_StartsAtTheCameraOfItsSpec()
    {
        using var f = Drawn(true);
        using var other = Drawn(true);
        f.Engine.SetFigure(Figure.HConcat(f.Spec, f.Spec, f.Spec));
        f.Engine.RenderFrame();
        f.Engine.Views.Rotate(Panel, new Vector2(30, 20));
        f.Engine.Views.Pan(Panel, new Vector2(30, 20));
        f.Engine.Views.ZoomAt(Panel, default, 2, animate: false);
        f.Engine.SetFigure(Figure.HConcat(f.Spec, f.Spec));
        _ = Assert.Throws<InvalidOperationException>(() => f.Engine.CurrentView(Panel));
        f.Engine.RenderFrame();
        other.Engine.SetFigure(Figure.HConcat(other.Spec, other.Spec));
        other.Engine.RenderFrame();
        Assert.Equal(other.Engine.CurrentView(Panel), f.Engine.CurrentView(Panel));
        Assert.False(f.Engine.Views.Back());
    }

    /// <summary>Makes the same calls to two engines, and compares what each answers or throws and the views it leaves.</summary>
    private static void AssertSame(EngineFixture f, EngineFixture twin, int plots)
    {
        var (seen, expected) = (Answers(f, plots), Answers(twin, plots));
        Assert.Equal(expected.Count, seen.Count);
        for (var i = 0; i < seen.Count; i++)
        {
            Assert.Equal(expected[i], seen[i]);
        }
    }

    private static List<(string Call, object? Answer)> Answers(EngineFixture f, int plots)
    {
        var (engine, answers) = (f.Engine, new List<(string, object?)>());
        var unit = ViewRange.FromValues(0, 1);
        for (var y = 0; y < EngineFixture.Height; y += 8)
        {
            for (var x = 0; x < EngineFixture.Width; x += 8)
            {
                answers.Add(($"hit {x}, {y}", engine.HitArea(new Vector2(x + 0.5f, y + 0.5f))));
            }
        }

        for (var k = 0; k < plots; k++)
        {
            var panel = new PanelId(k, 0);
            var pixel = new Vector2(EngineFixture.Width * (k + 0.5f) / plots, EngineFixture.Height / 2);
            foreach (var axis in (ViewAxes[])[ViewAxes.X, ViewAxes.Y, ViewAxes.X2, ViewAxes.Y2, ViewAxes.Z])
            {
                Ask($"full {axis}", () => engine.FullRange(panel, axis));
                Ask($"follows {axis}", () => engine.Views.IsFollowing(panel, axis));
            }

            Ask("pixel", () => new ToolContext(engine).PixelToView(panel, pixel));
            Ask("rotate", () => Do(() => engine.Views.Rotate(panel, new Vector2(30, 20))));
            Ask("pan", () => Do(() => engine.Views.Pan(panel, new Vector2(12, 7))));
            Ask("zoom", () => Do(() => engine.Views.ZoomAt(panel, pixel, 1.5, animate: false)));
            Ask("wheel", () => f.Wheel(pixel, 1));
            Ask("key", () => f.Key(PlotKey.Plus));
            Ask("view 2D", () => Do(() => engine.Views.SetView(panel, new PanelView2D(unit, unit), animate: false)));
            Ask("view 3D", () => Do(() => engine.Views.SetView(panel, new PanelView3D(unit, unit, unit, Camera3D.Default), animate: false)));
            Ask("back", () => engine.Views.Back());
            Ask("reset", () => Do(() => engine.Views.Reset(panel, animate: false)));
            Ask("stop", () => Do(() => engine.Views.StopFollowing(panel, ViewAxes.All)));

            void Ask(string call, Func<object?> ask)
            {
                object? answer;
                try
                {
                    answer = ask();
                }
                catch (ArgumentException e)
                {
                    answer = e.GetType();
                }

                answers.Add(($"{k}: {call}", answer));
                for (var other = 0; other < plots; other++)
                {
                    answers.Add(($"{k}: {call}, view {other}", engine.TargetView(new PanelId(other, 0))));
                    answers.Add(($"{k}: {call}, shown {other}", engine.CurrentView(new PanelId(other, 0))));
                }
            }
        }

        return answers;

        static object? Do(Action action)
        {
            action();
            return null;
        }
    }

    private static DataTable Grouped()
    {
        var y = new float[1000];
        var group = new string?[y.Length];
        for (var i = 0; i < y.Length; i++)
        {
            (y[i], group[i]) = (MathF.Sin(i * 0.02f) * 10, i % 2 == 0 ? "a" : "b");
        }

        return DataTable.Create().Add("x", Column.Uniform(0, 1, y.Length)).Add("y", Column.Wrap(y)).Add("g", Column.Categorical(group)).Build();
    }

    /// <summary>Returns a line of groups in three dimensions or in two, there beside one over a secondary y.</summary>
    private static PlotSpec Lines(DataTable t, bool space, bool grouped = true)
    {
        var (x, y) = (t.Col<double>("x"), t.Col<float>("y"));
        Action<LineBuilder> split = l => _ = grouped ? l.Group(t.Cat("g")) : l;
        return space
            ? Plot.Create(t).Line(x, y, y, split).Coord(Coord.Cartesian3D(Camera3D.Default)).Build()
            : Plot.Create(t).Line(x, y, split).Line(x, y, l => l.SecondaryY()).ScaleY2(Scale.Linear().WithDomain(0, 100)).Build();
    }

    private static EngineFixture Drawn(bool space)
    {
        var f = new EngineFixture(make: t => Spec(t, space));
        f.Engine.Options.ZoomAnimation = TimeSpan.Zero;
        return f;
    }

    private static PlotSpec Spec(DataTable table, bool space) =>
        space
            ? Space3DViewTests.Points(table, Camera3D.Default)
            : Plot.Create(table).Line(table.Col<double>("x"), table.Col<float>("y")).ScaleY(Scale.Linear().WithDomain(-20, 20)).Title("Flat").Build();

    /// <summary>Returns three plots side by side, of three and of two dimensions in turn.</summary>
    private static ConcatFigureSpec FigureOf(EngineFixture f, bool first) =>
        Figure.HConcat(Spec(f.Table, first), Spec(f.Table, !first), Spec(f.Table, first));
}
