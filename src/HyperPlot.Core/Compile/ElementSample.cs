namespace HyperPlot;

/// <summary>
/// A sample of a layer's elements read from the columns (design §5.5.3 "索引ができるまで", Issue #504 Decision 19): what a
/// picture is made of until the first index is there. It is blocks of rows at equal steps, each element standing for as
/// many as the step leaves out.
/// </summary>
internal sealed class ElementSample
{
    /// <summary>The most elements of a sample, all series of a layer together.</summary>
    public const int Length = 1 << 18;

    // The rows of a block: a page of a column of doubles holds 8 of them, and 4,096 blocks leave no stripe over a sorted x.
    private const int BlockRows = 64;

    private readonly double[] _x0;
    private readonly double[] _y0;
    private readonly double[] _x1;
    private readonly double[] _y1;
    private readonly double[] _values;
    private readonly long _start;
    private readonly long _blocks;
    private readonly double _step;

    /// <summary>Initializes a new instance of the <see cref="ElementSample"/> class, empty until <see cref="Read"/>.</summary>
    /// <param name="input">The elements in the columns.</param>
    /// <param name="share">The share of <see cref="Length"/> the sample takes.</param>
    public ElementSample(in ElementIndexInput input, double share)
    {
        var length = ColumnOf(input).Length;
        _start = Math.Min(input.Rows.Start, length);
        var blocks = (input.Rows.EndIn(length) - _start) / BlockRows;
        _blocks = Math.Min(blocks, Math.Max(1, (long)(share * (Length / BlockRows))));
        _step = _blocks == 0 ? 0 : (double)blocks / _blocks;
        Count = (int)(_blocks * BlockRows);
        (_x0, _y0, _x1, _y1) = (new double[Count], new double[Count], new double[Count], new double[Count]);
        _values = input.Values is null ? [] : new double[Count];
    }

    /// <summary>Gets the number of elements.</summary>
    public int Count { get; }

    /// <summary>Gets the elements of the layer that one of the sample stands for.</summary>
    public double Weight => _step;

    /// <summary>Reads the sample. The values are of the scale space, less an origin on each axis.</summary>
    /// <param name="input">The elements in the columns.</param>
    /// <param name="originX">The origin on x.</param>
    /// <param name="originY">The origin on y.</param>
    public void Read(in ElementIndexInput input, long originX, long originY)
    {
        ElementLane x0 = new(input.X0, input.XTransform);
        ElementLane y0 = new(input.Y0, input.YTransform);
        ElementLane x1 = new(input.X1, input.XTransform);
        ElementLane y1 = new(input.Y1, input.YTransform);
        var values = input.Values is { } column ? new ElementLane(ElementEdge.Of(column), null) : null;
        for (var block = 0L; block < _blocks; block++)
        {
            // A run of rows is read from one chunk: the block moves back into the one it starts in.
            var row = _start + ((long)(block * _step) * BlockRows);
            var over = (row & (Column.ChunkLength - 1)) + BlockRows - Column.ChunkLength;
            row -= over > 0 && row - over >= _start ? over : 0;
            var at = (int)(block * BlockRows);
            if ((row & (Column.ChunkLength - 1)) + BlockRows > Column.ChunkLength)
            {
                // Each edge: a horizontal rule is drawn by its ends on y alone.
                foreach (var edge in (ReadOnlySpan<double[]>)[_x0, _y0, _x1, _y1])
                {
                    edge.AsSpan(at, BlockRows).Fill(double.NaN);
                }

                continue;
            }

            x0.ReadRows(row, originX, _x0.AsSpan(at, BlockRows));
            y0.ReadRows(row, originY, _y0.AsSpan(at, BlockRows));
            x1.ReadRows(row, originX, _x1.AsSpan(at, BlockRows));
            y1.ReadRows(row, originY, _y1.AsSpan(at, BlockRows));
            values?.ReadRows(row, 0, _values.AsSpan(at, BlockRows));
        }
    }

    /// <summary>Copies a run of the sample, as <see cref="ElementSnapshot.ReadElements"/> reads one of an index.</summary>
    public void ReadElements(long first, Span<double> x0, Span<double> y0, Span<double> x1, Span<double> y1)
    {
        _x0.AsSpan((int)first, x0.Length).CopyTo(x0);
        _y0.AsSpan((int)first, y0.Length).CopyTo(y0);
        _x1.AsSpan((int)first, x1.Length).CopyTo(x1);
        _y1.AsSpan((int)first, y1.Length).CopyTo(y1);
    }

    /// <summary>Copies the values of a run of the sample.</summary>
    public void ReadValues(long first, Span<double> values) => _values.AsSpan((int)first, values.Length).CopyTo(values);

    private static Column ColumnOf(in ElementIndexInput input) => (input.X0.Column ?? input.Y0.Column ?? input.X1.Column ?? input.Y1.Column)!;
}
