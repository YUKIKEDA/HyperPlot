namespace HyperPlot;

/// <summary>One build of an <see cref="OctreeIndex"/> (design §13.3 "構築の段"): the work areas, and what the stages made so far.</summary>
internal sealed class OctreeBuild : IndexBuild<OctreeJob>
{
    /// <summary>The region of the copy that holds the positions.</summary>
    public const int PositionRegion = 0;

    /// <summary>The region of the copy that holds the rows.</summary>
    public const int RowRegion = 1;

    private readonly OctreeScratch[] _scratch = new OctreeScratch[Groups];
    private readonly OctreeTuning _tuning;

    /// <summary>Initializes a new instance of the <see cref="OctreeBuild"/> class.</summary>
    /// <param name="sequence">The number of the build among the builds of the index.</param>
    /// <param name="tuning">The constants of the build.</param>
    public OctreeBuild(long sequence, OctreeTuning tuning)
        : base(sequence)
    {
        _tuning = tuning;
        for (var group = 0; group < Groups; group++)
        {
            _scratch[group] = new OctreeScratch();
        }
    }

    /// <summary>Gets the numbers of a Morton key of three axes.</summary>
    public static SpatialLayout Layout { get; } = SpatialLayout.Space;

    /// <summary>Gets or sets the copy, which the build owns until the snapshot takes it.</summary>
    public SpatialCopy? Copy { get; set; }

    /// <summary>Gets or sets the counters and the table of the buckets.</summary>
    public SpatialTableBuilder? Table { get; set; }

    /// <summary>Gets the ranges of x, y, and z in the scale space.</summary>
    public ScaleRange[] Ranges { get; } = [ScaleRange.None, ScaleRange.None, ScaleRange.None];

    /// <summary>Gets the grids of x, y, and z.</summary>
    public SpatialAxis[] Axes { get; } = new SpatialAxis[OctreeScratch.Axes];

    /// <summary>Gets the cubes that the workers sort, in the order of the keys. Each has a point.</summary>
    public OctreeBucket[] Buckets { get; private set; } = [];

    /// <summary>Gets or sets the snapshot that no reader has yet, which the build owns until it is published.</summary>
    public OctreeSnapshot? Made { get; set; }

    /// <summary>Returns the work area of a group.</summary>
    /// <param name="group">The group.</param>
    /// <returns>The work area.</returns>
    public OctreeScratch Scratch(int group) => _scratch[group];

    /// <summary>Joins the extents that the groups found on one axis.</summary>
    /// <param name="axis">The axis.</param>
    /// <returns>The extent.</returns>
    public SpatialBuild.Extent JoinExtents(int axis)
    {
        var joined = SpatialBuild.Extent.Empty;
        foreach (var scratch in _scratch)
        {
            joined.Join(scratch.Extents[axis]);
        }

        return joined;
    }

    /// <summary>Lists the leaves of the counting table that have points.</summary>
    public void ListBuckets()
    {
        var buckets = new List<OctreeBucket>();
        List(0, buckets);
        Buckets = [.. buckets];
    }

    /// <summary>
    /// Gives the points of grid cells that hold several buckets to the nodes of those cells, from the top level down: of the
    /// buckets in a cell, the one whose next head comes first in the shuffled order gives it (design §13.3 "桶をまたぐ間引き").
    /// </summary>
    public void Compete()
    {
        var more = true;
        for (var level = 0; more; level++)
        {
            more = false;
            var cellLevel = level + _tuning.ThinningBits;
            for (var first = 0; first < Buckets.Length; )
            {
                if (Buckets[first].Level <= cellLevel)
                {
                    first++;
                    continue;
                }

                more = true;
                var cell = CellOf(Buckets[first], cellLevel);
                var least = ulong.MaxValue;
                OctreeBucket? best = null;
                for (; first < Buckets.Length && Buckets[first].Level > cellLevel && CellOf(Buckets[first], cellLevel) == cell; first++)
                {
                    var bucket = Buckets[first];
                    if (bucket.HeadsTaken < bucket.Heads.Length && bucket.Heads[bucket.HeadsTaken].Priority <= least)
                    {
                        (least, best) = (bucket.Heads[bucket.HeadsTaken].Priority, bucket);
                    }
                }

                best?.TakeHead(level);
            }
        }
    }

    /// <summary>Returns the cube of a level that holds a bucket.</summary>
    /// <param name="bucket">The bucket.</param>
    /// <param name="level">The level, no deeper than the bucket's.</param>
    /// <returns>The cube.</returns>
    public static ulong CellOf(OctreeBucket bucket, int level) => bucket.Code >> (Layout.Dimensions * (bucket.Level - level));

    /// <summary>Frees the counters, the points set apart, the copy that no snapshot has taken, and the snapshot that was not published.</summary>
    private protected override void FreeCore()
    {
        Table?.Dispose();
        foreach (var bucket in Buckets)
        {
            bucket.Dispose();
        }

        Copy?.Dispose();
        Made?.Free();
    }

    private void List(int row, List<OctreeBucket> buckets)
    {
        var cell = Table!.Rows()[row];
        if (cell.Kind == (byte)SpatialCellKind.Inner)
        {
            for (var child = 0; child < Layout.ChildCount; child++)
            {
                List(cell.FirstChild + child, buckets);
            }
        }
        else if (cell.Count > 0)
        {
            buckets.Add(new OctreeBucket(cell, cell.Count > _tuning.BucketTarget));
        }
    }
}
