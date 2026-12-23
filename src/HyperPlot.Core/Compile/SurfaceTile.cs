namespace HyperPlot;

/// <summary>A tile of a surface to draw (design §13.5, row K4).</summary>
/// <param name="Level">The level.</param>
/// <param name="Column">The tile's column in the level.</param>
/// <param name="Row">The tile's row in the level.</param>
/// <param name="Coarser">The edges that meet a drawn tile one level coarser, which pick its list of <see cref="SurfaceStitch"/>.</param>
internal readonly record struct SurfaceTile(int Level, int Column, int Row, SurfaceEdges Coarser);
