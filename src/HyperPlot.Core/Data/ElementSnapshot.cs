using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// What an <see cref="ElementIndex"/> answers from at one moment (design §3.4 "要素の索引"): the table of cells and the copy
/// of the elements in the order of the cells. The queries allocate nothing.
/// </summary>
internal sealed unsafe class ElementSnapshot : IndexSnapshot
{
    // A walk takes one cell off the stack and puts at most four on: three more for each level below a root.
    private const int StackLength = 4 + (3 * ElementKey.Bits);

    // The elements that a query tests at a time, on the stack.
    private const int TestLength = 256;

    private readonly ElementIndex _owner;
    private readonly long[] _versions;
    private readonly SpatialCopy? _copy;
    private readonly long _start;
    private readonly ElementAxis _x;
    private readonly ElementAxis _y;
    private readonly int _firstRoot;

    // The table, which this snapshot owns until FreeCore: the cells of the buckets, those above them, and the roots of
    // the groups. Every read goes through Nodes.
    private ElementNode* _nodes;
    private int _nodeCount;

    /// <summary>Initializes a new instance of the <see cref="ElementSnapshot"/> class that holds nothing.</summary>
    /// <param name="owner">The index.</param>
    internal ElementSnapshot(ElementIndex owner)
        : base(owner.Pool)
    {
        _owner = owner;
        _versions = [];
        XRange = ScaleRange.None;
        YRange = ScaleRange.None;
    }

    private ElementSnapshot(ElementIndex owner, ElementBuild build, ReadOnlySpan<ElementNode> joined, int bucketNodes, int roots)
        : base(owner.Pool)
    {
        _owner = owner;
        _versions = build.Versions;
        _start = build.Start;
        _x = build.XAxis;
        _y = build.YAxis;
        XRange = _x.Range;
        YRange = _y.Range;
        IsFull = true;
        ElementCount = build.BucketStarts.Length == 0 ? 0 : build.BucketStarts[^1];
        ExcludedCount = build.ExcludedCount;
        _nodeCount = checked(bucketNodes + joined.Length);
        _firstRoot = _nodeCount - roots;
        if (_nodeCount > 0)
        {
            _nodes = (ElementNode*)NativeMemory.AlignedAlloc(checked((nuint)_nodeCount * (nuint)sizeof(ElementNode)), 64);
        }

        // The allocation has _nodeCount rows, and every write is checked against them. Nothing below throws: the copy goes
        // from the build to the snapshot once.
        var nodes = new Span<ElementNode>(_nodes, _nodeCount);
        var next = 0;
        foreach (var bucket in build.BucketNodes)
        {
            // The bucket's own cell is a row of its parent, and its children are here.
            for (var row = 1; row < bucket.Length; row++)
            {
                var node = bucket[row];
                node.FirstChild = Moved(node.FirstChild, next);
                nodes[next + row - 1] = node;
            }

            next += Math.Max(0, bucket.Length - 1);
        }

        joined.CopyTo(nodes[bucketNodes..]);
        _copy = build.Copy;
        build.Copy = null;
        ByteCount = (_nodeCount * (long)sizeof(ElementNode)) + (_copy?.ByteCount ?? 0);
    }

    /// <summary>
    /// Gets a value indicating whether the snapshot may differ from the columns: the first build has not ended, or a
    /// column's version has moved since its build began. Each read compares the versions again.
    /// </summary>
    public bool IsProvisional => !IsFull || !MatchesColumns;

    /// <summary>Gets the number of elements of the index.</summary>
    public long ElementCount { get; }

    /// <summary>Gets the number of rows that are not in the index because an edge of theirs is not finite.</summary>
    public long ExcludedCount { get; }

    /// <summary>Gets the range of x in the scale space, whose origin every x of the snapshot is a difference from. A snapshot that holds nothing has <see cref="ScaleRange.None"/>.</summary>
    public ScaleRange XRange { get; }

    /// <summary>Gets the range of y in the scale space. A snapshot that holds nothing has <see cref="ScaleRange.None"/>.</summary>
    public ScaleRange YRange { get; }

    /// <summary>Gets the bytes of the table and the copy.</summary>
    public long ByteCount { get; }

    /// <summary>Gets the rows of the table. The tests and the benchmarks read them.</summary>
    internal ReadOnlySpan<ElementNode> Nodes => new(_nodes, _nodeCount);

    /// <summary>Gets the first of the rows that are the roots of the groups, which end the table.</summary>
    internal int FirstRoot => _firstRoot;

    /// <inheritdoc />
    internal override bool IsFull { get; }

    /// <inheritdoc />
    internal override bool MatchesColumns => IsFull && _owner.HasVersions(_versions);

    /// <inheritdoc />
    private protected override bool OwnsMemory => _nodes != null || _copy != null;

    /// <summary>
    /// Returns an upper bound of the elements in a view, without reading an element: the cells that cross the view's outline
    /// count whole where they are leaves, where their elements lie within half of their size of the view, or where they are no
    /// larger than a pixel.
    /// </summary>
    /// <param name="view">The view, as differences from the origins of <see cref="XRange"/> and <see cref="YRange"/>. An end may be infinite.</param>
    /// <param name="pixelWidth">The width of a pixel on x, as a difference. 0 for none.</param>
    /// <param name="pixelHeight">The height of a pixel on y.</param>
    /// <param name="limit">The count that the query stops past.</param>
    /// <param name="ranges">Room for the ranges of the copy that hold every element in view, in the order of the copy. Empty for none.</param>
    /// <returns>The bound, which is no less than the exact count.</returns>
    /// <exception cref="ArgumentException">An end of the view is NaN, or a lower end is greater than its upper end.</exception>
    /// <exception cref="InvalidOperationException">The snapshot holds nothing yet.</exception>
    public ElementCount CountAtMost(in SpatialRect view, double pixelWidth, double pixelHeight, long limit, Span<ElementRange> ranges)
    {
        var walk = new Walk(ViewOf(view), _x.LengthOf(pixelWidth), _y.LengthOf(pixelHeight), limit, ranges);
        Run(ref walk, view, WalkForm.Bound);
        return walk.End();
    }

    /// <summary>
    /// Returns the number of elements that have a point in a view, testing each element of a leaf that crosses the view's
    /// outline. The cells inside the view are counted first, so that a view with more than the limit seldom reads an element.
    /// </summary>
    /// <param name="view">The view, as differences from the origins of <see cref="XRange"/> and <see cref="YRange"/>. An end may be infinite.</param>
    /// <param name="limit">The count that the query stops past.</param>
    /// <param name="ranges">
    /// Room for the ranges of the copy that hold every element in view, in the order of the copy. Empty for none. A range
    /// that is not <see cref="ElementRange.Inside"/> holds elements out of view too.
    /// </param>
    /// <returns>The count, exact unless it is past the limit.</returns>
    /// <exception cref="ArgumentException">An end of the view is NaN, or a lower end is greater than its upper end.</exception>
    /// <exception cref="InvalidOperationException">The snapshot holds nothing yet.</exception>
    public ElementCount CountExact(in SpatialRect view, long limit, Span<ElementRange> ranges)
    {
        var shares = ViewOf(view);
        var cells = 0L;
        if (limit < ElementCount)
        {
            var inside = new Walk(shares, 0, 0, limit, default);
            Run(ref inside, view, WalkForm.Inside);
            if (inside.IsOver)
            {
                return inside.End();
            }

            cells = inside.Cells;
        }

        var walk = new Walk(shares, 0, 0, limit, ranges) { Cells = cells };
        Run(ref walk, view, WalkForm.Exact);
        return walk.End();
    }

    /// <summary>Reads the edges of a run of elements, as differences from the origins of <see cref="XRange"/> and <see cref="YRange"/>.</summary>
    /// <param name="first">The position of the first element.</param>
    /// <param name="x0">Where the first edges on x go. The four spans are of one length.</param>
    /// <param name="y0">Where the first edges on y go.</param>
    /// <param name="x1">Where the second edges on x go.</param>
    /// <param name="y1">Where the second edges on y go.</param>
    /// <exception cref="ArgumentException">The spans differ in length, or the elements are not all in the snapshot.</exception>
    /// <exception cref="InvalidOperationException">The snapshot holds nothing yet.</exception>
    public void ReadElements(long first, Span<double> x0, Span<double> y0, Span<double> x1, Span<double> y1)
    {
        if (y0.Length != x0.Length || x1.Length != x0.Length || y1.Length != x0.Length)
        {
            ThrowHelper.ThrowElementSpansDiffer();
        }

        Check(first, x0.Length);
        Span<long> rows = stackalloc long[_owner.NeedsRows ? TestLength : 0];
        for (var done = 0; done < x0.Length; done += TestLength)
        {
            var count = Math.Min(TestLength, x0.Length - done);
            Read(first + done, rows, x0.Slice(done, count), y0.Slice(done, count), x1.Slice(done, count), y1.Slice(done, count));
        }
    }

    /// <summary>Reads the rows of a run of elements in the columns.</summary>
    /// <param name="first">The position of the first element.</param>
    /// <param name="rows">Where the rows go.</param>
    /// <exception cref="ArgumentException">The elements are not all in the snapshot.</exception>
    /// <exception cref="InvalidOperationException">The snapshot holds nothing yet.</exception>
    public void ReadRows(long first, Span<long> rows)
    {
        Check(first, rows.Length);
        if (rows.Length > 0)
        {
            _owner.ReadRows(_copy!, _start, first, rows);
        }
    }

    /// <summary>Reads the color values of a run of elements (<see cref="ElementIndexInput.Values"/>).</summary>
    /// <param name="first">The position of the first element.</param>
    /// <param name="values">Where the values go.</param>
    /// <exception cref="ArgumentException">The elements are not all in the snapshot.</exception>
    /// <exception cref="InvalidOperationException">The snapshot holds nothing yet, or the index has no color values.</exception>
    public void ReadValues(long first, Span<double> values)
    {
        Check(first, values.Length);
        if (!_owner.HasValues)
        {
            ThrowHelper.ThrowElementValuesMissing();
        }

        var lane = _owner.Lane(ElementIndex.ValuesLane);
        Span<long> rows = stackalloc long[lane.NeedsRows ? TestLength : 0];
        for (var done = 0; done < values.Length; done += TestLength)
        {
            var part = values.Slice(done, Math.Min(TestLength, values.Length - done));
            if (lane.NeedsRows)
            {
                _owner.ReadRows(_copy!, _start, first + done, rows[..part.Length]);
            }

            lane.ReadCopy(_copy!, first + done, rows, 0, part);
        }
    }

    /// <summary>Makes the snapshot of a build whose buckets are sorted: it joins the cells of the buckets under the cells above them.</summary>
    /// <param name="owner">The index.</param>
    /// <param name="build">The build, whose copy the snapshot takes.</param>
    /// <returns>The snapshot.</returns>
    internal static ElementSnapshot Make(ElementIndex owner, ElementBuild build)
    {
        // The rows of a bucket below its own cell come first in the table, bucket by bucket.
        var buckets = build.BucketNodes;
        var starts = new int[buckets.Length];
        var total = 0;
        for (var bucket = 0; bucket < buckets.Length; bucket++)
        {
            starts[bucket] = total;
            total = checked(total + Math.Max(0, buckets[bucket].Length - 1));
        }

        var joined = new List<ElementNode>();
        var roots = new List<ElementNode>();
        for (var group = 0; buckets.Length > 0 && group < ElementKey.GroupCount; group++)
        {
            var root = Join(owner, build, group, starts, total, joined);
            if (root.Count > 0)
            {
                roots.Add(root);
            }
        }

        joined.AddRange(roots);
        return new ElementSnapshot(owner, build, CollectionsMarshal.AsSpan(joined), total, roots.Count);
    }

    /// <inheritdoc />
    private protected override void FreeCore()
    {
        _nodeCount = 0;
        NativeMemory.AlignedFree(_nodes);
        _nodes = null;
        _copy?.Dispose();
    }

    private static int Moved(int firstChild, int start) => firstChild < 0 ? firstChild : start + firstChild - 1;

    private static ElementNode Join(ElementIndex owner, ElementBuild build, int cell, int[] starts, int total, List<ElementNode> joined)
    {
        var (firstChild, bucket) = build.Partition.Cells[cell];
        if (firstChild < 0)
        {
            var nodes = build.BucketNodes[bucket];
            if (nodes.Length == 0)
            {
                return ElementNode.Empty;
            }

            var root = nodes[0];
            root.FirstChild = Moved(root.FirstChild, starts[bucket]);
            return root;
        }

        Span<ElementNode> children = stackalloc ElementNode[4];
        var count = 0;
        var made = ElementNode.Empty;
        var elements = 0L;
        for (var child = 0; child < 4; child++)
        {
            var node = Join(owner, build, firstChild + child, starts, total, joined);
            if (node.Count > 0)
            {
                children[count++] = node;
                made.Cover(node);
                elements += node.Count;
            }
        }

        if (count <= 1)
        {
            return count == 0 ? made : children[0];
        }

        made.Set(children[0].First, elements, children[0].Key, children[count - 1].Key);

        // The sample may split a cell that holds few elements: the cell is a leaf then, as it is in a bucket.
        if (elements > owner.LeafCapacity)
        {
            made.FirstChild = total + joined.Count;
            made.ChildCount = (byte)count;
            joined.AddRange(children[..count]);
        }

        return made;
    }

    private ViewShares ViewOf(in SpatialRect view)
    {
        if (!IsFull)
        {
            ThrowHelper.ThrowElementSnapshotEmpty();
        }

        // Comparisons that a NaN fails.
        if (!(view.XMin <= view.XMax && view.YMin <= view.YMax))
        {
            ThrowHelper.ThrowSpatialRectInvalid();
        }

        var (left, right) = _x.SharesOf(view.XMin, view.XMax);
        var (low, high) = _y.SharesOf(view.YMin, view.YMax);
        return new ViewShares(left, right, low, high);
    }

    private void Check(long first, int count)
    {
        if (!IsFull)
        {
            ThrowHelper.ThrowElementSnapshotEmpty();
        }

        if (first < 0 || count > ElementCount - first)
        {
            ThrowHelper.ThrowRangeOutOfBlock(first, count, ElementCount);
        }
    }

    private void Read(long first, Span<long> rows, Span<double> x0, Span<double> y0, Span<double> x1, Span<double> y1)
    {
        if (_owner.NeedsRows)
        {
            rows = rows[..x0.Length];
            _owner.ReadRows(_copy!, _start, first, rows);
        }

        _owner.Lane(0).ReadCopy(_copy!, first, rows, XRange.Origin, x0);
        _owner.Lane(1).ReadCopy(_copy!, first, rows, YRange.Origin, y0);
        _owner.Lane(2).ReadCopy(_copy!, first, rows, XRange.Origin, x1);
        _owner.Lane(3).ReadCopy(_copy!, first, rows, YRange.Origin, y1);
    }

    private void Run(ref Walk walk, in SpatialRect view, WalkForm form)
    {
        var nodes = Nodes;
        Span<int> stack = stackalloc int[StackLength];
        Span<double> edges = stackalloc double[form == WalkForm.Exact ? ElementScratch.EdgeCount * TestLength : 0];
        Span<long> rows = stackalloc long[form == WalkForm.Exact && _owner.NeedsRows ? TestLength : 0];
        for (var root = _firstRoot; root < nodes.Length; root++)
        {
            var reach = (X: ElementKey.ReachX(nodes[root].Key), Y: ElementKey.ReachY(nodes[root].Key));
            stack[0] = root;
            var depth = 1;
            while (depth > 0)
            {
                ref readonly var node = ref nodes[stack[--depth]];
                walk.Cells++;
                if (walk.IsOutside(node))
                {
                    continue;
                }

                if (walk.IsInside(node))
                {
                    walk.Add(node.First, node.Count, node.Count, inside: true);
                }
                else if (form == WalkForm.Bound && (node.ChildCount == 0 || walk.IsSmall(node) || walk.IsNear(node, reach.X, reach.Y)))
                {
                    walk.Add(node.First, node.Count, node.Count, inside: false);
                }
                else if (node.ChildCount == 0)
                {
                    if (form == WalkForm.Exact)
                    {
                        Test(ref walk, node, view, edges, rows);
                    }
                }
                else
                {
                    // The first child is taken next, so that the ranges come in the order of the copy.
                    for (var child = node.ChildCount - 1; child >= 0; child--)
                    {
                        stack[depth++] = node.FirstChild + child;
                    }
                }

                if (walk.IsOver)
                {
                    return;
                }
            }
        }
    }

    private void Test(ref Walk walk, in ElementNode node, in SpatialRect view, scoped Span<double> edges, scoped Span<long> rows)
    {
        var kind = _owner.Input.Kind;
        for (long done = 0; done < node.Count && !walk.IsOver; done += TestLength)
        {
            var count = (int)Math.Min(TestLength, node.Count - done);
            var x0 = edges[..count];
            var y0 = edges.Slice(TestLength, count);
            var x1 = edges.Slice(2 * TestLength, count);
            var y1 = edges.Slice(3 * TestLength, count);
            Read(node.First + done, rows, x0, y0, x1, y1);
            var hits = 0;
            for (var i = 0; i < x0.Length; i++)
            {
                hits += ElementHit.Test(kind, x0[i], y0[i], x1[i], y1[i], view) ? 1 : 0;
            }

            walk.Tested += count;
            if (hits > 0)
            {
                walk.Add(node.First + done, count, hits, inside: hits == count);
            }
        }
    }

    // What a walk does with a cell that crosses the view's outline.
    private enum WalkForm
    {
        // Counts it whole as soon as that is close.
        Bound,

        // Opens it, and passes over a leaf.
        Inside,

        // Opens it, and tests the elements of a leaf.
        Exact,
    }

    private readonly record struct ViewShares(double Left, double Right, double Low, double High);

    // The count of one query, and its ranges: runs that follow each other in the copy become one.
    private ref struct Walk(ViewShares view, double pixelWidth, double pixelHeight, long limit, Span<ElementRange> ranges)
    {
        private readonly Span<ElementRange> _ranges = ranges;
        private long _elements;
        private int _rangeCount;
        private ElementRange _last;

        public long Cells { get; set; }

        public long Tested { get; set; }

        public readonly bool IsOver => _elements > limit;

        // The boxes are rounded outward, and a share compared strictly keeps the order of the values: neither answer is
        // given unless it holds for the values themselves.
        public readonly bool IsOutside(in ElementNode node) =>
            node.X1 < view.Left || node.X0 > view.Right || node.Y1 < view.Low || node.Y0 > view.High;

        public readonly bool IsInside(in ElementNode node) =>
            node.X0 > view.Left && node.X1 < view.Right && node.Y0 > view.Low && node.Y1 < view.High;

        public readonly bool IsSmall(in ElementNode node) => (double)node.X1 - node.X0 <= pixelWidth && (double)node.Y1 - node.Y0 <= pixelHeight;

        // Whether the centers of the cell's elements lie within the greatest half size of its group of the view: opening
        // the cell would take away few of them.
        public readonly bool IsNear(in ElementNode node, double reachX, double reachY)
        {
            var (x, y, side) = ElementKey.PlaceOf(node.Key, node.Level);
            return x >= view.Left - reachX && x + side <= view.Right + reachX && y >= view.Low - reachY && y + side <= view.High + reachY;
        }

        public void Add(long first, long count, long elements, bool inside)
        {
            _elements += elements;
            if (_ranges.IsEmpty)
            {
                return;
            }

            if (_rangeCount > 0 && _last.Inside == inside && _last.First + _last.Count == first)
            {
                _last = _last with { Count = _last.Count + count };
            }
            else
            {
                _last = new ElementRange(first, count, inside);
                _rangeCount++;
            }

            if (_rangeCount <= _ranges.Length)
            {
                _ranges[_rangeCount - 1] = _last;
            }
        }

        public readonly ElementCount End() => new(_elements, IsOver, _rangeCount, Cells, Tested);
    }
}
