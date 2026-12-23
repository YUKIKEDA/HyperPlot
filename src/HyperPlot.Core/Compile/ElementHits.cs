namespace HyperPlot;

/// <summary>
/// The pixels of the error bars that a layer colored one by one by a number drew at its last recording, kept for its hit
/// test (design §6.3 "エラーバー", Issue #810 Decision 1): each element's x, YMin, and YMax pixels, along and across, in
/// the order of its rows from <see cref="First"/>. An element not drawn (its color or an end NaN) has NaN ends, so that it
/// answers nothing. The buffers grow to the most elements recorded and never shrink.
/// </summary>
internal sealed class ErrorBarPixels
{
    private double[] _xs = [];
    private double[] _lows = [];
    private double[] _highs = [];
    private long[]? _rows;

    /// <summary>Gets the row of element 0, when the elements' rows are a run.</summary>
    public long First { get; private set; }

    /// <summary>Gets the number of elements of the last recording.</summary>
    public int Count { get; private set; }

    /// <summary>Gets the caps' half width in pixels at the last recording.</summary>
    public double Cap { get; private set; }

    /// <summary>Gets a value indicating whether the rows' x pixels run in the rows' order, as over a sorted numeric x.</summary>
    public bool Sorted { get; private set; }

    /// <summary>Gets the elements' x pixels.</summary>
    public ReadOnlySpan<double> Xs => _xs.AsSpan(0, Count);

    /// <summary>Gets the elements' YMin pixels.</summary>
    public ReadOnlySpan<double> Lows => _lows.AsSpan(0, Count);

    /// <summary>Gets the elements' YMax pixels.</summary>
    public ReadOnlySpan<double> Highs => _highs.AsSpan(0, Count);

    /// <summary>Starts a recording of a number of elements from a row, with every element not drawn until <see cref="Set"/>.</summary>
    public void Start(long first, int count, double cap, bool sorted)
    {
        if (_xs.Length < count)
        {
            var size = Math.Max(count, 2 * _xs.Length);
            (_xs, _lows, _highs) = (new double[size], new double[size], new double[size]);
        }

        (First, Count, Cap, Sorted, _rows) = (first, count, cap, sorted, null);
        _lows.AsSpan(0, count).Fill(double.NaN);
        _highs.AsSpan(0, count).Fill(double.NaN);
        _xs.AsSpan(0, count).Fill(double.NaN);
    }

    /// <summary>Starts a recording of elements that lie in no run of rows (row R3e3), whose rows are read and not copied.</summary>
    public void Start(long[] rows, int count, double cap)
    {
        Start(0, count, cap, sorted: false);
        _rows = rows;
    }

    /// <summary>Returns the row of an element.</summary>
    public long RowOf(int index) => _rows is { } rows ? rows[index] : First + index;

    /// <summary>Keeps the pixels of element <paramref name="index"/>, which is drawn.</summary>
    public void Set(int index, double x, double low, double high) => (_xs[index], _lows[index], _highs[index]) = (x, low, high);

    /// <summary>Keeps the x pixel of an element not drawn, so that the x pixels of a sorted x stay in order.</summary>
    public void SetX(int index, double x) => _xs[index] = x;

    /// <summary>Forgets the last recording: a layer not drawn answers nothing.</summary>
    public void Clear() => Count = 0;
}

/// <summary>
/// The pixel rectangles of the bars that a layer colored one by one by a number drew at its last recording, kept for its
/// hit test (design §6.3, Issue #811): each element's left and right x pixels and its value's and its baseline's y pixels,
/// in the order of its rows from <see cref="First"/>. An element not drawn has NaN pixels and answers nothing.
/// </summary>
internal sealed class BarPixels
{
    private double[] _lefts = [];
    private double[] _rights = [];
    private double[] _tops = [];
    private double[] _bases = [];
    private long[]? _rows;

    /// <summary>Gets the row of element 0, when the elements' rows are a run.</summary>
    public long First { get; private set; }

    /// <summary>Gets the number of elements of the last recording.</summary>
    public int Count { get; private set; }

    /// <summary>Gets the elements' left x pixels.</summary>
    public ReadOnlySpan<double> Lefts => _lefts.AsSpan(0, Count);

    /// <summary>Gets the elements' right x pixels.</summary>
    public ReadOnlySpan<double> Rights => _rights.AsSpan(0, Count);

    /// <summary>Gets the y pixels of the elements' values.</summary>
    public ReadOnlySpan<double> Tops => _tops.AsSpan(0, Count);

    /// <summary>Gets the y pixels of the elements' baselines.</summary>
    public ReadOnlySpan<double> Bases => _bases.AsSpan(0, Count);

    /// <summary>Starts a recording of a number of elements from a row, with every element not drawn until <see cref="Set"/>.</summary>
    public void Start(long first, int count)
    {
        if (_lefts.Length < count)
        {
            var size = Math.Max(count, 2 * _lefts.Length);
            (_lefts, _rights, _tops, _bases) = (new double[size], new double[size], new double[size], new double[size]);
        }

        (First, Count, _rows) = (first, count, null);
        _lefts.AsSpan(0, count).Fill(double.NaN);
    }

    /// <summary>Starts a recording of elements that lie in no run of rows (row R3e3), whose rows are read and not copied.</summary>
    public void Start(long[] rows, int count)
    {
        Start(0, count);
        _rows = rows;
    }

    /// <summary>Returns the row of an element.</summary>
    public long RowOf(int index) => _rows is { } rows ? rows[index] : First + index;

    /// <summary>Keeps the pixels of element <paramref name="index"/>, which is drawn.</summary>
    public void Set(int index, double left, double right, double top, double baseline) =>
        (_lefts[index], _rights[index], _tops[index], _bases[index]) = (left, right, top, baseline);

    /// <summary>Forgets the last recording: a layer not drawn answers nothing.</summary>
    public void Clear() => Count = 0;
}
