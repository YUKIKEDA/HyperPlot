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
