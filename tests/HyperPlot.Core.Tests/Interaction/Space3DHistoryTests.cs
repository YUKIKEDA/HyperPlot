using System.Numerics;
using HyperPlot.Interaction;

namespace HyperPlot.Tests;

/// <summary>
/// The history, the animation, and the links of the views in three dimensions (design §13.8 "行 K1 の履歴とリンク" and "カメラの補間",
/// row K1d).
/// </summary>
public sealed class Space3DHistoryTests
{
    private static readonly PanelId First = new(0, 0);
    private static readonly PanelId Second = new(1, 0);

    /// <summary>
    /// An entry of the history holds the ranges and the camera (design §13.8): a drag that turns is one, and so is a preset; a
    /// step back gives both back, and one forward again.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over points in three dimensions; no animation.
    ///
    /// Steps:
    /// - Turn by a drag of 8 moves; pan by a right drag; press 1; press Home by a double click; press Escape in the middle of
    ///   a turn. Go back 5 times and forward 5 times, reading the view after each.
    ///
    /// Expected:
    /// - 2, 3, 4, 5, and 6 entries. Each step gives the view that stood there, exactly. The turn Escape cuts stays where it was
    ///   cut, as a pan does.
    /// </remarks>
    [Fact]
    public void History_HoldsTheCameraWithTheRanges()
    {
        using var f = Space3DViewTests.Space();
        var views = new List<PanelView3D> { Space3DViewTests.View(f) };
        f.Drag(f.Middle, f.Middle + new Vector2(70, 40), steps: 8);
        Kept(2);
        f.Drag(f.Middle, f.Middle + new Vector2(30, -20), PointerButtons.Right);
        Kept(3);
        f.Key(PlotKey.D1);
        Kept(4);
        f.Settle();
        f.Drag(f.Middle, f.Middle, steps: 1);
        f.Drag(f.Middle, f.Middle, steps: 1);
        Kept(5);
        Assert.Equal(views[0], views[4]);
        _ = f.Engine.OnPointer(f.Pointer(PointerEventKind.Down, f.Middle, PointerButtons.Left));
        _ = f.Engine.OnPointer(f.Pointer(PointerEventKind.Move, f.Middle + new Vector2(40, 0)) with { Buttons = PointerButtons.Left });
        f.Key(PlotKey.Escape);
        _ = f.Engine.OnPointer(f.Pointer(PointerEventKind.Up, f.Middle + new Vector2(90, 0), PointerButtons.Left));
        Kept(6);
        Assert.Equal(-(Math.PI * 40 / f.Rect.Width), views[5].Camera.Azimuth - views[0].Camera.Azimuth, 6);

        for (var i = 4; i >= 0; i--)
        {
            Assert.True(f.Engine.Views.Back());
            Assert.Equal(views[i], Space3DViewTests.Shown(f));
        }

        Assert.False(f.Engine.Views.CanGoBack);
        for (var i = 1; i < 6; i++)
        {
            Assert.True(f.Engine.Views.Forward());
            Assert.Equal(views[i], Space3DViewTests.Shown(f));
        }

        void Kept(int entries)
        {
            views.Add(Space3DViewTests.Shown(f));
            Assert.Equal((entries, entries - 1), f.Engine.History);
            Assert.NotEqual(views[^2], views[^1]);
        }
    }

    /// <summary>
    /// The camera moves with the ranges for ZoomAnimation, the azimuth the short way, and ends at the value it goes to itself
    /// (design §13.8, Issue #509 Decision 29).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over points in three dimensions with an animation of 150 ms.
    ///
    /// Steps:
    /// - Turn the camera by 3 turns and 0.5 more, at once, and pan. Go to the full view, back, and forward, and back once more
    ///   to the turned view: read the view at 0, 50, 100, and 150 ms of each.
    ///
    /// Expected:
    /// - The turn and the pan are shown at once. In each animation the azimuth goes between its start and at most 0.5 from it,
    ///   by the cubic ease out, the elevation and the ranges by the same share, and at 150 ms the view is the destination's
    ///   value itself, whole turns and all. The change is told once, with the destination.
    /// </remarks>
    [Fact]
    public void Animation_TurnsTheShortWayAndEndsAtTheValue()
    {
        using var f = Space3DViewTests.Space();
        f.Engine.Options.ZoomAnimation = TimeSpan.FromMilliseconds(150);
        var full = Space3DViewTests.View(f);
        var width = f.Rect.Width;
        for (var i = 0; i < 6; i++)
        {
            f.Engine.Views.Rotate(First, new Vector2(-width, 0));
        }

        f.Engine.Views.Rotate(First, new Vector2((float)(-width * 0.5 / Math.PI), 20));
        f.Engine.Views.Pan(First, new Vector2(40, 0));
        var turned = Space3DViewTests.Shown(f);
        Assert.Equal((6 * Math.PI) + 0.5, turned.Camera.Azimuth - full.Camera.Azimuth, 6);
        (PanelView3D, PanelView3D, Action)[] moves =
        [
            (turned, full, () => f.Engine.Views.Reset(First)),
            (full, turned, () => f.Engine.Views.Back()),
            (turned, full, () => f.Engine.Views.Forward()),
            (full, turned, () => f.Engine.Views.Back()),
        ];
        foreach (var (from, to, act) in moves)
        {
            f.Changes.Clear();
            act();
            var sign = to == full ? -1 : 1;
            foreach (var t in (double[])[0, 1 / 3.0, 2 / 3.0])
            {
                var share = 1 - Math.Pow(1 - t, 3);
                var view = Space3DViewTests.Shown(f);
                Assert.Equal(from.Camera.Azimuth + (sign * 0.5 * share), view.Camera.Azimuth, 6);
                Assert.Equal(Between(from.Camera.Elevation, to.Camera.Elevation, share), view.Camera.Elevation, 9);
                Assert.Equal(Between(from.X.LowValue, to.X.LowValue, share), view.X.LowValue, 6);
                Assert.Equal(Between(from.Z.HighValue, to.Z.HighValue, share), view.Z.HighValue, 6);
                f.Time.Advance(TimeSpan.FromMilliseconds(50));
            }

            Assert.Equal(to, Space3DViewTests.Shown(f));
            Assert.Equal(to, Assert.Single(f.Changes).View);
        }

        static double Between(double from, double to, double share) => from + ((to - from) * share);
    }

    /// <summary>
    /// Between a perspective and the orthographic projection, the picture moves without a step (design §13.8, Issue #509
    /// Decision 36).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over points in three dimensions whose spec is orthographic, the animation 150 ms; a view with a field of
    ///   view of 1.5.
    ///
    /// Steps:
    /// - Go to the full view and back, a frame each 0.5 ms and one 0.01 ms before the end; project the box's corners.
    ///
    /// Expected:
    /// - No corner moves 5 pixels between two frames. The last frame before the end is within 0.01 pixels of the end, which has
    ///   the destination's projection itself; the frames between are in perspective.
    /// </remarks>
    [Fact]
    public void Animation_BetweenProjections_HasNoStep()
    {
        var flat = new Camera3D(0.4, 0.3, default);
        var lens = new Camera3D(0.4, 0.3, Projection3D.Perspective(1.5));
        using var f = Space3DViewTests.Space(flat);
        f.Engine.Views.SetView(First, Space3DViewTests.View(f) with { Camera = lens }, animate: false);
        f.Engine.Options.ZoomAnimation = TimeSpan.FromMilliseconds(150);
        f.Engine.RenderFrame();
        foreach (var (act, end) in ((Action, Camera3D)[])[(() => f.Engine.Views.Reset(First), flat), (() => f.Engine.Views.Back(), lens)])
        {
            var last = Corners(f);
            act();
            for (var i = 0; i < 300; i++)
            {
                f.Frame(i == 299 ? TimeSpan.FromMilliseconds(0.49) : TimeSpan.FromMilliseconds(0.5));
                Assert.False(Space3DViewTests.View(f).Camera.Projection.IsOrthographic);
                var corners = Corners(f);
                Assert.True(Farthest(last, corners) < 5, $"Frame {i} moved a corner {Farthest(last, corners)} pixels.");
                last = corners;
            }

            f.Frame(TimeSpan.FromMilliseconds(0.01));
            Assert.Equal(end, Space3DViewTests.View(f).Camera);
            Assert.True(Farthest(last, Corners(f)) < 0.01, "The end is a step from the frame before it.");
        }

        static Vector2[] Corners(EngineFixture f)
        {
            var box = f.Engine.Plan!.Guides.PanelAt(0).Box!.Value;
            return
            [
                .. Enumerable.Range(0, 8).Select(i => box.Project(new Double3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1))),
            ];
        }

        static float Farthest(Vector2[] a, Vector2[] b) => a.Zip(b, Vector2.Distance).Max();
    }

    /// <summary>
    /// Panels in three dimensions linked by View share the three ranges and the camera; a kind alone copies its part (design
    /// §13.8, Issue #509 Decision 7).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A figure of two plots of points in three dimensions with different cameras and z domains; no animation.
    ///
    /// Steps:
    /// - Link them by View, ViewZ, and Camera in turn; turn the first, then zoom it.
    ///
    /// Expected:
    /// - The second has the first's camera with View and Camera, its z range with View and ViewZ, its x and y with View, and
    ///   its own rest. Its changes are told with the reason Link, and its history stays.
    /// </remarks>
    /// <param name="kinds">What the group shares.</param>
    [Theory]
    [InlineData(LinkKinds.View)]
    [InlineData(LinkKinds.ViewZ)]
    [InlineData(LinkKinds.Camera)]
    public void Links_BetweenSpaces_ShareTheirParts(LinkKinds kinds)
    {
        using var f = Space3DViewTests.Space();
        var other = Space3DViewTests.Points(f.Table, new Camera3D(1, 0.1, default)) with { ScaleZ = Scale.Linear().WithDomain(-30, 30) };
        Link(f, kinds, f.Spec, other);
        var before = Of(f, Second);
        f.Engine.Views.Rotate(First, new Vector2(40, 10));
        f.Engine.Views.ZoomAt(First, default, 2);
        f.Engine.RenderFrame();
        var (first, second) = (Of(f, First), Of(f, Second));
        Assert.Equal((kinds & LinkKinds.Camera) != 0 ? first.Camera : before.Camera, second.Camera);
        Assert.Equal((kinds & LinkKinds.ViewZ) != 0 ? first.Z : before.Z, second.Z);
        Assert.Equal((kinds & LinkKinds.ViewX) != 0 ? first.X : before.X, second.X);
        Assert.Equal((kinds & LinkKinds.ViewY) != 0 ? first.Y : before.Y, second.Y);
        var linked = f.Changes.Where(c => c.Panel == Second).ToArray();
        Assert.Equal(kinds == LinkKinds.View ? 2 : 1, linked.Length);
        Assert.All(linked, c => Assert.Equal(ViewChangeReason.Link, c.Reason));
        Assert.Equal(1, f.Engine.HistoryOf(1).Count);
    }

    /// <summary>
    /// A panel in two dimensions and one in three share the x and the y ranges alone, either way, and only over the same kind
    /// of scale (design §13.8).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A figure of a line and of points in three dimensions, linked by All; no animation. Then the line over a log x.
    ///
    /// Steps:
    /// - Zoom the line; turn and zoom the points; select an x range on the line.
    ///
    /// Expected:
    /// - Each time the other has the same x and y, the same origins and differences. The points keep their z and their camera
    ///   when the line moves; a turn alone changes nothing of the line and tells nothing of it. The selection stays on the
    ///   line. With the log x, the y alone goes over.
    /// </remarks>
    [Fact]
    public void Links_BetweenAPlaneAndASpace_ShareXAndY()
    {
        using var f = Space3DViewTests.Space();
        var line = Plot.Create(f.Table).Line(f.Table.Col<double>("x"), f.Table.Col<float>("y")).ScaleY(Scale.Linear().WithDomain(-20, 20)).Build();
        Link(f, LinkKinds.All, line, f.Spec);
        var before = Of(f, Second);
        f.Engine.Views.ZoomAt(First, Middle(f, First), 2);
        f.Engine.RenderFrame();
        var flat = (PanelView2D)f.Engine.CurrentView(First);
        Assert.Equal(before with { X = flat.X, Y = flat.Y }, Of(f, Second));

        f.Changes.Clear();
        f.Engine.Views.Rotate(Second, new Vector2(40, 10));
        f.Engine.RenderFrame();
        Assert.Equal(Second, Assert.Single(f.Changes).Panel);
        Assert.Equal(flat, f.Engine.CurrentView(First));
        f.Engine.Views.ZoomAt(Second, default, 2);
        f.Engine.RenderFrame();
        Assert.Equal(new PanelView2D(Of(f, Second).X, Of(f, Second).Y), f.Engine.CurrentView(First));
        Assert.NotEqual(flat, f.Engine.CurrentView(First));

        f.Engine.Select(Selection2D.XRange(First, ViewRange.FromValues(400, 600)));
        f.Engine.RenderFrame();
        Assert.NotNull(f.Engine.Selection(0));
        Assert.Null(f.Engine.Selection(1));

        f.Engine.Links.Clear();
        Link(f, LinkKinds.All, line with { ScaleX = Scale.Log().WithDomain(1, 1000) }, f.Spec);
        before = Of(f, Second);
        f.Engine.Views.ZoomAt(First, Middle(f, First), 2);
        f.Engine.RenderFrame();
        Assert.Equal(before with { Y = ((PanelView2D)f.Engine.CurrentView(First)).Y }, Of(f, Second));
        Assert.NotEqual(before, Of(f, Second));
    }

    private static void Link(EngineFixture f, LinkKinds kinds, PlotSpec first, PlotSpec second)
    {
        f.Engine.SetFigure(Figure.HConcat(first, second));
        f.Engine.RenderFrame();
        f.Changes.Clear();
        var group = new LinkGroup(kinds);
        _ = group.Add(First);
        _ = group.Add(Second);
        f.Engine.Links.Add(group);
    }

    private static PanelView3D Of(EngineFixture f, PanelId panel) => (PanelView3D)f.Engine.CurrentView(panel);

    private static Vector2 Middle(EngineFixture f, PanelId panel)
    {
        var guide = f.Engine.Figure!.Plans[panel.Plot].Guides.PanelAt(panel.Panel);
        return new Vector2(guide.Left + (guide.Width / 2f), guide.Top + (guide.Height / 2f));
    }
}
