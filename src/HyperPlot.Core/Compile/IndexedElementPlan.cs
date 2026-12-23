using System.Numerics;
using System.Runtime.ExceptionServices;
using HyperPlot.Interaction;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// A series of a layer of more than 131,072 rects or segments, or of as many bars, rules, or error bars colored by a number
/// (design §5.5.3 "行 R3e3 の大きなデータの道", row R3e3): the elements in view, found through an index, or a density of them.
/// </summary>
internal sealed class IndexedElementPlan : ElementPlan
{
    private readonly SpatialIndexing _indexing;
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
    private long[] _rows = [];
    private int _drawnRects;

    public IndexedElementPlan(LayerSpec spec, PlanBuild build, RowRange rows)
        : base(spec, build, rows, hasIndex: true)
    {
        _elements = ColumnsOf(spec);
        _indexing = build.Indexing;
    }

    /// <inheritdoc />
    public override bool RecordedProvisional => Panel.IsProvisional;

    /// <inheritdoc />
    internal override bool IsReady => _snapshot is not null;

    /// <inheritdoc />
    internal override bool ReadsColumns => false;

    /// <inheritdoc />
    internal override int HitWidth => Spec is ErrorBarLayerSpec ? 2 : 1;

    /// <inheritdoc />
    internal override SelectionShape? Shape =>
        Spec switch
        {
            RectLayerSpec => new(ShapeKind.Box, Columns[0], null, Columns[2], Rows, Sorted: false, X1: Columns[1], Y1: Columns[3]),
            BarLayerSpec bar => new(ShapeKind.Span, Columns[0], null, Columns[1], Rows, Sorted: Band is null, bar.Baseline),
            ErrorBarLayerSpec => new(ShapeKind.Span, Columns[0], Columns[1], Columns[2], Rows, Sorted: Band is null),
            _ => null,
        };

    /// <inheritdoc />
    public override ElementPart PartOf(double scale) =>
        new(Form, Band is not null, _input, _snapshot, default, StrokeOf(Spec) * scale, CapOf(Spec, scale));

    /// <inheritdoc />
    /// <remarks>What this series paints is counted from the elements that a worker read (<see cref="ElementPanel"/>).</remarks>
    internal override bool TryTally(RecordContext context, in ElementPart part, in PictureView view, out ElementTally tally) =>
        throw new InvalidOperationException("The elements of a series with an index are counted from the set read of them.");

    /// <inheritdoc />
    internal override (ScaleRange X, ScaleRange Y) ExtentFrom(long originX, long originY)
    {
        if (_snapshot is not { ElementCount: > 0 } snapshot)
        {
            return (ScaleRange.None, ScaleRange.None);
        }

        return (From(snapshot.XRange, originX), From(snapshot.YRange, originY));

        static ScaleRange From(in ScaleRange range, long origin)
        {
            var shift = ScaleSpace.Difference(range.Origin, origin);
            return new ScaleRange(origin, range.Lower + shift, range.Upper + shift);
        }
    }

    /// <summary>
    /// Starts the index and takes its newest answers. The indexes of the series are built one after another; until a series
    /// has one, the layer is drawn from a sample of its rows (Issue #504 Decision 19).
    /// </summary>
    public override LayerReadiness Poll(LayerIndexes indexes)
    {
        Waits = indexes.Waits;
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

            _index = Pool.BuildElementIndex(input);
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
    public override void Release()
    {
        Panel.Release();
        _snapshot?.Release();
        _snapshot = null;
        GiveUpIndex();
    }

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

    private ReadOnlySpan<double> Drawn(int edge) => _rects[edge].AsSpan(0, _drawnRects);

    /// <inheritdoc />
    /// <remarks>The elements that a worker read, in the order of their rows, each in its color.</remarks>
    private protected override void RecordElements(RecordContext context)
    {
        _drawnRects = 0;
        _bars.Clear();
        _errorBars.Clear();
        if (Panel.ElementsOf(Number) is not { } elements)
        {
            return;
        }

        var view = ElementPanel.ViewOf(context.X, context.Y, context.Flipped, Form);
        var lines = PartOf(context.Scale).LinesIn(view, elements.OriginX, elements.OriginY);
        lines = lines with { OffsetX = lines.OffsetX + context.X.Offset, OffsetY = lines.OffsetY + context.Y.Offset };
        if (Form == ElementForm.Rect)
        {
            RecordRects(context, elements, lines);
        }
        else
        {
            RecordLines(context, elements, lines);
        }
    }

    /// <inheritdoc />
    private protected override void HitElements(ref HitScan scan)
    {
        if (scan.Summing)
        {
            return;
        }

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
    }

    // Whether an element's box touches the panel. The set holds the elements of a wider view than the panel's, and how much
    // wider is not the reader's to see: one outside the panel, on either axis, is not drawn and answers no hit (design §6.3).
    private static bool Touches(RecordContext context, double x0, double y0, double x1, double y1, double reach = 0) =>
        Math.Max(x0, x1) >= context.X.Offset - reach
        && Math.Min(x0, x1) <= context.X.Offset + context.X.Size + reach
        && Math.Max(y0, y1) >= context.Y.Offset - reach
        && Math.Min(y0, y1) <= context.Y.Offset + context.Y.Size + reach;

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
        var cap = CapOf(Spec, context.Scale);

        // A line whose middle is this far outside the panel has no pixel in it, its width and its soft edge included.
        var reach = (style.Width * context.Scale / 2) + 1;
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
            if (Form == ElementForm.RuleAtX)
            {
                (a.Y, b.Y) = (context.Y.Offset, context.Y.Offset + context.Y.Size);
            }
            else if (Form == ElementForm.RuleAtY)
            {
                (a.X, b.X) = (context.X.Offset, context.X.Offset + context.X.Size);
            }

            if (colors is null)
            {
                count = ErrorBarPlan.Segment(points, count, a.X, a.Y, b.X, b.Y);
            }
            else if (!double.IsNaN(elements.Values[i]) && Touches(context, a.X, a.Y, b.X, b.Y, reach))
            {
                space[count++] = new ElementLineRecord(a, b, (float)cap, RenderList.PackPremultiplied(colors.Of(elements.Values[i])));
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
