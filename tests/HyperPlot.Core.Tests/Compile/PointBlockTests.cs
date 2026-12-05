using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;
using static HyperPlot.Tests.GeomTesting;

namespace HyperPlot.Tests;

/// <summary>
/// The blocks of a point layer's pages and the blocks in view (design §5.5.2 "行 R3b2 の重なりと予算", §10 R3b2 row
/// "ブロック（Core）" and "見えるブロック（Core、偽のバックエンド）").
/// </summary>
[Collection("Large data")]
public sealed class PointBlockTests
{
    // A marker's radius in physical pixels, the half of the default 6 at a scale of 1; and its reach, the vertex shader's
    // box: the radius and half a pixel (design §5.5.2 "ページ").
    private const double Radius = 3;
    private const double Reach = Radius + 0.5;

    private static readonly PanelId Panel = new(0, 0);

    /// <summary>
    /// Parts of the same rows have the blocks the rule by their number gave (design §5.5.2 "ブロック" "値の例"): a share of
    /// 1/p of the panel's rows is 32,768 ÷ p rounded up to a power of two, from 512 to 32,768, a share of exactly 1/4 not
    /// rounded up. A page holds each block's points in steps of 104,729 through the copy's order, each once; no block
    /// crosses a page, and a page's last block holds the rest.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - <paramref name="parts"/> × ⌈150,000 ÷ <paramref name="parts"/>⌉ seeded points over [0, 100]², colored by a category
    ///   of <paramref name="parts"/> names that take turns row by row (no color for one part): every part has the same
    ///   rows, more points than a block, and a page that ends in a shorter block.
    /// - An engine that waits for its indexes and for the workers' reads of the pages, on the null backend, which keeps
    ///   what each draw sent by slot.
    ///
    /// Steps:
    /// - Render the whole view. For every page of every part's snapshot, request the page with <paramref name="block"/>
    ///   and take what the frame sent for its slot; read the same part of the copy with ReadBlock.
    /// - Request a page of the first part with half and with twice the block, wait for the reads, and request them again.
    ///
    /// Expected:
    /// - Every request with <paramref name="block"/> finds its page on the GPU and stages none: the layer asked for the
    ///   pages with that block.
    /// - Point k of each block of a sent page is point k × 104,729 modulo the block's count of the same block of the copy,
    ///   and the steps take each point of the block once; the last block of a page has the page's rest.
    /// - Each part has a page of more points than the block. Half and twice the block each take a read and then a slot of
    ///   their own.
    /// </remarks>
    /// <param name="parts">The parts of the layer.</param>
    /// <param name="block">The points of a block the design gives for parts of the same rows.</param>
    [Theory]
    [InlineData(1, 32_768)]
    [InlineData(2, 16_384)]
    [InlineData(3, 16_384)]
    [InlineData(4, 8_192)]
    [InlineData(6, 8_192)]
    [InlineData(7, 8_192)]
    [InlineData(8, 4_096)]
    [InlineData(15, 4_096)]
    [InlineData(16, 2_048)]
    [InlineData(63, 1_024)]
    [InlineData(64, 512)]
    public void Blocks_PartsOfTheSameRows_FollowTheirNumber(int parts, int block)
    {
        var count = parts * ((150_000 + parts - 1) / parts);
        using var data = new Data(count, seed: 41, parts);
        AssertPagesOfBlocks(data, [.. Enumerable.Repeat(block, parts)], count);
    }

    /// <summary>
    /// Each part's block follows from its own share of the panel's rows, not from the number of parts (design §5.5.2
    /// "ブロック", Issue #625): 9 tenths and 2 % each, a share just above 1/8, and shares above and below 1/4. The same
    /// part's block keys the pages the layer asks for and the order the pages hold.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Seeded points over [0, 100]², colored by a category whose names take runs of the case's rows: 900,000 and five of
    ///   20,000 (Issue #624's shares, 0.9 and 0.02); 150,000, 150,000, 100,000, and 100,000 (10 rows split 3, 3, 2, and 2);
    ///   126,000 and seven of 124,858 or 124,857 (12.6 % and about 12.486 %, the 8 parts of design §9's remeasurement).
    ///   By the number of parts every part would have 8,192, 8,192, and 4,096.
    /// - An engine that waits for its indexes and for the workers' reads of the pages, on the null backend, which keeps
    ///   what each draw sent by slot.
    ///
    /// Steps:
    /// - Render the whole view. For every page of every part's snapshot, request the page with the part's block of the
    ///   case and take what the frame sent for its slot; read the same part of the copy with ReadBlock.
    /// - Request a page of the first part with half and with twice its block, wait for the reads, and request them again.
    ///
    /// Expected:
    /// - The blocks of the case: 32,768 for the part of 0.9 (29,491.2 rounded up) and 1,024 for those of 0.02 (655.36);
    ///   16,384 for the parts of 0.3 (9,830.4) and 8,192 for those of 0.2 (6,553.6); 8,192 for the part of 0.126
    ///   (4,128.8) and 4,096 for the others (4,091.3). Every request with them finds its page on the GPU and stages none.
    /// - Point k of each block of a sent page is point k × 104,729 modulo the block's count of the same block of the copy,
    ///   each point once; the last block of a page has the page's rest.
    /// - Each part has a page of more points than its block. Half and twice the first part's block each take a read and
    ///   then a slot of their own.
    /// </remarks>
    /// <param name="rows">The rows of each part.</param>
    /// <param name="blocks">The points of a block of each part by the design's formula.</param>
    [Theory]
    [InlineData(new[] { 900_000, 20_000, 20_000, 20_000, 20_000, 20_000 }, new[] { 32_768, 1_024, 1_024, 1_024, 1_024, 1_024 })]
    [InlineData(new[] { 150_000, 150_000, 100_000, 100_000 }, new[] { 16_384, 16_384, 8_192, 8_192 })]
    [InlineData(
        new[] { 126_000, 124_858, 124_858, 124_858, 124_857, 124_857, 124_857, 124_857 },
        new[] { 8_192, 4_096, 4_096, 4_096, 4_096, 4_096, 4_096, 4_096 }
    )]
    public void Blocks_FollowEachPartsShareOfThePanelsRows(int[] rows, int[] blocks)
    {
        using var data = new Data(seed: 53, partRows: rows, panelRows: null);
        AssertPagesOfBlocks(data, blocks, rows.Sum());
    }

    /// <summary>
    /// The formula of a part's block, in its integer form (design §5.5.2 "ブロック" "整数の形"): the first of 512, 1,024, …,
    /// 32,768 whose product with the panel's rows is at least 32,768 times the part's rows. A share of exactly 1/2^k is not
    /// rounded up, one just above it is; a share of 1/64 or less is 512, whatever the number of parts; a part of no row, and
    /// a panel of no row, is 512 and throws nothing; a part of 2^47 rows alone is 32,768, its products within a long.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - None.
    ///
    /// Steps:
    /// - Ask for the block of a part of the case's rows in a panel of the case's rows.
    ///
    /// Expected:
    /// - The block of the case, computed by hand from 32,768 × rows ÷ panel rows rounded up to a power of two, 512 to
    ///   32,768: 1 of 4 is 8,192 (exactly); 3 of 10 is 16,384 (9,830.4) and 2 of 10 is 8,192 (6,553.6); 126 of 1,000 is
    ///   8,192 (4,128.8) and 125 of 1,000 is 4,096 (exactly); 9 of 10 is 32,768; 2 of 100 is 1,024 (655.36); 1 of 63 is
    ///   1,024 (520.1); 1 of 64, 65, 128, and 100,000 is 512; 0 of 10 and 0 of 0 are 512; 1 of 1 and 2^47 of 2^47 are
    ///   32,768.
    /// </remarks>
    /// <param name="rows">The part's rows.</param>
    /// <param name="panelRows">The rows of the parts in the panel.</param>
    /// <param name="block">The block the design gives.</param>
    [Theory]
    [InlineData(1L, 4L, 8_192)]
    [InlineData(3L, 10L, 16_384)]
    [InlineData(2L, 10L, 8_192)]
    [InlineData(126L, 1_000L, 8_192)]
    [InlineData(125L, 1_000L, 4_096)]
    [InlineData(9L, 10L, 32_768)]
    [InlineData(2L, 100L, 1_024)]
    [InlineData(1L, 63L, 1_024)]
    [InlineData(1L, 64L, 512)]
    [InlineData(1L, 65L, 512)]
    [InlineData(1L, 128L, 512)]
    [InlineData(1L, 100_000L, 512)]
    [InlineData(0L, 10L, 512)]
    [InlineData(0L, 0L, 512)]
    [InlineData(1L, 1L, 32_768)]
    [InlineData(140_737_488_355_328L, 140_737_488_355_328L, 32_768)]
    public void BlockPoints_OfAShare_IsTheFirstPowerOfTwoThatCoversIt(long rows, long panelRows, int block)
    {
        Assert.Equal(block, PointPages.BlockPoints(rows, panelRows));
    }

    /// <summary>
    /// The rows that set a part's share are its panel's (design §5.5.2 "部分の行", Issue #625's third decision 1): a facet's
    /// other panels are not among them, so a layer of 8 categories has blocks of 4,096 points in 6 panels as in one.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 480,000 seeded points over [0, 100]², colored by a category of 8 names (row modulo 8) and wrapped by a category of
    ///   6 names (row / 8 modulo 6): 48 parts of 10,000 points, two whole blocks of 4,096 and a block of 1,808 each. With
    ///   the layer's rows as the whole, each part's share would be 1/48 and its block 1,024.
    /// - An engine that waits for its indexes and for the workers' reads of the pages, on the null backend, which keeps
    ///   what each draw sent by slot.
    ///
    /// Steps:
    /// - Render the whole view with the facet. For every page of every part of every panel, request the page with a block
    ///   of 4,096 and take what the frame sent for its slot.
    ///
    /// Expected:
    /// - 48 pages sent, 6 panels of 8 parts. Every request finds its page on the GPU and stages none, and every sent page
    ///   is in steps within blocks of 4,096.
    /// </remarks>
    [Fact]
    public void Blocks_FacetPanels_AreNotCountedInTheShare()
    {
        const int Count = 480_000;
        const int Block = 4_096;
        using var data = new Data(Count, seed: 43, parts: 8, panels: 6);
        var backend = new NullBackend();
        var sent = Capture(backend);
        using var engine = new PlotEngine(backend, 960, 640) { WaitsForIndexes = true };
        engine.SetPlot(data.Spec());
        engine.RenderFrame();
        Assert.False(engine.IsProvisional);

        var pages = backend.Images.Points;
        Assert.Equal(48, backend.PagesSent);
        Assert.Equal(6, engine.Plan!.Panels.Count);
        foreach (var panel in engine.Plan.Panels)
        {
            var plans = Parts(panel);
            Assert.Equal(8, plans.Length);
            foreach (var plan in plans)
            {
                var snapshot = plan.SpatialIndex!.Acquire();
                try
                {
                    Assert.Equal(10_000, snapshot.PointCount);
                    var slot = pages.Request(snapshot, 0, Block);
                    Assert.True(slot >= 0);
                    Assert.Equal(0, pages.Uploads.Length);
                    AssertInSteps(snapshot, 0, Block, sent[slot]);
                }
                finally
                {
                    snapshot.Release();
                }
            }
        }
    }

    /// <summary>
    /// A facet's panel of one part has the whole block, 32,768 points, however its rows compare with the other panels'
    /// (design §5.5.2 "部分の行", Issue #625's third decision 1): the part is all of its panel's rows.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 210,000 seeded points over [0, 100]², not split by a color, wrapped by a category whose names take runs of
    ///   10,000, 20,000, 30,000, 40,000, 50,000, and 60,000 rows: 6 panels of one part each. With the layer's rows as the
    ///   whole, the parts' blocks would be 2,048, 4,096, 8,192, 8,192, 8,192, and 16,384.
    /// - An engine that waits for its indexes and for the workers' reads of the pages, on the null backend, which keeps
    ///   what each draw sent by slot.
    ///
    /// Steps:
    /// - Render the whole view with the facet. For each panel's part, request its page with a block of 32,768 and take
    ///   what the frame sent for its slot.
    ///
    /// Expected:
    /// - 6 pages sent, 6 panels of one part, of the panels' rows. Every request finds its page on the GPU and stages none,
    ///   and every sent page is in steps within blocks of 32,768.
    /// </remarks>
    [Fact]
    public void Blocks_FacetPanelsOfOnePart_HaveTheWholeBlock()
    {
        const int Block = PointPages.MaxBlockPoints;
        int[] rows = [10_000, 20_000, 30_000, 40_000, 50_000, 60_000];
        using var data = new Data(seed: 67, partRows: null, panelRows: rows);
        var backend = new NullBackend();
        var sent = Capture(backend);
        using var engine = new PlotEngine(backend, 960, 640) { WaitsForIndexes = true };
        engine.SetPlot(data.Spec());
        engine.RenderFrame();
        Assert.False(engine.IsProvisional);

        var pages = backend.Images.Points;
        Assert.Equal(6, backend.PagesSent);
        Assert.Equal(6, engine.Plan!.Panels.Count);
        var counts = new List<long>();
        foreach (var panel in engine.Plan.Panels)
        {
            var plan = Assert.Single(Parts(panel));
            var snapshot = plan.SpatialIndex!.Acquire();
            try
            {
                counts.Add(snapshot.PointCount);
                var slot = pages.Request(snapshot, 0, Block);
                Assert.True(slot >= 0, $"The panel of {snapshot.PointCount} points did not ask for its page with a block of {Block}.");
                Assert.Equal(0, pages.Uploads.Length);
                AssertInSteps(snapshot, 0, Block, sent[slot]);
            }
            finally
            {
                snapshot.Release();
            }
        }

        Assert.Equal(rows.Select(r => (long)r).Order(), counts.Order());
    }

    /// <summary>
    /// A part's rows count those whose x or y is not finite (design §5.5.2 "部分の行"): a layer of four categories of the
    /// same rows, one with half or all of its rows NaN, has the blocks of four parts of a quarter each, 8,192 points; with
    /// the NaN rows left out, the other three would have 16,384.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 150,000 seeded points over [0, 100]², colored by a category of 4 names that take turns row by row; the x of every
    ///   row of the fourth name is NaN, or of every other such row (the case's <paramref name="nanEvery"/>). The other
    ///   parts hold 37,500 points each, more than two blocks of either size; the fourth 18,750 or none.
    /// - An engine that waits for its indexes and for the workers' reads of the pages, on the null backend, which keeps
    ///   what each draw sent by slot.
    ///
    /// Steps:
    /// - Render the whole view. For the page of each part that holds points, request the page with a block of 8,192.
    ///
    /// Expected:
    /// - 4 or 3 pages sent; the layer has 4 parts, the fourth of 18,750 points or of none. Every request finds its page on
    ///   the GPU and stages none, and each sent page is in steps within blocks of 8,192.
    /// </remarks>
    /// <param name="nanEvery">1 for every row of the fourth name NaN, 2 for every other one.</param>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Blocks_RowsThatAreNotFinite_AreCounted(int nanEvery)
    {
        const int Count = 150_000;
        const int Block = 8_192;
        var random = new Random(61);
        using var xs = Column.Wrap(
            Enumerable.Range(0, Count).Select(i => i % 4 == 3 && (i / 4) % nanEvery == 0 ? double.NaN : random.NextDouble() * 100).ToArray()
        );
        using var ys = Column.Wrap(Enumerable.Range(0, Count).Select(_ => random.NextDouble() * 100).ToArray());
        var table = DataTable
            .Create()
            .Add("x", xs)
            .Add("y", ys)
            .Add("c", Column.Categorical(Enumerable.Range(0, Count).Select(i => (string?)$"k{i % 4}").ToArray()))
            .Build();
        var point = new PointLayerSpec
        {
            X = table.Col<double>("x"),
            Y = table.Col<double>("y"),
            ColorBy = table.Cat("c").ToColumnRef(),
        };
        var backend = new NullBackend();
        var sent = Capture(backend);
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(GeomTesting.Spec(table, point) with { ScaleColor = Scale.Ordinal() });
        engine.RenderFrame();

        var pages = backend.Images.Points;
        Assert.Equal(nanEvery == 1 ? 3 : 4, backend.PagesSent);
        var plans = Parts(engine.Plan!.Panels[0]);
        Assert.Equal(4, plans.Length);
        var counts = new List<long>();
        foreach (var plan in plans)
        {
            var snapshot = plan.SpatialIndex!.Acquire();
            try
            {
                counts.Add(snapshot.PointCount);
                if (snapshot.PointCount == 0)
                {
                    continue;
                }

                var slot = pages.Request(snapshot, 0, Block);
                Assert.True(slot >= 0);
                Assert.Equal(0, pages.Uploads.Length);
                AssertInSteps(snapshot, 0, Block, sent[slot]);
            }
            finally
            {
                snapshot.Release();
            }
        }

        Assert.Equal([37_500L, 37_500L, 37_500L, nanEvery == 1 ? 0L : 18_750L], counts);
    }

    /// <summary>
    /// A recording draws the blocks in view only: the points of the cells that reach into the view, widened to the blocks'
    /// ends, the blocks that follow one another in a page as one run and the others as runs of their own. The whole view is
    /// one run a page. Zooming and panning change the runs and not the blocks: no page is read again.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - <paramref name="count"/> seeded points over [0, 100]² in <paramref name="parts"/> parts (blocks of
    ///   <paramref name="block"/> points), in an engine that waits for its indexes and for the workers' reads of the pages,
    ///   on the null backend.
    ///
    /// Steps:
    /// - Render the whole view, and say that its pages were sent. Then render each of five views: a tall strip at the left,
    ///   a small square off the middle, the strip moved right by 7, a wide strip at the bottom, and the middle half.
    /// - For each view, mark every block that holds a point of a resident cell whose box reaches into the view widened by
    ///   a marker's reach on each side (3.5 physical pixels, from the engine's pixels of the view; the ends included), and
    ///   join the marked blocks that follow one another in a page. Apart from the cells, read every point's value and mark
    ///   the blocks of the points whose center lies within the view widened by the marker's radius (3 pixels).
    /// - Render the first view again with the cache drawing whole pages.
    ///
    /// Expected:
    /// - The whole view records one run a page, from 0, of the page's points.
    /// - Each view records exactly the joined blocks, as (part, page, first, count), and sends no page. Every block of a
    ///   point within the radius is in a run, each run is whole blocks of one page, and no two runs of a page touch.
    /// - Over the views, some run begins after its page's first block, and each view draws fewer points than the whole
    ///   view. Some page of the 8 parts (16 blocks a page) has two runs or more; no page of the one part (2 blocks) has.
    /// - With whole pages: one run, from 0 and of the page's points, for each page that has a run without.
    /// </remarks>
    /// <param name="parts">The parts of the layer.</param>
    /// <param name="block">The points of a block of the layer.</param>
    /// <param name="count">The points of the layer.</param>
    [Theory]
    [InlineData(1, 32_768, 600_000)]
    [InlineData(8, 4_096, 2_400_000)]
    public void Recording_DrawsTheBlocksInView(int parts, int block, int count)
    {
        using var data = new Data(count, seed: 47, parts);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(data.Spec());
        engine.RenderFrame();
        var pages = backend.Images.Points;
        using var layer = new Layer(engine, backend.Images, block);

        var whole = layer.Runs(backend.LastList!);
        Assert.Equal(layer.Expected(engine, 0, 100, 0, 100, clampX: false, wholePages: false), whole);
        Assert.Equal(pages.PagesInUse, whole.Length);
        Assert.All(whole, run => Assert.Equal((0, layer.PointsOf(run.Part, run.Page)), (run.First, run.Count)));
        Assert.Equal(count, whole.Sum(r => r.Count));

        (double X0, double X1, double Y0, double Y1)[] views =
        [
            (1.3, 9.7, 2.1, 41.3),
            (61.7, 63.1, 30.2, 31.9),
            (8.3, 16.7, 2.1, 41.3),
            (3.3, 88.1, 4.9, 7.7),
            (26.1, 73.7, 27.3, 72.9),
        ];
        var (split, late) = (false, false);
        var first = Array.Empty<Run>();
        foreach (var (x0, x1, y0, y1) in views)
        {
            backend.Images.Sent();
            engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(x0, x1), ViewRange.FromValues(y0, y1)));
            engine.RenderFrame();
            var runs = layer.Runs(backend.LastList!);
            Assert.Equal(layer.Expected(engine, x0, x1, y0, y1, clampX: false, wholePages: false), runs);
            Assert.NotEmpty(layer.AssertDrawsTheNeeded(engine, data, runs, (x0, x1, y0, y1)));
            Assert.Equal(0, backend.PagesInDraw);
            Assert.InRange(runs.Sum(r => r.Count), 1, count - 1);
            split |= runs.GroupBy(r => (r.Part, r.Page)).Any(g => g.Count() > 1);
            late |= runs.Any(r => r.First > 0);
            first = first.Length == 0 ? runs : first;
        }

        // A page of two blocks cannot hold two runs: only the split layer's pages, of 16 blocks, can.
        Assert.True(late);
        Assert.Equal(parts > 1, split);

        var (wx0, wx1, wy0, wy1) = views[0];
        pages.DrawsWholePages = true;
        backend.Images.Sent();
        engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(wx0, wx1), ViewRange.FromValues(wy0, wy1)));
        engine.RenderFrame();
        var drawnWhole = layer.Runs(backend.LastList!);
        Assert.Equal(layer.Expected(engine, wx0, wx1, wy0, wy1, clampX: false, wholePages: true), drawnWhole);
        Assert.Equal(first.Select(r => (r.Part, r.Page)).Distinct(), drawnWhole.Select(r => (r.Part, r.Page)));
        Assert.All(drawnWhole, run => Assert.Equal((0, layer.PointsOf(run.Part, run.Page)), (run.First, run.Count)));
        Assert.True(drawnWhole.Sum(r => r.Count) > first.Sum(r => r.Count));
    }

    /// <summary>
    /// A layer of parts of uneven rows records each part's blocks in view by the part's own block (design §5.5.2 "ブロック",
    /// "見えるブロックだけを描く"): the runs of the part of 9 tenths of the rows lie on multiples of 32,768, those of the
    /// parts of 2 % each on multiples of 1,024, and every page is asked for with its part's block. Zooming and panning
    /// change the runs and not the blocks: no page is read again.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 2,000,000 seeded points over [0, 100]², colored by a category whose names take runs of 1,800,000 and five of
    ///   40,000 rows (Issue #624's shares, 0.9 and 0.02): a small part holds more than a cell's 32,768 points, so its cells
    ///   split and a view can take some of its blocks and not others. In an engine that waits for its indexes and for the workers' reads of the pages, on the
    ///   null backend.
    ///
    /// Steps:
    /// - Render the whole view, and request every page of each part with its block (32,768 for the first part, 1,024 for
    ///   the others). Then render each of five views: a tall strip at the left, a small square off the middle, the strip
    ///   moved right by 7, a wide strip at the bottom, and the middle half.
    /// - For each view, mark every block of each part, at the part's block, that holds a point of a resident cell whose box
    ///   reaches into the view widened by a marker's reach, and join the marked blocks that follow one another in a page.
    ///   Mark them again at the 8,192 points the number of parts gave every part. Apart from the cells, mark the blocks of
    ///   the points whose center lies within the view widened by the marker's radius.
    ///
    /// Expected:
    /// - Every page of each part is on the GPU with its part's block after the whole view.
    /// - Each view records exactly the joined blocks at each part's block, and sends no page. Every block of a point within
    ///   the radius is in a run; each run begins at a multiple of its part's block and ends at one or at its page's end.
    /// - Over the views, the runs at 8,192 differ from the recorded ones for the first part and for the other parts.
    /// </remarks>
    [Fact]
    public void Recording_UnevenParts_DrawsEachPartsOwnBlocksInView()
    {
        int[] rows = [1_800_000, 40_000, 40_000, 40_000, 40_000, 40_000];
        int[] blocks = [32_768, 1_024, 1_024, 1_024, 1_024, 1_024];
        int[] byNumber = [.. Enumerable.Repeat(8_192, rows.Length)];
        using var data = new Data(seed: 71, partRows: rows, panelRows: null);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(data.Spec());
        engine.RenderFrame();
        using var layer = new Layer(engine, backend.Images, blocks);

        (double X0, double X1, double Y0, double Y1)[] views =
        [
            (1.3, 9.7, 2.1, 41.3),
            (61.7, 63.1, 30.2, 31.9),
            (8.3, 16.7, 2.1, 41.3),
            (3.3, 88.1, 4.9, 7.7),
            (26.1, 73.7, 27.3, 72.9),
        ];
        var (big, small) = (false, false);
        foreach (var (x0, x1, y0, y1) in views)
        {
            backend.Images.Sent();
            engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(x0, x1), ViewRange.FromValues(y0, y1)));
            engine.RenderFrame();
            var runs = layer.Runs(backend.LastList!);
            Assert.Equal(layer.Expected(engine, x0, x1, y0, y1, clampX: false, wholePages: false), runs);
            Assert.NotEmpty(layer.AssertDrawsTheNeeded(engine, data, runs, (x0, x1, y0, y1)));
            Assert.Equal(0, backend.PagesInDraw);
            var other = layer.Expected(engine, x0, x1, y0, y1, clampX: false, wholePages: false, blocks: byNumber);
            big |= !other.Where(r => r.Part == 0).SequenceEqual(runs.Where(r => r.Part == 0));
            small |= !other.Where(r => r.Part > 0).SequenceEqual(runs.Where(r => r.Part > 0));
        }

        Assert.True(big, "No view tells the first part's blocks of 32,768 from blocks of 8,192.");
        Assert.True(small, "No view tells the small parts' blocks of 1,024 from blocks of 8,192.");
    }

    /// <summary>
    /// On an axis that clamps, the blocks of the cells outside the view on that axis are drawn too: their points are drawn
    /// at the view's end. The other axis still chooses the blocks.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 600,000 seeded points over [0, 100]² in one part, in an engine that waits for its indexes, on the null backend
    ///   with no frame budget. On the axis that clamps (<paramref name="clampsX"/> for x, else y) the domain is [200, 300],
    ///   past every point; on the other axis it is [2.1, 31.3].
    ///
    /// Steps:
    /// - Render with a scale on that axis that does not clamp, and with one that does.
    ///
    /// Expected:
    /// - Without the clamp: no run. With it: exactly the joined blocks of the cells whose box on the other axis reaches into
    ///   [2.1, 31.3] widened by a marker's reach, whatever they hold on the clamped axis; every block of a point within the
    ///   radius of that range on the other axis is drawn; fewer points than the layer has, and more than none.
    /// </remarks>
    /// <param name="clampsX">Whether x clamps; y does otherwise.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Recording_ClampedAxis_DrawsTheBlocksOfTheCellsOutsideTheView(bool clampsX)
    {
        const int Count = 600_000;
        using var data = new Data(Count, seed: 53, parts: 1);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        var (far, near) = (Scale.Linear().WithDomain(200, 300), Scale.Linear().WithDomain(2.1, 31.3));
        var spec = clampsX ? data.Spec() with { ScaleX = far, ScaleY = near } : data.Spec() with { ScaleX = near, ScaleY = far };
        engine.SetPlot(spec);
        engine.RenderFrame();
        Assert.Equal(0, backend.LastList!.ResidentRuns.Length);

        backend.Images.Sent();
        engine.SetPlot(clampsX ? spec with { ScaleX = far with { Clamp = true } } : spec with { ScaleY = far with { Clamp = true } });
        engine.RenderFrame();
        using var layer = new Layer(engine, backend.Images, PointPages.MaxBlockPoints, resident: false);
        var runs = layer.Runs(backend.LastList!);
        var view = clampsX ? (200.0, 300.0, 2.1, 31.3) : (2.1, 31.3, 200.0, 300.0);
        Assert.Equal(layer.Expected(engine, view.Item1, view.Item2, view.Item3, view.Item4, clampsX, wholePages: false, clampY: !clampsX), runs);
        Assert.NotEmpty(layer.AssertDrawsTheNeeded(engine, data, runs, view, clampsX, clampY: !clampsX));
        Assert.InRange(runs.Sum(r => r.Count), 1, Count - 1);
    }

    /// <summary>
    /// A cell outside the view by less than a marker's reach is drawn (design §5.5.2 "ページ"): its markers whose centers lie
    /// just past the view's edge cover pixels inside it, as the CPU path draws them (Issue #583); the scan before the
    /// recording keeps it (design §5.5.2 "記録の前の走査").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 600,000 seeded points over [0, 100]² in one part, in an engine that waits for its indexes, on the null backend.
    ///   E is, on each axis, the cells' edge nearest the middle of their span that no cell crosses.
    /// - The view [Ex − 20.05, Ex − 0.05] × [Ey + 0.05, Ey + 20.05]: its right and lower edges lie 0.05 from E, under a
    ///   marker's radius (3 pixels, about 0.09 of x and 0.17 of y at 640 × 360).
    ///
    /// Steps:
    /// - Render the whole view, then the view at the edges.
    ///
    /// Expected:
    /// - The runs are the joined blocks of the cells within a marker's reach of the view; every block of a point within the
    ///   radius is drawn, and some of those blocks hold no point of a cell whose box reaches into the view itself, on each
    ///   of the two edges.
    /// - The cells the scan before the recording kept, whose blocks the recording draws, are exactly the cells within the
    ///   reach, computed by the test from the cells' boxes, in their order; some of them lie outside the view itself.
    /// </remarks>
    [Fact]
    public void Recording_CellPastTheEdgeByLessThanAMarker_DrawsItsBlocks()
    {
        const int Count = 600_000;
        using var data = new Data(Count, seed: 67, parts: 1);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(data.Spec());
        engine.RenderFrame();
        using var layer = new Layer(engine, backend.Images, PointPages.MaxBlockPoints);
        var snapshot = Parts(engine.Plan!.Panels[0])[0].SpatialIndex!.Acquire();
        var cells = snapshot.ResidentCells.ToArray();
        var ex = snapshot.XRange.Origin + Edge(cells, ofX: true);
        var ey = snapshot.YRange.Origin + Edge(cells, ofX: false);
        var view = (ex - 20.05, ex - 0.05, ey + 0.05, ey + 20.05);

        backend.Images.Sent();
        engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(view.Item1, view.Item2), ViewRange.FromValues(view.Item3, view.Item4)));
        engine.RenderFrame();
        var runs = layer.Runs(backend.LastList!);
        Assert.Equal(layer.Expected(engine, view.Item1, view.Item2, view.Item3, view.Item4, clampX: false, wholePages: false), runs);
        var needed = layer.AssertDrawsTheNeeded(engine, data, runs, view);

        // The cells the scan kept for the recording are the cells within a marker's reach of the view, which the runs above
        // are the blocks of; some lie past an edge by less than the reach, outside the view itself.
        var (x0, x1) = (view.Item1 - snapshot.XRange.Origin, view.Item2 - snapshot.XRange.Origin);
        var (y0, y1) = (view.Item3 - snapshot.YRange.Origin, view.Item4 - snapshot.YRange.Origin);
        var (unitsX, unitsY) = PixelsPerUnit(engine, view.Item1, view.Item2, view.Item3, view.Item4);
        var (reachX, reachY) = (Reach / unitsX, Reach / unitsY);
        bool Reaches(ResidentCell c, double marginX, double marginY) =>
            c.CornerX <= x1 + marginX && c.CornerX + c.ExtentX >= x0 - marginX && c.CornerY <= y1 + marginY && c.CornerY + c.ExtentY >= y0 - marginY;
        var withinReach = Enumerable.Range(0, cells.Length).Where(c => Reaches(cells[c], reachX, reachY)).ToArray();
        Assert.Equal(withinReach, Parts(engine.Plan!.Panels[0])[0].VisibleCells.ToArray());
        Assert.Contains(withinReach, c => !Reaches(cells[c], 0, 0));

        // The blocks of the cells whose box reaches into the view itself: the needed blocks past each edge are not all among them.
        var inside = new HashSet<long>();
        foreach (var cell in cells.Where(c => c.CornerX <= x1 && c.CornerX + c.ExtentX >= x0 && c.CornerY <= y1 && c.CornerY + c.ExtentY >= y0))
        {
            for (var b = cell.First / PointPages.MaxBlockPoints; b * PointPages.MaxBlockPoints < cell.First + cell.Count; b++)
            {
                _ = inside.Add(b);
            }
        }

        // A point past E within the radius of the view, in a block no cell in the view holds: only the reach draws it.
        var (perX, perY) = PixelsPerUnit(engine, view.Item1, view.Item2, view.Item3, view.Item4);
        var (radiusX, radiusY) = (Radius / perX, Radius / perY);
        var (xs, ys, rows) = (new double[Count], new double[Count], new long[Count]);
        snapshot.ReadPoints(0, xs, ys, rows);
        var (originX, originY) = (snapshot.XRange.Origin, snapshot.YRange.Origin);
        snapshot.Release();
        bool Past(int i, bool ofX)
        {
            var (x, y) = (originX + xs[i], originY + ys[i]);
            var near = x >= view.Item1 - radiusX && x <= view.Item2 + radiusX && y >= view.Item3 - radiusY && y <= view.Item4 + radiusY;
            return near && (ofX ? x > ex : y < ey) && !inside.Contains(i / PointPages.MaxBlockPoints);
        }

        var (pastX, pastY) = (Enumerable.Range(0, Count).Any(i => Past(i, true)), Enumerable.Range(0, Count).Any(i => Past(i, false)));
        Assert.True(pastX && pastY, $"A needed point past the right edge alone: {pastX}; past the lower edge alone: {pastY}.");
        Assert.NotEmpty(needed);
    }

    /// <summary>
    /// A run that would read past a page is refused when it is recorded: its first point and its count are not negative, and
    /// it ends within the 65,536 points of a page.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A list.
    ///
    /// Steps:
    /// - Record runs from 65,024 of 512 points, from 65,025 of 512, from −1, and of −1 points.
    ///
    /// Expected:
    /// - The first is recorded; the others throw ArgumentOutOfRangeException and are not.
    /// </remarks>
    [Fact]
    public void DrawResidentMarkers_RunPastAPage_Throws()
    {
        var list = new RenderList();
        var run = new ResidentMarkerRun(0, 65_024, 512, 0, 6, 0, default, false, default, default, default);
        list.DrawResidentMarkers(run);
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => list.DrawResidentMarkers(run with { First = 65_025 }));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => list.DrawResidentMarkers(run with { First = -1 }));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => list.DrawResidentMarkers(run with { Count = -1 }));
        Assert.Equal(1, list.ResidentRuns.Length);
    }

    /// <summary>
    /// A cell whose points lie in two pages is drawn as two runs, one to the end of the first page and one from the start of
    /// the second: a run does not cross a page.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 600,000 seeded points over [0, 100]² in one part (blocks of 32,768), in an engine that waits for its indexes, on
    ///   the null backend. A resident cell whose points begin in a page and end in the next.
    ///
    /// Steps:
    /// - Render the whole view, then a view of a hundredth of that cell's box on each axis around its middle.
    ///
    /// Expected:
    /// - The runs are the joined blocks of the cells within a marker's reach of the view. One run of the first page ends at
    ///   its last point, and one run of the next page begins at its first; every needed block is drawn.
    /// </remarks>
    [Fact]
    public void Recording_CellAcrossTwoPages_IsCutAtThePageEnd()
    {
        const int Count = 600_000;
        using var data = new Data(Count, seed: 71, parts: 1);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(data.Spec());
        engine.RenderFrame();
        using var layer = new Layer(engine, backend.Images, PointPages.MaxBlockPoints);
        var snapshot = Parts(engine.Plan!.Panels[0])[0].SpatialIndex!.Acquire();
        var cell = snapshot.ResidentCells.ToArray().First(c => c.First / PointPages.PagePoints != (c.First + c.Count - 1) / PointPages.PagePoints);
        var (cx, cy) = (snapshot.XRange.Origin + cell.CornerX + (cell.ExtentX / 2), snapshot.YRange.Origin + cell.CornerY + (cell.ExtentY / 2));
        snapshot.Release();
        var (hx, hy) = (cell.ExtentX / 200, cell.ExtentY / 200);
        var view = (cx - hx, cx + hx, cy - hy, cy + hy);

        backend.Images.Sent();
        engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(view.Item1, view.Item2), ViewRange.FromValues(view.Item3, view.Item4)));
        engine.RenderFrame();
        var runs = layer.Runs(backend.LastList!);
        Assert.Equal(layer.Expected(engine, view.Item1, view.Item2, view.Item3, view.Item4, clampX: false, wholePages: false), runs);
        _ = layer.AssertDrawsTheNeeded(engine, data, runs, view);
        var page = (int)(cell.First / PointPages.PagePoints);
        Assert.Contains(runs, r => r.Page == page && r.First + r.Count == PointPages.PagePoints);
        Assert.Contains(runs, r => r.Page == page + 1 && r.First == 0);
    }

    /// <summary>
    /// Two cells whose ranges, widened to the blocks' ends, meet at a block's end (the next begins where the run ends) are
    /// drawn as one run, not as two that touch.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 16 parts (blocks of 2,048), each a 256 × 256 lattice over [0, 100]² (65,536 points, one page), so that cells hold
    ///   powers of two; an engine that waits for its indexes, on the null backend. Some part has two resident cells that
    ///   follow one another in the copy, the first ending at a multiple of 2,048 inside the page.
    ///
    /// Steps:
    /// - Render the whole view.
    ///
    /// Expected:
    /// - One run a page, from 0, of the page's points; each such pair of cells lies in one run.
    /// </remarks>
    [Fact]
    public void Recording_RangesThatMeetAtABlockEnd_AreOneRun()
    {
        const int Count = 16 * 256 * 256;
        const int Block = 2_048;
        using var data = new Data(Count, seed: 73, parts: 16, lattice: 256);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(data.Spec());
        engine.RenderFrame();
        using var layer = new Layer(engine, backend.Images, Block);
        var meets = new List<(int Part, long End)>();
        var plans = Parts(engine.Plan!.Panels[0]);
        for (var part = 0; part < plans.Length; part++)
        {
            var snapshot = plans[part].SpatialIndex!.Acquire();
            var cells = snapshot.ResidentCells;
            for (var c = 1; c < cells.Length; c++)
            {
                var end = cells[c - 1].First + cells[c - 1].Count;
                if (end % Block == 0 && end % PointPages.PagePoints != 0 && cells[c].First == end && cells[c].Count > 0)
                {
                    meets.Add((part, end));
                }
            }

            snapshot.Release();
        }

        Assert.NotEmpty(meets);
        var runs = layer.Runs(backend.LastList!);
        Assert.Equal(layer.Expected(engine, 0, 100, 0, 100, clampX: false, wholePages: false), runs);
        Assert.All(runs, run => Assert.Equal((0, layer.PointsOf(run.Part, run.Page)), (run.First, run.Count)));
        foreach (var (part, end) in meets)
        {
            var page = (int)(end / PointPages.PagePoints);
            var inPage = (int)(end % PointPages.PagePoints);
            Assert.Contains(runs, r => r.Part == part && r.Page == page && r.First < inPage && r.First + r.Count > inPage);
        }
    }

    /// <summary>
    /// Frames that zoom and pan a split layer allocate nothing once its pages are there, though the blocks in view, and so
    /// the runs, change with every frame (invariant 3, design §5.5.2 "確保"): parts of the same rows, and parts of uneven
    /// rows whose blocks differ part by part (row R3b3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 2,400,000 seeded points over [0, 100]² colored by 4 categories that take turns row by row (blocks of 8,192
    ///   points), or by 6 categories of runs of 2,160,000 and five of 48,000 rows (blocks of 32,768 and 1,024), in an
    ///   engine that waits for its indexes, on the null backend. Twelve views: a zoom from the whole view to a tenth of the
    ///   side around a center that moves, and back. Every view is drawn until no page is missing, so that its tick labels
    ///   are shaped too.
    ///
    /// Steps:
    /// - Draw the twelve views as a warm-up; collect; draw them once more, counting the thread's allocations.
    ///
    /// Expected:
    /// - 0 bytes.
    /// - No two views that follow one another record the same runs.
    /// </remarks>
    /// <param name="uneven">Whether the parts have uneven rows.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ZoomAndPan_AllocateNothing(bool uneven)
    {
        const int Count = 2_400_000;
        using var data = uneven
            ? new Data(seed: 59, partRows: [2_160_000, 48_000, 48_000, 48_000, 48_000, 48_000], panelRows: null)
            : new Data(Count, seed: 59, parts: 4);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(
            Plot.Create(data.Table)
                .Point(data.Table.Col<double>("x"), data.Table.Col<double>("y"), p => p.ColorBy(data.Table.Cat("c")))
                .ScaleX(Scale.Linear().WithDomain(0, 100))
                .ScaleY(Scale.Linear().WithDomain(0, 100))
                .Build()
        );
        var views = Enumerable
            .Range(0, 12)
            .Select(i =>
            {
                var span = 100 * Math.Pow(10, -Math.Sin(i / 12.0 * Math.PI));
                var (cx, cy) = (50 + (20 * Math.Sin(i / 12.0 * 2 * Math.PI)), 50 + (10 * Math.Cos(i / 12.0 * 2 * Math.PI)));
                return new PanelView2D(
                    ViewRange.FromValues(cx - (span / 2), cx + (span / 2)),
                    ViewRange.FromValues(cy - (span / 2), cy + (span / 2))
                );
            })
            .ToArray();
        var recorded = new List<(int, int, int)[]>();
        engine.RenderFrame();
        foreach (var view in views)
        {
            Draw(view);
            while (engine.IsProvisional)
            {
                Draw(view);
            }

            recorded.Add([.. backend.LastList!.ResidentRuns.ToArray().Select(r => (r.Slot, r.First, r.Count))]);
        }

        for (var i = 0; i < views.Length; i++)
        {
            Assert.NotEqual(recorded[i], recorded[(i + 1) % views.Length]);
        }

        PerformanceAssert.DoesNotAllocate(() =>
        {
            foreach (var view in views)
            {
                Draw(view);
            }
        });
        Assert.False(engine.IsProvisional, "The last counted frame is provisional: it did not draw the final data.");

        void Draw(PanelView2D view)
        {
            backend.Images.Sent();
            engine.Views.SetView(Panel, view);
            engine.RenderFrame();
        }
    }

    /// <summary>
    /// Returns a cell's lower edge on an axis, as a difference from the snapshot's origin, that no cell crosses and that lies
    /// between 40 and 60 of the data: the one nearest 50.
    /// </summary>
    private static double Edge(ResidentCell[] cells, bool ofX)
    {
        static (double Corner, double Extent) Of(in ResidentCell c, bool ofX) => ofX ? (c.CornerX, c.ExtentX) : (c.CornerY, c.ExtentY);
        var edges = cells
            .Select(c => Of(c, ofX).Corner)
            .Distinct()
            .Where(e => !cells.Any(c => Of(c, ofX).Corner < e && Of(c, ofX).Corner + Of(c, ofX).Extent > e))
            .ToArray();
        var span = (cells.Min(c => Of(c, ofX).Corner), cells.Max(c => Of(c, ofX).Corner + Of(c, ofX).Extent));
        var middle = (span.Item1 + span.Item2) / 2;
        var edge = edges.OrderBy(e => Math.Abs(e - middle)).First();
        Assert.InRange(edge, middle - ((span.Item2 - span.Item1) / 10), middle + ((span.Item2 - span.Item1) / 10));
        return edge;
    }

    /// <summary>Returns the physical pixels of one data unit along each axis in the engine's current view of the panel.</summary>
    private static (double X, double Y) PixelsPerUnit(PlotEngine engine, double x0, double x1, double y0, double y1)
    {
        var low = engine.ViewToPixel(Panel, ViewRange.FromValues(x0, x0), ViewRange.FromValues(y0, y0));
        var high = engine.ViewToPixel(Panel, ViewRange.FromValues(x1, x1), ViewRange.FromValues(y1, y1));
        return (Math.Abs(high.X - low.X) / (x1 - x0), Math.Abs(high.Y - low.Y) / (y1 - y0));
    }

    /// <summary>
    /// Renders a layer's whole view and asserts that each part asked for its pages with its block, by requesting every page
    /// of each part's snapshot with the part's block and reading what the frame sent: each found on the GPU with nothing
    /// staged, each in steps within the part's blocks, each part with a page of more points than its block. Then asserts
    /// that half and twice the first part's block each take a read and then a slot of their own.
    /// </summary>
    private static void AssertPagesOfBlocks(Data data, int[] blocks, int count)
    {
        var backend = new NullBackend();
        var sent = Capture(backend);
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(data.Spec());
        engine.RenderFrame();
        Assert.False(engine.IsProvisional);

        var pages = backend.Images.Points;
        var plans = Parts(engine.Plan!.Panels[0]);
        Assert.Equal(blocks.Length, plans.Length);
        long points = 0;
        for (var part = 0; part < plans.Length; part++)
        {
            var block = blocks[part];
            var snapshot = plans[part].SpatialIndex!.Acquire();
            try
            {
                points += snapshot.PointCount;
                var longest = 0;
                for (var page = 0; (long)page * PointPages.PagePoints < snapshot.PointCount; page++)
                {
                    var slot = pages.Request(snapshot, page, block);
                    Assert.True(slot >= 0, $"Page {page} of part {part} is not on the GPU with a block of {block}.");
                    Assert.Equal(0, pages.Uploads.Length);
                    Assert.Equal(PointPages.PointsOf(snapshot, page), sent[slot].Length);
                    longest = Math.Max(longest, sent[slot].Length);
                    AssertInSteps(snapshot, page, block, sent[slot]);
                }

                Assert.True(longest > block);
                if (part == 0)
                {
                    // The frame already sent the layer's pages, past one tick's upload when they are more than 4 MB: stage
                    // the two pages past it too, as a headless render does (design §5.5.2 "1 tick に送る量").
                    backend.Images.Unbounded = true;
                    Assert.Equal((-1, -1), (pages.Request(snapshot, 0, block / 2), pages.Request(snapshot, 0, block * 2)));
                    Assert.Equal(2, pages.ReadsInUse);
                    Assert.NotEqual(pages.Read(snapshot, 0, block / 2), pages.Read(snapshot, 0, block * 2));
                    Assert.Equal(2, pages.Uploads.Length);
                    pages.Sent();
                    backend.Images.Unbounded = false;
                }
            }
            finally
            {
                snapshot.Release();
            }
        }

        Assert.Equal(count, points);
    }

    /// <summary>Keeps, by slot, the points of each page a draw of the backend sends.</summary>
    private static Dictionary<int, ResidentPoint[]> Capture(NullBackend backend)
    {
        var sent = new Dictionary<int, ResidentPoint[]>();
        backend.Sending = cache =>
        {
            foreach (var upload in cache.Points.Uploads)
            {
                sent[upload.Slot] = cache.Points.Staged(upload).ToArray();
            }
        };
        return sent;
    }

    /// <summary>Returns the parts of a panel's first layer on the index path.</summary>
    private static IndexedPointPlan[] Parts(PlotPanel panel) =>
        panel.Layers[0] is SplitPlan split ? [.. split.Parts.Cast<IndexedPointPlan>()] : [(IndexedPointPlan)panel.Layers[0]];

    /// <summary>
    /// Asserts that a staged page holds each block of its part of the copy in steps of 104,729, every point of the block
    /// once, the last block being the page's rest.
    /// </summary>
    private static void AssertInSteps(SpatialSnapshot snapshot, int page, int block, ReadOnlySpan<ResidentPoint> staged)
    {
        var copy = new ResidentPoint[staged.Length];
        snapshot.ReadBlock((long)page * PointPages.PagePoints, copy);
        var taken = new bool[staged.Length];
        for (var start = 0; start < staged.Length; start += block)
        {
            var length = Math.Min(block, staged.Length - start);
            for (var k = 0; k < length; k++)
            {
                var from = start + (int)(((long)k * 104_729) % length);
                Assert.False(taken[from]);
                taken[from] = true;
                if (copy[from] != staged[start + k])
                {
                    Assert.Fail($"Point {k} of the block at {start} of page {page} is not point {from} of the copy.");
                }
            }
        }
    }

    /// <summary>A run as a test reads it: the part and the page of its slot, its first point, and its points.</summary>
    private readonly record struct Run(int Part, int Page, int First, int Count);

    /// <summary>
    /// Seeded points over [0, 100]² with a category of the parts and, when asked, one of the panels: names that take turns
    /// row by row, or runs of the given rows a name, one after another.
    /// </summary>
    private sealed class Data : IDisposable
    {
        private readonly Column<double> _x;
        private readonly Column<double> _y;
        private readonly int _parts;
        private readonly int _panels;

        public Data(int count, int seed, int parts, int panels = 1, int lattice = 0)
            : this(count, seed, parts, panels, lattice, null, null) { }

        /// <summary>Initializes a new instance of the <see cref="Data"/> class whose parts or panels have the given rows each, in runs.</summary>
        public Data(int seed, int[]? partRows, int[]? panelRows)
            : this((partRows ?? panelRows!).Sum(), seed, partRows?.Length ?? 1, panelRows?.Length ?? 1, 0, partRows, panelRows) { }

        private Data(int count, int seed, int parts, int panels, int lattice, int[]? partRows, int[]? panelRows)
        {
            var random = new Random(seed);
            X = [.. Enumerable.Range(0, count).Select(_ => random.NextDouble() * 100)];
            Y = [.. Enumerable.Range(0, count).Select(_ => random.NextDouble() * 100)];

            // A lattice of the given side in each part instead: row i, of part i mod parts, at the part's (i / parts)-th node.
            for (var i = 0; lattice > 0 && i < count; i++)
            {
                var node = i / parts;
                (X[i], Y[i]) = (((node % lattice) + 0.5) * 100 / lattice, (((node / lattice) % lattice) + 0.5) * 100 / lattice);
            }

            _x = Column.Wrap(X);
            _y = Column.Wrap(Y);
            (_parts, _panels) = (parts, panels);
            var builder = DataTable.Create().Add("x", _x).Add("y", _y);
            var names = Enumerable.Range(0, Math.Max(parts, panels)).Select(i => $"k{i:D2}").ToArray();
            var part = partRows is null ? Enumerable.Range(0, count).Select(i => i % parts).ToArray() : Runs(partRows);
            var panel = panelRows is null ? Enumerable.Range(0, count).Select(i => (i / parts) % panels).ToArray() : Runs(panelRows);
            builder = builder.Add("c", Column.Categorical(part.Select(p => (string?)names[p]).ToArray()));
            builder = builder.Add("f", Column.Categorical(panel.Select(p => (string?)names[p]).ToArray()));
            Table = builder.Build();
        }

        public DataTable Table { get; }

        /// <summary>Gets the x of each row.</summary>
        public double[] X { get; }

        /// <summary>Gets the y of each row.</summary>
        public double[] Y { get; }

        /// <summary>Returns the spec of the point layer over [0, 100]², split by the parts and wrapped by the panels.</summary>
        public PlotSpec Spec()
        {
            var point = new PointLayerSpec { X = Table.Col<double>("x"), Y = Table.Col<double>("y") };
            var spec =
                _parts > 1
                    ? GeomTesting.Spec(Table, point with { ColorBy = Table.Cat("c").ToColumnRef() }) with
                    {
                        ScaleColor = Scale.Ordinal(),
                    }
                    : GeomTesting.Spec(Table, point);
            return _panels > 1 ? spec with { Facet = new FacetWrapSpec { By = Table.Cat("f").ToColumnRef() } } : spec;
        }

        public void Dispose()
        {
            _x.Dispose();
            _y.Dispose();
        }

        /// <summary>Returns the name of each row for runs of the given rows a name: the first rows[0] rows take name 0, and so on.</summary>
        private static int[] Runs(int[] rows) => [.. rows.SelectMany((n, name) => Enumerable.Repeat(name, n))];
    }

    /// <summary>
    /// The parts of an engine's first layer with their snapshots, and the slot of each of their pages: asked for right after
    /// a frame, with each part's block, which finds every page on the GPU after a frame of the whole view when the part
    /// asked with the same block; a page that is not there is read and sent first.
    /// </summary>
    private sealed class Layer : IDisposable
    {
        private readonly SpatialSnapshot[] _snapshots;
        private readonly Dictionary<int, (int Part, int Page)> _slots = [];
        private readonly int[] _blocks;

        public Layer(PlotEngine engine, ResidencyCache cache, int block, bool resident = true)
            : this(engine, cache, [block], resident) { }

        /// <summary>Initializes a new instance of the <see cref="Layer"/> class with a block a part, or one for every part.</summary>
        public Layer(PlotEngine engine, ResidencyCache cache, int[] blocks, bool resident = true)
        {
            var pages = cache.Points;
            _snapshots = [.. Parts(engine.Plan!.Panels[0]).Select(p => p.SpatialIndex!.Acquire())];
            _blocks = blocks.Length == 1 ? [.. Enumerable.Repeat(blocks[0], _snapshots.Length)] : blocks;
            Assert.Equal(_snapshots.Length, _blocks.Length);
            for (var part = 0; part < _snapshots.Length; part++)
            {
                for (var page = 0; (long)page * PointPages.PagePoints < _snapshots[part].PointCount; page++)
                {
                    // After a frame of the whole view every page is there, when the part asked with the same block.
                    var slot = pages.Request(_snapshots[part], page, _blocks[part]);
                    Assert.True(!resident || slot >= 0, $"Page {page} of part {part} is not on the GPU with a block of {_blocks[part]}.");
                    _slots.Add(slot >= 0 ? slot : cache.Resident(_snapshots[part], page, _blocks[part]), (part, page));
                }
            }
        }

        public int PointsOf(int part, int page) => PointPages.PointsOf(_snapshots[part], page);

        /// <summary>Returns a list's runs by part, page, and first point.</summary>
        public Run[] Runs(RenderList list) =>
            [
                .. list
                    .ResidentRuns.ToArray()
                    .Select(r => new Run(_slots[r.Slot].Part, _slots[r.Slot].Page, r.First, r.Count))
                    .OrderBy(r => r.Part)
                    .ThenBy(r => r.Page)
                    .ThenBy(r => r.First),
            ];

        /// <summary>
        /// Returns the runs the design gives for a view in data units (design §5.5.2 "ページ" and "見えるブロックだけを描く"):
        /// every block that holds a point of a resident cell whose box reaches into the view widened on each side by a
        /// marker's reach (half the diameter and half a pixel, here from the engine's pixels of the view), the marked blocks
        /// that follow one another in a page joined; or, for whole pages, each page that has such a block. The blocks are
        /// the parts' unless others are given.
        /// </summary>
        public Run[] Expected(
            PlotEngine engine,
            double x0,
            double x1,
            double y0,
            double y1,
            bool clampX,
            bool wholePages,
            bool clampY = false,
            int[]? blocks = null
        )
        {
            var (perX, perY) = PixelsPerUnit(engine, x0, x1, y0, y1);
            var (reachX, reachY) = (Reach / perX, Reach / perY);
            var runs = new List<Run>();
            for (var part = 0; part < _snapshots.Length; part++)
            {
                var snapshot = _snapshots[part];
                var block = (blocks ?? _blocks)[part];
                var marked = new bool[(snapshot.PointCount + block - 1) / block];
                var (lowX, highX) = (x0 - reachX - snapshot.XRange.Origin, x1 + reachX - snapshot.XRange.Origin);
                var (lowY, highY) = (y0 - reachY - snapshot.YRange.Origin, y1 + reachY - snapshot.YRange.Origin);
                foreach (var cell in snapshot.ResidentCells)
                {
                    var seesX = clampX || (cell.CornerX <= highX && cell.CornerX + cell.ExtentX >= lowX);
                    var seesY = clampY || (cell.CornerY <= highY && cell.CornerY + cell.ExtentY >= lowY);
                    if (seesX && seesY)
                    {
                        for (var b = cell.First / block; b * block < cell.First + cell.Count; b++)
                        {
                            marked[b] = true;
                        }
                    }
                }

                var inPage = PointPages.PagePoints / block;
                for (var page = 0; page * inPage < marked.Length; page++)
                {
                    var points = PointsOf(part, page);
                    var ofPage = marked.AsSpan(page * inPage, Math.Min(inPage, marked.Length - (page * inPage)));
                    if (wholePages)
                    {
                        if (ofPage.Contains(true))
                        {
                            runs.Add(new Run(part, page, 0, points));
                        }

                        continue;
                    }

                    for (var b = 0; b < ofPage.Length; b++)
                    {
                        if (ofPage[b] && (b == 0 || !ofPage[b - 1]))
                        {
                            var end = b;
                            while (end < ofPage.Length && ofPage[end])
                            {
                                end++;
                            }

                            runs.Add(new Run(part, page, b * block, Math.Min(points, end * block) - (b * block)));
                        }
                    }
                }
            }

            return [.. runs];
        }

        /// <summary>
        /// Asserts what the drawn runs must hold, read from the points' values and not from the cells, so that a fault the
        /// cells' test shares with <see cref="Expected"/> shows: every block that holds a point whose center lies within the
        /// view widened by a marker's radius on each axis (3 pixels, the half of the default 6; such a marker covers a
        /// pixel of the view) is in a run; each run is whole blocks of one page; no two runs of a page touch.
        /// </summary>
        /// <returns>The needed blocks, as (part, block of the part's copy).</returns>
        public HashSet<(int Part, long Block)> AssertDrawsTheNeeded(
            PlotEngine engine,
            Data data,
            Run[] runs,
            (double X0, double X1, double Y0, double Y1) view,
            bool clampX = false,
            bool clampY = false
        )
        {
            var (perX, perY) = PixelsPerUnit(engine, view.X0, view.X1, view.Y0, view.Y1);
            var (radiusX, radiusY) = (Radius / perX, Radius / perY);
            var needed = new HashSet<(int, long)>();
            for (var part = 0; part < _snapshots.Length; part++)
            {
                var snapshot = _snapshots[part];
                var (xs, ys, rows) = (new double[snapshot.PointCount], new double[snapshot.PointCount], new long[snapshot.PointCount]);
                snapshot.ReadPoints(0, xs, ys, rows);
                for (var i = 0; i < rows.Length; i++)
                {
                    var (x, y) = (snapshot.XRange.Origin + xs[i], snapshot.YRange.Origin + ys[i]);
                    var inX = clampX || (x >= view.X0 - radiusX && x <= view.X1 + radiusX);
                    var inY = clampY || (y >= view.Y0 - radiusY && y <= view.Y1 + radiusY);
                    if (inX && inY)
                    {
                        _ = needed.Add((part, i / _blocks[part]));
                    }
                }
            }

            var drawn = new HashSet<(int, long)>();
            foreach (var run in runs)
            {
                var block = _blocks[run.Part];
                Assert.Equal(0, run.First % block);
                Assert.True(run.Count > 0 && (run.First + run.Count == PointsOf(run.Part, run.Page) || (run.First + run.Count) % block == 0));
                var start = ((long)run.Page * PointPages.PagePoints) + run.First;
                for (var b = start / block; b * block < start + run.Count; b++)
                {
                    _ = drawn.Add((run.Part, b));
                }
            }

            var missing = needed.Except(drawn).ToArray();
            Assert.True(
                missing.Length == 0,
                $"{missing.Length} needed blocks are not drawn, the first {(missing.Length > 0 ? missing[0] : default)}."
            );
            foreach (var page in runs.GroupBy(r => (r.Part, r.Page)))
            {
                var ordered = page.OrderBy(r => r.First).ToArray();
                for (var k = 1; k < ordered.Length; k++)
                {
                    Assert.True(ordered[k].First > ordered[k - 1].First + ordered[k - 1].Count, $"Two runs of page {page.Key} touch.");
                }
            }

            return needed;
        }

        public void Dispose()
        {
            foreach (var snapshot in _snapshots)
            {
                snapshot.Release();
            }
        }
    }
}
