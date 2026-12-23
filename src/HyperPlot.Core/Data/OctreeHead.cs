namespace HyperPlot;

/// <summary>One of the first points of a bucket in the shuffled order (design §13.3 "桶をまたぐ間引き").</summary>
/// <param name="Priority">The point's place in the shuffled order.</param>
/// <param name="Offset">The point's place in the bucket.</param>
internal readonly record struct OctreeHead(ulong Priority, long Offset);
