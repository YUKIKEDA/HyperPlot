namespace HyperPlot;

/// <summary>
/// The triangles of a tile, for each of the 16 shapes of its edges (design §13.5 "辺を縫う", Issue #482 Decision 4). An index
/// is row · 65 + column in the tile. A cell is cut from (column + 1, row) to (column, row + 1), as the levels measure it.
/// </summary>
/// <remarks>
/// An edge that meets a coarser tile keeps its even vertices, which are the coarser tile's: each odd one moves onto the even
/// vertex before it on the first row and column, and onto the one after it on the last ones, and a triangle that loses its
/// area is left out. No triangle is added. Moving the two sides opposite ways keeps every slanted side a cell's diagonal and
/// every vertex inside the tile a corner of all the triangles it touches, at the tile's corners too.
/// </remarks>
internal static class SurfaceStitch
{
    /// <summary>The number of shapes: the values of <see cref="SurfaceEdges"/>.</summary>
    public const int Shapes = (int)SurfaceEdges.All + 1;

    private const int Cells = SurfaceLayout.TileCells;

    private static readonly Lazy<Lists> _lists = new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Gets the lists of all shapes, one after another: three indices a triangle, counterclockwise with x to the right and y up.</summary>
    public static ReadOnlySpan<ushort> Indices => _lists.Value.Indices;

    /// <summary>Returns where the list of a shape is in <see cref="Indices"/>.</summary>
    /// <param name="edges">The edges that meet a coarser tile.</param>
    /// <returns>The first index and the number of indices.</returns>
    public static (int First, int Count) ListOf(SurfaceEdges edges)
    {
        var starts = _lists.Value.Starts;
        return (starts[(int)edges], starts[(int)edges + 1] - starts[(int)edges]);
    }

    private static Lists Build()
    {
        var indices = new List<ushort>(Shapes * Cells * Cells * 6);
        var starts = new int[Shapes + 1];
        for (var shape = 0; shape < Shapes; shape++)
        {
            for (var row = 0; row < Cells; row++)
            {
                for (var column = 0; column < Cells; column++)
                {
                    var edges = (SurfaceEdges)shape;
                    var (a, b) = (Vertex(column, row, edges), Vertex(column + 1, row, edges));
                    var (c, d) = (Vertex(column, row + 1, edges), Vertex(column + 1, row + 1, edges));
                    Add(indices, a, b, c);
                    Add(indices, d, c, b);
                }
            }

            starts[shape + 1] = indices.Count;
        }

        return new Lists([.. indices], starts);
    }

    /// <summary>Returns the vertex, moved when it is an odd one of a coarse edge. A corner is even on both of its edges.</summary>
    private static ushort Vertex(int column, int row, SurfaceEdges edges)
    {
        if ((column & 1) == 1)
        {
            column +=
                row == 0 && edges.HasFlag(SurfaceEdges.FirstRow) ? -1
                : row == Cells && edges.HasFlag(SurfaceEdges.LastRow) ? 1
                : 0;
        }

        if ((row & 1) == 1)
        {
            row +=
                column == 0 && edges.HasFlag(SurfaceEdges.FirstColumn) ? -1
                : column == Cells && edges.HasFlag(SurfaceEdges.LastColumn) ? 1
                : 0;
        }

        return (ushort)((row * SurfaceLayout.TileSide) + column);
    }

    // The moves leave no three distinct vertices on a line, so that a triangle without area has two equal ones.
    private static void Add(List<ushort> indices, ushort a, ushort b, ushort c)
    {
        if (a != b && b != c && a != c)
        {
            indices.AddRange([a, b, c]);
        }
    }

    private sealed record Lists(ushort[] Indices, int[] Starts);
}
