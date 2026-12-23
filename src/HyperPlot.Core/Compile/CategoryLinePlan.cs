using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// The cells of a line or a step over categories (design §5.5.3 "カテゴリの x の line と step", row R3e1): the workers'
/// pass over the Y column, then pyramids over the cells' rows, least y, and greatest y, so that bands under a pixel join a
/// pixel column at a time. Made in steps in a frame that does not wait (row W1b1).
/// </summary>
internal sealed class CategoryPath(CategoryCells cells)
{
    private Column<double>? _rowsColumn;
    private Column<double>? _minColumn;
    private Column<double>? _maxColumn;
    private bool _started;

    /// <summary>Gets the pass's cells.</summary>
    public CategoryCells Cells => cells;

    /// <summary>Gets the pyramid over whether each cell has a row: its first row, or NaN. Null when there is no category.</summary>
    public MinMaxPyramid<double>? RowsPyramid { get; private set; }

    /// <summary>Gets the pyramid over the cells' least y, or null when there is no category.</summary>
    public MinMaxPyramid<double>? MinPyramid { get; private set; }

    /// <summary>Gets the pyramid over the cells' greatest y, or null when there is no category.</summary>
    public MinMaxPyramid<double>? MaxPyramid { get; private set; }

    /// <summary>
    /// Moves on as far as the workers have: the pass, then the pyramids over its result, waited for when the indexes wait.
    /// Returns whether all are done; a failure is thrown as it was.
    /// </summary>
    public bool Advance(LayerIndexes indexes)
    {
        if (!_started)
        {
            if (!indexes.Done(cells.Completion))
            {
                return false;
            }

            if (cells.FirstRow.Length > 0)
            {
                var rows = new double[cells.FirstRow.Length];
                for (var c = 0; c < rows.Length; c++)
                {
                    rows[c] = cells.FirstRow[c] < 0 ? double.NaN : cells.FirstRow[c];
                }

                (_rowsColumn, _minColumn, _maxColumn) = (Column.Wrap(rows), Column.Wrap(cells.Min), Column.Wrap(cells.Max));
                RowsPyramid = indexes.Pool.BuildPyramid(_rowsColumn);
                MinPyramid = indexes.Pool.BuildPyramid(_minColumn);
                MaxPyramid = indexes.Pool.BuildPyramid(_maxColumn);
            }

            _started = true;
        }

        if (RowsPyramid is null)
        {
            return true;
        }

        var rowsDone = indexes.Complete(RowsPyramid);
        var minDone = indexes.Complete(MinPyramid!);
        return indexes.Complete(MaxPyramid!) && rowsDone && minDone;
    }

    /// <summary>Frees the pyramids and their columns.</summary>
    public void Free()
    {
        RowsPyramid?.Dispose();
        MinPyramid?.Dispose();
        MaxPyramid?.Dispose();
        _rowsColumn?.Dispose();
        _minColumn?.Dispose();
        _maxColumn?.Dispose();
        (RowsPyramid, MinPyramid, MaxPyramid, _rowsColumn, _minColumn, _maxColumn) = (null, null, null, null, null, null);
    }

    /// <summary>
    /// Returns the first (or the last) category of [start, end) that has a row, or −1 (none, or not known while a pyramid is
    /// built, which a frame that waits never sees).
    /// </summary>
    public long FindCell(long start, long end, bool fromEnd)
    {
        if (RowsPyramid is null || start >= end)
        {
            return -1;
        }

        var provisional = false;
        var found = RowsPyramid.FindNumber(start, end, fromEnd, ref provisional);
        return found >= 0 ? found : -1;
    }

    /// <summary>
    /// Steps a layer's paths (row W1b1): the drawn one stays until the one of the Y column's current version is done.
    /// Returns the layer's readiness.
    /// </summary>
    public static LayerReadiness Step(
        ref CategoryPath? done,
        ref CategoryPath? making,
        Column y,
        CategoricalColumn categories,
        RowRange rows,
        LayerIndexes indexes
    )
    {
        var version = y.Version;
        if (done is not null && done.Cells.Version == version)
        {
            return LayerReadiness.Ready;
        }

        if (making is null || making.Cells.Version != version)
        {
            making?.Free();
            making = null;
            making = new CategoryPath(y.StartCategoryCells(categories, indexes.Pool, rows));
        }

        if (!making.Advance(indexes))
        {
            return done is null ? LayerReadiness.Pending : LayerReadiness.Previous;
        }

        done?.Free();
        (done, making) = (making, null);
        return LayerReadiness.Ready;
    }
}

/// <summary>
/// A line or a step over a categorical x (design §5.5.3 "カテゴリの x の line と step", row R3e1, Issue #504 Decisions 9
/// and 10): its points joined in the order of the categories' numbers, the rows of one category in row order, each at the
/// middle of its category's band. The rows are not sorted: the workers keep each category's first, last, least, and
/// greatest row (the M4 tuple), and the frame draws at most four points a category, bounded by the categories in view, and
/// by the pixel columns when bands are under a pixel. As in M4 (design §5.5.1), a NaN first or last y is not drawn and
/// breaks the line there, and a category whose rows are all NaN breaks it too.
/// </summary>
internal sealed class CategoryLinePlan : LayerPlan
{
    // The path drawn, and the one of a newer version of the Y column that the workers make meanwhile (row W1b1).
    private CategoryPath? _done;
    private CategoryPath? _making;

    // The points the last recording drew, kept for the hit test (design §6.3, Issue #800 Decision 3).
    private Drawn[] _drawn = [];
    private int _drawnCount;

    public CategoryLinePlan(LineLayerSpec spec, RowRange rows)
        : base(spec, rows) => SetColumns(spec.X.Column, spec.Y.Column);

    public CategoryLinePlan(StepLayerSpec spec, RowRange rows)
        : base(spec, rows) => SetColumns(spec.X.Column, spec.Y.Column);

    /// <summary>Gets the cells drawn, or null before the workers' first pass ends. Tests only.</summary>
    internal CategoryCells? Cells => _done?.Cells;

    private CategoricalColumn Categories => (CategoricalColumn)Columns[0];

    private StrokeSpec Style => Spec is StepLayerSpec step ? step.Style : ((LineLayerSpec)Spec).Style;

    public override LayerReadiness Poll(LayerIndexes indexes) => CategoryPath.Step(ref _done, ref _making, Columns[1], Categories, Rows, indexes);

    internal override Color HitColor(int series) => Stroke(Style).Color;

    /// <summary>
    /// Answers from the points the last recording drew (design §6.3 "カテゴリの x の line・step", Issue #800 Decision 3): in
    /// <see cref="Interaction.HitMode.X"/> the point nearest the cursor's x, the one nearest its y among those as near in x;
    /// in <see cref="Interaction.HitMode.XY"/> the point nearest the cursor within the radius. At most four points a category
    /// in view, or a pixel column when bands are under a pixel. A layer that answers with its nearest hit alone measures to the
    /// line drawn between those points (<see cref="HitLine"/>). The statistics of a range sum no categorical line, as they
    /// sum no rule or text (Issue #800 Decision 6).
    /// </summary>
    internal override void Hit(ref HitScan scan)
    {
        if (scan.Summing || _drawnCount == 0)
        {
            return;
        }

        if (scan.NearestOnly)
        {
            HitLine(ref scan);
            return;
        }

        var xMode = scan.Mode == Interaction.HitMode.X;
        var (best, bestAcross, index) = (xMode ? double.PositiveInfinity : scan.Radius, double.PositiveInfinity, -1);
        for (var i = 0; i < _drawnCount; i++)
        {
            var (dx, dy) = (Math.Abs(_drawn[i].Along - scan.Along), Math.Abs(_drawn[i].Across - scan.Across));
            if (xMode)
            {
                if (dx < best || (dx == best && dy < bestAcross))
                {
                    (best, bestAcross, index) = (dx, dy, i);
                }
            }
            else
            {
                var distance = Math.Sqrt((dx * dx) + (dy * dy));
                if (distance < best)
                {
                    (best, index) = (distance, i);
                }
            }
        }

        if (index >= 0)
        {
            var point = _drawn[index];
            scan.Add(0, point.Row, point.Code, point.Y, scan.Distance(point.Along, point.Across), derived: false, provisional: false);
        }
    }

    /// <summary>
    /// Answers with the line drawn nearest the cursor within the radius: the segments, or a step's treads and risers, between
    /// the points the last recording joined, and the nearer end of the segment found (design §6.5, Issue #840 Decision 17).
    /// </summary>
    private void HitLine(ref HitScan scan)
    {
        StepMode? step = Spec is StepLayerSpec { Mode: var mode } ? mode : null;
        var (best, index) = ((double)scan.Radius, -1);
        for (var i = 1; i < _drawnCount; i++)
        {
            var from = (_drawn[i - 1].Along, _drawn[i - 1].Across);
            var to = (_drawn[i].Along, _drawn[i].Across);
            if (!_drawn[i].Joined || !double.IsFinite(from.Across) || !double.IsFinite(to.Across))
            {
                continue;
            }

            var distance = scan.SegmentDistance(from, to, (from.Along + to.Along) / 2, step);
            if (distance < best)
            {
                (best, index) = (distance, scan.Nearer(from, to) ? i : i - 1);
            }
        }

        if (index >= 0)
        {
            var point = _drawn[index];
            scan.Add(0, point.Row, point.Code, point.Y, best, derived: false, provisional: false);
        }
    }

    /// <summary>
    /// Returns where a hover marks a hit: the middle of its category's band, or the middle of the pixel column the band starts
    /// in when bands are under a pixel, as the recording draws the point.
    /// </summary>
    internal override double HitAlong(in GeomFrame.Axis x, in Interaction.SeriesHit hit)
    {
        if (x.Band is not { } band)
        {
            return double.NaN;
        }

        var (a, b) = CategoryHits.Line(x);
        return CategoryHits.Wide(a, band) ? BandAlong(x, (int)hit.X) : Math.Floor((a * band.Position((int)hit.X)) + b) + 0.5;
    }

    /// <summary>Gets the rows as a selection reads them (design §6.4): each at the middle of its category's band.</summary>
    internal override SelectionShape? Shape => new(ShapeKind.Point, Columns[0], null, Columns[1], Rows, Sorted: false);

    public override void AddRanges(RangeSink sink, bool ofX, DataTable data)
    {
        // x is the band's: its domain comes from the categories (design §4.2).
        if (ofX)
        {
            return;
        }

        var y = Spec is StepLayerSpec step ? step.Y : ((LineLayerSpec)Spec).Y;
        AddColumn(sink, y.Column, data.GetName(y.Index));
    }

    public override void Record(RecordContext context)
    {
        _drawnCount = 0;
        if (_done is not { } path || context.X.Band is not { Count: > 0 } band)
        {
            return;
        }

        var cells = path.Cells;
        var origin = context.XOrigin;

        // A band's pixels are linear in its position: pixel(j) = a · j + b.
        var b = context.PixelX(0 - origin);
        var a = context.PixelX(1 - origin) - b;
        var axis = context.X;
        var wide = Math.Abs(a * band.Width) >= 1;

        // The categories drawn, by number: those in view, or those whose band starts in one of the panel's pixel columns.
        var (first, last) = wide ? band.Visible(a, b, axis.Offset, axis.Size) : Starting(a, b, axis, band);
        var line = context.Points(8 * ((wide ? Math.Max(last - first + 1, 0) : axis.Size) + 2));

        // A row is drawn once: a series of few rows keeps no more points than it has (row R3g).
        var kept = (int)Math.Min(line.Length, Rows.EndIn(Columns[1].Length) - Rows.Start);
        if (_drawn.Length < kept)
        {
            _drawn = new Drawn[kept];
        }

        var count = 0;
        var broken = false;
        if (first <= last)
        {
            // The categories next to the drawn ones, out of view, carry the line to the panel's edges, as M4's points outside
            // the range do (design §5.5.1).
            var before = path.FindCell(0, first, fromEnd: true);
            if (before >= 0)
            {
                Cell(context, cells, before, Middle(a, b, band, before), line, ref count, ref broken);
            }

            if (wide)
            {
                for (var category = first; category <= last; category++)
                {
                    if (cells.FirstRow[category] >= 0)
                    {
                        Cell(context, cells, category, Middle(a, b, band, category), line, ref count, ref broken);
                    }
                }
            }
            else
            {
                PixelColumns(context, path, a, b, band, line, ref count, ref broken);
            }

            var after = path.FindCell(last + 1, band.Count, fromEnd: false);
            if (after >= 0)
            {
                Cell(context, cells, after, Middle(a, b, band, after), line, ref count, ref broken);
            }
        }

        var style = Stroke(Style);
        if (Spec is StepLayerSpec step)
        {
            var turned = Turn(context, step.Mode, line[..count]);
            KeepLine(turned, style, context.Flipped);
            context.DrawPolyline(turned, style);
            return;
        }

        KeepLine(line[..count], style, context.Flipped);
        context.DrawPolyline(line[..count], style);
    }

    public override void Release()
    {
        _drawnCount = 0;
        _done?.Free();
        _making?.Free();
        (_done, _making) = (null, null);
    }

    /// <summary>Returns the pixel along the middle of a category's band.</summary>
    private double Middle(double a, double b, in BandAxis band, long category)
    {
        var j = band.Position((int)category);
        var (from, to) = Place((a * j) + b, (a * (j + band.Width)) + b);
        return (from + to) / 2;
    }

    /// <summary>
    /// Returns the least and the greatest category whose band starts in one of the axis's pixel columns, as bands under a pixel
    /// join them (design §5.5.3, row G7b); First is past Last when none does.
    /// </summary>
    private static (int First, int Last) Starting(double a, double b, in GeomFrame.Axis axis, in BandAxis band)
    {
        var (left, right) = (CategoryHits.InColumn(axis.Offset, a, b, band), CategoryHits.InColumn(axis.Offset + axis.Size - 1, a, b, band));
        var (low, high) = a > 0 ? (left.From, right.To) : (right.From, left.To);
        if (low > high)
        {
            return (0, -1);
        }

        return band.Reverse ? ((int)(band.Count - 1 - high), (int)(band.Count - 1 - low)) : ((int)low, (int)high);
    }

    /// <summary>
    /// Writes the pixel columns' points when bands are under a pixel (design §5.5.3): for each column, in the order of the
    /// categories' numbers, the first row of its first category that has a row, the least and the greatest y of its
    /// categories from the pyramids' levels, and the last row of its last category, in the order of the categories' numbers
    /// and then the rows. The column's points stand at its middle, as the other geoms over categories draw such a column.
    /// </summary>
    private void PixelColumns(
        RecordContext context,
        CategoryPath path,
        double a,
        double b,
        in BandAxis band,
        Span<Vector2> line,
        ref int count,
        ref bool broken
    )
    {
        var cells = path.Cells;
        var axis = context.X;

        // Columns in the order that takes the categories' numbers up.
        var up = (a > 0) != band.Reverse;
        for (var c = 0; c < axis.Size; c++)
        {
            var column = axis.Offset + (up ? c : axis.Size - 1 - c);
            var (from, to) = CategoryHits.InColumn(column, a, b, band);
            if (from > to)
            {
                continue;
            }

            var start = CategoryHits.FirstCategory(from, to, band);
            var end = start + (to - from + 1);
            var firstCell = path.FindCell(start, end, fromEnd: false);
            if (firstCell < 0)
            {
                continue;
            }

            var lastCell = path.FindCell(start, end, fromEnd: true);
            path.MinPyramid!.Query(start, end, wantCount: false, out var low);
            path.MaxPyramid!.Query(start, end, wantCount: false, out var high);
            var (minCell, maxCell) = (low.Found ? low.MinIndex : -1, high.Found ? high.MaxIndex : -1);
            Four(
                context,
                column + 0.5,
                new Entry(firstCell, cells.FirstRow[firstCell], cells.First[firstCell]),
                minCell < 0 ? Entry.None : new Entry(minCell, cells.MinRow[minCell], cells.Min[minCell]),
                maxCell < 0 ? Entry.None : new Entry(maxCell, cells.MaxRow[maxCell], cells.Max[maxCell]),
                new Entry(lastCell, cells.LastRow[lastCell], cells.Last[lastCell]),
                line,
                ref count,
                ref broken
            );
        }
    }

    /// <summary>Writes one category's points at a pixel along.</summary>
    private void Cell(RecordContext context, CategoryCells cells, long c, double along, Span<Vector2> line, ref int count, ref bool broken) =>
        Four(
            context,
            along,
            new Entry(c, cells.FirstRow[c], cells.First[c]),
            new Entry(c, cells.MinRow[c], cells.Min[c]),
            new Entry(c, cells.MaxRow[c], cells.Max[c]),
            new Entry(c, cells.LastRow[c], cells.Last[c]),
            line,
            ref count,
            ref broken
        );

    /// <summary>
    /// Writes up to four points at a pixel along, in the order of their categories and then their rows, a row once (design
    /// §5.5.1 "出力"): a NaN y is not written and breaks the line before the next point written (M4's <c>Break</c>).
    /// </summary>
    private void Four(RecordContext context, double along, Entry e0, Entry e1, Entry e2, Entry e3, Span<Vector2> line, ref int count, ref bool broken)
    {
        Span<Entry> entries = [e0, e1, e2, e3];
        for (var i = 1; i < entries.Length; i++)
        {
            for (var j = i; j > 0 && entries[j].Before(entries[j - 1]); j--)
            {
                (entries[j], entries[j - 1]) = (entries[j - 1], entries[j]);
            }
        }

        var x = (float)along;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Row < 0 || (i > 0 && entry.Row == entries[i - 1].Row && entry.Cell == entries[i - 1].Cell))
            {
                continue;
            }

            if (double.IsNaN(entry.Y))
            {
                broken = true;
                continue;
            }

            if (broken && count > 0)
            {
                line[count++] = new Vector2(float.NaN);
            }

            var joined = _drawnCount > 0 && !broken;
            broken = false;
            var across = context.PixelY(entry.Y - context.YOrigin);
            line[count++] = new Vector2(x, (float)across);
            _drawn[_drawnCount++] = new Drawn(along, across, entry.Row, entry.Cell, entry.Y, joined);
        }
    }

    /// <summary>
    /// Returns a step's polyline through the points (design §5.5.3): a turn from each point to the next, across then up, up
    /// then across, or across to the middle, and none across a break.
    /// </summary>
    private static Span<Vector2> Turn(RecordContext context, StepMode mode, ReadOnlySpan<Vector2> points)
    {
        // The turns go into a buffer of their own: the points' buffer is the context's point buffer, which this one is not.
        var buffer = context.StepPoints((3 * points.Length) + 1);
        var count = 0;
        for (var i = 0; i < points.Length; i++)
        {
            var (here, previous) = (points[i], i > 0 ? points[i - 1] : new Vector2(float.NaN));
            if (!float.IsNaN(here.X) && !float.IsNaN(previous.X))
            {
                switch (mode)
                {
                    case StepMode.After:
                        buffer[count++] = new Vector2(here.X, previous.Y);
                        break;
                    case StepMode.Before:
                        buffer[count++] = new Vector2(previous.X, here.Y);
                        break;
                    default:
                        var middle = (previous.X + here.X) / 2;
                        buffer[count++] = new Vector2(middle, previous.Y);
                        buffer[count++] = new Vector2(middle, here.Y);
                        break;
                }
            }

            buffer[count++] = here;
        }

        return buffer[..count];
    }

    /// <summary>A point drawn: its pixels along and across, its row, its category, its y, and whether the line joins it to the point before.</summary>
    private readonly record struct Drawn(double Along, double Across, long Row, long Code, double Y, bool Joined);

    /// <summary>A point of a category: its category, its row (−1 for none), and its y.</summary>
    private readonly record struct Entry(long Cell, long Row, double Y)
    {
        /// <summary>Gets the entry of no point.</summary>
        public static Entry None => new(-1, -1, double.NaN);

        /// <summary>Returns whether this point comes before another: by category, then row; none last.</summary>
        public bool Before(in Entry other) => Row >= 0 && (other.Row < 0 || Cell < other.Cell || (Cell == other.Cell && Row < other.Row));
    }
}
