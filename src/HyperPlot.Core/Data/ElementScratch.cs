namespace HyperPlot;

/// <summary>
/// The work area of one worker in a build of an <see cref="ElementIndex"/>: room for the elements of a unit, or of the
/// largest bucket the worker has sorted.
/// </summary>
internal sealed class ElementScratch
{
    /// <summary>The number of edges of an element.</summary>
    public const int EdgeCount = 4;

    private readonly double[][] _edges =
    [
        [],
        [],
        [],
        [],
    ];

    private int[] _starts = [];

    /// <summary>Gets the keys.</summary>
    public ulong[] Keys { get; private set; } = [];

    /// <summary>Gets room for as many 8-byte values as there are keys: the places of a unit's elements, or a pass of the sorting.</summary>
    public ulong[] Longs { get; private set; } = [];

    /// <summary>Gets the rows.</summary>
    public long[] Rows { get; private set; } = [];

    /// <summary>Gets the order of the elements: of a unit by their buckets, and of a bucket by its cells.</summary>
    public int[] Order { get; private set; } = [];

    /// <summary>Gets room for the order in a pass of the sorting.</summary>
    public int[] Pass { get; private set; } = [];

    /// <summary>Gets or sets the cells of the bucket that the worker sorts, the bucket's own cell first.</summary>
    public ElementNode[] Nodes { get; set; } = [];

    /// <summary>Gets the extents of the edges, in the order of the lanes, over the units the worker's group has.</summary>
    public SpatialBuild.Extent[] Extents { get; } =
    [SpatialBuild.Extent.Empty, SpatialBuild.Extent.Empty, SpatialBuild.Extent.Empty, SpatialBuild.Extent.Empty];

    /// <summary>Gets or sets the number of rows of the group that are not in the index.</summary>
    public long Excluded { get; set; }

    /// <summary>Returns room for one edge.</summary>
    /// <param name="edge">The edge: 0 to 3 for x0, y0, x1, and y1.</param>
    /// <returns>As many values as there are keys.</returns>
    public double[] Edge(int edge) => _edges[edge];

    /// <summary>Returns room for a value a bucket, which orders the rows of a unit.</summary>
    /// <param name="count">The number of values.</param>
    /// <returns>The values, not set.</returns>
    public Span<int> Starts(int count)
    {
        if (_starts.Length < count)
        {
            _starts = new int[count];
        }

        return _starts.AsSpan(0, count);
    }

    /// <summary>Makes room for a number of elements.</summary>
    /// <param name="count">The number.</param>
    public void Grow(int count)
    {
        if (Keys.Length >= count)
        {
            return;
        }

        // Some room more, so that buckets that grow little by little do not each allocate.
        var length = (int)Math.Min(count + (count / 4L), Array.MaxLength);
        for (var edge = 0; edge < EdgeCount; edge++)
        {
            _edges[edge] = new double[length];
        }

        Keys = new ulong[length];
        Longs = new ulong[length];
        Rows = new long[length];
        Order = new int[length];
        Pass = new int[length];
    }
}
