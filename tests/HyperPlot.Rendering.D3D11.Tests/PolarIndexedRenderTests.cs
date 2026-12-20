using HyperPlot.Interaction;
using HyperPlot.Testing;
using HyperPlot.Tests;
using TerraFX.Interop.DirectX;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>
/// Polar point layers on the index path, on WARP (design §5.5.2 "索引の道の polar（行 R3e2）", §10 R3e2 row): the pictures,
/// the vertex shader's centers against the double map, the edges of the ring, the angle table's owner, and the clamped
/// angle axis. Windows only.
/// </summary>
[Collection("Large data")]
public sealed class PolarIndexedRenderTests
{
    private const int Rows = 131_073;
    private const int Width = 640;
    private const int Height = 360;
    private static readonly Theme Bare = Theme.Light with { ShowAxes = false, ShowGrid = false, Padding = 0 };

    /// <summary>
    /// The pictures of polar layers on the index path match WARP's baselines, byte for byte (design §5.5.2 "画像"): theta =
    /// x and theta = y, an inner radius of 0 and 0.3, clockwise and not.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points: x uniform over [0, 100], y on a band 50 + 30 sin(6πx / 100) wide ±10; both domains [0, 100].
    /// - Circles of 2 DIPs at opacity 0.6, the light theme with a title, 640 × 360, on WARP.
    ///
    /// Steps:
    /// - Render the layer with the polar system given, in a new backend twice; read both pictures.
    ///
    /// Expected:
    /// - No marker is recorded and the runs' points add up to 131,073: the layer is on the index path.
    /// - The first picture matches the baseline exactly. The baseline was written by another process, so the two processes
    ///   drew the same bytes; the second picture equals the first byte for byte.
    /// </remarks>
    [Theory]
    [InlineData(PolarTheta.X, 0.0, true)]
    [InlineData(PolarTheta.X, 0.0, false)]
    [InlineData(PolarTheta.X, 0.3, true)]
    [InlineData(PolarTheta.X, 0.3, false)]
    [InlineData(PolarTheta.Y, 0.0, true)]
    [InlineData(PolarTheta.Y, 0.0, false)]
    [InlineData(PolarTheta.Y, 0.3, true)]
    [InlineData(PolarTheta.Y, 0.3, false)]
    public void Pictures_MatchTheWarpBaselines(PolarTheta theta, double inner, bool clockwise)
    {
        var random = new Random(23);
        var xs = Enumerable.Range(0, Rows).Select(_ => random.NextDouble() * 100).ToArray();
        var ys = xs.Select(v => 50 + (30 * Math.Sin(6 * Math.PI * v / 100)) + ((random.NextDouble() * 20) - 10)).ToArray();
        using var pool = new PlotWorkerPool(2);
        using var x = Column.Wrap(xs);
        using var y = Column.Wrap(ys);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        var spec = Plot.Create(table)
            .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Size(2).Opacity(0.6))
            .ScaleX(Scale.Linear().WithDomain(0, 100))
            .ScaleY(Scale.Linear().WithDomain(0, 100))
            .Coord(Coord.Polar(theta, clockwise: clockwise, innerRadius: inner))
            .Title("Points, polar, indexed")
            .Build();
        var name = $"points-polar-indexed-{(theta == PolarTheta.X ? "x" : "y")}-inner{inner * 10:0}-{(clockwise ? "cw" : "ccw")}.png";

        byte[]? first = null;
        for (var round = 0; round < 2; round++)
        {
            using var backend = Backend();
            using var renderer = new HeadlessRenderer(backend, Width, Height, pool);
            renderer.Render(spec);
            var list = renderer.Plan!.List;
            Assert.Equal((0, Rows), (list.Markers.Length, Count(list)));
            var pixels = new byte[Width * Height * 4];
            renderer.ReadPixels(pixels);
            if (first is null)
            {
                GoldenImage.AssertMatches(renderer, GoldenImageTests.Baseline(name), GoldenImageTests.Tolerance, GoldenImageTests.Output);
                first = pixels;
            }
            else
            {
                Assert.Equal(first, pixels);
            }
        }
    }

    /// <summary>
    /// The vertex shader's centers lie within the spike's Rotate on WARP of the double map (design §5.5.2 "ずれ", §10 R3e2
    /// row): 3.0e-4 pixels at R = 540 and 2.3e-3 pixels at R = 4,000, for the spike's four circles.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points uniform over the domains [0, 100]²; the bare theme, so that the circle fills the target: 1,920
    ///   × 1,080 for R = 540 and 8,000 × 8,000 for R = 4,000.
    /// - The circles: R = 540 clockwise; R = 540 with an inner radius of 0.3, a start of 0.3, counterclockwise; the same two
    ///   at R = 4,000, the second with theta = y.
    ///
    /// Steps:
    /// - Render on WARP; read the centers of every run's points through a stream output.
    /// - Match each center to the nearest of the points mapped in double: a = value ÷ 100 × L, c = value ÷ 100 × (R − r0),
    ///   θ = σ (Start + 2πa ÷ L), r = r0 + c, (cx + r sin θ, cy − r cos θ).
    ///
    /// Expected:
    /// - R is as given; every point is drawn, and no center is NaN.
    /// - The largest distance is at most the bound.
    /// </remarks>
    [Theory]
    [InlineData(540, 0.0, 0.0, true, PolarTheta.X, 3.0e-4)]
    [InlineData(540, 0.3, 0.3, false, PolarTheta.X, 3.0e-4)]
    [InlineData(4000, 0.0, 0.0, true, PolarTheta.X, 2.3e-3)]
    [InlineData(4000, 0.3, 0.3, false, PolarTheta.Y, 2.3e-3)]
    public void Centers_InTheDomain_LieWithinTheSpikesBound(int radius, double inner, double start, bool clockwise, PolarTheta theta, double bound)
    {
        var random = new Random(1);
        var (angles, radii) = (new double[Rows], new double[Rows]);
        for (var i = 0; i < Rows; i++)
        {
            (angles[i], radii[i]) = (random.NextDouble() * 100, random.NextDouble() * 100);
        }

        var result = Centers(new Circle(radius, inner, start, clockwise, theta), angles, radii);
        Assert.Equal((Rows, 0, 0), (result.Drawn, result.Undrawn, result.Mismatched));
        Assert.True(result.Worst <= bound, $"The largest distance is {result.Worst:E3} px.");
    }

    /// <summary>
    /// Angles past a turn are wrapped and drawn on the circle, as close to the double map as angles inside the domain, also
    /// in cells that span many turns (design §5.5.2 "基準の画素", Issue #806 Decision 9, §10 R3e2 row): the base pixel is
    /// wrapped on the CPU, and the whole turns between a point and its cell's base are taken out before the float.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points with the radius uniform over [0, 100] and the angle over [−200, 300] (−2 to 3 turns of the
    ///   domain [0, 100]), over [0, 100,000] (1,000 turns), or over [0, 10,000,000] (1e5 turns): the cells of the last two
    ///   span many turns each.
    /// - The four circles of the test above.
    ///
    /// Steps:
    /// - Render on WARP; read the centers and match them as above, the double map taking the angle as it is.
    ///
    /// Expected:
    /// - Every point is drawn, and the largest distance is at most the bound: 1.6e-7 × L pixels, 5.4e-4 at R = 540 and 4.0e-3
    ///   at R = 4,000, whatever the turns a cell spans: a point's step from its cell's base, its turns taken out, spans up to a
    ///   turn, so the float of the step and of the scale each round it by up to 2^-24 × L (the spike's 2.3e-3 at R = 4,000
    ///   was of cells a small part of a turn each).
    /// </remarks>
    [Theory]
    [InlineData(540, 0.0, 0.0, true, PolarTheta.X, 5.4e-4)]
    [InlineData(540, 0.3, 0.3, false, PolarTheta.X, 5.4e-4)]
    [InlineData(4000, 0.0, 0.0, true, PolarTheta.X, 4.0e-3)]
    [InlineData(4000, 0.3, 0.3, false, PolarTheta.Y, 4.0e-3)]
    public void Centers_PastATurn_AreWrappedOntoTheCircle(int radius, double inner, double start, bool clockwise, PolarTheta theta, double bound)
    {
        var circle = new Circle(radius, inner, start, clockwise, theta);
        foreach (var (low, width) in new[] { (-200.0, 500.0), (0.0, 100_000.0), (0.0, 10_000_000.0) })
        {
            var random = new Random(1);
            var (angles, radii) = (new double[Rows], new double[Rows]);
            for (var i = 0; i < Rows; i++)
            {
                (angles[i], radii[i]) = (low + (random.NextDouble() * width), random.NextDouble() * 100);
            }

            var result = Centers(circle, angles, radii);
            Assert.Equal((Rows, 0, 0), (result.Drawn, result.Undrawn, result.Mismatched));
            Assert.True(result.Worst <= bound, $"Angles over {width} from {low}: the largest distance is {result.Worst:E3} px.");
        }
    }

    /// <summary>
    /// The ring's edges (design §5.5.2 "写し方", "範囲の端"): a point inside the inner edge or where the radius would be
    /// negative is not drawn, the inner edge c = 0 is drawn as the CPU path draws it, and past the outer cut R − r0 + 0.25
    /// a point outside the float's rounding of c is not drawn.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 64 angles over the domain at each of the radius pixels c = 0, −0.01, −5, (R − r0) ÷ 2, R − r0 + 0.25 − 0.01, and
    ///   R − r0 + 0.25 + 0.01; 131,073 rows, the rest NaN, so that the layer takes the index path.
    /// - The four circles of the tests above.
    ///
    /// Steps:
    /// - Render on WARP; read the centers; match the ones that are not NaN to the double map.
    ///
    /// Expected:
    /// - 192 centers are NaN, those of c = −0.01, −5, and past the cut; the 192 others, those of c = 0, the middle, and
    ///   under the cut, each match a point the double map draws, within 2.3e-3 pixels. A point of c = 0 is read back as its
    ///   cell holds it, up to a unit of the cell under 0 (2^-32 of its extent), and is drawn: the match takes c ≥ −0.001.
    /// </remarks>
    [Theory]
    [InlineData(540, 0.0, 0.0, true, PolarTheta.X)]
    [InlineData(540, 0.3, 0.3, false, PolarTheta.X)]
    [InlineData(4000, 0.0, 0.0, true, PolarTheta.X)]
    [InlineData(4000, 0.3, 0.3, false, PolarTheta.Y)]
    public void Edges_DrawWhatTheCpuPathDraws(int radius, double inner, double start, bool clockwise, PolarTheta theta)
    {
        const int Angles = 64;
        var circle = new Circle(radius, inner, start, clockwise, theta);
        var span = circle.Radius - circle.Inner;
        double[] pixels = [0, -0.01, -5, span / 2.0, span + PolarTransform.OuterTolerance - 0.01, span + PolarTransform.OuterTolerance + 0.01];
        var (angles, radii) = (Enumerable.Repeat(double.NaN, Rows).ToArray(), Enumerable.Repeat(double.NaN, Rows).ToArray());
        for (var p = 0; p < pixels.Length; p++)
        {
            for (var k = 0; k < Angles; k++)
            {
                var i = (p * Angles) + k;
                (angles[i], radii[i]) = ((k + 0.5) * 100 / Angles, pixels[p] * 100 / span);
            }
        }

        var result = Centers(circle, angles, radii);
        Assert.Equal((3 * Angles, 3 * Angles, 0), (result.Drawn, result.Undrawn, result.Mismatched));
        Assert.True(result.Worst <= 2.3e-3, $"The largest distance is {result.Worst:E3} px.");
    }

    /// <summary>
    /// The angle tables' owner is the backend's resident-point pipeline, one table per (L, Start, σ) (design §5.5.2 "持ち主",
    /// "使い回し"): two panels of one circle use one table, and two panels of different radii two.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points over [0, 100]² in two categories that take turns row by row; a facet wrap of the category.
    /// - A fixed facet with the bare theme; then free x scales with the light theme, the second category's x scaled by 1e6
    ///   so that its angle labels are wider and its circle smaller.
    ///
    /// Steps:
    /// - Render each on a new WARP backend; read the runs' circles and the pipeline's tables.
    ///
    /// Expected:
    /// - Fixed: one circle among the runs by the key of a table, (L, Start, σ); one table, made once.
    /// - Free: two circles of different L among the runs, two tables, made twice.
    /// </remarks>
    [Fact]
    public void Tables_OnePerCircle()
    {
        var random = new Random(37);
        var ys = Enumerable.Range(0, Rows).Select(_ => random.NextDouble() * 100).ToArray();
        var xs = Enumerable.Range(0, Rows).Select(_ => random.NextDouble() * 100).ToArray();
        var wide = xs.Select((v, i) => i % 2 == 0 ? v : v * 1e6).ToArray();
        using var pool = new PlotWorkerPool(2);
        using var x = Column.Wrap(xs);
        using var xWide = Column.Wrap(wide);
        using var y = Column.Wrap(ys);
        var category = Column.Categorical(Enumerable.Range(0, Rows).Select(i => (string?)(i % 2 == 0 ? "a" : "b")).ToArray());
        var table = DataTable.Create().Add("x", x).Add("wide", xWide).Add("y", y).Add("c", category).Build();

        var fixedSpec = Plot.Create(table)
            .Point(table.Col<double>("x"), table.Col<double>("y"))
            .ScaleY(Scale.Linear().WithDomain(0, 100))
            .Coord(Coord.Polar())
            .Build() with
        {
            Theme = Bare,
            Facet = Facet.Wrap(table.Cat("c")),
        };
        var (circles, tables, made) = Owned(fixedSpec);
        Assert.Equal((1, 1, 1), (circles.Length, tables, made));

        var freeSpec = Plot.Create(table)
            .Point(table.Col<double>("wide"), table.Col<double>("y"))
            .ScaleY(Scale.Linear().WithDomain(0, 100))
            .Coord(Coord.Polar())
            .Build() with
        {
            Facet = Facet.Wrap(table.Cat("c"), scales: FacetScales.FreeX),
        };
        (circles, tables, made) = Owned(freeSpec);
        Assert.Equal(2, circles.Select(c => c.Length).Distinct().Count());
        Assert.Equal((2, 2), (tables, made));

        // The circles by the key of a table, (L, Start, σ): the centers of two panels and where their cells' turns begin differ.
        ((int Length, double Start, bool Clockwise)[] Circles, int Tables, int Made) Owned(PlotSpec spec)
        {
            using var backend = Backend();
            using var renderer = new HeadlessRenderer(backend, Width, Height, pool);
            renderer.Render(spec);
            var runs = renderer.Plan!.List.ResidentRuns.ToArray();
            Assert.Equal(Rows, runs.Sum(r => r.Count));
            var circles = runs.Select(r => (r.Polar.Length, r.Polar.Start, r.Polar.Clockwise)).Distinct().ToArray();
            return (circles, backend.ResidentMarkers.PolarTables, backend.ResidentMarkers.PolarTablesMade);
        }
    }

    /// <summary>
    /// A new circle remakes a table the frame does not use instead of growing the list, and a frame that draws the same view
    /// makes no table and allocates nothing (design §5.5.2 "使い回し", "作るとき", invariant 3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points over [0, 100]² as a polar Points layer on an engine, 640 × 360, on WARP; its index built and
    ///   its pages read.
    ///
    /// Steps:
    /// - Draw the plot; draw it again with a start of 0.5; draw that frame again and count its allocations after a
    ///   collection.
    ///
    /// Expected:
    /// - The first frame makes one table. The start's frame has a circle of another Start, and still one table, made twice.
    /// - The frame drawn again makes no table and allocates 0 B.
    /// </remarks>
    [Fact]
    public void Tables_ReusedAndNotRemadeForTheSameView()
    {
        var random = new Random(41);
        using var pool = new PlotWorkerPool(2);
        using var x = Column.Wrap(Enumerable.Range(0, Rows).Select(_ => random.NextDouble() * 100).ToArray());
        using var y = Column.Wrap(Enumerable.Range(0, Rows).Select(_ => random.NextDouble() * 100).ToArray());
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        PlotSpec Spec(double start) =>
            Plot.Create(table)
                .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Draw(PointDraw.Points))
                .ScaleX(Scale.Linear().WithDomain(0, 100))
                .ScaleY(Scale.Linear().WithDomain(0, 100))
                .Coord(Coord.Polar(start: start))
                .Build() with
            {
                Theme = Bare,
            };

        using var backend = Backend();
        using var engine = new PlotEngine(backend, Width, Height, 1, pool);
        engine.SetPlot(Spec(0));
        engine.RenderFrame();
        var plan = (IndexedPointPlan)engine.Plan!.Layers[0];
        Eventually.Completes(plan.SpatialIndex!.WhenComplete());
        Drawn(engine, backend);
        Assert.Equal((1, 1), (backend.ResidentMarkers.PolarTables, backend.ResidentMarkers.PolarTablesMade));

        engine.SetPlot(Spec(0.5));
        Drawn(engine, backend);
        Assert.Equal(0.5, engine.Plan!.List.ResidentRuns[0].Polar.Start);
        Assert.Equal((1, 2), (backend.ResidentMarkers.PolarTables, backend.ResidentMarkers.PolarTablesMade));

        // An allocation that follows a collection is counted in every run (.cursor/rules/bench.mdc).
        GC.Collect();
        var before = GC.GetAllocatedBytesForCurrentThread();
        engine.RenderFrame();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.False(engine.IsProvisional, "The counted frame is provisional: it did not draw the final data.");
        Assert.Equal((1, 2, 0L), (backend.ResidentMarkers.PolarTables, backend.ResidentMarkers.PolarTablesMade, bytes));
    }

    /// <summary>
    /// After a device loss the pipeline forgets its tables, and the next frame makes the table again and draws the same
    /// picture (design §5.5.2 "使い回し", §5.2).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The points of the test above as a polar Points layer, the bare theme, 640 × 360, on WARP, drawn once: one table.
    ///
    /// Steps:
    /// - Lose the device through Map; render again and read the picture.
    ///
    /// Expected:
    /// - The loss throws GpuDeviceLostException and leaves no table; the next frame makes one table, the second one made,
    ///   and draws the same pixels.
    /// </remarks>
    [Fact]
    public void DeviceLost_RemakesTheTable()
    {
        var random = new Random(41);
        using var pool = new PlotWorkerPool(2);
        using var x = Column.Wrap(Enumerable.Range(0, Rows).Select(_ => random.NextDouble() * 100).ToArray());
        using var y = Column.Wrap(Enumerable.Range(0, Rows).Select(_ => random.NextDouble() * 100).ToArray());
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        var spec = Plot.Create(table)
            .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Size(3).Draw(PointDraw.Points))
            .ScaleX(Scale.Linear().WithDomain(0, 100))
            .ScaleY(Scale.Linear().WithDomain(0, 100))
            .Coord(Coord.Polar())
            .Build() with
        {
            Theme = Bare,
        };
        using var backend = Backend();
        using var renderer = new HeadlessRenderer(backend, Width, Height, pool);
        renderer.Render(spec);
        var first = new byte[Width * Height * 4];
        renderer.ReadPixels(first);
        Assert.Equal((1, 1), (backend.ResidentMarkers.PolarTables, backend.ResidentMarkers.PolarTablesMade));

        backend.CheckResult = (call, result) => call == "Map" ? DXGI.DXGI_ERROR_DEVICE_REMOVED : result;
        _ = Assert.Throws<GpuDeviceLostException>(() => renderer.ReadPixels(new byte[Width * Height * 4]));
        backend.CheckResult = null;
        Assert.Equal(0, backend.ResidentMarkers.PolarTables);

        renderer.Render(spec);
        var second = new byte[Width * Height * 4];
        renderer.ReadPixels(second);
        Assert.Equal((1, 2), (backend.ResidentMarkers.PolarTables, backend.ResidentMarkers.PolarTablesMade));
        Assert.Equal(first, second);
    }

    /// <summary>
    /// On an angle axis that clamps, the base pixels are not wrapped, and the points outside the domain, past a turn too,
    /// are drawn at the domain's end angles, where the CPU path draws them (design §5.5.2 "値を定義域に留める角度の軸").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 2,000 seeded points with x over [−150, 250] (past both ends of the domain, and past a turn) and y over [0, 100];
    ///   the same points again in columns of 150,000 rows whose other rows are NaN, so that the layer takes the index path.
    /// - The x domain [0, 100] clamps; the y domain is [0, 100]; opaque squares of 5 DIPs in one color, the bare theme.
    ///
    /// Steps:
    /// - Render the 2,000-row layer (the CPU path) and the 150,000-row layer (the index path) as polar layers, 320 × 240;
    ///   read both.
    ///
    /// Expected:
    /// - The index path draws something, and no channel of any pixel differs by more than 140 between the two.
    /// </remarks>
    [Fact]
    public void ClampedAngle_MatchesTheCpuPath()
    {
        const int Many = 150_000;
        const int Few = 2_000;
        var random = new Random(19);
        var (xs, ys) = (new double[Few], new double[Few]);
        var (wideX, wideY) = (Enumerable.Repeat(double.NaN, Many).ToArray(), Enumerable.Repeat(double.NaN, Many).ToArray());
        for (var i = 0; i < Few; i++)
        {
            (xs[i], ys[i]) = (-150 + (random.NextDouble() * 400), random.NextDouble() * 100);
            (wideX[i * 70], wideY[i * 70]) = (xs[i], ys[i]);
        }

        using var pool = new PlotWorkerPool(2);
        using var fewX = Column.Wrap(xs);
        using var fewY = Column.Wrap(ys);
        using var manyX = Column.Wrap(wideX);
        using var manyY = Column.Wrap(wideY);
        var cpu = Render(DataTable.Create().Add("x", fewX).Add("y", fewY).Build(), indexed: false);
        var indexed = Render(DataTable.Create().Add("x", manyX).Add("y", manyY).Build(), indexed: true);

        Assert.Contains(indexed.Chunk(4), p => p[0] != p[1]);
        var worst = 0;
        for (var i = 0; i < cpu.Length; i++)
        {
            worst = Math.Max(worst, Math.Abs(cpu[i] - indexed[i]));
        }

        Assert.True(worst <= 140, $"A channel differs by {worst}.");

        byte[] Render(DataTable table, bool indexed)
        {
            var spec = Plot.Create(table)
                .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Shape(MarkerShape.Square).Size(5).Color(new Color(200, 30, 30, 255)))
                .ScaleX(Scale.Linear().WithDomain(0, 100) with { Clamp = true })
                .ScaleY(Scale.Linear().WithDomain(0, 100))
                .Coord(Coord.Polar())
                .Build() with
            {
                Theme = Bare,
            };
            using var backend = Backend();
            using var renderer = new HeadlessRenderer(backend, 320, 240, pool);
            renderer.Render(spec);
            Assert.Equal(indexed ? Few : 0, Count(renderer.Plan!.List));
            var pixels = new byte[320 * 240 * 4];
            renderer.ReadPixels(pixels);
            return pixels;
        }
    }

    private static D3D11Backend Backend() => D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));

    private static int Count(RenderList list) => list.ResidentRuns.ToArray().Sum(r => r.Count);

    /// <summary>
    /// Renders points of an angle and a radius, in the domains' units, on the circle given; returns the centers drawn, the
    /// centers not drawn, those of the two drawn where the double map does not draw or not drawn where it does, and the
    /// largest distance of a center drawn from the double map of its point.
    /// </summary>
    /// <remarks>
    /// Each center is matched to its own point: the run's points are read from its page with the centers, and each point's
    /// values are its cell's corner plus its units of 2^-32 of the cell's extent, the values the snapshot holds.
    /// </remarks>
    private static (int Drawn, int Undrawn, int Mismatched, double Worst) Centers(Circle circle, double[] angles, double[] radii)
    {
        var thetaIsX = circle.Theta == PolarTheta.X;
        using var pool = new PlotWorkerPool(2);
        using var x = Column.Wrap(thetaIsX ? angles : radii);
        using var y = Column.Wrap(thetaIsX ? radii : angles);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        var spec = Plot.Create(table)
            .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Draw(PointDraw.Points))
            .ScaleX(Scale.Linear().WithDomain(0, 100))
            .ScaleY(Scale.Linear().WithDomain(0, 100))
            .Coord(Coord.Polar(circle.Theta, circle.Start, circle.Clockwise, circle.InnerRadius))
            .Build() with
        {
            Theme = Bare,
        };
        var side = circle.Radius == 540 ? (Width: 1920, Height: 1080) : (Width: 8000, Height: 8000);
        using var backend = Backend();
        using var renderer = new HeadlessRenderer(backend, side.Width, side.Height, pool);
        renderer.Render(spec);
        var polar = renderer.Plan!.Guides.PanelAt(0).Polar!.Value;
        Assert.Equal((circle.Radius, circle.Inner), (polar.Radius, polar.Inner));

        var (length, span) = (polar.Circumference, polar.Radius - polar.Inner);
        var target = (D3D11RenderTarget)renderer.Target;
        var part = (IndexedPointPlan)renderer.Plan.Panels[0].Layers[0];
        var snapshot = part.SpatialIndex!.Acquire();
        var (drawn, undrawn, mismatched, worst) = (0, 0, 0, 0.0);
        try
        {
            var cells = snapshot.ResidentCells;
            var (originX, originY) = ((double)snapshot.XRange.Origin, (double)snapshot.YRange.Origin);
            foreach (var run in renderer.Plan.List.ResidentRuns.ToArray())
            {
                Assert.True(run.Slot >= 0, "A run has no page on the GPU.");
                var (centers, points) = backend.ResidentMarkers.Capture(target, run);
                for (var i = 0; i < centers.Length; i++)
                {
                    var cell = cells[(int)points[i].Cell];
                    var valueX = originX + cell.CornerX + (points[i].X / SpatialSnapshot.CellUnits * cell.ExtentX);
                    var valueY = originY + cell.CornerY + (points[i].Y / SpatialSnapshot.CellUnits * cell.ExtentY);
                    var (angle, radius) = thetaIsX ? (valueX, valueY) : (valueY, valueX);
                    var c = radius / 100 * span;

                    // A point at the inner edge decodes up to a unit of its cell under it, which the shader draws.
                    var draws = c >= -1e-3 && c <= span + PolarTransform.OuterTolerance;
                    if (float.IsNaN(centers[i].X))
                    {
                        undrawn++;
                        mismatched += draws ? 1 : 0;
                        continue;
                    }

                    drawn++;
                    if (!draws)
                    {
                        mismatched++;
                        continue;
                    }

                    // θ = σ (Start + 2πa ÷ L), r = r0 + c, (cx + r sin θ, cy − r cos θ) in double (design §4.4 row G11).
                    var a = angle / 100 * length;
                    var theta = (polar.Clockwise ? 1 : -1) * (polar.Start + (a * 2 * Math.PI / length));
                    var r = polar.Inner + c;
                    var (dx, dy) = (centers[i].X - (polar.CenterX + (r * Math.Sin(theta))), centers[i].Y - (polar.CenterY - (r * Math.Cos(theta))));
                    worst = Math.Max(worst, Math.Sqrt((dx * dx) + (dy * dy)));
                }
            }
        }
        finally
        {
            snapshot.Release();
        }

        return (drawn, undrawn, mismatched, worst);
    }

    /// <summary>A circle of the spike's: its radius in physical pixels, the inner radius as a share, and its system.</summary>
    private readonly record struct Circle(int Radius, double InnerRadius, double Start, bool Clockwise, PolarTheta Theta)
    {
        /// <summary>Gets the inner radius r0 in physical pixels, as the guides round it.</summary>
        public int Inner => (int)Math.Round(InnerRadius * Radius);
    }

    // Drawn renders frames until the engine is not provisional, reading the pages it asked for.
    private static void Drawn(PlotEngine engine, D3D11Backend backend)
    {
        engine.RenderFrame();
        for (var i = 0; engine.IsProvisional && i < 100; i++)
        {
            _ = backend.Images.Points.AwaitReads();
            engine.RenderFrame();
        }

        Assert.False(engine.IsProvisional, "The engine stays provisional.");
    }
}
