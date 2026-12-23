using HyperPlot.Interaction;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// A series of a layer that draws an element a row and has too few for an index, but may paint more pixels than a frame has
/// time for (design §5.5.3 "塗る画素と記録の時間", row R3e5). The geom's own plan draws the elements, the same picture as ever;
/// the frame's budget counts what they paint before, and draws the layer as a density when that takes too long, or thins it
/// on a polar panel.
/// </summary>
internal sealed class FewElementPlan : ElementPlan
{
    private readonly LayerPlan _inner;
    private ElementIndexInput _input;
    private ElementRows? _rows;

    /// <summary>Initializes a new instance of the <see cref="FewElementPlan"/> class.</summary>
    /// <param name="spec">The layer.</param>
    /// <param name="build">The making of the plan.</param>
    /// <param name="rows">The series' rows.</param>
    /// <param name="inner">The geom's plan of the same rows.</param>
    public FewElementPlan(LayerSpec spec, PlanBuild build, RowRange rows, LayerPlan inner)
        : base(spec, build, rows, hasIndex: false) => _inner = inner;

    /// <summary>Gets the plan that draws the elements.</summary>
    public LayerPlan Elements => _inner;

    /// <inheritdoc />
    public override bool RecordedProvisional => _inner.RecordedProvisional || Panel.IsProvisional;

    /// <inheritdoc />
    internal override bool IsReady => _rows is not null;

    /// <inheritdoc />
    internal override bool ReadsColumns => true;

    /// <inheritdoc />
    internal override int HitWidth => _inner.HitWidth;

    /// <inheritdoc />
    internal override SelectionShape? Shape => _inner.Shape;

    /// <inheritdoc />
    public override void AddRanges(RangeSink sink, bool ofX, DataTable data) => _inner.AddRanges(sink, ofX, data);

    /// <inheritdoc />
    public override LayerReadiness Poll(LayerIndexes indexes)
    {
        Waits = indexes.Waits;
        var readiness = _inner.Poll(indexes);

        // The places of the elements, the categories' numbers or a range of x that the workers read, are asked for beside
        // what the geom's plan waits for. Until they are known the layer cannot be counted, and what is not counted is not
        // drawn: it may take any time. After that it is counted by the places it had.
        var isPlaced = TryInput(indexes, out var input);
        if (isPlaced && (_rows is null || input != _input))
        {
            (_input, _rows) = (input, new ElementRows(input));
        }

        return _rows is null ? LayerReadiness.Pending
            : isPlaced ? readiness
            : LayerIndexes.Join(readiness, LayerReadiness.Previous);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The rows are those of the frame: the columns of a table that grows are longer when a worker reads them (design §4.8
    /// "伸びる表").
    /// </remarks>
    public override ElementPart PartOf(double scale)
    {
        var version = 0L;
        foreach (var column in Columns)
        {
            version += column.Version;
        }

        var length = Columns[0].Length;
        var rows = new RowRange(Math.Min(Rows.Start, length), Rows.EndIn(length));
        return new(Form, Band is not null, _input with { Rows = rows }, null, default, StrokeOf(Spec) * scale, CapOf(Spec, scale), version);
    }

    /// <inheritdoc />
    internal override bool TryTally(RecordContext context, in ElementPart part, in PictureView view, out ElementTally tally)
    {
        var (first, end) = InView(context, part.Input.Rows);
        if (end - first > MaxElements)
        {
            tally = default;
            return false;
        }

        tally = _rows!.Tally(part, view, context.Polar ? context.PolarMap : null, first, end);
        return true;
    }

    /// <inheritdoc />
    internal override (ScaleRange X, ScaleRange Y) ExtentFrom(long originX, long originY)
    {
        var rows = PartOf(1).Input.Rows;
        return _rows is not null ? _rows.Extent(originX, originY, rows.Start, rows.End) : (ScaleRange.None, ScaleRange.None);
    }

    /// <inheritdoc />
    private protected override void RecordElements(RecordContext context)
    {
        if (!Panel.ShowsElements)
        {
            return;
        }

        (_inner.SeriesColor, _inner.SeriesShape, _inner.Index, _inner.DodgeSlot) = (SeriesColor, SeriesShape, Index, DodgeSlot);
        (_inner.Colors, _inner.Sizes, _inner.Shapes) = (Colors, Sizes, Shapes);
        _inner.Every = Panel.Every;
        _inner.Record(context);
    }

    /// <inheritdoc />
    private protected override void HitElements(ref HitScan scan) => _inner.Hit(ref scan);

    /// <inheritdoc />
    internal override Color HitColor(int series) => Panel.ShowsElements ? _inner.HitColor(series) : base.HitColor(series);

    /// <inheritdoc />
    internal override double HitAlong(in GeomFrame.Axis x, in SeriesHit hit) => hit.Row >= 0 ? _inner.HitAlong(x, hit) : base.HitAlong(x, hit);

    /// <inheritdoc />
    public override void Release()
    {
        Panel.Release();
        _inner.Release();
    }

    /// <inheritdoc />
    protected override void OnSpecChanged(LayerSpec before, LayerSpec after) => _inner.Take(after);

    // The rows that the geom's plan reads: over a sorted numeric x, those in the view.
    private (long First, long End) InView(RecordContext context, RowRange rows)
    {
        if (Band is not null || Spec is RectLayerSpec or SegmentLayerSpec)
        {
            return (rows.Start, rows.End);
        }

        var atY = Form == ElementForm.RuleAtY;
        ReadOnlySpan<double> boundaries = atY ? context.YBoundaries() : context.Boundaries;
        var origin = atY ? context.YOrigin : context.XOrigin;
        var half = Spec is BarLayerSpec ? _input.X1.Offset : 0;
        return (Columns[0].LowerBound(boundaries[0] - half, origin, rows), Columns[0].LowerBound(boundaries[^1] + half, origin, rows));
    }
}
