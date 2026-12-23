using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>What an octree is asked about (design §13.3): the panel's transform, and the ranges that the axis box shows.</summary>
/// <param name="Transform">The transform from the scale space to the panel's pixels.</param>
/// <param name="X">The range of x. A point outside it is not shown, and one on its end is.</param>
/// <param name="Y">The range of y.</param>
/// <param name="Z">The range of z.</param>
/// <param name="Margin">
/// How far outside the panel, in physical pixels, a point still counts for the choice of nodes: the radius of the markers.
/// </param>
internal readonly record struct OctreeView(Transform3D Transform, ScaleRange X, ScaleRange Y, ScaleRange Z, double Margin = 0);
