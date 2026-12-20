using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using static HyperPlot.Tests.GeomTesting;

namespace HyperPlot.Tests;

/// <summary>
/// The point layer of a polar panel on the index path (design §5.5.2 "索引の道の polar", §10 R3e2 row, Issue #806): its
/// limit, its drawing, its cells' records, its role in the budget, and its time step.
/// </summary>
[Collection("Large data")]
public sealed class PolarIndexedPointTests : IDisposable
{
    private const int Over = LayerPlan.MaxElements + 1;

    // 640 × 360 with the bare theme: the circle's radius R is half the height, 180, and L = ⌈2π · 180⌉ = 1,131.
    private const int Width = 640;
    private const int Height = 360;
    private const int Length = 1_131;

    private readonly PlotWorkerPool _pool = new(2);
    private readonly List<IDisposable> _columns = [];

    public void Dispose()
    {
        foreach (var column in _columns)
        {
            column.Dispose();
        }

        _pool.Dispose();
    }

    /// <summary>
    /// A polar point layer takes the index path from 131,073 rows to 1e7 rows, and one of more throws (design §4.4,
    /// §5.5.2 "道と上限", requirement G-7).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A column of 131,073 seeded values in [0, 100]; columns of 10,000,000 and of 10,000,001 floats, NaN, which an index
    ///   skips, so that the render builds no index of 1e7 points.
    ///
    /// Steps:
    /// - Render each as a polar point layer, x and y the same column, on a plan that waits for its indexes.
    ///
    /// Expected:
    /// - 131,073 rows: no marker, runs whose points add up to 131,073. 10,000,000 rows: no exception.
    /// - 10,000,001 rows: InvalidOperationException naming layer 0, its 10000001 rows, the limit 10000000, and requirement
    ///   G-7. Row R3a threw from 131,073 rows, naming row R3e2.
    /// </remarks>
    [Fact]
    public void Validate_PolarRows_PassUpTo1e7AndThrowPast()
    {
        using var plan = TestPlans.Create(_pool, Size, Size);
        var random = new Random(31);
        var over = Wrap(Enumerable.Range(0, Over).Select(_ => random.NextDouble() * 100).ToArray());
        var limit = Wrap(Enumerable.Repeat(float.NaN, PlotPlan.MaxPolarPoints).ToArray());
        var past = Wrap(Enumerable.Repeat(float.NaN, PlotPlan.MaxPolarPoints + 1).ToArray());
        var table = DataTable.Create().Add("over", over).Build();
        var limitTable = DataTable.Create().Add("limit", limit).Build();
        var pastTable = DataTable.Create().Add("past", past).Build();

        var drawn = plan.Render(Polar(table, new PointLayerSpec { X = table.Col<double>("over"), Y = table.Col<double>("over") }));
        Assert.Equal((0, Over), (drawn.Markers.Length, drawn.ResidentRuns.ToArray().Sum(r => r.Count)));
        _ = plan.Render(Polar(limitTable, new PointLayerSpec { X = limitTable.Col<float>("limit"), Y = limitTable.Col<float>("limit") }));
        var message = Assert
            .Throws<InvalidOperationException>(() =>
                plan.Render(Polar(pastTable, new PointLayerSpec { X = pastTable.Col<float>("past"), Y = pastTable.Col<float>("past") }))
            )
            .Message;
        Assert.All(["Layer 0", "10000001", "10000000", "G-7"], part => Assert.Contains(part, message, StringComparison.Ordinal));
    }

    /// <summary>
    /// A polar layer draws raw points whatever its drawing, and no density (design §5.5.2 "密度は持たない", Issue #504
    /// Decision 5); its role in the budget is that of a Points layer (Issue #806 Decision 3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points over [0, 100]², the domains of both axes, as one polar layer of the drawing given.
    ///
    /// Steps:
    /// - Render headless on the null backend, 640 × 360, with the bare theme.
    ///
    /// Expected:
    /// - No image and no marker; runs whose points add up to 131,073, each of the circle of R = 180, L = 1,131, Start 0,
    ///   clockwise, x the angle. The part drew no density; the layer's role is Counted, and it is no density.
    /// </remarks>
    [Theory]
    [InlineData(PointDraw.Auto)]
    [InlineData(PointDraw.Density)]
    [InlineData(PointDraw.Points)]
    public void AnyDrawing_RecordsRawPointsAndNoDensity(PointDraw draw)
    {
        using var renderer = Render(new NullBackend(), Polar(Uniform(41), Layer() with { Draw = draw }));
        var list = renderer.Plan!.List;
        Assert.Equal((0, 0), (list.Images.Length, list.Markers.Length));
        Assert.Equal(Over, list.ResidentRuns.ToArray().Sum(r => r.Count));
        Assert.All(list.ResidentRuns.ToArray(), run =>
            Assert.Equal(new ResidentPolar(320, 180, 0, 180.25, Length, 0, Clockwise: true, ThetaIsY: false), run.Polar)
        );
        var part = Part(renderer);
        Assert.False(part.DrewDensity);
        Assert.Equal((DensitySwitch.Share.Counted, false), (part.Switch.Role, part.Switch.Density));
    }

    /// <summary>A polar panel answers no hit test and takes no selection (design §5.5.2 "ヒットテストと選択", §6.3, Issue #341 Decision 1).</summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points over [0, 100]² as a polar Points layer of discs of 6 DIPs, drawn by an engine on the null
    ///   backend that waits for its indexes.
    ///
    /// Steps:
    /// - Hit test, radius 20 pixels, in both modes at 100 pixels over the panel; select a rectangle of the whole domains.
    ///
    /// Expected:
    /// - Every hit test answers 0 hits; the selection throws ArgumentException, and the plot keeps no selection.
    /// </remarks>
    [Fact]
    public void HitTestAndSelect_PolarPanel_AnswerNothing()
    {
        using var engine = new PlotEngine(new NullBackend(), Width, Height) { WaitsForIndexes = true };
        engine.SetPlot(Polar(Uniform(43), Layer() with { Draw = PointDraw.Points, Size = 6 }));
        engine.RenderFrame();
        Assert.True(Part(engine).Switch.Role == DensitySwitch.Share.Counted, "the layer is on the index path");
        var hits = new SeriesHit[4];
        for (var k = 0; k < 100; k++)
        {
            var pixel = new Vector2(20 + ((k % 10) * 60), 18 + ((k / 10) * 34));
            Assert.Equal(0, engine.HitTest(pixel, 20, HitMode.XY, hits));
            Assert.Equal(0, engine.HitTest(pixel, 20, HitMode.X, hits));
        }

        var panel = new PanelId(0, 0);
        _ = Assert.Throws<ArgumentException>(() =>
            engine.Select(Selection2D.Rectangle(panel, ViewRange.FromValues(0, 100), ViewRange.FromValues(0, 100)))
        );
        Assert.Null(engine.Selection(0));
    }

    /// <summary>
    /// Angles past a turn: the angle axis's base pixels are wrapped into [0, L) in double before they become floats, the
    /// cells past [0, L) are drawn, and every point is recorded (design §5.5.2 "基準の画素", "セルを間引かない").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points: 60,000 with x over [−200, 300] (−2 to 3 turns of the domain [0, 100]), 60,000 with x within
    ///   1 of 10,000 (about 100 turns on), and the rest over [0, 100]; y over [0, 100].
    ///
    /// Steps:
    /// - Render headless as a polar Points layer; read each cell's record and the cell of the part's snapshot.
    ///
    /// Expected:
    /// - The runs' points add up to 131,073: the CPU path draws each, every radius inside the ring.
    /// - Some cell's base lies past 40 turns: the cell of the points 100 turns on starts near 49. Every record's angle pixel
    ///   lies in [0, L) and is within 1e-3 pixels, around the turn, of the cell's base pixel, (corner + base ÷ 2^32 × extent)
    ///   ÷ 100 × L, wrapped in double as p − ⌊p ÷ L⌋ L: a pixel just under L that rounds to L as a float is recorded as 0.
    /// </remarks>
    [Fact]
    public void Cells_AnglesPastATurn_WrapTheirBasePixels()
    {
        var random = new Random(47);
        var xs = Enumerable
            .Range(0, Over)
            .Select(i =>
                i < 60_000 ? -200 + (random.NextDouble() * 500)
                : i < 120_000 ? 9_999 + (random.NextDouble() * 2)
                : random.NextDouble() * 100
            )
            .ToArray();
        var table = Table(xs, Enumerable.Range(0, Over).Select(_ => random.NextDouble() * 100).ToArray());
        using var renderer = Render(new NullBackend(), Polar(table, Layer() with { Draw = PointDraw.Points }));
        var list = renderer.Plan!.List;
        Assert.Equal(Over, list.ResidentRuns.ToArray().Sum(r => r.Count));

        var snapshot = Part(renderer).SpatialIndex!.Acquire();
        try
        {
            var cells = snapshot.ResidentCells;
            var records = list.ResidentCells.Slice(list.ResidentRuns[0].Cells, cells.Length);
            var far = false;
            for (var c = 0; c < cells.Length; c++)
            {
                var value = snapshot.XRange.Origin + cells[c].CornerX + (records[c].BaseX / SpatialSnapshot.CellUnits * cells[c].ExtentX);
                var pixel = value / 100 * Length;
                far |= pixel > 40 * Length;
                var wrapped = pixel - (Math.Floor(pixel / Length) * Length);
                Assert.InRange(records[c].PixelX, 0f, Length - 1e-3f);
                var apart = Math.Abs(records[c].PixelX - wrapped);
                Assert.True(Math.Min(apart, Length - apart) <= 1e-3, $"cell {c}: {records[c].PixelX} for {wrapped}");
            }

            Assert.True(far, "some cell lies past 40 turns");
        }
        finally
        {
            snapshot.Release();
        }
    }

    /// <summary>
    /// An angle axis that clamps does not wrap its base pixels (design §5.5.2 "値を定義域に留める角度の軸", Issue #806 Decision
    /// 4): the shader holds each center at the domain's ends, 0 and L, and every point is drawn.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The points of <see cref="Cells_AnglesPastATurn_WrapTheirBasePixels"/>'s first 60,000 and last 11,073 kinds: x over
    ///   [−200, 300] for 120,000 of them; y over [0, 100]. The x scale clamps to [0, 100].
    ///
    /// Steps:
    /// - Render headless as a polar Points layer.
    ///
    /// Expected:
    /// - The runs' points add up to 131,073, and each run holds x's centers to [0, L] and y's to no bound.
    /// - Some record's angle pixel lies past L + 1 or under −1: the base is not wrapped.
    /// </remarks>
    [Fact]
    public void ClampedAngle_KeepsItsBasePixels()
    {
        var random = new Random(53);
        var xs = Enumerable.Range(0, Over).Select(i => i < 120_000 ? -200 + (random.NextDouble() * 500) : random.NextDouble() * 100).ToArray();
        var table = Table(xs, Enumerable.Range(0, Over).Select(_ => random.NextDouble() * 100).ToArray());
        var spec = Polar(table, Layer() with { Draw = PointDraw.Points }) with { ScaleX = Scale.Linear().WithDomain(0, Size) with { Clamp = true } };
        using var renderer = Render(new NullBackend(), spec);
        var list = renderer.Plan!.List;
        Assert.Equal(Over, list.ResidentRuns.ToArray().Sum(r => r.Count));
        Assert.All(list.ResidentRuns.ToArray(), run =>
            Assert.Equal((0f, (float)Length, float.MinValue, float.MaxValue), (run.ClampLow.X, run.ClampHigh.X, run.ClampLow.Y, run.ClampHigh.Y))
        );
        Assert.Contains(list.ResidentCells.ToArray(), record => record.PixelX > Length + 1 || record.PixelX < -1);
        Assert.All(list.ResidentTurns.ToArray(), turn => Assert.Equal(default, turn));
    }

    /// <summary>
    /// Each cell of a polar run carries the units of a turn of its angle axis, U = L ÷ |scale|, as its whole part and its
    /// fraction (design §5.5.2 "基準の画素", Issue #806 Decision 9): the shader takes whole turns out of a point's units from
    /// the cell's base by them before the float conversion. A cell no point of which lies a turn from its base has none.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points with x over [0, 100,000] (1,000 turns of the domain [0, 100]) and y over [0, 100]; then the
    ///   same with x over [0, 50], half a turn.
    ///
    /// Steps:
    /// - Render each headless as a polar Points layer, theta = x; read the turns from where the run's circle names them.
    ///
    /// Expected:
    /// - A turn a cell. For each, U = L ÷ |the x scale in double| = 100 × 2^32 ÷ the cell's x extent, not of the record's
    ///   float scale: under 2^32, the whole part is ⌊U⌋ and the fraction U − ⌊U⌋ within 1e-6 (the plan finds U in
    ///   another order of the same double operations); 2^32 or more, both 0.
    /// - 1,000 turns: every cell's whole part is above 0 and its cell spans more than a turn. Half a turn: every turn is 0.
    /// </remarks>
    [Fact]
    public void Cells_TurnsAreTheUnitsOfATurn()
    {
        foreach (var (width, wraps) in new[] { (100_000.0, true), (50.0, false) })
        {
            var random = new Random(61);
            var xs = Enumerable.Range(0, Over).Select(_ => random.NextDouble() * width).ToArray();
            var table = Table(xs, Enumerable.Range(0, Over).Select(_ => random.NextDouble() * 100).ToArray());
            using var renderer = Render(new NullBackend(), Polar(table, Layer() with { Draw = PointDraw.Points }));
            var list = renderer.Plan!.List;
            var run = list.ResidentRuns[0];
            var snapshot = Part(renderer).SpatialIndex!.Acquire();
            try
            {
                var cells = snapshot.ResidentCells;
                Assert.Equal(cells.Length, list.ResidentTurns.Length);
                var records = list.ResidentCells.Slice(run.Cells, cells.Length);
                var turns = list.ResidentTurns.Slice(run.Polar.Turns, cells.Length);
                for (var c = 0; c < cells.Length; c++)
                {
                    // L pixels a turn of the domain [0, 100], so a unit of the cell is L ÷ 100 × extent ÷ 2^32 pixels.
                    var units = 100.0 * SpatialSnapshot.CellUnits / cells[c].ExtentX;
                    var (whole, fraction) = units < SpatialSnapshot.CellUnits ? (Math.Floor(units), units - Math.Floor(units)) : (0, 0);
                    Assert.Equal((uint)whole, turns[c].Whole);
                    Assert.Equal(fraction, turns[c].Fraction, 1e-6);
                    Assert.Equal(wraps, turns[c].Whole > 0);
                    Assert.Equal(wraps, cells[c].ExtentX > 100);
                }
            }
            finally
            {
                snapshot.Release();
            }
        }
    }

    /// <summary>
    /// A polar layer is in the budget as a Points layer whatever its drawing (design §5.5.2 "予算の役"): out of the tick's sum
    /// of the times, and thinned by the share f of a small budget.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points over [0, 100]² (12 B each, 1,572,876 B) as one polar layer of the drawing given; a budget of
    ///   half of that, 786,438 B, so f = 0.5.
    ///
    /// Steps:
    /// - Render headless on the null backend.
    ///
    /// Expected:
    /// - The role is Counted, the layer is no density, its terms are 0, and the tick's sum is the fixed term alone.
    /// - The share f is 0.5: the step is 1, the step drawn 1, and the point fraction 0.5.
    /// </remarks>
    [Theory]
    [InlineData(PointDraw.Auto)]
    [InlineData(PointDraw.Density)]
    [InlineData(PointDraw.Points)]
    public void Role_IsCountedWhateverTheDrawing_AndTheBudgetThinsIt(PointDraw draw)
    {
        using var renderer = Render(new NullBackend { Images = new ResidencyCache(Half) }, Polar(Uniform(59), Layer() with { Draw = draw }));
        var layer = Part(renderer).Switch;
        Assert.Equal((DensitySwitch.Share.Counted, false, 0.0), (layer.Role, layer.Density, layer.Terms));
        Assert.Equal(PredictedTime.Fixed, renderer.Plan!.Budget.LastTickTime, 1e-12);
        Assert.Equal(0.5, renderer.Plan.Budget.LastShare, 1e-12);
        Assert.Equal((1, 1, 0.5), (layer.Step, layer.DrawnStep, renderer.PointFraction));
    }

    /// <summary>
    /// The time step (design §5.5.2 "時間の段", Issue #806 Decision 3, §10 R3e2 row): at n = 1, a diameter of 6 physical
    /// pixels, and ρ = 100, T̂_1 = 18.391 ms and T̂_1/2 = 8.763 ms, so the layer goes to step 1/2, and stays there at the same
    /// load, T̂_1 being 11.28 ms or more.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points over [0, 100]² as a polar Auto layer of discs of 6 DIPs at the scale 1, drawn once with its
    ///   own load (step 0).
    ///
    /// Steps:
    /// - Set the load to n = 1 (1e7 points) and ρ = 100, and render twice.
    ///
    /// Expected:
    /// - T̂ at steps 0 and 1 is 18.391 and 8.763 ms (to 1e-3). After each render the time step is 1, the step drawn 1, and
    ///   the point fraction 0.5.
    /// </remarks>
    [Fact]
    public void TimeStep_OverTheThreshold_HalvesAndStays()
    {
        Assert.Equal(18.391, DensitySwitch.StepTime(0, 10_000_000, 6, 100, 1, 1), 1e-3);
        Assert.Equal(8.763, DensitySwitch.StepTime(1, 10_000_000, 6, 100, 1, 1), 1e-3);
        var spec = Polar(Uniform(61), Layer() with { Size = 6 });
        using var renderer = Render(new NullBackend(), spec);
        var layer = Part(renderer).Switch;
        Assert.Equal(0, layer.TimeStep);
        layer.SetLoad(10_000_000, 100);
        for (var frame = 0; frame < 2; frame++)
        {
            renderer.Render(spec);
            Assert.Equal((1, 1, 0.5), (layer.TimeStep, layer.DrawnStep, renderer.PointFraction));
        }
    }

    /// <summary>
    /// The way back up (design §5.5.2 "時間の段" "上げる"): the step above must predict under 0.8 times the threshold, and
    /// under the threshold with four times ρ.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The layer of <see cref="TimeStep_OverTheThreshold_HalvesAndStays"/> at step 1 by the load n = 1, ρ = 100.
    ///
    /// Steps:
    /// - Set the load to n = 0.5, ρ = 150 and render; then to n = 0.5, ρ = 50 and render.
    ///
    /// Expected:
    /// - At ρ = 150, T̂_1 = 10.84 ms is under 11.28 ms, but with 4ρ it is 15.02 ms, past 14.1 ms: the step stays 1.
    /// - At ρ = 50, T̂_1 = 8.77 ms and 11.55 ms with 4ρ: the step goes to 0.
    /// </remarks>
    [Fact]
    public void TimeStep_FourTimesRho_HoldsTheWayBack()
    {
        Assert.Equal(10.84, DensitySwitch.StepTime(0, 5_000_000, 6, 150, 1, 1), 1e-2);
        Assert.Equal(15.02, DensitySwitch.StepTime(0, 5_000_000, 6, 600, 1, 1), 1e-2);
        var spec = Polar(Uniform(67), Layer() with { Size = 6 });
        using var renderer = Render(new NullBackend(), spec);
        var layer = Part(renderer).Switch;
        layer.SetLoad(10_000_000, 100);
        renderer.Render(spec);
        Assert.Equal(1, layer.TimeStep);
        layer.SetLoad(5_000_000, 150);
        renderer.Render(spec);
        Assert.Equal(1, layer.TimeStep);
        layer.SetLoad(5_000_000, 50);
        renderer.Render(spec);
        Assert.Equal((0, 1.0), (layer.TimeStep, renderer.PointFraction));
    }

    /// <summary>
    /// A load that no step brings under the threshold draws at the least step, 1/512, and never at none (design §5.5.2 "下げる").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The polar Auto layer of discs of 6 DIPs, its load set to n = 1 and ρ = 1e15.
    ///
    /// Steps:
    /// - Render.
    ///
    /// Expected:
    /// - T̂ at the least step is still 14.1 ms or more; the time step is 9, and the point fraction 1/512.
    /// </remarks>
    [Fact]
    public void TimeStep_NoStepUnderTheThreshold_DrawsTheLeast()
    {
        Assert.True(PredictedTime.Reaches(DensitySwitch.StepTime(PointPages.LeastStep(1), 10_000_000, 6, 1e15, 1, 1)));
        var spec = Polar(Uniform(71), Layer() with { Size = 6 });
        using var renderer = Render(new NullBackend(), spec);
        var layer = Part(renderer).Switch;
        layer.SetLoad(10_000_000, 1e15);
        renderer.Render(spec);
        Assert.Equal((PointPages.LeastStep(1), 1.0 / 512), (layer.TimeStep, renderer.PointFraction));
    }

    /// <summary>
    /// A layer with no remembered step, after its drawing changed, starts at the largest share under the threshold, where a
    /// layer that kept its step goes up only by the way back's bounds (design §5.5.2 "覚えた段のない層").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The polar Auto layer of discs of 6 DIPs at step 3 by the load n = 1, ρ = 50,000 (T̂_1/4 = 19.1 ms, T̂_1/8 = 8.5 ms).
    ///
    /// Steps:
    /// - Set the load to n = 1, ρ = 600 (T̂_1 = 28.5 ms, T̂_1/2 = 12.66 ms, T̂_1/4 = 6.2 ms) and render; render the same layer
    ///   drawn as Density.
    ///
    /// Expected:
    /// - The Auto layer goes up to step 2: step 1's time is over 11.28 ms. The Density layer, a new drawing, starts at step 1,
    ///   the largest share under 14.1 ms.
    /// </remarks>
    [Fact]
    public void TimeStep_NewDrawing_StartsUnderTheThreshold()
    {
        var spec = Polar(Uniform(73), Layer() with { Size = 6 });
        using var renderer = Render(new NullBackend(), spec);
        var layer = Part(renderer).Switch;
        layer.SetLoad(10_000_000, 50_000);
        renderer.Render(spec);
        Assert.Equal(3, layer.TimeStep);
        layer.SetLoad(10_000_000, 600);
        renderer.Render(spec);
        Assert.Equal(2, layer.TimeStep);
        renderer.Render(spec with { Layers = [((PointLayerSpec)spec.Layers[0]) with { Draw = PointDraw.Density }] });
        Assert.Equal(1, layer.TimeStep);
    }

    /// <summary>
    /// The step drawn is the time step's or f's, whichever has fewer points (design §5.5.2 "描く段"), and the point fraction
    /// shows it; a polar Points layer has no time step; the machine's time scale takes part.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Polar layers of 131,073 seeded points of discs of 6 DIPs; a budget of half their bytes (f = 0.5, step 1) or the default.
    ///
    /// Steps:
    /// - Auto, the half budget, load n = 1 and ρ = 50,000; the same at ρ = 1; Points at the default budget, load n = 1 and
    ///   ρ = 100; Auto at the default budget, load n = 1 and ρ = 100, with GpuTimeScale 2.
    ///
    /// Expected:
    /// - ρ = 50,000: time step 3 and f's step 1, drawn at 3 (fraction 1/8). ρ = 1: time step 0, drawn at f's 1 (0.5).
    /// - Points: no time step (−1), drawn at 0 (fraction 1).
    /// - GpuTimeScale 2: time step 2 (twice T̂_1/2 is 17.5 ms), fraction 0.25.
    /// </remarks>
    [Fact]
    public void DrawnStep_IsTheSmallerShare()
    {
        var table = Uniform(79);
        var spec = Polar(table, Layer() with { Size = 6 });
        var points = Polar(table, Layer() with { Size = 6, Draw = PointDraw.Points });
        using (var renderer = Render(new NullBackend { Images = new ResidencyCache(Half) }, spec))
        {
            var layer = Part(renderer).Switch;
            layer.SetLoad(10_000_000, 50_000);
            renderer.Render(spec);
            Assert.Equal((3, 1, 3, 0.125), (layer.TimeStep, layer.Step, layer.DrawnStep, renderer.PointFraction));
            layer.SetLoad(10_000_000, 1);
            renderer.Render(spec);
            Assert.Equal((0, 1, 1, 0.5), (layer.TimeStep, layer.Step, layer.DrawnStep, renderer.PointFraction));
        }

        using (var renderer = Render(new NullBackend(), points))
        {
            var layer = Part(renderer).Switch;
            layer.SetLoad(10_000_000, 100);
            renderer.Render(points);
            Assert.Equal((-1, 0, 1.0), (layer.TimeStep, layer.DrawnStep, renderer.PointFraction));
        }

        var scaled = new NullBackend();
        scaled.Tick.GpuTimeScale = 2;
        using (var renderer = Render(scaled, spec))
        {
            var layer = Part(renderer).Switch;
            layer.SetLoad(10_000_000, 100);
            renderer.Render(spec);
            Assert.Equal((2, 0.25), (layer.TimeStep, renderer.PointFraction));
        }
    }

    /// <summary>
    /// The sector a cell covers (design §5.5.2 "ρ", §10 R3e2 row): at R = 540 (L = 3,393) and r0 = 0, Δa = 10 over c in
    /// [0, 10] is 0.926 square pixels, under 1, and over [100, 110] 19.444; a Δa past L is the whole ring, 916,088.4 over
    /// [0, 540]; a cell past the radius's range is cut to [0, R − r0].
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The polar transform of R = 540, r0 = 0.
    ///
    /// Steps:
    /// - Take the areas of the sectors of (Δa, c0, c1): (10, 0, 10), (10, 100, 110), (4,000, 0, 540), (10, 530, 560),
    ///   (10, −20, 10), and (10, 545, 560).
    ///
    /// Expected:
    /// - L = 3,393; 0.926, 19.444, 916,088.4, 99.07 (the part [530, 540]), 0.926 (the part [0, 10]), and 0.
    /// </remarks>
    [Fact]
    public void SectorArea_IsTheCellsSectorCutToTheRing()
    {
        var polar = new PolarTransform(0, 0, 540, 0, Coord.Polar());
        Assert.Equal(3_393, polar.Circumference);
        Assert.Equal(0.926, DensityMath.SectorArea(10, 0, 10, polar), 1e-3);
        Assert.Equal(19.444, DensityMath.SectorArea(10, 100, 110, polar), 1e-3);
        Assert.Equal(916_088.4, DensityMath.SectorArea(4_000, 0, 540, polar), 0.1);
        Assert.Equal(99.07, DensityMath.SectorArea(10, 530, 560, polar), 1e-2);
        Assert.Equal(0.926, DensityMath.SectorArea(10, -20, 10, polar), 1e-3);
        Assert.Equal(0, DensityMath.SectorArea(10, 545, 560, polar));
    }

    /// <summary>
    /// A cell that [0, R − r0] cuts gives its points over the sector of a band of its own radius width in the ring, from
    /// where the cut starts and moved in to stay within it (design §5.5.2 "ρ", Issue #806 Decision 14): a cell that barely
    /// touches the inner edge, the center, has the density of the same cell just inside, not its count over a sliver. A cell
    /// wider than the ring has its band from the inner edge, not cut to the ring (Decision 15).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The polar transforms of R = 540, r0 = 0 (L = 3,393), and of R = 100, r0 = 0 (L = 629).
    ///
    /// Steps:
    /// - Take the densities of (count, Δa, c0, c1): (1,000, 10, −99, 1), a pixel of 100 in the ring at the center, and
    ///   (1,000, 10, 0, 100), the same cell inside; (1,100, 10, 539, 649) at the outer edge and (1,100, 10, 430, 540);
    ///   (1,000, 10, −100, 1,000), wider than the ring; (1,000, 10, 100, 110), inside; (5, 10, 100, 100), of no width;
    ///   and (1,000, 10, 545, 560), past the ring.
    /// - On R = 100, take (30,000, 629, −20, 130), a full turn 150 pixels wide.
    ///
    /// Expected:
    /// - The cell at the center has the density of the one inside, 1,000 ÷ 92.59 ≈ 10.8 (over its sliver of 0.009 square
    ///   pixels, taken as 1, it would be 1,000), and the one at the outer edge that of the band [430, 540], ≈ 1.11.
    /// - A cell wider than the ring has all its points over the sector of c from 0 to its width, not cut to the ring
    ///   (Decision 15): 1,000 ÷ (10 × π ÷ 3,393 × 1,100²), and 30,000 ÷ (π × 150²) ≈ 0.424 for the full turn (its share
    ///   over the ring would be 0.637, all its points over the ring 0.955).
    /// - Inside, 1,000 ÷ 19.444; of no width, 5 (all its points at one radius, over a pixel); past the ring, 0.
    /// </remarks>
    [Fact]
    public void SectorDensity_OfACellAtTheEdge_IsThatOfTheCellInside()
    {
        var polar = new PolarTransform(0, 0, 540, 0, Coord.Polar());
        var center = DensityMath.SectorDensity(1_000, 10, -99, 1, polar);
        Assert.Equal(DensityMath.SectorDensity(1_000, 10, 0, 100, polar), center, 1e-12);
        Assert.Equal(1_000 / DensityMath.SectorArea(10, 0, 100, polar), center, 1e-12);
        Assert.InRange(center, 10.7, 10.9);
        var outer = DensityMath.SectorDensity(1_100, 10, 539, 649, polar);
        Assert.Equal(DensityMath.SectorDensity(1_100, 10, 430, 540, polar), outer, 1e-12);
        Assert.InRange(outer, 1.10, 1.12);
        Assert.Equal(1_000 / (10 * Math.PI / 3_393 * 1_100 * 1_100), DensityMath.SectorDensity(1_000, 10, -100, 1_000, polar), 1e-12);
        var small = new PolarTransform(0, 0, 100, 0, Coord.Polar());
        Assert.Equal(629, small.Circumference);
        var wide = DensityMath.SectorDensity(30_000, 629, -20, 130, small);
        Assert.Equal(30_000 / (Math.PI * 150 * 150), wide, 1e-12);
        Assert.InRange(wide, 0.424, 0.425);
        Assert.Equal(1_000 / 19.444, DensityMath.SectorDensity(1_000, 10, 100, 110, polar), 1e-2);
        Assert.Equal(5, DensityMath.SectorDensity(5, 10, 100, 100, polar));
        Assert.Equal(0, DensityMath.SectorDensity(1_000, 10, 545, 560, polar));
    }

    /// <summary>
    /// The same density in the ring gives the same ρ whether the points stop at the ring's edge or go on past it (design
    /// §5.5.2 "ρ", Issue #806 Decision 14): the cells that straddle the outer edge give their density inside the ring.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points with x over [0, 100] and y over [0, 100], the ring; then 262,146 with y over [0, 200], half
    ///   of them past the ring, the same density in it.
    ///
    /// Steps:
    /// - Render each headless as a polar Auto layer; read the part's largest bin.
    ///
    /// Expected:
    /// - The second's ρ is within 1.5 times the first's, both above 0.
    /// </remarks>
    [Fact]
    public void Rho_PointsPastTheRing_LeaveItAsInTheRing()
    {
        double RhoOf(int rows, double height)
        {
            var random = new Random(89);
            var xs = Enumerable.Range(0, rows).Select(_ => random.NextDouble() * 100).ToArray();
            var table = Table(xs, Enumerable.Range(0, rows).Select(_ => random.NextDouble() * height).ToArray());
            using var renderer = Render(new NullBackend(), Polar(table, Layer()));
            return Part(renderer).ScannedLargestBin;
        }

        var (inRing, past) = (RhoOf(Over, 100), RhoOf(2 * Over, 200));
        Assert.True(inRing > 0 && past > 0 && past <= 1.5 * inRing, $"ρ {past} with points past the ring, {inRing} without.");
    }

    /// <summary>
    /// ρ comes from the cells that touch [0, R − r0] without the markers' reach, and n from the cells drawn (Issue #806
    /// Decision 7): a layer whose points lie just past the outer edge draws them, and has a ρ of 0.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 points of y = 100.1, a tenth of a unit past the domain [0, 100], and x over [0, 100]: the radius pixel of
    ///   each is 180.18, past the ring's 180 by less than the reach of a disc of 6 DIPs (3.5 pixels).
    ///
    /// Steps:
    /// - Render headless as a polar Auto layer of discs of 6 DIPs.
    ///
    /// Expected:
    /// - The part's count is 131,073 and its largest bin 0. The runs draw all 131,073 points, which the shader keeps, their
    ///   radius pixels being under R − r0 + 0.25.
    /// </remarks>
    [Fact]
    public void Rho_LeavesOutTheCellsInTheReachAlone()
    {
        var random = new Random(83);
        var table = Table(Enumerable.Range(0, Over).Select(_ => random.NextDouble() * 100).ToArray(), Enumerable.Repeat(100.1, Over).ToArray());
        using var renderer = Render(new NullBackend(), Polar(table, Layer() with { Size = 6 }));
        var part = Part(renderer);
        Assert.Equal((Over, 0.0), (part.ScannedCount, part.ScannedLargestBin));
        Assert.Equal(Over, renderer.Plan!.List.ResidentRuns.ToArray().Sum(r => r.Count));
    }

    private static long Half => (long)Over * PointPages.PointBytes / 2;

    private static IndexedPointPlan Part(HeadlessRenderer renderer) => (IndexedPointPlan)renderer.Plan!.Panels[0].Layers[0];

    private static IndexedPointPlan Part(PlotEngine engine) => (IndexedPointPlan)engine.Plan!.Panels[0].Layers[0];

    private static PlotSpec Polar(DataTable table, PointLayerSpec layer) => Spec(table, layer) with { Coord = Coord.Polar() };

    private PointLayerSpec Layer() =>
        new()
        {
            X = _table!.Col<double>("x"),
            Y = _table.Col<double>("y"),
            Size = 1,
        };

    private DataTable? _table;

    /// <summary>Renders a spec once headless, 640 × 360, waiting for its indexes and its pages.</summary>
    private HeadlessRenderer Render(NullBackend backend, PlotSpec spec)
    {
        var renderer = new HeadlessRenderer(backend, Width, Height, _pool);
        renderer.Render(spec);
        return renderer;
    }

    /// <summary>Returns a table of 131,073 seeded points over [0, 100]².</summary>
    private DataTable Uniform(int seed)
    {
        var random = new Random(seed);
        return Table(
            Enumerable.Range(0, Over).Select(_ => random.NextDouble() * 100).ToArray(),
            Enumerable.Range(0, Over).Select(_ => random.NextDouble() * 100).ToArray()
        );
    }

    private DataTable Table(double[] xs, double[] ys)
    {
        _table = DataTable.Create().Add("x", Wrap(xs)).Add("y", Wrap(ys)).Build();
        return _table;
    }

    private Column<T> Wrap<T>(T[] values)
        where T : unmanaged, INumber<T>
    {
        var column = Column.Wrap(values);
        _columns.Add(column);
        return column;
    }
}
