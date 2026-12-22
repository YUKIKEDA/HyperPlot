namespace HyperPlot;

/// <summary>
/// An index over the rectangles or the segments of a layer that a <see cref="PlotWorkerPool"/> builds in the background
/// (design §3.4 "要素の索引"): it answers how many elements a view shows, and which, in time that grows with the view's
/// outline and not with the elements. <see cref="PlotWorkerPool.BuildElementIndex(in ElementIndexInput)"/> makes one.
/// </summary>
/// <remarks>Dispose the index before its columns.</remarks>
internal sealed class ElementIndex : WorkerIndex<ElementSnapshot, ElementBuild, ElementJob>
{
    /// <summary>The number of the lane of the color values, after the four edges.</summary>
    public const int ValuesLane = ElementScratch.EdgeCount;

    // The rows of the sample that cuts the keys into buckets: one in a thousand, within these ends.
    private const int SampleShare = 1 << 10;
    private const int LeastSample = 1 << 14;
    private const int GreatestSample = 1 << 18;

    // The rows whose keys are made at a time: their edges stay in the cache of a core.
    private const int BlockLength = 1 << 12;

    private readonly ElementIndexTuning _tuning;
    private readonly SpatialCopyAllocator _allocator;
    private readonly Column[] _columns;
    private readonly ElementLane[] _lanes;
    private readonly int[] _widths;
    private readonly bool _mapped;

    /// <summary>Initializes a new instance of the <see cref="ElementIndex"/> class.</summary>
    /// <param name="pool">The pool that builds the index.</param>
    /// <param name="input">The edges, the rows, and the transforms.</param>
    /// <param name="columns">The columns of <paramref name="input"/>: one or more, all of one length.</param>
    /// <param name="tuning">The constants of the build.</param>
    /// <param name="allocator">What makes the copy.</param>
    internal ElementIndex(
        PlotWorkerPool pool,
        in ElementIndexInput input,
        Column[] columns,
        ElementIndexTuning tuning,
        SpatialCopyAllocator allocator
    )
        : base(pool, columns)
    {
        Input = input;
        _columns = columns;
        _tuning = tuning;
        _allocator = allocator;
        var lanes = new List<ElementLane>
        {
            new(input.X0, input.XTransform),
            new(input.Y0, input.YTransform),
            new(input.X1, input.XTransform),
            new(input.Y1, input.YTransform),
        };
        if (input.Values is { } values)
        {
            lanes.Add(new ElementLane(ElementEdge.Of(values), null));
        }

        _lanes = [.. lanes];
        var widths = new List<int>();
        for (var lane = 0; lane < _lanes.Length; lane++)
        {
            var regions = widths.Count;
            _lanes[lane].TakeRegion(_lanes.AsSpan(0, lane), ref regions);
            if (_lanes[lane].Writes)
            {
                widths.Add(_lanes[lane].Width);
            }

            NeedsRows |= _lanes[lane].NeedsRows;
        }

        _widths = [.. widths];
        foreach (var column in columns)
        {
            _mapped |= column.IsMapped;
        }

        Begin(new ElementSnapshot(this));
    }

    /// <summary>Gets the edges, the rows, and the transforms.</summary>
    public ElementIndexInput Input { get; }

    /// <summary>Gets a value indicating whether an edge or the color values are computed from the elements' rows.</summary>
    internal bool NeedsRows { get; }

    /// <summary>Gets the most elements of a leaf whose elements do not all have one key.</summary>
    internal int LeafCapacity => _tuning.LeafCapacity;

    /// <summary>Gets a value indicating whether the index has the color values.</summary>
    internal bool HasValues => _lanes.Length > ValuesLane;

    /// <inheritdoc />
    private protected override string Name => nameof(ElementIndex);

    /// <inheritdoc />
    private protected override ElementJob FirstJob => ElementJob.Allocate;

    /// <inheritdoc />
    private protected override Action<ElementJob, long>? JobEnded => _tuning.JobEnded;

    /// <summary>Returns the versions of the columns now.</summary>
    /// <param name="versions">The versions that a build recorded.</param>
    /// <returns>Whether they are the versions now.</returns>
    internal bool HasVersions(ReadOnlySpan<long> versions)
    {
        for (var column = 0; column < _columns.Length; column++)
        {
            if (_columns[column].Version != versions[column])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns one edge, or the color values.</summary>
    /// <param name="lane">0 to 3 for x0, y0, x1, and y1, or <see cref="ValuesLane"/>.</param>
    /// <returns>The lane.</returns>
    internal ElementLane Lane(int lane) => _lanes[lane];

    /// <summary>Reads the rows of a run of the copy.</summary>
    /// <param name="copy">The copy.</param>
    /// <param name="start">The first row that the build read.</param>
    /// <param name="first">The position of the first element.</param>
    /// <param name="destination">Where the rows go.</param>
    internal void ReadRows(SpatialCopy copy, long start, long first, Span<long> destination)
    {
        if (copy.Width(_widths.Length) == sizeof(uint))
        {
            var positions = copy.GetRegion<uint>(_widths.Length).Read(first, destination.Length);
            for (var i = 0; i < positions.Length; i++)
            {
                destination[i] = start + positions[i];
            }

            return;
        }

        var wide = copy.GetRegion<long>(_widths.Length).Read(first, destination.Length);
        for (var i = 0; i < wide.Length; i++)
        {
            destination[i] = start + wide[i];
        }
    }

    /// <inheritdoc />
    private protected override ElementBuild MakeBuild(long sequence) => new(sequence);

    /// <inheritdoc />
    private protected override ElementJob Allocate(ElementBuild build)
    {
        var start = Input.Rows.Start;
        var end = Math.Max(start, Input.Rows.EndIn(_columns[0].Length));

        // The range reads the statistics of whole chunks.
        build.Lay(start, end, Column.ChunkLength);
        if (end > start)
        {
            build.Copy = _allocator.Allocate(end - start, _widths, _mapped, Input.TempFolder, () => build.IsStopped);
        }

        return ElementJob.Range;
    }

    /// <inheritdoc />
    private protected override ElementJob? RunSingle(ElementBuild build, ElementJob job)
    {
        switch (job)
        {
            case ElementJob.Partition:
                build.XAxis = AxisOf(build, 0);
                build.YAxis = AxisOf(build, 1);
                build.Lay(build.Start, build.End, _tuning.RowsPerUnit);
                build.Partition = MakePartition(build);
                build.BeginCount();
                return ElementJob.Count;
            case ElementJob.Place:
                build.Place();
                return TryMove(build, Counting, Writing) ? ElementJob.Write : null;
            case ElementJob.Order:
                build.EndWrite();
                return ElementJob.Sort;
            default:
                var made = ElementSnapshot.Make(this, build);
                if (Publish(made, unlessFull: false))
                {
                    End(build, Writing);
                }

                return null;
        }
    }

    /// <inheritdoc />
    private protected override void RunUnit(ElementBuild build, int group, long unit)
    {
        var scratch = build.Scratch(group);
        switch (build.UnitJob)
        {
            case ElementJob.Range:
                RunRange(build, scratch, unit);
                break;
            case ElementJob.Count:
                RunCount(build, scratch, group, unit);
                break;
            case ElementJob.Write:
                RunWrite(build, scratch, group, unit);
                break;
            default:
                new ElementSorter(this, build, scratch).Sort((int)unit);
                break;
        }
    }

    /// <inheritdoc />
    private protected override void Queue(ElementBuild build, ElementJob next)
    {
        switch (next)
        {
            case ElementJob.Range:
                build.BeginUnits(ElementJob.Range, ElementJob.Partition);
                break;
            case ElementJob.Count:
                build.BeginUnits(ElementJob.Count, ElementJob.Place);
                break;
            case ElementJob.Write:
                build.BeginUnits(ElementJob.Write, ElementJob.Order);
                break;
            case ElementJob.Sort:
                build.BeginSharedUnits(ElementJob.Sort, build.Partition.BucketCount, ElementJob.Join);
                break;
            default:
                build.QueueSingle(next);
                break;
        }
    }

    private void RunRange(ElementBuild build, ElementScratch scratch, long unit)
    {
        var (first, count) = build.RowsOf(unit);
        scratch.Grow(_tuning.RowsPerUnit);
        for (var lane = 0; lane < ElementScratch.EdgeCount; lane++)
        {
            // The two sides of a bar are one column's values, and its extent is found once.
            var other = SameExtent(lane);
            if (other < 0)
            {
                _lanes[lane].Extend(first, count, scratch.Edge(0), ref scratch.Extents[lane]);
            }
            else
            {
                scratch.Extents[lane] = scratch.Extents[other];
            }
        }
    }

    private int SameExtent(int lane)
    {
        for (var other = 0; other < lane; other++)
        {
            if (_lanes[lane].Region != ElementLane.NoRegion && _lanes[other].Region == _lanes[lane].Region)
            {
                return other;
            }
        }

        return -1;
    }

    // The range of the finite values of both edges of an axis. The origin is an integer of the columns when they hold
    // integers, so that the differences are exact there.
    private ElementAxis AxisOf(ElementBuild build, int axis)
    {
        var (a, b) = (build.JoinExtents(axis), build.JoinExtents(axis + 2));
        var origin = 0L;
        var hasOrigin = false;
        for (var lane = axis; lane < ElementScratch.EdgeCount; lane += 2)
        {
            var extent = lane == axis ? a : b;
            if (_lanes[lane].IsInteger && extent.Low <= extent.High)
            {
                origin = hasOrigin ? Math.Min(origin, extent.Low) : extent.Low;
                hasOrigin = true;
            }
        }

        if (!hasOrigin)
        {
            var (low, high) = Ends(axis, a, b, 0);
            if (low > high)
            {
                return new ElementAxis(new ScaleRange(0, 0, 0));
            }

            origin = ScaleRange.FromDouble(low, high).Origin;
        }

        var (lower, upper) = Ends(axis, a, b, origin);
        return new ElementAxis(new ScaleRange(origin, lower, upper));
    }

    private (double Low, double High) Ends(int axis, in SpatialBuild.Extent a, in SpatialBuild.Extent b, long origin)
    {
        var (low, high) = _lanes[axis].EndsOf(a, origin);
        var (otherLow, otherHigh) = _lanes[axis + 2].EndsOf(b, origin);

        // An edge moved past the range of double is infinite, and its element is not in the index.
        return (Math.Max(Math.Min(low, otherLow), double.MinValue), Math.Min(Math.Max(high, otherHigh), double.MaxValue));
    }

    private ElementPartition MakePartition(ElementBuild build)
    {
        var rows = build.End - build.Start;
        if (rows <= _tuning.BucketTarget)
        {
            return new ElementPartition([], 1);
        }

        var wanted = Math.Clamp(rows / SampleShare, LeastSample, GreatestSample);
        var sample = new ulong[Math.Min(wanted, rows)];
        var count = 0;
        Span<double> edges = stackalloc double[ElementScratch.EdgeCount];
        for (var i = 0; i < sample.Length && !build.IsStopped; i++)
        {
            // One row of each stretch of the rows, at a place the stretch's number decides: values that repeat over the
            // rows do not fall together with the steps, and every build of the same rows takes the same sample.
            var from = (long)((Int128)rows * i / sample.Length);
            var to = (long)((Int128)rows * (i + 1) / sample.Length);
            var row = build.Start + from + (long)(Mix((ulong)i) % (ulong)(to - from));
            for (var edge = 0; edge < edges.Length; edge++)
            {
                _lanes[edge].ReadRows(row, (edge & 1) == 0 ? build.XAxis.Range.Origin : build.YAxis.Range.Origin, edges.Slice(edge, 1));
            }

            if (IsFinite(edges[0], edges[1], edges[2], edges[3]))
            {
                sample[count++] = KeyOf(build.XAxis, build.YAxis, edges[0], edges[1], edges[2], edges[3]);
            }
        }

        var keys = sample.AsSpan(0, count);
        keys.Sort(static (a, b) => a.CompareTo(b));
        return new ElementPartition(keys, Math.Max(1, _tuning.BucketTarget * (long)sample.Length / rows));
    }

    private void RunCount(ElementBuild build, ElementScratch scratch, int group, long unit)
    {
        var (first, count) = build.RowsOf(unit);
        for (var done = 0; done < count; done += BlockLength)
        {
            CountBlock(build, scratch, group, first + done, Math.Min(BlockLength, count - done));
        }
    }

    private void CountBlock(ElementBuild build, ElementScratch scratch, int group, long first, int count)
    {
        for (var edge = 0; edge < ElementScratch.EdgeCount; edge++)
        {
            var axis = (edge & 1) == 0 ? build.XAxis : build.YAxis;
            var values = scratch.Edge(edge).AsSpan(0, count);
            _lanes[edge].ReadRows(first, axis.Range.Origin, values);
            axis.ToShares(values);
        }

        var x0 = scratch.Edge(0).AsSpan(0, count);
        var y0 = scratch.Edge(1).AsSpan(0, count);
        var x1 = scratch.Edge(2).AsSpan(0, count);
        var y1 = scratch.Edge(3).AsSpan(0, count);
        var keys = scratch.Keys.AsSpan(0, count);
        ElementKey.Fill(x0, y0, x1, y1, keys);
        var numbers = build.Numbers(first, count);
        var counts = build.Places(group);
        var partition = build.Partition;
        var excluded = 0L;

        // A share is finite exactly when its value is.
        var finite =
            ElementDifferences.AreFinite(x0)
            && ElementDifferences.AreFinite(y0)
            && ElementDifferences.AreFinite(x1)
            && ElementDifferences.AreFinite(y1);
        for (var i = 0; i < numbers.Length; i++)
        {
            if (!finite && !IsFinite(x0[i], y0[i], x1[i], y1[i]))
            {
                numbers[i] = ElementBuild.NoBucket;
                excluded++;
                continue;
            }

            var bucket = partition.BucketOf(keys[i]);
            numbers[i] = (ushort)bucket;
            counts[bucket]++;
        }

        scratch.Excluded += excluded;
    }

    // Writes the elements of a unit bucket by bucket: a build has thousands of buckets, more than the processor keeps the
    // pages of, and the rows alone would go from one to another at each element.
    private void RunWrite(ElementBuild build, ElementScratch scratch, int group, long unit)
    {
        var (first, count) = build.RowsOf(unit);
        var numbers = build.Numbers(first, count);
        var (order, places) = (scratch.Order, scratch.Longs);
        var written = OrderByBucket(numbers, scratch.Starts(build.Partition.BucketCount + 1), order);
        var next = build.Places(group);
        for (var i = 0; i < written; i++)
        {
            places[i] = (ulong)next[numbers[order[i]]]++;
        }

        var copy = build.Copy!;
        foreach (var lane in _lanes)
        {
            if (lane.Writes)
            {
                lane.Write(first, count, order.AsSpan(0, written), places.AsSpan(0, written), copy, scratch.Edge(0));
            }
        }

        var position = first - build.Start;
        if (copy.Width(_widths.Length) == sizeof(uint))
        {
            var region = copy.GetRegion<uint>(_widths.Length);
            for (var i = 0; i < written; i++)
            {
                region.TryWrite(places[i], (uint)(position + order[i]));
            }

            return;
        }

        var wide = copy.GetRegion<long>(_widths.Length);
        for (var i = 0; i < written; i++)
        {
            wide.TryWrite(places[i], position + order[i]);
        }
    }

    // Returns the number of rows that have a bucket. The rows of a bucket keep their order.
    private static int OrderByBucket(ReadOnlySpan<ushort> numbers, Span<int> starts, Span<int> order)
    {
        starts.Clear();
        foreach (var number in numbers)
        {
            // One past the last bucket for the rows outside the index, so that they come last.
            starts[Math.Min((int)number, starts.Length - 1)]++;
        }

        var next = 0;
        foreach (ref var start in starts)
        {
            (start, next) = (next, next + start);
        }

        var written = starts[^1];
        for (var i = 0; i < numbers.Length; i++)
        {
            order[starts[Math.Min((int)numbers[i], starts.Length - 1)]++] = i;
        }

        return written;
    }

    private static ulong KeyOf(in ElementAxis x, in ElementAxis y, double x0, double y0, double x1, double y1) =>
        ElementKey.Of(x.ShareOf(x0), y.ShareOf(y0), x.ShareOf(x1), y.ShareOf(y1));

    // Zero times a finite value is zero, and times an infinity or NaN it is NaN.
    private static bool IsFinite(double x0, double y0, double x1, double y1) => (x0 * 0) + (y0 * 0) + (x1 * 0) + (y1 * 0) == 0;

    // The finalizer of SplitMix64: each bit of the number changes about half of the result's.
    private static ulong Mix(ulong value)
    {
        value += 0x9E37_79B9_7F4A_7C15;
        value = (value ^ (value >> 30)) * 0xBF58_476D_1CE4_E5B9;
        value = (value ^ (value >> 27)) * 0x94D0_49BB_1331_11EB;
        return value ^ (value >> 31);
    }
}
