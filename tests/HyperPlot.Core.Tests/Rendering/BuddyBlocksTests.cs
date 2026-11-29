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
}
