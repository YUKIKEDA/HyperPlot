namespace HyperPlot.Tests;

/// <summary>The build of an octree against its definition (design §13.3, row K2).</summary>
[Collection("Large data")]
public sealed class OctreeIndexTests
{
    /// <summary>The octree has the nodes and the points of the definition, for every shape of data.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Seeded points of a kind, or none; leaves of 8 points, a grid of 4 cells a side, buckets of 48 points.
    ///
    /// Steps:
    /// - Build the octree, and make the reference from the definition with lists.
    ///
    /// Expected:
    /// - The same nodes in the same order: level, cube, and rows. So every finite point is in exactly one node.
    /// - The other rows are counted as excluded.
    /// </remarks>
    [Theory]
    [InlineData("uniform", 0)]
    [InlineData("uniform", 1)]
    [InlineData("uniform", 8)]
    [InlineData("uniform", 9)]
    [InlineData("uniform", 6_000)]
    [InlineData("clusters", 6_000)]
    [InlineData("duplicates", 3_000)]
    [InlineData("holes", 3_000)]
    [InlineData("plane", 3_000)]
    [InlineData("one place", 1_000)]
    public void Build_AnyData_MakesTheNodesOfTheDefinition(string kind, int count)
    {
        var data = OctreeData.Make(kind, count, seed: 31);
        using var built = OctreeBuilt.Of(data);
        AssertIsReference(built.Snapshot, data, OctreeBuilt.Small);
    }

    /// <summary>The buckets are a matter of the work: their size and the number of workers change nothing in the octree.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 6,000 seeded points in clusters of many depths and at repeated positions.
    ///
    /// Steps:
    /// - Build with 1, 3, and 8 workers; with buckets of 100 points and with one bucket for all.
    ///
    /// Expected:
    /// - Each octree is the reference. With the same constants, the tables and the copies are equal to the last bit.
    /// </remarks>
    [Theory]
    [InlineData("clusters")]
    [InlineData("duplicates")]
    public void Build_AnyWorkersAndBuckets_MakesOneOctree(string kind)
    {
        var data = OctreeData.Make(kind, 6_000, seed: 32);
        using var one = OctreeBuilt.Of(data, workers: 1);
        foreach (var workers in (int[])[3, 8])
        {
            using var other = OctreeBuilt.Of(data, workers: workers);
            Assert.Equal(one.Snapshot.Nodes.ToArray(), other.Snapshot.Nodes.ToArray());
            var count = (int)one.Snapshot.PointCount;
            Assert.Equal(one.Snapshot.Rows(0, count).ToArray(), other.Snapshot.Rows(0, count).ToArray());
            Assert.Equal(one.Snapshot.Positions(0, count).ToArray(), other.Snapshot.Positions(0, count).ToArray());
        }

        foreach (var target in (int[])[100, 1 << 20])
        {
            var tuning = OctreeBuilt.Small with { BucketTarget = target };
            using var other = OctreeBuilt.Of(data, tuning);
            AssertIsReference(other.Snapshot, data, tuning);
        }
    }

    /// <summary>The cells inside a node tell where the points of each of its cubes begin, and the least row of each.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 60,000 seeded points of a kind, in nodes of up to 4,096 points.
    ///
    /// Steps:
    /// - For each node and each depth of its cells, put the node's points into the cubes by dividing their positions.
    ///
    /// Expected:
    /// - Each cell begins after the points of the cubes before it, and has the least row of its own, or none.
    /// - Some node has cells of depth 2.
    /// </remarks>
    [Theory]
    [InlineData("uniform")]
    [InlineData("clusters")]
    [InlineData("holes")]
    [InlineData("one place")]
    public void Cells_AnyNode_TellWhereItsCubesBegin(string kind)
    {
        var tuning = OctreeBuilt.Small with { LeafCapacity = 2_000, ThinningBits = 4, BucketTarget = 16_000 };
        using var built = OctreeBuilt.Of(OctreeData.Make(kind, 60_000, seed: 36), tuning);
        var deepest = 0;
        for (var number = 0; number < built.Snapshot.Nodes.Length; number++)
        {
            var node = built.Snapshot.Nodes[number];
            var positions = built.Snapshot.Positions(node.First, node.Count);
            var rows = built.Snapshot.Rows(node.First, node.Count);
            var cells = built.Snapshot.Cells(number);
            var depth = 0;
            for (var above = 0; above < cells.Length; depth++)
            {
                var side = 1 << depth;
                var length = (1L << 31) / side;
                var counts = new int[side * side * side];
                var least = Enumerable.Repeat(uint.MaxValue, counts.Length).ToArray();
                for (var i = 0; i < positions.Length; i++)
                {
                    var (x, y, z) = (positions[i].X / length, positions[i].Y / length, positions[i].Z / length);
                    var cube = 0L;
                    for (var half = side / 2; half > 0; half /= 2)
                    {
                        cube = (8 * cube) + ((x / half) % 2) + (2 * ((y / half) % 2)) + (4 * ((z / half) % 2));
                    }

                    counts[cube]++;
                    least[cube] = Math.Min(least[cube], rows[i]);
                }

                var start = 0;
                for (var cube = 0; cube < counts.Length; cube++)
                {
                    Assert.Equal(new OctreeCell(start, least[cube]), cells[above + cube]);
                    start += counts[cube];
                }

                above += counts.Length;
            }

            deepest = Math.Max(deepest, depth - 1);
        }

        Assert.Equal(kind == "one place" ? 0 : 2, deepest);
    }

    /// <summary>The constants of the library make a tree of the same definition, with the seed deciding which points a node keeps.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 seeded points in clusters, and the constants of <see cref="OctreeTuning.Default"/>.
    ///
    /// Steps:
    /// - Build with the default seed and with another one.
    ///
    /// Expected:
    /// - Both are the reference of their seed. The first nodes keep different rows.
    /// </remarks>
    [Fact]
    public void Build_DefaultConstants_MakesTheNodesOfTheDefinition()
    {
        var data = OctreeData.Make("clusters", 200_000, seed: 33);
        var other = OctreeTuning.Default with { Seed = 2 };
        using var first = OctreeBuilt.Of(data, OctreeTuning.Default);
        using var second = OctreeBuilt.Of(data, other);
        AssertIsReference(first.Snapshot, data, OctreeTuning.Default);
        AssertIsReference(second.Snapshot, data, other);
        Assert.NotEqual(RowsOf(first.Snapshot, 0), RowsOf(second.Snapshot, 0));
    }

    /// <summary>The columns' types and the axes' transforms decide the values, and the octree is that of the values.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 4,096 rows: x is a uniform column 0 to 4,095, y an integer column of the squares' last 12 bits, z a column of
    ///   float with a transform that squares. The rows asked for are 100 to 4,000.
    ///
    /// Steps:
    /// - Build the octree of the columns, and one of three columns of double that hold the same values.
    ///
    /// Expected:
    /// - Equal nodes, rows, and positions. The rows are those of the columns.
    /// </remarks>
    [Fact]
    public void Build_ColumnsOfOtherTypes_ReadsTheirValues()
    {
        const int Count = 4_096;
        var y = Enumerable.Range(0, Count).Select(i => (i * i) % Count).ToArray();
        var z = Enumerable.Range(0, Count).Select(i => (float)(i % 64)).ToArray();
        Column[] mixed = [Column.UniformInteger(0, 1, Count), Column.Wrap(y), Column.Wrap(z)];
        Column[] plain =
        [
            Column.Wrap(Enumerable.Range(0, Count).Select(i => (double)i).ToArray()),
            Column.Wrap(y.Select(v => (double)v).ToArray()),
            Column.Wrap(Enumerable.Range(0, Count).Select(i => (double)((i % 64) * (i % 64))).ToArray()),
        ];
        var rows = new RowRange(100, 4_000);
        using var left = OctreeBuilt.Over(mixed, input: OctreeBuilt.InputOf(mixed) with { Rows = rows, ZTransform = new PowTransform(2) });
        using var right = OctreeBuilt.Over(plain, input: OctreeBuilt.InputOf(plain) with { Rows = rows });
        Assert.Equal(3_900, left.Snapshot.PointCount);
        Assert.Equal(right.Snapshot.Nodes.ToArray(), left.Snapshot.Nodes.ToArray());
        Assert.Equal(right.Snapshot.Rows(0, 3_900).ToArray(), left.Snapshot.Rows(0, 3_900).ToArray());
        Assert.Equal(right.Snapshot.Positions(0, 3_900).ToArray(), left.Snapshot.Positions(0, 3_900).ToArray());
        Assert.Equal(100, left.Snapshot.RowOf(0));
        Assert.Equal(new ScaleRange(100, 0, 3_899), left.Snapshot.XRange);
    }

    /// <summary>The place of a value with 32 more bits begins with its grid cell, so a point's position lies in its cube.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Four ranges: of width 1, of a width that is not a power of two, of one value, and wider than a double holds.
    ///
    /// Steps:
    /// - Take the cell and the finer place of 10,000 seeded values and of both ends.
    ///
    /// Expected:
    /// - The place without its lower 32 bits is the cell, and the places do not fall while the values rise.
    /// </remarks>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(-3.7, 11.9)]
    [InlineData(2.5, 2.5)]
    [InlineData(-1.7e308, 1.6e308)]
    public void FineCellOfDifference_AnyValue_BeginsWithTheCell(double lower, double upper)
    {
        var axis = new SpatialAxis(new ScaleRange(0, lower, upper), OctreePosition.GridBits);
        var random = new Random(34);
        double[] values = [lower, .. Enumerable.Range(0, 10_000).Select(_ => Between(random.NextDouble())).Order(), upper];
        var before = 0UL;
        foreach (var value in values)
        {
            var place = axis.FineCellOfDifference(value);
            Assert.Equal(axis.CellOfDifference(value), place >> 32);
            Assert.True(place >= before);
            before = place;
        }

        double Between(double share) => (lower * (1 - share)) + (upper * share);
    }

    /// <summary>The numbers of the shuffle are those that the generator SplitMix64 is published with.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The first two outputs of SplitMix64 from the state 0, as its reference implementation gives them.
    ///
    /// Steps:
    /// - Take the number of the places 0 and 0x9E3779B97F4A7C15, the states before the two outputs.
    ///
    /// Expected:
    /// - Those outputs.
    /// </remarks>
    [Fact]
    public void Mix_StatesOfSplitMix64_GivesItsOutputs()
    {
        Assert.Equal(0xE220A8397B1DCDAFUL, SplitMix64.Mix(0));
        Assert.Equal(0x6E789E6AA1B965F4UL, SplitMix64.Mix(0x9E3779B97F4A7C15));
    }

    /// <summary>The sort of a bucket is stable, whatever bits the keys differ in.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 0 to 5,000 seeded points whose keys differ in the low 6 bits, in bits 30 to 40, or in all 63 bits.
    ///
    /// Steps:
    /// - Sort them, and sort them with LINQ, which keeps the order of equal keys.
    ///
    /// Expected:
    /// - The same order.
    /// </remarks>
    [Theory]
    [InlineData(0x3FUL)]
    [InlineData(0x1FF_C000_0000UL)]
    [InlineData(0x7FFF_FFFF_FFFF_FFFFUL)]
    public void Sort_AnyKeys_KeepsTheOrderOfEqualOnes(ulong mask)
    {
        var random = new Random(35);
        foreach (var count in (int[])[0, 1, 2, 32, 33, 300, 5_000])
        {
            var items = new OctreeItem[count];
            for (var i = 0; i < count; i++)
            {
                items[i] = new OctreeItem((ulong)random.NextInt64() & mask, new OctreePoint(default, (uint)i));
            }

            var expected = items.OrderBy(item => item.Key).ToArray();
            OctreeSorter.Sort(items, new OctreeItem[count]);
            Assert.Equal(expected, items);
        }
    }

    private static List<int> RowsOf(OctreeSnapshot snapshot, int node)
    {
        var (first, count) = (snapshot.Nodes[node].First, snapshot.Nodes[node].Count);
        return [.. snapshot.Rows(first, count).ToArray().Select(row => (int)row).Order()];
    }

    private static void AssertIsReference(OctreeSnapshot snapshot, OctreeData data, OctreeTuning tuning)
    {
        var expected = OctreeReference.Of(data, tuning).Nodes;
        var finite = Enumerable.Range(0, data.Count).Count(data.IsFinite);
        Assert.Equal((finite, data.Count - finite), (snapshot.PointCount, snapshot.ExcludedCount));
        Assert.Equal(expected.Count, snapshot.Nodes.Length);
        var taken = new bool[finite];
        for (var i = 0; i < expected.Count; i++)
        {
            var node = snapshot.Nodes[i];
            var cube = (Unspread(node.Code, 0), Unspread(node.Code, 1), Unspread(node.Code, 2));
            Assert.Equal((expected[i].Level, expected[i].Cube), (node.Level, cube));
            Assert.Equal(expected[i].Rows, RowsOf(snapshot, i));

            var end = expected[i].End;
            Assert.Equal(end, node.SubtreeEnd);
            Assert.Equal(expected[i..end].Min(below => below.Rows.Min()), (int)node.LeastRow);
            taken.AsSpan((int)node.First, node.Count).Fill(true);
            AssertPositions(snapshot, node, data);
        }

        Assert.DoesNotContain(false, taken);
    }

    // A position is the point's place in the cube, cut to the units the node says, and the points are in the order of the keys.
    private static void AssertPositions(OctreeSnapshot snapshot, in OctreeNode node, OctreeData data)
    {
        var rows = snapshot.Rows(node.First, node.Count);
        var positions = snapshot.Positions(node.First, node.Count);
        var units = Math.ScaleB(1, 31 + node.Level);
        var before = (Key: 0UL, Row: 0u);
        for (var i = 0; i < rows.Length; i++)
        {
            var row = (int)rows[i];
            AssertPosition(Unspread(node.Code, 0), positions[i].X, data.X[row], units, node.Coarseness);
            AssertPosition(Unspread(node.Code, 1), positions[i].Y, data.Y[row], units, node.Coarseness);
            AssertPosition(Unspread(node.Code, 2), positions[i].Z, data.Z[row], units, node.Coarseness);
            var (x, y, z) = OctreeReference.CubeOf(data, row, 21);
            var after = (Key: Spread(x) | (Spread(y) << 1) | (Spread(z) << 2), Row: rows[i]);
            Assert.True(i == 0 || before.CompareTo(after) < 0);
            before = after;
        }
    }

    private static void AssertPosition(long cube, int position, double share, double units, int coarseness)
    {
        // The upper end of the range is the one point that lies on the far face of its cube.
        var place = (share * units) - (cube * Math.ScaleB(1, 31));
        Assert.InRange(position, 0, int.MaxValue);
        Assert.InRange(place - position, 0, share == 1 ? 1 << coarseness : Math.BitDecrement((double)(1 << coarseness)));
    }

    private static long Unspread(ulong code, int axis)
    {
        var value = 0L;
        for (var bit = 0; bit < 21; bit++)
        {
            value |= (long)((code >> ((3 * bit) + axis)) & 1) << bit;
        }

        return value;
    }

    private static ulong Spread(long value)
    {
        var code = 0UL;
        for (var bit = 0; bit < 21; bit++)
        {
            code |= (ulong)((value >> bit) & 1) << (3 * bit);
        }

        return code;
    }
}
