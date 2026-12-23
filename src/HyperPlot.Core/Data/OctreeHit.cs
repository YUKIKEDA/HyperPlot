namespace HyperPlot;

/// <summary>The point of an octree that answers for a pixel (design §13.3 "レイのヒットテストの探し方").</summary>
/// <param name="Row">The point's row in the columns.</param>
/// <param name="LeastDistance">The distance in pixels of the nearest point, which is at most half a pixel less than the answer's own.</param>
internal readonly record struct OctreeHit(long Row, double LeastDistance);
