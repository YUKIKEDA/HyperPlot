namespace HyperPlot.Tests;

/// <summary>The keys, the map to shares, and the test of one element of the element index (design §3.4 "要素の索引", row R3e3).</summary>
public sealed class ElementKeyTests
{
    /// <summary>The group of a size takes the two levels whose cells hold it, and its cells reach at least half of the size.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Sizes 1, 0.3, 0.25, a little more than 0.25, 2^-9, 2^-26, 2^-40, and 0 on one axis, and 0.3 on the other.
    ///
    /// Steps:
    /// - Make the key of an element of each size at the lower end of the range.
    ///
    /// Expected:
    /// - The group is ⌊L / 2⌋ for the deepest level L up to 26 with 2^-L no less than the size: 0, 0, 1, 0, 4, 13, 13, and 13.
    /// - The reach is half a cell of the level 2 × the group, no less than half the size.
    /// - Both edges in the other order give the same key.
    /// </remarks>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(0.3, 0)]
    [InlineData(0.25, 1)]
    [InlineData(0.25000000000000006, 0)]
    [InlineData(0.001953125, 4)]
    [InlineData(1.4901161193847656E-08, 13)]
    [InlineData(9.094947017729282E-13, 13)]
    [InlineData(0, 13)]
    public void Of_Size_TakesTheGroupOfItsLevel(double size, int group)
    {
        var (low, high) = (0.0, size);
        var wide = ElementKey.Of(low, 0.1, high, 0.4);
        var tall = ElementKey.Of(0.1, low, 0.4, high);
        Assert.Equal((ulong)(group * ElementKey.GroupsPerAxis), wide >> ElementKey.GroupShift);
        Assert.Equal((ulong)group, tall >> ElementKey.GroupShift);
        Assert.Equal(0.5 * Math.Pow(4, -group), ElementKey.ReachX(wide));
        Assert.Equal(0.5 * Math.Pow(4, -group), ElementKey.ReachY(tall));
        Assert.Equal(0.5, ElementKey.ReachY(wide));
        Assert.True(ElementKey.ReachX(wide) >= size / 2);
        Assert.Equal(ElementKey.Of(low, 0.1, high, 0.4), ElementKey.Of(high, 0.4, low, 0.1));
    }

    /// <summary>The keys and the shares made four at a time are those made one by one.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,003 seeded elements, whose sizes are of every power of two from 2^-40 to 1; and elements with edges at and past the
    ///   ends of the range, infinite, NaN, and of sizes at a power of two and a rounding past it.
    /// - The ranges of [3, 11] and of the whole double.
    ///
    /// Steps:
    /// - Make the keys with Fill and with Of, and the shares with ToShares and with ShareOf.
    ///
    /// Expected:
    /// - The same keys, all of a group that exists, and the same doubles.
    /// </remarks>
    [Fact]
    public void Fill_AnyElements_MakesTheKeysOfOneByOne()
    {
        const int Count = 1_003;
        var random = new Random(34);
        double[][] edges = [new double[Count], new double[Count], new double[Count], new double[Count]];
        double[] special =
        [
            0,
            1,
            -0.0,
            1.0000000000000002,
            -1,
            2,
            double.NaN,
            double.PositiveInfinity,
            double.NegativeInfinity,
            0.25,
            0.25000000000000006,
            1e300,
        ];
        for (var i = 0; i < Count; i++)
        {
            for (var axis = 0; axis < 2; axis++)
            {
                edges[axis][i] = i < 500 ? special[random.Next(special.Length)] : random.NextDouble();
                edges[axis + 2][i] = i < 500 ? special[random.Next(special.Length)] : edges[axis][i] - Math.Pow(2, -40 * random.NextDouble());
            }
        }

        var keys = new ulong[Count];
        ElementKey.Fill(edges[0], edges[1], edges[2], edges[3], keys);
        for (var i = 0; i < Count; i++)
        {
            Assert.Equal(ElementKey.Of(edges[0][i], edges[1][i], edges[2][i], edges[3][i]), keys[i]);
            Assert.InRange(keys[i] >> ElementKey.GroupShift, 0UL, (ulong)ElementKey.GroupCount - 1);
        }

        foreach (var range in (ScaleRange[])[new(0, 3, 11), new(0, double.MinValue, double.MaxValue)])
        {
            var axis = new ElementAxis(range);
            var shares = edges[0].ToArray();
            axis.ToShares(shares);
            for (var i = 0; i < Count; i++)
            {
                Assert.Equal(BitConverter.DoubleToInt64Bits(axis.ShareOf(edges[0][i])), BitConverter.DoubleToInt64Bits(shares[i]));
            }
        }
    }

    /// <summary>The differences read several at a time are those of one value at a time, for every type and origin.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,003 seeded values of each stored type over its whole range, with NaN and infinities among the floating ones.
    /// - The origins 0, −7, 2^40, and the ends of long.
    ///
    /// Steps:
    /// - Read the bytes of the values, and compare with ScaleSpace.Difference.
    /// - Ask whether runs of 1 to 13 finite values, with and without one NaN or infinity at each place, are finite.
    ///
    /// Expected:
    /// - The same doubles, and a run is finite exactly when it has no such value.
    /// </remarks>
    [Fact]
    public void Read_StoredValues_AreTheDifferencesOfOneByOne()
    {
        const int Count = 1_003;
        var bytes = new byte[Count * sizeof(long)];
        new Random(35).NextBytes(bytes);
        foreach (var origin in (long[])[0, -7, 1L << 40, long.MinValue, long.MaxValue])
        {
            Check<byte>(StoredKind.Byte, origin);
            Check<int>(StoredKind.Int32, origin);
            Check<long>(StoredKind.Int64, origin);
            Check<float>(StoredKind.Single, origin);
            Check<double>(StoredKind.Double, origin);
        }

        for (var length = 1; length <= 13; length++)
        {
            var values = Enumerable.Repeat(1.7e308, length).ToArray();
            Assert.True(ElementDifferences.AreFinite(values));
            for (var at = 0; at < length; at++)
            {
                foreach (var wrong in (double[])[double.NaN, double.PositiveInfinity, double.NegativeInfinity])
                {
                    var held = values.ToArray();
                    held[at] = wrong;
                    Assert.False(ElementDifferences.AreFinite(held));
                }
            }
        }

        void Check<T>(StoredKind kind, long origin)
            where T : unmanaged, System.Numerics.INumber<T>
        {
            var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, T>(bytes)[..Count].ToArray();
            if (kind is StoredKind.Single or StoredKind.Double)
            {
                (values[3], values[4], values[5]) = (T.CreateTruncating(double.NaN), T.CreateTruncating(double.PositiveInfinity), -T.Zero);
            }

            var read = new double[Count];
            ElementDifferences.Read(kind, System.Runtime.InteropServices.MemoryMarshal.AsBytes<T>(values), origin, read);
            for (var i = 0; i < Count; i++)
            {
                Assert.Equal(ScaleSpace.Difference(values[i], origin), read[i]);
            }
        }
    }

    /// <summary>The cell of a key's level holds the center of its element.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,000 seeded elements of no size, and the corners of the range, a share a little past 1, and NaN.
    ///
    /// Steps:
    /// - Take the cell of each level of 0 to 28 that holds the key, and its place.
    ///
    /// Expected:
    /// - The center lies in the cell. The upper corner is in the last cell, and NaN in the first.
    /// </remarks>
    [Fact]
    public void PlaceOf_CellOfAnyLevel_HoldsTheCenter()
    {
        var random = new Random(31);
        for (var n = 0; n < 1_000; n++)
        {
            var (x, y) = (random.NextDouble(), random.NextDouble());
            var key = ElementKey.Of(x, y, x, y);
            for (var level = 0; level <= ElementKey.Bits; level++)
            {
                var (left, low, side) = ElementKey.PlaceOf(ElementKey.CellOf(key, level), level);
                Assert.Equal(Math.Pow(2, -level), side);
                Assert.True(
                    x >= left && x < left + side && y >= low && y < low + side,
                    $"({x}, {y}) is not in the cell at ({left}, {low}) of {side}."
                );
            }
        }

        const double Last = 1 - (1.0 / (1 << 28));
        Assert.Equal((Last, Last, 1.0 / (1 << 28)), ElementKey.PlaceOf(ElementKey.Of(1, 1, 1, 1.0000000000000002), 28));
        Assert.Equal((0, 0, 1.0 / (1 << 28)), ElementKey.PlaceOf(ElementKey.Of(double.NaN, 0, 0, double.NaN), 28));
    }

    /// <summary>The level of two keys is the deepest one whose cells hold both.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,000 seeded pairs of keys of one group.
    ///
    /// Steps:
    /// - Compare the cells of the pair at the level, and at the next one.
    ///
    /// Expected:
    /// - The cells are the same at the level and differ at the next. Equal keys have the level 28.
    /// </remarks>
    [Fact]
    public void CommonLevel_PairOfKeys_IsTheDeepestSharedCell()
    {
        var random = new Random(32);
        for (var n = 0; n < 1_000; n++)
        {
            var a = (ulong)random.NextInt64(1L << 56);
            var b = a ^ (ulong)random.NextInt64(1, 1L << random.Next(1, 56));
            var level = ElementKey.CommonLevel(a, b);
            Assert.Equal(ElementKey.CellOf(a, level), ElementKey.CellOf(b, level));
            Assert.NotEqual(ElementKey.CellOf(a, level + 1), ElementKey.CellOf(b, level + 1));
            Assert.Equal(ElementKey.Bits, ElementKey.CommonLevel(a, a));
        }
    }

    /// <summary>An element that only touches the view is a hit, and one that passes a corner by is not.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The view from (0, 0) to (10, 10), and the same view without ends on y.
    ///
    /// Steps:
    /// - Test segments: through the corner (0, 10), past it by 0.001, ending on an edge and on a corner, across the whole
    ///   view, of no length inside and outside, vertical and horizontal beside and along an edge.
    /// - Test rectangles with a corner on the view's corner, around the view, and beside it, with their edges in both orders.
    ///
    /// Expected:
    /// - The touches are hits and the others are not.
    /// </remarks>
    [Theory]
    [InlineData("Segment", -5, 5, 5, 15, true)]
    [InlineData("Segment", -5, 5.001, 5, 15.001, false)]
    [InlineData("Segment", 5, 15.001, -5, 5.001, false)]
    [InlineData("Segment", 5, -5, 15, 5, true)]
    [InlineData("Segment", 5.001, -5, 15.001, 5, false)]
    [InlineData("Segment", 15, 5, 10, 5, true)]
    [InlineData("Segment", 13, 17, 10, 10, true)]
    [InlineData("Segment", -100, -90, 100, 90, true)]
    [InlineData("Segment", 3, 3, 3, 3, true)]
    [InlineData("Segment", 11, 3, 11, 3, false)]
    [InlineData("Segment", 10, -5, 10, 20, true)]
    [InlineData("Segment", 10.5, -5, 10.5, 20, false)]
    [InlineData("Segment", -5, 0, 20, 0, true)]
    [InlineData("Rect", 10, 10, 12, 12, true)]
    [InlineData("Rect", 12, 12, 10, 10, true)]
    [InlineData("Rect", 12, 12, 10.001, 10.001, false)]
    [InlineData("Rect", -5, 15, 15, -5, true)]
    [InlineData("Rect", -5, 5, 5, 15, true)]
    [InlineData("Rect", -5, 11, 5, 15, false)]
    public void Test_ElementAtTheEdgeOfAView_HitsWhenItTouches(string kind, double x0, double y0, double x1, double y1, bool hits)
    {
        var parsed = Enum.Parse<ElementKind>(kind);
        Assert.Equal(hits, ElementHit.Test(parsed, x0, y0, x1, y1, new SpatialRect(0, 10, 0, 10)));
        Assert.Equal(hits, ElementHit.Test(parsed, x1, y1, x0, y0, new SpatialRect(0, 10, 0, 10)));
        var tall = new SpatialRect(0, 10, double.NegativeInfinity, double.PositiveInfinity);
        Assert.Equal(Math.Max(x0, x1) >= 0 && Math.Min(x0, x1) <= 10, ElementHit.Test(parsed, x0, y0, x1, y1, tall));
    }

    /// <summary>The map to shares keeps the order of values, whatever the range.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The ranges [0, 1), of ticks, of one value, of the least double, and of the whole double.
    ///
    /// Steps:
    /// - Map the ends, and 1,000 seeded values of each range in ascending order.
    ///
    /// Expected:
    /// - The lower end is 0 and the upper at most a rounding past 1; the shares never fall; and an end of a view at the
    ///   range's end is infinite.
    /// </remarks>
    [Theory]
    [InlineData(0.0, 0.7)]
    [InlineData(0.0, 86_400e7)]
    [InlineData(0.25, 0.25)]
    [InlineData(0.0, double.Epsilon)]
    [InlineData(double.MinValue, double.MaxValue)]
    public void ShareOf_AnyRange_KeepsTheOrder(double lower, double upper)
    {
        var axis = new ElementAxis(new ScaleRange(0, lower, upper));
        Assert.Equal(0, axis.ShareOf(lower));
        Assert.InRange(axis.ShareOf(upper), 0, 1 + 1e-15);
        Assert.Equal((double.NegativeInfinity, double.PositiveInfinity), axis.SharesOf(lower, upper));
        var random = new Random(33);
        var values = Enumerable.Range(0, 1_000).Select(_ => random.NextDouble()).Select(t => (lower * (1 - t)) + (upper * t)).Order().ToArray();
        for (var i = 1; i < values.Length; i++)
        {
            Assert.True(axis.ShareOf(values[i - 1]) <= axis.ShareOf(values[i]));
        }
    }
}
