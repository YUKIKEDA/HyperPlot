namespace HyperPlot;

/// <summary>One job of the build of an <see cref="ElementIndex"/>, in the order of the stages (design §3.4 "要素の索引").</summary>
internal enum ElementJob
{
    /// <summary>The single job that records the versions of the columns and allocates the copy.</summary>
    Allocate,

    /// <summary>A unit that reads the least and the greatest finite value of each edge.</summary>
    Range,

    /// <summary>The single job that makes the ranges of the axes, and cuts the keys into buckets by a sample of the rows.</summary>
    Partition,

    /// <summary>A unit that finds the bucket of each of its rows and counts them.</summary>
    Count,

    /// <summary>The single job that gives every bucket its range of the copy.</summary>
    Place,

    /// <summary>A unit that writes its elements to the ranges of their buckets.</summary>
    Write,

    /// <summary>The single job that frees the buckets' numbers of the rows and begins the sorting.</summary>
    Order,

    /// <summary>A unit that puts one bucket in the order of its cells and makes the cells and their boxes.</summary>
    Sort,

    /// <summary>The single job that makes the cells above the buckets, publishes the snapshot, and ends the build.</summary>
    Join,
}
