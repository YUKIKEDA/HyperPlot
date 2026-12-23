using HyperPlot.Interaction;

namespace HyperPlot;

/// <summary>
/// One hit test over a panel's layers (design §6.3, row I2a, Issue #337): the cursor, the radius, the mode, the axes of the
/// layer being asked, and the caller's buffer. A ref struct over the buffer, so that a hit test allocates nothing (invariant
/// 3). The along coordinate runs with the layer's x (the screen's vertical when flipped), the across one with its y.
/// </summary>
internal ref struct HitScan
{
    /// <summary>
    /// How far past the panel's edge a center may be drawn and still count as on the edge, in physical pixels (design §6.3
    /// "散布の点が答える範囲"). The index path places a point in floats as the vertex shader does, so a point whose value lies
    /// on the view's end is drawn a few float steps off the edge, on either side (a step is 6.1 × 10^-5 of a pixel at 600
    /// pixels, 4.9 × 10^-4 at 7,680). A hundredth of a pixel holds those steps and is far below what a cursor tells apart.
    /// Both paths take it, so that they give the same answers (design §6.3 "散布の点が答える範囲", Issue #569 Decision,
    /// 2026-11-22).
    /// </summary>
    public const double EdgeSlack = 0.01;

    // A range of rows this short is read row by row; a longer one is split by its extremes from the pyramid.
    private const int ScanRows = 64;

    // How much nearer than the best found a range must be able to come to be descended, in pixels (Issue #341 Decision 5): a
    // dense series crosses the cursor's y many times in a pixel column, and finding the nearest of those crossings exactly
    // reads them all (66 ms at 1e9 points), while a hover cannot tell them apart.
    private const double Tolerance = 0.5;

    private readonly Span<SeriesHit> _results;
    private readonly PyramidStore _store;

    // A scan of statistics (row I4b): the series' summaries over an x range of the scale space, in place of hits.
    private readonly Span<SeriesStatistics> _statistics;
    private readonly bool _summing;
    private readonly ScaleRange _range;

    // Whether the layer answers with its nearest hit alone (Issue #840 Decision 16); the hits found before the layer, and the
    // distance of the hit it has.
    private bool _nearestOnly;
    private int _before;
    private double _nearest;

    public HitScan(Span<SeriesHit> results, PyramidStore store, int plot, int panel, double along, double across)
    {
        _results = results;
        _store = store;
        (Plot, Panel, Along, Across) = (plot, panel, along, across);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="HitScan"/> struct for statistics (design §6.5 "計測", row I4b): each series
    /// asked adds its summary over the rows whose x lies in the range of the x scale's space; bars, error bars, and rects add
    /// none.
    /// </summary>
    public HitScan(Span<SeriesStatistics> statistics, PyramidStore store, int plot, int panel, ScaleRange range)
    {
        _statistics = statistics;
        _store = store;
        _summing = true;
        _range = range;
        (Plot, Panel) = (plot, panel);
    }

    /// <summary>Gets the number of hits found, written or not: the caller's buffer may be shorter (Issue #337 Decision 9).</summary>
    public int Found { get; private set; }

    public int Plot { get; }

    public int Panel { get; }

    /// <summary>Gets what the layer's series look for, as <see cref="Ask"/> set it.</summary>
    public HitMode Mode { get; private set; }

    /// <summary>
    /// Gets the radius of <see cref="HitMode.XY"/>: a layer that answers with its nearest hit alone narrows it to the hit it
    /// has, so that the series after it are searched no further.
    /// </summary>
    public float Radius { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the layer answers with its nearest hit alone: a line's or a step's series then
    /// measures to the line it draws, not to its points (design §6.5, Issue #840 Decision 17).
    /// </summary>
    public readonly bool NearestOnly => _nearestOnly;

    /// <summary>Gets the cursor's pixel along the layer's x axis.</summary>
    public double Along { get; }

    /// <summary>Gets the cursor's pixel along the layer's y axis.</summary>
    public double Across { get; }

    /// <summary>Gets or sets the layer being asked.</summary>
    public int Layer { get; set; }

    /// <summary>Gets or sets the layer's x axis: its pair's, a secondary one for a layer on ScaleX2 (Issue #337 Decision 8).</summary>
    public GeomFrame.Axis X { get; set; }

    /// <summary>Gets or sets the layer's y axis.</summary>
    public GeomFrame.Axis Y { get; set; }

    /// <summary>Gets or sets a value indicating whether the layer draws an older version while a newer one is made: its answers are provisional.</summary>
    public bool LayerProvisional { get; set; }

    /// <summary>
    /// Gets or sets the part of a split layer being asked (row I2a): its series are numbered from
    /// <c>SeriesBase · SeriesWidth</c>, so that each category's series keep their own numbers.
    /// </summary>
    public int SeriesBase { get; set; }

    /// <summary>Gets or sets the number of series a part of a split layer answers: 2 for a band, else 1.</summary>
    public int SeriesWidth { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether the rows asked are a derived table's: a stat's or a stack's.</summary>
    public bool Derived { get; set; }

    /// <summary>
    /// Gets or sets the buffers of the search over a spatial index (design §6.3 "探し方", row R3c): the plot's plan lends
    /// its own, and the first layer on the index path that a hit test reaches makes it when the plan has none yet.
    /// </summary>
    public SpatialNearestScratch? Scratch { get; set; }

    /// <summary>Gets a value indicating whether the scan sums statistics (row I4b) in place of finding hits.</summary>
    public readonly bool Summing => _summing;

    /// <summary>
    /// Gets the panel's rectangle in physical pixels, along the layer's x and across it, widened by <see cref="EdgeSlack"/>
    /// on each side: a point layer answers only points whose center is drawn in it, its edges included (design §6.3
    /// "散布の点が答える範囲", Issue #569).
    /// </summary>
    public readonly PixelBox PanelBox =>
        new(X.Offset - EdgeSlack, X.Offset + X.Size + EdgeSlack, Y.Offset - EdgeSlack, Y.Offset + Y.Size + EdgeSlack);

    /// <summary>
    /// Adds a series' summary over the rows of [start, end) whose x lies in the scan's range (row I4b): the rows found by two
    /// searches of x, the y's count, mean, least, and greatest from its pyramid. Counted whether the span has room or not.
    /// </summary>
    private void Summarize(int series, PlotPyramid pyramid, Column x, long start, long end)
    {
        long count = 0;
        double sum = 0,
            min = double.NaN,
            max = double.NaN;
        var provisional = LayerProvisional;
        if (start < end)
        {
            // The range's ends as the column's values: a difference from the domain's origin, or a data value through a transform.
            var (lowOrigin, low) = ColumnValue(X, _range.Origin, _range.Lower);
            var (highOrigin, high) = ColumnValue(X, _range.Origin, _range.Upper);
            var first = x.LowerBound(low, lowOrigin, new RowRange(start, end));
            var last = x.LowerBound(Math.BitIncrement(high), highOrigin, new RowRange(start, end));
            if (first < last)
            {
                pyramid.Summarize(first, last, out count, out sum, out min, out max, ref provisional);
            }
        }

        if (Found < _statistics.Length)
        {
            var (mean, low, high) = count > 0 ? (sum / count, min, max) : (double.NaN, double.NaN, double.NaN);
            _statistics[Found] = new SeriesStatistics(Layer, (SeriesBase * SeriesWidth) + series, count, mean, low, high, provisional);
        }

        Found++;

        static (long Origin, double Difference) ColumnValue(in GeomFrame.Axis axis, long origin, double difference)
        {
            if (axis.Transform is not { } transform)
            {
                return (origin, difference);
            }

            Span<double> one = [origin + difference];
            transform.Inverse(one, one);
            return (0, one[0]);
        }
    }

    /// <summary>
    /// Sets what the next layer's series look for. With <paramref name="nearestOnly"/> the layer adds one hit at most, its
    /// nearest; of equal distances the later series answers, which is drawn over (design §6.5, Issue #840 Decision 16).
    /// </summary>
    public void Ask(HitMode mode, float radius, bool nearestOnly)
    {
        (Mode, Radius, _nearestOnly) = (mode, radius, nearestOnly);
        (_before, _nearest) = (Found, double.PositiveInfinity);
    }

    /// <summary>
    /// Writes a hit when the buffer has room, and counts it either way. A hit of a row stands for one point; a bin of a
    /// density for its points (row R3c), and for the mean of their color values when the density shows it (row R3d2). A layer
    /// asked for its nearest hit alone keeps the nearer of it and the one it has.
    /// </summary>
    public void Add(int series, long row, double x, double y, double distance, bool derived, bool provisional, long count = 1, double? mean = null)
    {
        if (_nearestOnly)
        {
            if (distance > _nearest)
            {
                return;
            }

            // The next float above: a series at the same distance is still found.
            (Found, _nearest, Radius) = (_before, distance, Math.Min(Radius, MathF.BitIncrement((float)distance)));
        }

        if (Found < _results.Length)
        {
            _results[Found] = new SeriesHit(
                Plot,
                Panel,
                Layer,
                (SeriesBase * SeriesWidth) + series,
                row,
                x,
                y,
                (float)distance,
                derived || Derived,
                provisional || LayerProvisional,
                count
            )
            {
                MeanValue = mean,
            };
        }

        Found++;
    }

    /// <summary>
    /// Writes a hit of a pixel of a density of elements (design §6.3 "密度で描いている層", Issue #504 Decision 23): a row of −1, a
    /// count of 0, and the mean of the elements' color values there, or null for a layer in one color.
    /// </summary>
    public void AddBin(int series, double x, double y, bool provisional, double? mean) =>
        Add(series, -1, x, y, 0, derived: false, provisional, count: 0, mean);

    /// <summary>
    /// Takes the rows of the hits written from <paramref name="from"/> back through a gather (row I2a, Issue #337 Decision 3):
    /// a split's or a facet's gathered rows to the rows they were gathered from. A derived row stays, and so does a density's
    /// bin, which has no row (−1, row R3c).
    /// </summary>
    public readonly void Remap(int from, ISourceRows rows, int key)
    {
        for (var i = from; i < Math.Min(Found, _results.Length); i++)
        {
            if (!_results[i].Derived && _results[i].Row >= 0)
            {
                _results[i] = _results[i] with { Row = rows.SourceRow(key, _results[i].Row) };
            }
        }
    }

    /// <summary>
    /// Answers for one series over a Y column's pyramid (design §6.3's table): the row nearest the cursor's x, or the point
    /// nearest the cursor within the radius. Reads O(log N) values and the pyramid's extremes; never waits for the workers
    /// (Issue #337 Decision 5).
    /// </summary>
    public void Series(int series, Column x, Column y, RowRange rows, bool derived) => Series(series, x, y, rows, derived, null, sided: false);

    /// <summary>
    /// Answers for one series of a line, or of a step with its <paramref name="step"/>, over a Y column's pyramid: as
    /// <see cref="Series(int, Column, Column, RowRange, bool)"/> does, unless the layer answers with its nearest hit alone. Then
    /// the distance is the one to the line itself, the segments between neighboring rows or a step's treads and risers, and
    /// the row is the nearer end of the segment found, the first of two as near (design §6.5, Issue #840 Decision 17). A NaN
    /// or a value that does not map breaks the line, and a row with no neighbor draws nothing and answers nothing.
    /// </summary>
    public void Line(int series, Column x, Column y, RowRange rows, StepMode? step)
    {
        if (!_nearestOnly)
        {
            Series(series, x, y, rows, derived: false);
            return;
        }

        var (start, end) = (rows.Start, rows.EndIn(Math.Min(x.Length, y.Length)));
        if (end - start < 2 || _store.Find(y) is not { } pyramid)
        {
            return;
        }

        // The rows within the radius along, and one more on each side: a segment may cross the radius with both ends outside.
        var (a, b) = (RowAt(x, Along - Radius, start, end), RowAt(x, Along + Radius, start, end));
        var (first, last) = (Math.Max(Math.Min(a, b) - 1, start), Math.Min(Math.Max(a, b), end - 1));
        var (best, bestRow, provisional) = ((double)Radius, -1L, false);
        NearestSegment(pyramid, x, y, first, last, step, ref best, ref bestRow, ref provisional);
        if (bestRow >= 0)
        {
            Add(series, bestRow, ValueOf(X, x, bestRow), y.DifferenceAt(bestRow, 0), best, derived: false, provisional);
        }
    }

    /// <summary>
    /// Answers for one side of a stacked group's piece of area (design §6.3, Issue #361): its outer edge, as
    /// <see cref="Series(int, Column, Column, RowRange, bool)"/> does, unless the side has no height at the row found, its
    /// inner edge (0 when <paramref name="inner"/> is null) equal to its outer one. The statistics read the outer edge.
    /// </summary>
    public void Side(int series, Column x, Column outer, Column? inner, RowRange rows) =>
        Series(series, x, outer, rows, derived: true, inner, sided: true);

    private void Series(int series, Column x, Column y, RowRange rows, bool derived, Column? inner, bool sided)
    {
        if (_store.Find(y) is not { } pyramid)
        {
            return;
        }

        var (start, end) = (rows.Start, rows.EndIn(Math.Min(x.Length, y.Length)));
        if (_summing)
        {
            Summarize(series, pyramid, x, start, end);
            return;
        }

        if (start >= end)
        {
            return;
        }

        var provisional = false;
        if (Mode == HitMode.X)
        {
            var row = NearestInX(pyramid, x, y, start, end, 0, ref provisional);
            if (row >= 0 && (!sided || HasHeight(y, inner, row)))
            {
                var (px, py) = (PixelOfRow(X, x, row), PixelOfValue(Y, y.DifferenceAt(row, 0)));
                Add(series, row, ValueOf(X, x, row), y.DifferenceAt(row, 0), Distance(px, py), derived, provisional);
            }

            return;
        }

        // The rows of all the columns within the radius first. A series of few rows there, as most of a grouped layer's are, is
        // read at once: two searches a series, not one a column (row R3g).
        var (firstColumn, lastColumn) = (Math.Floor(Along - Radius), Math.Ceiling(Along + Radius));
        var edge = RowAt(x, firstColumn, start, end);
        var (from, to) = (edge, RowAt(x, lastColumn + 1, start, end));
        (from, to) = (Math.Min(from, to), Math.Max(from, to));
        if (from == to)
        {
            return;
        }

        var (best, bestRow) = ((double)Radius, -1L);
        if (to - from <= ScanRows)
        {
            Nearest(pyramid, x, y, from, to, 0, ref best, ref bestRow, ref provisional);
            lastColumn = double.NegativeInfinity;
        }

        for (var column = firstColumn; column <= lastColumn; column++)
        {
            // A column ends at the row the next one starts at.
            var next = RowAt(x, column + 1, from, to);
            Nearest(pyramid, x, y, Math.Min(edge, next), Math.Max(edge, next), ColumnGap(column), ref best, ref bestRow, ref provisional);
            edge = next;
        }

        if (bestRow >= 0 && (!sided || HasHeight(y, inner, bestRow)))
        {
            Add(series, bestRow, ValueOf(X, x, bestRow), y.DifferenceAt(bestRow, 0), best, derived, provisional);
        }

        // A stacked side of no height at a row is not drawn there (PR #360's review, Issue #361).
        static bool HasHeight(Column outer, Column? inner, long row) => outer.DifferenceAt(row, 0) != (inner?.DifferenceAt(row, 0) ?? 0);
    }

    /// <summary>
    /// Answers for one series of bars over a numeric x (design §6.3 "要素の層", row I2c, Issue #355 Decisions 1, 2, 4, 5): in
    /// <see cref="HitMode.X"/> the bar whose x is nearest the cursor's, whatever its distance, as a series answers; in
    /// <see cref="HitMode.XY"/> the bar whose rectangle lies nearest the cursor within the radius, a pixel column's run of rows
    /// longer than <see cref="ScanRows"/> standing in by its bar that reaches furthest to the cursor's side of the baseline.
    /// A bar spans x + shift ± half, in data units, from its low end (the baseline when <paramref name="low"/> is null) to its
    /// value. Never waits for the workers.
    /// </summary>
    public void Bars(int series, Column x, Column? low, Column high, RowRange rows, double baseline, double shift, double half, bool derived)
    {
        if (_summing)
        {
            return;
        }

        if (_store.Find(high) is not { } pyramid)
        {
            return;
        }

        var (start, end) = (rows.Start, rows.EndIn(Math.Min(x.Length, high.Length)));
        if (start >= end)
        {
            return;
        }

        var provisional = false;
        var bar = new Bar(x, low, high, baseline, shift, half);
        if (Mode == HitMode.X)
        {
            var row = NearestInX(pyramid, x, high, start, end, shift, ref provisional);
            if (row >= 0 && BarDistance(bar, row) is var distance && double.IsFinite(distance))
            {
                Add(series, row, ValueOf(X, x, row), high.DifferenceAt(row, 0), distance, derived, provisional);
            }

            return;
        }

        // The columns whose bars' centers can lie within the radius and a bar's half width of the cursor.
        var (_, d) = AtPixel(X, Along);
        var reach = Math.Abs(PixelOf(X, d + half) - PixelOf(X, d)) + Radius;
        var above = CursorValue(Y) >= baseline;
        var (best, bestRow) = ((double)Radius, -1L);
        for (var column = Math.Floor(Along - reach); column <= Math.Ceiling(Along + reach); column++)
        {
            var (from, to) = (RowAt(x, column, start, end, shift), RowAt(x, column + 1, start, end, shift));
            (from, to) = (Math.Min(from, to), Math.Max(from, to));
            if (from >= to)
            {
                continue;
            }

            if (to - from <= ScanRows)
            {
                for (var row = from; row < to; row++)
                {
                    Closer(BarDistance(bar, row), row, ref best, ref bestRow);
                }
            }
            else if (pyramid.TryExtremes(from, to, out _, out var minRow, out _, out var maxRow, ref provisional))
            {
                // Rows past the pixels: the bar that reaches furthest toward the cursor stands for them (Issue #355 Decision 2).
                Closer(BarDistance(bar, above ? maxRow : minRow), above ? maxRow : minRow, ref best, ref bestRow);
            }
        }

        if (bestRow >= 0)
        {
            Add(series, bestRow, ValueOf(X, x, bestRow), high.DifferenceAt(bestRow, 0), best, derived, provisional);
        }
    }

    /// <summary>
    /// Answers for a layer of error bars over a numeric x (row I2c, Issue #355 Decisions 6 and 11): the row's low end as series
    /// 0 and its high end as series 1. <see cref="HitMode.X"/> takes the row whose x is nearest the cursor's;
    /// <see cref="HitMode.XY"/> the row whose line and caps lie nearest within the radius, a long run of a pixel column standing
    /// in by its greatest high end when the cursor is above it, its least low end when below, and its row nearest along between.
    /// </summary>
    public void ErrorBars(Column x, Column low, Column high, RowRange rows, double cap)
    {
        if (_summing)
        {
            return;
        }

        if (_store.Find(high) is not { } highs || _store.Find(low) is not { } lows)
        {
            return;
        }

        var (start, end) = (rows.Start, rows.EndIn(Math.Min(x.Length, Math.Min(low.Length, high.Length))));
        if (start >= end)
        {
            return;
        }

        var provisional = false;
        if (Mode == HitMode.X)
        {
            var row = NearestInX(highs, x, high, start, end, 0, ref provisional);
            if (row >= 0)
            {
                var along = PixelOfRow(X, x, row);
                var (lowValue, highValue) = (low.DifferenceAt(row, 0), high.DifferenceAt(row, 0));
                Add(0, row, ValueOf(X, x, row), lowValue, Distance(along, PixelOfValue(Y, lowValue)), derived: false, provisional);
                Add(1, row, ValueOf(X, x, row), highValue, Distance(along, PixelOfValue(Y, highValue)), derived: false, provisional);
            }

            return;
        }

        var value = CursorValue(Y);
        var (best, bestRow) = ((double)Radius, -1L);
        var reach = cap + Radius;
        for (var column = Math.Floor(Along - reach); column <= Math.Ceiling(Along + reach); column++)
        {
            var (from, to) = (RowAt(x, column, start, end, 0), RowAt(x, column + 1, start, end, 0));
            (from, to) = (Math.Min(from, to), Math.Max(from, to));
            if (from >= to)
            {
                continue;
            }

            if (to - from <= ScanRows)
            {
                for (var row = from; row < to; row++)
                {
                    Closer(ErrorBarDistance(x, low, high, row, cap), row, ref best, ref bestRow);
                }

                continue;
            }

            // A long run (Issue #355 Decision 11): above its greatest high end, that row; below its least low end, that row;
            // between, a line passes the cursor's y, and the row nearest along stands for the run.
            if (
                !highs.TryExtremes(from, to, out _, out _, out var max, out var maxRow, ref provisional)
                || !lows.TryExtremes(from, to, out var min, out var minRow, out _, out _, ref provisional)
            )
            {
                continue;
            }

            var row0 =
                value > max ? maxRow
                : value < min ? minRow
                : Covering(lows, highs, low, high, from, to, value, ref provisional);
            if (row0 >= 0)
            {
                Closer(ErrorBarDistance(x, low, high, row0, cap), row0, ref best, ref bestRow);
            }
        }

        if (bestRow >= 0)
        {
            var xValue = ValueOf(X, x, bestRow);
            Add(0, bestRow, xValue, low.DifferenceAt(bestRow, 0), best, derived: false, provisional);
            Add(1, bestRow, xValue, high.DifferenceAt(bestRow, 0), best, derived: false, provisional);
        }
    }

    /// <summary>
    /// Answers for a layer of error bars colored one by one by a number from the pixels its last recording kept (design §6.3
    /// "エラーバー", Issue #810 Decisions 1 and 10): the row's low end as series 0 and its high end as series 1, of the
    /// elements drawn only. <see cref="HitMode.X"/> takes the element whose x pixel lies nearest the cursor's;
    /// <see cref="HitMode.XY"/> the element whose line and caps lie nearest within the radius. Of equal distances the later
    /// row answers: it is drawn over. Over a sorted x the rows the radius reaches are found by two searches of x, and only they
    /// are read; over categories every element is.
    /// </summary>
    /// <param name="drawn">The pixels of the last recording.</param>
    /// <param name="x">The x column: numbers, or categories, whose code is the answer's x.</param>
    /// <param name="low">The YMin column, read for the answer's y.</param>
    /// <param name="high">The YMax column.</param>
    public void RecordedErrorBars(ErrorBarPixels drawn, Column x, Column low, Column high)
    {
        if (_summing || drawn.Count == 0)
        {
            return;
        }

        var xs = drawn.Xs;
        var lows = drawn.Lows;
        var highs = drawn.Highs;
        var cap = drawn.Cap;
        var (from, to) = (0, drawn.Count);
        if (drawn.Sorted && Mode == HitMode.XY)
        {
            // The rows whose x lies within the radius and the caps of the cursor's, either way the axis runs.
            var reach = Radius + cap;
            var end = drawn.First + drawn.Count;
            var (a, b) = (RowAt(x, Along - reach, drawn.First, end), RowAt(x, Along + reach, drawn.First, end));
            (a, b) = (Math.Min(a, b), Math.Max(a, b));
            (from, to) = ((int)(a - drawn.First), (int)Math.Min(b - drawn.First + 1, drawn.Count));
        }

        var (best, answer) = (Mode == HitMode.X ? double.PositiveInfinity : Radius, -1);
        for (var i = from; i < to; i++)
        {
            if (!(lows[i] <= double.PositiveInfinity && highs[i] <= double.PositiveInfinity))
            {
                continue;
            }

            // The line and the caps lie within the caps' half width of the x pixel, so an element whose x alone lies past the
            // best is passed without its three distances: over categories, where every element is read, that is most of them.
            if (Mode == HitMode.XY && Math.Abs(xs[i] - Along) - cap > best)
            {
                continue;
            }

            var distance = Mode == HitMode.X ? Math.Abs(xs[i] - Along) : ErrorBarPixelDistance(xs[i], lows[i], highs[i], cap);
            if (distance <= best && (Mode == HitMode.X || distance < Radius))
            {
                (best, answer) = (distance, i);
            }
        }

        if (answer < 0)
        {
            return;
        }

        var row = drawn.RowOf(answer);
        var answerX = x is CategoricalColumn categories ? categories.GetCode(row) : ValueOf(X, x, row);
        var (lowValue, highValue) = (low.DifferenceAt(row, 0), high.DifferenceAt(row, 0));
        var (lowDistance, highDistance) =
            Mode == HitMode.X ? (Distance(xs[answer], lows[answer]), Distance(xs[answer], highs[answer])) : (best, best);
        Add(0, row, answerX, lowValue, lowDistance, derived: false, provisional: false);
        Add(1, row, answerX, highValue, highDistance, derived: false, provisional: false);
    }

    /// <summary>Returns the pixel distance from the cursor to an error bar's line and its caps, given in pixels, a cap half wide.</summary>
    private readonly double ErrorBarPixelDistance(double along, double a, double b, double cap)
    {
        var line = Box(along, along, a, b);
        return cap > 0 ? Math.Min(line, Math.Min(Box(along - cap, along + cap, a, a), Box(along - cap, along + cap, b, b))) : line;
    }

    /// <summary>
    /// Answers for a layer of bars colored one by one by a number from the pixel rectangles its last recording kept (design
    /// §6.3, Issue #811): of the bars drawn only, in <see cref="HitMode.X"/> the bar whose center lies nearest the cursor's x,
    /// in <see cref="HitMode.XY"/> the bar whose rectangle lies nearest within the radius. Of equal distances the later row
    /// answers: it is drawn over.
    /// </summary>
    /// <param name="drawn">The rectangles of the last recording.</param>
    /// <param name="x">The x column: numbers, or categories, whose code is the answer's x.</param>
    /// <param name="y">The y column, read for the answer's y.</param>
    public void RecordedBars(BarPixels drawn, Column x, Column y)
    {
        if (_summing || drawn.Count == 0)
        {
            return;
        }

        var lefts = drawn.Lefts;
        var rights = drawn.Rights;
        var tops = drawn.Tops;
        var bases = drawn.Bases;
        var xMode = Mode == HitMode.X;
        var (best, answer) = (xMode ? double.PositiveInfinity : Radius, -1);
        for (var i = 0; i < drawn.Count; i++)
        {
            // A bar not drawn has NaN pixels, and one of no height draws nothing: neither answers (PR #360's review).
            if (!(lefts[i] <= double.PositiveInfinity) || tops[i] == bases[i])
            {
                continue;
            }

            var distance = xMode ? Math.Abs(((lefts[i] + rights[i]) / 2) - Along) : Box(lefts[i], rights[i], bases[i], tops[i]);
            if (distance <= best && (xMode || distance < Radius))
            {
                (best, answer) = (distance, i);
            }
        }

        if (answer < 0)
        {
            return;
        }

        var row = drawn.RowOf(answer);
        var answerX = x is CategoricalColumn categories ? categories.GetCode(row) : ValueOf(X, x, row);
        var distanceToBar = Box(lefts[answer], rights[answer], bases[answer], tops[answer]);
        Add(0, row, answerX, y.DifferenceAt(row, 0), distanceToBar, derived: false, provisional: false);
    }

    /// <summary>
    /// Answers for a layer of rectangles from the pixels its last recording mapped (row I2c, Issue #355 Decision 7):
    /// <see cref="HitMode.X"/> takes, of the rectangles whose x span holds the cursor's, one whose y span holds it too, else
    /// the nearest across; <see cref="HitMode.XY"/> the nearest of those the radius reaches. Of equal distances the later row
    /// stays: it is drawn over. The x and y are the rectangle's center, in data units.
    /// </summary>
    /// <param name="x0">The left corners' pixels: index 0 is row <paramref name="first"/>.</param>
    /// <param name="x1">The right corners' pixels, as <paramref name="x0"/>.</param>
    /// <param name="y0">The low corners' pixels, as <paramref name="x0"/>.</param>
    /// <param name="y1">The high corners' pixels, as <paramref name="x0"/>.</param>
    /// <param name="first">The row of the buffers' first element (Issue #459).</param>
    /// <param name="columns">The four corner columns, read for the answer's x and y.</param>
    /// <param name="rows">The rows of the buffers' elements, for elements that lie in no run (row R3e3), or empty.</param>
    public void Rects(
        ReadOnlySpan<double> x0,
        ReadOnlySpan<double> x1,
        ReadOnlySpan<double> y0,
        ReadOnlySpan<double> y1,
        long first,
        Column[] columns,
        ReadOnlySpan<long> rows = default
    )
    {
        if (_summing)
        {
            return;
        }

        // Squared distances and plain comparisons: 131,072 rectangles a call (design §9, P-5). A rectangle with a corner
        // that does not map (NaN) fails each "lower ≤ upper" test and is passed, as the recording draws nothing for it.
        var (along, across, xMode) = (Along, Across, Mode == HitMode.X);
        var reach = xMode ? double.PositiveInfinity : (double)Radius;
        var (best, bestRow) = (xMode ? double.PositiveInfinity : reach * reach, -1L);
        var last = Math.Min(Math.Min(x0.Length, x1.Length), Math.Min(y0.Length, y1.Length));

        // Most rectangles lie away from the cursor along: a vector of them at a time is passed when none comes within reach.
        var lanes = System.Numerics.Vector<double>.Count;
        var window = xMode ? 0 : reach;
        var (low, high) = (new System.Numerics.Vector<double>(along - window), new System.Numerics.Vector<double>(along + window));
        for (var i = 0; i < last; i++)
        {
            if (i + lanes <= last && i % lanes == 0)
            {
                var (a, b) = (new System.Numerics.Vector<double>(x0.Slice(i, lanes)), new System.Numerics.Vector<double>(x1.Slice(i, lanes)));
                var near =
                    System.Numerics.Vector.GreaterThanOrEqual(System.Numerics.Vector.Max(a, b), low)
                    & System.Numerics.Vector.LessThanOrEqual(System.Numerics.Vector.Min(a, b), high);
                if (near == System.Numerics.Vector<long>.Zero)
                {
                    i += lanes - 1;
                    continue;
                }
            }

            var (left, right) = (x0[i], x1[i]);
            if (left > right)
            {
                (left, right) = (right, left);
            }

            if (!(left <= right))
            {
                continue;
            }

            var gap =
                along < left ? left - along
                : along > right ? along - right
                : 0;
            if (gap > reach || (xMode && gap > 0))
            {
                continue;
            }

            var (top, bottom) = (y0[i], y1[i]);
            if (top > bottom)
            {
                (top, bottom) = (bottom, top);
            }

            if (!(top <= bottom))
            {
                continue;
            }

            var height =
                across < top ? top - across
                : across > bottom ? across - bottom
                : 0;
            var squared = (gap * gap) + (height * height);
            if (squared <= best && (xMode || squared < reach * reach))
            {
                (best, bestRow) = (squared, i);
            }
        }

        if (bestRow >= 0)
        {
            bestRow = rows.IsEmpty ? bestRow + first : rows[(int)bestRow];
            var x = (ValueOf(X, columns[0], bestRow) + ValueOf(X, columns[1], bestRow)) / 2;
            var y = (columns[2].DifferenceAt(bestRow, 0) + columns[3].DifferenceAt(bestRow, 0)) / 2;
            Add(0, bestRow, x, y, Math.Sqrt(best), derived: false, provisional: false);
        }
    }

    /// <summary>
    /// Answers for a layer of points from the pixels its last recording mapped (design §6.3, row R3a):
    /// <see cref="HitMode.X"/> measures a point's distance along alone, within the radius; <see cref="HitMode.XY"/> measures
    /// it in both directions, within the radius and the marker's own. The least distance d is found first, and of the points
    /// within d + 0.5 pixels the least row answers (row R3c, Issue #471 Decision 16), so that the answer does not depend on
    /// the order the points are compared in. The x and y are the point's, in data units. A point whose pixel lies outside
    /// the panel answers in neither mode, as one not drawn (design §6.3 "散布の点が答える範囲", Issue #569).
    /// </summary>
    /// <param name="xs">The points' pixels along: index 0 is row <paramref name="first"/>.</param>
    /// <param name="ys">The points' pixels across, as <paramref name="xs"/>.</param>
    /// <param name="first">The row of the buffers' first element (Issue #459).</param>
    /// <param name="x">The x column, read for the answer's x.</param>
    /// <param name="y">The y column, read for the answer's y.</param>
    /// <param name="markerRadius">The markers' radius in physical pixels, or the largest when <paramref name="radii"/> is not empty.</param>
    /// <param name="radii">Each point's radius, as <paramref name="xs"/> (row R3f), or empty.</param>
    public void Points(
        ReadOnlySpan<double> xs,
        ReadOnlySpan<double> ys,
        long first,
        Column x,
        Column y,
        double markerRadius,
        ReadOnlySpan<float> radii = default
    )
    {
        if (_summing)
        {
            return;
        }

        // Plain comparisons: 131,072 points a call (design §9, P-5). A point that does not map (NaN) fails each test.
        var (along, across, xMode, radius, panel) = (Along, Across, Mode == HitMode.X, (double)Radius, PanelBox);
        var reach = xMode ? radius : radius + markerRadius;
        var last = Math.Min(xs.Length, ys.Length);
        xs = xs[..last];
        ys = ys[..last];

        // Most points lie farther along than the reach, so both passes make that test before the call, which NativeAOT does
        // not inline (Issue #607). It is the first test of PointDistance, taken out ahead of the call: the two change together.
        var (least, nearest) = (double.PositiveInfinity, -1);
        for (var i = 0; i < xs.Length; i++)
        {
            if (!(Math.Abs(xs[i] - along) <= reach))
            {
                continue;
            }

            var distance = PointDistance(xs[i], ys[i], i, radii);
            if (distance < least)
            {
                (least, nearest) = (distance, i);
            }
        }

        if (!(least <= reach))
        {
            return;
        }

        // The first point within half a pixel of the least distance has the least row: the nearest one, or a row before it.
        var bound = least + Tolerance;
        var answer = nearest;
        for (var i = 0; i < nearest; i++)
        {
            if (Math.Abs(xs[i] - along) <= reach && PointDistance(xs[i], ys[i], i, radii) <= bound)
            {
                answer = i;
                break;
            }
        }

        var row = first + answer;
        var (dx, dy) = (xs[answer] - along, ys[answer] - across);
        Add(0, row, ValueOf(X, x, row), y.DifferenceAt(row, 0), Math.Sqrt((dx * dx) + (dy * dy)), derived: false, provisional: false);

        // A point's distance as the mode measures it, or ∞ when it lies outside the reach or the panel, or does not map.
        double PointDistance(double pointAlong, double pointAcross, int i, ReadOnlySpan<float> own)
        {
            var dx = Math.Abs(pointAlong - along);
            if (!(dx <= reach) || !panel.Holds(pointAlong, pointAcross))
            {
                return double.PositiveInfinity;
            }

            var dy = Math.Abs(pointAcross - across);

            if (xMode)
            {
                return dx;
            }

            // A point with a radius of its own (row R3f) is within reach by that radius, not by the largest.
            var within = own.IsEmpty ? reach : radius + own[i];
            var squared = (dx * dx) + (dy * dy);
            return squared <= within * within ? Math.Sqrt(squared) : double.PositiveInfinity;
        }
    }

    /// <summary>Returns the pixel distance from the cursor to a box given along and across: 0 inside it.</summary>
    public readonly double Box(double left, double right, double low, double high)
    {
        var (a, b) = (Math.Min(left, right), Math.Max(left, right));
        var (c, e) = (Math.Min(low, high), Math.Max(low, high));
        var along =
            Along < a ? a - Along
            : Along > b ? Along - b
            : 0;
        var across =
            Across < c ? c - Across
            : Across > e ? Across - e
            : 0;
        return Math.Sqrt((along * along) + (across * across));
    }

    /// <summary>Returns the data value of the y axis at the cursor's pixel across.</summary>
    public readonly double CursorValue(in GeomFrame.Axis axis)
    {
        var (origin, d) = AtPixel(axis, Across);
        return axis.Transform is null ? origin + d : d;
    }

    /// <summary>
    /// Returns the pixel distance from the cursor to what a line draws between two points given along and across: the segment,
    /// or a step's tread and riser, <paramref name="middle"/> being where <see cref="StepMode.Middle"/> turns (design §5.5.3).
    /// The ends are finite.
    /// </summary>
    public readonly double SegmentDistance((double Along, double Across) from, (double Along, double Across) to, double middle, StepMode? step)
    {
        switch (step)
        {
            case StepMode.After:
                return Math.Min(Box(from.Along, to.Along, from.Across, from.Across), Box(to.Along, to.Along, from.Across, to.Across));
            case StepMode.Before:
                return Math.Min(Box(from.Along, from.Along, from.Across, to.Across), Box(from.Along, to.Along, to.Across, to.Across));
            case StepMode.Middle:
                return Math.Min(
                    Box(middle, middle, from.Across, to.Across),
                    Math.Min(Box(from.Along, middle, from.Across, from.Across), Box(middle, to.Along, to.Across, to.Across))
                );
            default:
                var (dx, dy) = (to.Along - from.Along, to.Across - from.Across);
                var squared = (dx * dx) + (dy * dy);
                var t = squared > 0 ? Math.Clamp((((Along - from.Along) * dx) + ((Across - from.Across) * dy)) / squared, 0, 1) : 0;
                return Distance(from.Along + (t * dx), from.Across + (t * dy));
        }
    }

    /// <summary>Returns the pixel distance from the cursor to the point given along and across.</summary>
    public readonly double Distance(double along, double across) =>
        Math.Sqrt(((along - Along) * (along - Along)) + ((across - Across) * (across - Across)));

    /// <summary>
    /// Returns an axis's value at a pixel, as a difference from the origin the column searches take: the domain's origin, or 0
    /// with a transform, whose value is the data value.
    /// </summary>
    public static (long Origin, double Difference) AtPixel(in GeomFrame.Axis axis, double pixel)
    {
        var t = (pixel - axis.Offset) / axis.Size;
        t = axis.Descending ? 1 - t : t;
        var d = axis.Domain.Moved(axis.Domain.Lower, t);
        if (axis.Transform is not { } transform)
        {
            return (axis.Domain.Origin, d);
        }

        Span<double> one = [axis.Domain.Origin + d];
        transform.Inverse(one, one);
        return (0, one[0]);
    }

    /// <summary>Returns an axis's pixel of a value given as a difference from the origin <see cref="AtPixel"/> takes.</summary>
    public static double PixelOf(in GeomFrame.Axis axis, double difference)
    {
        var d = difference;
        if (axis.Transform is { } transform)
        {
            Span<double> one = [difference];
            transform.Forward(one, one);
            d = one[0] - axis.Domain.Origin;
        }

        var t = axis.Domain.Share(d);
        return axis.Offset + ((axis.Descending ? 1 - t : t) * axis.Size);
    }

    /// <summary>Returns an axis's pixel of a data value.</summary>
    public static double PixelOfValue(in GeomFrame.Axis axis, double value) =>
        PixelOf(axis, axis.Transform is null ? value - axis.Domain.Origin : value);

    /// <summary>Returns the data value of a row of a column on an axis.</summary>
    public static double ValueOf(in GeomFrame.Axis axis, Column column, long row) =>
        axis.Transform is null ? axis.Domain.Origin + column.DifferenceAt(row, axis.Domain.Origin) : column.DifferenceAt(row, 0);

    /// <summary>Returns an axis's pixel of a row of a column.</summary>
    public static double PixelOfRow(in GeomFrame.Axis axis, Column column, long row) =>
        PixelOf(axis, column.DifferenceAt(row, axis.Transform is null ? axis.Domain.Origin : 0));

    /// <summary>Returns the first row of [start, end) whose x, moved by a shift in data units, reaches the x axis's value at a pixel.</summary>
    private readonly long RowAt(Column x, double pixel, long start, long end, double shift = 0)
    {
        var (origin, d) = AtPixel(X, pixel);
        return x.LowerBound(d - shift, origin, new RowRange(start, end));
    }

    private static void Closer(double distance, long row, ref double best, ref long bestRow)
    {
        if (distance < best)
        {
            (best, bestRow) = (distance, row);
        }
    }

    /// <summary>Returns the pixel distance from the cursor to a bar's rectangle: x + shift ± half, from its low end to its value.</summary>
    private readonly double BarDistance(in Bar bar, long row)
    {
        var value = bar.High.DifferenceAt(row, 0);
        var bottom = bar.Low is { } low ? low.DifferenceAt(row, 0) : bar.Baseline;

        // A bar of no height draws nothing and answers nothing: a stack's side where the value is 0 (PR #360's review).
        if (double.IsNaN(value) || double.IsNaN(bottom) || value == bottom)
        {
            return double.PositiveInfinity;
        }

        var d = bar.X.DifferenceAt(row, X.Transform is null ? X.Domain.Origin : 0) + bar.Shift;
        return Box(PixelOf(X, d - bar.Half), PixelOf(X, d + bar.Half), PixelOfValue(Y, bottom), PixelOfValue(Y, value));
    }

    /// <summary>
    /// Returns a row of [start, end) whose line from its low end to its high end holds a value, or −1 (Issue #355 Decision 11):
    /// the pyramids' extremes pass the ranges whose least low end lies above the value or whose greatest high end below it, and
    /// a short range is read row by row.
    /// </summary>
    private static long Covering(
        PlotPyramid lows,
        PlotPyramid highs,
        Column low,
        Column high,
        long start,
        long end,
        double value,
        ref bool provisional
    )
    {
        if (start >= end)
        {
            return -1;
        }

        if (end - start <= ScanRows)
        {
            for (var row = start; row < end; row++)
            {
                if (low.DifferenceAt(row, 0) <= value && high.DifferenceAt(row, 0) >= value)
                {
                    return row;
                }
            }

            return -1;
        }

        if (
            !lows.TryExtremes(start, end, out var min, out _, out _, out _, ref provisional)
            || !highs.TryExtremes(start, end, out _, out _, out var max, out _, ref provisional)
            || min > value
            || max < value
        )
        {
            return -1;
        }

        var middle = start + ((end - start) / 2);
        var found = Covering(lows, highs, low, high, start, middle, value, ref provisional);
        return found >= 0 ? found : Covering(lows, highs, low, high, middle, end, value, ref provisional);
    }

    /// <summary>Returns the pixel distance from the cursor to an error bar's line and its caps, a cap half wide in pixels.</summary>
    private readonly double ErrorBarDistance(Column x, Column low, Column high, long row, double cap)
    {
        var (lowValue, highValue) = (low.DifferenceAt(row, 0), high.DifferenceAt(row, 0));
        if (double.IsNaN(lowValue) || double.IsNaN(highValue))
        {
            return double.PositiveInfinity;
        }

        var along = PixelOfRow(X, x, row);
        var (a, b) = (PixelOfValue(Y, lowValue), PixelOfValue(Y, highValue));
        var line = Box(along, along, a, b);
        return cap > 0 ? Math.Min(line, Math.Min(Box(along - cap, along + cap, a, a), Box(along - cap, along + cap, b, b))) : line;
    }

    /// <summary>Returns how far the cursor lies from a column of pixels [column, column + 1) along: 0 inside it.</summary>
    private readonly double ColumnGap(double column) =>
        Along < column ? column - Along
        : Along > column + 1 ? Along - column - 1
        : 0;

    /// <summary>
    /// Returns the row whose x is nearest the cursor's, skipping rows whose y is NaN (§10: "NaN の欠けを飛ばす"), or −1. The
    /// rows around the cursor's x are found by the column's search; a NaN is passed through the pyramid's search for numbers.
    /// </summary>
    private readonly long NearestInX(PlotPyramid pyramid, Column x, Column y, long start, long end, double shift, ref bool provisional)
    {
        var (origin, d) = AtPixel(X, Along);
        var after = x.LowerBound(d - shift, origin, new RowRange(start, end));
        var before = after - 1;
        if (after < end)
        {
            after = pyramid.FindNumber(after, end, fromEnd: false, ref provisional);
        }

        if (before >= start)
        {
            before = pyramid.FindNumber(start, before + 1, fromEnd: true, ref provisional);
        }

        var (hasAfter, hasBefore) = (after >= start && after < end, before >= start && before < end);
        if (!hasAfter || !hasBefore)
        {
            return hasAfter ? after
                : hasBefore ? before
                : -1;
        }

        var cursor = Along;
        var o = X.Transform is null ? X.Domain.Origin : 0;
        var (afterPixel, beforePixel) = (PixelOf(X, x.DifferenceAt(after, o) + shift), PixelOf(X, x.DifferenceAt(before, o) + shift));
        return Math.Abs(afterPixel - cursor) < Math.Abs(beforePixel - cursor) ? after : before;
    }

    /// <summary>
    /// Gets the pixels across that hold every value of a range from its extremes, or false when none of them maps. An extreme
    /// that does not map, as a value of 0 or less on a log scale, leaves the rest anywhere on its side: a transform increases,
    /// so the box goes on without end there, and still ends at the other extreme.
    /// </summary>
    private readonly bool TryAcross(double min, double max, out double low, out double high)
    {
        (low, high) = (PixelOfValue(Y, min), PixelOfValue(Y, max));
        if (double.IsNaN(low) && double.IsNaN(high) && Y.Transform is LogTransform)
        {
            return false;
        }

        var below = Y.Descending ? double.PositiveInfinity : double.NegativeInfinity;
        (low, high) = (double.IsNaN(low) ? below : low, double.IsNaN(high) ? -below : high);
        return true;
    }

    /// <summary>
    /// Finds the point of [start, end) nearest the cursor, closer than <paramref name="best"/> (design §6.3: the buckets of the
    /// pyramid that hold the cursor's y are descended). A range whose extremes on the screen, with the column's gap along,
    /// cannot come closer by more than half a pixel is skipped, so the point found is within half a pixel of the nearest; a
    /// short range is read row by row.
    /// </summary>
    private readonly void Nearest(
        PlotPyramid pyramid,
        Column x,
        Column y,
        long start,
        long end,
        double gap,
        ref double best,
        ref long bestRow,
        ref bool provisional
    )
    {
        if (
            start >= end
            || gap >= best
            || !pyramid.TryExtremes(start, end, out var min, out var minRow, out var max, out var maxRow, ref provisional)
        )
        {
            return;
        }

        // The range's box on the screen: its x from its first and last rows (the x does not decrease), its y from its
        // extremes. A box that cannot come nearer than the best by more than the tolerance is skipped.
        var (x0, x1) = (PixelOfRow(X, x, start), PixelOfRow(X, x, end - 1));
        var (left, right) = (Math.Min(x0, x1), Math.Max(x0, x1));
        if (!TryAcross(min, max, out var p0, out var p1))
        {
            return;
        }

        var (low, high) = (Math.Min(p0, p1), Math.Max(p0, p1));
        var inside =
            Along < left ? left - Along
            : Along > right ? Along - right
            : 0;
        var along = Math.Max(gap, inside);
        var across =
            Across < low ? low - Across
            : Across > high ? Across - high
            : 0;

        // Until a point is found, the radius bounds the search as it is: a point just inside it is still an answer.
        var bound = bestRow >= 0 ? best - Tolerance : best;
        if (Math.Sqrt((along * along) + (across * across)) >= bound)
        {
            return;
        }

        // A box whose diagonal is within the tolerance: its extremes stand for its points, as near as the tolerance.
        if (((right - left) * (right - left)) + ((high - low) * (high - low)) <= Tolerance * Tolerance)
        {
            foreach (var row in (ReadOnlySpan<long>)[minRow, maxRow])
            {
                var distance = Distance(PixelOfRow(X, x, row), PixelOfValue(Y, y.DifferenceAt(row, 0)));
                if (distance < best)
                {
                    (best, bestRow) = (distance, row);
                }
            }

            return;
        }

        if (end - start <= ScanRows)
        {
            for (var row = start; row < end; row++)
            {
                var value = y.DifferenceAt(row, 0);
                if (double.IsNaN(value))
                {
                    continue;
                }

                var distance = Distance(PixelOfRow(X, x, row), PixelOfValue(Y, value));
                if (distance < best)
                {
                    (best, bestRow) = (distance, row);
                }
            }

            return;
        }

        var middle = start + ((end - start) / 2);
        Nearest(pyramid, x, y, start, middle, gap, ref best, ref bestRow, ref provisional);
        Nearest(pyramid, x, y, middle, end, gap, ref best, ref bestRow, ref provisional);
    }

    /// <summary>
    /// Finds the segment between neighboring rows of [first, last] nearest the cursor, closer than <paramref name="best"/>, and
    /// its nearer end (Issue #840 Decision 17). As <see cref="Nearest"/>, a range whose box on the screen, which holds its
    /// segments, cannot come closer by more than half a pixel is skipped, so the line found is within half a pixel of the
    /// nearest; two halves share their middle row, whose segments go to one each.
    /// </summary>
    private readonly void NearestSegment(
        PlotPyramid pyramid,
        Column x,
        Column y,
        long first,
        long last,
        StepMode? step,
        ref double best,
        ref long bestRow,
        ref bool provisional
    )
    {
        if (first >= last || !pyramid.TryExtremes(first, last + 1, out var min, out var minRow, out var max, out var maxRow, ref provisional))
        {
            return;
        }

        if (!TryAcross(min, max, out var p0, out var p1))
        {
            return;
        }

        var (x0, x1) = (PixelOfRow(X, x, first), PixelOfRow(X, x, last));
        if (Box(x0, x1, p0, p1) >= (bestRow >= 0 ? best - Tolerance : best))
        {
            return;
        }

        if (last - first > ScanRows)
        {
            // A box whose diagonal is within the tolerance: its extremes stand for its line, as near as the tolerance.
            if (((x1 - x0) * (x1 - x0)) + ((p1 - p0) * (p1 - p0)) <= Tolerance * Tolerance)
            {
                Closer(Distance(PixelOfRow(X, x, minRow), p0), minRow, ref best, ref bestRow);
                Closer(Distance(PixelOfRow(X, x, maxRow), p1), maxRow, ref best, ref bestRow);
                return;
            }

            var half = first + ((last - first) / 2);
            NearestSegment(pyramid, x, y, first, half, step, ref best, ref bestRow, ref provisional);
            NearestSegment(pyramid, x, y, half, last, step, ref best, ref bestRow, ref provisional);
            return;
        }

        var origin = X.Transform is null ? X.Domain.Origin : 0;
        var fromX = x.DifferenceAt(first, origin);
        var from = (Along: PixelOf(X, fromX), Across: PixelOfValue(Y, y.DifferenceAt(first, 0)));
        for (var row = first + 1; row <= last; row++)
        {
            var toX = x.DifferenceAt(row, origin);
            var to = (Along: PixelOf(X, toX), Across: PixelOfValue(Y, y.DifferenceAt(row, 0)));
            if (double.IsFinite(from.Along) && double.IsFinite(from.Across) && double.IsFinite(to.Along) && double.IsFinite(to.Across))
            {
                // A step turns in the middle of the two x in data units, as it is drawn.
                var middle = step == StepMode.Middle ? PixelOf(X, (fromX + toX) / 2) : 0;
                var distance = SegmentDistance(from, to, middle, step);
                if (distance < best)
                {
                    (best, bestRow) = (distance, Nearer(from, to) ? row : row - 1);
                }
            }

            (from, fromX) = (to, toX);
        }
    }

    /// <summary>Returns whether the second of a segment's two ends lies nearer the cursor: of ends as near, the first does.</summary>
    public readonly bool Nearer((double Along, double Across) first, (double Along, double Across) second) =>
        Distance(second.Along, second.Across) < Distance(first.Along, first.Across);
}

/// <summary>A bar series' columns and placing for a hit test (row I2c): its x, its low end or none, its value, and its span.</summary>
internal readonly record struct Bar(Column X, Column? Low, Column High, double Baseline, double Shift, double Half);

/// <summary>A gather of rows by key (row I2a): a split's categories, a facet's panels; it takes a gathered row back.</summary>
internal interface ISourceRows
{
    /// <summary>Gets the number of rows the gather read from: a set of source rows has a bit for each.</summary>
    long SourceCount { get; }

    /// <summary>Returns the row a key's gathered row was gathered from.</summary>
    /// <param name="key">The key: a category, a panel's.</param>
    /// <param name="gathered">The row among the key's gathered rows.</param>
    /// <returns>The row it was gathered from, or −1 past the key's rows.</returns>
    long SourceRow(int key, long gathered);

    /// <summary>
    /// Sets the bits of the rows many of a key's gathered rows were gathered from, in one pass over the chunks that hold them
    /// (row R3c): a selection's rows of a split's or a facet's part. The gathered rows are never listed one by one, so the
    /// memory is the bits' alone (PR #549's review).
    /// </summary>
    /// <param name="key">The key: a category, a panel's.</param>
    /// <param name="gathered">The runs of the key's gathered rows, each [start, end), in increasing order and apart.</param>
    /// <param name="bits">A bit a source row, over <see cref="SourceCount"/> rows: the rows found are set.</param>
    void MarkSourceRows(int key, IEnumerable<(long Start, long End)> gathered, ulong[] bits);
}
