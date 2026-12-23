namespace HyperPlot.Tests;

/// <summary>
/// The complete index of points in two arrays, and the encodings of a color and a size value for each row: what the tests of
/// the encodings of a layer's points start from (design §5.5.2 "行 R3d2 のエンコードの列"). The columns read the arrays, so a
/// test changes a value by writing it and calling <see cref="Column{T}.Invalidate(long, long)"/>.
/// </summary>
internal sealed class EncodingRig : IDisposable
{
    private readonly SpatialBuilt _index;
    private readonly List<PointEncodings> _made = [];

    /// <summary>Initializes a new instance of the <see cref="EncodingRig"/> class and waits for the index.</summary>
    /// <param name="xs">The x of each row.</param>
    /// <param name="ys">The y of each row.</param>
    /// <param name="workers">The threads of the pool of the encodings.</param>
    /// <param name="split">The points above which a cell has a density tile.</param>
    /// <param name="rows">The rows of the index, or <see langword="null"/> for every row.</param>
    public EncodingRig(double[] xs, double[] ys, int workers = 3, int split = 256, RowRange? rows = null)
    {
        var input = new SpatialIndexInput { Rows = rows ?? RowRange.All };
        _index = SpatialBuilt.Of(xs, ys, input, tuning: SpatialReference.Small with { DensitySplit = split, TotalShare = 1e6 });
        Pool = new PlotWorkerPool(workers);
    }

    /// <summary>Gets the constants of the tests: units of 256 points, and tiles that are never capped.</summary>
    public static PointEncodingTuning Small => new(RowsPerUnit: 256) { TotalShare = 1e6 };

    /// <summary>Gets a color map of 256 different colors, red up and green down, so that a color tells its place in the table.</summary>
    public static ColorMap Places { get; } = new(new Color(0, 255, 0, 255), new Color(255, 0, 0, 255));

    /// <summary>Gets the snapshot of the index.</summary>
    public SpatialSnapshot Points => _index.Snapshot;

    /// <summary>Gets the index.</summary>
    public SpatialIndex Index => _index.Index;

    /// <summary>Gets the pool that makes the encodings.</summary>
    public PlotWorkerPool Pool { get; }

    /// <summary>Gets the allocator of the codes, which records each request.</summary>
    public RecordingCopyAllocator Allocator { get; } = new();

    /// <summary>Returns a color scale over a domain, as a plan compiles it.</summary>
    /// <param name="spec">The scale.</param>
    /// <param name="low">The low end of the domain in the scale's space.</param>
    /// <param name="high">The high end of the domain in the scale's space.</param>
    /// <returns>The scale.</returns>
    public static ColorScale ColorsOf(ColorScaleSpec spec, double low, double high)
    {
        var scale = new ColorScale();
        scale.Set(spec, Palettes.Tab10, null);
        scale.Domain = new ScaleRange(0, low, high);
        scale.CheckMiddle();
        return scale;
    }

    /// <summary>Returns a size scale over a domain, as a plan compiles it.</summary>
    /// <param name="spec">The scale.</param>
    /// <param name="low">The low end of the domain in the scale's space.</param>
    /// <param name="high">The high end of the domain in the scale's space.</param>
    /// <returns>The scale.</returns>
    public static SizeScale SizesOf(SizeScaleSpec spec, double low, double high)
    {
        var scale = new SizeScale();
        scale.Set(spec);
        scale.Domain = new ScaleRange(0, low, high);
        return scale;
    }

    /// <summary>Starts encodings and does not wait for them. The rig disposes them.</summary>
    /// <param name="input">The columns and the scales.</param>
    /// <param name="tuning">The constants, or <see langword="null"/> for <see cref="Small"/>.</param>
    /// <returns>The encodings.</returns>
    public PointEncodings Start(in PointEncodingInput input, PointEncodingTuning? tuning = null)
    {
        var made = Pool.BuildPointEncodings(Points, input, tuning ?? Small, Allocator);
        _made.Add(made);
        return made;
    }

    /// <summary>Makes encodings and waits for their first build.</summary>
    /// <param name="input">The columns and the scales.</param>
    /// <param name="tuning">The constants, or <see langword="null"/> for <see cref="Small"/>.</param>
    /// <returns>The encodings.</returns>
    public PointEncodings Build(in PointEncodingInput input, PointEncodingTuning? tuning = null)
    {
        var made = Start(input, tuning);
        Eventually.Completes(made.Completion);
        return made;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var made in _made)
        {
            made.Dispose();
        }

        Pool.Dispose();
        _index.Dispose();
    }
}
