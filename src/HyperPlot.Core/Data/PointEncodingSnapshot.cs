namespace HyperPlot;

/// <summary>
/// The encodings of a layer's points at one moment (design §5.5.2 "行 R3d2 のエンコードの列"): the code of each point in the
/// order of the index's copy, the mean of the squares of the diameters, and the tiles of the means of the colors. It
/// borrows the snapshot of the index that its points are in. Reading allocates nothing.
/// </summary>
internal sealed class PointEncodingSnapshot : IndexSnapshot
{
    private readonly PointEncodings _owner;
    private readonly long[] _versions;
    private readonly SpatialCopy? _codes;

    /// <summary>Initializes a new instance of the <see cref="PointEncodingSnapshot"/> class that holds nothing.</summary>
    /// <param name="owner">The encodings.</param>
    /// <param name="map">The scales the encodings begin with.</param>
    internal PointEncodingSnapshot(PointEncodings owner, PointEncodingMap map)
        : base(owner.Pool)
    {
        _owner = owner;
        _versions = [];
        Map = map;
        ColorMap = map with { Size = null, SizeTransform = null };
    }

    /// <summary>Initializes a new instance of the <see cref="PointEncodingSnapshot"/> class, which takes the codes and the tiles from a build.</summary>
    /// <param name="owner">The encodings, which borrow the index's snapshot while the build runs.</param>
    /// <param name="build">The build, after its last stage.</param>
    internal PointEncodingSnapshot(PointEncodings owner, PointEncodingBuild build)
        : base(owner.Pool)
    {
        _owner = owner;
        _versions = build.Versions;
        Map = build.Map;
        ColorMap = Map with { Size = null, SizeTransform = null };
        IsFull = true;
        var totals = build.Join();
        DrawnCount = totals.Drawn;
        MeanSquaredDiameter =
            Map.Size is null ? null
            : totals.Drawn > 0 ? totals.Squares / totals.Drawn
            : 0;

        // Nothing below throws: the tiles, the codes, and the reference go from the build to the snapshot once.
        Means = build.Means?.Finish();
        _codes = build.Codes;
        build.Codes = null;
        owner.Points.TryAddReference();
    }

    /// <summary>
    /// Gets a value indicating whether the snapshot may differ from the columns and the scales now: the first build has not
    /// ended, or a column's version or the scales have moved since its build began.
    /// </summary>
    public bool IsProvisional => !IsFull || !MatchesColumns;

    /// <summary>Gets the scales that the codes were made with.</summary>
    public PointEncodingMap Map { get; }

    /// <summary>Gets the number of points that are drawn: their color and their size are there.</summary>
    public long DrawnCount { get; }

    /// <summary>
    /// Gets the mean of the squares of the diameters of the drawn points, in DIPs squared, from which the area of the marks is
    /// predicted; 0 when no point is drawn, and <see langword="null"/> without a size column.
    /// </summary>
    public double? MeanSquaredDiameter { get; }

    /// <summary>
    /// Gets the tiles of the means of the color values, or, without a color column, those of the counts of the drawn points.
    /// <see langword="null"/> before the first build ends, and without a color column when every point is drawn.
    /// </summary>
    public MeanTiles? Means { get; }

    /// <summary>Gets the map of the color alone, which takes a mean to its color.</summary>
    public PointEncodingMap ColorMap { get; }

    /// <summary>Gets the bytes of the codes.</summary>
    public long CodeBytes => _codes?.ByteCount ?? 0;

    /// <inheritdoc />
    internal override bool IsFull { get; }

    /// <inheritdoc />
    internal override bool MatchesColumns => _owner.HasVersions(_versions);

    /// <inheritdoc />
    private protected override bool OwnsMemory => IsFull;

    /// <summary>Returns the codes of a run of the points (<see cref="PointCode"/>).</summary>
    /// <param name="first">The position of the first point in the copy of the index.</param>
    /// <param name="count">The number of points.</param>
    /// <returns>The codes, which are readable until the snapshot is released.</returns>
    /// <exception cref="InvalidOperationException">The first build has not ended.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The points are not all among the points of the index.</exception>
    public ReadOnlySpan<uint> Read(long first, int count)
    {
        if (!IsFull)
        {
            ThrowHelper.ThrowPointEncodingsMissing();
        }

        var points = _owner.Points.PointCount;
        if (first < 0 || count < 0 || count > points - first)
        {
            ThrowHelper.ThrowSpatialPointsOutOfRange(first, count, points);
        }

        return count == 0 ? default : _codes!.GetRegion<uint>(0).Read(first, count);
    }

    /// <summary>Gives the codes back to the encodings, which use them for the next build, and frees the tiles.</summary>
    private protected override void FreeCore()
    {
        if (!IsFull)
        {
            return;
        }

        if (_codes is not null)
        {
            _owner.GiveBack(_codes);
        }

        Means?.Dispose();
        _owner.Points.Release();
    }
}
