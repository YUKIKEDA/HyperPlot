namespace HyperPlot;

/// <summary>
/// The colors and the sizes of the points of a large scatter layer, which a <see cref="PlotWorkerPool"/> puts into the order
/// of the copy of a <see cref="SpatialIndex"/> after the index is made (design §5.5.2 "行 R3d2 のエンコードの列"). They are made
/// again when a value of their columns or a scale changes, and the index is not.
/// </summary>
/// <remarks>
/// The encodings belong to one snapshot of the index: a layer whose x or y changed makes new ones for the new snapshot. Until
/// the first build ends, <see cref="WorkerIndex{TSnapshot, TBuild, TJob}.Acquire"/> lends a snapshot that holds nothing. Dispose
/// the encodings before their columns; the index may be disposed before them.
/// </remarks>
internal sealed class PointEncodings : WorkerIndex<PointEncodingSnapshot, PointEncodingBuild, PointEncodingJob>
{
    private readonly PointEncodingTuning _tuning;
    private readonly SpatialCopyAllocator _allocator;
    private readonly Column[] _columns;
    private readonly Column? _color;
    private readonly Column? _size;
    private PointEncodingMap _map;
    private long _mapVersion;

    // The codes of a snapshot that was replaced, for the next build.
    private SpatialCopy? _spare;
    private bool _closed;

    /// <summary>Initializes a new instance of the <see cref="PointEncodings"/> class.</summary>
    /// <param name="pool">The pool that makes the encodings.</param>
    /// <param name="points">The snapshot of the index, which the caller borrows: full, with its density tiles.</param>
    /// <param name="input">The columns and the scales.</param>
    /// <param name="columns">The columns of <paramref name="input"/>.</param>
    /// <param name="tuning">The constants of the build.</param>
    /// <param name="allocator">What makes the memory of the codes.</param>
    internal PointEncodings(
        PlotWorkerPool pool,
        SpatialSnapshot points,
        in PointEncodingInput input,
        Column[] columns,
        PointEncodingTuning tuning,
        SpatialCopyAllocator allocator
    )
        : base(pool, columns)
    {
        Points = points;
        (_color, _size, _map) = (input.Color, input.Size, input.Map);
        _columns = columns;
        _tuning = tuning;
        _allocator = allocator;
        points.TryAddReference();
        Begin(new PointEncodingSnapshot(this, input.Map));
    }

    /// <summary>Gets the snapshot of the index whose points have the encodings.</summary>
    public SpatialSnapshot Points { get; }

    /// <summary>Gets a value indicating whether the codes of a replaced snapshot wait for the next build. The tests see the reuse with it.</summary>
    internal bool HasSpare => Volatile.Read(ref _spare) is not null;

    /// <inheritdoc />
    private protected override string Name => nameof(PointEncodings);

    /// <inheritdoc />
    private protected override PointEncodingJob FirstJob => PointEncodingJob.Allocate;

    /// <inheritdoc />
    private protected override Action<PointEncodingJob, long>? JobEnded => _tuning.JobEnded;

    /// <inheritdoc />
    private protected override long SettingsVersion => Volatile.Read(ref _mapVersion);

    /// <summary>
    /// Sets the scales. The encodings are made again at the next <see cref="WorkerIndex{TSnapshot, TBuild, TJob}.Acquire"/>
    /// when the scales are not those they were made with. One thread at a time calls it.
    /// </summary>
    /// <param name="map">The scales, for the same columns.</param>
    /// <exception cref="ArgumentException">The map does not have a color or a size scale exactly where the encodings have the column.</exception>
    public void SetMap(PointEncodingMap map)
    {
        CheckMap(_color, _size, map);
        if (map == _map)
        {
            return;
        }

        // A build reads the version before the map: one that reads the new map with the old version is only made again.
        Volatile.Write(ref _map, map);
        Interlocked.Increment(ref _mapVersion);
    }

    /// <summary>Throws unless a map has a scale exactly for each column.</summary>
    /// <param name="color">The color column.</param>
    /// <param name="size">The size column.</param>
    /// <param name="map">The map.</param>
    internal static void CheckMap(Column? color, Column? size, PointEncodingMap map)
    {
        if (color is null != map.Color is null || size is null != map.Size is null)
        {
            ThrowHelper.ThrowPointEncodingScales();
        }
    }

    /// <summary>Returns whether the versions that a build recorded are those of the columns and the scales now.</summary>
    /// <param name="versions">The versions.</param>
    /// <returns>Whether nothing has moved since.</returns>
    internal bool HasVersions(ReadOnlySpan<long> versions)
    {
        for (var column = 0; column < _columns.Length; column++)
        {
            if (versions.IsEmpty || _columns[column].Version != versions[column])
            {
                return false;
            }
        }

        return SettingsVersion == versions[^1];
    }

    /// <summary>Takes the codes of a snapshot that nothing reads any more: for the next build, or to free them.</summary>
    /// <param name="codes">The codes.</param>
    internal void GiveBack(SpatialCopy codes)
    {
        if (Interlocked.CompareExchange(ref _spare, codes, null) is not null)
        {
            codes.Dispose();
            return;
        }

        // Each side writes with a full barrier and then reads the other's word: after the disposal one of them frees it.
        if (Volatile.Read(ref _closed))
        {
            Interlocked.Exchange(ref _spare, null)?.Dispose();
        }
    }

    /// <inheritdoc />
    private protected override void OnDisposed()
    {
        Volatile.Write(ref _closed, true);
        Interlocked.Exchange(ref _spare, null)?.Dispose();
        Points.Release();
    }

    /// <inheritdoc />
    private protected override PointEncodingBuild MakeBuild(long sequence) => new(sequence, Volatile.Read(ref _map), _tuning.RowsPerUnit);

    /// <inheritdoc />
    private protected override PointEncodingJob Allocate(PointEncodingBuild build)
    {
        build.Lay(0, Points.PointCount, _tuning.RowsPerUnit);
        if (Points.PointCount > 0)
        {
            build.Codes = Interlocked.Exchange(ref _spare, null)
                ?? _allocator.AllocateValues(Points.PointCount, PointCode.Bytes, Points.IsCopyMapped, Points.Index.Input.TempFolder, () =>
                    build.IsStopped
                );
        }

        return PointEncodingJob.Write;
    }

    /// <inheritdoc />
    private protected override PointEncodingJob? RunSingle(PointEncodingBuild build, PointEncodingJob job)
    {
        switch (job)
        {
            case PointEncodingJob.EndWrite:
                // A layer without a color column needs tiles only when its density tiles count points that are not drawn.
                if (_color is not null || build.Join().Drawn < Points.PointCount)
                {
                    build.Means = MakeMeans(build);
                }

                return TryMove(build, Counting, Density) ? NextLevel(build) : null;
            case PointEncodingJob.EndMeanLevel:
                return NextLevel(build);
            default:
                build.Means?.FindLargest(build);
                if (Publish(new PointEncodingSnapshot(this, build), unlessFull: false))
                {
                    End(build, Density);
                }

                return null;
        }
    }

    /// <inheritdoc />
    private protected override void RunUnit(PointEncodingBuild build, int group, long unit)
    {
        if (build.UnitJob == PointEncodingJob.Means)
        {
            build.Means!.RunUnit(group, unit, build);
        }
        else
        {
            Write(build, group, unit);
        }
    }

    /// <inheritdoc />
    private protected override void Queue(PointEncodingBuild build, PointEncodingJob next)
    {
        switch (next)
        {
            case PointEncodingJob.Write:
                build.BeginUnits(next, PointEncodingJob.EndWrite);
                break;
            case PointEncodingJob.Means:
                build.LayLevel(build.Means!.Levels);
                build.BeginUnits(next, PointEncodingJob.EndMeanLevel);
                break;
            default:
                build.QueueSingle(next);
                break;
        }
    }

    private static PointEncodingJob NextLevel(PointEncodingBuild build) =>
        build.Means is { } means && means.Levels.NextLevel() ? PointEncodingJob.Means : PointEncodingJob.Publish;

    private MeanBuilder MakeMeans(PointEncodingBuild build)
    {
        // P-8 counts the color column as source data beside x and y, once if it is one of them; a uniform column stores no
        // values.
        var index = Points.Index;
        var rows = Math.Max(0, index.Input.Rows.EndIn(index.X.Length) - index.Input.Rows.Start);
        var sourceBytes =
            rows * (index.RowBytes + (_color is null or UniformColumn || _color == index.X || _color == index.Y ? 0L : _color.KeyBytes));
        return new MeanBuilder(Points, _color, build, _tuning.RowsPerUnit, (long)Math.Floor(_tuning.TotalShare * sourceBytes));
    }

    // Writes the codes of a unit's points: their values are read at the rows they came from, and mapped a unit at a time.
    private void Write(PointEncodingBuild build, int group, long unit)
    {
        var (first, count) = build.RowsOf(unit);
        var scratch = build.ScratchOf(group);
        var rows = scratch.Rows.AsSpan(0, count);
        var codes = build.Codes!.GetRegion<uint>(0).Write(first, count);
        Points.ReadRows(first, rows);

        var colors = Span<double>.Empty;
        if (_color is not null)
        {
            colors = scratch.Colors.AsSpan(0, count);
            _color.ReadRows(rows, colors);
        }

        var sizes = Span<double>.Empty;
        if (_size is not null)
        {
            sizes = scratch.Sizes.AsSpan(0, count);
            _size.ReadRows(rows, sizes);
        }

        var squares = build.Map.Encode(colors, scratch.Mapped, sizes, codes);
        long drawn = 0;

        // The range is that of the values, not of what the scale makes of them, and of the drawn points alone: a value that the
        // scale does not map, such as a marker of a missing one, would take the precision of every mean.
        var (least, greatest) = (double.PositiveInfinity, double.NegativeInfinity);
        for (var i = 0; i < codes.Length; i++)
        {
            if (!PointCode.IsDrawn(codes[i]))
            {
                continue;
            }

            drawn++;
            if (!colors.IsEmpty)
            {
                (least, greatest) = (Math.Min(least, colors[i]), Math.Max(greatest, colors[i]));
            }
        }

        var before = scratch.Totals;
        scratch.Totals = new PointEncodingBuild.Totals(
            before.Drawn + drawn,
            before.Squares + squares,
            Math.Min(before.Least, least),
            Math.Max(before.Greatest, greatest)
        );
    }
}
