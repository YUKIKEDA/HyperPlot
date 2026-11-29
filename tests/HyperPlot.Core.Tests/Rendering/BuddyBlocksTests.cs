using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>
/// The destinations of the reads (design §5.5.2 "送り先", Issue #682): a buddy system of power-of-two blocks of 128 points
/// over ten trees of a page each.
/// </summary>
public sealed class BuddyBlocksTests
{
    private const int Trees = PointPages.ReadPages;
    private const int TreeUnits = PointPages.PagePoints / PointPages.ReadUnit;

    /// <summary>
    /// A read takes the least power of two of units of 128 points that holds its points (design §5.5.2 "送り先"): a page of
    /// a step of the ratio 2 takes the units of its points exactly, and a page of no point none.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Units of 128 points.
    ///
    /// Steps:
    /// - Count the units of the points of the case.
    ///
    /// Expected:
    /// - 0 for none; 1 for 1 and for 128, the page of step 9 (1/512); 2 for 129; 256 for the 32,768 of step 1 (1/2); 512 for
    ///   a whole page and for the 46,340 of the ratio √2's step 1; 256 for 16,960, the last page of 33,920 points at step 1.
    /// </remarks>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(128, 1)]
    [InlineData(129, 2)]
    [InlineData(32_768, 256)]
    [InlineData(65_536, 512)]
    [InlineData(46_340, 512)]
    [InlineData(16_960, 256)]
    public void UnitsOf_IsTheLeastPowerOfTwoThatHoldsThePoints(int points, int units) =>
        Assert.Equal(units, BuddyBlocks.UnitsOf(points, PointPages.ReadUnit));

    /// <summary>
    /// The blocks handed out never overlap and never cross a tree, the region holds 5,120 blocks of one unit (the reads of
    /// the least step, design §5.5.2 "読みの記録"), and blocks given back join their buddies again.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A region of 10 trees of 512 units.
    ///
    /// Steps:
    /// - Take blocks of 1 unit until none is free; give every one back; take 10 blocks of 512.
    /// - Give them back; take blocks of 256, 1, 64, 512, 2, and 128 units in turn until none of the six sizes is free,
    ///   marking the units of each; give back every other block, and take a whole tree.
    ///
    /// Expected:
    /// - 5,120 blocks of one unit, each unit once, then −1; after they are given back, the 10 trees are whole again.
    /// - The mixed blocks never share a unit and each lies in one tree, at a multiple of its size; the free units are the
    ///   region's less those handed out; a whole tree is −1 or a tree whose blocks were all given back.
    /// </remarks>
    [Fact]
    public void Blocks_NeverOverlap_AndJoinAgainWhenGivenBack()
    {
        var blocks = new BuddyBlocks(Trees, TreeUnits);
        Assert.Equal(5_120, PointPages.Reads);
        var units = new HashSet<int>();
        for (var at = blocks.Take(1); at >= 0; at = blocks.Take(1))
        {
            Assert.True(units.Add(at));
        }

        Assert.Equal((PointPages.Reads, 0), (units.Count, blocks.FreeUnits));
        foreach (var at in units)
        {
            blocks.Give(at, 1);
        }

        for (var tree = 0; tree < Trees; tree++)
        {
            Assert.Equal(tree * TreeUnits, blocks.Take(TreeUnits));
        }

        Assert.Equal(-1, blocks.Take(1));
        for (var tree = 0; tree < Trees; tree++)
        {
            blocks.Give(tree * TreeUnits, TreeUnits);
        }

        var owner = new int[Trees * TreeUnits];
        var taken = new List<(int At, int Units)>();
        int[] sizes = [256, 1, 64, 512, 2, 128];
        for (int turn = 0, failures = 0; failures < sizes.Length; turn++)
        {
            var size = sizes[turn % sizes.Length];
            var at = blocks.Take(size);
            if (at < 0)
            {
                failures++;
                continue;
            }

            failures = 0;
            Assert.Equal(0, at % size);
            Assert.Equal(at / TreeUnits, (at + size - 1) / TreeUnits);
            for (var u = at; u < at + size; u++)
            {
                Assert.Equal(0, owner[u]);
                owner[u] = taken.Count + 1;
            }

            taken.Add((at, size));
        }

        Assert.Equal((Trees * TreeUnits) - taken.Sum(b => b.Units), blocks.FreeUnits);
        for (var b = 0; b < taken.Count; b += 2)
        {
            blocks.Give(taken[b].At, taken[b].Units);
            Array.Fill(owner, 0, taken[b].At, taken[b].Units);
        }

        var whole = blocks.Take(TreeUnits);
        var empty = Enumerable.Range(0, Trees).Where(t => owner.AsSpan(t * TreeUnits, TreeUnits).IndexOfAnyExcept(0) < 0).ToArray();
        Assert.Equal(empty.Length == 0 ? -1 : empty[0] * TreeUnits, whole);
    }

    /// <summary>
    /// A seeded run of blocks handed out and given back agrees with a plain model of the region at every step (design
    /// §5.5.2 "送り先", PR #693's review): a block is the lowest free run of its units on a multiple of them inside a tree,
    /// blocks never share a unit, and once every block is back the ten trees are whole again.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A region of 10 trees of 512 units, and a model: an array of the units in use.
    ///
    /// Steps:
    /// - 20,000 steps of a generator seeded 693: two in three hand out a block of 1 to 512 units (a power of two drawn at
    ///   random), the rest give back a block handed out, drawn at random. Then give back every block left, and take 10
    ///   blocks of 512.
    ///
    /// Expected:
    /// - Each block handed out begins where the model's lowest free run of its units on a multiple of them does, or both
    ///   say none; the free units agree with the model after every step; the 10 trees come back at 0, 512, ..., 4,608.
    /// </remarks>
    [Fact]
    public void Blocks_AgreeWithAModelOfTheRegion_OverASeededRun()
    {
        var blocks = new BuddyBlocks(Trees, TreeUnits);
        var used = new bool[Trees * TreeUnits];
        var held = new List<(int At, int Units)>();
        var random = new Random(693);
        for (var step = 0; step < 20_000; step++)
        {
            if (held.Count == 0 || random.Next(3) < 2)
            {
                var units = 1 << random.Next(10);
                var at = blocks.Take(units);
                Assert.Equal(LowestFree(used, units), at);
                if (at >= 0)
                {
                    Array.Fill(used, true, at, units);
                    held.Add((at, units));
                }
            }
            else
            {
                var b = random.Next(held.Count);
                blocks.Give(held[b].At, held[b].Units);
                Array.Fill(used, false, held[b].At, held[b].Units);
                held.RemoveAt(b);
            }

            Assert.Equal(used.Count(u => !u), blocks.FreeUnits);
        }

        foreach (var (at, units) in held)
        {
            blocks.Give(at, units);
        }

        for (var tree = 0; tree < Trees; tree++)
        {
            Assert.Equal(tree * TreeUnits, blocks.Take(TreeUnits));
        }
    }

    /// <summary>
    /// A block given back twice, or with other units than it was handed out with, throws in every build rather than
    /// breaking the trees (PR #693's review), and so does a block of units that is not a power of two of at most a tree's.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A region of 10 trees of 512 units; blocks of 4 units at 0 and 4 handed out.
    ///
    /// Steps:
    /// - Give back 8 units at 0 (over both blocks). Give back the block at 0; give it back again. Give back 2 units at 4 (inside the block there), 8 units at 0 (over both),
    ///   and 4 units at 5.
    ///   Take 3 units, and 1,024. Give back the block at 4 with its 4 units.
    ///
    /// Expected:
    /// - The first give of 8 units (whose node holds 0, as both its children are handed out), the second give at 0, and the
    ///   gives with 2 and 8 units throw <see cref="InvalidOperationException"/>; the give at 5
    ///   and the takes of 3 and 1,024 throw <see cref="ArgumentOutOfRangeException"/>; the last give is taken, and the
    ///   region is whole again.
    /// </remarks>
    [Fact]
    public void Give_TwiceOrWithOtherUnits_Throws()
    {
        var blocks = new BuddyBlocks(Trees, TreeUnits);
        Assert.Equal((0, 4), (blocks.Take(4), blocks.Take(4)));
        _ = Assert.Throws<InvalidOperationException>(() => blocks.Give(0, 8));
        blocks.Give(0, 4);
        _ = Assert.Throws<InvalidOperationException>(() => blocks.Give(0, 4));
        _ = Assert.Throws<InvalidOperationException>(() => blocks.Give(4, 2));
        _ = Assert.Throws<InvalidOperationException>(() => blocks.Give(0, 8));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => blocks.Give(5, 4));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => blocks.Take(3));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => blocks.Take(1_024));
        blocks.Give(4, 4);
        Assert.Equal(Trees * TreeUnits, blocks.FreeUnits);
    }

    // The model's block: the lowest run of free units on a multiple of their count; −1 when none is.
    private static int LowestFree(bool[] used, int units)
    {
        for (var at = 0; at < used.Length; at += units)
        {
            if (Array.IndexOf(used, true, at, units) < 0)
            {
                return at;
            }
        }

        return -1;
    }
}
