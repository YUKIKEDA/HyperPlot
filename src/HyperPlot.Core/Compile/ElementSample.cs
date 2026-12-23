namespace HyperPlot;

/// <summary>
/// A sample of a layer's elements read from the columns (design §5.5.3 "索引ができるまで", Issue #504 Decision 19): what a
/// picture is made of until the first index is there. It is blocks of rows at equal steps, each element standing for as
/// many as the step leaves out. A series without an index is taken whole when it fits, and the sample stays for the next
/// picture (§5.5.3 "塗る画素と記録の時間").
/// </summary>
internal sealed class ElementSample
{
    /// <summary>The most elements of a sample, all series of a layer together.</summary>
    public const int Length = 1 << 18;

    // The rows of a block: a page of a column of doubles holds 8 of them, and 4,096 blocks leave no stripe over a sorted x.
    private const int BlockRows = 64;

    private readonly ElementIndexInput _input;
    private readonly long _version;
    private readonly (long X, long Y) _origins;
    private readonly double[] _x0;
    private readonly double[] _y0;
    private readonly double[] _x1;
    private readonly double[] _y1;
    private readonly double[] _values;
    private readonly long _start;

    // The rows from one block to the next, in blocks.
    private readonly double _step;

    /// <summary>Initializes a new instance of the <see cref="ElementSample"/> class, empty until <see cref="Read"/>.</summary>
    /// <param name="part">The series, whose elements lie in the columns.</param>
    /// <param name="share">The share of <see cref="Length"/> the sample takes: a series of no more elements is taken whole.</param>
    /// <param name="origins">The origins on x and y that the edges are read less.</param>
    public ElementSample(in ElementPart part, double share, (long X, long Y) origins)
    {
        var input = part.Input;
        (_input, _version, _origins) = (input, part.Version, origins);
        var length = ColumnOf(input).Length;
        _start = Math.Min(input.Rows.Start, length);
        var rows = input.Rows.EndIn(length) - _start;
        var room = share * Length;
        if (rows <= room)
        {
            (Count, _step) = ((int)rows, 1);
        }
        else
        {
            var blocks = rows / BlockRows;
            var taken = Math.Min(blocks, Math.Max(1, (long)(room / BlockRows)));
            (Count, _step) = ((int)(taken * BlockRows), taken == 0 ? 0 : (double)blocks / taken);
        }

        (_x0, _y0, _x1, _y1) = (new double[Count], new double[Count], new double[Count], new double[Count]);
        _values = input.Values is null ? [] : new double[Count];
    }

    /// <summary>Gets the number of elements.</summary>
    public int Count { get; }

    /// <summary>Gets the elements of the layer that one of the sample stands for: 1 for a series taken whole.</summary>
    public double Weight => _step;

    /// <summary>Returns whether the sample is that of a series as it is now, less the same origins.</summary>
    /// <param name="part">The series.</param>
    /// <param name="origins">The origins on x and y.</param>
    public bool Holds(in ElementPart part, (long X, long Y) origins) => _version == part.Version && _origins == origins && _input == part.Input;

    /// <summary>Reads the sample. The values are of the scale space, less an origin on each axis.</summary>
    public void Read()
    {
        var rows = new ElementRows(_input);
        for (var at = 0; at < Count; at += BlockRows)
        {
            var row = _start + ((long)(at / BlockRows * _step) * BlockRows);
            var count = Math.Min(BlockRows, Count - at);
            rows.Read(
                row,
                _origins.X,
                _origins.Y,
                _x0.AsSpan(at, count),
                _y0.AsSpan(at, count),
                _x1.AsSpan(at, count),
                _y1.AsSpan(at, count),
                _values.Length > 0 ? _values.AsSpan(at, count) : default
            );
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
