namespace HyperPlot;

/// <summary>
/// A spatial tile index over an x and a y column (design §3.4): a quadtree of the points in the order of their Morton
/// codes, built in the background by a <see cref="PlotWorkerPool"/>. Make one with
/// <see cref="PlotWorkerPool.BuildSpatialIndex{TX, TY}(Column{TX}, Column{TY}, in SpatialIndexInput)"/>.
/// </summary>
internal abstract class SpatialIndex : WorkerIndex<SpatialSnapshot, SpatialBuild, SpatialJob>
{
    private readonly SpatialIndexTuning _tuning;
    private readonly SpatialCopyAllocator _allocator;
    private readonly Shape _shape;
    private Exception? _readFault;

    /// <summary>Initializes a new instance of the <see cref="SpatialIndex"/> class, which waits for a worker to build it.</summary>
    /// <param name="pool">The pool that builds the index.</param>
    /// <param name="x">The x column.</param>
    /// <param name="y">The y column: as long as <paramref name="x"/>.</param>
    /// <param name="input">The rows, the transforms, and the ranges.</param>
    /// <param name="tuning">The constants of the build.</param>
    /// <param name="allocator">What makes the copy.</param>
    /// <param name="shape">What the element types and the storage of the columns decide.</param>
    /// <param name="empty">Makes the snapshot that holds nothing, from the index and the number of rows it reads.</param>
    private protected SpatialIndex(
        PlotWorkerPool pool,
        Column x,
        Column y,
        in SpatialIndexInput input,
        SpatialIndexTuning tuning,
        SpatialCopyAllocator allocator,
        Shape shape,
        Func<SpatialIndex, long, SpatialSnapshot> empty
    )
        : base(pool, [x, y])
    {
        X = x;
        Y = y;
        Input = input;
        _tuning = tuning;
        _allocator = allocator;
        _shape = shape;
        Begin(empty(this, Math.Max(0, input.Rows.EndIn(x.Length) - input.Rows.Start)));
    }

    /// <summary>Gets the x column.</summary>
    public Column X { get; }

    /// <summary>Gets the y column.</summary>
    public Column Y { get; }

    /// <summary>Gets the rows, the transforms, and the ranges that the index was made with.</summary>
    public SpatialIndexInput Input { get; }

    /// <summary>
    /// Gets the most points of a leaf that is neither coincident nor capped (design §3.4 "定数"): the points a hit test reads
    /// of any leaf (design §3.4 "点の多い葉").
    /// </summary>
    internal int LeafCapacity => _tuning.LeafCapacity;

    /// <summary>
    /// Gets the first exception a worker's read of a page of the index's snapshots threw (design §5.5.2 "読みの例外", row
    /// R3b2), or <see langword="null"/>: the layer that draws the index fails, as for a build's <see cref="WorkerIndex{TSnapshot, TBuild, TJob}.Fault"/>.
    /// </summary>
    internal Exception? ReadFault => Volatile.Read(ref _readFault);

    /// <inheritdoc />
    private protected override string Name => nameof(SpatialIndex);

    /// <inheritdoc />
    private protected override SpatialJob FirstJob => SpatialJob.Allocate;

    /// <inheritdoc />
    private protected override Action<SpatialJob, long>? JobEnded => _tuning.JobEnded;

    /// <summary>Makes the snapshot of the first count.</summary>
    /// <param name="contents">What the build counted.</param>
    /// <returns>The snapshot, which owns no native memory.</returns>
    private protected abstract SpatialSnapshot MakeCoarse(in SpatialSnapshot.Contents contents);

    /// <summary>Makes the snapshot of a finished build, which takes the table from the builder and owns the copy.</summary>
    /// <param name="contents">What the build counted.</param>
    /// <param name="builder">The builder, after the writing ended.</param>
    /// <param name="copy">The copy, or <see langword="null"/> when the index reads no rows.</param>
    /// <returns>The snapshot.</returns>
    private protected abstract SpatialSnapshot MakeFull(in SpatialSnapshot.Contents contents, SpatialTableBuilder builder, SpatialCopy? copy);

    /// <summary>Runs one unit of a stage that reads the columns.</summary>
    /// <param name="build">The build.</param>
    /// <param name="group">The group of the unit, which the calling worker has.</param>
    /// <param name="unit">The unit.</param>
    private protected abstract void RunRows(SpatialBuild build, int group, long unit);

    /// <inheritdoc />
    private protected override SpatialBuild MakeBuild(long sequence) => new(sequence);

    /// <inheritdoc />
    private protected override void RunUnit(SpatialBuild build, int group, long unit)
    {
        if (build.UnitJob == SpatialJob.Density)
        {
            build.Density!.RunUnit(group, unit, build);
        }
        else
        {
            RunRows(build, group, unit);
        }
    }

    private static ScaleRange RangeOf(in SpatialBuild.Extent extent, bool integer) =>
        !extent.HasValue ? new ScaleRange(0, 0, 0)
        : integer ? ScaleRange.FromInteger(extent.Low, extent.High)
        : ScaleRange.FromDouble(extent.Least, extent.Greatest);

    private static void SetAxes(SpatialBuild build, ScaleRange x, ScaleRange y)
    {
        var bits = SpatialLayout.Plane.BitsPerAxis;
        build.XRange = x;
        build.YRange = y;
        build.XAxis = new SpatialAxis(x, bits);
        build.YAxis = new SpatialAxis(y, bits);
    }

    /// <inheritdoc />
    private protected override void Queue(SpatialBuild build, SpatialJob next)
    {
        switch (next)
        {
            case SpatialJob.Range:
                build.BeginUnits(next, SpatialJob.EndRange);
                break;
            case SpatialJob.First:
                build.BeginUnits(next, SpatialJob.PublishCoarse);
                break;
            case SpatialJob.Pass:
                build.BeginUnits(next, SpatialJob.EndPass);
                break;
            case SpatialJob.Write:
                build.BeginUnits(next, SpatialJob.PublishFull);
                break;
            case SpatialJob.Density:
                build.LayDensity(build.Density!);
                build.BeginUnits(next, SpatialJob.EndDensityLevel);
                break;
            default:
                build.QueueSingle(next);
                break;
        }
    }

    /// <inheritdoc />
    private protected override SpatialJob Allocate(SpatialBuild build)
    {
        var length = Math.Min(X.Length, Y.Length);
        var start = Input.Rows.Start;
        var end = Math.Max(start, Input.Rows.EndIn(length));
        var rows = end - start;
        build.Lay(start, end, _tuning.RowsPerUnit);

        // MaxTableRows = max(1, ⌊TableShare × the bytes of the source / 32⌋) (design §3.4 "表の上限").
        var share = Math.Floor(_tuning.TableShare * rows * (_shape.XBytes + _shape.YBytes) / 32);
        build.Builder = new SpatialTableBuilder(SpatialLayout.Plane, _tuning, rows, (long)Math.Clamp(share, 1, int.MaxValue));
        if (rows > 0)
        {
            build.Copy = _allocator.Allocate(rows, [_shape.XStored, _shape.YStored], _shape.Mapped, Input.TempFolder, () => build.IsStopped);
            build.AllocateScratch(Input.XTransform is not null, Input.YTransform is not null);
            if (EncodingSpike.Values is not null)
            {
                // Spike #517: no axis, so the one region of 4 bytes a point is the encoding.
                EncodingSpike.Made = _allocator.Allocate(rows, [], _shape.Mapped, Input.TempFolder, () => build.IsStopped);
            }
        }

        if (Input.XRange is { } x && Input.YRange is { } y)
        {
            SetAxes(build, x, y);
            return SpatialJob.First;
        }

        return SpatialJob.Range;
    }

    /// <inheritdoc />
    private protected override SpatialJob? RunSingle(SpatialBuild build, SpatialJob job)
    {
        var builder = build.Builder!;
        switch (job)
        {
            case SpatialJob.EndRange:
                SetAxes(
                    build,
                    Input.XRange ?? RangeOf(build.JoinExtents(0), _shape.XInteger),
                    Input.YRange ?? RangeOf(build.JoinExtents(1), _shape.YInteger)
                );
                return SpatialJob.First;
            case SpatialJob.PublishCoarse:
                var more = builder.EndFirst();
                PublishCoarse(build, builder);
                return more ? SpatialJob.Pass : SpatialJob.Table;
            case SpatialJob.EndPass:
                return builder.EndPass() ? SpatialJob.Pass : SpatialJob.Table;
            case SpatialJob.Table:
                builder.BuildTable();

                // Only Dispose moves the state under the one job of the build.
                return TryMove(build, Counting, Writing) ? SpatialJob.Write : null;
            case SpatialJob.PublishFull:
                return PublishFull(build, builder) ? SpatialJob.PlanDensity : null;
            case SpatialJob.PlanDensity:
                var bytes = (build.End - build.Start) * (_shape.XBytes + _shape.YBytes);
                build.Density = new DensityBuilder(build.Full!, _tuning.DensitySplit, _tuning.RowsPerUnit, bytes, _tuning.TotalShare);
                return build.Density.NextLevel() ? SpatialJob.Density : SpatialJob.PublishDensity;
            case SpatialJob.EndDensityLevel:
                return build.Density!.NextLevel() ? SpatialJob.Density : SpatialJob.PublishDensity;
            default:
                PublishDensity(build);
                return null;
        }
    }

    private void PublishCoarse(SpatialBuild build, SpatialTableBuilder builder)
    {
        // Level 8 comes from the first counters, which the table stage frees; each level above is the sum of its four
        // children. A cell of level 8 is the upper 16 bits of a code: its x in the even bits and its y in the odd ones.
        const int Deepest = SpatialSnapshot.CoarseLevel;
        var coarse = new long[SpatialSnapshot.CoarseLength];
        var deepest = coarse.AsSpan(SpatialSnapshot.LevelOffset(Deepest));
        for (var cell = 0; cell < deepest.Length; cell++)
        {
            var x = (int)SpatialCode.Axis2((ulong)cell, 0);
            var y = (int)SpatialCode.Axis2((ulong)cell, 1);
            deepest[(y << Deepest) + x] = builder.FirstCount(cell);
        }

        for (var level = Deepest - 1; level >= 0; level--)
        {
            var side = 1 << level;
            var cells = coarse.AsSpan(SpatialSnapshot.LevelOffset(level), side * side);
            ReadOnlySpan<long> children = coarse.AsSpan(SpatialSnapshot.LevelOffset(level + 1), 4 * side * side);
            for (var y = 0; y < side; y++)
            {
                var upper = children.Slice(2 * y * 2 * side, 2 * side);
                var lower = children.Slice(((2 * y) + 1) * 2 * side, 2 * side);
                for (var x = 0; x < side; x++)
                {
                    cells[(y * side) + x] = upper[2 * x] + upper[(2 * x) + 1] + lower[2 * x] + lower[(2 * x) + 1];
                }
            }
        }

        build.Coarse = coarse;
        var contents = new SpatialSnapshot.Contents(
            build.XRange,
            build.YRange,
            coarse,
            builder.CountedPoints,
            builder.ExcludedCount,
            build.XVersion,
            build.YVersion,
            Disagreed: false
        );

        // A rebuild keeps the full snapshot of the build before it until its own is made (design §3.4 "公開の順").
        Publish(MakeCoarse(contents), unlessFull: true);
    }

    // Returns whether the build goes on to the density tiles: false when the index was disposed meanwhile.
    private bool PublishFull(SpatialBuild build, SpatialTableBuilder builder)
    {
        builder.FinishWrite(build.Copy);
        var contents = new SpatialSnapshot.Contents(
            build.XRange,
            build.YRange,
            build.Coarse!,
            builder.PointCount,
            builder.ExcludedCount,
            build.XVersion,
            build.YVersion,
            builder.Disagreed
        );
        var made = MakeFull(contents, builder, build.Copy);

        // The snapshot owns the copy from here on.
        build.Copy = null;

        // The build reads the table and the copy of its snapshot for the density tiles, so it borrows the snapshot as a
        // query does: a Dispose that gives the index's reference back meanwhile does not free it under the units.
        if (!Publish(made, unlessFull: false) || !made.TryAddReference())
        {
            return false;
        }

        build.Full = made;
        return TryMove(build, Writing, Density);
    }

    private void PublishDensity(SpatialBuild build)
    {
        var tiles = build.Density!.Finish();
        if (!TryAmend(() => build.Full!.AttachTiles(tiles)))
        {
            tiles.Dispose();
        }

        End(build, Density);
    }

    /// <summary>Records the exception a worker's read of a page threw (design §5.5.2 "読みの例外"): the first one stays.</summary>
    internal void FailRead(Exception exception) => Interlocked.CompareExchange(ref _readFault, exception, null);

    /// <summary>What the element types and the storage of the two columns decide for a build.</summary>
    /// <param name="XBytes">The bytes of one element of the x column.</param>
    /// <param name="YBytes">The bytes of one element of the y column.</param>
    /// <param name="XInteger">Whether x holds integers and has no transform, so that its range has an exact origin.</param>
    /// <param name="YInteger">Whether y holds integers and has no transform.</param>
    /// <param name="XStored">The bytes of one x value of the copy.</param>
    /// <param name="YStored">The bytes of one y value of the copy.</param>
    /// <param name="Mapped">Whether a column is memory-mapped, so that the copy goes to a temporary file.</param>
    private protected readonly record struct Shape(int XBytes, int YBytes, bool XInteger, bool YInteger, int XStored, int YStored, bool Mapped);
}
