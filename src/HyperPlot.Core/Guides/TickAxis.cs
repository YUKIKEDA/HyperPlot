using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// One axis while its ticks are chosen, and the ticks chosen (design §4.6): the scale's mapping over the axis length, the
/// labels' style and format, and, once chosen, each tick's pixel along the axis from its low end, its label, and the
/// domain that nice widened. The plan keeps one for x and one for y and reuses their buffers.
/// </summary>
/// <remarks>One thread at a time uses an axis, the plan's.</remarks>
internal sealed partial class TickAxis
{
    private readonly double[] _one = new double[1];
    private readonly double[] _oneMapped = new double[1];
    private readonly char[] _buffer = new char[TickFormat.BufferLength];
    private double[] _pixels = new double[16];
    private int[] _labelStarts = new int[16];
    private int[] _labelLengths = new int[16];
    private char[] _chars = new char[256];
    private int _charCount;
    private float[] _extents = new float[16];
    private TickNumber[] _numbers = new TickNumber[16];
    private Int128[] _times = new Int128[16];
    private TimeInterval[] _boundaries = new TimeInterval[16];
    private int _count;

    /// <summary>Gets or sets the scale: a continuous one, or null when the axis is a band (<see cref="Band"/>).</summary>
    public ContinuousScaleSpec Scale { get; set; } = null!;

    /// <summary>Gets the band scale when the axis is one (row G7b), else null.</summary>
    public BandScaleSpec? Band { get; private set; }

    /// <summary>Gets the categories a band axis shows, else null.</summary>
    public CategoricalColumn? Categories { get; private set; }

    /// <summary>Gets or sets the scale's transform, or null for linear and time.</summary>
    public IScale? Transform { get; set; }

    /// <summary>Gets or sets the domain in the scale space, as learned (design §4.2).</summary>
    public ScaleRange Domain { get; set; }

    /// <summary>Gets or sets the axis length in pixels.</summary>
    public double Length { get; set; }

    /// <summary>
    /// Gets or sets the room before the axis's low end (pixel 0) up to the figure's edge F, in pixels (design §4.6, row G3b):
    /// a label's box past it is held inside. Infinite for an axis whose labels are not held (polar, the color bar).
    /// </summary>
    public double Before { get; set; } = double.PositiveInfinity;

    /// <summary>Gets or sets the room after the axis's high end (pixel <see cref="Length"/>) up to F, in pixels.</summary>
    public double After { get; set; } = double.PositiveInfinity;

    /// <summary>Gets or sets the target spacing of the ticks in pixels: 1 / ρt.</summary>
    public double Spacing { get; set; }

    /// <summary>Gets or sets a value indicating whether a label's extent along the axis is its width (x) or the line height (y).</summary>
    public bool Horizontal { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the axis runs around a circle (the angle of a polar coordinate system, row
    /// G11): a label's extent along it is the larger of its width and the line height, and the gap from the last label back
    /// to the first counts too, unless the last tick lies within a pixel of the first (design §4.6).
    /// </summary>
    public bool Circular { get; set; }

    /// <summary>Gets or sets the line height of the labels, their extent along a vertical axis.</summary>
    public float LineHeight { get; set; }

    /// <summary>Gets or sets the em of the labels: their size in pixels.</summary>
    public double Em { get; set; }

    /// <summary>Gets or sets the style the labels are measured and drawn with.</summary>
    public TextStyle Style { get; set; }

    /// <summary>Gets or sets the engine that measures the labels.</summary>
    public TextEngine Text { get; set; } = null!;

    /// <summary>Gets the domain after nice: the learned one when nice is off or the scale's domain was given.</summary>
    public ScaleRange FinalDomain { get; private set; }

    /// <summary>Gets the number of ticks chosen; 0 when none fits.</summary>
    public int Count => _count;

    /// <summary>Gets the pixels of the ticks along the axis, from its low end, over <see cref="FinalDomain"/>.</summary>
    public ReadOnlySpan<double> Pixels => _pixels.AsSpan(0, _count);

    /// <summary>
    /// Gets the labels of the ticks, as characters in the axis's buffer (row I1c): an empty one is not drawn. They hold until
    /// the axis labels ticks again.
    /// </summary>
    public TickLabelList TickLabels => new(_chars, _labelStarts.AsSpan(0, _count), _labelLengths.AsSpan(0, _count));

    /// <summary>Gets each label's extent along the axis.</summary>
    public ReadOnlySpan<float> Extents => _extents.AsSpan(0, _count);

    /// <summary>
    /// Chooses the ticks of the scale over the axis (design §4.6), and widens a learned domain to the outer ticks when the
    /// scale asks for nice. Allocates only to grow the buffers (row I1c): a label the axis has not seen allocates nothing.
    /// </summary>
    /// <param name="nice">Whether nice applies: the scale asks for it and its domain is learned.</param>
    public void Choose(bool nice)
    {
        _count = 0;
        FinalDomain = Domain;
        if (Band is { } band)
        {
            BandTicks.Choose(this, band);
            return;
        }

        switch (Scale)
        {
            case TimeScaleSpec time:
                TimeTicks.Choose(this, time, nice);
                if (nice && _count == 0)
                {
                    // No candidate fits the widened domain: the axis takes no nice (design §4.6, Issue #115).
                    FinalDomain = Domain;
                    TimeTicks.Choose(this, time, nice: false);
                }

                break;
            case LogScaleSpec:
            case SymlogScaleSpec:
                var constant = Scale is SymlogScaleSpec symlog ? symlog.Constant : 0;
                LogTicks.Choose(this, nice, constant);
                if (nice && _count == 0)
                {
                    FinalDomain = Domain;
                    LogTicks.Choose(this, nice: false, constant);
                }

                break;
            default:
                ExtendedTicks.Choose(this, nice);
                break;
        }
    }

    /// <summary>Returns the data value of a point of the scale space: the inverse of the transform, or the point itself.</summary>
    internal double Inverse(double scaleValue)
    {
        if (Transform is null)
        {
            return scaleValue;
        }

        _one[0] = scaleValue;
        Transform.Inverse(_one, _oneMapped);
        return _oneMapped[0];
    }

    /// <summary>Returns the scale-space value of a data value: the transform's, or the value itself.</summary>
    internal double Forward(double value)
    {
        if (Transform is null)
        {
            return value;
        }

        _one[0] = value;
        Transform.Forward(_one, _oneMapped);
        return _oneMapped[0];
    }

    /// <summary>Returns a tick's pixel along the axis over a domain of the scale space.</summary>
    internal double Pixel(TickNumber tick, in ScaleRange domain)
    {
        var d = Transform is null ? tick.Difference(domain.Origin) : Forward(tick.Value) - domain.Origin;
        return (d - domain.Lower) / (domain.Upper - domain.Lower) * Length;
    }

    /// <summary>
    /// Returns where a label's center goes along the axis (design §4.6, row G3b): its tick's pixel, or moved inward just
    /// enough that its box [p − e / 2, p + e / 2] stays inside [−<see cref="Before"/>, <see cref="Length"/> + <see cref="After"/>].
    /// A box wider than that range starts at its low end.
    /// </summary>
    internal double Hold(double pixel, double extent)
    {
        var (low, high) = (-Before, Length + After);
        if (extent >= high - low)
        {
            return low + (extent / 2);
        }

        return pixel - (extent / 2) < low ? low + (extent / 2)
            : pixel + (extent / 2) > high ? high - (extent / 2)
            : pixel;
    }

    /// <summary>Returns where the label of a tick in a slot goes along the axis: its pixel, held inside F.</summary>
    internal double LabelCenter(int index) => Hold(_pixels[index], _extents[index]);

    /// <summary>Returns a difference from the domain's origin's pixel along the axis.</summary>
    internal double PixelOfDifference(double d, in ScaleRange domain) => (d - domain.Lower) / (domain.Upper - domain.Lower) * Length;

    /// <summary>Makes the axis a band one over a column's categories, or a continuous one when <paramref name="band"/> is null.</summary>
    internal void SetBand(BandScaleSpec? band, CategoricalColumn? categories) => (Band, Categories) = (band, band is null ? null : categories);

    /// <summary>Adds a labeled tick of a band axis to the candidate set: its label and its extent along the axis, measured.</summary>
    internal void AddLabel(ReadOnlySpan<char> label, double pixel, float extent)
    {
        Grow();
        SetLabel(_count, label);
        _extents[_count] = extent;
        _pixels[_count++] = pixel;
    }

    /// <summary>Starts a candidate set of ticks: the next adds go into the scratch slots.</summary>
    internal void ClearCandidate() => _count = 0;

    /// <summary>Adds a numeric tick to the candidate set.</summary>
    internal void AddNumber(TickNumber tick, double pixel)
    {
        Grow();
        _numbers[_count] = tick;
        _pixels[_count++] = pixel;
    }

    /// <summary>Adds a time tick to the candidate set: its instant in ns from 0001-01-01 and its boundary.</summary>
    internal void AddTime(Int128 instant, TimeInterval boundary, double pixel)
    {
        Grow();
        _times[_count] = instant;
        _boundaries[_count] = boundary;
        _pixels[_count++] = pixel;
    }

    /// <summary>Returns the numeric tick in a slot.</summary>
    internal TickNumber NumberAt(int index) => _numbers[index];

    /// <summary>Returns the instant of the time tick in a slot, in ns from 0001-01-01.</summary>
    internal Int128 InstantAt(int index) => _times[index];

    /// <summary>Returns the boundary of the time tick in a slot. Tests only.</summary>
    internal TimeInterval BoundaryAt(int index) => _boundaries[index];

    /// <summary>Sets the pixel of the tick in a slot.</summary>
    internal void SetPixel(int index, double pixel) => _pixels[index] = pixel;

    /// <summary>Sets the domain after nice.</summary>
    internal void SetFinalDomain(in ScaleRange domain) => FinalDomain = domain;

    /// <summary>
    /// Takes another axis's chosen ticks, their pixels, labels, and extents, and its final domain (row G6a): a copy of an axis
    /// on the opposite side. Allocates only to grow the buffers.
    /// </summary>
    internal void CopyTicks(TickAxis other)
    {
        _count = 0;
        for (var i = 0; i < other._count; i++)
        {
            Grow();
            (_pixels[i], _labelStarts[i], _labelLengths[i], _extents[i]) = (
                other._pixels[i],
                other._labelStarts[i],
                other._labelLengths[i],
                other._extents[i]
            );
            (_numbers[i], _times[i], _boundaries[i]) = (other._numbers[i], other._times[i], other._boundaries[i]);
            _count++;
        }

        if (_chars.Length < other._charCount)
        {
            _chars = new char[other._chars.Length];
        }

        other._chars.AsSpan(0, other._charCount).CopyTo(_chars);
        _charCount = other._charCount;
        FinalDomain = other.FinalDomain;
    }

    /// <summary>
    /// Writes the candidate numeric ticks' labels (design §4.6) and returns the overlap value of Talbot et al. 2010 §4.4.4:
    /// −∞ when two labels overlap. <paramref name="sameDecimals"/> keeps the decimals alike over the axis (the extended
    /// search); otherwise each label takes its own (log, symlog).
    /// </summary>
    internal double LabelNumbers(bool sameDecimals)
    {
        var format = Scale.NumericFormat;
        if (format is null)
        {
            WriteDefaultNumbers(sameDecimals);
        }
        else
        {
            for (var i = 0; i < _count; i++)
            {
                Call(i, format, _numbers[i].Value);
            }
        }

        return Measure();
    }

    /// <summary>Writes the candidate time ticks' labels and returns the overlap value.</summary>
    internal double LabelTimes(TimeScaleSpec scale, long epochTicks, long unitNanoseconds)
    {
        for (var i = 0; i < _count; i++)
        {
            var instant = _times[i];
            if (scale.TickFormat is { } format)
            {
                // The value in the column's unit: ⌊(instant − epoch) / unit⌋.
                var value = Int128.Clamp(FloorDivide(instant - ((Int128)epochTicks * 100), unitNanoseconds), long.MinValue, long.MaxValue);
                CallTime(i, format, (long)value, _boundaries[i]);
            }
            else
            {
                var time = new DateTime((long)(instant / 100));
                var nanoseconds = (int)(instant % 100);
                if (!TickFormat.TryWriteTime(time, nanoseconds, _boundaries[i], _buffer, out var written))
                {
                    throw new InvalidOperationException($"The label of the time tick {time:O} does not fit {TickFormat.BufferLength} characters.");
                }

                SetLabel(i, _buffer.AsSpan(0, written));
            }
        }

        return Measure();
    }

    /// <summary>Returns the overlap value of the labels in the slots (Talbot et al. 2010 §4.4.4).</summary>
    internal double Measure()
    {
        for (var i = 0; i < _count; i++)
        {
            var label = Label(i);
            _extents[i] =
                label.Length == 0 ? 0
                : Circular ? Math.Max(Text.Measure(label, Style).Width, LineHeight)
                : Horizontal ? Text.Measure(label, Style).Width
                : LineHeight;
        }

        var worst = 1.0;
        for (var i = 1; i < _count; i++)
        {
            // The boxes as drawn: held inside F (design §4.6, row G3b).
            worst = Math.Min(worst, Overlap(Math.Abs(LabelCenter(i) - LabelCenter(i - 1)), i, i - 1));
        }

        if (Circular && _count > 1 && !WrapsToFirst())
        {
            worst = Math.Min(worst, Overlap(Length - Math.Abs(_pixels[_count - 1] - _pixels[0]), 0, _count - 1));
        }

        return worst;
    }

    /// <summary>
    /// Returns whether the last tick of a circular axis lies within a pixel of the first around the circle, so that its label
    /// and line are not drawn (design §4.6): a domain whose ends meet.
    /// </summary>
    internal bool WrapsToFirst() => Circular && _count > 1 && Length - Math.Abs(_pixels[_count - 1] - _pixels[0]) <= 1;

    private double Overlap(double distance, int i, int j)
    {
        var gap = distance - ((_extents[i] + _extents[j]) / 2.0);
        return gap >= 1.5 * Em ? 1
            : gap > 0 ? 2 - (1.5 * Em / gap)
            : double.NegativeInfinity;
    }

    private static Int128 FloorDivide(Int128 a, Int128 b)
    {
        var q = a / b;
        return (a % b != 0 && (a < 0) != (b < 0)) ? q - 1 : q;
    }

    private void WriteDefaultNumbers(bool sameDecimals)
    {
        var decimals = 0;
        var fixedLength = 0;
        for (var i = 0; i < _count; i++)
        {
            decimals = Math.Max(decimals, TickFormat.Decimals(_numbers[i]));
        }

        for (var i = 0; i < _count; i++)
        {
            var own = sameDecimals ? decimals : TickFormat.Decimals(_numbers[i]);
            fixedLength = Math.Max(fixedLength, TickFormat.FixedLength(_numbers[i], own));
        }

        if (fixedLength <= TickFormat.MaxFixedLength)
        {
            for (var i = 0; i < _count; i++)
            {
                var own = sameDecimals ? decimals : TickFormat.Decimals(_numbers[i]);
                _ = TickFormat.TryWriteFixed(_numbers[i], own, _buffer, out var written);
                SetLabel(i, _buffer.AsSpan(0, written));
            }

            return;
        }

        // The exponent form: the largest magnitude of the axis, and the mantissa's decimals the axis needs.
        var exponent = int.MinValue;
        for (var i = 0; i < _count; i++)
        {
            if (_numbers[i].Mantissa != 0)
            {
                exponent = Math.Max(exponent, TickFormat.Magnitude(_numbers[i]));
            }
        }

        var mantissaDecimals = 0;
        for (var i = 0; i < _count; i++)
        {
            var shifted = new TickNumber(_numbers[i].Mantissa, _numbers[i].Exponent - exponent);
            mantissaDecimals = Math.Max(mantissaDecimals, TickFormat.Decimals(shifted));
        }

        for (var i = 0; i < _count; i++)
        {
            // An axis of alike decimals shares the largest magnitude; a log axis writes each label with its own (1e-30, 1e30).
            var shared = sameDecimals || _numbers[i].Mantissa == 0;
            var own = shared ? exponent : TickFormat.Magnitude(_numbers[i]);
            var places = sameDecimals ? mantissaDecimals : TickFormat.Decimals(new TickNumber(_numbers[i].Mantissa, _numbers[i].Exponent - own));
            if (!TickFormat.TryWriteExponent(_numbers[i], own, places, _buffer, out var written))
            {
                throw new InvalidOperationException($"The label of the tick {_numbers[i].Value} does not fit {TickFormat.BufferLength} characters.");
            }

            SetLabel(i, _buffer.AsSpan(0, written));
        }
    }

    private void Call(int index, TickFormatter format, double value)
    {
        if (!format(value, _buffer, out var written) || written < 0 || written > _buffer.Length)
        {
            throw new InvalidOperationException(
                $"The TickFormat of the {Scale.GetType().Name} wrote no label for {value}: it returned false or a length outside 0 to {TickFormat.BufferLength}."
            );
        }

        SetLabel(index, _buffer.AsSpan(0, written));
    }

    private void CallTime(int index, TimeTickFormatter format, long value, TimeInterval boundary)
    {
        if (!format(value, boundary, _buffer, out var written) || written < 0 || written > _buffer.Length)
        {
            throw new InvalidOperationException(
                $"The TickFormat of the {Scale.GetType().Name} wrote no label for {value}: it returned false or a length outside 0 to {TickFormat.BufferLength}."
            );
        }

        SetLabel(index, _buffer.AsSpan(0, written));
    }

    /// <summary>Returns the label of the tick in a slot, as characters in the axis's buffer.</summary>
    private ReadOnlySpan<char> Label(int index) => _chars.AsSpan(_labelStarts[index], _labelLengths[index]);

    /// <summary>
    /// Writes the label of the tick in a slot into the axis's buffer (row I1c). Labels are written in the order of their
    /// slots, from slot 0, so slot 0 starts the buffer again. The buffer grows when it is short and never shrinks.
    /// </summary>
    private void SetLabel(int index, ReadOnlySpan<char> text)
    {
        if (index == 0)
        {
            _charCount = 0;
        }

        if (_chars.Length - _charCount < text.Length)
        {
            { var probeBytes = global::HyperPlot.AllocProbe.Now(); Array.Resize(ref _chars, Math.Max(_charCount + text.Length, _chars.Length * 2)); global::HyperPlot.AllocProbe.Site("TickAxis:473 _chars", probeBytes, _chars.Length); }
        }

        text.CopyTo(_chars.AsSpan(_charCount));
        (_labelStarts[index], _labelLengths[index]) = (_charCount, text.Length);
        _charCount += text.Length;
    }

    private void Grow()
    {
        if (_count < _pixels.Length)
        {
            return;
        }

        var size = _pixels.Length * 2;
        { var probeBytes = global::HyperPlot.AllocProbe.Now(); Array.Resize(ref _pixels, size); global::HyperPlot.AllocProbe.Site("TickAxis:489 _pixels", probeBytes, _pixels.Length); }
        { var probeBytes = global::HyperPlot.AllocProbe.Now(); Array.Resize(ref _labelStarts, size); global::HyperPlot.AllocProbe.Site("TickAxis:490 _labelStarts", probeBytes, _labelStarts.Length); }
        { var probeBytes = global::HyperPlot.AllocProbe.Now(); Array.Resize(ref _labelLengths, size); global::HyperPlot.AllocProbe.Site("TickAxis:491 _labelLengths", probeBytes, _labelLengths.Length); }
        { var probeBytes = global::HyperPlot.AllocProbe.Now(); Array.Resize(ref _extents, size); global::HyperPlot.AllocProbe.Site("TickAxis:492 _extents", probeBytes, _extents.Length); }
        { var probeBytes = global::HyperPlot.AllocProbe.Now(); Array.Resize(ref _numbers, size); global::HyperPlot.AllocProbe.Site("TickAxis:493 _numbers", probeBytes, _numbers.Length); }
        { var probeBytes = global::HyperPlot.AllocProbe.Now(); Array.Resize(ref _times, size); global::HyperPlot.AllocProbe.Site("TickAxis:494 _times", probeBytes, _times.Length); }
        { var probeBytes = global::HyperPlot.AllocProbe.Now(); Array.Resize(ref _boundaries, size); global::HyperPlot.AllocProbe.Site("TickAxis:495 _boundaries", probeBytes, _boundaries.Length); }
    }
}

/// <summary>
/// The labels of an axis's ticks (row I1c): each one the characters of a slot in the axis's buffer, with no string. An
/// indexer and an enumerator, as a span of strings had.
/// </summary>
internal readonly ref struct TickLabelList(ReadOnlySpan<char> chars, ReadOnlySpan<int> starts, ReadOnlySpan<int> lengths)
{
    private readonly ReadOnlySpan<char> _chars = chars;
    private readonly ReadOnlySpan<int> _starts = starts;
    private readonly ReadOnlySpan<int> _lengths = lengths;

    /// <summary>Gets the number of labels.</summary>
    public int Length => _starts.Length;

    /// <summary>Gets the label of a tick.</summary>
    public ReadOnlySpan<char> this[int index] => _chars.Slice(_starts[index], _lengths[index]);

    /// <summary>Returns an enumerator over the labels.</summary>
    public Enumerator GetEnumerator() => new(this);

    /// <summary>Returns the labels as strings. Allocates; tests only.</summary>
    public string[] ToArray()
    {
        var labels = new string[Length];
        for (var i = 0; i < labels.Length; i++)
        {
            labels[i] = this[i].ToString();
        }

        return labels;
    }

    /// <summary>Enumerates the labels in order.</summary>
    public ref struct Enumerator(TickLabelList list)
    {
        private readonly TickLabelList _list = list;
        private int _index = -1;

        /// <summary>Gets the label at the enumerator's place.</summary>
        public readonly ReadOnlySpan<char> Current => _list[_index];

        /// <summary>Moves to the next label.</summary>
        /// <returns>Whether there is one.</returns>
        public bool MoveNext() => ++_index < _list.Length;
    }
}
