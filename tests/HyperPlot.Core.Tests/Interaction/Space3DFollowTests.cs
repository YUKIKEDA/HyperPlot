using System.Numerics;
using HyperPlot.Interaction;

namespace HyperPlot.Tests;

/// <summary>
/// The full and the home ranges of a panel in three dimensions over a table that grows (design §6.2 "追従" and "全体表示の範囲",
/// §13.8, Issue #509 Decision 51): x, y, and z follow all the rows, each stops on its own, and the camera is no range.
/// </summary>
public sealed class Space3DFollowTests
{
    private static readonly PanelId Panel = new(0, 0);
    private static readonly PanelId Second = new(1, 0);

    /// <summary>An axis stopped keeps its range while the others and the camera stay the data's and the spec's; a reset makes it follow again.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Points of 100 rows, x, y, and z each with a range of its own.
    ///
    /// Steps:
    /// - Stop some axes; append 100 rows and draw; set the spec's camera anew and draw; reset; append 100 rows and draw.
    ///
    /// Expected:
    /// - One change is told. The stopped axes keep the range of 100 rows, and the others have that of 200. A secondary flag stops
    ///   its primary. The full range is that of all the rows for each. The camera is the one set anew. After the reset, all
    ///   the axes follow and have the range of 300 rows.
    /// </remarks>
    [Theory]
    [InlineData(ViewAxes.X, ViewAxes.X)]
    [InlineData(ViewAxes.Y, ViewAxes.Y)]
    [InlineData(ViewAxes.Z, ViewAxes.Z)]
    [InlineData(ViewAxes.X2, ViewAxes.X)]
    [InlineData(ViewAxes.Y2, ViewAxes.Y)]
    [InlineData(ViewAxes.All, ViewAxes.X | ViewAxes.Y | ViewAxes.Z)]
    public void StopFollowing_StopsTheAxesGiven(ViewAxes axes, ViewAxes stopped)
    {
        using var f = new Fixture();
        Assert.True(f.Engine.Views.IsFollowing(Panel));
        f.Engine.Views.StopFollowing(Panel, axes);
        Assert.Equal(1, f.ViewChanges);
        f.Append(100);
        f.Frame();
        AssertAxes(f, stopped);
        var camera = new Camera3D(1, 0.25, Projection3D.Orthographic);
        f.Engine.SetPlot(f.Spec with { Coord = Coord.Cartesian3D(camera) });
        f.Frame();
        Assert.Equal(camera, f.View().Camera);
        AssertAxes(f, stopped);
        f.Engine.Views.Reset(Panel, animate: false);
        f.Append(100);
        f.Frame();
        AssertAxes(f, ViewAxes.None);

        static void AssertAxes(Fixture f, ViewAxes stopped)
        {
            var view = f.View();
            foreach (var axis in (ViewAxes[])[ViewAxes.X, ViewAxes.Y, ViewAxes.Z])
            {
                var stops = (stopped & axis) != 0;
                Assert.Equal(!stops, f.Engine.Views.IsFollowing(Panel, axis));
                AssertRange(Fixture.All(axis, stops ? 100 : f.Rows), Of(view, axis));
                AssertRange(Fixture.All(axis, f.Rows), f.Engine.FullRange(Panel, axis));
            }
        }
    }

    /// <summary>
    /// The full range of an axis is that of all the rows, after nice, whatever view it has; the camera is not part of it, so
    /// turning it tells nothing (design §6.2 "全体表示の範囲").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Points of 100 rows, with nice on the three scales; a view of each axis and a camera of its own.
    ///
    /// Steps:
    /// - Append 77 rows and draw; turn the camera and draw; set the spec with another camera and draw. Draw the same rows alone
    ///   with no view. Ask for the secondary axes, and for z of a panel in two dimensions.
    ///
    /// Expected:
    /// - The full ranges are those the plot with no view draws. FullRangeChanged comes once, with the rows. The secondary axes
    ///   answer their primaries', and z in two dimensions throws ArgumentOutOfRangeException.
    /// </remarks>
    [Fact]
    public void FullRange_WithViews_IsThatOfAllTheRows()
    {
        using var f = new Fixture(nice: true);
        var one = ViewRange.FromValues(1, 2);
        f.Engine.Views.SetView(Panel, new PanelView3D(one, one, one, Look(0.5, 0.5)));
        f.Frame();
        var told = f.FullChanges;
        f.Append(77);
        f.Frame();
        Assert.Equal(told + 1, f.FullChanges);
        f.Engine.Views.Rotate(Panel, new Vector2(30, 10));
        f.Frame();
        f.Engine.SetPlot(f.Spec with { Coord = Coord.Cartesian3D(Look(2, 0.1)) });
        f.Frame();
        Assert.Equal(told + 1, f.FullChanges);

        using var alone = new Fixture(rows: 177, nice: true);
        var view = alone.View();
        foreach (var axis in (ViewAxes[])[ViewAxes.X, ViewAxes.Y, ViewAxes.Z])
        {
            Assert.Equal(Of(view, axis), f.Engine.FullRange(Panel, axis));
        }

        Assert.NotEqual(Fixture.All(ViewAxes.Z, 177).High, view.Z.HighValue);
        Assert.Equal(view.X, f.Engine.FullRange(Panel, ViewAxes.X2));
        Assert.Equal(view.Y, f.Engine.FullRange(Panel, ViewAxes.Y2));
        using var flat = new EngineFixture();
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => flat.Engine.FullRange(EngineFixture.Panel, ViewAxes.Z));
    }

    /// <summary>A reset animates x, y, z, and the camera to where they are with no view, the rows that come meanwhile included.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Points of 100 rows with a view of each axis and a camera; then 100 rows more.
    ///
    /// Steps:
    /// - Reset; draw at 75 ms of the 150 ms; append 100 rows and draw at 151 ms.
    ///
    /// Expected:
    /// - All the axes follow from the reset on. At 75 ms, each end and each angle lies seven eighths of the way to the range of
    ///   200 rows and to the spec's camera (a cubic ease out). At 151 ms, they are the range of 300 rows and that camera.
    /// </remarks>
    [Fact]
    public void Reset_AfterRowsCame_AnimatesToTheirRange()
    {
        using var f = new Fixture(animates: true);
        var from = new PanelView3D(ViewRange.FromValues(10, 20), ViewRange.FromValues(-8, -4), ViewRange.FromValues(50, 90), Look(0.5, 0.25));
        f.Engine.Views.SetView(Panel, from);
        f.Append(100);
        f.Frame();
        Assert.Equal(from, f.View());
        f.Engine.Views.Reset(Panel);
        Assert.True(f.Engine.Views.IsFollowing(Panel));
        f.Frame(75);
        var half = f.View();
        foreach (var axis in (ViewAxes[])[ViewAxes.X, ViewAxes.Y, ViewAxes.Z])
        {
            var (start, end) = (Of(from, axis), Fixture.All(axis, 200));
            Assert.Equal(start.LowValue + ((end.Low - start.LowValue) * 7 / 8), Of(half, axis).LowValue, 1e-9);
            Assert.Equal(start.HighValue + ((end.High - start.HighValue) * 7 / 8), Of(half, axis).HighValue, 1e-9);
        }

        var home = Camera3D.Default;
        Assert.Equal(0.5 + ((home.Azimuth - 0.5) * 7 / 8), half.Camera.Azimuth, 1e-9);
        Assert.Equal(0.25 + ((home.Elevation - 0.25) * 7 / 8), half.Camera.Elevation, 1e-9);
        f.Append(100);
        f.Frame(76);
        var last = f.View();
        AssertRange(Fixture.All(ViewAxes.X, 300), last.X);
        AssertRange(Fixture.All(ViewAxes.Y, 300), last.Y);
        AssertRange(Fixture.All(ViewAxes.Z, 300), last.Z);
        Assert.Equal(home, last.Camera);
    }

    /// <summary>
    /// A link copies the views and the camera, and a reset gives a member the state of no view back, so that both follow the
    /// rows, and the spec's camera, again (design §6.4 "ビュー", §13.8).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A figure of the same points twice, all their views linked.
    ///
    /// Steps:
    /// - Pan and turn the first; append 100 rows and draw; reset the first; append 100 rows and draw.
    ///
    /// Expected:
    /// - The second shows the first's view, and none of its axes follows after the pan. After the reset it follows on x, y, and z,
    ///   and shows the range of 300 rows and the spec's camera; a spec with another camera moves the second to it.
    /// </remarks>
    [Fact]
    public void Links_ResetGivesFollowingBack()
    {
        using var f = new Fixture();
        f.Engine.SetFigure(Figure.HConcat(f.Spec, f.Spec));
        var group = new LinkGroup(LinkKinds.View);
        _ = group.Add(Panel);
        _ = group.Add(Second);
        f.Engine.Links.Add(group);
        f.Frame();
        f.Engine.Views.Pan(Panel, new Vector2(30, 40));
        f.Engine.Views.Rotate(Panel, new Vector2(30, 10));
        f.Append(100);
        f.Frame();
        Assert.Equal(f.View(), f.View(Second));
        Assert.NotEqual(Camera3D.Default, f.View(Second).Camera);
        foreach (var axis in (ViewAxes[])[ViewAxes.X, ViewAxes.Y, ViewAxes.Z])
        {
            Assert.False(f.Engine.Views.IsFollowing(Second, axis));
        }

        f.Engine.Views.Reset(Panel, animate: false);
        f.Append(100);
        f.Frame();
        Assert.True(f.Engine.Views.IsFollowing(Second));
        AssertRange(Fixture.All(ViewAxes.X, 300), f.View(Second).X);
        AssertRange(Fixture.All(ViewAxes.Y, 300), f.View(Second).Y);
        AssertRange(Fixture.All(ViewAxes.Z, 300), f.View(Second).Z);
        Assert.Equal(Camera3D.Default, f.View(Second).Camera);
        var camera = Look(1, 0.25);
        f.Engine.SetFigure(Figure.HConcat(f.Spec, f.Spec with { Coord = Coord.Cartesian3D(camera) }));
        f.Frame();
        Assert.Equal(camera, f.View(Second).Camera);
    }

    /// <summary>A plot that turns from three dimensions to two keeps no z or camera as the range of a secondary axis.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The points with an orthographic camera, drawn; then the same rows in two dimensions.
    ///
    /// Steps:
    /// - Draw; zoom by 2 at the middle and draw; set the points in three dimensions again, draw, and zoom.
    ///
    /// Expected:
    /// - Each zoom halves the width of x.
    /// </remarks>
    [Fact]
    public void SetPlot_FromThreeDimensionsToTwo_Zooms()
    {
        using var f = new Fixture();
        var space = f.Spec with { Coord = Coord.Cartesian3D(new Camera3D(1, 0.25, Projection3D.Orthographic)) };
        f.Engine.SetPlot(space);
        f.Frame();
        f.Engine.SetPlot(f.Flat);
        f.Frame();
        f.Engine.Views.ZoomAt(Panel, new Vector2(320, 240), 2, animate: false);
        f.Frame();
        var flat = ((PanelView2D)f.Engine.CurrentView(Panel)).X;
        Assert.Equal(99.0 / 2, flat.HighValue - flat.LowValue, 1e-9);
        f.Engine.SetPlot(space);
        f.Frame();
        f.Engine.Views.ZoomAt(Panel, new Vector2(320, 240), 2, animate: false);
        f.Frame();
        Assert.Equal(99.0 / 2, f.View().X.HighValue - f.View().X.LowValue, 1e-9);
    }

    private static Camera3D Look(double azimuth, double elevation) => new(azimuth, elevation, Camera3D.Default.Projection);

    private static ViewRange Of(PanelView3D view, ViewAxes axis) =>
        axis switch
        {
            ViewAxes.X => view.X,
            ViewAxes.Y => view.Y,
            _ => view.Z,
        };

    private static void AssertRange((double Low, double High) expected, in ViewRange actual) =>
        Assert.Equal(expected, (actual.LowValue, actual.HighValue));

    /// <summary>An engine over points of a table that grows, x = i, y = −2 i, and z = 10 + 5 i, drawn once.</summary>
    private sealed class Fixture : IDisposable
    {
        private readonly AppendableTable _table = AppendableTable.Create().Add<double>("x").Add<double>("y").Add<double>("z").Build();
        private readonly ManualTime _time = new();

        public Fixture(int rows = 100, bool nice = false, bool animates = false)
        {
            Append(rows);
            var t = _table.Table;
            var (x, y, z) = (t.Col<double>("x"), t.Col<double>("y"), t.Col<double>("z"));
            var scale = nice ? Scale.Linear() with { Nice = true } : Scale.Linear();
            Spec = Plot.Create(t).Point(x, y, z).ScaleX(scale).ScaleY(scale).ScaleZ(scale).Coord(Coord.Cartesian3D()).Build();
            Flat = Plot.Create(t).Point(x, y).Build();
            Engine = new PlotEngine(new NullBackend(), 640, 480, time: _time) { WaitsForIndexes = true };
            Engine.Options.ZoomAnimation = animates ? Engine.Options.ZoomAnimation : TimeSpan.Zero;
            Engine.FullRangeChanged += () => FullChanges++;
            Engine.ViewChanged += (in ViewChange _) => ViewChanges++;
            Engine.SetPlot(Spec);
            Engine.RenderFrame();
        }

        public PlotSpec Spec { get; }

        public PlotSpec Flat { get; }

        public PlotEngine Engine { get; }

        public int Rows { get; private set; }

        public int FullChanges { get; private set; }

        public int ViewChanges { get; private set; }

        /// <summary>Returns the range of the first rows of an axis, by the formulas of the columns.</summary>
        public static (double Low, double High) All(ViewAxes axis, int rows) =>
            axis switch
            {
                ViewAxes.X => (0, rows - 1),
                ViewAxes.Y => (-2 * (rows - 1), 0),
                _ => (10, 10 + (5 * (rows - 1))),
            };

        public void Append(int count)
        {
            var rows = Enumerable.Range(Rows, count).ToArray();
            using var batch = _table.BeginAppend(count);
            batch.Write(_table.Table.Col<double>("x"), rows.Select(i => (double)i).ToArray());
            batch.Write(_table.Table.Col<double>("y"), rows.Select(i => -2.0 * i).ToArray());
            batch.Write(_table.Table.Col<double>("z"), rows.Select(i => 10 + (5.0 * i)).ToArray());
            batch.Commit();
            Rows += count;
        }

        public void Frame(double milliseconds = 16)
        {
            _time.Advance(TimeSpan.FromMilliseconds(milliseconds));
            _ = Engine.CheckRows();
            Engine.RenderFrame();
        }

        public PanelView3D View() => View(Panel);

        public PanelView3D View(PanelId panel) => (PanelView3D)Engine.CurrentView(panel);

        public void Dispose()
        {
            Engine.Dispose();
            _table.Dispose();
        }
    }
}
