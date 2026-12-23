namespace HyperPlot;

/// <summary>One build of <see cref="PointEncodings"/>: the work areas, and what the stages made so far.</summary>
internal sealed class PointEncodingBuild : IndexBuild<PointEncodingJob>
{
    private readonly Scratch[] _scratch = new Scratch[Groups];

    /// <summary>Initializes a new instance of the <see cref="PointEncodingBuild"/> class.</summary>
    /// <param name="sequence">The number of the build among the builds of the encodings.</param>
    /// <param name="map">The scales that the build reads.</param>
    /// <param name="rowsPerUnit">The most points of a unit.</param>
    public PointEncodingBuild(long sequence, PointEncodingMap map, int rowsPerUnit)
        : base(sequence)
    {
        Map = map;
        for (var group = 0; group < Groups; group++)
        {
            _scratch[group] = new Scratch(rowsPerUnit);
        }
    }

    /// <summary>Gets the scales that the build reads.</summary>
    public PointEncodingMap Map { get; }

    /// <summary>Gets or sets the codes, which the build owns until the snapshot takes them.</summary>
    public SpatialCopy? Codes { get; set; }

    /// <summary>Gets or sets the builder of the tiles of the means, which the build owns.</summary>
    public MeanBuilder? Means { get; set; }

    /// <summary>Returns the work area of a group.</summary>
    /// <param name="group">The group, which the calling worker has.</param>
    /// <returns>The work area.</returns>
    public Scratch ScratchOf(int group) => _scratch[group];

    /// <summary>Joins what the units found, group by group: the groups have the same points whatever the number of workers.</summary>
    /// <returns>The totals over the points.</returns>
    public Totals Join()
    {
        var totals = Totals.Empty;
        foreach (var scratch in _scratch)
        {
            totals = new Totals(
                totals.Drawn + scratch.Totals.Drawn,
                totals.Squares + scratch.Totals.Squares,
                Math.Min(totals.Least, scratch.Totals.Least),
                Math.Max(totals.Greatest, scratch.Totals.Greatest)
            );
        }

        return totals;
    }

    /// <summary>Frees the codes and the tiles that no snapshot has taken.</summary>
    private protected override void FreeCore()
    {
        Codes?.Dispose();
        Means?.Dispose();
    }

    /// <summary>What a run of the points holds.</summary>
    /// <param name="Drawn">The points that are drawn.</param>
    /// <param name="Squares">The sum of the squares of their diameters, in DIPs squared.</param>
    /// <param name="Least">The least color value of the drawn points, or +∞.</param>
    /// <param name="Greatest">The greatest color value of the drawn points, or −∞.</param>
    internal readonly record struct Totals(long Drawn, double Squares, double Least, double Greatest)
    {
        /// <summary>Gets the totals of no point.</summary>
        public static Totals Empty => new(0, 0, double.PositiveInfinity, double.NegativeInfinity);
    }

    /// <summary>The work area of one group: the rows and the values of a unit's points.</summary>
    /// <param name="length">The most points of a unit.</param>
    internal sealed class Scratch(int length)
    {
        /// <summary>Gets the rows of the points in the columns.</summary>
        public long[] Rows { get; } = new long[length];

        /// <summary>Gets the color values of the points.</summary>
        public double[] Colors { get; } = new double[length];

        /// <summary>Gets the color values in the space of the color scale.</summary>
        public double[] Mapped { get; } = new double[length];

        /// <summary>Gets the size values of the points.</summary>
        public double[] Sizes { get; } = new double[length];

        /// <summary>Gets the codes of the points in the grid of the index.</summary>
        public ulong[] Cells { get; } = new ulong[length];

        /// <summary>Gets or sets what the units of the group found.</summary>
        public Totals Totals { get; set; } = Totals.Empty;
    }
}
