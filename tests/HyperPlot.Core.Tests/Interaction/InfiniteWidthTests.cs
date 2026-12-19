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
    private static readonly PanelId Panel = new(0, 0);
    private static readonly double[] Huge = [-Max, -1e308, 0, 1e308, Max];
    private static readonly double[] Wide = [-8e307, -4e307, 0, 4e307, 8e307];
    private static readonly double[] Plain = [10, 30, 50, 70, 90];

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
        );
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
        );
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
