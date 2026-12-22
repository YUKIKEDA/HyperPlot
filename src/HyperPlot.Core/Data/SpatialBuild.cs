namespace HyperPlot;

/// <summary>
/// One build of a <see cref="SpatialIndex"/> (design §3.4 "構築の段"): the work areas of its groups, and what the stages
/// made so far.
/// </summary>
internal sealed class SpatialBuild : IndexBuild<SpatialJob>
{
    private readonly Scratch[] _scratch = new Scratch[Groups];

    /// <summary>Initializes a new instance of the <see cref="SpatialBuild"/> class.</summary>
    /// <param name="sequence">The number of the build among the builds of the index.</param>
    public SpatialBuild(long sequence)
        : base(sequence)
    {
        for (var group = 0; group < Groups; group++)
        {
            _scratch[group] = new Scratch();
        }
    }

    /// <summary>Gets the version of the x column when the build began.</summary>
    public long XVersion => Versions[0];

    /// <summary>Gets the version of the y column when the build began.</summary>
    public long YVersion => Versions[1];

    /// <summary>Gets or sets the builder of the table, which the build owns.</summary>
    public SpatialTableBuilder? Builder { get; set; }

    /// <summary>Gets or sets the copy, which the build owns until the full snapshot takes it.</summary>
    public SpatialCopy? Copy { get; set; }

    /// <summary>Gets or sets the full snapshot that the build published and borrows while it makes the density tiles.</summary>
    public SpatialSnapshot? Full { get; set; }

    /// <summary>Gets or sets the builder of the density tiles, which the build owns.</summary>
    public DensityBuilder? Density { get; set; }

    /// <summary>Gets or sets the counts of levels 0 to 8, which the snapshots of the build share.</summary>
    public long[]? Coarse { get; set; }

    /// <summary>Gets or sets the range of x.</summary>
    public ScaleRange XRange { get; set; }

    /// <summary>Gets or sets the range of y.</summary>
    public ScaleRange YRange { get; set; }

    /// <summary>Gets or sets the quantization of x.</summary>
    public SpatialAxis XAxis { get; set; }

    /// <summary>Gets or sets the quantization of y.</summary>
    public SpatialAxis YAxis { get; set; }

    /// <summary>Allocates the work areas of the groups that have a unit: the codes, and the transformed values of each axis with a transform.</summary>
    /// <param name="x">Whether x has a transform.</param>
    /// <param name="y">Whether y has a transform.</param>
    public void AllocateScratch(bool x, bool y)
    {
        for (var group = 0; group < Groups; group++)
        {
            if (HasUnits(group))
            {
                var scratch = _scratch[group];
                scratch.Codes = new ulong[UnitLength];
                scratch.X = x ? new double[UnitLength] : null;
                scratch.Y = y ? new double[UnitLength] : null;
            }
        }
    }

    /// <summary>Returns the work area of a group for codes.</summary>
    /// <param name="group">The group.</param>
    /// <returns>Room for the codes of one unit.</returns>
    public ulong[] Codes(int group) => _scratch[group].Codes;

    /// <summary>Returns the work area of a group for the transformed values of an axis.</summary>
    /// <param name="group">The group.</param>
    /// <param name="axis">The axis: 0 for x and 1 for y.</param>
    /// <returns>Room for the values of one unit. The axis has a transform.</returns>
    public double[] Transformed(int group, int axis) => (axis == 0 ? _scratch[group].X : _scratch[group].Y)!;

    /// <summary>Returns what a group has seen of an axis in the range stage.</summary>
    /// <param name="group">The group.</param>
    /// <param name="axis">The axis: 0 for x and 1 for y.</param>
    /// <returns>The extent of the group, which only the worker that has the group writes.</returns>
    public ref Extent ExtentOf(int group, int axis)
    {
        var scratch = _scratch[group];
        if (axis == 0)
        {
            return ref scratch.XExtent;
        }

        return ref scratch.YExtent;
    }

    /// <summary>Joins what the groups have seen of an axis.</summary>
    /// <param name="axis">The axis: 0 for x and 1 for y.</param>
    /// <returns>The extent of every unit.</returns>
    public Extent JoinExtents(int axis)
    {
        var joined = Extent.Empty;
        for (var group = 0; group < Groups; group++)
        {
            joined.Join(ExtentOf(group, axis));
        }

        return joined;
    }

    /// <summary>
    /// Cuts the units of one level of density tiles into the groups: each group has whole tiles (design §3.4
    /// "密度タイル"). The caller is the one job that runs in the build, and no unit is left to take.
    /// </summary>
    /// <param name="density">The builder, after it began a level.</param>
    public void LayDensity(DensityBuilder density)
    {
        Span<long> starts = stackalloc long[Groups + 1];
        for (var group = 0; group <= Groups; group++)
        {
            starts[group] = density.GroupStart(group);
        }

        LayGroups(density.UnitCount, starts);
    }

    /// <summary>
    /// Frees the builder, the copy, and the density tiles that no snapshot has taken, and gives the borrowed snapshot
    /// back.
    /// </summary>
    private protected override void FreeCore()
    {
        Builder?.Dispose();
        Copy?.Dispose();
        Density?.Dispose();
        Full?.Release();
    }

    /// <summary>The least and the greatest finite value that the range stage has seen of one axis.</summary>
    internal struct Extent
    {
        /// <summary>The least value of an axis that holds integers and has no transform.</summary>
        public long Low;

        /// <summary>The greatest value of an axis that holds integers and has no transform.</summary>
        public long High;

        /// <summary>The least value of any other axis.</summary>
        public double Least;

        /// <summary>The greatest value of any other axis.</summary>
        public double Greatest;

        /// <summary>Gets the extent of no value.</summary>
        public static Extent Empty =>
            new()
            {
                Low = long.MaxValue,
                High = long.MinValue,
                Least = double.PositiveInfinity,
                Greatest = double.NegativeInfinity,
            };

        /// <summary>Gets a value indicating whether a finite value was seen.</summary>
        public readonly bool HasValue => Low <= High || Least <= Greatest;

        /// <summary>Takes in another extent.</summary>
        /// <param name="other">The other extent.</param>
        public void Join(in Extent other)
        {
            Low = Math.Min(Low, other.Low);
            High = Math.Max(High, other.High);
            Least = Math.Min(Least, other.Least);
            Greatest = Math.Max(Greatest, other.Greatest);
        }
    }

    private sealed class Scratch
    {
        public ulong[] Codes = [];
        public double[]? X;
        public double[]? Y;
        public Extent XExtent = Extent.Empty;
        public Extent YExtent = Extent.Empty;
    }
}
