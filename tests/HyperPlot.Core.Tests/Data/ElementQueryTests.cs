using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>The queries of a finished element index against a count that reads every element (design §3.4 "要素の索引", row R3e3).</summary>
[Collection("Large data")]
public sealed class ElementQueryTests
{
    // Half of each axis, with no edge on an edge of a cell.
    private static readonly ElementData.Box Half = new(1_100_000, 3_200_000, 1_000_000, 3_100_000);

    /// <summary>The exact count is the count of every element one by one, the bound is no less, and the ranges of both hold every element in view.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 6,000 seeded elements of a shape: rectangles, sizes of every power of two, thin tall bars, segments, vertical rules,
    ///   clusters, 256 repeated rectangles, points of no size, and one rectangle 6,000 times. One element in 50 has an edge
    ///   that is NaN or infinite.
    /// - Leaves of 8 elements in buckets of about 200, and the leaves of the engine (256) in one bucket a group.
    ///
    /// Steps:
    /// - Ask 120 seeded views: larger than the data, beside it, zoomed on one axis, of no size, and with edges on elements' edges.
    /// - Ask each with the exact query, and with the bound with pixels of no size and of a 1000th of the view.
    ///
    /// Expected:
    /// - The exact count is the reference's, which decides each element with integers.
    /// - The bound is no less, and it reads no element.
    /// - The ranges are in ascending order and do not overlap; every element the reference finds is in one of them; and a
    ///   range marked as inside holds no other.
    /// - The counts of the bound's ranges add up to the bound.
    /// </remarks>
    [Theory]
    [InlineData("rects")]
    [InlineData("sizes")]
    [InlineData("bars")]
    [InlineData("segments")]
    [InlineData("long-segments")]
    [InlineData("rules")]
    [InlineData("points")]
    [InlineData("clusters")]
    [InlineData("duplicates")]
    [InlineData("one-place")]
    public void Count_SeededViews_AgreesWithEveryElement(string shape)
    {
        var data = ElementData.Make(shape, 6_000, seed: 834);
        for (var i = 0; i < data.Count; i += 50)
        {
            var edges = ((i / 50) % 4) switch
            {
                0 => data.X0,
                1 => data.Y0,
                2 => data.X1,
                _ => data.Y1,
            };
            edges[i] = ((i / 50) % 3) switch
            {
                0 => double.NaN,
                1 => double.PositiveInfinity,
                _ => double.NegativeInfinity,
            };
        }

        foreach (var tuning in (ElementIndexTuning[])[ElementBuilt.Small, ElementIndexTuning.Default])
        {
            using var built = ElementBuilt.Of(data, tuning);
            var snapshot = built.Snapshot;
            Assert.Equal((5_880, 120), (snapshot.ElementCount, snapshot.ExcludedCount));
            var rows = ElementBuilt.RowsOf(snapshot);
            var ranges = new ElementRange[data.Count];
            foreach (var view in data.Views(120, seed: 21))
            {
                var hits = new bool[data.Count];
                for (var i = 0; i < hits.Length; i++)
                {
                    hits[i] = data.Hits(i, view);
                }

                var expected = hits.LongCount(hit => hit);
                var rect = view.From(snapshot);
                var exact = snapshot.CountExact(rect, long.MaxValue, ranges);
                Assert.Equal((expected, false), (exact.Elements, exact.IsOverLimit));
                AssertHoldsEveryHit(hits, view, rows, ranges.AsSpan(0, exact.Ranges));

                foreach (var pixels in (double[])[0, 1000])
                {
                    var (width, height) = pixels == 0 ? (0, 0) : ((rect.XMax - rect.XMin) / pixels, (rect.YMax - rect.YMin) / pixels);
                    var bound = snapshot.CountAtMost(rect, width, height, long.MaxValue, ranges);
                    Assert.True(bound.Elements >= expected, $"{view}: the bound {bound.Elements} is less than {expected}.");
                    Assert.Equal((0, false), (bound.Tested, bound.IsOverLimit));
                    Assert.Equal(bound.Elements, AssertHoldsEveryHit(hits, view, rows, ranges.AsSpan(0, bound.Ranges)));
                }
            }
        }
    }

    /// <summary>A query says that the count is past the limit exactly when it is, and stops there.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 20,000 seeded rectangles and segments, in leaves of 256 elements.
    /// - 60 seeded views, of which those with fewer than 2 elements are passed over.
    ///
    /// Steps:
    /// - Ask the exact query with a limit of one below, at, and one above the count of the reference, and with 0.
    /// - Ask the bound with a limit at and one below the bound it gives without a limit.
    ///
    /// Expected:
    /// - The limit below and 0: past the limit, and the count returned is more than the limit and at most the whole count.
    /// - The limit at and above: not past it, and the count is the reference's.
    /// - The bound: past the limit below it, and the same bound at it.
    /// </remarks>
    [Theory]
    [InlineData("sizes")]
    [InlineData("segments")]
    public void Count_LimitAroundTheCount_IsPastItExactlyWhenTheCountIs(string shape)
    {
        var data = ElementData.Make(shape, 20_000, seed: 5);
        using var built = ElementBuilt.Of(data, ElementIndexTuning.Default with { BucketTarget = 2_000 });
        var snapshot = built.Snapshot;
        var asked = 0;
        foreach (var view in data.Views(60, seed: 6))
        {
            var rect = view.From(snapshot);
            var count = data.CountHits(view);
            if (count < 2)
            {
                continue;
            }

            asked++;
            foreach (var limit in (long[])[0, count - 1])
            {
                var over = snapshot.CountExact(rect, limit, default);
                Assert.True(over.IsOverLimit);
                Assert.InRange(over.Elements, limit + 1, count);
            }

            foreach (var limit in (long[])[count, count + 1])
            {
                var within = snapshot.CountExact(rect, limit, default);
                Assert.Equal((count, false), (within.Elements, within.IsOverLimit));
            }

            var bound = snapshot.CountAtMost(rect, 0, 0, long.MaxValue, default).Elements;
            var atBound = snapshot.CountAtMost(rect, 0, 0, bound, default);
            Assert.Equal((bound, false), (atBound.Elements, atBound.IsOverLimit));
            Assert.True(snapshot.CountAtMost(rect, 0, 0, bound - 1, default).IsOverLimit);
        }

        Assert.InRange(asked, 20, 63);
    }

    /// <summary>A view that shows many more elements than the limit is answered without reading an element.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 100,000 seeded points of no size in the engine's leaves.
    /// - A view of half of each axis, which holds about 25,000 of them and cuts through many leaves.
    ///
    /// Steps:
    /// - Ask the exact query with a limit of 1,000, and without a limit.
    /// - Ask the bound for the whole range and for the view, with room for one range.
    ///
    /// Expected:
    /// - With the limit: past it, no element tested. Without: fewer than half of the view's elements tested.
    /// - The whole range: every element, from the roots alone, as one range of the whole copy that is inside.
    /// - The view: more ranges than there is room for are counted, and the one there is room for is the first.
    /// </remarks>
    [Fact]
    public void Count_ViewFarPastTheLimit_ReadsNoElement()
    {
        var data = ElementData.Make("points", 100_000, seed: 7);
        using var built = ElementBuilt.Of(data, ElementIndexTuning.Default);
        var snapshot = built.Snapshot;
        var rect = Half.From(snapshot);

        var over = snapshot.CountExact(rect, 1_000, default);
        Assert.Equal((true, 0), (over.IsOverLimit, over.Tested));
        var whole = snapshot.CountExact(rect, long.MaxValue, default);
        Assert.Equal(data.CountHits(Half), whole.Elements);
        Assert.InRange(whole.Tested, 1, whole.Elements / 2);

        var room = new ElementRange[1];
        var infinite = new SpatialRect(double.NegativeInfinity, double.PositiveInfinity, double.NegativeInfinity, double.PositiveInfinity);
        var all = snapshot.CountAtMost(infinite, 0, 0, long.MaxValue, room);
        Assert.Equal((100_000, 1), (all.Elements, all.Ranges));
        Assert.Equal(snapshot.Nodes.Length - snapshot.FirstRoot, all.Cells);
        Assert.Equal(new ElementRange(0, 100_000, Inside: true), room[0]);

        var ranges = new ElementRange[data.Count];
        var full = snapshot.CountAtMost(rect, 0, 0, long.MaxValue, ranges);
        Assert.InRange(full.Ranges, 2, ranges.Length);
        Assert.Equal(full, snapshot.CountAtMost(rect, 0, 0, long.MaxValue, room));
        Assert.Equal(ranges[0], room[0]);
    }

    /// <summary>The work of the bound grows with the outline of the view and not with its elements.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 50,000 and 800,000 points of no size in a uniform square, 16 times as many, in the engine's leaves.
    /// - A view of half of each axis: its outline crosses 4 times as many leaves of the larger data.
    ///
    /// Steps:
    /// - Count the cells that the bound looks at in both.
    ///
    /// Expected:
    /// - The larger data takes at most 6 times as many cells, not 16 times.
    /// - What the bound counts beyond the reference, the leaves on the outline, grows at most 6 times too.
    /// </remarks>
    [Fact]
    public void CountAtMost_SixteenTimesTheElements_LooksAtAboutFourTimesTheCells()
    {
        var cells = new List<long>();
        var extra = new List<long>();
        foreach (var count in (int[])[50_000, 800_000])
        {
            var data = ElementData.Make("points", count, seed: 8);
            using var built = ElementBuilt.Of(data, ElementIndexTuning.Default);
            var bound = built.Snapshot.CountAtMost(Half.From(built.Snapshot), 0, 0, long.MaxValue, default);
            var expected = data.CountHits(Half);
            cells.Add(bound.Cells);
            extra.Add(bound.Elements - expected);
        }

        Assert.InRange(cells[1], cells[0], 6 * cells[0]);
        Assert.InRange(extra[1], extra[0], 6 * extra[0]);
    }

    /// <summary>The queries, the read of the ranges, and taking and giving back the snapshot allocate nothing.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The finished index of 20,000 seeded segments, and one whose y0 is a uniform column, which reads the rows of the elements.
    /// - A view that cuts through leaves.
    ///
    /// Steps:
    /// - Take the snapshot, ask the bound and the exact count with ranges, read the elements and the rows of the first
    ///   range, and give the snapshot back.
    ///
    /// Expected:
    /// - No allocation after the warm-up, and at least one element was tested.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Count_OnTheFramePath_DoesNotAllocate(bool uniform)
    {
        var data = ElementData.Make("segments", 20_000, seed: 9);
        Column[] columns =
        [
            Column.Wrap(data.X0),
            uniform ? Column.Uniform(0, 0.25, data.Count) : Column.Wrap(data.Y0),
            Column.Wrap(data.X1),
            Column.Wrap(data.Y1),
        ];
        using var built = ElementBuilt.Over(columns, ElementBuilt.InputOf(data.Kind, columns));
        var index = built.Index;
        var rect = new ElementData.Box(ElementData.Side / 4, ElementData.Side / 2, 0, ElementData.Side).From(built.Snapshot);
        var ranges = new ElementRange[data.Count];
        var edges = new double[4][];
        for (var edge = 0; edge < edges.Length; edge++)
        {
            edges[edge] = new double[data.Count];
        }

        var rows = new long[data.Count];
        var tested = 0L;
        PerformanceAssert.DoesNotAllocate(() =>
        {
            var snapshot = index.Acquire();
            _ = snapshot.CountAtMost(rect, 0, 0, long.MaxValue, ranges);
            tested = snapshot.CountExact(rect, 1 << 17, ranges).Tested;
            var count = (int)ranges[0].Count;
            snapshot.ReadElements(
                ranges[0].First,
                edges[0].AsSpan(0, count),
                edges[1].AsSpan(0, count),
                edges[2].AsSpan(0, count),
                edges[3].AsSpan(0, count)
            );
            snapshot.ReadRows(ranges[0].First, rows.AsSpan(0, count));
            snapshot.Release();
        });
        Assert.True(tested > 0);
    }

    /// <summary>A view that is not one, and a read outside the elements, throw.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The finished index of 100 seeded rectangles without color values.
    ///
    /// Steps:
    /// - Ask both queries with a NaN end and with a lower end above its upper end.
    /// - Read elements past the end, from a negative position, and into spans of two lengths; read the color values.
    ///
    /// Expected:
    /// - ArgumentException for the views and the spans, ArgumentOutOfRangeException for the positions, and
    ///   InvalidOperationException for the values.
    /// </remarks>
    [Fact]
    public void Query_ArgumentsThatAreNotValid_Throw()
    {
        using var built = ElementBuilt.Of(ElementData.Make("rects", 100, seed: 10));
        var snapshot = built.Snapshot;
        foreach (var rect in (SpatialRect[])[new(double.NaN, 1, 0, 1), new(0, 1, 0, double.NaN), new(2, 1, 0, 1), new(0, 1, 2, 1)])
        {
            Assert.Throws<ArgumentException>(() => snapshot.CountAtMost(rect, 0, 0, 1, default));
            Assert.Throws<ArgumentException>(() => snapshot.CountExact(rect, 1, default));
        }

        var two = new double[2];
        Assert.Throws<ArgumentException>(() => snapshot.ReadElements(0, two, two, two, new double[1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => snapshot.ReadElements(99, two, two, two, two));
        Assert.Throws<ArgumentOutOfRangeException>(() => snapshot.ReadRows(-1, new long[1]));
        Assert.Throws<InvalidOperationException>(() => snapshot.ReadValues(0, two));
    }

    // Returns the number of elements in the ranges.
    private static long AssertHoldsEveryHit(bool[] hits, in ElementData.Box view, long[] rows, ReadOnlySpan<ElementRange> ranges)
    {
        var next = 0L;
        var held = 0L;
        foreach (var range in ranges)
        {
            Assert.True(range.First >= next && range.Count > 0, $"{view}: {range} follows a range that ends at {next}.");
            for (; next < range.First; next++)
            {
                Assert.False(hits[rows[next]], $"{view}: the row {rows[next]} is in no range.");
            }

            for (; next < range.First + range.Count; next++)
            {
                Assert.True(!range.Inside || hits[rows[next]], $"{view}: the row {rows[next]} is not in view.");
            }

            held += range.Count;
        }

        for (; next < rows.Length; next++)
        {
            Assert.False(hits[rows[next]], $"{view}: the row {rows[next]} is in no range.");
        }

        return held;
    }
}
