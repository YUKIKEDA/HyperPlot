namespace HyperPlot;

/// <summary>The tiles of a surface as one update left them (row K4). Nothing writes it once it is published.</summary>
/// <param name="Space">The scale space the tiles were measured in.</param>
/// <param name="Items">The tiles, by <see cref="SurfaceLayout.Node"/>.</param>
internal sealed record SurfaceNodes(SurfaceSpace Space, SurfaceNode[] Items);
