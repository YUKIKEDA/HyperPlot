using System.Numerics;

namespace HyperPlot;

/// <summary>Reads the original heights of a surface in z's scale space (design §13.5, row K4). Several workers read at once.</summary>
internal abstract class SurfaceHeights
{
    /// <summary>Reads neighboring vertices of a row: differences from z's origin, or the transform's values.</summary>
    /// <param name="row">The row of the grid.</param>
    /// <param name="column">The first vertex's column.</param>
    /// <param name="heights">Takes the heights.</param>
    public abstract void Read(int row, int column, Span<double> heights);

    /// <summary>Reads one vertex's height.</summary>
    /// <param name="row">The row of the grid.</param>
    /// <param name="column">The column of the grid.</param>
    /// <returns>The height.</returns>
    public double Read(int row, int column)
    {
        Span<double> height = stackalloc double[1];
        Read(row, column, height);
        return height[0];
    }

    /// <summary>The heights of a column.</summary>
    /// <typeparam name="T">The column's element type.</typeparam>
    /// <param name="values">The heights, row by row.</param>
    /// <param name="columns">The vertices of a row.</param>
    /// <param name="space">The scale space z is mapped to.</param>
    internal sealed class Of<T>(Column<T> values, int columns, SurfaceSpace space) : SurfaceHeights
        where T : unmanaged, INumber<T>
    {
        /// <inheritdoc />
        public override void Read(int row, int column, Span<double> heights)
        {
            var index = ((long)row * columns) + column;
            var rest = heights;
            while (!rest.IsEmpty)
            {
                // A row may run over the end of a chunk.
                var chunk = values.GetChunk((int)(index >> Column.ChunkShift))[(int)(index & (Column.ChunkLength - 1))..];
                var count = Math.Min(chunk.Length, rest.Length);
                Map(chunk[..count], rest, space.ZOrigin);
                index += count;
                rest = rest[count..];
            }

            space.ZTransform?.Forward(heights, heights);
        }

        private static void Map(ReadOnlySpan<T> from, Span<double> to, long origin)
        {
            to = to[..from.Length];
            for (var i = 0; i < from.Length; i++)
            {
                to[i] = ScaleSpace.Difference(from[i], origin);
            }
        }
    }
}
