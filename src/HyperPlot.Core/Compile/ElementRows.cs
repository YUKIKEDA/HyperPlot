namespace HyperPlot;

/// <summary>
/// Reads the edges and the values of a layer's elements from its columns, in the space of the scales, for a layer that has no
/// index of them (design §5.5.3 "塗る画素と記録の時間", "索引ができるまで").
/// </summary>
/// <remarks>Once made, it allocates nothing.</remarks>
internal sealed class ElementRows
{
    // The rows read at a time, on the stack.
    private const int BlockLength = 256;

    private readonly ElementLane _x0;
    private readonly ElementLane _y0;
    private readonly ElementLane _x1;
    private readonly ElementLane _y1;
    private readonly ElementLane? _values;

    /// <summary>Initializes a new instance of the <see cref="ElementRows"/> class.</summary>
    /// <param name="input">The elements in the columns.</param>
    public ElementRows(in ElementIndexInput input)
    {
        _x0 = new ElementLane(input.X0, input.XTransform);
        _y0 = new ElementLane(input.Y0, input.YTransform);
        _x1 = new ElementLane(input.X1, input.XTransform);
        _y1 = new ElementLane(input.Y1, input.YTransform);
        _values = input.Values is { } column ? new ElementLane(ElementEdge.Of(column), null) : null;
    }

    /// <summary>Reads a run of rows, whatever chunks they lie in.</summary>
    /// <param name="row">The first row.</param>
    /// <param name="originX">The origin on x.</param>
    /// <param name="originY">The origin on y.</param>
    /// <param name="x0">Where the first edges on x go, as many as the rows read.</param>
    /// <param name="y0">Where the first edges on y go.</param>
    /// <param name="x1">Where the second edges on x go.</param>
    /// <param name="y1">Where the second edges on y go.</param>
    /// <param name="values">Where the values go, or nothing.</param>
    public void Read(long row, long originX, long originY, Span<double> x0, Span<double> y0, Span<double> x1, Span<double> y1, Span<double> values)
    {
        for (var at = 0; at < x0.Length; )
        {
            var from = row + at;
            var count = Math.Min(x0.Length - at, Column.ChunkLength - (int)(from & (Column.ChunkLength - 1)));
            _x0.ReadRows(from, originX, x0.Slice(at, count));
            _y0.ReadRows(from, originY, y0.Slice(at, count));
            _x1.ReadRows(from, originX, x1.Slice(at, count));
            _y1.ReadRows(from, originY, y1.Slice(at, count));
            if (values.Length > 0)
            {
                _values?.ReadRows(from, 0, values.Slice(at, count));
            }

            at += count;
        }
    }

    /// <summary>Returns the extent of the finite edges of a run of rows, as differences from the origins; an empty one for none.</summary>
    /// <param name="originX">The origin on x.</param>
    /// <param name="originY">The origin on y.</param>
    /// <param name="first">The first row.</param>
    /// <param name="end">The row after the last.</param>
    public (ScaleRange X, ScaleRange Y) Extent(long originX, long originY, long first, long end)
    {
        Span<double> block = stackalloc double[4 * BlockLength];
        var (left, right) = (double.PositiveInfinity, double.NegativeInfinity);
        var (low, high) = (left, right);
        for (var row = first; row < end; row += BlockLength)
        {
            var count = (int)Math.Min(BlockLength, end - row);
            var x = block[..(2 * count)];
            var y = block.Slice(2 * count, 2 * count);
            Read(row, originX, originY, x[..count], y[..count], x[count..], y[count..], default);
            Widen(x, ref left, ref right);
            Widen(y, ref low, ref high);
        }

        return (
            left <= right ? new ScaleRange(originX, left, right) : ScaleRange.None,
            low <= high ? new ScaleRange(originY, low, high) : ScaleRange.None
        );

        static void Widen(ReadOnlySpan<double> values, ref double least, ref double greatest)
        {
            foreach (var value in values)
            {
                if (double.IsFinite(value))
                {
                    (least, greatest) = (Math.Min(least, value), Math.Max(greatest, value));
                }
            }
        }
    }

    /// <summary>Counts what the elements of a run of rows paint in a view (<see cref="ElementTally"/>).</summary>
    /// <param name="part">The series.</param>
    /// <param name="view">The view.</param>
    /// <param name="polar">The panel's polar transform, or <see langword="null"/> for a cartesian panel.</param>
    /// <param name="first">The first row.</param>
    /// <param name="end">The row after the last.</param>
    public ElementTally Tally(in ElementPart part, in PictureView view, in PolarTransform? polar, long first, long end)
    {
        var (originX, originY) = (view.Along.Domain.Origin, view.Across.Domain.Origin);
        var lines = part.LinesIn(view, originX, originY);
        Span<double> block = stackalloc double[5 * BlockLength];
        var tally = default(ElementTally);
        for (var row = first; row < end; row += BlockLength)
        {
            var count = (int)Math.Min(BlockLength, end - row);
            var x0 = block[..count];
            var y0 = block.Slice(BlockLength, count);
            var x1 = block.Slice(2 * BlockLength, count);
            var y1 = block.Slice(3 * BlockLength, count);
            var values = _values is null ? default : block.Slice(4 * BlockLength, count);
            Read(row, originX, originY, x0, y0, x1, y1, values);
            var edges = new ElementEdges(x0, y0, x1, y1, values);
            tally += polar is { } map ? ElementTally.Of(part, lines, map, edges) : ElementTally.Of(part, lines, view, edges);
        }

        return tally;
    }
}
