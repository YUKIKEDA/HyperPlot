using System.Collections.Concurrent;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// What the series of a layer of many elements share in a panel (design §5.5.3 "行 R3e3 の大きなデータの道"): the elements of
/// the view or the pictures of their density, which the workers make, and which of the two the frame shows.
/// </summary>
/// <remarks>
/// The frame's thread only. A frame whose view and layer are those of the last one starts nothing and allocates nothing.
/// The series of a layer record one after another: the first chooses, and the last one records a picture, which lies where
/// the elements would.
/// </remarks>
internal sealed class ElementPanel(ElementLayer layer, PlotWorkerPool pool, ConcurrentBag<AmountStrip> strips)
{
    private readonly List<IndexedElementPlan> _plans = [];
    private readonly ViewPictures _pictures = new();
    private ElementPart[] _parts = [];
    private Task<ElementSet?>? _reading;
    private ElementSet? _set;
    private bool _showsSet;
    private bool _isFull;
    private bool _moves;
    private PictureView _view;

    // The states of the snapshots and of what a picture shows, a number each that rises with every change.
    private long _data;
    private long _looks;
    private (ColorScaleSpec? Spec, ScaleRange Domain, double Middle) _scale;

    /// <summary>Gets the layer's choice, which the panels share.</summary>
    public ElementLayer Layer => layer;

    /// <summary>Gets the pictures. Tests only.</summary>
    internal ViewPictures Pictures => _pictures;

    /// <summary>Gets the elements read last, which tests and measurements compare from frame to frame.</summary>
    internal ElementSet? Set => _set;

    /// <summary>Gets a value indicating whether the last recording drew the elements, each one.</summary>
    public bool ShowsElements => _showsSet;

    /// <summary>Gets the number of the layer's series in the panel.</summary>
    public int Count => _plans.Count;

    /// <summary>
    /// Gets a value indicating whether the last recording drew the layer whole, a stand-in included: every tile of its picture
    /// is there. In a view that stands still, a density that the exact count has not confirmed is none.
    /// </summary>
    public bool HasDrawing { get; private set; }

    /// <summary>Gets a value indicating whether the last recording drew a stand-in for what the view shows.</summary>
    public bool IsProvisional { get; private set; }

    /// <summary>Adds a series, when it is made, and returns its number.</summary>
    public int Add(IndexedElementPlan plan)
    {
        _plans.Add(plan);
        return _plans.Count - 1;
    }

    /// <summary>
    /// Begins the recording of a series: at the first one, chooses what the frame shows.
    /// </summary>
    /// <param name="number">The series' number.</param>
    /// <param name="context">The recording.</param>
    /// <param name="waits">Whether the frame waits for the workers.</param>
    /// <returns>The elements to record, or <see langword="null"/> when the frame shows a picture.</returns>
    public ElementSet.Part? Begin(int number, RecordContext context, bool waits)
    {
        if (number == 0)
        {
            Begin(context, waits);
        }

        return _showsSet ? _set!.Parts[number] : null;
    }

    /// <summary>Ends the recording of a series: at the last one, records the picture shown and starts the next one.</summary>
    /// <param name="number">The series' number.</param>
    /// <param name="context">The recording.</param>
    /// <param name="waits">Whether the frame waits for the workers.</param>
    public void End(int number, RecordContext context, bool waits)
    {
        if (number == _plans.Count - 1)
        {
            End(context, waits);
        }
    }

    /// <summary>Returns the view of a panel's axes, on one of which a rule runs across the whole panel.</summary>
    public static PictureView ViewOf(in GeomFrame.Axis x, in GeomFrame.Axis y, bool flipped, ElementForm form) =>
        new(PictureAxis.Of(x, form == ElementForm.RuleAtY), PictureAxis.Of(y, form == ElementForm.RuleAtX), flipped);

    /// <summary>Finds the pixel of the density drawn at a place of the panel (design §6.3 "密度で描いている層").</summary>
    /// <param name="x">The panel's axis of x.</param>
    /// <param name="y">The panel's axis of y.</param>
    /// <param name="along">The pixel along x.</param>
    /// <param name="across">The pixel along y.</param>
    /// <param name="bin">The pixel, its edges on the target.</param>
    /// <returns><see langword="false"/> where the density draws nothing, and for a frame that drew the elements.</returns>
    public bool TryBin(in GeomFrame.Axis x, in GeomFrame.Axis y, double along, double across, out PictureBin bin)
    {
        bin = default;
        if (
            _showsSet
            || _parts.Length == 0
            || !_pictures.TryBin(ViewOf(x, y, _view.Flipped, _parts[0].Form), along - x.Offset, across - y.Offset, out var found)
        )
        {
            return false;
        }

        bin = found with
        {
            Along0 = found.Along0 + x.Offset,
            Along1 = found.Along1 + x.Offset,
            Across0 = found.Across0 + y.Offset,
            Across1 = found.Across1 + y.Offset,
        };
        return true;
    }

    /// <summary>Gives everything up when the first of the series is released, before its columns are.</summary>
    public void Release()
    {
        _pictures.Release();
        (_set, _showsSet, _reading) = (null, false, null);
    }

    private void Begin(RecordContext context, bool waits)
    {
        TakeParts(context.Scale);
        var view = ViewOf(context.X, context.Y, context.Flipped, _parts[0].Form);
        (_moves, _view) = (view != _view, view);
        if (_isFull)
        {
            layer.Choose(_plans[0].Draw, pool, waits);
        }

        TakeSet();
        _pictures.Step(context.Images, waits);
        if (_isFull && !layer.IsDensity)
        {
            if (!IsFresh() && _reading is null)
            {
                _reading = ElementSet.Read(pool, [.. _parts], _view, _data);
                if (waits)
                {
                    _ = _reading.GetAwaiter().GetResult();
                    TakeSet();
                }
            }

            _showsSet |= IsFresh();
        }
        else if (waits || _pictures.Shows(_view, _looks))
        {
            _showsSet = false;
        }

        if (_showsSet && !_set!.View.Covers(_view))
        {
            DrawAroundSet(context);
        }
    }

    private void End(RecordContext context, bool waits)
    {
        TakeLooks();
        var ready = IsFresh() && _showsSet;
        if (!_isFull || layer.IsDensity)
        {
            if (_pictures.Needs(_view, _looks))
            {
                _pictures.Start(Painter(), _view, _looks, isWhole: _isFull && _view.Covers(WholeView()), isAside: false);
            }

            if (waits)
            {
                _pictures.Wait();
                _pictures.Step(context.Images, waits);
            }

            ready = !_showsSet && _pictures.Shows(_view, _looks);
        }

        if (!_showsSet)
        {
            _pictures.Draw(context, _view);
            ready &= !_pictures.IsMissing;
        }

        HasDrawing = _showsSet || (_pictures.Shown is not null && !_pictures.IsMissing && (_moves || (layer.IsSettled && layer.IsDensity)));
        IsProvisional = !ready || !_isFull || !layer.IsSettled;

        // At rest, the picture that the frames show while the view moves (Issue #504 Decision 28).
        if (!IsProvisional && !waits && _pictures.NeedsWhole(_looks))
        {
            _pictures.Start(Painter(), WholeView(), _looks, isWhole: true, isAside: true);
        }
    }

    // Reads what the series are in the frame. Their colors come with their recordings (TakeLooks).
    private void TakeParts(double scale)
    {
        if (_parts.Length != _plans.Count)
        {
            _parts = new ElementPart[_plans.Count];
            _data++;
        }

        _isFull = true;
        for (var at = 0; at < _parts.Length; at++)
        {
            var part = _plans[at].PartOf(scale);
            var held = _parts[at];
            if (!ReferenceEquals(part.Snapshot, held.Snapshot) || part.Input != held.Input || part.Stroke != held.Stroke)
            {
                _data++;
            }

            _parts[at] = part with { Color = held.Color };
            _isFull &= part.Snapshot is not null;
        }
    }

    // Reads the colors, and numbers the state of the pictures anew when anything they show has changed.
    private void TakeLooks()
    {
        var changed = _looks >> 32 != _data;
        for (var at = 0; at < _parts.Length; at++)
        {
            var color = _plans[at].PartColor;
            changed |= color != _parts[at].Color;
            _parts[at] = _parts[at] with { Color = color };
        }

        if (_plans[0].NumberColors is { } colors)
        {
            var scale = (colors.Spec, colors.Domain, colors.Middle);
            changed |= scale != _scale;
            _scale = scale;
        }

        if (changed)
        {
            _looks = (_data << 32) | (uint)((uint)_looks + 1);
        }
    }

    private bool IsFresh() => _set is { } set && set.State == _data && set.View.Covers(_view);

    private void TakeSet()
    {
        if (_reading is { IsCompleted: true } done)
        {
            // A view of too many elements by the exact count is a density: the layer's own count says so too.
            _reading = null;
            _set = done.GetAwaiter().GetResult() ?? _set;
        }
    }

    private ElementPainter Painter() => new(pool, [.. _parts], _plans[0].NumberColors?.Copy(), strips);

    // The picture of the whole data beside the elements held, which cover a part of the panel.
    private void DrawAroundSet(RecordContext context)
    {
        var held = _set!.View;
        if (
            !held.Along.TryMoveTo(_view.Along, out var alongScale, out var along)
            || !held.Across.TryMoveTo(_view.Across, out var acrossScale, out var across)
        )
        {
            return;
        }

        var (alongEnd, acrossEnd) = (along + (alongScale * held.Along.Size), across + (acrossScale * held.Across.Size));
        var (left, top, right, bottom) = _view.Flipped ? (across, along, acrossEnd, alongEnd) : (along, across, alongEnd, acrossEnd);
        _pictures.DrawAround(
            context,
            _view,
            (int)Math.Clamp(left, 0, context.Panel.Width),
            (int)Math.Clamp(top, 0, context.Panel.Height),
            (int)Math.Clamp(right, 0, context.Panel.Width),
            (int)Math.Clamp(bottom, 0, context.Panel.Height)
        );
    }

    // The view of every element on the panel's pixels.
    private PictureView WholeView()
    {
        return _view with { Along = Whole(_view.Along, ofX: true), Across = Whole(_view.Across, ofX: false) };

        PictureAxis Whole(in PictureAxis axis, bool ofX)
        {
            if (axis.IsFree)
            {
                return axis;
            }

            if (axis.Band is { } band)
            {
                return axis with { Domain = new ScaleRange(0, 0, Math.Max(1, band.Count)) };
            }

            var (lower, upper) = (double.PositiveInfinity, double.NegativeInfinity);
            foreach (ref readonly var part in _parts.AsSpan())
            {
                if (part.Snapshot is { ElementCount: > 0 } snapshot)
                {
                    var range = ofX ? snapshot.XRange : snapshot.YRange;
                    var shift = ScaleSpace.Difference(range.Origin, axis.Domain.Origin);
                    (lower, upper) = (Math.Min(lower, range.Lower + shift), Math.Max(upper, range.Upper + shift));
                }
            }

            return lower < upper && ScaleRange.IsFiniteWidth(lower, upper)
                ? axis with
                {
                    Domain = new ScaleRange(axis.Domain.Origin, lower, upper),
                }
                : axis;
        }
    }
}
