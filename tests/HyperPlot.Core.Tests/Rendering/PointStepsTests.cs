using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The pages of a <see cref="PointDraw.Points"/> layer over the budget, at the steps of the share they hold (design §5.5.2
/// "`Points` と予算" "段", "ページが持つもの", "送り直し", §10 R3b2 row, Issue #674): the steps a share floors to, the first
/// points of each block a page of a step holds, a page put again in its slot at another step, the reads of pages not on the
/// GPU before those of pages put again, and the points of a copy a step draws.
/// </summary>
[Collection("Large data")]
public sealed class PointStepsTests
{
    private const int Block = PointPages.MaxBlockPoints;
    private const long Page = (long)PointPages.PagePoints * PointPages.PointBytes;

    /// <summary>
    /// A share floors to the greatest step at most it, of the steps 1, 1/2, ..., 1/512 (design §5.5.2 "段"): every point at a
    /// share of 1 or more, and no point under 1/512.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The ratio 2 (one step a halving), and the ratio √2 (two). A share of −1 in the data stands for the one just under 1/512.
    ///
    /// Steps:
    /// - Floor each share of the case.
    ///
    /// Expected:
    /// - The step of the case: 1, 0.99, 0.5084, 0.5, 0.0224, 1/512, and just under 1/512 give the steps 0, 1, 1, 1, 6, 9,
    ///   and 10 (no point) at the ratio 2, as design §10 lists them; 2 gives 0, and 0 and NaN no point. At the ratio √2, 0.75
    ///   is step 1 (0.707) and 0.5084 step 2, and the least step is 18.
    /// </remarks>
    [Theory]
    [InlineData(1, 1.0, 0)]
    [InlineData(1, 0.99, 1)]
    [InlineData(1, 0.5084, 1)]
    [InlineData(1, 0.5, 1)]
    [InlineData(1, 0.0224, 6)]
    [InlineData(1, 1.0 / 512, 9)]
    [InlineData(1, -1.0, 10)]
    [InlineData(1, 2.0, 0)]
    [InlineData(1, 0.0, 10)]
    [InlineData(1, double.NaN, 10)]
    [InlineData(2, 0.75, 1)]
    [InlineData(2, 0.5084, 2)]
    [InlineData(2, 1.0 / 512, 18)]
    public void StepFor_FloorsTheShare(int perHalving, double share, int step)
    {
        // −1 stands for the share just under 1/512.
        share = share < 0 ? Math.BitDecrement(1.0 / 512) : share;
        Assert.Equal(step, PointPages.StepFor(share, perHalving));
        Assert.Equal(9 * perHalving, PointPages.LeastStep(perHalving));
        if (step <= PointPages.LeastStep(perHalving))
        {
            Assert.True(PointPages.Fraction(step, perHalving) <= share);
        }
    }

    /// <summary>
    /// A page of step s holds of each block, in the blocks' order, the first ⌊s × the block's points⌋ points of the block's
    /// order on the GPU, those of the page of step 0 (design §5.5.2 "ページが持つもの"): a page's last block too, and a
    /// block of 512 points at 1/512, which keeps one point. The cache counts the bytes the page holds.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built index of 66,536 uniform points: page 0 of 65,536 points and page 1 of 1,000 (blocks of 512 and 488 for
    ///   the block of 512 points; one short block for 1,024, a part's of 2 % of its panel's rows, row R3b3).
    ///
    /// Steps:
    /// - For each page, stage it at step 0 in one cache and at the step of the case in another, and read the staged points.
    ///
    /// Expected:
    /// - The page of the step holds the kept points of each block (32,768 ≫ s, the rest's floor), each block's run equal to
    ///   the first points of the same block of the step-0 page; the cache holds the page's bytes, 12 a point it holds.
    /// </remarks>
    [Theory]
    [InlineData(PointPages.MaxBlockPoints, 1)]
    [InlineData(PointPages.MaxBlockPoints, 4)]
    [InlineData(PointPages.MinBlockPoints, 9)]
    [InlineData(PointPages.MinBlockPoints, 3)]
    [InlineData(1_024, 6)]
    public void Page_OfAStep_HoldsTheFirstPointsOfEachBlock(int block, int step)
    {
        var (xs, ys) = SpatialData.Uniform(PointPages.PagePoints + 1_000, seed: 674);
        using var built = SpatialBuilt.Of(xs, ys);
        var snapshot = built.Snapshot;
        foreach (var page in new[] { 0, 1 })
        {
            var whole = Staged(new ResidencyCache(), snapshot, page, block, 0);
            var cache = new ResidencyCache();
            var held = Staged(cache, snapshot, page, block, step);
            Assert.Equal(PointPages.KeptOfPage(whole.Length, block, step, 1), held.Length);
            Assert.Equal((long)held.Length * PointPages.PointBytes, cache.Points.BytesInUse);
            var at = 0;
            for (var start = 0; start < whole.Length; start += block)
            {
                var length = Math.Min(block, whole.Length - start);
                var kept = length >> step;
                Assert.Equal(whole.AsSpan(start, kept).ToArray(), held.AsSpan(at, kept).ToArray());
                at += kept;
            }

            Assert.Equal(held.Length, at);
        }

        // A block of 512 points at 1/512 keeps one point; the 488 of page 1's last block keep none.
        Assert.Equal((1, 0), (PointPages.Kept(512, 9, 1), PointPages.Kept(488, 9, 1)));
    }

    /// <summary>
    /// A whole block keeps exactly the step's share of its points at every step, whatever the part's block (design §5.5.2
    /// "段", row R3b3): the blocks and the steps are powers of two, so the floor takes nothing off, and parts of different
    /// blocks in one layer draw the same share of each whole block.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - None.
    ///
    /// Steps:
    /// - For blocks of 512, 1,024, and 32,768 points and each step from 0 (1) to 9 (1/512), ask for the points a whole
    ///   block keeps, and for those a whole page of such blocks holds.
    ///
    /// Expected:
    /// - The block keeps its points × 2^−step, at least 1; the page holds 65,536 × 2^−step.
    /// </remarks>
    /// <param name="block">The points of a block.</param>
    [Theory]
    [InlineData(PointPages.MinBlockPoints)]
    [InlineData(1_024)]
    [InlineData(PointPages.MaxBlockPoints)]
    public void Kept_OfAWholeBlock_IsExactlyTheStepsShare(int block)
    {
        for (var step = 0; step <= PointPages.Halvings; step++)
        {
            var share = 1.0 / (1 << step);
            Assert.Equal((int)(block * share), PointPages.Kept(block, step, 1));
            Assert.Equal((int)(PointPages.PagePoints * share), PointPages.KeptOfPage(PointPages.PagePoints, block, step, 1));
            Assert.True(PointPages.Kept(block, step, 1) >= 1);
        }
    }

    /// <summary>
    /// A page on the GPU at a step of fewer points than one asked for stays in its slot, drawn as it is, and is put again in
    /// the same slot at the step asked for (design §5.5.2 "送り直し"): the cache never holds the page at two steps, and
    /// counts the bytes of the step it holds.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built index of 200,000 uniform points; page 0 on the GPU at step 2.
    ///
    /// Steps:
    /// - In a frame, ask for page 0 at step 1; wait for the reads; in the next frame ask for it at step 1 again.
    ///
    /// Expected:
    /// - The first request answers the slot, which holds step 2, and asks for one read. The second answers the same slot,
    ///   staged at step 1 (32,768 points), with one page in use, the bytes of step 1 in use, one page put again, and the slot
    ///   not let go of.
    /// </remarks>
    [Fact]
    public void Rebuild_ShorterPage_IsPutAgainInItsSlot()
    {
        var (xs, ys) = SpatialData.Uniform(200_000, seed: 675);
        using var built = SpatialBuilt.Of(xs, ys);
        var snapshot = built.Snapshot;
        var cache = new ResidencyCache();
        cache.BeginFrame();
        var slot = cache.Resident(snapshot, 0, Block, step: 2);
        cache.BeginFrame();
        Assert.Equal(slot, cache.Points.Request(snapshot, 0, Block, step: 1));
        Assert.Equal((2, 1, 0), (cache.Points.StepOf(slot), cache.Points.ReadsInUse, cache.Points.Rebuilt));

        _ = cache.Points.AwaitReads();
        cache.BeginFrame();
        Assert.Equal(slot, cache.Points.Request(snapshot, 0, Block, step: 1));
        Assert.Equal((1, 1, 1), (cache.Points.StepOf(slot), cache.Points.PagesInUse, cache.Points.Rebuilt));
        Assert.Equal(PointPages.PagePoints / 2, Assert.Single(cache.Points.Uploads.ToArray()).Count);
        Assert.Equal(Page / 2, cache.Points.BytesInUse);
        Assert.DoesNotContain(slot, cache.Points.Dropped.ToArray());
    }

    /// <summary>
    /// A page on the GPU at a step of more points than one asked for stays and is drawn at the step asked for, and is put
    /// again at that step only while the cache has less room than a frame's upload (design §5.5.2 "送り直し").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache of a budget of 20 pages; the built index of 1,000,000 uniform points (16 pages); page 0 on the GPU at step 0.
    ///
    /// Steps:
    /// - In a frame, ask for page 0 at step 1. Then put pages 1 to 14 on the GPU at step 0, which leaves 5 pages' bytes
    ///   free, under 4 MiB; in the next frame, ask for page 0 at step 1, wait for the reads, and ask again in the next.
    ///
    /// Expected:
    /// - With 19 pages' bytes free, no read is asked for and the slot holds step 0. With 5 free (3,932,160 B, under
    ///   4,194,304 B), a read is asked for, and the page is put again at step 1, the bytes in use half a page fewer.
    /// </remarks>
    [Fact]
    public void Rebuild_LongerPage_OnlyWhileTheRoomIsUnderAFramesUpload()
    {
        var (xs, ys) = SpatialData.Uniform(1_000_000, seed: 676);
        using var built = SpatialBuilt.Of(xs, ys);
        var snapshot = built.Snapshot;
        var cache = new ResidencyCache(20 * Page);
        cache.BeginFrame();
        var slot = cache.Resident(snapshot, 0, Block);
        cache.BeginFrame();
        Assert.Equal(slot, cache.Points.Request(snapshot, 0, Block, step: 1));
        Assert.Equal((0, 0), (cache.Points.StepOf(slot), cache.Points.ReadsInUse));

        for (var page = 1; page < 15; page++)
        {
            _ = cache.Resident(snapshot, page, Block);
        }

        Assert.True(cache.Budget - cache.BytesInUse < ResidencyCache.FrameUpload);
        cache.BeginFrame();
        Assert.Equal(slot, cache.Points.Request(snapshot, 0, Block, step: 1));
        Assert.Equal(1, cache.Points.ReadsInUse);
        _ = cache.Points.AwaitReads();
        cache.BeginFrame();
        Assert.Equal(slot, cache.Points.Request(snapshot, 0, Block, step: 1));
        Assert.Equal((1, 1), (cache.Points.StepOf(slot), cache.Points.Rebuilt));
        Assert.Equal((14 * Page) + (Page / 2), cache.Points.BytesInUse);
    }

    /// <summary>
    /// A page not on the GPU takes a read before a page put again (design §5.5.2 "送り直し", "送り先"): with the reads' bytes
    /// all taken, its request takes the room of a read asked for to put a page again that no worker has started.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built index of 1,000,000 uniform points (16 pages) on a pool of one worker; pages 0 to 8 on the GPU at step 1;
    ///   a hook that holds the worker's next read.
    ///
    /// Steps:
    /// - In a frame: ask for page 10 at step 0, and wait until the worker holds its read; ask for pages 0 to 8 at step 0 (9
    ///   reads to put them again, whole pages); ask for page 11 at step 0. Let the reads go and wait for them; in the next
    ///   frame, ask for pages 10 and 11 again.
    ///
    /// Expected:
    /// - Ten reads of whole pages, 7,864,320 B, are taken before page 11 asks, and still ten after. Page 11 was read in the
    ///   frame it asked: the next frame sends it, with page 10. Of the nine pages, eight are put again in the next frame.
    /// - Without the rule, page 11 finds no room in its frame and is −1 in the next.
    /// </remarks>
    [Fact]
    public void Reads_OfPagesNotOnTheGpu_ComeBeforeThoseOfPagesPutAgain()
    {
        var (xs, ys) = SpatialData.Uniform(1_000_000, seed: 677);
        using var built = SpatialBuilt.Of(xs, ys, workers: 1);
        var snapshot = built.Snapshot;
        var cache = new ResidencyCache();
        cache.BeginFrame();
        for (var page = 0; page < 9; page++)
        {
            _ = cache.Resident(snapshot, page, Block, step: 1);
        }

        using var hold = new Hold();
        cache.Points.TestRead = hold.Hook;
        cache.BeginFrame();
        Assert.Equal(-1, cache.Points.Request(snapshot, 10, Block));
        hold.WaitEntered(1);
        for (var page = 0; page < 9; page++)
        {
            Assert.True(cache.Points.Request(snapshot, page, Block) >= 0);
        }

        Assert.Equal((10, PointPages.ReadPages * Page), (cache.Points.ReadsInUse, cache.Points.ReadBytesInUse));
        Assert.Equal(-1, cache.Points.Request(snapshot, 11, Block));
        Assert.Equal(10, cache.Points.ReadsInUse);

        hold.Release();
        _ = cache.Points.AwaitReads();
        cache.BeginFrame();
        cache.Unbounded = true;
        Assert.True(cache.Points.Request(snapshot, 10, Block) >= 0);
        Assert.True(cache.Points.Request(snapshot, 11, Block) >= 0);
        for (var page = 0; page < 9; page++)
        {
            _ = cache.Points.Request(snapshot, page, Block);
        }

        Assert.Equal(8, cache.Points.Rebuilt);
    }

    /// <summary>
    /// A page put again at fewer points takes a read before a page not on the GPU (design §5.5.2 "送り直し", "送り先", Issue
    /// #674): the room the pages not on the GPU wait for comes only from the pages that shrink. A read that yields is let go
    /// of one at a time, until the room is free (Issue #682).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache of a budget of 10 pages; the built index of 1,300,000 uniform points (20 pages) on a pool of one worker;
    ///   pages 0 to 9 on the GPU at step 0, which fill the budget; a hook that holds the worker's next read.
    ///
    /// Steps:
    /// - In a frame: ask for pages 10 to 19 at step 0 (10 reads of whole pages, all the reads' bytes; the worker holds the
    ///   first); ask for pages 0 to 9 at step 1, whose pages hold more points while the cache has no room. Let the reads go
    ///   and wait for them; in the next frame, ask for pages 0 to 9 at step 1 again.
    ///
    /// Expected:
    /// - Ten reads are taken after the pages not on the GPU, and fifteen after the pages that shrink: each read of a page not
    ///   on the GPU that no worker had taken gives its whole page's room to two of the pages that shrink, half a page each,
    ///   so five give theirs. In the next frame the ten pages are put again at step 1.
    /// - Without the rule, the pages that shrink find no room, and none is put again.
    /// </remarks>
    [Fact]
    public void Reads_OfPagesThatShrink_ComeBeforeThoseOfPagesNotOnTheGpu()
    {
        var (xs, ys) = SpatialData.Uniform(1_300_000, seed: 681);
        using var built = SpatialBuilt.Of(xs, ys, workers: 1);
        var snapshot = built.Snapshot;
        var cache = new ResidencyCache(10 * Page);
        cache.BeginFrame();
        for (var page = 0; page < 10; page++)
        {
            _ = cache.Resident(snapshot, page, Block);
        }

        using var hold = new Hold();
        cache.Points.TestRead = hold.Hook;
        cache.BeginFrame();
        Assert.Equal(-1, cache.Points.Request(snapshot, 10, Block));
        hold.WaitEntered(1);
        for (var page = 11; page < 20; page++)
        {
            Assert.Equal(-1, cache.Points.Request(snapshot, page, Block));
        }

        Assert.Equal(10, cache.Points.ReadsInUse);
        for (var page = 0; page < 10; page++)
        {
            Assert.True(cache.Points.Request(snapshot, page, Block, step: 1) >= 0);
        }

        Assert.Equal(15, cache.Points.ReadsInUse);
        hold.Release();
        _ = cache.Points.AwaitReads();
        cache.BeginFrame();
        cache.Unbounded = true;
        for (var page = 0; page < 10; page++)
        {
            _ = cache.Points.Request(snapshot, page, Block, step: 1);
        }

        Assert.Equal(10, cache.Points.Rebuilt);
    }

    /// <summary>
    /// A page put again at fewer points takes the room of a page not on the GPU that was read and not staged, once no read
    /// that yields is left asked for (design §5.5.2 "6 本目の実装" "読みの順", "送り先"): such a page could be put only in the
    /// room the pages that shrink free.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache of a budget of 10 pages; the built index of 1,300,000 uniform points (20 pages); pages 0 to 9 on the GPU at
    ///   step 0, which fill the budget.
    ///
    /// Steps:
    /// - In a frame, ask for pages 10 to 19 at step 0 (10 reads of whole pages, all the reads' bytes), and wait for the
    ///   reads. In the next frame, ask for pages 0 to 9 at step 1, whose pages hold more points while the cache has no room.
    ///
    /// Expected:
    /// - Ten reads, read, before the next frame; fifteen after it: five of the pages read give their whole page's room to two
    ///   of the pages that shrink each.
    /// - Without the rule, the pages that shrink find no room, and ten reads stay.
    /// </remarks>
    [Fact]
    public void Reads_OfPagesThatShrink_TakeTheRoomOfPagesReadAndNotStaged()
    {
        var (xs, ys) = SpatialData.Uniform(1_300_000, seed: 690);
        using var built = SpatialBuilt.Of(xs, ys);
        var snapshot = built.Snapshot;
        var cache = new ResidencyCache(10 * Page);
        cache.BeginFrame();
        for (var page = 0; page < 10; page++)
        {
            _ = cache.Resident(snapshot, page, Block);
        }

        cache.BeginFrame();
        for (var page = 10; page < 20; page++)
        {
            Assert.Equal(-1, cache.Points.Request(snapshot, page, Block));
        }

        _ = cache.Points.AwaitReads();
        Assert.Equal(10, cache.Points.ReadsInUse);
        cache.BeginFrame();
        for (var page = 0; page < 10; page++)
        {
            Assert.True(cache.Points.Request(snapshot, page, Block, step: 1) >= 0);
        }

        Assert.Equal((15, PointPages.ReadPages * Page), (cache.Points.ReadsInUse, cache.Points.ReadBytesInUse));
    }

    /// <summary>
    /// The pages put again and the pages not on the GPU share a frame's upload and the reads' bytes (design §5.5.2 "送り直し",
    /// "同時に読む数とステージング"): no frame stages more than 4,194,304 B, and the reads hold no more than ten whole pages'
    /// bytes at once, until every page holds the step.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built index of 2,000,000 uniform points (31 pages); pages 0 to 19 on the GPU at step 1.
    ///
    /// Steps:
    /// - Frames that each ask for pages 0 to 30 at step 0, the uploads counted as sent and the reads waited for after each,
    ///   until every page is on the GPU at step 0.
    ///
    /// Expected:
    /// - In each frame the bytes staged are at most 4,194,304 and the reads hold at most 7,864,320 B; the 20 pages were put again
    ///   once each, and the 31 pages are in use at step 0.
    /// </remarks>
    [Fact]
    public void Rebuilds_AndNewPages_ShareTheFramesUploadAndTheReads()
    {
        const int Pages = 31;
        var (xs, ys) = SpatialData.Uniform(2_000_000, seed: 678);
        using var built = SpatialBuilt.Of(xs, ys);
        var snapshot = built.Snapshot;
        var cache = new ResidencyCache();
        cache.BeginFrame();
        for (var page = 0; page < 20; page++)
        {
            _ = cache.Resident(snapshot, page, Block, step: 1);
        }

        for (var frame = 0; frame < 200; frame++)
        {
            cache.Sent();
            cache.BeginFrame();
            var done = true;
            for (var page = 0; page < Pages; page++)
            {
                var slot = cache.Points.Request(snapshot, page, Block);
                done &= slot >= 0 && cache.Points.StepOf(slot) == 0;
                Assert.InRange(cache.Points.ReadBytesInUse, 0, PointPages.ReadPages * Page);
            }

            Assert.InRange(cache.BytesThisTick, 0, ResidencyCache.FrameUpload);
            if (done)
            {
                Assert.Equal((Pages, 20), (cache.Points.PagesInUse, cache.Points.Rebuilt));
                return;
            }

            _ = cache.Points.AwaitReads();
        }

        Assert.Fail("The pages did not come at step 0 in 200 frames.");
    }

    /// <summary>
    /// A read whose page was asked for at another step while it was read is not let go of (design §5.5.2 "送り直し"): it is
    /// sent at the step it was asked for, and the page is put again at the new step after.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built index of 200,000 uniform points.
    ///
    /// Steps:
    /// - In a frame, ask for page 0 at step 2; wait for the read. In the next frame, ask for it at step 1; in the next, at
    ///   step 1 again, then wait; and once more in the next.
    ///
    /// Expected:
    /// - The second request stages the page at step 2 (16,384 points), and asks no read. The third keeps the slot at step 2
    ///   and asks for one read; the fourth holds step 1.
    /// </remarks>
    [Fact]
    public void Read_WhoseStepChanged_IsSentAtItsStepAndPutAgainAfter()
    {
        var (xs, ys) = SpatialData.Uniform(200_000, seed: 679);
        using var built = SpatialBuilt.Of(xs, ys);
        var snapshot = built.Snapshot;
        var cache = new ResidencyCache();
        cache.BeginFrame();
        Assert.Equal(-1, cache.Points.Request(snapshot, 0, Block, step: 2));
        _ = cache.Points.AwaitReads();
        cache.BeginFrame();
        var slot = cache.Points.Request(snapshot, 0, Block, step: 1);
        Assert.True(slot >= 0);
        Assert.Equal(2, cache.Points.StepOf(slot));
        Assert.Equal(PointPages.PagePoints / 4, Assert.Single(cache.Points.Uploads.ToArray()).Count);
        Assert.Equal(1, cache.Points.ReadsInUse);

        cache.Sent();
        cache.BeginFrame();
        Assert.Equal(slot, cache.Points.Request(snapshot, 0, Block, step: 1));
        Assert.Equal((2, 1), (cache.Points.StepOf(slot), cache.Points.ReadsInUse));
        _ = cache.Points.AwaitReads();
        cache.BeginFrame();
        Assert.Equal(slot, cache.Points.Request(snapshot, 0, Block, step: 1));
        Assert.Equal(1, cache.Points.StepOf(slot));
    }

    /// <summary>
    /// A read for a page on the GPU that would move it the other way from the step asked for now is let go of and asked
    /// for again (PR #683's review): the step asked for changed while the read was read, and the read is not sent.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache of a budget of 4 pages (under 4 MiB, so that a page of more points than asked for is always put again);
    ///   the built index of 200,000 uniform points; page 0 on the GPU at step 2.
    ///
    /// Steps:
    /// - In a frame, ask for page 0 at step 1 (more points); wait for the read. In the next frame, ask for it at step 3
    ///   (fewer points); wait for the reads; and once more in the next frame.
    ///
    /// Expected:
    /// - The second request finds the read of step 1, which would give the page more points while fewer are asked for: the
    ///   slot keeps step 2, nothing is sent, and one read is taken, at step 3. The third request puts the page again at
    ///   step 3: one page put again in all.
    /// - Without the check, the second request sends the page at step 1.
    /// </remarks>
    [Fact]
    public void Rebuild_ReadOfTheOtherWay_IsAskedForAgain()
    {
        var (xs, ys) = SpatialData.Uniform(200_000, seed: 682);
        using var built = SpatialBuilt.Of(xs, ys);
        var snapshot = built.Snapshot;
        var cache = new ResidencyCache(4 * Page);
        cache.BeginFrame();
        var slot = cache.Resident(snapshot, 0, Block, step: 2);
        cache.BeginFrame();
        Assert.Equal(slot, cache.Points.Request(snapshot, 0, Block, step: 1));
        _ = cache.Points.AwaitReads();

        cache.BeginFrame();
        Assert.Equal(slot, cache.Points.Request(snapshot, 0, Block, step: 3));
        Assert.Equal((2, 0, 1), (cache.Points.StepOf(slot), cache.Points.Rebuilt, cache.Points.ReadsInUse));
        Assert.Empty(cache.Points.Uploads.ToArray());
        _ = cache.Points.AwaitReads();

        cache.BeginFrame();
        Assert.Equal(slot, cache.Points.Request(snapshot, 0, Block, step: 3));
        Assert.Equal((3, 1), (cache.Points.StepOf(slot), cache.Points.Rebuilt));
    }

    /// <summary>
    /// A page of the ratio √2 holds of each block the first ⌊2^(−s/2) × n⌋ points (design §5.5.2 "段", measured against
    /// the ratio 2 in design §9): step 1 keeps 362 of a block of 512 and 23,170 of one of 32,768.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache whose steps a halving are 2, set before its first frame; the built index of 66,536 uniform points.
    ///
    /// Steps:
    /// - Stage page 0 at step 1 with blocks of 512 points and of 32,768, and at step 0 in another cache.
    ///
    /// Expected:
    /// - 128 × 362 and 2 × 23,170 points, each block's run equal to the first points of the same block at step 0; the
    ///   least step is 18, 1/512.
    /// </remarks>
    [Fact]
    public void Page_OfTheRatioRootTwo_HoldsTheFirstPointsOfEachBlock()
    {
        var (xs, ys) = SpatialData.Uniform(PointPages.PagePoints + 1_000, seed: 683);
        using var built = SpatialBuilt.Of(xs, ys);
        foreach (var (block, kept) in new[] { (PointPages.MinBlockPoints, 362), (PointPages.MaxBlockPoints, 23_170) })
        {
            var whole = Staged(new ResidencyCache(), built.Snapshot, 0, block, 0);
            var cache = new ResidencyCache { StepsPerHalving = 2 };
            var held = Staged(cache, built.Snapshot, 0, block, 1);
            Assert.Equal(PointPages.PagePoints / block * kept, held.Length);
            for (var b = 0; b < PointPages.PagePoints / block; b++)
            {
                Assert.Equal(whole.AsSpan(b * block, kept).ToArray(), held.AsSpan(b * kept, kept).ToArray());
            }
        }

        Assert.Equal(18, PointPages.LeastStep(2));
    }

    /// <summary>
    /// The budget and the least-recently-used order count the bytes a page holds at its step (design §5.5.2 "4 本目と 5 本目
    /// が前提にすること"): two pages at step 1 fit a budget of one page, and a third lets go of the oldest's half.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache of a budget of one page; the built index of 200,000 uniform points.
    ///
    /// Steps:
    /// - Put pages 0 and 1 on the GPU at step 1 in a frame; put page 2 at step 1 in the next.
    ///
    /// Expected:
    /// - Two pages in use and one page's bytes after the first frame; after the second, two pages, page 0 let go of, and
    ///   one page's bytes.
    /// </remarks>
    [Fact]
    public void Budget_CountsTheBytesOfTheStepHeld()
    {
        var (xs, ys) = SpatialData.Uniform(200_000, seed: 680);
        using var built = SpatialBuilt.Of(xs, ys);
        var snapshot = built.Snapshot;
        var cache = new ResidencyCache(Page);
        cache.BeginFrame();
        var first = cache.Resident(snapshot, 0, Block, step: 1);
        _ = cache.Resident(snapshot, 1, Block, step: 1);
        Assert.Equal((2, Page), (cache.Points.PagesInUse, cache.BytesInUse));

        cache.BeginFrame();
        _ = cache.Resident(snapshot, 2, Block, step: 1);
        Assert.Equal((2, Page), (cache.Points.PagesInUse, cache.BytesInUse));
        Assert.False(cache.Points.Holds(first, 0));
    }

    /// <summary>
    /// The points a step draws of a copy are those the pages of the step hold (design §6.3 "間引いている `Points` の層",
    /// "順番は 104,729 の逆数で求める"): the point at j of a block of n points is drawn when j times the inverse of 104,729
    /// modulo n is under the kept points.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A copy of 66,536 points: page 0 and a page of 1,000, whose last block is shorter than the others.
    ///
    /// Steps:
    /// - For blocks of 32,768, 1,024 (a part's of 2 % of its panel's rows, row R3b3), and 512 points at steps 1, 3, 6,
    ///   and 9, mark the positions a page of the step holds by the pages' own walk (the block's point k on the GPU is its
    ///   point k × 104,729 modulo n of the copy), and ask <see cref="DrawnPoints"/> for each position.
    ///
    /// Expected:
    /// - The two agree at every position; the first drawn position from each block's start is the one the walk marks first.
    /// </remarks>
    [Theory]
    [InlineData(PointPages.MaxBlockPoints, 1)]
    [InlineData(PointPages.MaxBlockPoints, 3)]
    [InlineData(PointPages.MinBlockPoints, 9)]
    [InlineData(PointPages.MinBlockPoints, 3)]
    [InlineData(1_024, 6)]
    public void DrawnPoints_AreThoseThePagesOfTheStepHold(int block, int step)
    {
        const int Count = PointPages.PagePoints + 1_000;
        var marked = new bool[Count];
        for (var page = 0; page * PointPages.PagePoints < Count; page++)
        {
            var pageStart = page * PointPages.PagePoints;
            var points = Math.Min(PointPages.PagePoints, Count - pageStart);
            for (var start = 0; start < points; start += block)
            {
                var length = Math.Min(block, points - start);
                var kept = PointPages.Kept(length, step, 1);
                var from = 0;
                for (var k = 0; k < kept; k++)
                {
                    marked[pageStart + start + from] = true;
                    from = (int)((from + (long)PointPages.Stride) % length);
                }
            }
        }

        var drawn = new DrawnPoints(Count, block, step, 1);
        Assert.True(drawn.Thins);
        for (var position = 0; position < Count; position++)
        {
            Assert.True(marked[position] == drawn.Draws(position), $"Position {position}");
        }

        Assert.Equal(Array.IndexOf(marked, true), drawn.First(0, Count));
        Assert.True(new DrawnPoints(Count, block, 0, 1).Draws(1));
        Assert.False(new DrawnPoints(Count, block, 0, 1).Thins);
    }

    /// <summary>
    /// The reads hold ten whole pages' bytes at once, whatever the step (design §5.5.2 "同時に読む数とステージング", Issue
    /// #682): ten whole pages, or twenty pages of step 1; the next request asks for no read.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built index of 1,400,000 uniform points (21 whole pages) on a pool of one worker; a hook that holds every read.
    ///
    /// Steps:
    /// - In a frame, ask for pages 0 to 20 at the step of the case.
    ///
    /// Expected:
    /// - 10 reads at step 0 and 20 at step 1, holding 7,864,320 B; every request −1.
    /// - With the reads counted as pages, step 1 takes 10 reads, 3,932,160 B.
    /// </remarks>
    [Theory]
    [InlineData(0, 10)]
    [InlineData(1, 20)]
    public void Reads_HoldTenWholePagesBytes_AtAnyStep(int step, int reads)
    {
        var (xs, ys) = SpatialData.Uniform(1_400_000, seed: 684);
        using var built = SpatialBuilt.Of(xs, ys, workers: 1);
        var cache = new ResidencyCache();
        using var hold = new Hold();
        cache.Points.TestRead = hold.Hook;
        cache.BeginFrame();
        for (var page = 0; page < 21; page++)
        {
            Assert.Equal(-1, cache.Points.Request(built.Snapshot, page, Block, step));
        }

        Assert.Equal((reads, PointPages.ReadPages * Page), (cache.Points.ReadsInUse, cache.Points.ReadBytesInUse));
    }

    /// <summary>
    /// Pages of step 1 fill every frame's upload once the first reads are in (design §5.5.2 "同時に読む数とステージング",
    /// Issue #682): the reads hold two frames of them, so no frame between sends nothing.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built index of 2,000,000 uniform points (30 whole pages and a last of 33,920 points).
    ///
    /// Steps:
    /// - Frames that each ask for pages 0 to 30 at step 1, the reads waited for and the uploads counted as sent after each,
    ///   until every page is on the GPU; read the bytes each frame staged.
    ///
    /// Expected:
    /// - The first frame stages nothing (it asks for reads), and each frame after it until the last stages 10 pages of step
    ///   1 (3,932,160 B) or the rest: 0, 10, 10, 10, then the last page, in 5 frames.
    /// - With the reads counted as pages, the frames stage 0 and 10 pages in turn, and take 8 frames.
    /// - Once every page is on the GPU, the next frame looks at no read.
    /// </remarks>
    [Fact]
    public void PagesOfStepOne_FillEveryFramesUpload()
    {
        const int Pages = 31;
        var (xs, ys) = SpatialData.Uniform(2_000_000, seed: 685);
        using var built = SpatialBuilt.Of(xs, ys);
        var cache = new ResidencyCache();
        var staged = new List<long>();
        for (var frame = 0; frame < 20 && cache.Points.PagesInUse < Pages; frame++)
        {
            cache.BeginFrame();
            for (var page = 0; page < Pages; page++)
            {
                _ = cache.Points.Request(built.Snapshot, page, Block, step: 1);
            }

            staged.Add(cache.BytesThisTick);
            _ = cache.Points.AwaitReads();
            cache.Sent();
        }

        const long Ten = 10 * Page / 2;
        Assert.Equal([0, Ten, Ten, Ten, PointPages.KeptOfPage(33_920, Block, 1, 1) * (long)PointPages.PointBytes], staged);

        // The reads looked at go down to none once every read is let go of.
        cache.BeginFrame();
        Assert.Equal(0, cache.Points.ReadsLookedAt);
    }

    /// <summary>
    /// A read without room lets go of the reads that yield to it one at a time, until its room is free (design §5.5.2
    /// "送り先", Issue #682's decision 3): the buddy of a read let go of joins it only when the buddy is free too.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built index of 1,500,000 uniform points (22 whole pages) on a pool of one worker; pages 0 to 19 on the GPU at
    ///   step 2; a hook that holds the worker's next read.
    ///
    /// Steps:
    /// - In a frame: ask for pages 0 to 19 at step 1 (20 reads to put them again at more points, half a page each, the
    ///   reads' bytes all taken), and wait until the worker holds the first. Ask for page 20 at step 0 (a whole page), then
    ///   for page 21 at step 1.
    ///
    /// Expected:
    /// - Page 20 lets go of the reads of pages 1, 2, and 3: page 1's half joins nothing, since the worker reads page 0's,
    ///   and pages 2's and 3's join into the whole page it takes. 18 reads, 7,471,104 B. Page 21 takes page 1's half without
    ///   letting another go: 19 reads, 7,864,320 B.
    /// </remarks>
    [Fact]
    public void Read_WithoutRoom_LetsGoOfThoseThatYieldUntilTheRoomIsFree()
    {
        var (xs, ys) = SpatialData.Uniform(1_500_000, seed: 686);
        using var built = SpatialBuilt.Of(xs, ys, workers: 1);
        var snapshot = built.Snapshot;
        var cache = new ResidencyCache();
        cache.BeginFrame();
        for (var page = 0; page < 20; page++)
        {
            _ = cache.Resident(snapshot, page, Block, step: 2);
        }

        using var hold = new Hold();
        cache.Points.TestRead = hold.Hook;
        cache.BeginFrame();
        for (var page = 0; page < 20; page++)
        {
            Assert.True(cache.Points.Request(snapshot, page, Block, step: 1) >= 0);
        }

        hold.WaitEntered(1);
        Assert.Equal((20, PointPages.ReadPages * Page), (cache.Points.ReadsInUse, cache.Points.ReadBytesInUse));
        Assert.Equal(-1, cache.Points.Request(snapshot, 20, Block));
        Assert.Equal((18, (PointPages.ReadPages * Page) - (Page / 2)), (cache.Points.ReadsInUse, cache.Points.ReadBytesInUse));
        Assert.Equal(-1, cache.Points.Request(snapshot, 21, Block, step: 1));
        Assert.Equal((19, PointPages.ReadPages * Page), (cache.Points.ReadsInUse, cache.Points.ReadBytesInUse));
    }

    /// <summary>
    /// A request that found no room searches again in the same frame once a read lets room go (design §5.5.2 "送り先"): the
    /// frame skips the search only while nothing was freed since a request of the kind and size found none.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built indexes of 700,000 uniform points (10 whole pages) on a pool of one worker, and of 100,000 points; a hook
    ///   that holds the worker's next read.
    ///
    /// Steps:
    /// - In a frame: ask for the 10 whole pages of the first index (all the reads' bytes); ask for page 0 of the second.
    ///   Give the first index's snapshot back (its reads asked for are withdrawn), and ask for page 0 of the second again.
    ///
    /// Expected:
    /// - The first request of the second index takes no read: 10 reads. After the first index is given back, one read is
    ///   being read and the second request of the second index takes a read: 2 reads.
    /// - With the search skipped for the rest of the frame, the second request takes none either.
    /// </remarks>
    [Fact]
    public void Request_AfterRoomWasLetGo_SearchesAgainInTheFrame()
    {
        var (xs, ys) = SpatialData.Uniform(700_000, seed: 691);
        using var built = SpatialBuilt.Of(xs, ys, workers: 1);
        var (ox, oy) = SpatialData.Uniform(100_000, seed: 692);
        using var other = SpatialBuilt.Of(ox, oy);
        var cache = new ResidencyCache();
        using var hold = new Hold();
        cache.Points.TestRead = hold.Hook;
        cache.BeginFrame();
        for (var page = 0; page < 10; page++)
        {
            _ = cache.Points.Request(built.Snapshot, page, Block);
        }

        _ = cache.Points.Request(other.Snapshot, 0, Block);
        Assert.Equal(10, cache.Points.ReadsInUse);
        hold.WaitEntered(1);
        cache.Points.Forget(built.Snapshot);
        _ = cache.Points.Request(other.Snapshot, 0, Block);
        Assert.Equal(2, cache.Points.ReadsInUse);
    }

    /// <summary>
    /// The reads a pool's disposal frees give their room back (design §5.5.2 "読みの例外", "送り先"): the disposal frees them
    /// on its own thread, and the frame's thread lets them go of their destinations and snapshots when the next frame
    /// starts, when their snapshot is given back, or when a request finds no room in the same frame (PR #693's review).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built index of 700,000 uniform points (10 whole pages) on a pool of one worker, and that of 100,000 points on
    ///   another; a hook that holds the worker's next read.
    ///
    /// Steps:
    /// - In a frame, ask for the first index's 10 whole pages (all the reads' bytes), and wait until the worker holds the
    ///   first. Dispose of the first pool on another thread; once it is disposing, let the read go, and wait for the
    ///   disposal, which frees the nine reads asked for. Then, by the case, give the first index's snapshot back, start the
    ///   next frame, or neither; ask for page 0 of the second index.
    ///
    /// Expected:
    /// - One read left, read; then the request takes a read in the room the freed reads held: 2 reads after the frame starts
    ///   (two pages' room held) or with neither (the request lets go of one freed read, and the eight others keep their room
    ///   until the next frame starts), and 1 once the snapshot is given back, which lets the read go too.
    /// - Without the frame's thread letting the freed reads go, their room stays taken and the request takes none.
    /// </remarks>
    [Theory]
    [InlineData(Then.Forget)]
    [InlineData(Then.BeginFrame)]
    [InlineData(Then.Nothing)]
    public async Task Reads_OfADisposedPool_GiveTheirRoomBack(Then then)
    {
        var (xs, ys) = SpatialData.Uniform(700_000, seed: 693);
        using var built = SpatialBuilt.Of(xs, ys, workers: 1);
        var (ox, oy) = SpatialData.Uniform(100_000, seed: 694);
        using var other = SpatialBuilt.Of(ox, oy);
        var cache = new ResidencyCache();
        using var hold = new Hold();
        cache.Points.TestRead = hold.Hook;
        cache.BeginFrame();
        for (var page = 0; page < 10; page++)
        {
            _ = cache.Points.Request(built.Snapshot, page, Block);
        }

        hold.WaitEntered(1);
        var pool = built.Index.Pool;
        var disposal = Task.Run(pool.Dispose, TestContext.Current.CancellationToken);
        Assert.True(SpinWait.SpinUntil(() => pool.IsDisposed, TimeSpan.FromSeconds(30)), "The pool was not disposed in 30 s.");
        hold.Release();
        await disposal.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(1, cache.Points.ReadsInUse);
        if (then == Then.Forget)
        {
            cache.Points.Forget(built.Snapshot);
        }
        else if (then == Then.BeginFrame)
        {
            cache.BeginFrame();
        }

        Assert.True(cache.Points.Request(other.Snapshot, 0, Block) < 0);

        // With neither, the request lets go of the freed reads only until its room is free: the rest keep theirs until the
        // next frame starts.
        var pages = then switch
        {
            Then.Forget => 1,
            Then.BeginFrame => 2,
            _ => PointPages.ReadPages,
        };
        Assert.Equal((then == Then.Forget ? 1 : 2, pages * Page), (cache.Points.ReadsInUse, cache.Points.ReadBytesInUse));
    }

    /// <summary>
    /// At most ten workers read at once, one a sort source (design §5.5.2 "並べ替えの元", Issue #682): the reads past them
    /// wait for a source, and a worker that gives one back wakes the pool of a read that found none, of another pool too.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built index of 1,400,000 uniform points (21 whole pages) on a pool of 12 workers, and that of 100,000 points on
    ///   a pool of one worker; a hook that holds every read and counts the reads in it at once.
    ///
    /// Steps:
    /// - In a frame, ask for pages 0 to 18 of the first index at step 1 (19 reads), and wait until ten reads are held. Ask
    ///   for page 0 of the second index at step 1. Let the reads go, and wait for them on another thread, with a watchdog.
    ///
    /// Expected:
    /// - Ten sources in use while ten reads are held; at most ten reads were in the hook at once; the wait ends, with every
    ///   read ended, the second index's included, and no source in use.
    /// - Without the wake, the second pool's worker, which found no source, sleeps through the end of the reads, and the
    ///   wait does not end.
    /// - The test waits for ten of the twelve workers to be in the hook at once, so its time is the machine's time to
    ///   schedule them: 2.4 to 4.6 s a run alone, 24.7 s once under a process at a higher priority, past 30 s once in the
    ///   gate. The hook's watchdog is two minutes for that (PR #693's review).
    /// </remarks>
    [Fact]
    public async Task Readers_AreTenAtOnce_AndWakeThePoolsThatFoundNoSource()
    {
        var (xs, ys) = SpatialData.Uniform(1_400_000, seed: 687);
        using var built = SpatialBuilt.Of(xs, ys, workers: 12);
        var (ox, oy) = SpatialData.Uniform(100_000, seed: 688);
        using var other = SpatialBuilt.Of(ox, oy, workers: 1);
        var cache = new ResidencyCache();
        using var hold = new Hold();
        var (inside, most) = (0, 0);
        cache.Points.TestRead = (snapshot, page) =>
        {
            var now = Interlocked.Increment(ref inside);
            InterlockedMax(ref most, now);
            hold.Hook(snapshot, page);
            _ = Interlocked.Decrement(ref inside);
        };
        cache.BeginFrame();
        for (var page = 0; page < 19; page++)
        {
            _ = cache.Points.Request(built.Snapshot, page, Block, step: 1);
        }

        hold.WaitEntered(10);

        Assert.Equal(10, cache.Points.SourcesInUse);
        _ = cache.Points.Request(other.Snapshot, 0, Block, step: 1);
        hold.Release();
        _ = await Task.Run(cache.Points.AwaitReads, TestContext.Current.CancellationToken)
            .WaitAsync(Hold.Watchdog, TestContext.Current.CancellationToken);
        Assert.Equal((0, 20), (cache.Points.SourcesInUse, cache.Points.ReadsInUse));
        Assert.InRange(Volatile.Read(ref most), 1, PointPages.Sources);
    }

    /// <summary>
    /// The frames that read and send pages of a step allocate nothing once the reads are made (design §5.5.2 "読みの記録",
    /// invariant 3, Issue #682): the index of the reads, the destinations, and the list of the reads staged take nothing.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built index of 2,000,000 uniform points (31 pages); a cache whose first request made its reads.
    ///
    /// Steps:
    /// - The measured run: let every page go, as a lost device does, and run frames that ask for the 31 pages at step 1,
    ///   wait for the reads, and count the uploads as sent, until every page is on the GPU. Warm up once, and count one run.
    ///
    /// Expected:
    /// - 0 bytes; the counted run put the 31 pages on the GPU.
    /// </remarks>
    [Fact]
    public void FramesThatReadPagesOfAStep_AllocateNothing()
    {
        const int Pages = 31;
        var (xs, ys) = SpatialData.Uniform(2_000_000, seed: 689);
        using var built = SpatialBuilt.Of(xs, ys);
        var cache = new ResidencyCache();
        cache.BeginFrame();
        _ = cache.Points.Request(built.Snapshot, 0, Block, step: 1);
        _ = cache.Points.AwaitReads();
        PerformanceAssert.DoesNotAllocate(() =>
        {
            cache.Reset();
            for (var frame = 0; frame < 50 && cache.Points.PagesInUse < Pages; frame++)
            {
                cache.BeginFrame();
                for (var page = 0; page < Pages; page++)
                {
                    _ = cache.Points.Request(built.Snapshot, page, Block, step: 1);
                }

                _ = cache.Points.AwaitReads();
                cache.Sent();
            }
        });
        Assert.Equal(Pages, cache.Points.PagesInUse);
    }

    // What a test does after a pool's disposal freed its reads (Reads_OfADisposedPool_GiveTheirRoomBack).
    public enum Then
    {
        Forget,
        BeginFrame,
        Nothing,
    }

    private static void InterlockedMax(ref int most, int value)
    {
        var seen = Volatile.Read(ref most);
        while (value > seen && Interlocked.CompareExchange(ref most, value, seen) is var was && was != seen)
        {
            seen = was;
        }
    }

    // Stages a page at a step in a frame of a cache and returns its staged points.
    private static ResidentPoint[] Staged(ResidencyCache cache, SpatialSnapshot snapshot, int page, int block, int step)
    {
        cache.BeginFrame();
        cache.Unbounded = true;
        var slot = cache.Points.Read(snapshot, page, block, step);
        var upload = Assert.Single(cache.Points.Uploads.ToArray(), u => u.Slot == slot);
        var points = cache.Points.Staged(upload).ToArray();
        cache.Sent();
        return points;
    }

    /// <summary>Holds each read that calls its hook until the test lets it go, and counts the reads it holds.</summary>
    private sealed class Hold : IDisposable
    {
        // Two minutes: the ten workers of a test have to be scheduled, which a machine whose cores another process holds at a
        // higher priority delayed past 30 s in a run of the gate (Issue #682).
        public static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(2);
        private readonly ManualResetEventSlim _release = new(initialState: false);
        private int _entered;

        public Action<SpatialSnapshot, int> Hook =>
            (snapshot, page) =>
            {
                _ = Interlocked.Increment(ref _entered);
                if (!_release.Wait(Watchdog))
                {
                    throw new TimeoutException($"The read of page {page} was held past the watchdog.");
                }
            };

        public void WaitEntered(int count) =>
            Assert.True(
                SpinWait.SpinUntil(() => Volatile.Read(ref _entered) >= count, Watchdog),
                $"{count} reads did not come in {Watchdog.TotalSeconds} s."
            );

        public void Release() => _release.Set();

        public void Dispose()
        {
            _release.Set();
            _release.Dispose();
        }
    }
}
