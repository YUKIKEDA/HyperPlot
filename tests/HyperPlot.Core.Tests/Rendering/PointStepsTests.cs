using HyperPlot.Rendering;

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
    ///   the block of 512 points).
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
    /// A page not on the GPU takes a read before a page put again (design §5.5.2 "送り直し"): with every read taken, its
    /// request takes a read asked for to put a page again that no worker has started.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The built index of 1,000,000 uniform points (16 pages) on a pool of one worker; pages 0 to 8 on the GPU at step 2;
    ///   a hook that holds the worker's next read.
    ///
    /// Steps:
    /// - In a frame: ask for page 10 at step 2, and wait until the worker holds its read; ask for pages 0 to 8 at step 1 (9
    ///   reads to put them again); ask for page 11 at step 2. Let the reads go and wait for them; in the next frame, ask for
    ///   pages 10 and 11 again.
    ///
    /// Expected:
    /// - The ten reads are taken before page 11 asks, and still ten after. Page 11 was read in the frame it asked: the next
    ///   frame sends it, with page 10. Of the nine pages, eight are put again in the next frame.
    /// - Without the rule, page 11 finds no read in its frame and is −1 in the next.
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
            _ = cache.Resident(snapshot, page, Block, step: 2);
        }

        using var hold = new Hold();
        cache.Points.TestRead = hold.Hook;
        cache.BeginFrame();
        Assert.Equal(-1, cache.Points.Request(snapshot, 10, Block, step: 2));
        hold.WaitEntered(1);
        for (var page = 0; page < 9; page++)
        {
            Assert.True(cache.Points.Request(snapshot, page, Block, step: 1) >= 0);
        }

        Assert.Equal(10, cache.Points.ReadsInUse);
        Assert.Equal(-1, cache.Points.Request(snapshot, 11, Block, step: 2));
        Assert.Equal(10, cache.Points.ReadsInUse);

        hold.Release();
        _ = cache.Points.AwaitReads();
        cache.BeginFrame();
        cache.Unbounded = true;
        Assert.True(cache.Points.Request(snapshot, 10, Block, step: 2) >= 0);
        Assert.True(cache.Points.Request(snapshot, 11, Block, step: 2) >= 0);
        for (var page = 0; page < 9; page++)
        {
            _ = cache.Points.Request(snapshot, page, Block, step: 1);
        }

        Assert.Equal(8, cache.Points.Rebuilt);
    }

    /// <summary>
    /// A page put again at fewer points takes a read before a page not on the GPU (design §5.5.2 "送り直し", Issue #674):
    /// the room the pages not on the GPU wait for comes only from the pages that shrink.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache of a budget of 10 pages; the built index of 1,300,000 uniform points (20 pages) on a pool of one worker;
    ///   pages 0 to 9 on the GPU at step 0, which fill the budget; a hook that holds the worker's next read.
    ///
    /// Steps:
    /// - In a frame: ask for pages 10 to 19 at step 1 (10 reads; the worker holds the first); ask for pages 0 to 9 at step
    ///   1, whose pages hold more points while the cache has no room. Let the reads go and wait for them; in the next frame,
    ///   ask for pages 0 to 9 at step 1 again.
    ///
    /// Expected:
    /// - Ten reads are taken after each round of requests: the nine pages not on the GPU whose reads no worker had taken
    ///   give them to nine of the pages that shrink. In the next frame those nine pages are put again at step 1.
    /// - Without the rule, the pages that shrink find no read, and none is put again.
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
        Assert.Equal(-1, cache.Points.Request(snapshot, 10, Block, step: 1));
        hold.WaitEntered(1);
        for (var page = 11; page < 20; page++)
        {
            Assert.Equal(-1, cache.Points.Request(snapshot, page, Block, step: 1));
        }

        Assert.Equal(10, cache.Points.ReadsInUse);
        for (var page = 0; page < 10; page++)
        {
            Assert.True(cache.Points.Request(snapshot, page, Block, step: 1) >= 0);
        }

        Assert.Equal(10, cache.Points.ReadsInUse);
        hold.Release();
        _ = cache.Points.AwaitReads();
        cache.BeginFrame();
        cache.Unbounded = true;
        for (var page = 0; page < 10; page++)
        {
            _ = cache.Points.Request(snapshot, page, Block, step: 1);
        }

        Assert.Equal(9, cache.Points.Rebuilt);
    }

    /// <summary>
    /// The pages put again and the pages not on the GPU share a frame's upload and the ten reads (design §5.5.2 "送り直し"):
    /// no frame stages more than 4,194,304 B, and no more than ten reads are taken at once, until every page holds the step.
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
    /// - In each frame the bytes staged are at most 4,194,304 and the reads taken at most 10; the 20 pages were put again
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
                Assert.InRange(cache.Points.ReadsInUse, 0, PointPages.ReadSlots);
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
    /// - For blocks of 32,768 and 512 points at steps 1, 3, and 9, mark the positions a page of the step holds by the
    ///   pages' own walk (the block's point k on the GPU is its point k × 104,729 modulo n of the copy), and ask
    ///   <see cref="DrawnPoints"/> for each position.
    ///
    /// Expected:
    /// - The two agree at every position; the first drawn position from each block's start is the one the walk marks first.
    /// </remarks>
    [Theory]
    [InlineData(PointPages.MaxBlockPoints, 1)]
    [InlineData(PointPages.MaxBlockPoints, 3)]
    [InlineData(PointPages.MinBlockPoints, 9)]
    [InlineData(PointPages.MinBlockPoints, 3)]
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
        private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(30);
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
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _entered) >= count, Watchdog), $"{count} reads did not come in 30 s.");

        public void Release() => _release.Set();

        public void Dispose()
        {
            _release.Set();
            _release.Dispose();
        }
    }
}
