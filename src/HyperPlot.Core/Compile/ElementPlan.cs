using HyperPlot.Interaction;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// A series of a layer that draws an element a row and that the frame's budget may draw as a density (design §5.5.3 "行 R3e3
/// の大きなデータの道", "塗る画素と記録の時間"): the series of many elements, found through an index
/// (<see cref="IndexedElementPlan"/>), and that of at most <see cref="LayerPlan.MaxElements"/>
/// (<see cref="FewElementPlan"/>). They share what the elements are, the panel's choice, and the answers of a density.
/// </summary>
internal abstract class ElementPlan : LayerPlan
{
    private readonly PlotWorkerPool _pool;
    private readonly IScale? _xTransform;
    private readonly IScale? _yTransform;
    private readonly BandAxis? _band;
    private readonly ElementForm _form;
    private readonly ElementPanel _panel;
    private readonly int _number;

    // The density's pixel that the last hit answered with: over categories its x alone does not tell the pixel again.
    private (double X, double Y, double Along) _last = (double.NaN, double.NaN, double.NaN);

    private protected ElementPlan(LayerSpec spec, PlanBuild build, RowRange rows, bool hasIndex)
        : base(spec, rows)
    {
        SetColumns(AndColors(ColumnsOf(spec)));
        (_pool, _xTransform, _yTransform) = (build.Pool, build.XTransform, build.YTransform);
        _band =
            CategoricalX(spec) is { } categories && build.XScale is BandScaleSpec band
                ? new BandAxis(categories.CategoryCount, band.PaddingInner, band.Reverse)
                : null;
        _form = spec switch
        {
            RectLayerSpec or BarLayerSpec => ElementForm.Rect,
            RuleLayerSpec rule => rule.X.IsDefault ? ElementForm.RuleAtY : ElementForm.RuleAtX,
            _ => ElementForm.Line,
        };
        _panel = build.Indexing.EnterElements(build, build.Layer, hasIndex);
        _number = _panel.Add(this);
    }

    /// <summary>Gets what the layer asks to be drawn as.</summary>
    public ElementDraw Draw => DrawOf(Spec);

    /// <summary>Gets the series' color, set by its recording.</summary>
    public Color PartColor { get; private set; }

    /// <summary>Gets the scale that colors the elements by their values, or <see langword="null"/> for the series' own color.</summary>
    public ColorScale? NumberColors => ElementColors is null ? null : Colors;

    /// <inheritdoc />
    internal override bool Scans => true;

    /// <inheritdoc />
    internal override bool HasDrawing => _panel.HasDrawing;

    /// <inheritdoc />
    internal override BudgetLayer? Choice => _panel.Layer;

    /// <summary>Gets a value indicating whether the series can be drawn as a picture of every element of it, and counted: its index, or its columns, are there.</summary>
    internal abstract bool IsReady { get; }

    /// <summary>
    /// Gets a value indicating whether the series has no index: its recording and its pictures read every element from the
    /// columns. All series of a layer are alike in it.
    /// </summary>
    internal abstract bool ReadsColumns { get; }

    /// <summary>Gets what the layer's series share in the panel. Tests only.</summary>
    internal ElementPanel Panel => _panel;

    /// <summary>Gets what the elements are.</summary>
    private protected ElementForm Form => _form;

    /// <summary>Gets the series' number in the panel.</summary>
    private protected int Number => _number;

    /// <summary>Gets the bands of the categories of x, or <see langword="null"/> for numbers.</summary>
    private protected BandAxis? Band => _band;

    /// <summary>Gets the pool.</summary>
    private protected PlotWorkerPool Pool => _pool;

    /// <summary>Gets or sets a value indicating whether the frame waits for the workers, as the last <see cref="LayerPlan.Poll"/> had it.</summary>
    private protected bool Waits { get; set; }

    /// <summary>Returns the way a layer's spec asks its elements to be drawn.</summary>
    public static ElementDraw DrawOf(LayerSpec spec) =>
        spec switch
        {
            RectLayerSpec r => r.Draw,
            SegmentLayerSpec s => s.Draw,
            BarLayerSpec b => b.Draw,
            RuleLayerSpec r => r.Draw,
            ErrorBarLayerSpec e => e.Draw,
            _ => ElementDraw.Auto,
        };

    /// <summary>Returns what the workers read of the series, without its color.</summary>
    /// <param name="scale">The physical pixels of a DIP.</param>
    public abstract ElementPart PartOf(double scale);

    /// <summary>Counts what the series paints in the panel being scanned (<see cref="ElementTally"/>), for a series that <see cref="ReadsColumns"/>.</summary>
    /// <param name="context">The recording, on the panel's axes.</param>
    /// <param name="part">The series.</param>
    /// <param name="view">The panel's view.</param>
    /// <param name="tally">The count.</param>
    /// <returns><see langword="false"/> when the view holds more elements than are drawn one by one.</returns>
    internal abstract bool TryTally(RecordContext context, in ElementPart part, in PictureView view, out ElementTally tally);

    /// <summary>Returns the extent of the series' edges on both axes, as differences from an origin, or an empty one.</summary>
    /// <param name="originX">The origin on x.</param>
    /// <param name="originY">The origin on y.</param>
    internal abstract (ScaleRange X, ScaleRange Y) ExtentFrom(long originX, long originY);

    /// <inheritdoc />
    public override void AddRanges(RangeSink sink, bool ofX, DataTable data)
    {
        // Categories are the band's: its domain comes from them (design §4.2).
        Span<ColumnRef> channels = new ColumnRef[2];
        if (!ofX || _band is null)
        {
            var count = AxisChannels(Spec, ofX, channels);
            foreach (var channel in channels[..count])
            {
                AddColumn(sink, channel.Column, data.GetName(channel.Index));
            }
        }

        if (Spec is not BarLayerSpec bar)
        {
            return;
        }

        if (!ofX)
        {
            sink.AddBaseline(bar.Baseline);
        }
        else if (_band is null && TryGetRange(bar.X.Column, out var min, out var max))
        {
            // Half a bar past each end, so that the end bars are not cut (design §4.2).
            var half = WidthOf(bar) / 2;
            sink.Add(min.Value - half, max.Value + half, data.GetName(bar.X.Index));
        }
    }

    /// <inheritdoc />
    internal override void Scan(RecordContext context) => _panel.Scan(_number, context, Waits);

    /// <inheritdoc />
    internal override void Carry(RecordContext context) => _panel.Carry(_number, context);

    /// <inheritdoc />
    internal override bool DrawingChanged(RecordContext context) => _panel.DrawingChanged;

    /// <inheritdoc />
    public override void Record(RecordContext context)
    {
        PartColor = Spec switch
        {
            RectLayerSpec r => FillOf(r.Fill, translucent: false),
            BarLayerSpec b => FillOf(b.Fill, translucent: false),
            _ => Stroke(StyleOf(Spec)).Color,
        };
        _panel.Begin(_number, context, Waits);
        RecordElements(context);
        _panel.End(_number, context, Waits);
    }

    /// <summary>Records the elements when the panel shows them (<see cref="ElementPanel.ShowsElements"/>).</summary>
    private protected abstract void RecordElements(RecordContext context);

    /// <summary>Answers from the elements that the last recording drew.</summary>
    private protected abstract void HitElements(ref HitScan scan);

    /// <summary>
    /// Answers from the elements the last recording drew, or with the pixel of the density under the cursor (design §6.3,
    /// Issue #504 Decisions 21 to 23): a row of −1, the pixel's middle, and the mean of the values in it. Segments and rules
    /// answer with a pixel alone. Allocates nothing.
    /// </summary>
    internal override void Hit(ref HitScan scan)
    {
        if (_panel.ShowsElements)
        {
            HitElements(ref scan);
            return;
        }

        if (scan.Summing || !_panel.TryBin(scan.X, scan.Y, scan.Along, scan.Across, out var bin) || bin.Series != _number)
        {
            return;
        }

        var along = (bin.Along0 + bin.Along1) / 2;
        var (x, y) = (ValueAt(scan.X, along), ValueAt(scan.Y, (bin.Across0 + bin.Across1) / 2));
        if (scan.X.Band is { } band)
        {
            x = band.Position((int)Math.Clamp(Math.Floor(x), 0, Math.Max(0, band.Count - 1)));
        }

        _last = (x, y, along);
        scan.AddBin(0, x, y, _panel.IsProvisional, double.IsNaN(bin.Value) ? null : bin.Value);

        static double ValueAt(in GeomFrame.Axis axis, double pixel)
        {
            var (origin, difference) = HitScan.AtPixel(axis, pixel);
            return origin + difference;
        }
    }

    /// <inheritdoc />
    internal override Color HitColor(int series) => PartColor with { A = 255 };

    /// <inheritdoc />
    internal override double HitAlong(in GeomFrame.Axis x, in SeriesHit hit) =>
        _band is null ? base.HitAlong(x, hit)
        : IsLast(hit) ? _last.Along
        : BandAlong(x, (int)hit.X);

    /// <summary>Returns the pixel of the density that a hit stands for, from its middle.</summary>
    internal override bool HitBin(in GeomFrame.Axis x, in GeomFrame.Axis y, in SeriesHit hit, out PixelBox box)
    {
        box = default;
        if (!TryHitBin(x, y, hit, out var bin))
        {
            return false;
        }

        box = new PixelBox(bin.Along0, bin.Along1, bin.Across0, bin.Across1);
        return true;
    }

    /// <summary>
    /// Returns the range of the scale space of the pixel a hit stands for (design §6.4 "密度のクリック", Issue #504 Decision 24).
    /// </summary>
    internal override bool HitBinRange(in GeomFrame.Axis x, in GeomFrame.Axis y, in SeriesHit hit, out ViewRange rangeX, out ViewRange rangeY)
    {
        (rangeX, rangeY) = (default, default);
        if (!TryHitBin(x, y, hit, out var bin))
        {
            return false;
        }

        (rangeX, rangeY) = (RangeOf(x, bin.Along0, bin.Along1), RangeOf(y, bin.Across0, bin.Across1));
        return true;

        static ViewRange RangeOf(in GeomFrame.Axis axis, double from, double to)
        {
            var on = PictureAxis.Of(axis, isFree: false);
            var (a, b) = (on.DifferenceAt(from - axis.Offset), on.DifferenceAt(to - axis.Offset));
            return new ViewRange(axis.Domain.Origin, Math.Min(a, b), Math.Max(a, b));
        }
    }

    /// <summary>Returns the columns of a layer's elements, in the order its hit test and its selection read them.</summary>
    private protected static Column[] ColumnsOf(LayerSpec spec) =>
        spec switch
        {
            RectLayerSpec r => [r.XMin.Column, r.XMax.Column, r.YMin.Column, r.YMax.Column],
            SegmentLayerSpec s => [s.X.Column, s.Y.Column, s.XEnd.Column, s.YEnd.Column],
            BarLayerSpec b => [b.X.Column, b.Y.Column],
            ErrorBarLayerSpec e => [e.X.Column, e.YMin.Column, e.YMax.Column],
            RuleLayerSpec r => [r.X.IsDefault ? r.Y.Column : r.X.Column],
            _ => throw new InvalidOperationException($"A {spec.GetType().Name} draws no element a row."),
        };

    private protected static StrokeSpec StyleOf(LayerSpec spec) =>
        spec switch
        {
            SegmentLayerSpec s => s.Style,
            RuleLayerSpec r => r.Style,
            ErrorBarLayerSpec e => e.Style,
            _ => default,
        };

    /// <summary>Returns half of the length of an error bar's caps in physical pixels, or 0 for another geom.</summary>
    private protected static double CapOf(LayerSpec spec, double scale) => spec is ErrorBarLayerSpec bars ? bars.CapWidth * scale / 2 : 0;

    private protected static double StrokeOf(LayerSpec spec) => spec is RectLayerSpec or BarLayerSpec ? 0 : StyleOf(spec).Width;

    private bool IsLast(in SeriesHit hit) => hit.Row < 0 && hit.X == _last.X && hit.Y == _last.Y;

    private bool TryHitBin(in GeomFrame.Axis x, in GeomFrame.Axis y, in SeriesHit hit, out PictureBin bin)
    {
        bin = default;
        return hit.Row < 0 && _panel.TryBin(x, y, HitAlong(x, hit), HitScan.PixelOfValue(y, hit.Y), out bin) && bin.Series == _number;
    }

    private double WidthOf(BarLayerSpec bar) =>
        bar.Width
        ?? (
            bar.X.Column is UniformColumn uniform ? uniform.Step * 0.9
            : TryGetRange(bar.X.Column, out var min, out var max) ? BarPlan.DefaultWidth(min.Value, max.Value, RowCount(bar.X.Column.Length))
            : 0.9
        );

    // Returns the elements the index holds, once what they are made of is there: the categories' numbers, and the range of
    // x that the bars' default width comes from.
    private protected bool TryInput(LayerIndexes indexes, out ElementIndexInput input)
    {
        input = default;
        var x = Columns[0];
        if (x is CategoricalColumn categories)
        {
            var numbers = categories.Numbers(_pool);
            if (!indexes.Done(numbers.Completion))
            {
                return false;
            }

            x = numbers.Column;
        }

        var values = ElementColors;
        switch (Spec)
        {
            case RectLayerSpec:
                input = Make(ElementKind.Rect, ElementEdge.Of(x), ElementEdge.Of(Columns[1]), ElementEdge.Of(Columns[2]), ElementEdge.Of(Columns[3]));
                return true;
            case SegmentLayerSpec:
                input = Make(
                    ElementKind.Segment,
                    ElementEdge.Of(x),
                    ElementEdge.Of(Columns[2]),
                    ElementEdge.Of(Columns[1]),
                    ElementEdge.Of(Columns[3])
                );
                return true;
            case ErrorBarLayerSpec:
                input = Make(ElementKind.Segment, ElementEdge.Of(x), ElementEdge.Of(x), ElementEdge.Of(Columns[1]), ElementEdge.Of(Columns[2]));
                return true;
            case RuleLayerSpec:
                var (at, nowhere) = (ElementEdge.Of(x), ElementEdge.At(0));
                input =
                    _form == ElementForm.RuleAtX
                        ? Make(ElementKind.Segment, at, at, nowhere, nowhere) with
                        {
                            YTransform = null,
                        }
                        : Make(ElementKind.Segment, nowhere, nowhere, at, at) with
                        {
                            XTransform = null,
                        };
                return true;
            default:
                var bar = (BarLayerSpec)Spec;
                if (_band is null && bar.Width is null && bar.X.Column is not UniformColumn && indexes.XStats(x) == LayerReadiness.Pending)
                {
                    return false;
                }

                var half = (_band?.Width ?? WidthOf(bar)) / 2;
                input = Make(
                    ElementKind.Rect,
                    ElementEdge.Of(x, -half),
                    ElementEdge.Of(x, half),
                    ElementEdge.At(Base(bar.Baseline)),
                    ElementEdge.Of(Columns[1])
                );
                return true;
        }

        ElementIndexInput Make(ElementKind kind, ElementEdge x0, ElementEdge x1, ElementEdge y0, ElementEdge y1) =>
            new()
            {
                Kind = kind,
                X0 = x0,
                X1 = x1,
                Y0 = y0,
                Y1 = y1,
                Values = values,
                Rows = Rows,
                XTransform = _band is null ? _xTransform : null,
                YTransform = _yTransform,
            };
    }

    // A baseline that a scale does not map, as 0 of a logarithmic one, is the least value that a double holds: the bars
    // reach the panel's edge from there (design §5.5.3).
    private double Base(double baseline)
    {
        if (_yTransform is null)
        {
            return baseline;
        }

        Span<double> one = [baseline];
        _yTransform.Forward(one, one);
        return double.IsFinite(one[0]) ? baseline : double.Epsilon;
    }
}
