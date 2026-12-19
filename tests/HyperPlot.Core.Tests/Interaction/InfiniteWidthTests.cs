using System.Numerics;
using HyperPlot.Interaction;

namespace HyperPlot.Tests;

/// <summary>
/// What a range near the ends of <see cref="double"/> does today (Issue #403): a range whose width Upper − Lower does not
/// fit in a double has no rule in the design yet. These tests assert the behavior of <c>main</c> as it is, so that the
/// gate stays green; the fix of Issue #403 replaces their Expected with the design's rule.
/// </summary>
public sealed class InfiniteWidthTests
{
    private const double Max = double.MaxValue;
    private static readonly PanelId Panel = new(0, 0);
    private static readonly double[] Huge = [-Max, -1e308, 0, 1e308, Max];
    private static readonly double[] Wide = [-8e307, -4e307, 0, 4e307, 8e307];
    private static readonly double[] Plain = [10, 30, 50, 70, 90];

    /// <summary>
    /// Today an x domain near the ends of double is refused as too narrow when the pixel-column boundaries are made, both
    /// when its width does not fit in a double and when it does (Issue #403).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Five points with x of [−MaxValue, −1e308, 0, 1e308, MaxValue] or [−8e307, −4e307, 0, 4e307, 8e307], y in [0, 100].
    ///
    /// Steps:
    /// - Draw a frame at 640 × 360 with the x domain given as [−MaxValue, MaxValue], learned, given as [−8e307, 8e307], and
    ///   learned from the second column.
    ///
    /// Expected:
    /// - Each throws ArgumentException saying that the domain is too narrow for the pixel columns: with the width past double,
    ///   (d − Lower) of the first boundary is ∞ · 0 = NaN; with the width 1.6e308, the product width · k of the boundaries
    ///   (PlotPanel.Write) is ∞ from k = 2 on.
    /// </remarks>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void XDomain_NearTheEndsOfDouble_ThrowsAsTooNarrowToday(bool pastDouble, bool given)
    {
        using var t = new Table();
        var x = pastDouble ? t.Huge : t.Wide;
        var (low, high) = pastDouble ? (-Max, Max) : (-8e307, 8e307);
        var builder = Plot.Create(t.Data).Point(x, t.Plain).ScaleY(Scale.Linear().WithDomain(0, 100));
        builder = given ? builder.ScaleX(Scale.Linear().WithDomain(low, high)) : builder;
        using var engine = new PlotEngine(new NullBackend(), 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(builder.Build());

        var thrown = Assert.Throws<ArgumentException>(() => engine.RenderFrame());
        Assert.Contains("too narrow for 590 pixel columns", thrown.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Today a y domain whose width does not fit in a double is taken, given or learned, and draws the finite points at the
    /// panel's bottom or not at all, with no tick, no hit, and a value of +∞ under a pixel (Issue #403).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Five points with x in [0, 100] and y of [−MaxValue, −1e308, 0, 1e308, MaxValue]; 640 × 360.
    ///
    /// Steps:
    /// - Draw with the y domain given as [−MaxValue, MaxValue], and learned.
    /// - Read the domain, the y ticks, the markers, each point's pixel, the hit test (XY, 8 pixels) at the panel's middle, and
    ///   the value under a pixel a quarter down the panel.
    ///
    /// Expected:
    /// - The domain is the origin long.MinValue (the floor of −MaxValue clamped, design §3.6) with the differences ±MaxValue:
    ///   the low difference is not in [0, 1).
    /// - No y tick: the extended algorithm finds no candidate over a range of ∞.
    /// - Three markers, rows 0 to 2, all at the panel's bottom: (d − Lower) / ∞ is 0 for every finite d − Lower. Rows 3 and
    ///   4 have a NaN pixel (∞ / ∞) and are not drawn.
    /// - The hit test at the middle answers nothing; the y value under the pixel is +∞ (Lower + share · ∞).
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void YDomain_WidthPastDouble_DrawsThePointsAtTheBottomToday(bool given)
    {
        using var t = new Table();
        var builder = Plot.Create(t.Data).Point(t.Plain, t.Huge).ScaleX(Scale.Linear().WithDomain(0, 100));
        builder = given ? builder.ScaleY(Scale.Linear().WithDomain(-Max, Max)) : builder;
        using var engine = Drawn(builder.Build());
        var g = engine.Plan!.Guides;
        var bottom = (double)(g.Top + g.Height);

        Assert.Equal(new ScaleRange(long.MinValue, -Max, Max), g.Y.Domain);
        Assert.Equal(0, g.Y.Count);
        var markers = engine.Plan.List.Markers.ToArray();
        Assert.Equal([bottom, bottom, bottom], markers.Select(m => (double)m.Center.Y));
        for (var row = 0; row < Huge.Length; row++)
        {
            var pixel = engine.ViewToPixel(Panel, ViewRange.FromValues(Plain[row], Plain[row]), ViewRange.FromValues(Huge[row], Huge[row]));
            Assert.True(row < 3 ? pixel.Y == bottom : float.IsNaN(pixel.Y), $"row {row}'s pixel y is {pixel.Y}");
        }

        var middle = new Vector2(g.Left + (g.Width / 2f), g.Top + (g.Height / 2f));
        Assert.Equal(0, engine.HitTest(middle, 8, HitMode.XY, new SeriesHit[4]));
        var under = engine.PixelToView(Panel, new Vector2(g.Left + (g.Width / 4f), g.Top + (g.Height / 4f)));
        Assert.Equal(double.PositiveInfinity, under.Y.Lower);
    }

    /// <summary>
    /// Today a pan and a zoom keep a y view whose width does not fit in a double: the pan moves neither axis, and a zoom in
    /// moves x alone (Issue #403).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The scene of <see cref="YDomain_WidthPastDouble_DrawsThePointsAtTheBottomToday"/> with the y domain given as
    ///   [−MaxValue, MaxValue]; no zoom animation.
    ///
    /// Steps:
    /// - Pan by (64, 64) pixels; show the full view; zoom in by 2 at a pixel a quarter across and down.
    ///
    /// Expected:
    /// - After the pan, both ranges are the ones before: share · ∞ makes an end ∞ or NaN, which the zoom limits refuse.
    /// - After the zoom, y is the one before and x is half as wide.
    /// </remarks>
    [Fact]
    public void YView_WidthPastDouble_PanAndZoomKeepItToday()
    {
        using var t = new Table();
        var spec = Plot.Create(t.Data)
            .Point(t.Plain, t.Huge)
            .ScaleX(Scale.Linear().WithDomain(0, 100))
            .ScaleY(Scale.Linear().WithDomain(-Max, Max))
            .Build();
        using var engine = Drawn(spec);
        var g = engine.Plan!.Guides;
        var before = View(engine);

        engine.Views.Pan(Panel, new Vector2(64, 64));
        engine.RenderFrame();
        Assert.Equal(before, View(engine));

        engine.Views.Reset(Panel, false);
        engine.Views.ZoomAt(Panel, new Vector2(g.Left + (g.Width / 4f), g.Top + (g.Height / 4f)), 2);
        engine.RenderFrame();
        var zoomed = View(engine);
        Assert.Equal(before.Y, zoomed.Y);
        Assert.Equal((before.X.Upper - before.X.Lower) / 2, zoomed.X.Upper - zoomed.X.Lower, 1e-9);
    }

    /// <summary>
    /// Today a zoom out whose width would not fit in a double is refused for both axes, while a view set to such a width is
    /// taken and draws as <see cref="YDomain_WidthPastDouble_DrawsThePointsAtTheBottomToday"/> (Issue #403).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Five points with x in [0, 100] and y of [−8e307, −4e307, 0, 4e307, 8e307], the y domain learned (width 1.6e308, which
    ///   fits); no zoom animation.
    ///
    /// Steps:
    /// - Read the y ticks; zoom out by 2 at a pixel a quarter across and down; set the view's y to [−MaxValue, MaxValue].
    ///
    /// Expected:
    /// - Before: 7 y ticks and 5 markers.
    /// - After the zoom out, both ranges are the ones before: y's upper end would be −1.2e308 + 3.2e308 = ∞, which the zoom
    ///   limits refuse, and they refuse the whole view, x included.
    /// - After the view is set: the view's y is [−MaxValue, MaxValue] (the check of a view looks at the ends alone), no y
    ///   tick, and 3 markers, all at the panel's bottom.
    /// </remarks>
    [Fact]
    public void YView_ZoomOutPastDouble_IsRefusedAndASetViewIsTakenToday()
    {
        using var t = new Table();
        using var engine = Drawn(Plot.Create(t.Data).Point(t.Plain, t.Wide).ScaleX(Scale.Linear().WithDomain(0, 100)).Build());
        var g = engine.Plan!.Guides;
        Assert.Equal((7, 5), (g.Y.Count, engine.Plan.List.Markers.Length));
        var before = View(engine);

        engine.Views.ZoomAt(Panel, new Vector2(g.Left + (g.Width / 4f), g.Top + (g.Height / 4f)), 0.5);
        engine.RenderFrame();
        Assert.Equal(before, View(engine));

        engine.Views.SetView(Panel, new PanelView2D(before.X, ViewRange.FromValues(-Max, Max)));
        engine.RenderFrame();
        g = engine.Plan.Guides;
        var bottom = (double)(g.Top + g.Height);
        Assert.Equal((-Max, Max), (View(engine).Y.Lower, View(engine).Y.Upper));
        Assert.Equal(0, g.Y.Count);
        Assert.Equal([bottom, bottom, bottom], engine.Plan.List.Markers.ToArray().Select(m => (double)m.Center.Y));
    }

    private static PlotEngine Drawn(PlotSpec spec)
    {
        var engine = new PlotEngine(new NullBackend(), 640, 360) { WaitsForIndexes = true };
        engine.Options.ZoomAnimation = TimeSpan.Zero;
        engine.SetPlot(spec);
        engine.RenderFrame();
        return engine;
    }

    private static (ViewRange X, ViewRange Y) View(PlotEngine engine)
    {
        var view = (PanelView2D)engine.CurrentView(Panel);
        return (view.X, view.Y);
    }

    /// <summary>The columns of the scenes: y or x of <see cref="Huge"/>, <see cref="Wide"/>, and <see cref="Plain"/>.</summary>
    private sealed class Table : IDisposable
    {
        private readonly Column<double> _huge = Column.Wrap(InfiniteWidthTests.Huge);
        private readonly Column<double> _wide = Column.Wrap(InfiniteWidthTests.Wide);
        private readonly Column<double> _plain = Column.Wrap(InfiniteWidthTests.Plain);

        public Table() => Data = DataTable.Create().Add("h", _huge).Add("w", _wide).Add("p", _plain).Build();

        public DataTable Data { get; }

        public ColumnRef<double> Huge => Data.Col<double>("h");

        public ColumnRef<double> Wide => Data.Col<double>("w");

        public ColumnRef<double> Plain => Data.Col<double>("p");

        public void Dispose()
        {
            _huge.Dispose();
            _wide.Dispose();
            _plain.Dispose();
        }
    }
}
