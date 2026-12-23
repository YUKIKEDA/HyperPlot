using System.Numerics;
using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>The levels of a surface whose heights are of one element type (design §13.5, row K4).</summary>
/// <typeparam name="T">The element type.</typeparam>
internal sealed unsafe class SurfaceLevels<T> : SurfaceLevels
    where T : unmanaged, INumber<T>
{
    private readonly Column<T> _heights;
    private readonly T*[] _levels;

    /// <summary>Initializes a new instance of the <see cref="SurfaceLevels{T}"/> class.</summary>
    /// <param name="heights">The heights, row by row.</param>
    /// <param name="columns">The vertices of a row.</param>
    public SurfaceLevels(Column<T> heights, int columns)
        : base(heights, columns)
    {
        _heights = heights;
        _levels = new T*[Layout.LevelCount];
        for (var level = 1; level < _levels.Length; level++)
        {
            _levels[level] = (T*)NativeMemory.AlignedAlloc((nuint)BytesOf(level), 64);
        }
    }

    /// <inheritdoc />
    public override long LevelBytes
    {
        get
        {
            var bytes = 0L;
            for (var level = 1; level < Layout.LevelCount; level++)
            {
                bytes += BytesOf(level);
            }

            return bytes;
        }
    }

    /// <inheritdoc />
    private protected override void FreeLevels()
    {
        for (var level = 1; level < _levels.Length; level++)
        {
            NativeMemory.AlignedFree(_levels[level]);
            _levels[level] = null;
        }
    }

    /// <inheritdoc />
    private protected override long GenerationOf(int chunk) => _heights.GetGeneration(chunk);

    /// <inheritdoc />
    private protected override SurfaceHeights HeightsIn(SurfaceSpace space) => new SurfaceHeights.Of<T>(_heights, Layout.Columns, space);

    /// <inheritdoc />
    private protected override void ReadLevel(int level, int row, int column, Span<double> heights, SurfaceSpace space)
    {
        var stored = RowOf(level, row).Slice(column, heights.Length);
        for (var i = 0; i < stored.Length; i++)
        {
            heights[i] = ScaleSpace.Difference(stored[i], space.ZOrigin);
        }

        space.ZTransform?.Forward(heights, heights);
    }

    /// <inheritdoc />
    private protected override void CopyRow(int row)
    {
        var last = row == Layout.Rows - 1;
        for (var level = 1; level < _levels.Length && (last || (row & ((1 << level) - 1)) == 0); level++)
        {
            var target = RowOf(level, last ? Layout.RowsOf(level) - 1 : row >> level);
            if (level == 1)
            {
                var index = (long)row * Layout.Columns;
                for (var i = 0; i < target.Length; i++)
                {
                    target[i] = _heights.GetValue(index + Layout.GridColumn(1, i));
                }

                continue;
            }

            // The level under it keeps this row too, and has just been written.
            var source = RowOf(level - 1, last ? Layout.RowsOf(level - 1) - 1 : row >> (level - 1));
            for (var i = 0; i < target.Length; i++)
            {
                target[i] = source[Math.Min(2 * i, source.Length - 1)];
            }
        }
    }

    private long BytesOf(int level) => (long)Layout.ColumnsOf(level) * Layout.RowsOf(level) * sizeof(T);

    // A level holds ColumnsOf × RowsOf elements, and row is below RowsOf; the memory lives until no update writes it.
    private Span<T> RowOf(int level, int row) => new(_levels[level] + ((long)row * Layout.ColumnsOf(level)), Layout.ColumnsOf(level));
}
