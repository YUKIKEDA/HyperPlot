namespace HyperPlot;

/// <summary>One job of the build of an <see cref="OctreeIndex"/>, in the order of the stages (design §13.3 "構築の段").</summary>
internal enum OctreeJob
{
    /// <summary>The single job that records the versions of the columns and allocates the counters and the copy.</summary>
    Allocate,

    /// <summary>A unit that finds the least and the greatest finite value of each axis.</summary>
    Range,

    /// <summary>The single job that joins the ranges of the groups and makes the grid.</summary>
    EndRange,

    /// <summary>A unit of the first count, at level 5.</summary>
    First,

    /// <summary>The single job that totals the first count.</summary>
    EndFirst,

    /// <summary>A unit of a counting pass over the cells that still hold more points than a bucket.</summary>
    Pass,

    /// <summary>The single job that splits the cells a counting pass counted.</summary>
    EndPass,

    /// <summary>The single job that gives every bucket its range of the copy.</summary>
    Table,

    /// <summary>A unit that writes its points to their buckets.</summary>
    Write,

    /// <summary>The single job that lists the buckets.</summary>
    EndWrite,

    /// <summary>A unit that finds the first points, in the shuffled order, of one bucket.</summary>
    Heads,

    /// <summary>The single job that thins in the grid cells that hold several buckets.</summary>
    Compete,

    /// <summary>A unit that sorts one bucket and splits it into nodes.</summary>
    Split,

    /// <summary>The single job that joins the nodes into the table and closes the gaps of the copy.</summary>
    Join,

    /// <summary>A unit that makes the cells inside some of the nodes.</summary>
    Cells,

    /// <summary>The single job that publishes the snapshot.</summary>
    Publish,
}
