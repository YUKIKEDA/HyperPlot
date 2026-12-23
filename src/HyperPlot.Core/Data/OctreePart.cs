namespace HyperPlot;

/// <summary>The part of an octree's cube that lies in the axis box, in the octree's coordinates.</summary>
/// <param name="X">The center's x.</param>
/// <param name="Y">The center's y.</param>
/// <param name="Z">The center's z.</param>
/// <param name="HalfX">Half the length on x.</param>
/// <param name="HalfY">Half the length on y.</param>
/// <param name="HalfZ">Half the length on z.</param>
internal readonly record struct OctreePart(double X, double Y, double Z, double HalfX, double HalfY, double HalfZ);
