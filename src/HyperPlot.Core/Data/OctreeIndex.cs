namespace HyperPlot;

/// <summary>
/// An octree over the points of a three-dimensional scatter that a <see cref="PlotWorkerPool"/> builds in the background
/// (design §13.3): each point is in one node, a node with children holds at most one point a cell of its grid, and the
/// nodes of a view are the same whatever the workers. <see cref="PlotWorkerPool.BuildOctree(in OctreeInput)"/> makes one.
/// </summary>
/// <remarks>Dispose the index before its columns.</remarks>
internal sealed class OctreeIndex : WorkerIndex<OctreeSnapshot, OctreeBuild, OctreeJob>
{
    private readonly OctreeTuning _tuning;
    private readonly SpatialCopyAllocator _allocator;
    private readonly Column[] _columns;
    private readonly ElementLane[] _lanes;
    private readonly bool _mapped;

    /// <summary>Initializes a new instance of the <see cref="OctreeIndex"/> class.</summary>
    /// <param name="pool">The pool that builds the index.</param>
    /// <param name="input">The columns, the rows, and the transforms.</param>
    /// <param name="columns">The distinct columns of <paramref name="input"/>.</param>
    /// <param name="tuning">The constants of the build.</param>
    /// <param name="allocator">What makes the copy.</param>
    internal OctreeIndex(PlotWorkerPool pool, in OctreeInput input, Column[] columns, OctreeTuning tuning, SpatialCopyAllocator allocator)
        : base(pool, columns)
    {
        Input = input;
        _columns = columns;
        _tuning = tuning;
        _allocator = allocator;
        _lanes =
        [
            new ElementLane(ElementEdge.Of(input.X), input.XTransform),
            new ElementLane(ElementEdge.Of(input.Y), input.YTransform),
            new ElementLane(ElementEdge.Of(input.Z), input.ZTransform),
        ];
        foreach (var column in columns)
        {
            _mapped |= column.IsMapped;
        }

        Begin(new OctreeSnapshot(this));
    }

    /// <summary>Gets the columns, the rows, and the transforms.</summary>
    public OctreeInput Input { get; }

    /// <inheritdoc />
    private protected override string Name => nameof(OctreeIndex);

    /// <inheritdoc />
    private protected override OctreeJob FirstJob => OctreeJob.Allocate;

    /// <inheritdoc />
    private protected override Action<OctreeJob, long>? JobEnded => _tuning.JobEnded;

    /// <summary>Returns whether the columns have the versions that a build recorded.</summary>
    /// <param name="versions">The versions.</param>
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

    /// <inheritdoc />
    private protected override OctreeBuild MakeBuild(long sequence) => new(sequence, _tuning);

    /// <inheritdoc />
    private protected override OctreeJob Allocate(OctreeBuild build)
    {
        var start = Input.Rows.Start;
        var end = Math.Max(start, Input.Rows.EndIn(_columns[0].Length));

        // The range reads the statistics of whole chunks.
        build.Lay(start, end, Column.ChunkLength);
        var rows = end - start;
        if (rows > 0)
        {
            build.Copy = _allocator.Allocate(rows, [OctreePosition.Size], _mapped, Input.TempFolder, () => build.IsStopped);
        }

        // The build of the table does not stop at a number of rows: each split cell holds more points than a bucket.
        var counting = SpatialIndexTuning.Default with { LeafCapacity = _tuning.BucketTarget, RowsPerUnit = _tuning.RowsPerUnit };
        build.Table = new SpatialTableBuilder(OctreeBuild.Layout, counting, rows, int.MaxValue);
        return OctreeJob.Range;
    }

    /// <inheritdoc />
    private protected override OctreeJob? RunSingle(OctreeBuild build, OctreeJob job)
    {
        var table = build.Table!;
        switch (job)
        {
            case OctreeJob.EndRange:
                for (var axis = 0; axis < _lanes.Length; axis++)
                {
                    build.Ranges[axis] = RangeOf(build, axis);
                    build.Axes[axis] = new SpatialAxis(build.Ranges[axis], OctreePosition.GridBits);
                }

                build.Lay(build.Start, build.End, _tuning.RowsPerUnit);
                return OctreeJob.First;
            case OctreeJob.EndFirst:
                return table.EndFirst() ? OctreeJob.Pass : OctreeJob.Table;
            case OctreeJob.EndPass:
                return table.EndPass() ? OctreeJob.Pass : OctreeJob.Table;
            case OctreeJob.Table:
                table.BuildTable();
                return TryMove(build, Counting, Writing) ? OctreeJob.Write : null;
            case OctreeJob.EndWrite:
                table.FinishWrite(build.Copy);
                build.ListBuckets();
                return OctreeJob.Heads;
            case OctreeJob.Compete:
                build.Compete();
                return OctreeJob.Split;
            case OctreeJob.Join:
                build.Made = OctreeSnapshot.Make(this, build);
                return build.Made is null ? null : OctreeJob.Cells;
            default:
                var made = build.Made!;
                build.Made = null;
                if (Publish(made, unlessFull: false))
                {
                    End(build, Writing);
                }

                return null;
        }
    }

    /// <inheritdoc />
    private protected override void RunUnit(OctreeBuild build, int group, long unit)
    {
        var scratch = build.Scratch(group);
        switch (build.UnitJob)
        {
            case OctreeJob.Range:
                RunRange(build, scratch, unit);
                break;
            case OctreeJob.First:
                var (_, rows) = build.RowsOf(unit);
                var first = Read(build, scratch, unit);
                build.Table!.CountFirst(group, scratch.Codes.AsSpan(0, first), rows - first);
                break;
            case OctreeJob.Pass:
                build.Table!.CountPass(group, scratch.Codes.AsSpan(0, Read(build, scratch, unit)));
                break;
            case OctreeJob.Write:
                RunWrite(build, scratch, group, unit);
                break;
            case OctreeJob.Heads:
                new OctreeSplitter(build, _tuning, scratch).FindHeads(build.Buckets[unit]);
                break;
            case OctreeJob.Cells:
                build.Made!.FillCells((int)unit);
                break;
            default:
                new OctreeSplitter(build, _tuning, scratch).Split(build.Buckets[unit]);
                break;
        }
    }

    /// <inheritdoc />
    private protected override void Queue(OctreeBuild build, OctreeJob next)
    {
        switch (next)
        {
            case OctreeJob.Range:
                build.BeginUnits(OctreeJob.Range, OctreeJob.EndRange);
                break;
            case OctreeJob.First:
                build.BeginUnits(OctreeJob.First, OctreeJob.EndFirst);
                break;
            case OctreeJob.Pass:
                build.BeginUnits(OctreeJob.Pass, OctreeJob.EndPass);
                break;
            case OctreeJob.Write:
                build.BeginUnits(OctreeJob.Write, OctreeJob.EndWrite);
                break;
            case OctreeJob.Heads:
                build.BeginSharedUnits(OctreeJob.Heads, build.Buckets.Length, OctreeJob.Compete);
                break;
            case OctreeJob.Split:
                build.BeginSharedUnits(OctreeJob.Split, build.Buckets.Length, OctreeJob.Join);
                break;
            case OctreeJob.Cells:
                build.BeginSharedUnits(OctreeJob.Cells, build.Made!.CellUnitCount, OctreeJob.Publish);
                break;
            default:
                build.QueueSingle(next);
                break;
        }
    }

    private static bool IsFinite(double x, double y, double z) => (x * 0) + (y * 0) + (z * 0) == 0;

    private void RunRange(OctreeBuild build, OctreeScratch scratch, long unit)
    {
        var (first, count) = build.RowsOf(unit);
        scratch.GrowRows(_tuning.RowsPerUnit);
        for (var axis = 0; axis < _lanes.Length; axis++)
        {
            _lanes[axis].Extend(first, count, scratch.Values(axis), ref scratch.Extents[axis]);
        }
    }

    // The range of the finite values of an axis. The origin is an integer of the column when it holds integers, so that the
    // differences are exact there.
    private ScaleRange RangeOf(OctreeBuild build, int axis)
    {
        var extent = build.JoinExtents(axis);
        if (!extent.HasValue)
        {
            return new ScaleRange(0, 0, 0);
        }

        long origin;
        if (_lanes[axis].IsInteger && extent.Low <= extent.High)
        {
            origin = extent.Low;
        }
        else
        {
            var (low, high) = _lanes[axis].EndsOf(extent, 0);
            origin = ScaleRange.FromDouble(low, high).Origin;
        }

        var (lower, upper) = _lanes[axis].EndsOf(extent, origin);
        return new ScaleRange(origin, lower, upper);
    }

    // Reads the rows of a unit into the work area and makes the codes of those whose three values are finite. Returns how
    // many there are.
    private int Read(OctreeBuild build, OctreeScratch scratch, long unit)
    {
        var (first, count) = build.RowsOf(unit);
        scratch.GrowRows(_tuning.RowsPerUnit);
        for (var axis = 0; axis < _lanes.Length; axis++)
        {
            _lanes[axis].ReadRows(first, build.Ranges[axis].Origin, scratch.Values(axis).AsSpan(0, count));
        }

        ReadOnlySpan<double> xs = scratch.Values(0).AsSpan(0, count);
        ReadOnlySpan<double> ys = scratch.Values(1).AsSpan(0, count);
        ReadOnlySpan<double> zs = scratch.Values(2).AsSpan(0, count);
        var codes = scratch.Codes.AsSpan(0, count);
        var (xAxis, yAxis, zAxis) = (build.Axes[0], build.Axes[1], build.Axes[2]);
        var used = 0;
        for (var i = 0; i < xs.Length; i++)
        {
            var (x, y, z) = (xs[i], ys[i], zs[i]);
            if (IsFinite(x, y, z))
            {
                codes[used++] = SpatialCode.Interleave(xAxis.CellOfDifference(x), yAxis.CellOfDifference(y), zAxis.CellOfDifference(z));
            }
        }

        return used;
    }

    private void RunWrite(OctreeBuild build, OctreeScratch scratch, int group, long unit)
    {
        if (build.IsStopped)
        {
            return;
        }

        var (first, count) = build.RowsOf(unit);
        var used = Read(build, scratch, unit);
        var codes = scratch.Codes.AsSpan(0, used);
        var levels = scratch.Levels.AsSpan(0, used);
        build.Table!.ReadLevels(codes, levels);
        build.Table.Place(group, codes);
        ReadOnlySpan<double> xs = scratch.Values(0).AsSpan(0, count);
        ReadOnlySpan<double> ys = scratch.Values(1).AsSpan(0, count);
        ReadOnlySpan<double> zs = scratch.Values(2).AsSpan(0, count);
        var (xAxis, yAxis, zAxis) = (build.Axes[0], build.Axes[1], build.Axes[2]);
        var positions = build.Copy!.GetRegion<OctreePosition>(OctreeBuild.PositionRegion);
        var rows = build.Copy.GetRegion<uint>(OctreeBuild.RowRegion);
        var next = 0;
        for (var i = 0; i < xs.Length; i++)
        {
            var (x, y, z) = (xs[i], ys[i], zs[i]);
            if (!IsFinite(x, y, z))
            {
                continue;
            }

            int level = levels[next];
            var place = codes[next++];
            positions.TryWrite(
                place,
                new OctreePosition(
                    (int)OctreePosition.BelowCell(xAxis.FineCellOfDifference(x), level),
                    (int)OctreePosition.BelowCell(yAxis.FineCellOfDifference(y), level),
                    (int)OctreePosition.BelowCell(zAxis.FineCellOfDifference(z), level)
                )
            );
            rows.TryWrite(place, (uint)(first - build.Start + i));
        }
    }
}
