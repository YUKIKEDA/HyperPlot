using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>One point of a bucket while it is sorted: its Morton key of 63 bits, and the point with the bits below the bucket's cell.</summary>
/// <param name="Key">The key.</param>
/// <param name="Point">The point.</param>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct OctreeItem(ulong Key, OctreePoint Point);
