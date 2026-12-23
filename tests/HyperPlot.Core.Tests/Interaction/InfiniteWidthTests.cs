using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>
/// The width of a domain and a view range (design §4.8 "範囲の幅", Issue #403): a range whose ends are finite and whose width
/// Upper − Lower is not a finite double is refused at every entry, and a range a finite width near double.MaxValue draws.
/// </summary>
public sealed class InfiniteWidthTests
{
    private const double Max = double.MaxValue;
    private const double TwoTo63 = 9_223_372_036_854_775_808.0;
    private static readonly PanelId Panel = new(0, 0);
    private static readonly double[] Huge = [-Max, -1e308, 0, 1e308, Max];
    private static readonly double[] Wide = [-8e307, -4e307, 0, 4e307, 8e307];
    private static readonly double[] Plain = [10, 30, 50, 70, 90];
    private static readonly double[] Big = [1e308, 1.1e308, 1.2e308, 1.3e308, 1.4e308];
    private static readonly double[] Mapped = [-1e8, -5e7, 0, 5e7, 1e8];

    /// <summary>
    /// A given domain whose width is past double throws ArgumentException, through WithDomain and through a domain set with
    /// <c>with</c>, on linear, on pow, and on a user's transform (design §4.2, §4.8 "範囲の幅").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The ranges [−MaxValue, MaxValue] and [−1e308, 1e308]: both ends finite, each width past MaxValue.
    ///
    /// Steps:
    /// - Call WithDomain on linear, on pow with k = 1, and on a transform that maps each value to itself.
    /// - Render a point layer whose x, then y, linear scale holds the range set with <c>with</c>.
    ///
    /// Expected:
    /// - Each throws ArgumentException. The finite width [−8e307, 8e307] passes each WithDomain.
    /// </remarks>
    [Theory]
    [InlineData(-Max, Max)]
    [InlineData(-1e308, 1e308)]
    public void GivenDomain_WidthPastDouble_Throws(double low, double high)
    {
        _ = Assert.Throws<ArgumentException>(() => Scale.Linear().WithDomain(low, high));
        _ = Assert.Throws<ArgumentException>(() => Scale.Pow(1).WithDomain(low, high));
        _ = Assert.Throws<ArgumentException>(() => Scale.Transform(new Identity()).WithDomain(low, high));
        _ = Scale.Linear().WithDomain(-8e307, 8e307);
        _ = Scale.Pow(1).WithDomain(-8e307, 8e307);
        _ = Scale.Transform(new Identity()).WithDomain(-8e307, 8e307);

        using var t = new Table();
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, 100, 100);
        var spec = Plot.Create(t.Data).Point(t.Plain, t.Plain).Theme(TestPlans.Bare).Build();
        var wide = new LinearScaleSpec { Domain = (low, high) };
        _ = Assert.Throws<ArgumentException>(() => plan.Render(spec with { ScaleX = wide }));
        _ = Assert.Throws<ArgumentException>(() => plan.Render(spec with { ScaleY = wide }));
    }

    /// <summary>
    /// A learned domain whose width would be past double fails the layer that brings the far end with
    /// InvalidOperationException naming its column, on the x, y, secondary y, color, and size scales (design §4.2, §4.8).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A column "h" of [−MaxValue, −1e308, 0, 1e308, MaxValue] and a column "p" of values in [10, 90]; the other scales given
    ///   as [0, 100].
    ///
    /// Steps:
    /// - Render a point layer with "h" on the scale under test, its domain learned.
    /// - Render two layers on x: "pos" of [0, MaxValue] first, then "neg" of [−MaxValue, 0].
    ///
    /// Expected:
    /// - InvalidOperationException naming "h".
    /// - With two layers, the exception names "neg", the layer whose range makes the width past double.
    /// </remarks>
    [Theory]
    [InlineData("x")]
    [InlineData("y")]
    [InlineData("y2")]
    [InlineData("color")]
    [InlineData("size")]
    public void LearnedDomain_WidthPastDouble_FailsTheLayer(string channel)
    {
        using var t = new Table();
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, 100, 100);
        var hundred = Scale.Linear().WithDomain(0, 100);
        var builder = channel switch
        {
            "x" => Plot.Create(t.Data).Point(t.Huge, t.Plain).ScaleY(hundred),
            "y" => Plot.Create(t.Data).Point(t.Plain, t.Huge).ScaleX(hundred),
            "y2" => Plot.Create(t.Data)
                .Point(t.Plain, t.Plain)
                .Point(t.Plain, t.Huge, p => p.SecondaryY())
                .ScaleX(hundred)
                .ScaleY(hundred)
                .ScaleY2(Scale.Linear()),
            "color" => Plot.Create(t.Data).Point(t.Plain, t.Plain, p => p.ColorBy(t.Huge)).ScaleX(hundred).ScaleY(hundred),
            _ => Plot.Create(t.Data).Point(t.Plain, t.Plain, p => p.SizeBy(t.Huge)).ScaleX(hundred).ScaleY(hundred),
        };

        var thrown = Assert.Throws<InvalidOperationException>(() => plan.Render(builder.Theme(TestPlans.Bare).Build()));
        Assert.Contains("\"h\"", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("finite double", thrown.Message, StringComparison.Ordinal);

        using var pos = Column.Wrap(new[] { 0, Max });
        using var neg = Column.Wrap(new[] { -Max, 0 });
        using var ys = Column.Wrap(new[] { 10.0, 90 });
        var two = DataTable.Create().Add("pos", pos).Add("neg", neg).Add("y", ys).Build();
        var both = Plot.Create(two)
            .Point(two.Col<double>("pos"), two.Col<double>("y"))
            .Point(two.Col<double>("neg"), two.Col<double>("y"))
            .ScaleY(hundred)
            .Theme(TestPlans.Bare)
            .Build();
        var second = Assert.Throws<InvalidOperationException>(() => plan.Render(both));
        Assert.Contains("\"neg\"", second.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A domain a finite width near double.MaxValue apart draws: the W + 1 pixel-column boundaries and the H + 1 pixel-row
    /// boundaries increase, made as the lower difference plus (width / W) · k, and the points land where the exact fraction
    /// puts them (design §4.8 "描く", Issue #403).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Five points with x of [−8e307, −4e307, 0, 4e307, 8e307] and y in [10, 90]; a 100 × 100 target without guides.
    ///
    /// Steps:
    /// - Render with the x domain given as [−8e307, 8e307], and learned.
    /// - Read the panel's x boundaries, and the y boundaries of a record context whose y axis has the same domain and 100 rows.
    ///
    /// Expected:
    /// - No exception; the markers' x are 0, 25, 50, 75, and 100: the fractions are exact quarters.
    /// - The 101 boundaries on each axis increase strictly and lie within 1e-12 of the width of the reference
    ///   lower + (upper / 100 − lower / 100) · k, which halves nothing past double.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Domain_FiniteWidthNearMaxValue_DrawsAtTheExactPixels(bool given)
    {
        using var t = new Table();
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, 100, 100);
        var builder = Plot.Create(t.Data).Point(t.Wide, t.Plain).ScaleY(Scale.Linear().WithDomain(0, 100)).Theme(TestPlans.Bare);
        builder = given ? builder.ScaleX(Scale.Linear().WithDomain(-8e307, 8e307)) : builder;

        var list = plan.Render(builder.Build());
        Assert.Equal([0f, 25f, 50f, 75f, 100f], list.Markers.ToArray().Select(m => m.Center.X));
        var panel = plan.Panels[0];
        AssertBoundaries(panel.X, panel.Boundaries.AsSpan(), 100);

        var domain = ScaleRange.FromDouble(-8e307, 8e307);
        var context = new RecordContext(
            new PlotGuides(new TextEngine(new FakeTextBackend()), 1, 100, 100),
            new M4Batch(),
            new RenderList(),
            new GeomFrame()
        )
        {
            Space = new PanelSpace3D(PlotWorkerPool.Shared),
        };
        var x = new GeomFrame.Axis(null, ScaleRange.FromDouble(0, 100), false, false, 0, 100);
        context.Begin(x, new GeomFrame.Axis(null, domain, true, false, 0, 100), panel.Boundaries, 1, false, (0, 0, 100, 100), null);
        AssertBoundaries(domain, context.YBoundaries(), 100);
    }

    /// <summary>
    /// A domain a width within an ulp of double.MaxValue has finite boundaries that increase, the last one the upper end
    /// itself: (width / W) · W rounds past such a width to ∞ (design §4.8 "描く", Issue #403).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Points with x and y in [10, 90]; a 100 × 100 target without guides; the x domain given as [0, upper].
    ///
    /// Steps:
    /// - Render, and read the panel's x boundaries and the y boundaries of a record context with the same domain on y.
    ///
    /// Expected:
    /// - Each of the 101 boundaries on each axis is finite and above the one before, and the last equals upper.
    /// </remarks>
    [Theory]
    [InlineData(Max)]
    [InlineData(1.7976931348623155e308)]
    public void Domain_WidthWithinAnUlpOfMaxValue_EndsAtTheUpperEnd(double upper)
    {
        using var t = new Table();
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, 100, 100);
        var spec = Plot.Create(t.Data)
            .Point(t.Plain, t.Plain)
            .ScaleX(Scale.Linear().WithDomain(0, upper))
            .ScaleY(Scale.Linear().WithDomain(0, 100))
            .Theme(TestPlans.Bare)
            .Build();

        _ = plan.Render(spec);
        var panel = plan.Panels[0];
        var domain = ScaleRange.FromDouble(0, upper);
        var context = new RecordContext(
            new PlotGuides(new TextEngine(new FakeTextBackend()), 1, 100, 100),
            new M4Batch(),
            new RenderList(),
            new GeomFrame()
        )
        {
            Space = new PanelSpace3D(PlotWorkerPool.Shared),
        };
        var x = new GeomFrame.Axis(null, ScaleRange.FromDouble(0, 100), false, false, 0, 100);
        context.Begin(x, new GeomFrame.Axis(null, domain, true, false, 0, 100), panel.Boundaries, 1, false, (0, 0, 100, 100), null);
        foreach (var boundaries in new[] { panel.Boundaries.ToArray(), context.YBoundaries().ToArray() })
        {
            Assert.Equal(101, boundaries.Length);
            for (var k = 0; k < boundaries.Length; k++)
            {
                Assert.True(double.IsFinite(boundaries[k]) && (k == 0 || boundaries[k - 1] < boundaries[k]), $"boundary {k} is {boundaries[k]}");
            }

            Assert.Equal(upper, boundaries[^1]);
        }
    }

    /// <summary>
    /// A domain whose lower end lies outside the range of long keeps its clamped origin through anchoring, and draws as the
    /// same values with the origin 0 would: the markers, the ticks, and the hit test (design §3.6 "原点が long に収まらないとき").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Five points with x in [10, 90] and y of [−8e307, −4e307, 0, 4e307, 8e307], the y domain learned; 640 × 360.
    ///
    /// Steps:
    /// - Anchor ranges with the lower end −1e19 and 1e19 (outside long), and −9e18 (inside), and anchor each result again.
    /// - Draw; read the y domain, the markers, the y ticks, and the hit test (XY, 8 pixels) at each point's pixel.
    ///
    /// Expected:
    /// - −1e19 and 1e19 give the origins long.MinValue and long.MaxValue with the lower difference outside [0, 1); −9e18 gives
    ///   the origin −9e18 and the difference 0. A second anchoring changes no bit.
    /// - The y domain has the origin long.MinValue and the differences −8e307 and 8e307. The markers' y are the panel's bottom
    ///   less 0, 1/4, 1/2, 3/4, and 1 of its height. Each tick's pixel is (v + 8e307) / 1.6e308 · the height, in doubles with
    ///   the origin 0. Each point's pixel hits its row with its value.
    /// </remarks>
    [Fact]
    public void ClampedOrigin_KeepsItsDifferences_AndMapsAsOriginZero()
    {
        foreach (
            var (low, origin, inside) in new[]
            {
                (-1e19, long.MinValue, false),
                (1e19, long.MaxValue, false),
                (-9e18, -9_000_000_000_000_000_000L, true),
            }
        )
        {
            var range = ScaleRange.FromDouble(low, low + 1e18);
            Assert.Equal((origin, inside), (range.Origin, range.Lower is >= 0 and < 1));
            Assert.Equal(range, range.Anchor());
        }

        using var t = new Table();
        using var engine = Drawn(Plot.Create(t.Data).Point(t.Plain, t.Wide).ScaleX(Scale.Linear().WithDomain(0, 100)).Build());
        var g = engine.Plan!.Guides;
        Assert.Equal(new ScaleRange(long.MinValue, -8e307, 8e307), g.Y.Domain);
        var bottom = (double)(g.Top + g.Height);
        double[] shares = [0, 0.25, 0.5, 0.75, 1];
        Assert.Equal(shares.Select(s => (float)(bottom - (s * g.Height))), engine.Plan.List.Markers.ToArray().Select(m => m.Center.Y));
        Assert.True(g.Y.Count >= 2, $"{g.Y.Count} y ticks");
        for (var i = 0; i < g.Y.Count; i++)
        {
            var value = g.Y.NumberAt(i).Value;
            Assert.Equal((value + 8e307) / 1.6e308 * g.Y.Length, g.Y.Pixels[i], 1e-9);
        }

        var hits = new SeriesHit[4];
        for (var row = 0; row < Wide.Length; row++)
        {
            var pixel = engine.ViewToPixel(Panel, ViewRange.FromValues(Plain[row], Plain[row]), ViewRange.FromValues(Wide[row], Wide[row]));
            pixel = new Vector2(pixel.X, Math.Clamp(pixel.Y, g.Top + 1, g.Top + g.Height - 1));
            var n = engine.HitTest(pixel, 8, HitMode.XY, hits);
            Assert.True(n == 1 && hits[0].Row == row && hits[0].Y == Wide[row], $"row {row}: {n} hits");
        }
    }

    /// <summary>
    /// A view whose width is past double throws ArgumentException, from SetView and from a constraint's Set2D (design §6.2).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The scene of <see cref="ClampedOrigin_KeepsItsDifferences_AndMapsAsOriginZero"/>; a constraint that calls Set2D with
    ///   the range [−MaxValue, MaxValue] on y and keeps what it throws.
    ///
    /// Steps:
    /// - Set the view with x of [−MaxValue, MaxValue], then y of it. Add the constraint and zoom in by 2 at the middle.
    ///
    /// Expected:
    /// - SetView throws ArgumentException for each axis, and the view stays. The constraint's Set2D threw ArgumentException.
    /// </remarks>
    [Fact]
    public void View_WidthPastDouble_Throws()
    {
        using var t = new Table();
        using var engine = Drawn(Plot.Create(t.Data).Point(t.Plain, t.Wide).ScaleX(Scale.Linear().WithDomain(0, 100)).Build());
        var before = View(engine);
        var huge = ViewRange.FromValues(-Max, Max);

        _ = Assert.Throws<ArgumentException>(() => engine.Views.SetView(Panel, new PanelView2D(huge, before.Y)));
        _ = Assert.Throws<ArgumentException>(() => engine.Views.SetView(Panel, new PanelView2D(before.X, huge)));
        Assert.Equal(before, View(engine));

        var setter = new SetHugeY();
        engine.Constraints.Add(setter);
        var g = engine.Plan!.Guides;
        engine.Views.ZoomAt(Panel, new Vector2(g.Left + (g.Width / 2f), g.Top + (g.Height / 2f)), 2);
        _ = Assert.IsType<ArgumentException>(setter.Thrown);
    }

    /// <summary>
    /// The zoom limits refuse a zoom out and a pan whose range would leave a finite width or finite ends: the view stays, and
    /// no ViewChanged is raised (design §6.2, §4.8 "範囲の幅").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The scene of <see cref="ClampedOrigin_KeepsItsDifferences_AndMapsAsOriginZero"/> (y learned, width 1.6e308); no zoom
    ///   animation.
    ///
    /// Steps:
    /// - Zoom out by 2 at a pixel a quarter across and down; pan y by 10^6 pixels; zoom in by 2 there.
    ///
    /// Expected:
    /// - After the zoom out and the pan, both ranges are the ones before and no ViewChanged came. The zoom in changes the view
    ///   and raises one, so the count is not blind.
    /// </remarks>
    [Fact]
    public void View_OperationsPastDouble_AreRefused()
    {
        using var t = new Table();
        using var engine = Drawn(Plot.Create(t.Data).Point(t.Plain, t.Wide).ScaleX(Scale.Linear().WithDomain(0, 100)).Build());
        var changes = 0;
        engine.ViewChanged += (in ViewChange _) => changes++;
        var g = engine.Plan!.Guides;
        var at = new Vector2(g.Left + (g.Width / 4f), g.Top + (g.Height / 4f));
        var before = View(engine);

        engine.Views.ZoomAt(Panel, at, 0.5);
        engine.RenderFrame();
        engine.Views.Pan(Panel, new Vector2(0, 1e6f), ViewAxes.Y);
        engine.RenderFrame();
        Assert.Equal((before, 0), (View(engine), changes));

        engine.Views.ZoomAt(Panel, at, 2);
        engine.RenderFrame();
        Assert.NotEqual(before, View(engine));
        Assert.Equal(1, changes);
    }

    /// <summary>
    /// AutoRangeY keeps the previous y when the rows in view have a y range past double, and takes the range otherwise
    /// (design §6.2 "Y の自動範囲").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Lines over x 0 to 999 with the y domain given as [0, 1]: one whose y holds −MaxValue and MaxValue at rows 400 and
    ///   600, one whose y holds −1 and 1 there; AutoRangeY; no zoom animation.
    ///
    /// Steps:
    /// - Zoom x alone in by 2 at the middle.
    ///
    /// Expected:
    /// - The first keeps y [0, 1]; the second takes y [−1, 1].
    /// </remarks>
    [Theory]
    [InlineData(Max)]
    [InlineData(1.0)]
    public void AutoRangeY_WidthPastDouble_KeepsTheY(double far)
    {
        var ys = new double[1000];
        (ys[400], ys[600]) = (-far, far);
        using var y = Column.Wrap(ys);
        var table = DataTable.Create().Add("x", Column.Uniform(0, 1, ys.Length)).Add("y", y).Build();
        var spec = Plot.Create(table).Line(table.Col<double>("x"), table.Col<double>("y")).ScaleY(Scale.Linear().WithDomain(0, 1)).Build();
        using var engine = Drawn(spec);
        engine.Constraints.Add(new AutoRangeY(engine));
        var g = engine.Plan!.Guides;

        engine.Views.ZoomAt(Panel, new Vector2(g.Left + (g.Width / 2f), g.Top + (g.Height / 2f)), 2, ViewAxes.X);
        engine.RenderFrame();
        var view = View(engine).Y;
        Assert.Equal(far == Max ? (0.0, 1.0) : (-1.0, 1.0), (view.LowValue, view.HighValue));
    }

    /// <summary>
    /// Nice does not widen a learned domain to ticks a width past double apart: the final domain keeps finite ends and a
    /// finite width, holds the learned one, and has ticks (design §4.8 "範囲の幅", §4.6).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Points with x of −8.9e307 and 8.9e307 (width 1.78e308), the x scale linear with Nice and its domain learned; 640 × 360.
    ///
    /// Steps:
    /// - Draw and read the x axis.
    ///
    /// Expected:
    /// - The final domain's ends and width are finite, it holds [−8.9e307, 8.9e307], and the axis has at least 2 ticks.
    /// </remarks>
    [Fact]
    public void Nice_PastDouble_DoesNotWiden()
    {
        using var x = Column.Wrap(new[] { -8.9e307, 8.9e307 });
        using var y = Column.Wrap(new[] { 10.0, 90 });
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        var spec = Plot.Create(table)
            .Point(table.Col<double>("x"), table.Col<double>("y"))
            .ScaleX(Scale.Linear() with { Nice = true })
            .ScaleY(Scale.Linear().WithDomain(0, 100))
            .Build();
        using var engine = Drawn(spec);
        var axis = engine.Plan!.Guides.X;
        var final = axis.FinalDomain;

        Assert.True(double.IsFinite(final.Lower) && double.IsFinite(final.Upper) && final.HasFiniteWidth, $"final {final}");
        var (low, high) = ((double)final.Origin + final.Lower, (double)final.Origin + final.Upper);
        Assert.True(low <= -8.9e307 && high >= 8.9e307, $"final [{low}, {high}]");
        Assert.True(axis.Count >= 2, $"{axis.Count} ticks");
    }

    /// <summary>
    /// An image's extent whose width or height is past double throws ArgumentOutOfRangeException, from the builder and from
    /// the compile of a spec made directly (design §4.1 "行 G9 の image", §4.8).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A numeric raster of 2 × 2.
    ///
    /// Steps:
    /// - Set the extents (−MaxValue, MaxValue, 0, 1) and (0, 1, −MaxValue, MaxValue) through ImageBuilder.Extent, and render
    ///   an ImageLayerSpec holding each.
    ///
    /// Expected:
    /// - ArgumentOutOfRangeException each time. The extent (−8e307, 8e307, 0, 1) is taken by the builder.
    /// </remarks>
    [Fact]
    public void ImageExtent_WidthPastDouble_Throws()
    {
        using var values = Column.Wrap(new float[] { 1, 2, 3, 4 });
        var raster = Raster.Of(values, 2);
        var table = DataTable.Create().Build();
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, 100, 100);
        foreach (var extent in new[] { new RasterExtent(-Max, Max, 0, 1), new RasterExtent(0, 1, -Max, Max) })
        {
            _ = Assert.Throws<ArgumentOutOfRangeException>(() =>
                Plot.Create(table).Image(raster, i => i.Extent(extent.Left, extent.Right, extent.Bottom, extent.Top))
            );
            var spec = new PlotSpec
            {
                Theme = TestPlans.Bare,
                Data = table,
                Layers = [new ImageLayerSpec { Raster = raster, Extent = extent }],
                ScaleX = Scale.Linear(),
                ScaleY = Scale.Linear(),
            };
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => plan.Render(spec));
        }

        _ = Plot.Create(table).Image(raster, i => i.Extent(-8e307, 8e307, 0, 1));
    }

    /// <summary>A selection whose range is past double wide throws ArgumentException, on each kind and axis (design §6.4).</summary>
    /// <remarks>
    /// Preconditions:
    /// - The scene of <see cref="ClampedOrigin_KeepsItsDifferences_AndMapsAsOriginZero"/>.
    ///
    /// Steps:
    /// - Select a rectangle with x, then y, of [−MaxValue, MaxValue]; an x range of it; a lasso with x of it; then a rectangle
    ///   of finite widths.
    ///
    /// Expected:
    /// - ArgumentException for each past double; the last is taken.
    /// </remarks>
    [Fact]
    public void Select_WidthPastDouble_Throws()
    {
        using var t = new Table();
        using var engine = Drawn(Plot.Create(t.Data).Point(t.Plain, t.Wide).ScaleX(Scale.Linear().WithDomain(0, 100)).Build());
        var (huge, x, y) = (ViewRange.FromValues(-Max, Max), ViewRange.FromValues(10.0, 20.0), ViewRange.FromValues(-1e307, 1e307));
        Vector2[] triangle = [new(0, 0), new(1, 0), new(0, 1)];

        _ = Assert.Throws<ArgumentException>(() => engine.Select(Selection2D.Rectangle(Panel, huge, y)));
        _ = Assert.Throws<ArgumentException>(() => engine.Select(Selection2D.Rectangle(Panel, x, huge)));
        _ = Assert.Throws<ArgumentException>(() => engine.Select(Selection2D.XRange(Panel, huge)));
        _ = Assert.Throws<ArgumentException>(() => engine.Select(Selection2D.Lasso(Panel, huge, y, triangle)));
        engine.Select(Selection2D.Rectangle(Panel, x, y));
        Assert.NotNull(engine.Selection(0));
    }

    /// <summary>
    /// In an engine that does not wait, a learned domain whose width would be past double fails the layer that brings it and
    /// RenderFrame does not throw: from a column, from an area's baseline, and from a transform's mapped ends (design §4.2,
    /// §4.8 "範囲の幅").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Layer 0: points with x and y of [10, 90]. Layer 1, by case: points with y of [−MaxValue, MaxValue]; an area with y
    ///   of [1e308, 1.4e308] and the baseline −1e308; points with y of [−1e8, 1e8] on a y scale that maps v to v · 1e300.
    /// - The x domain given as [0, 100]; an engine of 640 × 360 that does not wait for the indexes.
    ///
    /// Steps:
    /// - Render frames until a work failure comes and the frame is not provisional.
    ///
    /// Expected:
    /// - No frame throws; one failure, of layer 1, an InvalidOperationException; the y domain is layer 0's alone ([10, 90],
    ///   or [1e301, 9e301] mapped), and the five points of layer 0 are drawn.
    /// </remarks>
    [Theory]
    [InlineData("column")]
    [InlineData("baseline")]
    [InlineData("mapped")]
    public void LearnedDomain_WidthPastDouble_FailsTheLayerInAnEngine(string source)
    {
        using var plain = Column.Wrap(Plain);
        using var huge = Column.Wrap(Huge);
        using var big = Column.Wrap(Big);
        using var mapped = Column.Wrap(Mapped);
        var table = DataTable.Create().Add("p", plain).Add("h", huge).Add("big", big).Add("m", mapped).Build();
        var (p, x) = (table.Col<double>("p"), Scale.Linear().WithDomain(0, 100));
        var spec = source switch
        {
            "column" => Plot.Create(table).Point(p, p).Point(p, table.Col<double>("h")).ScaleX(x).Build(),
            "baseline" => Plot.Create(table).Point(p, p).Area(p, table.Col<double>("big"), baseline: -1e308).ScaleX(x).Build(),
            _ => Plot.Create(table).Point(p, p).Point(p, table.Col<double>("m")).ScaleX(x).ScaleY(Scale.Transform(new Times())).Build(),
        };
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360);
        var failures = new List<WorkFailure>();
        engine.WorkFailed += (in WorkFailure failure) => failures.Add(failure);
        engine.SetPlot(spec);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        engine.RenderFrame();
        while (failures.Count == 0 || engine.IsProvisional)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "No failure came in 60 s.");
            engine.RenderFrame();
        }

        var failure = Assert.Single(failures);
        Assert.Equal(1, failure.Layer);
        _ = Assert.IsType<InvalidOperationException>(failure.Exception);
        var expected = source == "mapped" ? ScaleRange.FromDouble(10 * 1e300, 90 * 1e300) : ScaleRange.FromDouble(10, 90);
        Assert.Equal(expected, engine.Plan!.Guides.Y.Domain);
        Assert.Equal(5, backend.LastList!.Markers.Length);
    }

    /// <summary>
    /// A pan by more than the view, on a view a width near double.MaxValue wide, moves the view when the moved range is a
    /// double: the share of the width is taken so that its product does not overflow (design §4.8 "範囲の幅", §6.2).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The y view [−MaxValue, −0.6 · MaxValue] (width 0.4 · MaxValue); no zoom animation.
    ///
    /// Steps:
    /// - Pan y by 3 panel heights down, which moves the view up by 3 widths, 1.2 · MaxValue.
    ///
    /// Expected:
    /// - The y view is [0.2 · MaxValue, 0.6 · MaxValue] within 1e-12 of MaxValue; the old product 3 · width was ∞.
    /// </remarks>
    [Fact]
    public void Pan_PastTheViewNearMaxValue_MovesTheView()
    {
        using var t = new Table();
        using var engine = Drawn(NearMax(t));
        var g = engine.Plan!.Guides;
        Assert.Equal(double.PositiveInfinity, 3 * (0.4 * Max));

        engine.Views.Pan(Panel, new Vector2(0, 3f * g.Height), ViewAxes.Y);
        engine.RenderFrame();
        var y = View(engine).Y;
        Assert.Equal(0.2, y.LowValue / Max, 1e-12);
        Assert.Equal(0.6, y.HighValue / Max, 1e-12);
    }

    /// <summary>
    /// A pixel outside the panel, on a view a width near double.MaxValue wide, reads its value when that value is a double,
    /// and the hit test reads the cursor's value the same way (design §4.8 "範囲の幅").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The scene of <see cref="Pan_PastTheViewNearMaxValue_MovesTheView"/>.
    ///
    /// Steps:
    /// - Read the value under the pixel 2 panel heights above the panel's top: 3 heights up from the bottom.
    ///
    /// Expected:
    /// - Its y is 0.2 · MaxValue within 1e-12 of MaxValue.
    /// </remarks>
    [Fact]
    public void PixelToView_PastThePanelNearMaxValue_IsTheValue()
    {
        using var t = new Table();
        using var engine = Drawn(NearMax(t));
        var g = engine.Plan!.Guides;

        var (_, y) = engine.PixelToView(Panel, new Vector2(g.Left + (g.Width / 2f), g.Top - (2f * g.Height)));
        Assert.Equal(0.2, y.LowValue / Max, 1e-12);
    }

    /// <summary>
    /// A zoom animation between two ranges more than double.MaxValue apart, or with origins clamped to the two ends of long,
    /// shows finite ranges between them and ends on the destination (design §3.6, §4.8, §6.2).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine on a manual clock, the y view first [from, from + span]; the default 150 ms animation.
    ///
    /// Steps:
    /// - Set the view to [to, to + span] with animation; advance 75 ms and render; advance 100 ms and render.
    ///
    /// Expected:
    /// - Halfway, the y view's ends are from · (1 − e) + to · e, e = 1 − 0.5³ the cubic ease out, within 1e-9 of the larger
    ///   end; at the end, the view is the destination.
    /// </remarks>
    [Theory]
    [InlineData(-1.7e308, 1.6e308, 1e307)]
    [InlineData(-1e19, 9.3e18, 7e17)]
    public void Animation_BetweenRangesFarApart_StaysFinite(double from, double to, double span)
    {
        using var t = new Table();
        var clock = new ManualTime();
        using var engine = new PlotEngine(new NullBackend(), 640, 360, time: clock) { WaitsForIndexes = true };
        engine.SetPlot(Plot.Create(t.Data).Point(t.Plain, t.Plain).ScaleX(Scale.Linear().WithDomain(0, 100)).Build());
        engine.RenderFrame();
        var x = View(engine).X;
        engine.Views.SetView(Panel, new PanelView2D(x, ViewRange.FromValues(from, from + span)));
        engine.RenderFrame();
        var destination = ViewRange.FromValues(to, to + span);

        engine.Views.SetView(Panel, new PanelView2D(x, destination), animate: true);
        clock.Advance(TimeSpan.FromMilliseconds(75));
        engine.RenderFrame();
        var halfway = View(engine).Y;
        var eased = 1 - Math.Pow(0.5, 3);
        var tolerance = 1e-9 * Math.Max(Math.Abs(from), Math.Abs(to));
        Assert.Equal((from * (1 - eased)) + (to * eased), halfway.LowValue, tolerance);
        Assert.Equal(((from + span) * (1 - eased)) + ((to + span) * eased), halfway.HighValue, tolerance);

        clock.Advance(TimeSpan.FromMilliseconds(100));
        engine.RenderFrame();
        Assert.Equal(destination, View(engine).Y);
    }

    /// <summary>
    /// A measurement whose range, or whose two points' distance along an axis, is past double throws ArgumentException from
    /// Measure and Statistics; the measure tool keeps its measurement for a pointer whose value is past double (design §4.8
    /// "範囲の幅", §6.5).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The scene of <see cref="Pan_PastTheViewNearMaxValue_MovesTheView"/>; a points measure tool.
    ///
    /// Steps:
    /// - Measure the range [−MaxValue, MaxValue], and the points (50, −MaxValue) and (50, MaxValue); ask the statistics over
    ///   it. Measure with the tool from the middle to a pixel inside the panel, then to one 10 heights above it.
    ///
    /// Expected:
    /// - Each call throws ArgumentException. The tool takes the first measurement and keeps it for the second.
    /// </remarks>
    [Fact]
    public void Measure_WidthPastDouble_IsRefused()
    {
        using var t = new Table();
        using var engine = Drawn(NearMax(t));
        var (huge, fifty) = (ViewRange.FromValues(-Max, Max), ViewRange.FromValues(50.0, 50.0));
        var (low, high) = (ViewRange.FromValues(-Max, -Max), ViewRange.FromValues(Max, Max));

        _ = Assert.Throws<ArgumentException>(() => engine.Measure(Measurement2D.OfRange(Panel, huge)));
        _ = Assert.Throws<ArgumentException>(() => engine.Measure(Measurement2D.OfPoints(Panel, (fifty, low), (fifty, high))));
        _ = Assert.Throws<ArgumentException>(() => engine.Statistics(Panel, huge, new SeriesStatistics[4]));

        var g = engine.Plan!.Guides;
        var tool = new MeasureTool();
        var middle = new Vector2(g.Left + (g.Width / 2f), g.Top + (g.Height / 2f));
        engine.MeasureAt(tool, Panel, middle, middle + new Vector2(10, 10));
        var taken = engine.Measurement;
        Assert.NotNull(taken);
        engine.MeasureAt(tool, Panel, middle, new Vector2(middle.X, g.Top - (10f * g.Height)));
        Assert.Same(taken, engine.Measurement);
    }

    /// <summary>
    /// A drag of an annotation whose change of a value would be past double leaves the annotation where it is, as the zoom
    /// limits keep a view; a drag that fits moves it (design §4.8 "範囲の幅", §6.5).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The scene of <see cref="Pan_PastTheViewNearMaxValue_MovesTheView"/> with a draggable marker at (50, −0.9 · MaxValue).
    ///
    /// Steps:
    /// - Take the marker, drag it 3 panel heights up (a change of 1.2 · MaxValue), then 10 pixels up.
    ///
    /// Expected:
    /// - After the first drag, the marker is where it was; after the second, it is higher, and finite.
    /// </remarks>
    [Fact]
    public void AnnotationDrag_ChangePastDouble_IsRefused()
    {
        using var t = new Table();
        var at = new AnnotationPoint(AnnotationValue.Data(50), AnnotationValue.Data(-0.9 * Max));
        using var engine = Drawn(NearMax(t) with { Annotations = [Annotation.Marker(at) with { Draggable = true }] });
        var g = engine.Plan!.Guides;
        var pixel = engine.ViewToPixel(Panel, ViewRange.FromValues(50.0, 50.0), ViewRange.FromValues(-0.9 * Max, -0.9 * Max));
        Assert.True(engine.BeginAnnotationDrag(engine.HitArea(pixel), pixel));
        var before = ((MarkerAnnotationSpec)engine.Annotation(0, 0)).At;

        engine.DragAnnotation(pixel - new Vector2(0, 3f * g.Height));
        Assert.Equal(before, ((MarkerAnnotationSpec)engine.Annotation(0, 0)).At);

        engine.DragAnnotation(pixel - new Vector2(0, 10));
        var after = ((MarkerAnnotationSpec)engine.Annotation(0, 0)).At.Y;
        Assert.True(double.IsFinite(after.Offset) && after.Origin + after.Offset > before.Y.Origin + before.Y.Offset, $"{after}");
    }

    /// <summary>
    /// A share of a range is the plain (d − lower) / width, bit for bit, whenever d − lower does not overflow, in the range's
    /// share and in the cartesian map (design §4.8 "範囲の幅").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 100,000 random ranges and differences: lower differences and widths over 1e-300 to 1e300 and up to 1e307, the
    ///   differences inside, near, and far outside each range but never more than double.MaxValue from its lower end.
    ///
    /// Steps:
    /// - Take each share with ScaleRange.Share, and each pixel with the cartesian map of a 600-pixel axis: one value, a span,
    ///   and a span on an axis that clamps.
    ///
    /// Expected:
    /// - Each share has the bits of (d − lower) / width; each pixel has the bits of (d − lower) / width · 600, and with clamp
    ///   of (clamp(d) − lower) / width · 600.
    /// </remarks>
    [Fact]
    public void Share_WithoutOverflow_IsThePlainFormBitForBit()
    {
        var random = new Random(403);
        var pixel = new double[1];
        double Wide() => Math.Pow(10, (random.NextDouble() * 600) - 300) * (random.Next(2) == 0 ? 1 : -1);
        for (var i = 0; i < 100_000; i++)
        {
            var lower = i % 3 == 0 ? random.NextDouble() : Wide();
            var width = Math.Abs(i % 5 == 0 ? random.NextDouble() * 1e307 : Wide());
            var d = lower + (width * ((random.NextDouble() * 6) - 3)) + (i % 7 == 0 ? Wide() : 0);
            if (!double.IsFinite(d - lower) || !double.IsFinite(lower + width))
            {
                continue;
            }

            var range = new ScaleRange(0, lower, lower + width);
            var plain = (d - lower) / (range.Upper - range.Lower);
            Assert.Equal(BitConverter.DoubleToInt64Bits(plain), BitConverter.DoubleToInt64Bits(range.Share(d)));
            var axis = new GeomFrame.Axis(null, range, false, false, 0, 600);
            var map = CartesianTransform.Create(axis, axis);
            Assert.Equal(BitConverter.DoubleToInt64Bits(0 + (plain * 600)), BitConverter.DoubleToInt64Bits(map.MapX(d)));
            map.Map(axis, ofX: true, [d], pixel, 0);
            Assert.Equal(BitConverter.DoubleToInt64Bits(0 + (plain * 600)), BitConverter.DoubleToInt64Bits(pixel[0]));
            var clamped = axis with { Clamp = true };
            CartesianTransform.Create(clamped, clamped).Map(clamped, ofX: true, [d], pixel, 0);
            var inside = (Math.Clamp(d, range.Lower, range.Upper) - lower) / (range.Upper - range.Lower);
            Assert.Equal(BitConverter.DoubleToInt64Bits(0 + (inside * 600)), BitConverter.DoubleToInt64Bits(pixel[0]));
        }
    }

    /// <summary>
    /// A point outside the domain by more than double.MaxValue maps to a finite pixel outside the panel, so that a line to
    /// it is drawn and clipped by the panel as to any point outside the domain, and the hit test treats it as any point out of
    /// view: a point layer does not answer it in X, and a line answers the row nearest the cursor's x, at a finite distance
    /// (design §4.8 "範囲の幅", §6.3 "HitMode").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line and a point layer, each alone, of x 10 to 90 and y of [1.2e308, −MaxValue, 1.5e308, −MaxValue, 1.6e308]
    ///   over the y domain [1e308, 1.7e308] (its origin long.MaxValue, so that −MaxValue less the lower difference is −∞);
    ///   x over [0, 100]; 640 × 360 without guides.
    ///
    /// Steps:
    /// - Render; read the segments, the markers, the pixel of each row, and the hit test in X at the x of each row.
    ///
    /// Expected:
    /// - Each row's pixel is finite: the rows of −MaxValue at y = 360 − t · 360 with t = (−MaxValue / 2 − 1e308 / 2) /
    ///   7e307 · 2, about −4.0, within 1e-6 pixel. The line has 4 segments from row to row, clipped by the panel; the point
    ///   layer has 5 markers. In X, the point layer gives no hit of the rows of −MaxValue; the line gives each row at its x,
    ///   with a finite distance.
    /// </remarks>
    [Fact]
    public void PointPastTheDomainByMoreThanMaxValue_MapsToAFinitePixel()
    {
        double[] ys = [1.2e308, -Max, 1.5e308, -Max, 1.6e308];
        using var x = Column.Wrap(Plain);
        using var y = Column.Wrap(ys);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        var expected = 360 - (((-Max / 2) - (1e308 / 2)) / 7e307 * 2 * 360);
        Assert.InRange(expected, 360 + (3.99 * 360), 360 + (4.01 * 360));
        foreach (var line in new[] { true, false })
        {
            var builder = Plot.Create(table);
            builder = line
                ? builder.Line(table.Col<double>("x"), table.Col<double>("y"))
                : builder.Point(table.Col<double>("x"), table.Col<double>("y"));
            var spec = builder
                .ScaleX(Scale.Linear().WithDomain(0, 100))
                .ScaleY(Scale.Linear().WithDomain(1e308, 1.7e308))
                .Theme(TestPlans.Bare)
                .Build();
            using var engine = Drawn(spec);
            var list = engine.Plan!.List;
            Assert.Equal(new ScaleRange(long.MaxValue, 1e308 - (double)long.MaxValue, 1.7e308 - (double)long.MaxValue), engine.Plan.Guides.Y.Domain);
            var hits = new SeriesHit[4];
            for (var row = 0; row < ys.Length; row++)
            {
                var pixel = engine.ViewToPixel(Panel, ViewRange.FromValues(Plain[row], Plain[row]), ViewRange.FromValues(ys[row], ys[row]));
                Assert.True(float.IsFinite(pixel.Y), $"row {row}: {pixel}");
                if (ys[row] == -Max)
                {
                    Assert.Equal(expected, pixel.Y, 1e-6 * expected);
                }

                var n = engine.HitTest(new Vector2(pixel.X, 359), 8, HitMode.X, hits);
                if (line)
                {
                    var hit = Assert.Single(hits.AsSpan(0, n).ToArray());
                    Assert.True(hit.Row == row && float.IsFinite(hit.Distance), $"row {row}: {hit}");
                }
                else
                {
                    Assert.DoesNotContain(hits.AsSpan(0, n).ToArray(), h => ys[(int)h.Row] == -Max);
                }
            }

            if (line)
            {
                var polyline = Assert.Single(list.Polylines.ToArray());
                Assert.Equal((4, new ClipRect(0, 0, 640, 360)), (polyline.SegmentCount, polyline.Clip));
                Assert.All(list.Segments.ToArray(), s => Assert.True(float.IsFinite(s.Start.Y) && float.IsFinite(s.End.Y), $"{s}"));
            }
            else
            {
                Assert.Equal(5, list.Markers.Length);
            }
        }
    }

    /// <summary>
    /// A point layer on the index path draws the points of a view whose origin is long.MaxValue, from a snapshot whose origin
    /// is long.MinValue, at their pixels (design §3.6, §5.5.2 "セルの表"): the shift between the origins, 2^64 − 1, is taken
    /// exactly, not in a long it overflows.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The scene of <see cref="FarOrigins"/>: 400,000 points, half of x in [−1e19, −0.99e19] and half in
    ///   [9.32e18, 9.38e18], drawn as raw points at the view [9.3e18, 9.4e18] × [0, 100].
    ///
    /// Steps:
    /// - Compute the centers the resident runs draw from the pages sent, as the vertex shader does, and keep those whose x
    ///   lies across the panel.
    /// - Map the x of each point in the view through the engine, from the view's origin.
    ///
    /// Expected:
    /// - The snapshot's x origin is long.MinValue and the view's is long.MaxValue.
    /// - The kept centers are the 200,000 points in the view, and their x, sorted, are the engine's pixels, sorted, within a
    ///   hundredth of a pixel.
    /// </remarks>
    [Fact]
    public void IndexedPoints_SnapshotAndViewAtTheEndsOfLong_DrawAtThePixels()
    {
        using var scene = FarOrigins();
        var g = scene.Engine.Plan!.Guides;

        var drawn = scene.Gpu.Centers(scene.Engine.Plan!.List).Select(c => c.X).Where(x => x >= g.Left && x <= g.Left + g.Width).ToArray();

        Assert.Equal((long.MinValue, long.MaxValue), (scene.SnapshotOrigin, View(scene.Engine).X.Origin));
        var expected = scene.Xs.Where(x => x > 0).Select(x => Pixel(scene.Engine, x, 50).X).Order().ToArray();
        Assert.Equal(expected.Length, drawn.Length);
        Array.Sort(drawn);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.True(Math.Abs(drawn[i] - expected[i]) < 0.01, $"center {i} at {drawn[i]}, not {expected[i]}");
        }
    }

    /// <summary>
    /// A rectangle whose x origin is long.MaxValue selects, from a snapshot whose origin is long.MinValue, the rows a loop finds
    /// (design §6.4 "行の集合"): the shift between the origins, 2^64 − 1, is taken exactly, not in a long it overflows.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The scene of <see cref="FarOrigins"/>.
    ///
    /// Steps:
    /// - Select x in [9.33e18, 9.36e18] as differences from long.MaxValue, with y in [0, 100]; ask the layer's rows.
    /// - Find by a loop the rows whose x lies in [9.33e18, 9.36e18].
    ///
    /// Expected:
    /// - The rows are the loop's, more than none.
    /// </remarks>
    [Fact]
    public void SelectedRows_SelectionAndSnapshotAtTheEndsOfLong_MatchALoop()
    {
        using var scene = FarOrigins();
        var x = new ViewRange(long.MaxValue, 9.33e18 - TwoTo63, 9.36e18 - TwoTo63);
        scene.Engine.Select(Selection2D.Rectangle(Panel, x, ViewRange.FromValues(0.0, 100.0)));

        var rows = Rows(scene.Engine);

        Assert.Equal(long.MinValue, scene.SnapshotOrigin);
        var expected = Enumerable.Range(0, scene.Xs.Length).Where(i => scene.Xs[i] is >= 9.33e18 and <= 9.36e18).ToArray();
        Assert.NotEmpty(expected);
        Assert.Equal(expected.Length, rows.Count);
        Assert.All(expected, i => Assert.True(rows.Contains(i), $"row {i}"));
    }

    /// <summary>
    /// A rectangle whose x origin is long.MinValue is highlighted at its pixels in a view whose origin is long.MaxValue
    /// (design §6.4 "生の点の強調"): the shift between the origins, 2^64 − 1, is taken exactly, not in a long it overflows.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The scene of <see cref="FarOrigins"/>.
    ///
    /// Steps:
    /// - Select x in [9.33e18, 9.36e18] as differences from long.MinValue, with y in [20, 60]; draw and read the region.
    ///
    /// Expected:
    /// - One region, a box from the pixels of (9.33e18, 60) to (9.36e18, 20) within a thousandth of a pixel, as the engine maps
    ///   them from the view's origin.
    /// </remarks>
    [Fact]
    public void Highlight_SelectionAndViewAtTheEndsOfLong_IsAtItsPixels()
    {
        using var scene = FarOrigins();
        var x = new ViewRange(long.MinValue, 9.33e18 + TwoTo63, 9.36e18 + TwoTo63);
        scene.Engine.Select(Selection2D.Rectangle(Panel, x, ViewRange.FromValues(20.0, 60.0)));

        scene.Engine.RenderFrame();

        Assert.Equal(long.MaxValue, View(scene.Engine).X.Origin);
        var region = Assert.Single(scene.Engine.Plan!.List.Highlights.ToArray());
        var (low, high) = (Pixel(scene.Engine, 9.33e18, 60), Pixel(scene.Engine, 9.36e18, 20));
        var expected = new Vector4(low.X, low.Y, high.X, high.Y);
        Assert.True(Vector4.Distance(expected, region.Box) < 1e-3, $"The box {region.Box}, not {expected}.");
    }

    /// <summary>
    /// The scene of the origins at the two ends of long: 400,000 seeded points, half of x in [−1e19, −0.99e19], whose snapshot's
    /// origin is clamped to long.MinValue, and half in [9.32e18, 9.38e18]; y in [0, 100]. They are drawn as raw points, on the
    /// index path, at the view [9.3e18, 9.4e18] × [0, 100], whose x origin is clamped to long.MaxValue, until no frame is
    /// provisional.
    /// </summary>
    private static FarScene FarOrigins()
    {
        const int Count = 400_000;
        var random = new Random(819);
        var xs = Enumerable
            .Range(0, Count)
            .Select(i => i % 2 == 0 ? -1e19 + (random.NextDouble() * 1e17) : 9.32e18 + (random.NextDouble() * 6e16))
            .ToArray();
        var ys = Enumerable.Range(0, Count).Select(_ => random.NextDouble() * 100).ToArray();
        var table = DataTable.Create().Add("x", Column.Wrap(xs)).Add("y", Column.Wrap(ys)).Build();
        var gpu = new GpuPages();
        var backend = new NullBackend { Sending = gpu.Send };
        var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.Options.ZoomAnimation = TimeSpan.Zero;
        engine.SetPlot(
            Plot.Create(table)
                .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Draw(PointDraw.Points))
                .ScaleY(Scale.Linear().WithDomain(0, 100))
                .Theme(TestPlans.Bare)
                .Build()
        );
        engine.RenderFrame();
        engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(9.3e18, 9.4e18), ViewRange.FromValues(0.0, 100.0)));

        // The workers read the pages, so a count of frames is not a time: draw until no frame is provisional, bounded in time.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var provisional = true;
        while (provisional)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "The frames stayed provisional for 60 s.");
            backend.Images.Sent();
            engine.RenderFrame();
            Thread.Sleep(1);
            provisional = engine.IsProvisional;
        }

        var snapshot = ((IndexedPointPlan)engine.Plan!.Layers[0]).SpatialIndex!.Acquire();
        var origin = snapshot.XRange.Origin;
        snapshot.Release();
        return new FarScene(engine, gpu, xs, origin);
    }

    // The layer's rows once their task ends, waited for with a watchdog.
    private static RowSelection Rows(PlotEngine engine)
    {
        var task = engine.SelectedRowsAsync(0, 0).AsTask();
        Eventually.Completes(task);
        return task.Result;
    }

    private static Vector2 Pixel(PlotEngine engine, double x, double y) =>
        engine.ViewToPixel(Panel, ViewRange.FromValues(x, x), ViewRange.FromValues(y, y));

    /// <summary>The scene of points over a y domain [−MaxValue, −0.6 · MaxValue], 0.4 · MaxValue wide, and x of [0, 100].</summary>
    private static PlotSpec NearMax(Table t) =>
        Plot.Create(t.Data)
            .Point(t.Plain, t.Plain)
            .ScaleX(Scale.Linear().WithDomain(0, 100))
            .ScaleY(Scale.Linear().WithDomain(-Max, -0.6 * Max))
            .Build();

    private static void AssertBoundaries(in ScaleRange domain, ReadOnlySpan<double> boundaries, int pixels)
    {
        Assert.Equal(pixels + 1, boundaries.Length);
        var (lower, upper) = (domain.Lower, domain.Upper);
        var half = (upper / 2) - (lower / 2);
        for (var k = 0; k <= pixels; k++)
        {
            var reference = lower + (((upper / pixels) - (lower / pixels)) * k);
            Assert.True(Math.Abs(boundaries[k] - reference) <= 1e-12 * half, $"boundary {k} is {boundaries[k]}, not {reference}");
            Assert.True(k == 0 || boundaries[k - 1] < boundaries[k], $"boundary {k} does not increase");
        }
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

    /// <summary>A transform that maps v to v · 1e300.</summary>
    private sealed class Times : IScale
    {
        public void Forward(ReadOnlySpan<double> values, Span<double> destination)
        {
            for (var i = 0; i < values.Length; i++)
            {
                destination[i] = values[i] * 1e300;
            }
        }

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination)
        {
            for (var i = 0; i < values.Length; i++)
            {
                destination[i] = values[i] / 1e300;
            }
        }
    }

    /// <summary>A transform that maps each value to itself.</summary>
    private sealed class Identity : IScale
    {
        public void Forward(ReadOnlySpan<double> values, Span<double> destination) => values.CopyTo(destination);

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination) => values.CopyTo(destination);
    }

    /// <summary>A constraint that sets y to a range past double wide, and keeps what that throws.</summary>
    private sealed class SetHugeY : IViewConstraint
    {
        public Exception? Thrown { get; private set; }

        public bool Constrain(ViewProposal proposal)
        {
            if (proposal.TryGet2D(out var x, out _))
            {
                Thrown = Record.Exception(() => proposal.Set2D(x, ViewRange.FromValues(-Max, Max)));
            }

            return true;
        }
    }

    /// <summary>The engine of <see cref="FarOrigins"/>, the pages its draws sent, its x values, and its snapshot's x origin.</summary>
    private sealed record FarScene(PlotEngine Engine, GpuPages Gpu, double[] Xs, long SnapshotOrigin) : IDisposable
    {
        public void Dispose() => Engine.Dispose();
    }

    /// <summary>The columns of the scenes: <see cref="Huge"/>, <see cref="Wide"/>, and <see cref="Plain"/>.</summary>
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
