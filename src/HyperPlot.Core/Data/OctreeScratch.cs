namespace HyperPlot;

/// <summary>The work area of one group of the build of an <see cref="OctreeIndex"/>. Its arrays grow and are kept for the next unit.</summary>
internal sealed class OctreeScratch
{
    /// <summary>The number of axes.</summary>
    public const int Axes = 3;

    private readonly double[][] _values =
    [
        [],
        [],
        [],
    ];

    /// <summary>Gets the least and the greatest value of each axis so far.</summary>
    public SpatialBuild.Extent[] Extents { get; } = [SpatialBuild.Extent.Empty, SpatialBuild.Extent.Empty, SpatialBuild.Extent.Empty];

    /// <summary>Gets the codes of the rows of a unit, or their places in the copy.</summary>
    public ulong[] Codes { get; private set; } = [];

    /// <summary>Gets the level of the bucket of each code.</summary>
    public byte[] Levels { get; private set; } = [];

    /// <summary>Gets the points of a bucket.</summary>
    public OctreeItem[] Items { get; private set; } = [];

    /// <summary>Gets room for as many points as <see cref="Items"/>.</summary>
    public OctreeItem[] Room { get; private set; } = [];

    /// <summary>Gets the nodes made so far of a bucket.</summary>
    public List<OctreeNode> Nodes { get; } = [];

    /// <summary>Returns the values of an axis.</summary>
    /// <param name="axis">The axis.</param>
    /// <returns>As many values as <see cref="GrowRows"/> made room for.</returns>
    public double[] Values(int axis) => _values[axis];

    /// <summary>Makes room for the rows of a unit.</summary>
    /// <param name="count">The number of rows.</param>
    public void GrowRows(int count)
    {
        if (Codes.Length >= count)
        {
            return;
        }

        for (var axis = 0; axis < Axes; axis++)
        {
            _values[axis] = new double[count];
        }

        Codes = new ulong[count];
        Levels = new byte[count];
    }

    /// <summary>Makes room for the points of a bucket.</summary>
    /// <param name="count">The number of points.</param>
    /// <param name="most">The most points of a bucket.</param>
    public void GrowItems(int count, int most)
    {
        if (Items.Length < count)
        {
            // Some room more, so that buckets that grow little by little do not each allocate.
            var length = (int)Math.Max(count, Math.Min(most, count + (count / 4L)));
            (Items, Room) = ([], []);
            Items = new OctreeItem[length];
            Room = new OctreeItem[length];
        }
    }
}
