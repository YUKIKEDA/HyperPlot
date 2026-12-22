using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>One build of an <see cref="ElementIndex"/> (design §3.4 "要素の索引"): the work areas, and what the stages made so far.</summary>
internal sealed unsafe class ElementBuild : IndexBuild<ElementJob>
{
    /// <summary>The number that a row outside the index has in place of a bucket.</summary>
    public const ushort NoBucket = ushort.MaxValue;

    private readonly ElementScratch[] _scratch = new ElementScratch[Groups];

    // One number a row, from the counting to the end of the writing: the writing puts a row where the counting made room
    // for it, whatever the column holds by then.
    private ushort* _numbers;

    // The place of the next element of each bucket, for each group: a group's rows follow those of the groups before it.
    private long[] _places = [];

    /// <summary>Initializes a new instance of the <see cref="ElementBuild"/> class.</summary>
    /// <param name="sequence">The number of the build among the builds of the index.</param>
    public ElementBuild(long sequence)
        : base(sequence)
    {
        for (var group = 0; group < Groups; group++)
        {
            _scratch[group] = new ElementScratch();
        }
    }

    /// <summary>Gets or sets the copy, which the build owns until the snapshot takes it.</summary>
    public SpatialCopy? Copy { get; set; }

    /// <summary>Gets or sets the map of x to shares of its range.</summary>
    public ElementAxis XAxis { get; set; }

    /// <summary>Gets or sets the map of y to shares of its range.</summary>
    public ElementAxis YAxis { get; set; }

    /// <summary>Gets or sets the cut of the keys into buckets.</summary>
    public ElementPartition Partition { get; set; } = null!;

    /// <summary>Gets the place of the first element of each bucket, and the number of elements after the last bucket's.</summary>
    public long[] BucketStarts { get; private set; } = [];

    /// <summary>Gets the cells of each bucket, the bucket's own cell first. A bucket without an element has none.</summary>
    public ElementNode[][] BucketNodes { get; private set; } = [];

    /// <summary>Gets the number of rows that are not in the index, after the counting.</summary>
    public long ExcludedCount
    {
        get
        {
            var count = 0L;
            foreach (var scratch in _scratch)
            {
                count += scratch.Excluded;
            }

            return count;
        }
    }

    /// <summary>Returns the work area of a group.</summary>
    /// <param name="group">The group.</param>
    /// <returns>The work area.</returns>
    public ElementScratch Scratch(int group) => _scratch[group];

    /// <summary>Joins the extents that the groups found for one edge.</summary>
    /// <param name="lane">The edge.</param>
    /// <returns>The extent.</returns>
    public SpatialBuild.Extent JoinExtents(int lane)
    {
        var joined = SpatialBuild.Extent.Empty;
        foreach (var scratch in _scratch)
        {
            var extent = scratch.Extents[lane];
            joined.Low = Math.Min(joined.Low, extent.Low);
            joined.High = Math.Max(joined.High, extent.High);
            joined.Least = Math.Min(joined.Least, extent.Least);
            joined.Greatest = Math.Max(joined.Greatest, extent.Greatest);
        }

        return joined;
    }

    /// <summary>Allocates what the counting writes: a number for each row, and the counts of each bucket.</summary>
    public void BeginCount()
    {
        _numbers = (ushort*)NativeMemory.AlignedAlloc(checked((nuint)Math.Max(1, End - Start) * sizeof(ushort)), 64);
        _places = new long[Groups * Partition.BucketCount];
        for (var group = 0; group < Groups; group++)
        {
            if (HasUnits(group))
            {
                _scratch[group].Grow(UnitLength);
            }
        }
    }

    /// <summary>Returns the bucket numbers of a run of rows.</summary>
    /// <param name="row">The first row.</param>
    /// <param name="count">The number of rows, all of the build.</param>
    /// <returns>The numbers, <see cref="NoBucket"/> for a row outside the index.</returns>
    public Span<ushort> Numbers(long row, int count)
    {
        if (row < Start || count < 0 || count > End - row || _numbers == null)
        {
            ThrowHelper.ThrowRangeOutOfBlock(row - Start, count, End - Start);
        }

        // BeginCount allocated one number for each row from Start to End, and the run lies among them.
        return new Span<ushort>(_numbers + (row - Start), count);
    }

    /// <summary>Returns a group's counts of the buckets, which <see cref="Place"/> turns into the places of its next elements.</summary>
    /// <param name="group">The group.</param>
    /// <returns>One value a bucket.</returns>
    public Span<long> Places(int group) => _places.AsSpan(group * Partition.BucketCount, Partition.BucketCount);

    /// <summary>Gives every bucket its range of the copy, and every group its part of each range: the rows keep their order in a bucket.</summary>
    public void Place()
    {
        var buckets = Partition.BucketCount;
        BucketStarts = new long[buckets + 1];
        BucketNodes = new ElementNode[buckets][];
        var next = 0L;
        for (var bucket = 0; bucket < buckets; bucket++)
        {
            BucketStarts[bucket] = next;
            BucketNodes[bucket] = [];
            for (var group = 0; group < Groups; group++)
            {
                ref var place = ref _places[(group * buckets) + bucket];
                (place, next) = (next, next + place);
            }
        }

        BucketStarts[buckets] = next;
    }

    /// <summary>Frees the bucket numbers of the rows. No unit reads them any more.</summary>
    public void EndWrite()
    {
        NativeMemory.AlignedFree(_numbers);
        _numbers = null;
        _places = [];
    }

    /// <summary>Frees the bucket numbers, and the copy that no snapshot has taken.</summary>
    private protected override void FreeCore()
    {
        EndWrite();
        Copy?.Dispose();
    }
}
