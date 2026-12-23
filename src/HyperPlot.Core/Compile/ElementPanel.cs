using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// What the series of a layer of many elements share in a panel (design §5.5.3 "行 R3e3 の大きなデータの道"): the elements of
/// the view or the pictures of their density, which the workers make, and which of the two the frame shows.
/// </summary>
/// <remarks>
/// The frame's thread only. A frame whose view and layer are those of the last one starts nothing and allocates nothing.
/// Before any layer of the frame records, the first of the series scans for all of them, and the layer's choice is made
/// (<see cref="ElementLayer"/>). The series record one after another, and the last one records a picture, which lies where
/// the elements would.
/// </remarks>
internal sealed class ElementPanel(ElementLayer layer, PlotWorkerPool pool, ConcurrentBag<AmountStrip> strips)
{
    private readonly List<ElementPlan> _plans = [];
    private readonly ViewPictures _pictures = new();
    private ElementPart[] _parts = [];

    // The elements of the series without an index, as the last picture read them; empty while the elements are drawn.
    private ElementSample?[] _samples = [];
    private Task<ElementSet?>? _reading;
    private ElementSet? _set;
    private bool _moves;
    private PictureView _view;

    // The time of drawing the elements one by one, and the state, the view, and the elements it was counted for; no view
    // before the first count.
    private ElementCost _cost;
    private (long Data, PictureView View, ElementSet? Set) _tallied;
    private bool _isCounted;

    // The states of the snapshots and of what a picture shows, a number each that rises with every change.
    private long _data;
    private long _looks;

    // The state of the elements last drawn by the layer's choice, not in place of a picture.
    private long _lastChosen;
    private (ColorScaleSpec? Spec, ScaleRange Domain, double Middle) _scale;

    /// <summary>Gets the layer's choice, which the panels share.</summary>
    public ElementLayer Layer => layer;

    /// <summary>Gets the pictures. Tests only.</summary>
    internal ViewPictures Pictures => _pictures;

    /// <summary>Gets the elements read last, which tests and measurements compare from frame to frame.</summary>
    internal ElementSet? Set => _set;

    /// <summary>Gets a value indicating whether the last recording drew the elements, each one.</summary>
    public bool ShowsElements { get; private set; }

    /// <summary>Gets the step at which the last recording thinned the elements, on a polar panel: 1 for every row.</summary>
    public int Every { get; private set; } = 1;

    /// <summary>Gets a value indicating whether every series of the last scan can be drawn as itself, not by a sample, and counted.</summary>
    public bool IsReady { get; private set; }

    /// <summary>Gets a value indicating whether the series have no index, and are read from their columns.</summary>
    public bool ReadsColumns => _plans[0].ReadsColumns;

    /// <summary>Gets the series of the last scan.</summary>
    public ReadOnlySpan<ElementPart> Parts => _parts;

    /// <summary>Gets the view of the last scan.</summary>
    public PictureView View => _view;

    /// <summary>
    /// Gets a value indicating whether the frame's choice is another than the last recording drew: a kept list is then
    /// recorded again.
    /// </summary>
    public bool DrawingChanged => layer.ShowsDensity == ShowsElements || layer.Every != Every;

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
    public int Add(ElementPlan plan)
    {
        _plans.Add(plan);
        return _plans.Count - 1;
    }

    /// <summary>
    /// Scans a series before any layer of the frame records: at the first one, reads what every series is, and enters the
    /// layer into the frame's budget.
    /// </summary>
    /// <param name="number">The series' number.</param>
    /// <param name="context">The recording, on the panel's axes.</param>
    /// <param name="waits">Whether the frame waits for the workers.</param>
    public void Scan(int number, RecordContext context, bool waits)
    {
        if (number > 0)
        {
            return;
        }

        TakeParts(context.Scale);
        var view = ViewOf(context.X, context.Y, context.Flipped, _parts[0].Form);
        (_moves, _view) = (view != _view, view);
        if (IsReady && ReadsColumns)
        {
            TallyColumns(context);
        }

        layer.Enter(context, this, _plans[0].Draw, waits);
    }

    /// <summary>Enters the layer into the frame's budget with the last scan, for a plot that does not change.</summary>
    /// <param name="number">The series' number.</param>
    /// <param name="context">The recording.</param>
    public void Carry(int number, RecordContext context)
    {
        if (number == 0)
        {
            layer.Enter(context, this, _plans[0].Draw, waits: false);
        }
    }

    /// <summary>
    /// Returns the predicted time of drawing the elements of the last scan one by one (design §5.5.3 "塗る画素と記録の時間"). Of
    /// a layer with an index, a worker reads them first: those of the frame's view, or while the elements are drawn those
    /// held for a view before, until the new ones are there.
    /// </summary>
    /// <param name="waits">Whether the frame waits for that worker.</param>
    /// <param name="cost">The time.</param>
    /// <returns><see langword="false"/> while the elements are being read, and for more of them than are drawn one by one.</returns>
    public bool TryCost(bool waits, out ElementCost cost)
    {
        if (!ReadsColumns)
        {
            TakeSet();
            if (!IsFresh() && _reading is null)
            {
                _reading = ElementSet.Read(pool, [.. _parts], _view, _data);
                if (waits)
                {
                    _ = _reading.GetAwaiter().GetResult();
                    TakeSet();
                }
            }

            if (IsFresh() || (ShowsElements && !layer.Density))
            {
                TallySet(_set!);
            }
            else
            {
                _isCounted = false;
            }
        }

        cost = _isCounted ? _cost : default;
        return _isCounted;
    }

    /// <summary>Begins the recording of a series: at the first one, takes what the layer's choice shows.</summary>
    /// <param name="number">The series' number.</param>
    /// <param name="context">The recording.</param>
    /// <param name="waits">Whether the frame waits for the workers.</param>
    public void Begin(int number, RecordContext context, bool waits)
    {
        if (number == 0)
        {
            Begin(context, waits);
        }
    }

    /// <summary>Returns the elements of a series that a worker read, for the frame to record, or <see langword="null"/> when it shows a picture.</summary>
    /// <param name="number">The series' number.</param>
    public ElementSet.Part? ElementsOf(int number) => ShowsElements ? _set!.Parts[number] : null;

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
            ShowsElements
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
        (_set, ShowsElements, _reading) = (null, false, null);
        Array.Clear(_samples);
    }

    private void Begin(RecordContext context, bool waits)
    {
        Every = layer.Every;
        _pictures.Step(context.Images, waits, hasStandIn: ShowsElements);
        if (!layer.ShowsDensity)
        {
            ShowsElements |= ReadsColumns || IsFresh();
            Array.Clear(_samples);
        }
        else if (waits || !StandsIn())
        {
            ShowsElements = false;
        }

        if (ShowsElements && !ReadsColumns && !_set!.View.Covers(_view))
        {
            DrawAroundSet(context);
        }
    }

    // Whether the elements shown until now still stand for the density that is not made yet. They do no longer than they must:
    // a view that moves in every frame has no picture of its own until it rests, and all that time the elements would take
    // as long as before. A picture moved to the view is as good, of the rows of a frame before too: a table that grows with
    // every frame has none of its own rows. Only one older than the elements chosen last is not, whose rows and colors they
    // replaced. And nothing at all is better than a frame of twice the time or more (design §5.5.3 "替わる間").
    private bool StandsIn() => !_pictures.Reaches(_view, _lastChosen) && layer.LastTime < 2 * PredictedTime.Threshold;

    private void End(RecordContext context, bool waits)
    {
        TakeLooks();
        var ready = ShowsElements && (ReadsColumns || IsFresh());
        if (!layer.ShowsDensity)
        {
            _lastChosen = _looks;
        }
        else
        {
            if (_pictures.Needs(_view, _looks))
            {
                _pictures.Start(Painter(), _view, _looks, isWhole: IsReady && _view.Covers(WholeView()), isAside: false);
            }

            if (waits)
            {
                _pictures.Wait();
                _pictures.Step(context.Images, waits);
            }

            ready = !ShowsElements && _pictures.Shows(_view, _looks);
        }

        if (!ShowsElements)
        {
            _pictures.Draw(context, _view);
            ready &= !_pictures.IsMissing;
        }

        HasDrawing = ShowsElements || (_pictures.Shown is not null && !_pictures.IsMissing && (_moves || (layer.IsSettled && layer.ShowsDensity)));
        IsProvisional = !ready || !IsReady || !layer.IsSettled;

        // At rest, the picture that the frames show while the view moves (Issue #504 Decision 28). A layer without an index
        // needs none while it draws its elements.
        if (!IsProvisional && !waits && (layer.ShowsDensity || !ReadsColumns) && _pictures.NeedsWhole(_looks))
        {
            _pictures.Start(Painter(), WholeView(), _looks, isWhole: true, isAside: true);
        }
    }

    // Counts what every series paints in the view, from its columns.
    private void TallyColumns(RecordContext context)
    {
        if (_isCounted && _tallied == (_data, _view, null))
        {
            return;
        }

        (_cost, _tallied, _isCounted) = (default, (_data, _view, null), true);
        for (var at = 0; at < _parts.Length; at++)
        {
            _isCounted &= _plans[at].TryTally(context, _parts[at], _view, out var tally);
            _cost += tally.CostOf(_parts[at].Form, context.Polar);
        }
    }

    // Counts what the elements of a set paint in the view.
    private void TallySet(ElementSet set)
    {
        if (_isCounted && _tallied == (_data, _view, set))
        {
            return;
        }

        (_cost, _tallied, _isCounted) = (default, (_data, _view, set), true);
        for (var at = 0; at < _parts.Length; at++)
        {
            var (part, held) = (_parts[at], set.Parts[at]);
            var edges = new ElementEdges(held.X0, held.Y0, held.X1, held.Y1, held.Values);
            var lines = part.LinesIn(_view, held.OriginX, held.OriginY);
            _cost += ElementTally.Of(part, lines, _view, edges).CostOf(part.Form, isPolar: false);
        }
    }

    // Reads what the series are in the frame. Their colors come with their recordings (TakeLooks).
    private void TakeParts(double scale)
    {
        if (_parts.Length != _plans.Count)
        {
            (_parts, _samples) = (new ElementPart[_plans.Count], new ElementSample?[_plans.Count]);
            _data++;
        }

        IsReady = true;
        for (var at = 0; at < _parts.Length; at++)
        {
            var part = _plans[at].PartOf(scale);
            var held = _parts[at];
            if (part with { Color = held.Color } != held)
            {
                _data++;
            }

            _parts[at] = part with { Color = held.Color };
            IsReady &= _plans[at].IsReady;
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

    private ElementPainter Painter() => new(pool, [.. _parts], _plans[0].NumberColors?.Copy(), strips, ReadsColumns ? _samples : null);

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
            foreach (var plan in CollectionsMarshal.AsSpan(_plans))
            {
                var (x, y) = plan.ExtentFrom(_view.Along.Domain.Origin, _view.Across.Domain.Origin);
                var range = ofX ? x : y;
                if (range.Lower <= range.Upper)
                {
                    (lower, upper) = (Math.Min(lower, range.Lower), Math.Max(upper, range.Upper));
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
