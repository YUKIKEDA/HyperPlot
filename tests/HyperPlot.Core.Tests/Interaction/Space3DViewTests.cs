using System.Numerics;
using HyperPlot.Interaction;

namespace HyperPlot.Tests;

/// <summary>
/// The views and the tools of a panel in three dimensions (design §13.8 "行 K1 の操作", row K1d): what each input moves, by how
/// much, and what it leaves.
/// </summary>
public sealed class Space3DViewTests
{
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>A view is read and changed by its own number of dimensions alone, in a notice and in a constraint (design §13.2).</summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over points in three dimensions and one over a line, each with a constraint that tries every call; no
    ///   animation.
    ///
    /// Steps:
    /// - Pan each; read the notice and the proposal with TryGet2D and TryGet3D; call the Set of the other kind; then have the
    ///   constraint change the view in three dimensions, and refuse one.
    ///
    /// Expected:
    /// - In three dimensions TryGet3D is true with the panel's view and TryGet2D false; in two the other way round, a failed
    ///   one giving default values. Set2D in three dimensions and Set3D in two throw InvalidOperationException; Set3D with a
    ///   range upside down throws ArgumentException. The view the constraint set is the one shown; the one refused changes
    ///   nothing and is not told.
    /// </remarks>
    [Fact]
    public void Views_AreReadAndSetByTheirOwnKind()
    {
        using var f = Space();
        var unit = ViewRange.FromValues(0, 1);
        var target = new PanelView3D(unit, ViewRange.FromValues(2, 3), ViewRange.FromValues(4, 6), new Camera3D(1, 0.5, default));
        var asked = 0;
        var refuse = false;
        f.Engine.Constraints.Add(
            new Constraint(p =>
            {
                asked++;
                Assert.False(p.TryGet2D(out var px, out var py));
                Assert.Equal((default, default), (px, py));
                Assert.True(p.TryGet3D(out _, out _, out _, out var camera));
                Assert.Equal(Camera3D.Default, camera);
                _ = Assert.Throws<InvalidOperationException>(() => p.Set2D(unit, unit));
                _ = Assert.Throws<ArgumentException>(() => p.Set3D(unit, unit, ViewRange.FromValues(1, 0), camera));
                p.Set3D(target.X, target.Y, target.Z, target.Camera);
                return !refuse;
            })
        );
        refuse = true;
        f.Engine.Views.Pan(Panel, new Vector2(10, 0));
        Assert.Empty(f.Changes);
        refuse = false;
        f.Engine.Views.Pan(Panel, new Vector2(10, 0));
        f.Engine.RenderFrame();
        Assert.Equal(2, asked);
        Assert.Equal(target, View(f));
        var change = Assert.Single(f.Changes);
        Assert.False(change.TryGet2D(out var cx, out var cy));
        Assert.Equal((default, default), (cx, cy));
        Assert.True(change.TryGet3D(out var x, out var y, out var z, out var told));
        Assert.Equal(target, new PanelView3D(x, y, z, told));
        Assert.Equal(target, change.View);

        using var flat = new EngineFixture();
        flat.Engine.Constraints.Add(
            new Constraint(p =>
            {
                Assert.True(p.TryGet2D(out _, out _));
                Assert.False(p.TryGet3D(out var px, out var py, out var pz, out var camera));
                Assert.Equal((default, default, default, default), (px, py, pz, camera));
                _ = Assert.Throws<InvalidOperationException>(() => p.Set3D(unit, unit, unit, Camera3D.Default));
                return true;
            })
        );
        flat.Engine.Views.Pan(EngineFixture.Panel, new Vector2(10, 0));
        change = Assert.Single(flat.Changes);
        Assert.True(change.TryGet2D(out _, out _));
        Assert.False(change.TryGet3D(out _, out _, out _, out _));
        _ = Assert.IsType<PanelView2D>(change.View);
    }

    /// <summary>
    /// A left drag turns the camera as if the pointer held the box (design §13.8, Issue #509 Decision 28): the panel's width to
    /// the right takes π from the azimuth, and its height upward takes π from the elevation, which stops at ±π/2, while the
    /// azimuth goes on.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over points in three dimensions; the camera at azimuth 0.3 and elevation 0.2, in perspective.
    ///
    /// Steps:
    /// - Drag by the left button right and up by known pixels; then down by more than the panel's height, from the middle and
    ///   past its edge; then up as far; then turn by Rotate three widths to the left four times.
    ///
    /// Expected:
    /// - The azimuth is 0.3 − π · dx / width and the elevation 0.2 + π · dy / height, y down; then the elevation is π/2, and
    ///   then −π/2. After the turns the azimuth is 12π more. The ranges and the projection never change.
    /// </remarks>
    [Fact]
    public void LeftDrag_TurnsTheCamera()
    {
        using var f = Space(new Camera3D(0.3, 0.2, Projection3D.Perspective(1)));
        var (_, _, width, height) = f.Rect;
        var before = View(f);
        f.Drag(f.Middle, f.Middle + new Vector2(60, -20));
        f.Engine.RenderFrame();
        var camera = View(f).Camera;
        Assert.Equal(0.3 - (Math.PI * 60 / width), camera.Azimuth, 6);
        Assert.Equal(0.2 - (Math.PI * 20 / height), camera.Elevation, 6);
        f.Drag(f.Middle, f.Middle + new Vector2(0, 2 * height));
        Assert.Equal(Math.PI / 2, Target(f).Camera.Elevation);
        f.Drag(f.Middle, f.Middle - new Vector2(0, 2 * height));
        Assert.Equal(-Math.PI / 2, Target(f).Camera.Elevation);
        var azimuth = Target(f).Camera.Azimuth;
        for (var i = 0; i < 4; i++)
        {
            f.Engine.Views.Rotate(Panel, new Vector2(-3 * width, 0));
        }

        f.Engine.RenderFrame();
        var after = View(f);
        Assert.Equal(azimuth + (12 * Math.PI), after.Camera.Azimuth, 9);
        Assert.Equal((before.X, before.Y, before.Z, before.Camera.Projection), (after.X, after.Y, after.Z, after.Camera.Projection));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => f.Engine.Views.Rotate(Panel, new Vector2(float.NaN, 0)));
    }

    /// <summary>
    /// A drag by the right or the middle button moves the ranges so that the data at the depth of the box's center follow the
    /// pointer (design §13.8), and leaves the camera and each range's width.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines over points in three dimensions, orthographic and in perspective, with x running down, and with a box of 4 to
    ///   2 to 1.
    ///
    /// Steps:
    /// - Drag by (37, −23) pixels; project the values that were at the box's center, through the new view.
    ///
    /// Expected:
    /// - They lie (37, −23) pixels from the center, within 0.01. The camera and the widths are what they were. A drag on the
    ///   whole panel moves each axis by what a pan of that axis alone does.
    /// </remarks>
    /// <param name="button">The button.</param>
    /// <param name="orthographic">Whether the projection is orthographic.</param>
    /// <param name="reversed">Whether x runs down.</param>
    /// <param name="flatBox">Whether the box is 4 to 2 to 1.</param>
    [Theory]
    [InlineData(PointerButtons.Right, true, false, false)]
    [InlineData(PointerButtons.Right, false, false, false)]
    [InlineData(PointerButtons.Middle, false, true, false)]
    [InlineData(PointerButtons.Middle, true, true, true)]
    [InlineData(PointerButtons.Right, false, false, true)]
    public void PanDrag_MovesTheDataWithThePointer(PointerButtons button, bool orthographic, bool reversed, bool flatBox)
    {
        var camera = new Camera3D(-0.7, 0.4, orthographic ? default : Projection3D.Perspective(1.2));
        PlotSpec Make(DataTable t) =>
            Points(t, camera) with
            {
                ScaleX = Scale.Linear().WithDomain(0, 1000) with { Reverse = reversed },
                Coord = Coord.Cartesian3D(camera) with { BoxRatio = flatBox ? (4, 2, 1) : (1, 1, 1) },
            };
        using var f = new EngineFixture(make: Make);
        var before = View(f);
        var move = new Vector2(37, -23);
        f.Drag(f.Middle, f.Middle + move, button);
        f.Engine.RenderFrame();
        var after = View(f);
        var box = f.Engine.Plan!.Guides.PanelAt(0).Box!.Value;
        var center = box.Project(default);
        var at = box.Project(
            new Double3((reversed ? -1 : 1) * Share(after.X, Middle(before.X)), Share(after.Y, Middle(before.Y)), Share(after.Z, Middle(before.Z)))
        );
        Assert.Equal(move.X, at.X - center.X, 0.01f);
        Assert.Equal(move.Y, at.Y - center.Y, 0.01f);
        Assert.Equal(before.Camera, after.Camera);
        Assert.Equal(Width(before.X), Width(after.X), 9);
        Assert.Equal(Width(before.Y), Width(after.Y), 9);
        Assert.Equal(Width(before.Z), Width(after.Z), 9);

        using var single = new EngineFixture(make: Make);
        single.Engine.Views.Pan(Panel, move, ViewAxes.Y);
        single.Engine.RenderFrame();
        Assert.Equal(before with { Y = View(single).Y }, View(single));
        Assert.Equal(after.Y.LowValue, View(single).Y.LowValue, 9);

        static double Share(in ViewRange range, double value) => ((value - range.LowValue) / Width(range) * 2) - 1;
    }

    /// <summary>
    /// A wheel and a pinch zoom the three ranges by one factor about the box's center, wherever the pointer is, and a two-finger
    /// scroll pans (design §13.8).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines over points in three dimensions; no animation.
    ///
    /// Steps:
    /// - Turn the wheel by 2 notches at the middle, and in another engine near a corner; pinch by 1.5; scroll by (30, 10), and
    ///   in another engine pan by it; press Plus and Minus.
    ///
    /// Expected:
    /// - After the wheel each range has its middle, and its width over 1.2²; the two engines have the same view. The pinch
    ///   divides the widths by 1.5. The scroll and the pan give the same view. Plus divides the widths by 1.25, and Minus
    ///   gives them back. The camera never changes.
    /// </remarks>
    [Fact]
    public void WheelPinchAndKeys_ZoomAboutTheCenter()
    {
        using var f = Space();
        using var other = Space();
        var before = View(f);
        Assert.True(f.Wheel(f.Middle, 2));
        Assert.True(other.Wheel(new Vector2(other.Rect.Left + 3, other.Rect.Top + 3), 2));
        AssertZoomed(before, Shown(f), 1.2 * 1.2);
        Assert.Equal(View(f), Shown(other));

        Assert.True(f.Engine.OnGesture(new GestureEvent(GestureKind.Pinch, f.Middle + new Vector2(20, 30), 1.5, default, f.Time.GetTimestamp())));
        AssertZoomed(before, Shown(f), 1.2 * 1.2 * 1.5);

        Assert.True(other.Engine.OnGesture(new GestureEvent(GestureKind.Pinch, other.Middle, 1.5, default, other.Time.GetTimestamp())));
        Assert.True(f.Engine.OnGesture(new GestureEvent(GestureKind.Scroll, f.Middle, 1, new Vector2(30, 10), f.Time.GetTimestamp())));
        other.Engine.Views.Pan(Panel, new Vector2(30, 10));
        Assert.Equal(Shown(f), Shown(other));
        Assert.NotEqual(Middle(before.X), Middle(View(f).X));

        f.Key(PlotKey.Home);
        f.Key(PlotKey.Plus);
        AssertZoomed(before, Shown(f), 1.25);
        f.Key(PlotKey.Minus);
        AssertZoomed(before, Shown(f), 1);

        static void AssertZoomed(PanelView3D from, PanelView3D to, double factor)
        {
            foreach (var (a, b) in ((ViewRange, ViewRange)[])[(from.X, to.X), (from.Y, to.Y), (from.Z, to.Z)])
            {
                Assert.Equal(Middle(a), Middle(b), 9);
                Assert.Equal(Width(a) / factor, Width(b), 9);
            }

            Assert.Equal(from.Camera, to.Camera);
        }
    }

    /// <summary>An arrow moves the view as a drag of a tenth of the panel does (design §13.8).</summary>
    /// <remarks>
    /// Preconditions:
    /// - Two engines over points in three dimensions.
    ///
    /// Steps:
    /// - Press each arrow in one, and pan the other by a tenth of the panel's width or height the other way.
    ///
    /// Expected:
    /// - The same view after each, another than before it.
    /// </remarks>
    [Fact]
    public void Arrows_PanATenthOfThePanel()
    {
        using var f = Space();
        using var other = Space();
        var (_, _, width, height) = f.Rect;
        (PlotKey, Vector2)[] presses =
        [
            (PlotKey.Left, new Vector2(0.1f * width, 0)),
            (PlotKey.Up, new Vector2(0, 0.1f * height)),
            (PlotKey.Right, new Vector2(-0.1f * width, 0)),
            (PlotKey.Down, new Vector2(0, -0.1f * height)),
        ];
        foreach (var (key, move) in presses)
        {
            var before = View(f);
            Assert.True(f.Key(key));
            other.Engine.Views.Pan(Panel, move);
            Assert.NotEqual(before, Shown(f));
            Assert.Equal(View(f), Shown(other));
        }
    }

    /// <summary>
    /// The labels and the title of an axis are its band (design §13.8): the place is the axis, a wheel zooms it alone, a left
    /// drag moves it alone, and a double click there shows the full view.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines over points in three dimensions whose axes are titled; no animation. Then a theme without axes.
    ///
    /// Steps:
    /// - Read the place at the middle of each text beside the box and between them; for each axis, turn the wheel over its
    ///   first label and over its title, drag there by the left button, and double click there.
    ///
    /// Expected:
    /// - Each axis has labels and one title, whose texts are the ones drawn. Their places are AxisX, AxisY, or AxisZ; the
    ///   panel's middle is Panel | Panel3D, and with no axes drawn, so is all of it. The wheel and the drag change the range of
    ///   that axis and nothing else, the wheel about its middle; the double click gives back the first view.
    /// </remarks>
    [Fact]
    public void AxisBands_MoveTheirAxisAlone()
    {
        using var f = Space();
        var kinds = (HitAreaKind[])[HitAreaKind.AxisX, HitAreaKind.AxisY, HitAreaKind.AxisZ];
        var texts = f.Engine.Plan!.Guides.PanelAt(0).BoxTexts.ToArray();
        Assert.Equal(f.Engine.Plan.List.Texts.Length, texts.Length);
        Assert.Equal(new HitArea(HitAreaKind.Panel | HitAreaKind.Panel3D, Panel), f.Engine.HitArea(f.Middle));
        var full = View(f);
        for (var axis = 0; axis < 3; axis++)
        {
            Assert.True(texts.Count(t => t.Axis == axis && !t.IsTitle) > 1, $"Axis {axis} has no two labels.");
            _ = Assert.Single(texts, t => t.Axis == axis && t.IsTitle);
            foreach (var text in (BoxText3D[])[texts.First(t => t.Axis == axis && !t.IsTitle), texts.First(t => t.Axis == axis && t.IsTitle)])
            {
                var at = (text.Low + text.High) / 2;
                Assert.Equal(new HitArea(kinds[axis], Panel), f.Engine.HitArea(at));
                Assert.True(f.Wheel(at, 1));
                var zoomed = Shown(f);
                AssertOnly(axis, full, zoomed);
                Assert.Equal(Middle(Of(full, axis)), Middle(Of(zoomed, axis)), 9);
                Assert.Equal(Width(Of(full, axis)) / 1.2, Width(Of(zoomed, axis)), 9);
                f.Engine.Views.Reset(Panel, animate: false);
                f.Engine.RenderFrame();

                f.Drag(at, at + new Vector2(31, 17));
                AssertOnly(axis, full, Shown(f));
                Assert.NotEqual(Of(full, axis), Of(View(f), axis));
                f.Engine.Views.Rotate(Panel, new Vector2(50, 0));
                f.Engine.Views.Rotate(Panel, new Vector2(-50, 0));
                f.Engine.RenderFrame();
                DoubleClick(f, Center(f, axis));
                Assert.Equal(full, Shown(f));
                f.Settle();
            }
        }

        f.Engine.SetPlot(f.Spec with { Theme = f.Spec.Theme with { ShowAxes = false } });
        f.Engine.RenderFrame();
        foreach (var text in texts)
        {
            Assert.Equal(HitAreaKind.Panel | HitAreaKind.Panel3D, f.Engine.HitArea((text.Low + text.High) / 2).Kind);
        }

        static Vector2 Center(EngineFixture f, int axis)
        {
            var text = f.Engine.Plan!.Guides.PanelAt(0).BoxTexts.First(t => t.Axis == axis);
            return (text.Low + text.High) / 2;
        }

        static ViewRange Of(PanelView3D view, int axis) =>
            axis == 0 ? view.X
            : axis == 1 ? view.Y
            : view.Z;

        static void AssertOnly(int axis, PanelView3D from, PanelView3D to)
        {
            for (var i = 0; i < 3; i++)
            {
                if (i != axis)
                {
                    Assert.Equal(Of(from, i), Of(to, i));
                }
            }

            Assert.Equal(from.Camera, to.Camera);
        }
    }

    /// <summary>
    /// The keys 1 to 4 look from above, from the front, from the side, and along the default direction, the short way (design
    /// §13.8, Issue #509 Decision 29).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over points in three dimensions with a field of view of 0.9, its azimuth 4π + 0.1; then one over a line.
    ///
    /// Steps:
    /// - Press 1; read the camera on every frame of 10 ms to the end of the animation; press 2, 3, and 4, each to its end; press
    ///   1 to 4 over the line.
    ///
    /// Expected:
    /// - The azimuth falls on every frame from 4π + 0.1 to −π/2 + 4π, which it ends at with the elevation π/2. Then (−π/2 + 4π,
    ///   0), (4π, 0), and the default's angles + 4π. The projection and the ranges stay; each is told once. Over the line the
    ///   keys are not used, and nothing changes.
    /// </remarks>
    [Fact]
    public void KeysOneToFour_LookFromTheFixedDirections()
    {
        const double Turns = 4 * Math.PI;
        var lens = Projection3D.Perspective(0.9);
        using var f = new EngineFixture(make: t => Points(t, new Camera3D(Turns + 0.1, 0.3, lens)));
        var before = View(f);
        Assert.True(f.Key(PlotKey.D1));
        var last = before.Camera.Azimuth;
        for (var i = 0; i < 16; i++)
        {
            f.Frame(TimeSpan.FromMilliseconds(10));
            var azimuth = View(f).Camera.Azimuth;
            Assert.True(azimuth < last || i == 15, $"Frame {i} turned the other way.");
            last = azimuth;
        }

        Assert.Equal(before with { Camera = new Camera3D(Turns - (Math.PI / 2), Math.PI / 2, lens) }, View(f));
        (PlotKey, double, double)[] looks =
        [
            (PlotKey.D2, -Math.PI / 2, 0),
            (PlotKey.D3, 0, 0),
            (PlotKey.D4, Camera3D.Default.Azimuth, Camera3D.Default.Elevation),
        ];
        foreach (var (key, azimuth, elevation) in looks)
        {
            Assert.True(f.Key(key));
            f.Settle();
            Assert.Equal(before with { Camera = new Camera3D(Turns + azimuth, elevation, lens) }, View(f));
        }

        Assert.Equal(4, f.Changes.Count);
        using var flat = new EngineFixture();
        var shown = flat.View();
        foreach (var key in (PlotKey[])[PlotKey.D1, PlotKey.D2, PlotKey.D3, PlotKey.D4])
        {
            Assert.False(flat.Key(key));
        }

        flat.Settle();
        Assert.Equal(shown, flat.View());
    }

    /// <summary>The tools of a rectangle, a selection, and a measurement use no input on a panel in three dimensions (design §13.8).</summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over points in three dimensions, whose one binding is the tool, on every place, for a left drag, or for a
    ///   click where the tool reads clicks (a selection of points).
    ///
    /// Steps:
    /// - With RectangleZoomTool, SelectionTool of each kind, and MeasureTool of each kind: press at the panel's middle and on
    ///   each axis's band, move past the threshold, and release; click.
    ///
    /// Expected:
    /// - Each call of the tool gives Ignored. The view, the selection, and the history stay, and nothing is told.
    /// </remarks>
    [Fact]
    public void PlaneTools_IgnoreThePanel()
    {
        using var f = Space();
        var before = View(f);
        var texts = f.Engine.Plan!.Guides.PanelAt(0).BoxTexts.ToArray();
        IPlotTool[] tools =
        [
            new RectangleZoomTool(),
            .. Enum.GetValues<SelectionKind>().Select(kind => new SelectionTool(kind)),
            .. Enum.GetValues<MeasureKind>().Select(kind => new MeasureTool(kind)),
        ];
        foreach (var tool in tools)
        {
            var probe = new Probe(tool);
            f.Engine.Bindings.Clear();
            var gesture = tool is SelectionTool { Kind: SelectionKind.Points }
                ? InputGesture.Click(PointerButtons.Left)
                : InputGesture.Drag(PointerButtons.Left);
            f.Engine.Bindings.Add(new InputBinding(gesture, ModifierKeys.None, HitAreaKind.All, probe));
            Vector2[] places = [f.Middle, .. Enumerable.Range(0, 3).Select(a => texts.First(t => t.Axis == a)).Select(t => (t.Low + t.High) / 2)];
            foreach (var at in places)
            {
                f.Drag(at, at + new Vector2(40, 30));
                f.Drag(at, at, steps: 1);
                f.Settle();
            }

            Assert.NotEmpty(probe.Results);
            Assert.All(probe.Results, r => Assert.Equal(ToolResult.Ignored, r));
        }

        Assert.Equal(before, View(f));
        Assert.Null(f.Engine.Selection(0));
        Assert.Equal((1, 0), f.Engine.History);
        Assert.Empty(f.Changes);
    }

    /// <summary>The default bindings of two dimensions keep their uses there: 3D entries match no plane panel (design §6.5, §13.8).</summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over a line; no animation.
    ///
    /// Steps:
    /// - Drag by the left, the right, and the middle button.
    ///
    /// Expected:
    /// - The left drag pans, the right one zooms to its rectangle, and the middle one does nothing.
    /// </remarks>
    [Fact]
    public void DefaultBindings_OnAPlane_AreUnchanged()
    {
        using var f = new EngineFixture();
        f.Engine.Options.ZoomAnimation = TimeSpan.Zero;
        var before = f.View();
        f.Drag(f.Middle, f.Middle + new Vector2(40, 0));
        f.Engine.RenderFrame();
        var panned = f.View();
        Assert.Equal(Width(before.X), Width(panned.X), 9);
        Assert.NotEqual(before.X, panned.X);
        f.Drag(f.Middle, f.Middle + new Vector2(40, 0), PointerButtons.Middle);
        f.Engine.RenderFrame();
        Assert.Equal(panned, f.View());
        f.Drag(f.Middle, f.Middle + new Vector2(100, 80), PointerButtons.Right);
        f.Engine.RenderFrame();
        Assert.True(Width(f.View().X) < Width(before.X) / 2);
    }

    /// <summary>
    /// A new camera in the spec keeps the panel's view and its history, and is where the full view goes (design §6.2); a
    /// panel that never turned takes it at once. A new ratio of the box drops the views.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over points in three dimensions; no animation.
    ///
    /// Steps:
    /// - Set the spec with another camera; pan and set it with a third; turn the camera and set it with a fourth; press Home;
    ///   turn it again and set another BoxRatio.
    ///
    /// Expected:
    /// - The panel shows the second and the third camera at once, the pan kept. The turned camera stays under the fourth, with
    ///   3 entries of the history. Home shows the fourth and the spec's ranges. The new ratio gives the full view and no entry
    ///   to go back to.
    /// </remarks>
    [Fact]
    public void SpecCamera_ChangesTheFullViewAlone()
    {
        using var f = Space();
        var full = View(f);
        var cameras = Enumerable.Range(1, 3).Select(i => new Camera3D(i, 0.1 * i, default)).ToArray();
        f.Engine.SetPlot(Points(f.Table, cameras[0]));
        Assert.Equal(full with { Camera = cameras[0] }, Shown(f));
        f.Engine.Views.Pan(Panel, new Vector2(20, 0));
        var panned = Shown(f);
        f.Engine.SetPlot(Points(f.Table, cameras[1]));
        Assert.Equal(panned with { Camera = cameras[1] }, Shown(f));
        f.Engine.Views.Rotate(Panel, new Vector2(20, 0));
        var turned = Shown(f);
        f.Engine.SetPlot(Points(f.Table, cameras[2]));
        Assert.Equal(turned, Shown(f));
        Assert.Equal((3, 2), f.Engine.History);
        f.Key(PlotKey.Home);
        Assert.Equal(full with { Camera = cameras[2] }, Shown(f));

        f.Engine.Views.Rotate(Panel, new Vector2(20, 0));
        f.Engine.SetPlot(Points(f.Table, cameras[2]) with { Coord = Coord.Cartesian3D(cameras[2]) with { BoxRatio = (2, 1, 1) } });
        Assert.Equal(full with { Camera = cameras[2] }, Shown(f));
        Assert.False(f.Engine.Views.CanGoBack);
    }

    /// <summary>
    /// A facet's panels move the axes they share together, z shared unless every scale is free, and always the camera (design
    /// §13.8, Issue #509 Decision 39).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two panels of a wrap, with each of the four scales; no animation.
    ///
    /// Steps:
    /// - Zoom the second panel's three axes; turn its camera; go back twice.
    ///
    /// Expected:
    /// - The first panel's x, y, and z have the second's zoom where the scales share them, and keep theirs where not. Both have
    ///   the one camera. Each panel whose view changed is told once a change, and going back gives both views back.
    /// </remarks>
    /// <param name="scales">The facet's scales.</param>
    /// <param name="shareX">Whether x is shared.</param>
    /// <param name="shareY">Whether y is shared.</param>
    /// <param name="shareZ">Whether z is shared.</param>
    [Theory]
    [InlineData(FacetScales.Fixed, true, true, true)]
    [InlineData(FacetScales.FreeX, false, true, true)]
    [InlineData(FacetScales.FreeY, true, false, true)]
    [InlineData(FacetScales.Free, false, false, false)]
    public void Facet_SharesTheAxesAndTheCamera(FacetScales scales, bool shareX, bool shareY, bool shareZ)
    {
        using var x = Column.Wrap(new double[] { 0, 2, 1, 3 });
        using var y = Column.Wrap(new double[] { 10, 12, 11, 13 });
        using var z = Column.Wrap(new double[] { 20, 22, 21, 23 });
        var t = DataTable.Create().Add("x", x).Add("y", y).Add("z", z).Add("p", Column.Categorical(["a", "b", "a", "b"])).Build();
        using var f = new EngineFixture(make: _ =>
            Plot.Create(t)
                .Point(t.Col<double>("x"), t.Col<double>("y"), t.Col<double>("z"))
                .FacetWrap(t.Cat("p"), scales: scales)
                .Coord(Coord.Cartesian3D())
                .Build()
        );
        f.Engine.Options.ZoomAnimation = TimeSpan.Zero;
        var other = new PanelId(0, 1);
        var (first, second) = (View(f), (PanelView3D)f.Engine.CurrentView(other));
        f.Engine.Views.ZoomAt(other, default, 2);
        f.Engine.RenderFrame();
        var zoomed = (PanelView3D)f.Engine.CurrentView(other);
        Assert.Equal(Width(second.Z) / 2, Width(zoomed.Z), 9);
        Assert.Equal(first with { X = shareX ? zoomed.X : first.X, Y = shareY ? zoomed.Y : first.Y, Z = shareZ ? zoomed.Z : first.Z }, View(f));
        Assert.Equal(shareZ ? 2 : 1, f.Changes.Count);

        f.Changes.Clear();
        f.Engine.Views.Rotate(other, new Vector2(30, 10));
        f.Engine.RenderFrame();
        var camera = ((PanelView3D)f.Engine.CurrentView(other)).Camera;
        Assert.NotEqual(second.Camera, camera);
        Assert.Equal(camera, View(f).Camera);
        Assert.Equal(2, f.Changes.Count);
        Assert.Equal(camera, f.Engine.Plan!.Guides.PanelAt(0).Box!.Value.Camera);
        Assert.Equal(camera, f.Engine.Plan.Guides.PanelAt(1).Box!.Value.Camera);

        f.Engine.Views.Back();
        f.Engine.Views.Back();
        f.Engine.RenderFrame();
        Assert.Equal((first, second), (View(f), (PanelView3D)f.Engine.CurrentView(other)));
    }

    /// <summary>
    /// A zoom stops where the axis box could no longer tell the pixels of an axis apart (design §6.2, §13.8), on every axis, and
    /// the camera has no limit.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over points in three dimensions; no animation.
    ///
    /// Steps:
    /// - Zoom z in by 10 for 40 times; zoom everything out by 1e30 for 40 times; turn the camera.
    ///
    /// Expected:
    /// - The z range keeps its order and a width of at least 1e-16, narrower than 1e-9, and is told no more once it stopped.
    ///   The widths stay finite. The camera still turns.
    /// </remarks>
    [Fact]
    public void Zoom_StopsAtTheLimitsOfTheBox()
    {
        using var f = Space();
        for (var i = 0; i < 40; i++)
        {
            f.Engine.Views.ZoomAt(Panel, default, 10, ViewAxes.Z);
        }

        Assert.InRange(Width(Shown(f).Z), 1e-16, 1e-9);
        Assert.InRange(f.Changes.Count, 1, 39);
        for (var i = 0; i < 40; i++)
        {
            f.Engine.Views.ZoomAt(Panel, default, 1e-30);
        }

        var wide = Shown(f);
        Assert.True(double.IsFinite(Width(wide.X)) && double.IsFinite(Width(wide.Y)) && double.IsFinite(Width(wide.Z)));
        f.Engine.Views.Rotate(Panel, new Vector2(10, 0));
        Assert.NotEqual(wide.Camera, Shown(f).Camera);
    }

    /// <summary>A camera or a domain given as a view draws what the spec with the same ones draws.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Points in three dimensions under a view with narrower ranges and another camera; a spec with those as its domains and
    ///   its camera.
    ///
    /// Steps:
    /// - Draw both; compare the boxes, the markers, and the transforms.
    ///
    /// Expected:
    /// - They are the same.
    /// </remarks>
    [Fact]
    public void View_DrawsAsTheSpecOfTheSameValues()
    {
        var camera = new Camera3D(1, 0.5, Projection3D.Perspective(0.5));
        var view = new PanelView3D(ViewRange.FromValues(100, 700), ViewRange.FromValues(-8, 9), ViewRange.FromValues(-5, 6), camera);
        using var f = Space();
        f.Engine.Views.SetView(Panel, view);
        f.Engine.RenderFrame();
        using var same = new EngineFixture(make: t =>
            Points(t, camera) with
            {
                ScaleX = Scale.Linear().WithDomain(100, 700).WithTitle("across"),
                ScaleY = Scale.Linear().WithDomain(-8, 9).WithTitle("along"),
                ScaleZ = Scale.Linear().WithDomain(-5, 6).WithTitle("up"),
            }
        );
        Assert.Equal(view, View(f));
        var (one, other) = (f.Engine.Plan!, same.Engine.Plan!);
        Assert.Equal(other.Guides.PanelAt(0).Box, one.Guides.PanelAt(0).Box);
        Assert.NotEqual(0, one.List.Markers3D.Length);
        Assert.True(one.List.Markers3D.SequenceEqual(other.List.Markers3D));
        Assert.Equal(other.Guides.PanelAt(0).BoxTexts, one.Guides.PanelAt(0).BoxTexts);
    }

    /// <summary>The input and the frames of a turn, a pan, and a wheel, and the reading of a view, allocate nothing (requirement NF-3).</summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over points in three dimensions that waits for its indexes; the shaping cache full; room for the notices.
    ///
    /// Steps:
    /// - A round is a left drag, a right drag, and a wheel turned in and out, a frame after each event, and TryGet3D on every
    ///   notice. Run rounds until one allocates nothing, at most 8; collect; count one more. Count 10 frames with no input.
    ///
    /// Expected:
    /// - 0 bytes in both, and the round told its changes.
    /// </remarks>
    [Fact]
    public void InputAndFrames_AllocateNothing()
    {
        using var f = Space();
        f.Engine.Options.ZoomAnimation = TimeSpan.FromMilliseconds(150);
        Assert.False(f.Engine.IsProvisional, "The first frame is provisional.");
        for (var i = 0; i < Rendering.TextEngine.CacheCapacity; i++)
        {
            _ = f.Backend.Text.Measure(
                "filler " + i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                new Rendering.TextStyle(new Color(0, 0, 0, 255), 9)
            );
        }

        f.Changes.Capacity = 20_000;
        var (told, azimuths) = (0, 0.0);
        f.Engine.ViewChanged += (in ViewChange change) =>
        {
            if (change.TryGet3D(out _, out _, out _, out var camera))
            {
                told++;
                azimuths += camera.Azimuth;
            }
        };
        var bytes = -1L;
        for (var round = 0; round < 8 && bytes != 0; round++)
        {
            bytes = Round(f);
        }

        GC.Collect();
        told = 0;
        Assert.Equal(0, Round(f));
        Assert.True(told > 60, $"Only {told} changes were told.");
        Assert.NotEqual(0, azimuths);
        f.Settle();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10; i++)
        {
            f.Engine.RenderFrame();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        static long Round(EngineFixture f)
        {
            var step = TimeSpan.FromMilliseconds(16);
            f.Engine.Views.Reset(Panel, animate: false);
            f.Engine.RenderFrame();
            var total = 0L;
            foreach (var button in (PointerButtons[])[PointerButtons.Left, PointerButtons.Right])
            {
                for (var i = 0; i <= 41; i++)
                {
                    f.Time.Advance(step);
                    var kind =
                        i == 0 ? PointerEventKind.Down
                        : i == 41 ? PointerEventKind.Up
                        : PointerEventKind.Move;
                    var at = f.Middle + new Vector2(5 * (i <= 20 ? i : 41 - i), 2 * (i <= 20 ? i : 41 - i));
                    var e = f.Pointer(kind, at, kind == PointerEventKind.Move ? PointerButtons.None : button) with
                    {
                        Buttons = kind == PointerEventKind.Up ? PointerButtons.None : button,
                    };
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    _ = f.Engine.OnPointer(e);
                    f.Engine.RenderFrame();
                    total += GC.GetAllocatedBytesForCurrentThread() - before;
                }
            }

            for (var i = 0; i < 20; i++)
            {
                f.Time.Advance(step);
                var e = new WheelEvent(f.Middle, 0, i < 10 ? 1 : -1, ModifierKeys.None, f.Time.GetTimestamp());
                var before = GC.GetAllocatedBytesForCurrentThread();
                _ = f.Engine.OnWheel(e);
                f.Engine.RenderFrame();
                total += GC.GetAllocatedBytesForCurrentThread() - before;
            }

            f.Settle();
            return total;
        }
    }

    /// <summary>Returns an engine over points in three dimensions, x in [0, 1000], y in [−20, 20], and z in [−10, 10], that does not animate.</summary>
    internal static EngineFixture Space(Camera3D? camera = null)
    {
        var f = new EngineFixture(make: t => Points(t, camera ?? Camera3D.Default));
        f.Engine.Options.ZoomAnimation = TimeSpan.Zero;
        return f;
    }

    internal static PlotSpec Points(DataTable t, Camera3D camera) =>
        Plot.Create(t)
            .Point(t.Col<double>("x"), t.Col<float>("y"), t.Col<float>("y"))
            .ScaleX(Scale.Linear().WithDomain(0, 1000).WithTitle("across"))
            .ScaleY(Scale.Linear().WithDomain(-20, 20).WithTitle("along"))
            .ScaleZ(Scale.Linear().WithDomain(-10, 10).WithTitle("up"))
            .Coord(Coord.Cartesian3D(camera))
            .Build();

    internal static PanelView3D View(EngineFixture f) => (PanelView3D)f.Engine.CurrentView(Panel);

    /// <summary>Draws a frame at the time that is, and returns the view it shows.</summary>
    internal static PanelView3D Shown(EngineFixture f)
    {
        f.Engine.RenderFrame();
        return View(f);
    }

    private static PanelView3D Target(EngineFixture f) => (PanelView3D)ViewChange.ViewOf(f.Engine.TargetView(Panel), space: true);

    private static double Middle(in ViewRange range) => (range.LowValue + range.HighValue) / 2;

    private static double Width(in ViewRange range) => range.HighValue - range.LowValue;

    private static void DoubleClick(EngineFixture f, Vector2 at)
    {
        f.Settle();
        f.Drag(at, at, steps: 1);
        f.Drag(at, at, steps: 1);
    }

    private sealed class Constraint(Func<ViewProposal, bool> read) : IViewConstraint
    {
        public bool Constrain(ViewProposal proposal) => read(proposal);
    }

    /// <summary>Keeps what a tool answers.</summary>
    private sealed class Probe(IPlotTool tool) : IPlotTool
    {
        public List<ToolResult> Results { get; } = [];

        public ToolResult OnPointer(in PointerEvent e, ToolContext context)
        {
            var result = tool.OnPointer(e, context);
            Results.Add(result);
            return result;
        }
    }
}
