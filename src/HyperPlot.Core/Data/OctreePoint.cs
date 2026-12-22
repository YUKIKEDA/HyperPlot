using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>One point of an octree during the build: its position and its row.</summary>
/// <param name="Position">The position.</param>
/// <param name="Row">The row, from the first row of the octree.</param>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct OctreePoint(OctreePosition Position, uint Row);
