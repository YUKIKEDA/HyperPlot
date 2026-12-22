using System.Runtime.InteropServices;

namespace HyperPlot.Tests;

/// <summary>The table and the copy that the build of an element index makes (design §3.4 "要素の索引", row R3e3).</summary>
[Collection("Large data")]
public sealed class ElementIndexTests
{
    /// <summary>The table is a tree over the copy: every element is in one leaf, and every box holds its elements.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 5,000 seeded elements of a shape, one in 100 with a NaN edge, in leaves of 8 and buckets of about 200.
    ///
    /// Steps:
    /// - Walk the table from the roots; read the elements and the rows of the copy.
    ///
    /// Expected:
    /// - The roots, and the children of each cell, follow each other in the copy and cover it without a gap.
    /// - A cell with children has 2 to 4 of them, more than 8 elements, and a level above each child's. A leaf has at most 8
    ///   elements, or level 28, one cell of the grid.
    /// - The box of each cell, a share of the ranges rounded outward, holds its elements and passes them by at most 2^-20.
    /// - Each row with finite edges is in the copy once, with its own edges, and in ascending order in a leaf.
    /// </remarks>
    [Theory]
    [InlineData("rects")]
    [InlineData("sizes")]
    [InlineData("segments")]
    [InlineData("rules")]
    [InlineData("clusters")]
    [InlineData("duplicates")]
    [InlineData("one-place")]
    public void Build_SeededElements_MakesATreeOverTheCopy(string shape)
    {
        var data = ElementData.Make(shape, 5_000, seed: 11);
        for (var i = 0; i < data.Count; i += 100)
        {
            data.Y1[i] = double.NaN;
        }

        using var built = ElementBuilt.Of(data);
        var snapshot = built.Snapshot;
        Assert.Equal((4_950, 50), (snapshot.ElementCount, snapshot.ExcludedCount));
        Assert.False(snapshot.IsProvisional);
        var rows = ElementBuilt.RowsOf(snapshot);
        Assert.Equal(Enumerable.Range(0, data.Count).Where(i => i % 100 != 0).Select(i => (long)i), rows.Order());
        var edges = Read(snapshot);
        for (var i = 0; i < rows.Length; i++)
        {
            Assert.Equal(data.X0[rows[i]], edges[0][i] + snapshot.XRange.Origin);
            Assert.Equal(data.Y0[rows[i]], edges[1][i] + snapshot.YRange.Origin);
            Assert.Equal(data.X1[rows[i]], edges[2][i] + snapshot.XRange.Origin);
            Assert.Equal(data.Y1[rows[i]], edges[3][i] + snapshot.YRange.Origin);
        }

        var next = 0L;
        for (var root = snapshot.FirstRoot; root < snapshot.Nodes.Length; root++)
        {
            next = Walk(snapshot, root, next, edges, rows);
        }

        Assert.Equal(snapshot.ElementCount, next);
    }

    /// <summary>The number of workers changes no byte of the table and no element's place.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 40,000 seeded rectangles of every size, with 1, 3, and 8 workers, and twice with 8.
    ///
    /// Steps:
    /// - Build each index and read the bytes of its table and the rows of its copy.
    ///
    /// Expected:
    /// - All four are equal.
    /// </remarks>
    [Fact]
    public void Build_AnyNumberOfWorkers_MakesTheSameBytes()
    {
        var data = ElementData.Make("sizes", 40_000, seed: 12);
        using var first = ElementBuilt.Of(data, workers: 1);
        var rows = ElementBuilt.RowsOf(first.Snapshot);
        foreach (var workers in (int[])[3, 8, 8])
        {
            using var other = ElementBuilt.Of(data, workers: workers);
            Assert.True(
                MemoryMarshal.AsBytes(first.Snapshot.Nodes).SequenceEqual(MemoryMarshal.AsBytes(other.Snapshot.Nodes)),
                $"The tables of 1 and {workers} workers differ."
            );
            Assert.Equal(rows, ElementBuilt.RowsOf(other.Snapshot));
        }
    }

    /// <summary>How the sample cuts the keys into buckets does not change the cells of the table.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 30,000 seeded elements of a shape, with one bucket a group, and with buckets of about 3,000, 100, and 1 elements: the
    ///   last ones are smaller than a leaf.
    ///
    /// Steps:
    /// - Walk each table and note the first element, the count, the key, the level, and the box of each cell.
    ///
    /// Expected:
    /// - The four lists are equal.
    /// </remarks>
    [Theory]
    [InlineData("sizes")]
    [InlineData("clusters")]
    public void Build_AnySizeOfBuckets_MakesTheSameCells(string shape)
    {
        var data = ElementData.Make(shape, 30_000, seed: 13);
        var lists = new List<List<ElementNode>>();
        foreach (var target in (int[])[1 << 20, 3_000, 100, 1])
        {
            using var built = ElementBuilt.Of(data, ElementBuilt.Small with { BucketTarget = target });
            var cells = new List<ElementNode>();
            for (var root = built.Snapshot.FirstRoot; root < built.Snapshot.Nodes.Length; root++)
            {
                Collect(built.Snapshot, root, cells);
            }

            lists.Add(cells);
        }

        Assert.True(lists[0].Count > 3_000);
        Assert.Equal(lists[0], lists[1]);
        Assert.Equal(lists[0], lists[2]);
        Assert.Equal(lists[0], lists[3]);
    }

    /// <summary>The two sides of a bar share one region of the copy, and a uniform column and a baseline take none.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 3,000 bars: x − 0.5 to x + 0.5 of a float column, 0 to a float column, with a column of ints as color values.
    /// - The same bars with a uniform x.
    ///
    /// Steps:
    /// - Build both; look at what the copy was asked for, and read the elements and the values.
    ///
    /// Expected:
    /// - Three regions of values of 4 bytes with the stored x, and two without.
    /// - Every element reads as its bar, and its value is the row's.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Build_Bars_StoreEachColumnOnce(bool uniform)
    {
        const int Count = 3_000;
        var random = new Random(14);
        var ys = Enumerable.Range(0, Count).Select(_ => random.Next(-4096, 4096) / 64f).ToArray();
        var xs = Enumerable.Range(0, Count).Select(i => i * 2f).ToArray();
        var colors = Enumerable.Range(0, Count).Select(i => 7 * i).ToArray();
        Column[] columns = [uniform ? Column.Uniform(0, 2, Count) : Column.Wrap(xs), Column.Wrap(ys), Column.Wrap(colors)];
        var input = new ElementIndexInput
        {
            Kind = ElementKind.Rect,
            X0 = ElementEdge.Of(columns[0], -0.5),
            X1 = ElementEdge.Of(columns[0], 0.5),
            Y0 = ElementEdge.At(0),
            Y1 = ElementEdge.Of(columns[1]),
            Values = columns[2],
            Rows = RowRange.All,
        };
        var allocator = new RecordingCopyAllocator();
        using var built = ElementBuilt.Over(columns, input, allocator: allocator);
        Assert.Equal(uniform ? [4, 4] : [4, 4, 4], Assert.Single(allocator.Requests).ValueWidths);

        var snapshot = built.Snapshot;
        var rows = ElementBuilt.RowsOf(snapshot);
        var edges = Read(snapshot);
        var values = new double[Count];
        snapshot.ReadValues(0, values);
        for (var i = 0; i < Count; i++)
        {
            var row = rows[i];
            Assert.Equal((row * 2) - 0.5, edges[0][i] + snapshot.XRange.Origin);
            Assert.Equal((row * 2) + 0.5, edges[2][i] + snapshot.XRange.Origin);
            Assert.Equal(0, edges[1][i] + snapshot.YRange.Origin);
            Assert.Equal(ys[row], edges[3][i] + snapshot.YRange.Origin);
            Assert.Equal(7 * row, values[i]);
        }
    }

    /// <summary>Elements in ticks near the end of long keep exact differences.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 2,000 rectangles in long columns: x0 = 2^62 + 3i and x1 = x0 + 1, where a double has steps of 1,024; y from 0 to 1.
    ///
    /// Steps:
    /// - Count the views of x from 2^62 + 3i + 1 to 2^62 + 3i + 2 and from 2^62 + 3i + 2 to 2^62 + 3i + 2, for i = 0, 7, and 1,999.
    ///
    /// Expected:
    /// - The origin of x is 2^62. The first view holds element i alone, and the second holds none.
    /// </remarks>
    [Fact]
    public void Build_TicksPastTheIntegersOfDouble_KeepExactDifferences()
    {
        const long Base = 1L << 62;
        const int Count = 2_000;
        var lefts = Enumerable.Range(0, Count).Select(i => Base + (3L * i)).ToArray();
        var rights = lefts.Select(x => x + 1).ToArray();
        Column[] columns =
        [
            Column.Wrap(lefts),
            Column.Wrap(new byte[Count]),
            Column.Wrap(rights),
            Column.Wrap(Enumerable.Repeat((byte)1, Count).ToArray()),
        ];
        using var built = ElementBuilt.Over(columns, ElementBuilt.InputOf(ElementKind.Rect, columns));
        var snapshot = built.Snapshot;
        Assert.Equal(new ScaleRange(Base, 0, (3 * 1_999) + 1), snapshot.XRange);
        var ranges = new ElementRange[4];
        foreach (var i in (int[])[0, 7, 1_999])
        {
            var held = snapshot.CountExact(new SpatialRect((3 * i) + 1, (3 * i) + 2, 0, 1), long.MaxValue, ranges);
            Assert.Equal((1, 1), (held.Elements, held.Ranges));
            Assert.Equal(0, snapshot.CountExact(new SpatialRect((3 * i) + 2, (3 * i) + 2, 0, 1), long.MaxValue, default).Elements);
        }
    }

    /// <summary>The copy of a transformed edge holds the transformed value, and the count is the count of the transformed elements.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 4,000 seeded rectangles with x edges from 0 to 999 in doubles or floats, and the square root as the transform of x
    ///   alone; the first edge of 40 of them is −1, whose root is NaN.
    ///
    /// Steps:
    /// - Read the elements, and count 40 seeded views.
    ///
    /// Expected:
    /// - The x edges are the roots, rounded to float for the float columns; the y edges are the columns'.
    /// - The count is that of a loop over the roots, and 40 rows are excluded.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Build_TransformedAxis_IndexesTheTransformedValues(bool floats)
    {
        const int Count = 4_000;
        var random = new Random(15);
        var x0 = Enumerable.Range(0, Count).Select(i => i < 40 ? -1.0 : random.Next(1_000)).ToArray();
        var x1 = Enumerable.Range(0, Count).Select(_ => (double)random.Next(1_000)).ToArray();
        var y0 = Enumerable.Range(0, Count).Select(_ => (double)random.Next(1_000)).ToArray();
        var y1 = y0.Select(y => y + 3).ToArray();
        Column Wrap(double[] values) => floats ? Column.Wrap(values.Select(v => (float)v).ToArray()) : Column.Wrap(values);
        Column[] columns = [Wrap(x0), Wrap(y0), Wrap(x1), Wrap(y1)];
        using var built = ElementBuilt.Over(columns, ElementBuilt.InputOf(ElementKind.Rect, columns) with { XTransform = new RootScale() });
        var snapshot = built.Snapshot;
        Assert.Equal((Count - 40, 40), (snapshot.ElementCount, snapshot.ExcludedCount));

        double Root(double value) => floats ? (float)Math.Sqrt(value) : Math.Sqrt(value);
        var rows = ElementBuilt.RowsOf(snapshot);
        var edges = Read(snapshot);
        for (var i = 0; i < rows.Length; i++)
        {
            Assert.Equal(Root(x0[rows[i]]) - snapshot.XRange.Origin, edges[0][i]);
            Assert.Equal(Root(x1[rows[i]]) - snapshot.XRange.Origin, edges[2][i]);
            Assert.Equal(y0[rows[i]] - snapshot.YRange.Origin, edges[1][i]);
        }

        for (var n = 0; n < 40; n++)
        {
            var (left, low) = (random.NextDouble() * 30, random.Next(1_000));
            var expected = 0;
            for (var i = 40; i < Count; i++)
            {
                var (a, b) = (Math.Min(Root(x0[i]), Root(x1[i])), Math.Max(Root(x0[i]), Root(x1[i])));
                expected += b >= left && a <= left + 1 && y1[i] >= low && y0[i] <= low + 50 ? 1 : 0;
            }

            var (x, y) = (snapshot.XRange.Origin, snapshot.YRange.Origin);
            Assert.Equal(
                expected,
                snapshot.CountExact(new SpatialRect(left - x, left + 1 - x, low - y, low + 50 - y), long.MaxValue, default).Elements
            );
        }
    }

    /// <summary>An index of a part of the rows holds those rows, under their numbers in the columns.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 5,000 seeded rectangles; the rows 1,000 to 3,999; the rows from 5,000, which are none; and a column of NaN.
    ///
    /// Steps:
    /// - Build the three; read the rows, and ask both queries for everything.
    ///
    /// Expected:
    /// - The first holds the rows 1,000 to 3,999, and the others nothing: a count of 0 without a range.
    /// </remarks>
    [Fact]
    public void Build_PartOfTheRows_HoldsThem()
    {
        var data = ElementData.Make("rects", 5_000, seed: 16);
        var everything = new SpatialRect(double.NegativeInfinity, double.PositiveInfinity, double.NegativeInfinity, double.PositiveInfinity);
        foreach (
            var (rows, nan) in ((RowRange, bool)[])[(new RowRange(1_000, 4_000), false), (new RowRange(5_000, 6_000), false), (RowRange.All, true)]
        )
        {
            Column[] columns =
            [
                Column.Wrap(nan ? Enumerable.Repeat(double.NaN, 5_000).ToArray() : data.X0),
                Column.Wrap(data.Y0),
                Column.Wrap(data.X1),
                Column.Wrap(data.Y1),
            ];
            using var built = ElementBuilt.Over(columns, ElementBuilt.InputOf(data.Kind, columns) with { Rows = rows });
            var snapshot = built.Snapshot;
            var expected = !nan && rows.Start == 1_000 ? 3_000 : 0;
            Assert.Equal(expected, snapshot.ElementCount);
            Assert.Equal(nan ? 5_000 : 0, snapshot.ExcludedCount);
            Assert.Equal(Enumerable.Range(1_000, expected).Select(i => (long)i), ElementBuilt.RowsOf(snapshot).Order());
            var exact = snapshot.CountExact(everything, long.MaxValue, new ElementRange[4]);
            Assert.Equal((expected, expected > 0 ? 1 : 0), (exact.Elements, exact.Ranges));
            Assert.Equal(expected, snapshot.CountAtMost(everything, 1, 1, long.MaxValue, default).Elements);
        }
    }

    /// <summary>Elements at the ends of double are indexed without an infinity in the arithmetic.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,000 seeded rectangles with edges anywhere between −1.7e308 and 1.7e308, a range whose width is not a double.
    ///
    /// Steps:
    /// - Count everything, and the view of the values up to 0 on x.
    ///
    /// Expected:
    /// - Every element, and the elements with an edge at 0 or below.
    /// </remarks>
    [Fact]
    public void Build_RangeWiderThanDouble_CountsEveryElement()
    {
        const int Count = 1_000;
        var random = new Random(17);
        double[] Values() => [.. Enumerable.Range(0, Count).Select(_ => ((random.NextDouble() * 2) - 1) * 1.7e308)];
        var data = new ElementData(ElementKind.Rect, Values(), Values(), Values(), Values());
        using var built = ElementBuilt.Of(data);
        var snapshot = built.Snapshot;
        Assert.Equal(Count, snapshot.CountExact(new SpatialRect(-1.7e308, 1.7e308, -1.7e308, 1.7e308), long.MaxValue, default).Elements);
        var expected = Enumerable.Range(0, Count).Count(i => Math.Min(data.X0[i], data.X1[i]) <= 0);
        var half = new SpatialRect(double.NegativeInfinity, -(double)snapshot.XRange.Origin, double.NegativeInfinity, double.PositiveInfinity);
        Assert.Equal(expected, snapshot.CountExact(half, long.MaxValue, default).Elements);
    }

    // Checks a cell and everything below it. Returns the position after its last element.
    private static long Walk(ElementSnapshot snapshot, int row, long first, double[][] edges, long[] rows)
    {
        var node = snapshot.Nodes[row];
        Assert.Equal(first, node.First);
        var (x, y) = (snapshot.XRange, snapshot.YRange);
        var (left, right, low, high) = (double.MaxValue, double.MinValue, double.MaxValue, double.MinValue);
        for (var i = first; i < first + node.Count; i++)
        {
            left = Math.Min(left, Math.Min(edges[0][i], edges[2][i]));
            right = Math.Max(right, Math.Max(edges[0][i], edges[2][i]));
            low = Math.Min(low, Math.Min(edges[1][i], edges[3][i]));
            high = Math.Max(high, Math.Max(edges[1][i], edges[3][i]));
        }

        const double Slack = 1.0 / (1 << 20);
        double Share(double value, ScaleRange range) => range.Upper > range.Lower ? (value - range.Lower) / (range.Upper - range.Lower) : 0;
        Assert.InRange(node.X0, Share(left, x) - Slack, Share(left, x));
        Assert.InRange(node.X1, Share(right, x), Share(right, x) + Slack);
        Assert.InRange(node.Y0, Share(low, y) - Slack, Share(low, y));
        Assert.InRange(node.Y1, Share(high, y), Share(high, y) + Slack);

        if (node.ChildCount == 0)
        {
            Assert.True(node.Count is > 0 and <= 8 || node.Level == ElementKey.Bits, $"A leaf of {node.Count} elements at level {node.Level}.");
            for (var i = first + 1; i < first + node.Count; i++)
            {
                Assert.True(rows[i - 1] < rows[i], $"The rows {rows[i - 1]} and {rows[i]} of a leaf are not in order.");
            }

            return first + node.Count;
        }

        Assert.InRange(node.ChildCount, 2, 4);
        Assert.True(node.Count > 8);
        var next = first;
        for (var child = 0; child < node.ChildCount; child++)
        {
            Assert.True(snapshot.Nodes[node.FirstChild + child].Level > node.Level);
            next = Walk(snapshot, node.FirstChild + child, next, edges, rows);
        }

        Assert.Equal(first + node.Count, next);
        return next;
    }

    private static void Collect(ElementSnapshot snapshot, int row, List<ElementNode> cells)
    {
        var node = snapshot.Nodes[row];

        // Where the children are depends on the buckets, and what they are does not.
        cells.Add(node with { FirstChild = 0 });
        for (var child = 0; child < node.ChildCount; child++)
        {
            Collect(snapshot, node.FirstChild + child, cells);
        }
    }

    private static double[][] Read(ElementSnapshot snapshot)
    {
        var count = (int)snapshot.ElementCount;
        double[][] edges = [new double[count], new double[count], new double[count], new double[count]];
        snapshot.ReadElements(0, edges[0], edges[1], edges[2], edges[3]);
        return edges;
    }

    private sealed class RootScale : IScale
    {
        public void Forward(ReadOnlySpan<double> values, Span<double> destination)
        {
            for (var i = 0; i < values.Length; i++)
            {
                destination[i] = Math.Sqrt(values[i]);
            }
        }

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination)
        {
            for (var i = 0; i < values.Length; i++)
            {
                destination[i] = values[i] * values[i];
            }
        }
    }
}
