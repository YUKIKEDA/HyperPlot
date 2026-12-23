using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// Following a table that grows (design §6.2 "追従", §10 "追従（C4b）", row C4b): the full range known whatever is shown, an axis
/// that stops when it is moved and follows again after a reset, and the latest width or rows. The references are the rows'
/// arrays, or a new plot over a table built whole of the rows expected.
/// </summary>
[Collection("Large data")]
public sealed class FollowTests
{
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>
    /// The full range of every axis is that of all the rows, nice applied, in each frame that found new rows, while the axes
    /// have views, and is told at most once a frame (Issue #835 decision 13).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line, a line on secondary x and y scales, all four with nice, 1,000 rows drawn; every axis given a view.
    ///
    /// Steps:
    /// - 10 times: append 700 rows and draw a frame; draw a frame with no new row. Then draw at another size, and
    ///   set the spec with a wider padding once the rows are ones whose range nice widens otherwise in the smaller panel.
    ///
    /// Expected:
    /// - Before the views, one notice. After each append, one notice, and the four ranges are the ones a new engine with no view
    ///   draws over a table built whole of the rows; no ViewChanged, and the views stay. No notice without rows. After the
    ///   resize and the new padding, the ranges of a new engine of that size and padding.
    /// </remarks>
    [Fact]
    public void FullRange_OfAxesWithViews_IsThatOfAllTheRows()
    {
        using var f = new Fixture(s => Nice(s, Theme.Light));
        Assert.Equal(1, f.FullChanges);
        f.Engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(10, 20), ViewRange.FromValues(-1, 1)));
        f.Frame();
        Assert.False(f.Engine.Views.IsFollowing(Panel, ViewAxes.X2));
        var (views, notices) = (f.View(), f.ViewChanges);
        for (var i = 0; i < 10; i++)
        {
            var told = f.FullChanges;
            f.Append(700);
            f.Frame();
            Assert.Equal(told + 1, f.FullChanges);
            AssertFull(f, 640, 360, Theme.Light);
            f.Frame();
            Assert.Equal(told + 1, f.FullChanges);
        }

        Assert.Equal((views, notices), (f.View(), f.ViewChanges));
        f.Engine.Resize(200, 150, 1);
        f.Frame();
        AssertFull(f, 200, 150, Theme.Light);

        f.Engine.Resize(640, 360, 1);
        f.Frame();
        var wide = Theme.Light with { Padding = 150 };
        while (Whole(f, 640, 360, wide).SequenceEqual(Whole(f, 640, 360, Theme.Light)))
        {
            f.Append(100);
            f.Frame();
        }

        f.Engine.SetPlot(Nice(f.Table, wide));
        f.Frame();
        Assert.Equal(views, f.View());
        AssertFull(f, 640, 360, wide);

        static PlotSpec Nice(DataTable table, Theme theme)
        {
            var nice = Scale.Linear() with { Nice = true };
            return Secondary(table) with { ScaleX = nice, ScaleY = nice, ScaleX2 = nice, ScaleY2 = nice, Theme = theme };
        }

        static ViewRange[] Ranges(PlotEngine engine) =>
            [.. ((ViewAxes[])[ViewAxes.X, ViewAxes.Y, ViewAxes.X2, ViewAxes.Y2]).Select(axis => engine.FullRange(Panel, axis))];

        static ViewRange[] Whole(Fixture f, int width, int height, Theme theme)
        {
            using var whole = new PlotEngine(new NullBackend(), width, height, 1, f.Pool) { WaitsForIndexes = true };
            whole.SetPlot(Nice(f.Source.Whole(0, f.Rows), theme));
            whole.RenderFrame();
            return Ranges(whole);
        }

        static void AssertFull(Fixture f, int width, int height, Theme theme) => Assert.Equal(Whole(f, width, height, theme), Ranges(f.Engine));
    }

    /// <summary>
    /// Only the axis an operation moves stops, and a reset makes it follow again; the moves of following are no change of a
    /// view and enter no history (Issue #835 decisions 7, 12, and 14).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line, 1,000 rows drawn, following the full range or the latest 100 of x; no zoom animation.
    ///
    /// Steps:
    /// - Move x, or y, by a wheel on its axis, by a pan, by SetView with the other axis as it is, or by StopFollowing; draw,
    ///   append 2,000 rows wider in x and y, draw. Reset, draw, append 2,000 rows, draw.
    ///
    /// Expected:
    /// - The operation makes one ViewChanged and one entry. After the append the moved axis shows what it did and the other
    ///   its range with the new rows. After the reset both follow and move with the next rows. The appends make no
    ///   ViewChanged and no entry.
    /// </remarks>
    [Theory]
    [InlineData("wheel", ViewAxes.X, false)]
    [InlineData("wheel", ViewAxes.Y, false)]
    [InlineData("pan", ViewAxes.X, true)]
    [InlineData("pan", ViewAxes.Y, true)]
    [InlineData("set", ViewAxes.X, true)]
    [InlineData("set", ViewAxes.Y, true)]
    [InlineData("stop", ViewAxes.X, true)]
    [InlineData("stop", ViewAxes.Y, true)]
    [InlineData("stop", ViewAxes.X, false)]
    public void Operation_StopsItsAxisUntilAReset(string operation, ViewAxes axis, bool latest)
    {
        using var f = new Fixture(s => Line(s));
        f.Engine.Views.SetFollow(latest ? XFollow.LatestWidth(100) : XFollow.Full);
        f.Append(1);
        f.Frame();
        var other = axis == ViewAxes.X ? ViewAxes.Y : ViewAxes.X;
        Assert.True(f.Engine.Views.IsFollowing(Panel));
        Assert.Equal((0, 1), (f.ViewChanges, f.Engine.History.Count));

        var (x, y) = f.View();
        switch (operation)
        {
            case "wheel":
                var g = f.Engine.Plan!.Guides;
                var at = axis == ViewAxes.X ? new Vector2(g.Left + 50, g.Top + g.Height + 4) : new Vector2(g.Left - 4, g.Top + 50);
                Assert.True(f.Engine.OnWheel(new WheelEvent(at, 0, 1, ModifierKeys.None, f.Time.GetTimestamp())));
                break;
            case "pan":
                f.Engine.Views.Pan(Panel, new Vector2(30, 30), axis);
                break;
            case "set":
                var narrow = ViewRange.FromValues(1, 2);
                f.Engine.Views.SetView(Panel, axis == ViewAxes.X ? new PanelView2D(narrow, y) : new PanelView2D(x, narrow));
                break;
            default:
                f.Engine.Views.StopFollowing(Panel, axis);
                break;
        }

        f.Frame();
        Assert.Equal((1, 2), (f.ViewChanges, f.Engine.History.Count));
        Assert.Equal((false, true), (f.Engine.Views.IsFollowing(Panel, axis), f.Engine.Views.IsFollowing(Panel, other)));
        var stopped = f.View();
        Assert.Equal(operation == "stop", stopped == (x, y));

        f.Append(2_000);
        f.Frame();
        var grown = f.View();
        Assert.Equal(axis == ViewAxes.X, stopped.X == grown.X);
        Assert.Equal(axis == ViewAxes.Y, stopped.Y == grown.Y);
        AssertFollows(f, other, latest);

        f.Engine.Views.Reset(Panel);
        f.Frame();
        Assert.True(f.Engine.Views.IsFollowing(Panel));
        AssertFollows(f, ViewAxes.X, latest);
        AssertFollows(f, ViewAxes.Y, latest);
        Assert.Equal((2, 3), (f.ViewChanges, f.Engine.History.Count));
        f.Append(2_000);
        f.Frame();
        AssertFollows(f, ViewAxes.X, latest);
        AssertFollows(f, ViewAxes.Y, latest);
        Assert.Equal((2, 3), (f.ViewChanges, f.Engine.History.Count));
    }

    /// <summary>
    /// A reset animates from the view to the range of the rows there are, though they came while the axes had views, and to
    /// those that come while it runs (Issue #835 decision 13).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line, 1,000 rows drawn, following the full range or the latest 100 of x; x and y with views; then 3,000 rows more.
    ///
    /// Steps:
    /// - Reset; draw at 75 ms of the 150 ms; append 3,000 rows and draw at 149 ms and at 151 ms.
    ///
    /// Expected:
    /// - At 75 ms, each end lies seven eighths of the way from the view to the range with no view at that time (a cubic ease
    ///   out). At 149 ms, within a thousandth of the width of the range with the last rows; at 151 ms, that range.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reset_AfterRowsCame_AnimatesToTheirRange(bool latest)
    {
        using var f = new Fixture(s => Line(s), animates: true);
        f.Engine.Views.SetFollow(latest ? XFollow.LatestWidth(100) : XFollow.Full);
        f.Frame();
        var from = (X: ViewRange.FromValues(10, 20), Y: ViewRange.FromValues(-0.5, 0.25));
        f.Engine.Views.SetView(Panel, new PanelView2D(from.X, from.Y));
        f.Frame();
        f.Append(3_000);
        f.Frame();
        f.Engine.Views.Reset(Panel);
        Assert.True(f.Engine.Views.IsFollowing(Panel));
        f.Frame(75);
        var half = f.View();
        var x = latest ? f.Latest(100) : f.Engine.FullRange(Panel, ViewAxes.X);
        var y = f.Engine.FullRange(Panel, ViewAxes.Y);
        Assert.Equal(from.X.LowValue + ((x.LowValue - from.X.LowValue) * 7 / 8), half.X.LowValue, 1e-6);
        Assert.Equal(from.X.HighValue + ((x.HighValue - from.X.HighValue) * 7 / 8), half.X.HighValue, 1e-6);
        Assert.Equal(from.Y.LowValue + ((y.LowValue - from.Y.LowValue) * 7 / 8), half.Y.LowValue, 1e-6);

        f.Append(3_000);
        f.Frame(74 - 37);
        f.Frame(37);
        var end = f.View();
        var width = f.Source.T[f.Rows - 1];
        Assert.Equal((latest ? f.Latest(100) : f.Engine.FullRange(Panel, ViewAxes.X)).HighValue, end.X.HighValue, width / 1_000);
        f.Frame(2);
        AssertFollows(f, ViewAxes.X, latest);
        AssertFollows(f, ViewAxes.Y, latest);
    }

    /// <summary>
    /// The latest width of x ends at the last row's x and is exactly as wide as asked, in each frame that found rows, for each
    /// kind of x column and scale (Issue #835 decision 11).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - x scales with nice. A line over stored doubles, an evenly spaced x, a long x past 2^53, doubles on a log scale, and doubles on a reversed
    ///   scale; the latest width set before the first frame.
    ///
    /// Steps:
    /// - Draw 50 rows, whose x are narrower than the width; append 900 rows 5 times, a frame each.
    ///
    /// Expected:
    /// - The x shown is [last − width, last] though the scale has nice, the integers exact; on a log scale, the logarithms of these, or the data's low end
    ///   while last − width is not above 0. The y is the full one.
    /// </remarks>
    [Theory]
    [InlineData("stored")]
    [InlineData("uniform")]
    [InlineData("integer")]
    [InlineData("log")]
    [InlineData("reversed")]
    public void LatestWidth_EndsAtTheLastRow(string kind)
    {
        const double Width = 80;
        using var f = new Fixture(
            s =>
                OfKind(s, kind) is { ScaleX: ContinuousScaleSpec x } spec
                    ? spec with
                    {
                        ScaleX = x with { Nice = true },
                    }
                    : throw new InvalidOperationException(),
            rows: 50,
            follow: XFollow.LatestWidth(Width)
        );
        for (var i = 0; i < 6; i++)
        {
            var (last, first) = (f.Rows - 1, 0);
            var x = f.View().X;
            switch (kind)
            {
                case "integer":
                    Assert.Equal((Int128)f.Source.N[last] - 80, (Int128)x.Origin + (Int128)x.Lower);
                    Assert.Equal((Int128)f.Source.N[last], (Int128)x.Origin + (Int128)x.Upper);
                    break;
                case "log":
                    var low = f.Source.T[last] - Width > 0 ? f.Source.T[last] - Width : f.Source.T[first];
                    Assert.Equal(Math.Log10(low), x.LowValue, 1e-9);
                    Assert.Equal(Math.Log10(f.Source.T[last]), x.HighValue, 1e-9);
                    break;
                default:
                    var end = kind == "uniform" ? last * 0.5 : f.Source.T[last];
                    Assert.Equal(end - Width, x.LowValue, 1e-9);
                    Assert.Equal(end, x.HighValue, 1e-9);
                    break;
            }

            Assert.Equal(f.Engine.FullRange(Panel, ViewAxes.Y), f.View().Y);
            f.Append(900);
            f.Frame();
        }
    }

    /// <summary>
    /// The latest rows' range runs from the least to the greatest x of the last rows, of an ordered column and of one that is
    /// not (Issue #835 decision 11).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line over ordered x values, or points over x values in no order; the latest 500 rows, or more than a chunk of rows.
    ///
    /// Steps:
    /// - Draw 300 rows; append 700 rows 3 times, or past two chunks, a frame each.
    ///
    /// Expected:
    /// - The x shown is the least and the greatest of the last rows' x, by a loop, all the rows' while there are fewer.
    /// - What is drawn is what a table built whole of the rows draws over a view of that x.
    /// </remarks>
    [Theory]
    [InlineData(true, 500, 700)]
    [InlineData(false, 500, 700)]
    [InlineData(true, Column.ChunkLength + 77, Column.ChunkLength - 100)]
    public void LatestRows_HoldTheLastRows(bool ordered, int rows, int step)
    {
        using var f = new Fixture(s => ordered ? Line(s) : Points(s), rows: 300, follow: XFollow.LatestRows(rows), capacity: 300 + (3 * step));
        for (var i = 0; ; i++)
        {
            var last = (ordered ? f.Source.T : f.Source.U).AsSpan(Math.Max(0, f.Rows - rows)..f.Rows).ToArray();
            Assert.Equal((last.Min(), last.Max()), (f.View().X.LowValue, f.View().X.HighValue));
            using var whole = new PlotEngine(new NullBackend(), 640, 360, 1, f.Pool) { WaitsForIndexes = true };
            whole.Options.ZoomAnimation = TimeSpan.Zero;
            var table = f.Source.Whole(0, f.Rows);
            whole.SetPlot(ordered ? Line(table) : Points(table));
            whole.RenderFrame();
            whole.Views.SetView(Panel, new PanelView2D(f.View().X, f.View().Y));
            whole.RenderFrame();
            GeomTesting.AssertSameList(whole.Plan!.List, f.Engine.Plan!.List);
            if (i == 3)
            {
                break;
            }

            f.Append(step);
            f.Frame();
        }
    }

    /// <summary>
    /// With an AutoRangeY, a y that follows is the one a plot of the rows shown alone draws, and the full range stays that of
    /// all the rows (Issue #835 decision 11).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line whose y grows with the rows, on a y scale with nice, with nice and zero, or with a domain given; the latest 100
    ///   of x; AutoRangeY added before the first frame.
    ///
    /// Steps:
    /// - 5 times: append 900 rows, draw. Then append 300 rows whose y are NaN, wider than the window, and draw. Take the
    ///   constraint out and append 10 rows.
    ///
    /// Expected:
    /// - The y shown is the y domain of a new plot over a table of the rows with x in the window; the domain given stays.
    ///   Over the NaN rows, the y before them. With no constraint, the full range. FullRange of y is that of all rows throughout.
    /// </remarks>
    [Theory]
    [InlineData("nice")]
    [InlineData("zero")]
    [InlineData("given")]
    public void AutoRangeY_WhileXFollowsTheLatest_FitsTheRowsShown(string scale)
    {
        var y = scale switch
        {
            "zero" => Scale.Linear() with { Zero = true, Nice = true },
            "given" => Scale.Linear().WithDomain(-3, 3),
            _ => Scale.Linear() with { Nice = true },
        };
        PlotSpec Make(DataTable table) => Line(table) with { ScaleY = y };
        using var f = new Fixture(Make, follow: XFollow.LatestWidth(100), fits: true);
        for (var i = 0; i < 5; i++)
        {
            f.Append(900);
            f.Frame();
            var first = Array.FindIndex(f.Source.T, t => t >= f.Source.T[f.Rows - 1] - 100);
            using var shown = TestPlans.Create(f.Pool, 640, 360);
            shown.Waits = true;
            _ = shown.Render(Make(f.Source.Whole(first, f.Rows)));
            Assert.Equal(Ends(shown.YDomain), (f.View().Y.LowValue, f.View().Y.HighValue));
            AssertAll();
        }

        var before = f.View().Y;
        f.Source.Y.AsSpan(f.Rows, 300).Fill(float.NaN);
        f.Append(300);
        f.Frame();
        Assert.Equal(before, f.View().Y);

        f.Engine.Constraints.Clear();
        f.Append(10);
        f.Frame();
        Assert.Equal(f.Engine.FullRange(Panel, ViewAxes.Y), f.View().Y);
        AssertAll();

        void AssertAll()
        {
            using var all = TestPlans.Create(f.Pool, 640, 360);
            all.Waits = true;
            _ = all.Render(Make(f.Source.Whole(0, f.Rows)));
            var full = f.Engine.FullRange(Panel, ViewAxes.Y);
            Assert.Equal(Ends(all.YDomain), (full.LowValue, full.HighValue));
        }
    }

    /// <summary>
    /// With an AutoRangeY, a y with no view fits the rows of the x drawn, not of the latest x, once x has a view, however it came
    /// by one, and the rows that come into that view (Issue #835 decisions 7, 11, and 12).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line and a line of 100 times its y on secondary scales, following the latest 100 of x or the full range; 3,000 rows; AutoRangeY.
    ///
    /// Steps:
    /// - Give x a view: by StopFollowing; by a wheel over the panel, or a pan of x or of both axes, to a view past the last row;
    ///   by a step back in the history to a stopped x; or by a pan of a linked panel's x. Draw, append 100 rows whose y is about
    ///   20, draw, append 2,000 rows whose y is about 1,000, draw. Stop y and draw.
    ///   Reset and draw.
    ///
    /// Expected:
    /// - x stops and y does not. In each frame y is the least and greatest of the rows with x in the view, by a loop, and y2 is
    ///   100 times it. The ViewChanged of the operation tells that y, and y stops at it. After the reset, y fits the latest rows again.
    /// </remarks>
    [Theory]
    [InlineData("stop", true)]
    [InlineData("stop", false)]
    [InlineData("wheel", true)]
    [InlineData("wheel", false)]
    [InlineData("pan", true)]
    [InlineData("pan both", true)]
    [InlineData("history", true)]
    [InlineData("link", true)]
    public void AutoRangeY_WhileXHasAView_FitsTheRowsItShows(string how, bool latest)
    {
        using var f = new Fixture(s => Secondary(s), rows: 3_000, follow: latest ? XFollow.LatestWidth(100) : XFollow.Full, fits: true);
        var views = f.Engine.Views;
        if (how == "link")
        {
            f.Engine.SetFigure(Figure.VConcat(Secondary(f.Table), Secondary(f.Table)));
            views.SetFollow(XFollow.LatestWidth(100));
            views.SetFollow(XFollow.LatestWidth(100), plot: 1);
            var link = new LinkGroup(LinkKinds.View);
            _ = link.Add(Panel);
            _ = link.Add(new PanelId(1, 0));
            f.Engine.Links.Add(link);
            f.Frame();
        }

        f.Source.Y.AsSpan(3_000, 100).Fill(20);
        f.Source.Y.AsSpan(3_100, 2_000).Fill(1_000);
        foreach (var i in Enumerable.Range(3_000, 2_100))
        {
            f.Source.Y[i] += i % 7;
            f.Source.Z[i] = 100 * f.Source.Y[i];
        }

        var told = default(ViewRange);
        f.Engine.ViewChanged += (in ViewChange change) => told = change.TryGet2D(out _, out var y) ? y : default;
        var g = f.Engine.Plan is { } plan ? plan.Guides : null;
        switch (how)
        {
            case "wheel":
                var at = new Vector2(g!.Left + (g.Width / 2f), g.Top + (g.Height / 2f));
                Assert.True(f.Engine.OnWheel(new WheelEvent(at, 0, -1, ModifierKeys.None, f.Time.GetTimestamp())));
                break;
            case "pan":
                views.Pan(Panel, new Vector2(-300, 0), ViewAxes.X | ViewAxes.X2);
                break;
            case "pan both":
                views.Pan(Panel, new Vector2(-300, 40));
                break;
            case "history":
                views.StopFollowing(Panel, ViewAxes.X);
                views.Reset(Panel);
                f.Frame();
                Assert.True(views.Back());
                break;
            case "link":
                views.Pan(new PanelId(1, 0), new Vector2(-300, 0), ViewAxes.X | ViewAxes.X2);
                break;
            default:
                views.StopFollowing(Panel, ViewAxes.X);
                break;
        }

        Assert.Equal(Visible(), (told.LowValue, told.HighValue));
        f.Frame();
        Assert.Equal((false, true), (views.IsFollowing(Panel, ViewAxes.X), views.IsFollowing(Panel, ViewAxes.Y | ViewAxes.Y2)));
        AssertFits();
        var x = f.View().X;
        foreach (var count in (int[])[100, 2_000])
        {
            f.Append(count);
            f.Frame();
            Assert.Equal(x, f.View().X);
            AssertFits();
        }

        Assert.Equal(how is not "stop" and not "history", f.View().Y.HighValue >= 20);
        views.StopFollowing(Panel, ViewAxes.Y);
        f.Frame();
        Assert.False(views.IsFollowing(Panel, ViewAxes.Y));
        AssertFits();
        views.Reset(Panel);
        Assert.Equal(latest ? 1_000.0 : -4.0, f.View().Y.LowValue, 4.0);
        f.Frame();
        Assert.Equal(latest ? f.Latest(100).LowValue : f.Source.T[0], f.View().X.LowValue, 1e-9);
        AssertFits();

        (double Low, double High) Visible()
        {
            var x = f.View().X;
            var rows = Enumerable.Range(0, f.Rows).Where(i => f.Source.T[i] >= x.LowValue && f.Source.T[i] <= x.HighValue);
            return (rows.Min(i => (double)f.Source.Y[i]), rows.Max(i => (double)f.Source.Y[i]));
        }

        void AssertFits()
        {
            var (low, high) = Visible();
            Assert.Equal((low, high), (f.View().Y.LowValue, f.View().Y.HighValue));
            var guides = how == "link" ? f.Engine.Figure!.Plans[0].Guides : f.Engine.Plan!.Guides;
            Assert.Equal((low, high), Ends(guides.Y.FinalDomain));
            var (low2, high2) = Ends(guides.Y2.FinalDomain);
            Assert.Equal(100 * low, low2, 1e-2);
            Assert.Equal(100 * high, high2, 1e-2);
        }
    }

    /// <summary>While x animates to a view, and back to the latest rows, y fits the rows of the x drawn in each frame.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A line of 3,000 rows, following the latest 100 of x, AutoRangeY, the zoom animation on.
    ///
    /// Steps:
    /// - Set x to 200 to 700 and draw 12 frames of 16 ms, 50 rows appended before each; reset, and draw 12 frames so.
    ///
    /// Expected:
    /// - In each frame y is the least and greatest of the rows with x in the view drawn, by a loop. The runs end at
    ///   200 to 700 and at the latest 100.
    /// </remarks>
    [Fact]
    public void AutoRangeY_WhileXAnimates_FitsTheRowsOfEachFrame()
    {
        using var f = new Fixture(s => Line(s), rows: 3_000, follow: XFollow.LatestWidth(100), fits: true, animates: true);
        f.Engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(200, 700), f.View().Y), animate: true);
        Run();
        Assert.Equal(ViewRange.FromValues(200, 700), f.View().X);
        f.Engine.Views.Reset(Panel);
        Run();
        Assert.Equal(f.Latest(100), f.View().X);

        void Run()
        {
            for (var i = 0; i < 12; i++)
            {
                f.Append(50);
                f.Frame();
                var (x, y) = f.View();
                var rows = Enumerable.Range(0, f.Rows).Where(i => f.Source.T[i] >= x.LowValue && f.Source.T[i] <= x.HighValue).ToArray();
                Assert.Equal((rows.Min(i => (double)f.Source.Y[i]), rows.Max(i => (double)f.Source.Y[i])), (y.LowValue, y.HighValue));
            }
        }
    }

    /// <summary>
    /// With an AutoRangeY, an operation that moves both axes to an x with no row gives y no view: y stays as it was, and fits the
    /// rows once they come or once x shows some again (Issue #835 decision 30).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line of 1,000 rows, following the latest 100 of x; AutoRangeY; no zoom animation. For "gap", the times from row
    ///   1,000 on begin 500 later, and 1,000 rows more are there.
    ///
    /// Steps:
    /// - "ahead": pan both axes by 1.5 widths past the last row and 10 pixels along y. "link": the same pan on a panel that a link
    ///   joins to this one. "gap": zoom both axes to a range between the rows. Draw.
    /// - "ahead" and "link": append 1,000 rows whose y is 50 to 56, draw. All: pan both axes back over the first rows, draw.
    ///
    /// Expected:
    /// - x has a view and y has none. While x shows no row, y is that of the frame before. Then y is the least and greatest of the
    ///   rows with x in the view, by a loop.
    /// </remarks>
    [Theory]
    [InlineData("ahead")]
    [InlineData("link")]
    [InlineData("gap")]
    public void AutoRangeY_XWithNoRow_YWaitsForTheRows(string how)
    {
        using var f = new Fixture(Line, follow: XFollow.LatestWidth(100), fits: true);
        var views = f.Engine.Views;
        var moved = Panel;
        if (how == "link")
        {
            f.Engine.SetFigure(Figure.VConcat(Line(f.Table), Line(f.Table)));
            views.SetFollow(XFollow.LatestWidth(100));
            views.SetFollow(XFollow.LatestWidth(100), plot: 1);
            moved = new PanelId(1, 0);
            var link = new LinkGroup(LinkKinds.View);
            _ = link.Add(Panel);
            _ = link.Add(moved);
            f.Engine.Links.Add(link);
            f.Frame();
        }

        foreach (var i in Enumerable.Range(1_000, 1_000))
        {
            f.Source.Y[i] = 50 + (i % 7);
            f.Source.T[i] += how == "gap" ? 500 : 0;
        }

        if (how == "gap")
        {
            f.Append(1_000);
            f.Frame();
        }

        var y = f.View().Y;
        if (how == "gap")
        {
            var last = f.Source.T[999];
            views.SetView(Panel, new PanelView2D(ViewRange.FromValues(last + 100, last + 200), ViewRange.FromValues(-7, 7)));
        }
        else
        {
            var g = how == "link" ? f.Engine.Figure!.Plans[1].Guides : f.Engine.Plan!.Guides;
            views.Pan(moved, new Vector2(-1.5f * g.Width, 10));
        }

        f.Frame();
        Assert.Empty(Visible());
        AssertFollows();
        Assert.Equal(y, f.View().Y);
        if (how != "gap")
        {
            f.Append(1_000);
            f.Frame();
            AssertFits();
            Assert.True(f.View().Y.LowValue >= 50);
        }

        views.SetView(moved, new PanelView2D(ViewRange.FromValues(f.Source.T[100], f.Source.T[300]), ViewRange.FromValues(-7, 7)));
        f.Frame();
        AssertFits();

        void AssertFollows() => Assert.Equal((false, true), (views.IsFollowing(Panel, ViewAxes.X), views.IsFollowing(Panel, ViewAxes.Y)));

        void AssertFits()
        {
            AssertFollows();
            Assert.Equal(((double)Visible().Min(), (double)Visible().Max()), (f.View().Y.LowValue, f.View().Y.HighValue));
        }

        float[] Visible()
        {
            var x = f.View().X;
            return
            [
                .. Enumerable.Range(0, f.Rows).Where(i => f.Source.T[i] >= x.LowValue && f.Source.T[i] <= x.HighValue).Select(i => f.Source.Y[i]),
            ];
        }
    }

    /// <summary>
    /// A move of y alone while x follows the latest stops y and not x; with an AutoRangeY, which fits y to x whatever y is asked
    /// for, both go on following (Issue #835 decision 12).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line on a y scale with nice, following the latest 100 of x, with an AutoRangeY or without; 1,000 rows.
    ///
    /// Steps:
    /// - Append a row, not drawn yet; pan y alone, or turn the wheel over the y axis; append 1,000 rows and draw.
    ///
    /// Expected:
    /// - x shows the latest 100. Without the constraint y has a view, which the rows do not move. With it y has none, no
    ///   ViewChanged comes, and y is the range of a plot of the window's rows alone.
    /// </remarks>
    [Theory]
    [InlineData("pan", false)]
    [InlineData("pan", true)]
    [InlineData("wheel", false)]
    [InlineData("wheel", true)]
    public void YMovedAlone_DoesNotStopX(string how, bool fits)
    {
        static PlotSpec Make(DataTable table) => Line(table) with { ScaleY = Scale.Linear() with { Nice = true } };
        using var f = new Fixture(Make, follow: XFollow.LatestWidth(100), fits: fits);
        f.Append(1);
        if (how == "pan")
        {
            f.Engine.Views.Pan(Panel, new Vector2(0, 30), ViewAxes.Y);
        }
        else
        {
            var g = f.Engine.Plan!.Guides;
            Assert.True(f.Engine.OnWheel(new WheelEvent(new Vector2(g.Left - 4, g.Top + 50), 0, 1, ModifierKeys.None, f.Time.GetTimestamp())));
        }

        var y = f.View().Y;
        f.Append(1_000);
        f.Frame();
        Assert.Equal(f.Latest(100), f.View().X);
        Assert.Equal((true, fits), (f.Engine.Views.IsFollowing(Panel, ViewAxes.X), f.Engine.Views.IsFollowing(Panel, ViewAxes.Y)));
        Assert.Equal(fits ? 0 : 1, f.ViewChanges);
        if (!fits)
        {
            Assert.Equal(y, f.View().Y);
            return;
        }

        using var shown = TestPlans.Create(f.Pool, 640, 360);
        shown.Waits = true;
        _ = shown.Render(Make(f.Source.Whole(Array.FindIndex(f.Source.T, t => t >= f.Source.T[f.Rows - 1] - 100), f.Rows)));
        Assert.Equal(Ends(shown.YDomain), (f.View().Y.LowValue, f.View().Y.HighValue));
    }

    /// <summary>A window whose rows hold one value shows the y a plot of these rows alone does: a width around the value (design §4.2, §6.2).</summary>
    /// <remarks>
    /// Preconditions:
    /// - A line whose first 1,000 rows vary, following the latest 100 of x, AutoRangeY; y scales linear, linear with zero, linear with
    ///   nice, reversed, log, and symlog.
    ///
    /// Steps:
    /// - Append 900 rows of 1,000, wider than the window, and draw; then of 0, and of −3 (on log, 1,000 alone).
    ///
    /// Expected:
    /// - y is the domain of a new plot over the window's rows.
    /// </remarks>
    [Theory]
    [InlineData("linear")]
    [InlineData("zero")]
    [InlineData("nice")]
    [InlineData("reversed")]
    [InlineData("log")]
    [InlineData("symlog")]
    public void AutoRangeY_WindowOfOneValue_HasAWidth(string kind)
    {
        ContinuousScaleSpec scale = kind switch
        {
            "zero" => Scale.Linear() with { Zero = true },
            "nice" => Scale.Linear() with { Nice = true },
            "reversed" => Scale.Linear() with { Reverse = true },
            "log" => Scale.Log(),
            "symlog" => Scale.Symlog(),
            _ => Scale.Linear(),
        };
        PlotSpec Make(DataTable table) => Plot.Create(table).Line(table.Col<double>("t"), table.Col<double>("u")).Build() with { ScaleY = scale };
        using var f = new Fixture(Make, follow: XFollow.LatestWidth(100), fits: true);
        foreach (var value in kind == "log" ? [1_000] : (double[])[1_000, 0, -3])
        {
            f.Source.U.AsSpan(f.Rows, 900).Fill(value);
            f.Append(900);
            f.Frame();
            using var shown = TestPlans.Create(f.Pool, 640, 360);
            shown.Waits = true;
            _ = shown.Render(Make(f.Source.Whole(f.Rows - 50, f.Rows)));
            var (low, high) = Ends(shown.YDomain);
            Assert.True(low < high);
            Assert.Equal((low, high), (f.View().Y.LowValue, f.View().Y.HighValue));
        }
    }

    /// <summary>A facet's panels and a plot in polar coordinates keep the y of all the rows with an AutoRangeY (design §6.2 "追従").</summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of 1,000 rows, x 0 to 999, y growing with x, two categories; a line wrapped by the categories, or in polar
    ///   coordinates with x or y as the angle; the latest 50 of x; AutoRangeY.
    ///
    /// Steps:
    /// - Draw; stop x and draw.
    ///
    /// Expected:
    /// - Every panel's y is the full one both times; the x drawn is the latest 50 but where x is the angle.
    /// </remarks>
    [Theory]
    [InlineData("facet")]
    [InlineData("polar x")]
    [InlineData("polar y")]
    public void AutoRangeY_FacetAndPolar_KeepTheYOfAllTheRows(string kind)
    {
        var table = Categories();
        var line = Plot.Create(table).Line(table.Col<double>("x"), table.Col<double>("y"));
        var spec = kind switch
        {
            "facet" => line.FacetWrap(table.Cat("k")).Build(),
            "polar x" => line.Build() with { Coord = Coord.Polar(PolarTheta.X) },
            _ => line.Build() with { Coord = Coord.Polar(PolarTheta.Y) },
        };
        using var pool = new PlotWorkerPool(1);
        using var engine = new PlotEngine(new NullBackend(), 640, 360, 1, pool) { WaitsForIndexes = true };
        engine.Constraints.Add(new AutoRangeY(engine));
        engine.SetPlot(spec);
        engine.Views.SetFollow(XFollow.LatestWidth(50));
        engine.RenderFrame();
        AssertAll();
        engine.Views.StopFollowing(Panel, ViewAxes.X);
        engine.RenderFrame();
        AssertAll();

        void AssertAll()
        {
            for (var p = 0; p < (kind == "facet" ? 2 : 1); p++)
            {
                var view = (PanelView2D)engine.CurrentView(new PanelId(0, p));
                Assert.Equal((0.0, 999.0), (view.Y.LowValue, view.Y.HighValue));
                Assert.Equal((kind == "polar x" ? 0.0 : 949.0, 999.0), (view.X.LowValue, view.X.HighValue));
            }
        }
    }

    /// <summary>
    /// The latest rows are the table's, and a free panel of a facet whose rows end before them shows its own last rows (Issue
    /// #835 decisions 26 and 31), whether its rows lie together in the table or not.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,000 rows of x 0 to 999, the category a up to 599 and b from 600, wrapped with a free x; the latest 100, 450, or 2,000
    ///   rows. Then the same rows up to 599 with a at the even x and b at the odd ones; the latest 100.
    ///
    /// Steps:
    /// - Draw.
    ///
    /// Expected:
    /// - 100: a shows 500 to 599, its own last 100 rows, and b 900 to 999. Mixed: a shows its even x from 400 to 598. 450: a from the table's row 550
    ///   to its own end, and b from there too, 50 before its first row. 2,000: each all of its own.
    /// </remarks>
    [Theory]
    [InlineData(100, 500, 900)]
    [InlineData(100, 400, 900, true)]
    [InlineData(450, 550, 550)]
    [InlineData(2_000, 0, 600)]
    public void LatestRows_FreePanel_CountsTheTablesRows(int rows, double first, double second, bool mixed = false)
    {
        var table = Categories(mixed);
        var plot = Plot.Create(table)
            .Line(table.Col<double>("x"), table.Col<double>("y"))
            .FacetWrap(table.Cat("k"), scales: FacetScales.FreeX)
            .Build();
        using var pool = new PlotWorkerPool(1);
        using var engine = new PlotEngine(new NullBackend(), 640, 360, 1, pool) { WaitsForIndexes = true };
        engine.SetPlot(plot);
        engine.Views.SetFollow(XFollow.LatestRows(rows));
        engine.RenderFrame();
        var x = Enumerable.Range(0, 2).Select(p => ((PanelView2D)engine.CurrentView(new PanelId(0, p))).X).ToArray();
        Assert.Equal((first, mixed ? 598.0 : 599.0, second, 999.0), (x[0].LowValue, x[0].HighValue, x[1].LowValue, x[1].HighValue));
    }

    /// <summary>StopFollowing stops the secondary scale of an axis with it, as a drag over the panel does, and a secondary one alone.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A line, and a line on secondary x and y scales; 1,000 rows, following the latest 100 of x.
    ///
    /// Steps:
    /// - Stop the axis; append 2,000 rows wider in x and y; draw.
    ///
    /// Expected:
    /// - The axes named do not follow and are drawn over the same range; the other axes follow and are not.
    /// </remarks>
    [Theory]
    [InlineData(ViewAxes.X, ViewAxes.X | ViewAxes.X2)]
    [InlineData(ViewAxes.Y, ViewAxes.Y | ViewAxes.Y2)]
    [InlineData(ViewAxes.X2, ViewAxes.X2)]
    [InlineData(ViewAxes.Y2, ViewAxes.Y2)]
    public void StopFollowing_TakesTheSecondaryScaleWithIt(ViewAxes axes, ViewAxes stopped)
    {
        using var f = new Fixture(s => Secondary(s), follow: XFollow.LatestWidth(100));
        var before = Domains();
        f.Engine.Views.StopFollowing(Panel, axes);
        f.Frame();
        f.Append(2_000);
        f.Frame();
        var after = Domains();
        foreach (var (axis, i) in ((ViewAxes[])[ViewAxes.X, ViewAxes.Y, ViewAxes.X2, ViewAxes.Y2]).Select((a, i) => (a, i)))
        {
            var stops = (stopped & axis) != 0;
            Assert.Equal((axis, !stops), (axis, f.Engine.Views.IsFollowing(Panel, axis)));
            Assert.Equal((axis, stops), (axis, before[i] == after[i]));
        }

        (double Low, double High)[] Domains()
        {
            var g = f.Engine.Plan!.Guides;
            return [Ends(g.X.FinalDomain), Ends(g.Y.FinalDomain), Ends(g.X2.FinalDomain), Ends(g.Y2.FinalDomain)];
        }
    }

    /// <summary>
    /// A secondary x with no view shows the same shares of its full range as x of its own, and a line on a secondary scale does
    /// not count for the y that fits the primary's.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line on the primary scales and one of 100 times its y on secondary ones, the secondary x reversed; the latest 100 of x;
    ///   AutoRangeY.
    ///
    /// Steps:
    /// - Append 900 rows and draw.
    ///
    /// Expected:
    /// - The x2 drawn runs from the learned low end to the share of the window, mirrored. The primary y is under 10 wide.
    /// </remarks>
    [Fact]
    public void LatestWidth_SecondaryX_TakesTheSameShares()
    {
        using var f = new Fixture(
            s => Secondary(s) with { ScaleX2 = Scale.Linear() with { Nice = false, Reverse = true } },
            follow: XFollow.LatestWidth(100),
            fits: true
        );
        f.Append(900);
        f.Frame();
        var plan = f.Engine.Plan!;
        var (low, high) = (f.Source.T[0], f.Source.T[f.Rows - 1]);
        var share = 100 / (high - low);
        var domain = plan.Guides.X2.FinalDomain;
        Assert.Equal(low, domain.Origin + domain.Lower, 1e-6);
        Assert.Equal(low + (share * (high - low)), domain.Origin + domain.Upper, 1e-6);
        Assert.InRange(f.View().Y.HighValue - f.View().Y.LowValue, 0, 10);
    }

    /// <summary>A facet's panels take the latest width of their own x when it is free, and of the shared x when it is not.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of a fixed length: 1,000 rows of x 0 to 999, the category a up to 599 and b from 600; faceted with a shared
    ///   and with a free x; the latest 50 of x, set to a figure's plot.
    ///
    /// Steps:
    /// - Draw.
    ///
    /// Expected:
    /// - Shared: both panels show [949, 999]. Free: the first [549, 599], the second [949, 999].
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LatestWidth_Facet_TakesEachPanelsX(bool free)
    {
        using var y = Column.Wrap(Enumerable.Range(0, 1_000).Select(i => MathF.Sin(i * 0.02f)).ToArray());
        var table = DataTable
            .Create()
            .Add("x", Column.Uniform(0, 1, 1_000))
            .Add("y", y)
            .Add("k", Column.Categorical([.. Enumerable.Range(0, 1_000).Select(i => i < 600 ? "a" : "b")], ["a", "b"]))
            .Build();
        var plot = Plot.Create(table)
            .Line(table.Col<double>("x"), table.Col<float>("y"))
            .FacetWrap(table.Cat("k"), scales: free ? FacetScales.Free : FacetScales.Fixed)
            .Build();
        using var pool = new PlotWorkerPool(1);
        using var engine = new PlotEngine(new NullBackend(), 640, 360, 1, pool) { WaitsForIndexes = true };
        engine.SetFigure(Figure.HConcat(plot, plot));
        engine.Views.SetFollow(XFollow.LatestWidth(50), plot: 1);
        engine.RenderFrame();
        Assert.Equal((free ? 549.0 : 949.0, free ? 599.0 : 999.0), X(1, 0));
        Assert.Equal((949.0, 999.0), X(1, 1));
        Assert.Equal(engine.FullRange(new PanelId(0, 0), ViewAxes.X).HighValue, X(0, 0).High);

        (double Low, double High) X(int k, int panel)
        {
            var x = ((PanelView2D)engine.CurrentView(new PanelId(k, panel))).X;
            return (x.LowValue, x.HighValue);
        }
    }

    /// <summary>An x with no latest end shows its whole range whatever it follows: a domain given, a band, an angle, an empty table.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A line over a given x domain; bars over a categorical x; a line in polar coordinates with x as the angle; a line over a
    ///   table with no row.
    ///
    /// Steps:
    /// - For each: draw following the full range, then the latest width of 2 and the latest 3 rows.
    ///
    /// Expected:
    /// - The same x each time, equal to the full range.
    /// </remarks>
    [Fact]
    public void Latest_WhereXHasNoLatestEnd_ShowsAll()
    {
        using var y = Column.Wrap(new float[] { 1, 2, 3, 4, 5, 6 });
        var table = DataTable
            .Create()
            .Add("x", Column.Uniform(0, 1, 6))
            .Add("y", y)
            .Add("k", Column.Categorical(["a", "b", "c", "d", "e", "f"]))
            .Build();
        using var empty = AppendableTable.Create().AddUniform("x", 0, 1).Add<float>("y").Build();
        var line = Plot.Create(table).Line(table.Col<double>("x"), table.Col<float>("y")).Build();
        PlotSpec[] specs =
        [
            line with
            {
                ScaleX = Scale.Linear().WithDomain(0, 5),
            },
            Plot.Create(table).Bar(table.Cat("k"), table.Col<float>("y")).ScaleX(Scale.Band()).Build(),
            line with
            {
                Coord = Coord.Polar(),
            },
            Plot.Create(empty.Table).Line(empty.Table.Col<double>("x"), empty.Table.Col<float>("y")).Build(),
        ];
        foreach (var spec in specs)
        {
            using var pool = new PlotWorkerPool(1);
            using var engine = new PlotEngine(new NullBackend(), 640, 360, 1, pool) { WaitsForIndexes = true };
            engine.SetPlot(spec);
            engine.RenderFrame();
            var full = ((PanelView2D)engine.CurrentView(Panel)).X;
            foreach (var follow in (XFollow[])[XFollow.LatestWidth(2), XFollow.LatestRows(3)])
            {
                engine.Views.SetFollow(follow);
                engine.RenderFrame();
                Assert.Equal(full, ((PanelView2D)engine.CurrentView(Panel)).X);
                Assert.Equal(full, engine.FullRange(Panel, ViewAxes.X));
            }
        }
    }

    /// <summary>
    /// A step back in the history to a view that followed follows again, from the rows there are now (Issue #835 decision 14).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line following the latest 100 of x; no zoom animation.
    ///
    /// Steps:
    /// - Zoom; append 900 rows and draw; go back and draw; append 900 rows and draw; go forward and draw.
    ///
    /// Expected:
    /// - Back, the axes follow, at the latest rows both times, with 2 entries as before. Forward, the zoomed view.
    /// </remarks>
    [Fact]
    public void Back_ToAFollowingView_FollowsAgain()
    {
        using var f = new Fixture(s => Line(s), follow: XFollow.LatestWidth(100));
        f.Engine.Views.ZoomAt(Panel, new Vector2(300, 150), 2);
        f.Frame();
        var zoomed = f.View();
        f.Append(900);
        f.Frame();
        Assert.Equal(zoomed, f.View());
        Assert.True(f.Engine.Views.Back());
        f.Frame();
        Assert.True(f.Engine.Views.IsFollowing(Panel));
        AssertFollows(f, ViewAxes.X, latest: true);
        f.Append(900);
        f.Frame();
        AssertFollows(f, ViewAxes.X, latest: true);
        Assert.Equal((2, 0), f.Engine.History);
        Assert.True(f.Engine.Views.Forward());
        f.Frame();
        Assert.Equal(zoomed, f.View());
    }

    /// <summary>
    /// Linked plots each follow their own data: new rows send nothing, an operation stops both, and a reset makes both follow
    /// where the ranges are the same, and gives the other a view where they are not (Issue #835 decision 14).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A figure of two lines of one table, their views linked; plot 0 follows the latest 100 of x, plot 1 the latest 100 or
    ///   the latest 40; no zoom animation.
    ///
    /// Steps:
    /// - Append 500 rows and draw. Pan plot 0 and draw; append and draw. Reset plot 0 and draw; append and draw.
    ///
    /// Expected:
    /// - The appends make no ViewChanged, and each plot shows its own latest width. The pan tells both, with one x in both, and
    ///   the append after it moves neither. After the reset, plot 0 follows. Plot 1 follows with the same width; with the other
    ///   it stays at the range plot 0 was reset to.
    /// </remarks>
    [Theory]
    [InlineData(100)]
    [InlineData(40)]
    public void Links_CopyOperationsNotFollowing(double other)
    {
        using var f = new Fixture(s => Line(s));
        f.Engine.SetFigure(Figure.VConcat(Line(f.Table), Line(f.Table)));
        var second = new PanelId(1, 0);
        var link = new LinkGroup(LinkKinds.View);
        _ = link.Add(Panel);
        _ = link.Add(second);
        f.Engine.Links.Add(link);
        f.Engine.Views.SetFollow(XFollow.LatestWidth(100));
        f.Engine.Views.SetFollow(XFollow.LatestWidth(other), plot: 1);
        f.Append(500);
        f.Frame();
        Assert.Equal(0, f.ViewChanges);
        Assert.Equal((f.Latest(100), f.Latest(other)), (f.View(Panel).X, f.View(second).X));

        f.Engine.Views.Pan(Panel, new Vector2(30, 20));
        f.Frame();
        Assert.Equal(2, f.ViewChanges);
        var moved = f.View(Panel);
        Assert.Equal(moved, f.View(second));
        f.Append(500);
        f.Frame();
        Assert.Equal((moved, moved), (f.View(Panel), f.View(second)));

        f.Engine.Views.Reset(Panel);
        var reset = f.Latest(100);
        f.Frame();
        f.Append(500);
        f.Frame();
        Assert.Equal(4, f.ViewChanges);
        Assert.Equal(f.Latest(100), f.View(Panel).X);
        Assert.Equal(other == 100, f.Engine.Views.IsFollowing(second, ViewAxes.X));
        Assert.Equal(other == 100 ? f.Latest(100) : reset, f.View(second).X);
        Assert.True(f.Engine.Views.IsFollowing(second, ViewAxes.Y));
    }

    /// <summary>
    /// The turns of a wheel at a still pointer over the x axis give the x back though y follows new rows between them, whose
    /// longer labels move the panel (design §6.2, Issue #633).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line of default axes, following; no zoom animation.
    ///
    /// Steps:
    /// - Set the x view; turn the wheel in at a pixel of the x axis's band; append rows with y a million times as great and draw;
    ///   turn it out at the pixel.
    ///
    /// Expected:
    /// - The panel's left edge moved, and the x is the one before the turns.
    /// </remarks>
    [Fact]
    public void Wheel_WhileYFollows_KeepsItsPixelsShare()
    {
        using var f = new Fixture(s => Line(s));
        f.Engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(100, 200), f.View().Y));
        f.Frame();
        var before = f.View().X;
        var g = f.Engine.Plan!.Guides;
        var (at, left) = (new Vector2(g.Left + 60, g.Top + g.Height + 4), g.Left);
        f.Engine.OnWheel(new WheelEvent(at, 0, 1, ModifierKeys.None, f.Time.GetTimestamp()));
        f.Frame();
        f.Source.Y[f.Rows] = 1.5e6f;
        f.Append(1);
        f.Frame();
        Assert.NotEqual(left, f.Engine.Plan.Guides.Left);
        f.Engine.OnWheel(new WheelEvent(at, 0, -1, ModifierKeys.None, f.Time.GetTimestamp()));
        f.Frame();
        Assert.Equal(before.LowValue, f.View().X.LowValue, 1e-9);
        Assert.Equal(before.HighValue, f.View().X.HighValue, 1e-9);
    }

    /// <summary>
    /// What a plot follows is set and read by the plot's number, before the first frame too, keeps a view as it is, outlives a
    /// new mapping, and is drawn at once over a kept plot; bad arguments are refused.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line of 1,000 rows with a hover, whose frames copy the kept plot; an engine with no plot.
    ///
    /// Steps:
    /// - Set the latest width while x has a view, and reset; set another; set a spec of a log y; set bad widths, rows, plots,
    ///   and axes, and ask with them.
    ///
    /// Expected:
    /// - The view stays until the reset; a set asks for a frame, which draws it; the following is still set over the new spec, and
    ///   the x shows it. ArgumentOutOfRangeException for each bad argument.
    /// </remarks>
    [Fact]
    public void SetFollow_IsAPlotsSetting()
    {
        using var f = new Fixture(s => Line(s));
        var views = f.Engine.Views;
        Assert.Equal(XFollow.Full, views.GetFollow());
        views.SetView(Panel, new PanelView2D(ViewRange.FromValues(10, 20), f.View().Y));
        f.Frame();
        views.SetFollow(XFollow.LatestWidth(100));
        f.Frame();
        Assert.Equal((10.0, 20.0), (f.View().X.LowValue, f.View().X.HighValue));
        views.Reset(Panel);
        f.Frame();
        Assert.Equal(f.Latest(100), f.View().X);

        _ = f.Engine.OnPointer(
            new PointerEvent(PointerEventKind.Move, new(300, 100), PointerButtons.None, PointerButtons.None, ModifierKeys.None, PointerKind.Mouse, 0)
        );
        f.Frame();
        f.Frame();
        var requests = f.Requests;
        views.SetFollow(XFollow.LatestWidth(60));
        Assert.Equal(requests + 1, f.Requests);
        f.Frame();
        Assert.Equal(f.Latest(60), f.View().X);

        f.Engine.SetPlot(Line(f.Table) with { ScaleY = Scale.Symlog(1) });
        f.Frame();
        Assert.Equal(XFollow.LatestWidth(60), views.GetFollow());
        Assert.Equal(f.Latest(60), f.View().X);

        foreach (var width in (double[])[0, -1, double.NaN, double.PositiveInfinity])
        {
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => XFollow.LatestWidth(width));
        }

        _ = Assert.Throws<ArgumentOutOfRangeException>(() => XFollow.LatestRows(1));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => views.SetFollow(XFollow.Full, plot: 1));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => views.GetFollow(-1));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => views.IsFollowing(Panel, ViewAxes.None));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => views.StopFollowing(Panel, (ViewAxes)64));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => f.Engine.FullRange(Panel, ViewAxes.Both));
        using var none = new PlotEngine(new NullBackend(), 100, 100, 1, f.Pool);
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => none.Views.SetFollow(XFollow.Full));
    }

    /// <summary>A frame that follows new rows allocates nothing while the labels it measures are the ones before (requirement P-9).</summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 rows of a line. The latest width and rows with AutoRangeY and no axis drawn, so that no label changes, x
    ///   following or stopped; or default axes with a view of x, whose full range is found again. FullRangeChanged has a handler that reads the ranges.
    ///
    /// Steps:
    /// - Warm up over 10 frames of 500 rows each, then count one more.
    ///
    /// Expected:
    /// - 0 bytes on the engine's thread, and the frame read the new rows.
    /// </remarks>
    [Theory]
    [InlineData("width")]
    [InlineData("rows")]
    [InlineData("unordered")]
    [InlineData("stopped")]
    [InlineData("view")]
    public void Frame_Following_AllocatesNothing(string kind)
    {
        var bare = kind != "view";
        using var f = new Fixture(
            s => (kind == "unordered" ? Points(s) : Line(s)) with { Theme = bare ? TestPlans.Bare : Theme.Light },
            rows: kind == "unordered" ? 20_000 : 200_000,
            follow: kind switch
            {
                "width" or "stopped" => XFollow.LatestWidth(1_000),
                "view" => XFollow.Full,
                _ => XFollow.LatestRows(3_000),
            },
            fits: bare,
            capacity: 210_000
        );
        var width = 0.0;
        f.Engine.FullRangeChanged += () => width += f.Engine.FullRange(Panel, ViewAxes.X).HighValue;
        if (!bare)
        {
            f.Engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(10, 20), ViewRange.FromValues(-1, 1)));
        }
        else if (kind == "stopped")
        {
            f.Engine.Views.StopFollowing(Panel, ViewAxes.X);
        }

        f.Frame();
        PerformanceAssert.DoesNotAllocate(
            () =>
            {
                f.Append(500);
                f.Frame();
            },
            warmUps: 10,
            scenario: kind
        );
        Assert.Equal(f.Rows, f.Engine.Plan!.RowsRead);
        Assert.True(width > 0);
    }

    private static void AssertFollows(Fixture f, ViewAxes axis, bool latest) =>
        Assert.Equal(latest && axis == ViewAxes.X ? f.Latest(100) : f.Engine.FullRange(Panel, axis), axis == ViewAxes.X ? f.View().X : f.View().Y);

    private static (double Low, double High) Ends(ScaleRange range) => (range.Origin + range.Lower, range.Origin + range.Upper);

    /// <summary>Returns a table of x and y 0 to 999, in the category a up to 599 and b from 600; mixed, the odd x up to 599 are b too.</summary>
    private static DataTable Categories(bool mixed = false) =>
        DataTable
            .Create()
            .Add("x", Column.Uniform(0, 1, 1_000))
            .Add("y", Column.Wrap([.. Enumerable.Range(0, 1_000).Select(i => (double)i)]))
            .Add("k", Column.Categorical([.. Enumerable.Range(0, 1_000).Select(i => i < 600 && (!mixed || i % 2 == 0) ? "a" : "b")], ["a", "b"]))
            .Build();

    private static PlotSpec Line(DataTable table) => Plot.Create(table).Line(table.Col<double>("t"), table.Col<float>("y")).Build();

    private static PlotSpec Points(DataTable table) => Plot.Create(table).Point(table.Col<double>("u"), table.Col<float>("y")).Build();

    private static PlotSpec Secondary(DataTable table) =>
        Plot.Create(table)
            .Line(table.Col<double>("t"), table.Col<float>("y"))
            .Line(table.Col<double>("t"), table.Col<float>("z"), l => l.SecondaryX().SecondaryY())
            .ScaleX2(Scale.Linear())
            .ScaleY2(Scale.Linear())
            .Build();

    private static PlotSpec OfKind(DataTable table, string kind)
    {
        var y = table.Col<float>("y");
        return kind switch
        {
            "uniform" => Plot.Create(table).Line(table.Col<double>("x"), y).Build(),
            "integer" => Plot.Create(table).Line(table.Col<long>("n"), y).Build(),
            "log" => Line(table) with { ScaleX = Scale.Log() },
            "reversed" => Line(table) with { ScaleX = Scale.Linear() with { Reverse = true } },
            _ => Line(table),
        };
    }

    /// <summary>The rows a test appends: ordered times above 0, long ones past 2^53, times in no order, and values whose range grows.</summary>
    private sealed class Source
    {
        public Source(int length)
        {
            (T, N, U, Y, Z) = (new double[length], new long[length], new double[length], new float[length], new float[length]);
            var random = new Random(5);
            var t = 1.0;
            for (var i = 0; i < length; i++)
            {
                t += random.NextDouble();
                T[i] = t;
                N[i] = 1_700_000_000_000_000_001 + (3L * i);
                U[i] = (i / 100) + (random.NextDouble() * 50);
                Y[i] = (float)((1 + (i / 1_000.0)) * Math.Sin(i * 0.01));
                Z[i] = 100 * Y[i];
            }
        }

        public double[] T { get; }

        public long[] N { get; }

        public double[] U { get; }

        public float[] Y { get; }

        public float[] Z { get; }

        /// <summary>Returns a table built whole of the rows from one to another, over arrays of its own.</summary>
        public DataTable Whole(int first, int end) =>
            DataTable
                .Create()
                .Add("t", Column.Wrap(T[first..end]))
                .Add("u", Column.Wrap(U[first..end]))
                .Add("y", Column.Wrap(Y[first..end]))
                .Add("z", Column.Wrap(Z[first..end]))
                .Build();
    }

    /// <summary>An engine over a plot of a table that grows, drawn once; its frames wait for the indexes.</summary>
    private sealed class Fixture : IDisposable
    {
        private readonly AppendableTable _table;

        public Fixture(
            Func<DataTable, PlotSpec> make,
            int rows = 1_000,
            XFollow follow = default,
            bool fits = false,
            bool animates = false,
            int capacity = 12_000
        )
        {
            Source = new Source(capacity);
            _table = AppendableTable
                .Create()
                .AddUniform("x", 0, 0.5)
                .Add<double>("t")
                .Add<long>("n")
                .Add<double>("u")
                .Add<float>("y")
                .Add<float>("z")
                .Build();
            Append(rows);
            Engine = new PlotEngine(new NullBackend(), 640, 360, 1, Pool, Time) { WaitsForIndexes = true };
            Engine.Options.ZoomAnimation = animates ? Engine.Options.ZoomAnimation : TimeSpan.Zero;
            Engine.FullRangeChanged += () => FullChanges++;
            Engine.ViewChanged += (in ViewChange _) => ViewChanges++;
            Engine.FrameRequested += () => Requests++;
            Engine.SetPlot(make(Table));
            Engine.Views.SetFollow(follow);
            if (fits)
            {
                Engine.Constraints.Add(new AutoRangeY(Engine));
            }

            Engine.RenderFrame();
        }

        public PlotWorkerPool Pool { get; } = new(1);

        public ManualTime Time { get; } = new();

        public PlotEngine Engine { get; }

        public Source Source { get; }

        public DataTable Table => _table.Table;

        public int Rows { get; private set; }

        public int FullChanges { get; private set; }

        public int ViewChanges { get; private set; }

        public int Requests { get; private set; }

        public void Append(int count)
        {
            var rows = Rows..(Rows + count);
            using var batch = _table.BeginAppend(count);
            batch.Write(Table.Col<double>("t"), Source.T.AsSpan(rows));
            batch.Write(Table.Col<long>("n"), Source.N.AsSpan(rows));
            batch.Write(Table.Col<double>("u"), Source.U.AsSpan(rows));
            batch.Write(Table.Col<float>("y"), Source.Y.AsSpan(rows));
            batch.Write(Table.Col<float>("z"), Source.Z.AsSpan(rows));
            batch.Commit();
            Rows += count;
        }

        /// <summary>Moves the time and draws a frame, as a host that checks the rows does.</summary>
        public void Frame(double milliseconds = 16)
        {
            Time.Advance(TimeSpan.FromMilliseconds(milliseconds));
            _ = Engine.CheckRows();
            Engine.RenderFrame();
        }

        public (ViewRange X, ViewRange Y) View() => View(Panel);

        public (ViewRange X, ViewRange Y) View(PanelId panel)
        {
            var view = (PanelView2D)Engine.CurrentView(panel);
            return (view.X, view.Y);
        }

        /// <summary>Returns the latest width of the times, by the array.</summary>
        public ViewRange Latest(double width) => ViewRange.FromValues(Source.T[Rows - 1] - width, Source.T[Rows - 1]);

        public void Dispose()
        {
            Engine.Dispose();
            _table.Dispose();
            Pool.Dispose();
        }
    }
}
