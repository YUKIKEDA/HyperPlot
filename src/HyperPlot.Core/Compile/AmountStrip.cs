namespace HyperPlot;

/// <summary>
/// The amounts of a strip of a picture's pixels (design §5.5.3 "行 R3e3 の大きなデータの道", Issue #504 Decision 6): for each
/// pixel, the area that rectangles cover or the length of segments in it, and beside it the sum of the amounts times the
/// elements' values (Decision 16). A strip is some pixels wide on u and the whole picture on v.
/// </summary>
/// <remarks>
/// An element adds to a pixel column the differences of its amounts from pixel to pixel, at most 4 of them however long it
/// is on v, and <see cref="Finish"/> sums them. A rectangle over many columns adds differences on u too, 16 in all.
/// </remarks>
internal sealed class AmountStrip
{
    /// <summary>
    /// The least amount a pixel shows, in pixels: the rounding of the sums of 1e8 elements stays below it, and a pixel of
    /// less is drawn with an alpha under a hundredth of a step of 8 bits.
    /// </summary>
    public const double Least = 1e-6;

    // The columns from which a rectangle adds differences on both axes: 4 a column cost as much as 16 there.
    private const int WideColumns = 4;

    // The differences on v of each column, and those on both axes; twice, the second for the values.
    private readonly double[][] _columns =
    [
        [],
        [],
    ];

    private readonly double[][] _wide =
    [
        [],
        [],
    ];

    private int _stride;
    private bool _hasWide;
    private bool _hasValues;

    /// <summary>Gets the strip's pixels on u.</summary>
    public int Width { get; private set; }

    /// <summary>Gets the strip's pixels on v.</summary>
    public int Height { get; private set; }

    /// <summary>Starts a strip with no amount.</summary>
    /// <param name="width">The pixels on u.</param>
    /// <param name="height">The pixels on v.</param>
    /// <param name="hasValues">Whether the elements have values.</param>
    public void Start(int width, int height, bool hasValues)
    {
        (Width, Height, _stride, _hasValues, _hasWide) = (width, height, height + 2, hasValues, false);
        for (var part = 0; part < (hasValues ? 2 : 1); part++)
        {
            Clear(ref _columns[part], width * _stride);
        }
    }

    /// <summary>Adds the area of a rectangle, its corners in pixels from the strip's.</summary>
    /// <param name="u0">One edge on u.</param>
    /// <param name="v0">One edge on v.</param>
    /// <param name="u1">The other edge on u.</param>
    /// <param name="v1">The other edge on v.</param>
    /// <param name="weight">The amount of a pixel covered whole.</param>
    /// <param name="value">The rectangle's value.</param>
    public void AddRect(double u0, double v0, double u1, double v1, double weight, double value)
    {
        var (left, right) = (Math.Max(Math.Min(u0, u1), 0), Math.Min(Math.Max(u0, u1), Width));
        var (low, high) = (Math.Max(Math.Min(v0, v1), 0), Math.Min(Math.Max(v0, v1), Height));

        // A comparison that a NaN fails.
        if (!(left < right && low < high))
        {
            return;
        }

        var (first, last) = ((int)left, (int)right);
        if (last - first < WideColumns)
        {
            for (var u = first; u <= last && u < Width; u++)
            {
                Deposit(_columns, u, low, high, weight * (Math.Min(right, u + 1) - Math.Max(left, u)), value);
            }

            return;
        }

        if (!_hasWide)
        {
            _hasWide = true;
            for (var part = 0; part < (_hasValues ? 2 : 1); part++)
            {
                Clear(ref _wide[part], (Width + 2) * _stride);
            }
        }

        var (enters, leaves) = (first + 1 - left, right - last);
        Deposit(_wide, first, low, high, weight * enters, value);
        Deposit(_wide, first + 1, low, high, weight * (1 - enters), value);
        Deposit(_wide, last, low, high, weight * (leaves - 1), value);
        Deposit(_wide, last + 1, low, high, weight * -leaves, value);
    }

    /// <summary>Adds the length of a segment, its ends in pixels from the strip's corner.</summary>
    /// <param name="u0">The start on u.</param>
    /// <param name="v0">The start on v.</param>
    /// <param name="u1">The end on u.</param>
    /// <param name="v1">The end on v.</param>
    /// <param name="weight">The amount of a pixel of length.</param>
    /// <param name="value">The segment's value.</param>
    public void AddLine(double u0, double v0, double u1, double v1, double weight, double value)
    {
        if (u0 > u1)
        {
            (u0, v0, u1, v1) = (u1, v1, u0, v0);
        }

        var (du, dv) = (u1 - u0, v1 - v0);
        var amount = Math.Sqrt((du * du) + (dv * dv)) * weight;

        // The share of the segment inside the strip.
        var (from, to) = (0.0, 1.0);
        if (!(amount > 0) || !Cut(u0, du, Width, ref from, ref to) || !Cut(v0, dv, Height, ref from, ref to) || !(from < to))
        {
            return;
        }

        var u = (int)Math.Clamp(u0 + (du * from), 0, Width - 1);
        var last = (int)Math.Clamp(u0 + (du * to), 0, Width - 1);
        while (from < to)
        {
            var end = u >= last ? to : Math.Clamp((u + 1 - u0) / du, from, to);
            var (a, b) = (Math.Clamp(v0 + (dv * from), 0, Height), Math.Clamp(v0 + (dv * end), 0, Height));
            var (low, high) = a < b ? (a, b) : (b, a);
            var part = amount * (end - from);
            if (high - low > 1e-9)
            {
                Deposit(_columns, u, low, high, part / (high - low), value);
            }
            else
            {
                DepositAt(_columns, u, Math.Min((int)low, Height - 1), part, value);
            }

            if (u >= last)
            {
                return;
            }

            (from, u) = (end, u + 1);
        }
    }

    /// <summary>Adds the amounts of another strip of the same pixels, neither of them finished.</summary>
    public void Add(AmountStrip other)
    {
        for (var part = 0; part < (_hasValues ? 2 : 1); part++)
        {
            Sum(_columns[part], other._columns[part], Width * _stride);
            if (other._hasWide)
            {
                if (!_hasWide)
                {
                    Clear(ref _wide[part], (Width + 2) * _stride);
                }

                Sum(_wide[part], other._wide[part], (Width + 2) * _stride);
            }
        }

        _hasWide |= other._hasWide;

        static void Sum(double[] to, double[] from, int length)
        {
            for (var i = 0; i < length; i++)
            {
                to[i] += from[i];
            }
        }
    }

    /// <summary>Makes the amounts of the differences. Nothing is added after it.</summary>
    public void Finish()
    {
        for (var part = 0; part < (_hasValues ? 2 : 1); part++)
        {
            var columns = _columns[part];
            if (_hasWide)
            {
                var wide = _wide[part];
                for (var u = 0; u < Width; u++)
                {
                    var (from, to) = (u * _stride, (u + 1) * _stride);
                    for (var v = 0; v < Height; v++)
                    {
                        columns[from + v] += wide[from + v];
                        wide[to + v] += wide[from + v];
                    }
                }
            }

            for (var u = 0; u < Width; u++)
            {
                var sum = 0.0;
                foreach (ref var cell in columns.AsSpan(u * _stride, Height))
                {
                    sum += cell;
                    cell = sum;
                }
            }
        }
    }

    /// <summary>Returns the amounts of a column of pixels, once finished.</summary>
    public ReadOnlySpan<double> Amounts(int u) => _columns[0].AsSpan(u * _stride, Height);

    /// <summary>Returns the sums of the amounts times the values of a column of pixels, once finished.</summary>
    public ReadOnlySpan<double> Weighted(int u) => _columns[1].AsSpan(u * _stride, Height);

    // Cuts the share of a segment to the part on one axis that lies between 0 and an end.
    private static bool Cut(double start, double length, double end, ref double from, ref double to)
    {
        if (length == 0)
        {
            return start >= 0 && start < end;
        }

        var (a, b) = (-start / length, (end - start) / length);
        (a, b) = a < b ? (a, b) : (b, a);
        (from, to) = (Math.Max(from, a), Math.Min(to, b));
        return from <= to;
    }

    private static void Clear(ref double[] cells, int length)
    {
        if (cells.Length < length)
        {
            cells = new double[length];
        }
        else
        {
            cells.AsSpan(0, length).Clear();
        }
    }

    // Adds an amount a pixel over a span of v in a column, as differences from pixel to pixel.
    private void Deposit(double[][] cells, int u, double low, double high, double density, double value)
    {
        var (first, last) = ((int)low, (int)high);
        var at = cells[0].AsSpan(u * _stride, _stride);
        if (first == last)
        {
            var whole = density * (high - low);
            at[first] += whole;
            at[first + 1] -= whole;
            if (_hasValues)
            {
                at = cells[1].AsSpan(u * _stride, _stride);
                at[first] += whole * value;
                at[first + 1] -= whole * value;
            }

            return;
        }

        var (enters, leaves) = (density * (first + 1 - low), density * (high - last));
        at[first] += enters;
        at[first + 1] += density - enters;
        at[last] += leaves - density;
        at[last + 1] -= leaves;
        if (_hasValues)
        {
            at = cells[1].AsSpan(u * _stride, _stride);
            at[first] += enters * value;
            at[first + 1] += (density - enters) * value;
            at[last] += (leaves - density) * value;
            at[last + 1] -= leaves * value;
        }
    }

    private void DepositAt(double[][] cells, int u, int v, double amount, double value)
    {
        for (var part = 0; part < (_hasValues ? 2 : 1); part++)
        {
            var at = cells[part].AsSpan(u * _stride, _stride);
            var added = part == 0 ? amount : amount * value;
            at[v] += added;
            at[v + 1] -= added;
        }
    }
}
