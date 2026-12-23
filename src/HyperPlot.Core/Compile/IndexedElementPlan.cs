using System.Numerics;
using System.Runtime.ExceptionServices;
using HyperPlot.Interaction;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// A series of a layer of more than 131,072 rects or segments, or of as many bars, rules, or error bars colored by a number
/// (design §5.5.3 "行 R3e3 の大きなデータの道", row R3e3): the elements in view, found through an index, or a density of them.
/// </summary>
internal sealed class IndexedElementPlan : LayerPlan
{
    private readonly PlotWorkerPool _pool;
    private readonly IScale? _xTransform;
    private readonly IScale? _yTransform;
    private readonly SpatialIndexing _indexing;
    private readonly BandAxis? _band;
    private readonly ElementForm _form;
    private readonly ElementPanel _panel;
    private readonly int _number;
    private readonly Column[] _elements;

    // The pixels of the elements that the last recording drew, which the hit test reads: of rects, or of bars, or of error bars.
    private readonly BarPixels _bars = new();
    private readonly ErrorBarPixels _errorBars = new();
    private readonly double[][] _rects =
    [
        [],
        [],
        [],
        [],
    ];

    private ElementIndexInput _input;
    private ElementIndex? _index;
    private ElementSnapshot? _snapshot;
    private bool _waits;

    private long[] _rows = [];
    private int _drawnRects;

    // The density's pixel that the last hit answered with: over categories its x alone does not tell the pixel again.
    private (double X, double Y, double Along) _last = (double.NaN, double.NaN, double.NaN);

    public IndexedElementPlan(LayerSpec spec, PlanBuild build, RowRange rows)
        : base(spec, rows)
    {
        _elements = ColumnsOf(spec);
        SetColumns(AndColors(_elements));
        (_pool, _xTransform, _yTransform, _indexing) = (build.Pool, build.XTransform, build.YTransform, build.Indexing);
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
        _panel = _indexing.EnterElements(build, build.Layer);
        _number = _panel.Add(this);
    }

    /// <summary>Gets what the layer asks to be drawn as.</summary>
    public ElementDraw Draw => DrawOf(Spec);

    /// <summary>Gets the series' color, set by its recording.</summary>
    public Color PartColor { get; private set; }

    /// <summary>Gets the scale that colors the elements by their values, or <see langword="null"/> for the series' own color.</summary>
    public ColorScale? NumberColors => ElementColors is null ? null : Colors;

    /// <inheritdoc />
    public override bool RecordedProvisional => _panel.IsProvisional;

    /// <inheritdoc />
    internal override bool HasDrawing => _panel.HasDrawing;

    /// <inheritdoc />
    internal override bool Scans => true;

    /// <inheritdoc />
    internal override int HitWidth => Spec is ErrorBarLayerSpec ? 2 : 1;

    /// <inheritdoc />
    internal override SelectionShape? Shape =>
        Spec switch
        {
            RectLayerSpec => new(ShapeKind.Box, Columns[0], null, Columns[2], Rows, Sorted: false, X1: Columns[1], Y1: Columns[3]),
            BarLayerSpec bar => new(ShapeKind.Span, Columns[0], null, Columns[1], Rows, Sorted: _band is null, bar.Baseline),
            ErrorBarLayerSpec => new(ShapeKind.Span, Columns[0], Columns[1], Columns[2], Rows, Sorted: _band is null),
            _ => null,
        };

    /// <summary>Gets what the layer's series share in the panel. Tests only.</summary>
    internal ElementPanel Panel => _panel;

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
    public ElementPart PartOf(double scale) => new(_form, _band is not null, _input, _snapshot, default, StrokeOf(Spec) * scale);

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

    /// <summary>
    /// Starts the index and takes its newest answers. The indexes of the series are built one after another; until a series
    /// has one, the layer is drawn from a sample of its rows (Issue #504 Decision 19).
    /// </summary>
    public override LayerReadiness Poll(LayerIndexes indexes)
    {
        _waits = indexes.Waits;
        if (!TryInput(indexes, out var input))
        {
            // What a new index is made of is not there yet: a layer that has drawn stays as it is meanwhile.
            return _input == default ? LayerReadiness.Pending : LayerReadiness.Previous;
        }

        if (_index is null || input != _input)
        {
            // A new width or baseline of the bars is a new index: the answers of the old one stay until it is there.
            _input = input;
            GiveUpIndex();
            if (_indexing.BuildingElements is { IsComplete: false, Fault: null } other)
            {
                if (!indexes.Waits)
                {
                    return LayerReadiness.Previous;
                }

                other.WhenComplete().GetAwaiter().GetResult();
            }

            _index = _pool.BuildElementIndex(input);
            _indexing.BuildingElements = _index;
        }

        if (indexes.Waits)
        {
            _index.WhenComplete().GetAwaiter().GetResult();
        }
        else if (_index.Fault is { } fault)
        {
            ExceptionDispatchInfo.Throw(fault);
        }

        var current = _index.Acquire();
        if (current.IsFull && !ReferenceEquals(current, _snapshot))
        {
            _snapshot?.Release();
            _snapshot = current;
        }
        else
        {
            current.Release();
        }

        return _snapshot is not null && !_snapshot.IsProvisional && _index.IsComplete ? LayerReadiness.Ready : LayerReadiness.Previous;
    }

    /// <inheritdoc />
    internal override void Scan(RecordContext context)
    {
        if (_snapshot is not null)
        {
            _panel.Layer.Scan(context.Images.Stage, PartOf(context.Scale), ElementPanel.ViewOf(context.X, context.Y, context.Flipped, _form));
        }
    }

    /// <inheritdoc />
    public override void Record(RecordContext context)
    {
        PartColor = Spec switch
        {
            RectLayerSpec r => FillOf(r.Fill, translucent: false),
            BarLayerSpec b => FillOf(b.Fill, translucent: false),
            _ => Stroke(StyleOf(Spec)).Color,
        };
        _drawnRects = 0;
        _bars.Clear();
        _errorBars.Clear();
        if (_panel.Begin(_number, context, _waits) is { } elements)
        {
            RecordElements(context, elements);
        }

        _panel.End(_number, context, _waits);
    }

    /// <inheritdoc />
    public override void Release()
    {
        _panel.Release();
        _snapshot?.Release();
        _snapshot = null;
        GiveUpIndex();
    }

    /// <summary>
    /// Answers from the elements the last recording drew, as the layer of few elements does, or with the pixel of the density
    /// under the cursor (design §6.3, Issue #504 Decisions 21 to 23): a row of −1, the pixel's middle, and the mean of the
    /// values in it. Segments and rules answer with a pixel alone. Allocates nothing.
    /// </summary>
    internal override void Hit(ref HitScan scan)
    {
        if (scan.Summing)
        {
            return;
        }

        if (_panel.ShowsElements)
        {
            switch (Spec)
            {
                case RectLayerSpec when _drawnRects > 0:
                    scan.Rects(Drawn(0), Drawn(1), Drawn(2), Drawn(3), 0, _elements, _rows);
                    break;
                case BarLayerSpec:
                    scan.RecordedBars(_bars, Columns[0], Columns[1]);
                    break;
                case ErrorBarLayerSpec:
                    scan.RecordedErrorBars(_errorBars, Columns[0], Columns[1], Columns[2]);
                    break;
            }

            return;
        }

        if (!_panel.TryBin(scan.X, scan.Y, scan.Along, scan.Across, out var bin) || bin.Series != _number)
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
    private static Column[] ColumnsOf(LayerSpec spec) =>
        spec switch
        {
            RectLayerSpec r => [r.XMin.Column, r.XMax.Column, r.YMin.Column, r.YMax.Column],
            SegmentLayerSpec s => [s.X.Column, s.Y.Column, s.XEnd.Column, s.YEnd.Column],
            BarLayerSpec b => [b.X.Column, b.Y.Column],
            ErrorBarLayerSpec e => [e.X.Column, e.YMin.Column, e.YMax.Column],
            RuleLayerSpec r => [r.X.IsDefault ? r.Y.Column : r.X.Column],
            _ => throw new InvalidOperationException($"A {spec.GetType().Name} has no index of elements."),
        };

    private static StrokeSpec StyleOf(LayerSpec spec) =>
        spec switch
        {
            SegmentLayerSpec s => s.Style,
            RuleLayerSpec r => r.Style,
            ErrorBarLayerSpec e => e.Style,
            _ => default,
        };

    private static double StrokeOf(LayerSpec spec) => spec is RectLayerSpec or BarLayerSpec ? 0 : StyleOf(spec).Width;

    // Disposes the index. A disposed one never completes, so that nothing is left waiting for it: the next series to build
    // would wait without an end (design §5.5.3).
    private void GiveUpIndex()
    {
        if (_index is not null && ReferenceEquals(_indexing.BuildingElements, _index))
        {
            _indexing.BuildingElements = null;
        }

        _index?.Dispose();
        _index = null;
    }

    private bool IsLast(in SeriesHit hit) => hit.Row < 0 && hit.X == _last.X && hit.Y == _last.Y;

    private bool TryHitBin(in GeomFrame.Axis x, in GeomFrame.Axis y, in SeriesHit hit, out PictureBin bin)
    {
        bin = default;
        return hit.Row < 0 && _panel.TryBin(x, y, HitAlong(x, hit), HitScan.PixelOfValue(y, hit.Y), out bin) && bin.Series == _number;
    }

    private ReadOnlySpan<double> Drawn(int edge) => _rects[edge].AsSpan(0, _drawnRects);

    private double WidthOf(BarLayerSpec bar) =>
        bar.Width
        ?? (
            bar.X.Column is UniformColumn uniform ? uniform.Step * 0.9
            : TryGetRange(bar.X.Column, out var min, out var max) ? BarPlan.DefaultWidth(min.Value, max.Value, RowCount(bar.X.Column.Length))
            : 0.9
        );

    // Returns the elements the index holds, once what they are made of is there: the categories' numbers, and the range of
    // x that the bars' default width comes from.
    private bool TryInput(LayerIndexes indexes, out ElementIndexInput input)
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

    /// <summary>Records the elements of the series that a worker read, in the order of their rows, each in its color.</summary>
    private void RecordElements(RecordContext context, ElementSet.Part elements)
    {
        var view = ElementPanel.ViewOf(context.X, context.Y, context.Flipped, _form);
        var lines = PartOf(context.Scale).LinesIn(view, elements.OriginX, elements.OriginY);
        lines = lines with { OffsetX = lines.OffsetX + context.X.Offset, OffsetY = lines.OffsetY + context.Y.Offset };
        if (_form == ElementForm.Rect)
        {
            RecordRects(context, elements, lines);
        }
        else
        {
            RecordLines(context, elements, lines);
        }
    }

    // Whether an element's box touches the panel. The set holds the elements of a wider view than the panel's, and how much
    // wider is not the reader's to see: one outside the panel, on either axis, is not drawn and answers no hit (design §6.3).
    private static bool Touches(RecordContext context, double x0, double y0, double x1, double y1) =>
        Math.Max(x0, x1) >= context.X.Offset
        && Math.Min(x0, x1) <= context.X.Offset + context.X.Size
        && Math.Max(y0, y1) >= context.Y.Offset
        && Math.Min(y0, y1) <= context.Y.Offset + context.Y.Size;

    private void RecordRects(RecordContext context, ElementSet.Part elements, in PartLines lines)
    {
        // A rectangle's edges far outside the panel are cut to a margin of it, so that a float holds them.
        const double Margin = 16;
        var (low, high) = (context.X.Offset - Margin, context.X.Offset + context.X.Size + Margin);
        var (top, bottom) = (context.Y.Offset - Margin, context.Y.Offset + context.Y.Size + Margin);
        var colors = elements.Values.Length > 0 ? Colors : null;
        var count = elements.Count;
        var isBar = Spec is BarLayerSpec;
        if (isBar)
        {
            _bars.Start(elements.Rows, count);
        }
        else
        {
            for (var edge = 0; edge < _rects.Length; edge++)
            {
                if (_rects[edge].Length < count)
                {
                    _rects[edge] = new double[Math.Max(count, 2 * _rects[edge].Length)];
                }
            }

            (_rows, _drawnRects) = (elements.Rows, count);
        }

        for (var i = 0; i < count; i++)
        {
            var (x0, x1) = ((lines.SlopeX * elements.X0[i]) + lines.OffsetX, (lines.SlopeX * elements.X1[i]) + lines.OffsetX);
            var (y0, y1) = ((lines.SlopeY * elements.Y0[i]) + lines.OffsetY, (lines.SlopeY * elements.Y1[i]) + lines.OffsetY);
            var color = colors is null ? PartColor : colors.Of(elements.Values[i]);
            var isDrawn = colors is null || !double.IsNaN(elements.Values[i]);
            var isSeen = isDrawn && Touches(context, x0, y0, x1, y1);
            if (isSeen)
            {
                context.DrawRect(
                    Math.Clamp(x0, low, high),
                    Math.Clamp(x1, low, high),
                    Math.Clamp(y0, top, bottom),
                    Math.Clamp(y1, top, bottom),
                    color
                );
            }

            if (!isBar)
            {
                // One not drawn is not hit either (design §6.3): the hit test passes a rectangle with a NaN corner.
                (_rects[0][i], _rects[1][i], _rects[2][i], _rects[3][i]) = (isDrawn ? x0 : double.NaN, x1, y0, y1);
            }
            else if (isSeen)
            {
                _bars.Set(i, Math.Min(x0, x1), Math.Max(x0, x1), y1, Math.Clamp(y0, context.Y.Offset, context.Y.Offset + context.Y.Size));
            }
        }
    }

    private void RecordLines(RecordContext context, ElementSet.Part elements, in PartLines lines)
    {
        var style = Stroke(StyleOf(Spec));
        var colors = elements.Values.Length > 0 ? Colors : null;
        var cap = Spec is ErrorBarLayerSpec e ? e.CapWidth * context.Scale / 2 : 0;
        if (Spec is ErrorBarLayerSpec)
        {
            _errorBars.Start(elements.Rows, elements.Count, cap);
        }

        var space = colors is null ? default : context.ElementLineSpace(elements.Count);
        var points = colors is null ? context.Points(3 * elements.Count) : default;
        var count = 0;
        for (var i = 0; i < elements.Count; i++)
        {
            var (x0, y0) = ((lines.SlopeX * elements.X0[i]) + lines.OffsetX, (lines.SlopeY * elements.Y0[i]) + lines.OffsetY);
            var (x1, y1) = ((lines.SlopeX * elements.X1[i]) + lines.OffsetX, (lines.SlopeY * elements.Y1[i]) + lines.OffsetY);
            if (Spec is ErrorBarLayerSpec && !Touches(context, x0, y0, x1, y1))
            {
                // Neither its line nor a cap that reaches into the panel, as a layer of few error bars draws: else the cap would
                // come and go with how much wider than the panel the set is.
                continue;
            }

            var (a, b) = (new Vector2((float)x0, (float)y0), new Vector2((float)x1, (float)y1));
            if (_form == ElementForm.RuleAtX)
            {
                (a.Y, b.Y) = (context.Y.Offset, context.Y.Offset + context.Y.Size);
            }
            else if (_form == ElementForm.RuleAtY)
            {
                (a.X, b.X) = (context.X.Offset, context.X.Offset + context.X.Size);
            }

            if (colors is null)
            {
                count = ErrorBarPlan.Segment(points, count, a.X, a.Y, b.X, b.Y);
            }
            else if (!double.IsNaN(elements.Values[i]))
            {
                space[count++] = new ElementLineRecord(a, b, cap, RenderList.PackPremultiplied(colors.Of(elements.Values[i])));
                if (Spec is ErrorBarLayerSpec)
                {
                    _errorBars.Set(i, x0, y0, y1);
                }
            }
        }

        if (colors is null)
        {
            context.DrawSegments(points[..count], style);
        }
        else
        {
            context.DrawElementLines(space[..count], cap > 0 ? 3 : 1, style);
        }
    }
}
