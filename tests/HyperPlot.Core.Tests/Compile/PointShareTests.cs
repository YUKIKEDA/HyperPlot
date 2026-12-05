using System.Diagnostics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The <see cref="PointDraw.Points"/> layers over the budget (design §5.5.2 "`Points` と予算", §10 R3b2 row, Issue #674):
/// the share f of the room left over the bytes the Points layers need, floored to a step; the same first share of every
/// block in view; the pages of a step put again in their slots; the band of the steps; the provisional mark only while
/// pages are put again; and the least step the last frame drew, which <see cref="HeadlessRenderer.PointFraction"/> and
/// <see cref="PlotEngine.PointFraction"/> read.
/// </summary>
/// <remarks>
/// Each layer holds whole pages of 65,536 seeded uniform points over [0, 100]², drawn whole on a 640 × 360 target without
/// guides at markers of 1 DIP, so that only the budget decides; a layer of k pages needs k × 786,432 bytes, and a page of
/// step 1 holds 393,216. The budgets are under 64 faces, so no tile is sent and a layer drawn as a density draws nothing.
/// </remarks>
[Collection(nameof(PointShareTests))]
[CollectionDefinition(nameof(PointShareTests), DisableParallelization = true)]
public sealed class PointShareTests : IDisposable
{
    private const long Page = (long)PointPages.PagePoints * PointPages.PointBytes;
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(60);

    private readonly PlotWorkerPool _pool = new(3);
    private readonly List<IDisposable> _columns = [];
    private DataTable? _table;

    public void Dispose()
    {
        _pool.Dispose();
        foreach (var column in _columns)
        {
            column.Dispose();
        }
    }

    /// <summary>
    /// A Points layer whose pages in view need more than the budget draws the same first share of every block in view, and
    /// not the first pages of the Morton order (design §5.5.2 "`Points` と予算"): every page is on the GPU at the step, the
    /// bytes they hold within the room, and the layer never turns to a density.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 16 pages. A Points layer of 23 pages, on a null backend whose draws keep each page sent in its slot.
    ///
    /// Steps:
    /// - Render once headless.
    ///
    /// Expected:
    /// - The layer needs its 23 whole pages; the share is 16/23 (0.696), so the step is 1 (1/2), and the renderer's
    ///   PointFraction is 0.5. The 23 pages are on the GPU at step 1, holding 11.5 pages' bytes; the list draws 23 runs of
    ///   a slot each, 32,768 points from the first: the first half of each of the page's two blocks, 753,664 centers.
    ///   The layer drew no density and missed no page.
    /// </remarks>
    [Fact]
    public void OverTheBudget_DrawsTheSameFirstShareOfEveryBlock()
    {
        var table = Table(23);
        var gpu = new GpuPages();
        var backend = new NullBackend { Images = new ResidencyCache(16 * Page), Sending = gpu.Send };
        using var renderer = new HeadlessRenderer(backend, 640, 360, _pool);
        renderer.Render(Spec(table, Points(0)));
        var layer = Layer(renderer, 0);
        Assert.Equal(23 * Page, layer.Switch.Needed);
        Assert.Equal(16.0 / 23, renderer.Plan!.Budget.LastShare, 12);
        Assert.Equal((1, 1, 0.5), (layer.Switch.Step, layer.DrawnStep, renderer.PointFraction));
        Assert.Equal((23, 23 * Page / 2), (backend.Images.Points.PagesInUse, backend.Images.Points.BytesInUse));
        var runs = backend.LastList!.ResidentRuns.ToArray();
        Assert.Equal(23, runs.Length);
        Assert.All(runs, run => Assert.Equal((true, 0, PointPages.PagePoints / 2), (run.Slot >= 0, run.First, run.Count)));
        var centers = gpu.Centers(backend.LastList!);
        Assert.Equal(23 * PointPages.PagePoints / 2, centers.Length);
        Assert.DoesNotContain(centers, center => float.IsNaN(center.X));
        Assert.Equal((false, false), (layer.DrewDensity, layer.MissedPages));
    }

    /// <summary>
    /// The share is the room left over the bytes the Points layers need, floored to a step of 1, 1/2, ..., 1/512 (design
    /// §5.5.2 "f", "段"): the bytes of the step's pages stay within the room, and a share under 1/512 draws no point.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A Points layer of 4 pages (3,145,728 bytes), on a null backend of the budget of the case: the share times those
    ///   bytes, for the shares 1, 0.99, 0.5084, 0.5, 0.0224, 1/512, and 1 byte less than 1/512.
    ///
    /// Steps:
    /// - Render once headless.
    ///
    /// Expected:
    /// - The share is the budget over the layer's bytes; the step is 0, 1, 1, 1, 6, 9, and past the least step. The cache
    ///   holds the 4 pages at the step, their bytes within the budget, and PointFraction is the step's share. Past the least
    ///   step, no page is asked for, the list draws no run, and PointFraction is 0.
    /// </remarks>
    [Theory]
    [InlineData(3_145_728, 0)]
    [InlineData(3_114_270, 1)]
    [InlineData(1_599_288, 1)]
    [InlineData(1_572_864, 1)]
    [InlineData(70_464, 6)]
    [InlineData(6_144, 9)]
    [InlineData(6_143, 10)]
    public void Share_IsTheRoomOverTheNeed_FlooredToAStep(long budget, int step)
    {
        var table = Table(4);
        var backend = new NullBackend { Images = new ResidencyCache(budget) };
        using var renderer = new HeadlessRenderer(backend, 640, 360, _pool);
        renderer.Render(Spec(table, Points(0)));
        var layer = Layer(renderer, 0);
        Assert.Equal((double)budget / (4 * Page), renderer.Plan!.Budget.LastShare, 12);
        Assert.Equal(step, layer.Switch.Step);
        var pages = backend.Images.Points;
        if (step > PointPages.LeastStep(1))
        {
            Assert.Equal((0, 0.0), (pages.PagesInUse, renderer.PointFraction));
            Assert.Empty(backend.LastList!.ResidentRuns.ToArray());
            return;
        }

        Assert.Equal(4, pages.PagesInUse);
        Assert.Equal(4L * PointPages.KeptOfPage(PointPages.PagePoints, PointPages.MaxBlockPoints, step, 1) * PointPages.PointBytes, pages.BytesInUse);
        Assert.InRange(pages.BytesInUse, 1, budget);
        Assert.Equal(PointPages.Fraction(step, 1), renderer.PointFraction);
    }

    /// <summary>The Points layers of a frame take one share and one step (design §5.5.2 "f": the same value for every Points layer).</summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 7 pages. Points layers of 5 and 4 pages.
    ///
    /// Steps:
    /// - Render once headless.
    ///
    /// Expected:
    /// - The share is 7/9; both layers draw at step 1, and the cache holds 9 pages in 4.5 pages' bytes.
    /// </remarks>
    [Fact]
    public void Share_IsOneForEveryPointsLayer()
    {
        var table = Table(5, 4);
        var backend = new NullBackend { Images = new ResidencyCache(7 * Page) };
        using var renderer = new HeadlessRenderer(backend, 640, 360, _pool);
        renderer.Render(Spec(table, Points(0), Points(1)));
        Assert.Equal(7.0 / 9, renderer.Plan!.Budget.LastShare, 12);
        Assert.Equal((1, 1), (Layer(renderer, 0).DrawnStep, Layer(renderer, 1).DrawnStep));
        Assert.Equal((9, 9 * Page / 2), (backend.Images.Points.PagesInUse, backend.Images.Points.BytesInUse));
    }

    /// <summary>
    /// The Points layers are thinned only when the sum is still past the budget once every Auto layer draws a density
    /// (design §5.5.2 "替える順", "`Points` と予算").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 7 pages. A Points layer and an Auto layer: of 9 and 2 pages; or of 5 and 4.
    ///
    /// Steps:
    /// - Render once headless.
    ///
    /// Expected:
    /// - The Auto layer draws a density in both. With 9 pages the sum is still past the budget, the share is 7/9, and the
    ///   Points layer draws at step 1; with 5 it is within, the share 7/5, and the Points layer draws every point.
    /// </remarks>
    [Theory]
    [InlineData(9, 2, 1)]
    [InlineData(5, 4, 0)]
    public void Share_ThinsOnlyOnceEveryAutoLayerIsADensity(int points, int auto, int step)
    {
        var table = Table(points, auto);
        using var renderer = Render(7, Spec(table, Points(0), Auto(1)));
        Assert.True(Layer(renderer, 1).DrewDensity);
        Assert.Equal(7.0 / points, renderer.Plan!.Budget.LastShare, 12);
        Assert.Equal(step, Layer(renderer, 0).DrawnStep);
    }

    /// <summary>
    /// A share of 0 draws no point (design §5.5.2 "f": no room left), and the pages of an Auto layer on raw points hold
    /// every point of each block (design §5.5.2 "ページが持つもの").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 7 pages, on one null backend. Renderer A: an Auto layer of 7 pages, within the budget alone. Renderer
    ///   B: a Points layer of 2 pages.
    ///
    /// Steps:
    /// - Render A, then B, headless.
    ///
    /// Expected:
    /// - A draws raw points, each of its pages at step 0. B's share counts A's 7 pages as the Auto layers' bytes of another
    ///   plan: the room is 0, the share 0, and B draws no point: no run, no page asked for, and a PointFraction of 0.
    /// </remarks>
    [Fact]
    public void Share_OfNoRoom_DrawsNoPoint()
    {
        var table = Table(7, 2);
        var backend = new NullBackend { Images = new ResidencyCache(7 * Page) };
        using var a = new HeadlessRenderer(backend, 640, 360, _pool);
        using var b = new HeadlessRenderer(backend, 640, 360, _pool);
        a.Render(Spec(table, Auto(0)));
        Assert.False(Layer(a, 0).DrewDensity);
        Assert.All(a.Plan!.List.ResidentRuns.ToArray(), run => Assert.Equal(0, backend.Images.Points.StepOf(run.Slot)));
        Assert.Equal(1.0, a.PointFraction);

        b.Render(Spec(table, Points(1)));
        Assert.Equal((0.0, 0.0), (b.Plan!.Budget.LastShare, b.PointFraction));
        Assert.Empty(b.Plan.List.ResidentRuns.ToArray());
        Assert.Equal(7, backend.Images.Points.PagesInUse);
    }

    /// <summary>
    /// A page that holds more points than the layer's step draws the step block by block, and stays while the cache has
    /// room; a page of the layer's step draws its blocks in one call (design §5.5.2 "描く", "送り直し").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 32 pages. A Points layer L of 4 pages; a Points layer M of 36 pages.
    ///
    /// Steps:
    /// - Render L with M as a density headless; render L and M; render L with M as a density again. (M stays a layer of the spec, so that L keeps its plan and its pages.)
    ///
    /// Expected:
    /// - First L draws every point (the share is 8). With M the share is 0.8, both draw at step 1, and L's pages stay at
    ///   step 0, since 10 pages' bytes stay free (past 4 MiB): no page is put again, and L draws 8 runs, a block each,
    ///   16,384 points from the block's start. M draws 36 runs of 32,768 points. Then the share is 8 again and 0.8 times it
    ///   reaches step 0: L draws 4 runs of 65,536 points.
    /// </remarks>
    [Fact]
    public void Draw_PageOfMorePoints_DrawsTheStepBlockByBlock()
    {
        var table = Table(4, 36);
        var backend = new NullBackend { Images = new ResidencyCache(32 * Page) };
        using var renderer = new HeadlessRenderer(backend, 640, 360, _pool);
        renderer.Render(Spec(table, Points(0), Hidden(1)));
        Assert.Equal(0, Layer(renderer, 0).DrawnStep);

        renderer.Render(Spec(table, Points(0), Points(1)));
        Assert.Equal((1, 1), (Layer(renderer, 0).DrawnStep, Layer(renderer, 1).DrawnStep));
        Assert.Equal(0, backend.Images.Points.Rebuilt);
        var runs = renderer.Plan!.List.ResidentRuns.ToArray();
        Assert.Equal(8 + 36, runs.Length);
        for (var r = 0; r < 8; r++)
        {
            Assert.Equal(0, backend.Images.Points.StepOf(runs[r].Slot));
            Assert.Equal(((r % 2) * PointPages.MaxBlockPoints, PointPages.MaxBlockPoints / 2), (runs[r].First, runs[r].Count));
        }

        Assert.All(runs[8..], run => Assert.Equal((0, PointPages.PagePoints / 2), (run.First, run.Count)));

        renderer.Render(Spec(table, Points(0), Hidden(1)));
        Assert.Equal(0, Layer(renderer, 0).DrawnStep);
        Assert.All(renderer.Plan.List.ResidentRuns.ToArray(), run => Assert.Equal((0, PointPages.PagePoints), (run.First, run.Count)));
    }

    /// <summary>
    /// The step goes down in the frame whose share falls under it, and up only in the frame whose share times 0.8 reaches
    /// the step above (design §5.5.2 "段の帯と、f が飛ぶ所").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 9 pages. A Points layer L of 8 pages and a Points layer M of 2.
    ///
    /// Steps:
    /// - Render headless: L with M as a density; L and M; L with M as a density; then L at the view x in [0, 20], with M as a density.
    ///
    /// Expected:
    /// - Share 1.125, step 0; share 0.9, step 1 at once; share 1.125 again, step 1 kept (0.9 does not reach 1); at the
    ///   narrower view L needs at most 7.2 pages, the share is 1.25 or more, and L draws at step 0.
    /// </remarks>
    [Fact]
    public void Band_LowersAtOnce_RaisesOnceEightTenthsOfTheShareReachTheStepAbove()
    {
        var table = Table(8, 2);
        using var renderer = Render(9, Spec(table, Points(0), Hidden(1)));
        var budget = renderer.Plan!.Budget;
        Assert.Equal((9.0 / 8, 0), (budget.LastShare, Layer(renderer, 0).DrawnStep));

        renderer.Render(Spec(table, Points(0), Points(1)));
        Assert.Equal((0.9, 1), (renderer.Plan.Budget.LastShare, Layer(renderer, 0).DrawnStep));

        renderer.Render(Spec(table, Points(0), Hidden(1)));
        Assert.Equal((9.0 / 8, 1), (renderer.Plan.Budget.LastShare, Layer(renderer, 0).DrawnStep));

        renderer.Render(Spec(table, Points(0), Hidden(1)) with { ScaleX = Scale.Linear().WithDomain(0, 20) });
        Assert.InRange(Layer(renderer, 0).Switch.Needed, Page, (long)(7.2 * Page));
        Assert.InRange(renderer.Plan.Budget.LastShare, 1.25, double.PositiveInfinity);
        Assert.Equal(0, Layer(renderer, 0).DrawnStep);

        // A step the band holds is forgotten when the layer's drawing changes (design §5.5.2 "段の帯と、f が飛ぶ所"): back at
        // step 1 with M, L drawn as a density and then as points again at the share 1.125 starts from the step of the share.
        renderer.Render(Spec(table, Points(0), Points(1)));
        renderer.Render(Spec(table, Points(0), Hidden(1)));
        Assert.Equal((9.0 / 8, 1), (renderer.Plan.Budget.LastShare, Layer(renderer, 0).DrawnStep));
        renderer.Render(Spec(table, Hidden(0), Hidden(1)));
        renderer.Render(Spec(table, Points(0), Hidden(1)));
        Assert.Equal(0, Layer(renderer, 0).DrawnStep);
    }

    /// <summary>
    /// A layer that drew no point for a share under the least step goes back to a step once 0.8 times its share reaches
    /// 1/512 (design §5.5.2 "段の帯と、f が飛ぶ所"), and a plan disposed leaves the share of the plans that stay (design
    /// §5.5.2 "計画の登録と外し").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 40,000 bytes, on one null backend. Points layers L of 1 page and M of 30. Renderer A draws L and M;
    ///   renderer B draws M alone.
    ///
    /// Steps:
    /// - Render A; render B; dispose B; render A with M as a density.
    ///
    /// Expected:
    /// - A's share is 40,000 over 31 pages, under 1/512: L draws no point. B's share counts A's 31 pages with its 30. Once B
    ///   is disposed and M is a density, A's share is 40,000 over 1 page (0.0509): 0.8 times it reaches 1/32, and L draws
    ///   at step 5.
    /// </remarks>
    [Fact]
    public void Band_RaisesFromNoPoint_AndADisposedPlanLeavesTheShare()
    {
        var table = Table(1, 30);
        var backend = new NullBackend { Images = new ResidencyCache(40_000) };
        using var a = new HeadlessRenderer(backend, 640, 360, _pool);
        a.Render(Spec(table, Points(0), Points(1)));
        Assert.Equal(40_000.0 / (31 * Page), a.Plan!.Budget.LastShare, 12);
        Assert.Equal((PointPages.LeastStep(1) + 1, 0.0), (Layer(a, 0).DrawnStep, a.PointFraction));

        var b = new HeadlessRenderer(backend, 640, 360, _pool);
        b.Render(Spec(table, Hidden(0), Points(1)));
        Assert.Equal(40_000.0 / (61 * Page), b.Plan!.Budget.LastShare, 12);
        b.Dispose();

        a.Render(Spec(table, Points(0), Hidden(1)));
        Assert.Equal((40_000.0 / Page, 5), (a.Plan.Budget.LastShare, Layer(a, 0).DrawnStep));
    }

    /// <summary>
    /// A step goes up to the greatest step at most 0.8 times the share, not at most the share (design §5.5.2 "段の帯と、f が飛
    /// ぶ所", Issue #674): a share that jumps from 0.45 to 1.125 lifts the step from 1/4 to 1/2, not to 1.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 9 pages. A Points layer L of 8 pages and a Points layer M of 12.
    ///
    /// Steps:
    /// - Render headless L and M; then L with M as a density.
    ///
    /// Expected:
    /// - Share 0.45, step 2 (1/4); then share 1.125: 0.8 times it is 0.9, and L draws at step 1.
    /// </remarks>
    [Fact]
    public void Band_RaisesToTheStepOfEightTenthsOfTheShare()
    {
        var table = Table(8, 12);
        using var renderer = Render(9, Spec(table, Points(0), Points(1)));
        Assert.Equal((0.45, 2), (renderer.Plan!.Budget.LastShare, Layer(renderer, 0).DrawnStep));

        renderer.Render(Spec(table, Points(0), Hidden(1)));
        Assert.Equal((9.0 / 8, 1), (renderer.Plan.Budget.LastShare, Layer(renderer, 0).DrawnStep));
    }

    /// <summary>
    /// The room the share divides leaves out the plan's own Auto layers on raw points (design §5.5.2 "f"): with them the
    /// share stays in the band of the step held, and without them it would pass it.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 12 pages. A Points layer L of 8 pages, a Points layer M of 6, and an Auto layer A of 3.
    ///
    /// Steps:
    /// - Render headless L and M with A as a density; then L with M as a density and A as Auto.
    ///
    /// Expected:
    /// - First the share is 12/14 and L draws at step 1. Then A draws raw points (11 pages are within the budget), the
    ///   share is (12 − 3)/8 = 1.125, and L stays at step 1; without A's bytes left out it would be 1.5 and L would go to
    ///   step 0.
    /// </remarks>
    [Fact]
    public void Share_LeavesOutTheOwnAutoLayersOnRawPoints()
    {
        var table = Table(8, 6, 3);
        using var renderer = Render(12, Spec(table, Points(0), Points(1), Hidden(2)));
        Assert.Equal((12.0 / 14, 1), (renderer.Plan!.Budget.LastShare, Layer(renderer, 0).DrawnStep));

        renderer.Render(Spec(table, Points(0), Hidden(1), Auto(2)));
        Assert.False(Layer(renderer, 2).DrewDensity);
        Assert.Equal((9.0 / 8, 1), (renderer.Plan.Budget.LastShare, Layer(renderer, 0).DrawnStep));
    }

    /// <summary>
    /// A share that crosses the edge of a step back and forth every frame puts the pages again once (design §5.5.2 "段の帯と、
    /// f が飛ぶ所").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 10.2 pages. A Points layer L of 20 pages and a Points layer M of 1 page.
    ///
    /// Steps:
    /// - Render headless L with M as a density; then 20 times, M as points and as a density in turn.
    ///
    /// Expected:
    /// - First the share is 0.51 and L draws at step 1. With M the share is 0.486: L goes to step 2, and its 20 pages are
    ///   put again once (the room left is under 4 MiB). Then, at 0.51 and 0.486 in turn, L stays at step 2 and no page is
    ///   put again.
    /// </remarks>
    [Fact]
    public void Band_ShareAcrossAnEdgeEveryFrame_PutsThePagesAgainOnce()
    {
        var table = Table(20, 1);
        var backend = new NullBackend { Images = new ResidencyCache((long)(10.2 * Page)) };
        using var renderer = new HeadlessRenderer(backend, 640, 360, _pool);
        renderer.Render(Spec(table, Points(0), Hidden(1)));
        Assert.Equal(1, Layer(renderer, 0).DrawnStep);
        for (var frame = 0; frame < 20; frame++)
        {
            renderer.Render(Spec(table, Points(0), frame % 2 == 0 ? Points(1) : Hidden(1)));
            Assert.Equal(2, Layer(renderer, 0).DrawnStep);
            Assert.Equal(20, backend.Images.Points.Rebuilt);
        }
    }

    /// <summary>
    /// The provisional mark stands only while a block in view holds fewer points than the layer's step (design §5.5.2 "暫定
    /// の印"): not while the layer draws a step under 1 that every page holds, and it goes in the frame every page holds the
    /// step again; a frame drawn after asks for no more.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 32 pages. A Points layer L of 4 pages and a Points layer M of 36, in an engine that does not wait.
    ///
    /// Steps:
    /// - Draw L as a density and M until a frame is not provisional, so that L's index is there when it first draws points;
    ///   then L and M, until a frame is not provisional. Then draw L with M as a density, one frame; then until a frame is not
    ///   provisional; then 30 frames more.
    ///
    /// Expected:
    /// - L and M draw at step 1, every page holding step 1, and the frame is not provisional, with a PointFraction of 0.5. The first frame of L alone
    ///   draws step 0 from pages of step 1: provisional, its runs of 32,768 points. Once its 4 pages are put again, the
    ///   frame is not provisional, L draws 4 runs of 65,536 points, and PointFraction is 1. The 30 frames stay so, and no
    ///   page is put again.
    /// </remarks>
    [Fact]
    public void Provisional_OnlyWhileABlockInViewHoldsFewerPoints()
    {
        var table = Table(4, 36);
        var backend = new NullBackend { Images = new ResidencyCache(32 * Page) };
        using var engine = new PlotEngine(backend, 640, 360, 1, _pool);
        engine.SetPlot(Spec(table, Hidden(0), Points(1)));
        Settle(engine, backend);
        engine.SetPlot(Spec(table, Points(0), Points(1)));
        Settle(engine, backend);
        Assert.All(backend.LastList!.ResidentRuns.ToArray(), run => Assert.Equal(1, backend.Images.Points.StepOf(run.Slot)));
        Assert.Equal((1, 1, 0.5), (Layer(engine, 0).DrawnStep, Layer(engine, 1).DrawnStep, engine.PointFraction));

        engine.SetPlot(Spec(table, Points(0), Hidden(1)));
        Draw(engine, backend);
        Assert.True(engine.IsProvisional);
        Assert.Equal(0, Layer(engine, 0).DrawnStep);
        Assert.All(backend.LastList!.ResidentRuns.ToArray(), run => Assert.Equal(PointPages.PagePoints / 2, run.Count));

        // The hit test answers at the layer's step while its pages hold fewer points: an answer of a point (M, a density,
        // answers with a bin) is provisional with the frame (PR #683's review).
        var hits = new Interaction.SeriesHit[2];
        var cursor = engine.ViewToPixel(new PanelId(0, 0), ViewRange.FromValues(50, 50), ViewRange.FromValues(50, 50));
        var found = hits[..engine.HitTest(cursor, 20, HitMode.XY, hits)];
        var points = found.ToArray().Where(hit => hit.Row >= 0).ToArray();
        Assert.NotEmpty(points);
        Assert.All(points, hit => Assert.True(hit.Provisional));
        Settle(engine, backend);
        Assert.All(backend.LastList!.ResidentRuns.ToArray(), run => Assert.Equal(PointPages.PagePoints, run.Count));
        Assert.Equal((4, 1.0), (backend.Images.Points.Rebuilt, engine.PointFraction));
        for (var frame = 0; frame < 30; frame++)
        {
            Draw(engine, backend);
            Assert.False(engine.IsProvisional);
        }

        Assert.Equal(4, backend.Images.Points.Rebuilt);
    }

    /// <summary>A render that waits waits for the pages put again too, and draws the layer's step (design §5.5.2 "送り直し": "ヘッドレスの `Render` は、送り直しも待つ").</summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 32 pages. A Points layer L of 4 pages and a Points layer M of 36.
    ///
    /// Steps:
    /// - Render L and M headless; render L with M as a density.
    ///
    /// Expected:
    /// - After the second render, L's 4 pages hold step 0, and the list draws them whole: 4 runs of 65,536 points.
    /// </remarks>
    [Fact]
    public void Headless_WaitsForThePagesPutAgain()
    {
        var table = Table(4, 36);
        var backend = new NullBackend { Images = new ResidencyCache(32 * Page) };
        using var renderer = new HeadlessRenderer(backend, 640, 360, _pool);
        renderer.Render(Spec(table, Points(0), Points(1)));
        Assert.Equal(1, Layer(renderer, 0).DrawnStep);

        renderer.Render(Spec(table, Points(0), Hidden(1)));
        var runs = renderer.Plan!.List.ResidentRuns.ToArray();
        Assert.Equal(4, runs.Length);
        Assert.All(runs, run => Assert.Equal((0, PointPages.PagePoints), (backend.Images.Points.StepOf(run.Slot), run.Count)));
        Assert.Equal(1.0, renderer.PointFraction);
    }

    /// <summary>
    /// PointFraction is the least step the last render drew of every plot's Points layers (design §5.5.2 "`Points` と予算",
    /// Issue #674): a figure's plots that share a step band may hold different steps, and the least is read.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 12 pages. Points layers of 10, 4, and 1 page.
    ///
    /// Steps:
    /// - Render headless the figure of the plots of the layers of 10 and 4 pages; then of 10 and 1; then the plot of the
    ///   layer of 1 page alone.
    ///
    /// Expected:
    /// - The first share is 12/14: both plots draw at step 1, and PointFraction is 0.5. The second is 12/11: the layer of
    ///   10 pages stays at step 1 (0.8 times the share does not reach 1), the new layer of 1 page draws at step 0; the plots
    ///   read 0.5 and 1, and PointFraction is the least, 0.5. The plot alone reads 1.
    /// </remarks>
    [Fact]
    public void PointFraction_IsTheLeastStepOfThePlots()
    {
        var table = Table(10, 4, 1);
        var backend = new NullBackend { Images = new ResidencyCache(12 * Page) };
        using var renderer = new HeadlessRenderer(backend, 640, 360, _pool);
        Assert.Equal(1.0, renderer.PointFraction);
        var big = Spec(table, Points(0));
        renderer.Render(Figure.HConcat(big, Spec(table, Points(1))));
        Assert.Equal(0.5, renderer.PointFraction);

        renderer.Render(Figure.HConcat(big, Spec(table, Points(2))));
        var plans = renderer.Figure!.Plans;
        Assert.Equal((0.5, 1.0, 0.5), (plans[0].PointFraction, plans[1].PointFraction, renderer.PointFraction));

        renderer.Render(Spec(table, Points(2)));
        Assert.Equal(1.0, renderer.PointFraction);
    }

    /// <summary>
    /// An engine's PointFraction is its own plot's (design §5.5.2 "`Points` と予算", Issue #674): 1 before its first frame,
    /// and 1 for an engine on the same backend whose plot draws no Points layer on the index path.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A budget of 7 pages, on one null backend. Engine A: a Points layer of 9 pages. Engine B: a Points layer of 1,000
    ///   points, on the CPU path.
    ///
    /// Steps:
    /// - Read both values; draw A until it is not provisional, drawing B after it each time.
    ///
    /// Expected:
    /// - Both 1 at first. Then A draws at step 1 (share 7/9) and reads 0.5; B reads 1.
    /// </remarks>
    [Fact]
    public void PointFraction_OfAnEngine_IsItsPlots()
    {
        var table = Table(9);
        var backend = new NullBackend { Images = new ResidencyCache(7 * Page) };
        using var a = new PlotEngine(backend, 640, 360, 1, _pool);
        using var b = new PlotEngine(backend, 640, 360, 1, _pool);
        var (x, y) = (
            Column.Wrap(Enumerable.Range(0, 1_000).Select(i => (double)(i % 100)).ToArray()),
            Column.Wrap(Enumerable.Range(0, 1_000).Select(i => (double)(i / 10)).ToArray())
        );
        _columns.Add(x);
        _columns.Add(y);
        var small = DataTable.Create().Add("x", x).Add("y", y).Build();
        Assert.Equal((1.0, 1.0), (a.PointFraction, b.PointFraction));
        a.SetPlot(Spec(table, Points(0)));
        b.SetPlot(
            GeomTesting.Spec(
                small,
                new PointLayerSpec
                {
                    X = small.Col<double>("x"),
                    Y = small.Col<double>("y"),
                    Size = 1,
                }
            )
        );
        var clock = Stopwatch.StartNew();
        while (
            a.Plan is not { Panels: [{ Layers: [IndexedPointPlan part, ..] }, ..] }
            || a.IsProvisional
            || part.DrawnStep != 1
            || !part.ScannedFull(backend.Images.Stage)
        )
        {
            Assert.True(clock.Elapsed < Watchdog, "A did not settle in 60 s.");
            Draw(a, backend);
            Draw(b, backend);
        }

        Assert.Equal((0.5, 1.0), (a.PointFraction, b.PointFraction));
    }

    private static IndexedPointPlan Layer(HeadlessRenderer renderer, int layer) => (IndexedPointPlan)renderer.Plan!.Panels[0].Layers[layer];

    private static IndexedPointPlan Layer(PlotEngine engine, int layer) => (IndexedPointPlan)engine.Plan!.Panels[0].Layers[layer];

    /// <summary>Draws a frame of an engine: the uploads before counted as sent, and the reads it asked for waited for.</summary>
    private static void Draw(PlotEngine engine, NullBackend backend)
    {
        backend.Images.Sent();
        engine.RenderFrame();
        _ = backend.Images.Points.AwaitReads();
    }

    /// <summary>Draws an engine until its layers have scanned their full snapshots and a frame is not provisional.</summary>
    private static void Settle(PlotEngine engine, NullBackend backend)
    {
        var clock = Stopwatch.StartNew();
        Draw(engine, backend);
        while (
            engine.IsProvisional || !engine.Plan!.Panels[0].Layers.All(l => l is not IndexedPointPlan part || part.ScannedFull(backend.Images.Stage))
        )
        {
            Assert.True(clock.Elapsed < Watchdog, "The engine did not settle in 60 s.");
            Draw(engine, backend);
        }
    }

    private PointLayerSpec Auto(int layer) => Points(layer) with { Draw = PointDraw.Auto };

    private PointLayerSpec Hidden(int layer) => Points(layer) with { Draw = PointDraw.Density };

    private PointLayerSpec Points(int layer) =>
        new()
        {
            X = _table!.Col<double>($"x{layer}"),
            Y = _table.Col<double>($"y{layer}"),
            Size = 1,
            Draw = PointDraw.Points,
        };

    private static PlotSpec Spec(DataTable table, params LayerSpec[] layers) => GeomTesting.Spec(table, layers);

    private HeadlessRenderer Render(int pages, PlotSpec spec)
    {
        var renderer = new HeadlessRenderer(new NullBackend { Images = new ResidencyCache(pages * Page) }, 640, 360, _pool);
        renderer.Render(spec);
        return renderer;
    }

    /// <summary>Returns a table of a pair of columns (x, y) a layer, each of whole pages of seeded uniform points over [0, 100]², and NaN past them.</summary>
    private DataTable Table(params int[] pages)
    {
        var builder = DataTable.Create();
        var rows = pages.Max() * PointPages.PagePoints;
        for (var layer = 0; layer < pages.Length; layer++)
        {
            var random = new Random(740 + layer);
            var count = pages[layer] * PointPages.PagePoints;
            var (xs, ys) = (new double[rows], new double[rows]);
            for (var i = 0; i < rows; i++)
            {
                (xs[i], ys[i]) = i < count ? (random.NextDouble() * 100, random.NextDouble() * 100) : (double.NaN, double.NaN);
            }

            var (x, y) = (Column.Wrap(xs), Column.Wrap(ys));
            _columns.Add(x);
            _columns.Add(y);
            builder = builder.Add($"x{layer}", x).Add($"y{layer}", y);
        }

        _table = builder.Build();
        return _table;
    }
}
