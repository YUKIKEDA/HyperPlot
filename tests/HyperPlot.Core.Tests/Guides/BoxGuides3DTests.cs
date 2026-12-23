using System.Globalization;
using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>
/// The guides of a plot in three dimensions (design §13.2 "軸の箱", row K1c, Issue #857): the order of the box and the data, the
/// ticks on the box's edges, and the labels from every side. The pixels come from <see cref="CameraReference"/>.
/// </summary>
public sealed class BoxGuides3DTests
{
    private const int Width = 640;
    private const int Height = 480;

    /// <summary>
    /// The box's faces and grid lie behind the data, and the axes, their labels, and their titles over it (Issue #509 Decision 21).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Three points with titles on every axis, Theme.Light, and the same theme without its grid or its axes.
    ///
    /// Steps:
    /// - Record each and read the kinds of the commands.
    ///
    /// Expected:
    /// - The fill, the grid, the markers, then lines and texts only; the three titles are there. Without the grid only the fill
    ///   comes before the markers; without the axes nothing comes after them.
    /// </remarks>
    [Fact]
    public void Commands_BoxThenDataThenAxes()
    {
        using var f = new Fixture();
        var kinds = Kinds(f.Render(Camera3D.Default));
        Assert.Equal([RenderCommandKind.Polyline, RenderCommandKind.Markers3D], kinds[..2]);
        Assert.All(kinds[2..], k => Assert.True(k is RenderCommandKind.Polyline or RenderCommandKind.Text, $"{k}"));
        foreach (var title in (string[])["across", "along", "up"])
        {
            _ = Assert.Single(f.List.Texts.ToArray(), t => t.Text == title);
        }

        var plain = Kinds(f.Render(Camera3D.Default, Theme.Light with { ShowGrid = false }));
        Assert.Equal(RenderCommandKind.Markers3D, plain[0]);
        Assert.Equal(RenderCommandKind.Markers3D, Kinds(f.Render(Camera3D.Default, Theme.Light with { ShowAxes = false }))[^1]);

        // The kinds after the fill, whose strips come first, a command each.
        static RenderCommandKind[] Kinds(RenderList list)
        {
            RenderCommandKind[] kinds = [.. list.Commands.ToArray().Select(c => c.Kind)];
            Assert.Equal(RenderCommandKind.Columns, kinds[0]);
            return [.. kinds.SkipWhile(k => k == RenderCommandKind.Columns)];
        }
    }

    /// <summary>
    /// From every side, each tick starts at its value's place on the axis's edge, its label stands just past its end, the labels
    /// of an axis do not touch, and neither the box nor the ticks' values change.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Domains [0, 1], [10, 20], and [200, 300], so that a label names its axis; a cube at 640 × 480; the fake text backend.
    ///   Azimuths every 15° and elevations every 15° from −90° to 90°, orthographic and in perspective.
    ///
    /// Steps:
    /// - Record each camera. For each axis, project the place of each tick's value on the edge that
    ///   <see cref="AxisBox3D"/> names (compared with matplotlib in its own tests) with <see cref="CameraReference"/>.
    ///
    /// Expected:
    /// - No two labels of the box overlap, those of two axes included. A line of the list starts within 0.02 pixels of each place, unless the axis is shorter on the screen than a line of its
    ///   labels: then it has no label. The box of each label drawn is at least the gap and at most the gap and its own size
    ///   past the tick's end. The labels drawn are n ticks apart, or a
    ///   multiple of n where another axis's label stands.
    /// - The box's rectangle and the ticks are those of the first camera. Each axis has a label in most views.
    /// </remarks>
    [Fact]
    public void Ticks_FromEverySide_StandOnTheirEdges()
    {
        using var f = new Fixture();
        _ = f.Render(Camera3D.Default);
        var first = f.Panel.Box!.Value;
        var values = Enumerable.Range(0, 3).Select(f.Ticks).ToArray();
        var theme = Theme.Light;
        var (gap, tick, size) = (theme.Spacing, theme.TickLength, theme.TickLabelSize);
        var line = FakeTextBackend.LineHeight(size);
        (double Low, double High)[] domains = [(0, 1), (10, 20), (200, 300)];
        var (views, labeled) = (0, new int[3]);
        foreach (var projection in (Projection3D[])[default, Projection3D.Perspective(Math.PI / 4)])
        {
            for (var azimuth = 0; azimuth < 360; azimuth += 15)
            {
                for (var elevation = -90; elevation <= 90; elevation += 15)
                {
                    var camera = new Camera3D(azimuth * Math.PI / 180, elevation * Math.PI / 180, projection);
                    var where = $"{azimuth}°, {elevation}°, {projection}";
                    var list = f.Render(camera);
                    var box = f.Panel.Box!.Value;
                    Assert.Equal((first.Left, first.Top, first.Width, first.Height), (box.Left, box.Top, box.Width, box.Height));
                    var starts = Starts(list);
                    var faces = AxisBox3D.Of(camera);
                    var all = new List<(Vector2 Low, Vector2 High)>();
                    views++;
                    for (var axis = 0; axis < 3; axis++)
                    {
                        Assert.Equal(values[axis], f.Ticks(axis));
                        var edge = faces.Edge(axis);
                        var length = Vector2.Distance(Place(camera, box, edge.Start), Place(camera, box, edge.End));
                        var drawn = new List<(int Index, Vector2 Low, Vector2 High)>();
                        for (var i = 0; i < values[axis].Length; i++)
                        {
                            var text = values[axis][i];
                            var labels = list.Texts.ToArray().Where(t => t.Text == text).ToArray();
                            Assert.True(labels.Length <= 1, where);
                            if (length < line - 0.01)
                            {
                                Assert.Empty(labels);
                                continue;
                            }

                            var share =
                                (double.Parse(text, CultureInfo.InvariantCulture) - domains[axis].Low) / (domains[axis].High - domains[axis].Low);
                            var at = Place(camera, box, edge.Start.With(axis, (2 * share) - 1));
                            Assert.True(starts.Any(s => Vector2.Distance(s, at) < 0.02f), $"{where}: no tick at {text}");
                            if (labels.Length == 0)
                            {
                                continue;
                            }

                            var extent = new Vector2(FakeTextBackend.Advance(size) * text.Length, line);
                            var (low, high) = (labels[0].Position, labels[0].Position + extent);
                            var distance = Vector2.Distance(at, Vector2.Clamp(at, low, high));
                            Assert.True(
                                distance >= (tick + gap) - 0.6f && distance <= tick + gap + extent.Length(),
                                $"{where}: {text} is {distance} away"
                            );
                            drawn.Add((i, low, high));
                        }

                        labeled[axis] += drawn.Count > 0 ? 1 : 0;
                        var step = drawn.Count < 2 ? 1 : drawn.Skip(1).Zip(drawn, (b, a) => b.Index - a.Index).Min();
                        Assert.All(drawn, d => Assert.Equal(0, (d.Index - drawn[0].Index) % step));
                        all.AddRange(drawn.Select(d => (d.Low, d.High)));
                    }

                    for (var i = 0; i < all.Count; i++)
                    {
                        for (var j = 0; j < i; j++)
                        {
                            var (low, high) = (Vector2.Max(all[i].Low, all[j].Low), Vector2.Min(all[i].High, all[j].High));
                            Assert.False(high.X - low.X > 0.01f && high.Y - low.Y > 0.01f, $"{where}: two labels touch at {low}");
                        }
                    }
                }
            }
        }

        Assert.All(labeled, count => Assert.True(count > views * 0.7, $"{count} of {views}"));

        static Vector2[] Starts(RenderList list) =>
            [.. list.Polylines.ToArray().Where(p => p.SegmentCount == 1).Select(p => list.Segments[p.SegmentStart].Start)];
    }

    /// <summary>A title stays inside the figure, and a figure with no room for a box draws without one.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The fixture's plot with a title of 40 characters on every axis; targets of 640 × 480, 60 × 60, 20 × 20, and 1 × 1.
    ///
    /// Steps:
    /// - Record each from 8 sides.
    ///
    /// Expected:
    /// - At 640 × 480 each title's box is inside the target. No target throws.
    /// </remarks>
    [Fact]
    public void Titles_StayInside_AndSmallTargetsDraw()
    {
        var title = new string('w', 40);
        foreach (var (width, height) in ((int, int)[])[(Width, Height), (60, 60), (20, 20), (1, 1)])
        {
            using var f = new Fixture(title, width, height);
            for (var side = 0; side < 8; side++)
            {
                var texts = f.Render(new Camera3D(side * Math.PI / 4, 0.4, default)).Texts.ToArray().Where(t => t.Text == title).ToArray();
                if (width < Width)
                {
                    continue;
                }

                Assert.NotEmpty(texts);
                var size = Theme.Light.AxisTitleSize;
                foreach (var text in texts)
                {
                    Assert.InRange(text.Position.X, 0, Width - (FakeTextBackend.Advance(size) * title.Length));
                    Assert.InRange(text.Position.Y, 0, Height - FakeTextBackend.LineHeight(size));
                }
            }
        }
    }

    private static Vector2 Place(in Camera3D camera, in BoxPlacement3D box, in Double3 point)
    {
        var (x, y, _) = CameraReference.Project(camera, box.Width, box.Height, [(decimal)point.X, (decimal)point.Y, (decimal)point.Z]);
        return new Vector2(box.Left + (float)x, box.Top + (float)y);
    }

    /// <summary>Three points in the domains [0, 1], [10, 20], and [200, 300], with a title on each axis.</summary>
    private sealed class Fixture : IDisposable
    {
        private readonly Column<double> _x = Column.Wrap(new double[] { 0, 1, 0.5 });
        private readonly Column<double> _y = Column.Wrap(new double[] { 10, 15, 20 });
        private readonly Column<double> _z = Column.Wrap(new double[] { 300, 200, 250 });
        private readonly PlotWorkerPool _pool = new(1);
        private readonly PlotPlan _plan;
        private readonly PlotSpec _spec;

        public Fixture(string? title = null, int width = Width, int height = Height)
        {
            var t = DataTable.Create().Add("x", _x).Add("y", _y).Add("z", _z).Build();
            _plan = TestPlans.Create(_pool, width, height);
            _spec = Plot.Create(t)
                .Point(t.Col<double>("x"), t.Col<double>("y"), t.Col<double>("z"))
                .ScaleX(Scale.Linear().WithTitle(title ?? "across"))
                .ScaleY(Scale.Linear().WithTitle(title ?? "along"))
                .ScaleZ(Scale.Linear().WithTitle(title ?? "up"))
                .Build();
        }

        public RenderList List => _plan.List;

        public PanelGuide Panel => _plan.Guides.PanelAt(0);

        public string[] Ticks(int axis) =>
            (
                axis switch
                {
                    0 => Panel.X,
                    1 => Panel.Y,
                    _ => Panel.Z,
                }
            ).TickLabels.ToArray();

        public RenderList Render(Camera3D camera, Theme? theme = null) =>
            _plan.Render(_spec with { Coord = Coord.Cartesian3D(camera), Theme = theme ?? Theme.Light });

        public void Dispose()
        {
            _plan.Dispose();
            _pool.Dispose();
            _x.Dispose();
            _y.Dispose();
            _z.Dispose();
        }
    }
}
