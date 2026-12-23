namespace HyperPlot;

/// <summary>
/// The choice between the elements and the density of a layer (design §5.5.3 "行 R3e3 の大きなデータの道", "塗る画素と記録の
/// 時間", Issue #504 Decisions 7, 12, 26, 31, Issue #829), one for all of its series in all panels: the elements in view,
/// summed over them, against <see cref="LayerPlan.MaxElements"/>, and then the predicted time of drawing them, which the
/// frame's budget sums with that of the other layers (<see cref="PointBudget"/>). On a polar panel, which has no density,
/// the step at which the elements are thinned.
/// </summary>
/// <remarks>The frame's thread only, but for the exact count, which a worker makes. A frame that starts none allocates nothing.</remarks>
/// <param name="layer">The layer's number in the spec: a tie of the budget is broken by it.</param>
/// <param name="pool">The pool that counts exactly.</param>
internal sealed class ElementLayer(int layer, PlotWorkerPool pool) : BudgetLayer(layer)
{
    private readonly List<ElementPanel> _panels = [];
    private readonly List<(ElementPart Part, PictureView View)> _seen = [];
    private readonly List<(ElementPart Part, PictureView View)> _counted = [];
    private Task<long>? _counting;
    private long _exact = -1;
    private long _stage = -1;
    private ElementDraw _asked;
    private ElementDraw _draw;
    private bool _isPolar;
    private bool _waits;
    private bool _samples;

    /// <summary>
    /// Gets a value indicating whether the panels draw pictures: the choice is a density, or a series has no index yet, and a
    /// sample stands for the elements (design §5.5.3 "索引ができるまで").
    /// </summary>
    public bool ShowsDensity => Density || _samples;

    /// <summary>
    /// Gets a value indicating whether the choice is the frame's own: <see langword="false"/> while a worker counts or reads
    /// the elements that decide it, and the choice before stands.
    /// </summary>
    public bool IsSettled { get; private set; } = true;

    /// <summary>Gets the step at which a polar panel thins the elements: 1 draws every row.</summary>
    public int Every { get; private set; } = 1;

    /// <inheritdoc />
    internal override bool StandsIn
    {
        get
        {
            foreach (var panel in _panels)
            {
                if (panel.ShowsElements)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Enters the layer into the frame's budget with a panel whose series were scanned, before any layer records.</summary>
    /// <param name="context">The recording.</param>
    /// <param name="panel">The panel.</param>
    /// <param name="draw">What the layer asks for.</param>
    /// <param name="waits">Whether the frame waits for the workers.</param>
    public void Enter(RecordContext context, ElementPanel panel, ElementDraw draw, bool waits)
    {
        if (_stage != context.Images.Stage)
        {
            _panels.Clear();
            (_stage, _asked, _waits, _isPolar) = (context.Images.Stage, draw, waits, context.Polar);
            (TimeScale, Plot) = (context.GpuTimeScale, context.Plot);
            context.Budget.Enter(this);
        }

        _panels.Add(panel);
    }

    /// <inheritdoc />
    internal override Share Gather(long frame)
    {
        if (_draw != _asked)
        {
            // Another way to draw forgets the choice before, as a point layer's does.
            (_draw, Density, Why, Every) = (_asked, false, Reason.None, 1);
            ForgetTrial();
        }

        (WasDensity, MayReturn, IsSettled, _samples) = (Density, true, true, false);
        (Terms, TermsAtFour, CpuTime, LastTime) = (0, 0, 0, 0);
        Role =
            _isPolar ? Thin()
            : IsReady() ? Read()
            : Share.None;
        return Role;
    }

    /// <inheritdoc />
    /// <remarks>Of a layer without an index too: the density of one that goes over 131,072 elements is there from the start.</remarks>
    internal override void Follow(BudgetLayer layer, long frame)
    {
        base.Follow(layer, frame);
        if (layer is ElementLayer drawn)
        {
            (_draw, Density, Why, Every) = (drawn._draw, drawn.Density, drawn.Why, drawn.Every);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// By its count, and to a density by its own time: the layer it replaces is in the frame's sum in its place. It does not go
    /// back to the elements by its time: that takes the whole sum, and the trials and the waits, which are the frame's own
    /// choice once it is drawn. By its own time alone it would leave the density that the layer drawn is for the sum, at
    /// every replacement.
    /// </remarks>
    internal override void ChooseAside(long frame)
    {
        if (Gather(frame) == Share.Summed && PredictedTime.Reaches(LastTime))
        {
            Hold(Reason.Time);
        }
    }

    /// <inheritdoc />
    internal override double? DrawnTerms(int perHalving) => Terms;

    /// <summary>
    /// Returns the step of a polar layer for a frame (design §5.5.3 "polar の要素を間引く"): a power of two, so that the elements
    /// of a step are among those of the one before it. The least whose time is under <see cref="PredictedTime.Threshold"/>;
    /// a smaller one than the frame before had only when its time is under 0.8 times that.
    /// </summary>
    /// <param name="current">The step of the frame before.</param>
    /// <param name="cost">The time of drawing every element.</param>
    /// <param name="timeScale">The machine's time scale.</param>
    internal static int NextStep(int current, in ElementCost cost, double timeScale)
    {
        var step = Least(cost, timeScale, 1);
        return step >= current ? step : Math.Min(current, Least(cost, timeScale, Back));

        static int Least(in ElementCost cost, double timeScale, double share)
        {
            var step = 1;
            while (step < LayerPlan.MaxElements && TimeAt(step, cost, timeScale) >= share * PredictedTime.Threshold)
            {
                step *= 2;
            }

            return step;
        }
    }

    private static double TimeAt(int step, in ElementCost cost, double timeScale) =>
        (timeScale * (PredictedTime.Fixed + (cost.Gpu / step))) + (cost.Cpu / step);

    // Whether every series can be counted. One of many elements cannot before its index is there, and is drawn from a sample.
    private bool IsReady()
    {
        foreach (var panel in _panels)
        {
            if (!panel.IsReady)
            {
                _samples = !panel.ReadsColumns;
                return false;
            }
        }

        return true;
    }

    private Share Read()
    {
        var hasIndex = !_panels[0].ReadsColumns;
        if (hasIndex && !FitsByCount())
        {
            return Share.None;
        }

        if (!TryCost(out var cost))
        {
            // The elements of the view are being read: what the layer drew stands.
            IsSettled = !hasIndex;
            return Share.None;
        }

        (Terms, TermsAtFour, CpuTime) = (cost.Gpu, cost.Gpu, cost.Cpu);
        LastTime = TimeAt(1, cost, TimeScale);
        return Share.Summed;
    }

    // A polar panel's elements are thinned until they are in time: its layer is counted, and never a density.
    private Share Thin()
    {
        Density = false;
        if (!TryCost(out var cost))
        {
            return Share.None;
        }

        Every = NextStep(Every, cost, TimeScale);
        (Terms, LastTime) = (cost.Gpu / Every, TimeAt(Every, cost, TimeScale));
        return Share.Counted;
    }

    private bool TryCost(out ElementCost cost)
    {
        cost = default;
        var isKnown = true;
        foreach (var panel in _panels)
        {
            isKnown &= panel.TryCost(_waits, out var one);
            cost += one;
        }

        return isKnown;
    }

    // Compares the elements in view with the most drawn one by one; false for a layer that is a density by them or by its spec.
    private bool FitsByCount()
    {
        if (_draw == ElementDraw.Density)
        {
            Density = true;
            return false;
        }

        _seen.Clear();
        var bound = 0L;
        foreach (var panel in _panels)
        {
            foreach (ref readonly var part in panel.Parts)
            {
                var view = panel.View;
                var (pixelX, pixelY) = PixelOf(part, view);
                bound += part.Snapshot!.CountAtMost(
                    part.RectOf(view, 0, view.Along.Size, 0, view.Across.Size),
                    pixelX,
                    pixelY,
                    LayerPlan.MaxElements,
                    default
                ).Elements;
                _seen.Add((part, view));
            }
        }

        var byCount = Density && Why != Reason.Time;
        var fits =
            _draw == ElementDraw.Auto
                ? bound <= (byCount ? (long)(LayerPlan.MaxElements * Back) : LayerPlan.MaxElements)
                : bound <= LayerPlan.MaxElements || FitsExactly(byCount);
        if (!fits)
        {
            Hold(Reason.CountOrBudget);
        }
        else if (byCount)
        {
            // Back by the count alone: whether there is time for the elements is asked as of one that draws them.
            (Density, WasDensity) = (false, false);
        }

        return fits;
    }

    // The bound is past the limit: the exact count decides, once a worker has made it for these views (Decisions 26 and 31).
    private bool FitsExactly(bool byCount)
    {
        Take();
        if (!Matches() && _counting is null)
        {
            _counted.Clear();
            _counted.AddRange(_seen);
            _counting = CountExact(pool, [.. _seen]);
            if (_waits)
            {
                _ = _counting.GetAwaiter().GetResult();
                Take();
            }
        }

        if (Matches())
        {
            return _exact <= LayerPlan.MaxElements;
        }

        // Until then the layer stays as it was drawn, a density at first: that is what a view of many elements ends as.
        IsSettled = false;
        return !byCount && _exact >= 0;

        void Take()
        {
            if (_counting is { IsCompleted: true } done)
            {
                (_counting, _exact) = (null, done.GetAwaiter().GetResult());
            }
        }

        bool Matches()
        {
            if (_counting is not null || _exact < 0 || _counted.Count != _seen.Count)
            {
                return false;
            }

            for (var i = 0; i < _seen.Count; i++)
            {
                if (_seen[i].View != _counted[i].View || !ReferenceEquals(_seen[i].Part.Snapshot, _counted[i].Part.Snapshot))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static async Task<long> CountExact(PlotWorkerPool pool, (ElementPart Part, PictureView View)[] parts)
    {
        foreach (var (part, _) in parts)
        {
            _ = part.Snapshot!.TryAddReference();
        }

        try
        {
            var counts = new long[parts.Length];
            await pool.RunChunks(
                    parts.Length,
                    at =>
                    {
                        var (part, view) = parts[at];
                        var rect = part.RectOf(view, 0, view.Along.Size, 0, view.Across.Size);
                        counts[at] = part.Snapshot!.CountExact(rect, LayerPlan.MaxElements, default).Elements;
                    },
                    first: true
                )
                .ConfigureAwait(false);
            return counts.Sum();
        }
        finally
        {
            foreach (var (part, _) in parts)
            {
                part.Snapshot!.Release();
            }
        }
    }

    // The length of a pixel on each axis of the snapshot's space.
    private static (double X, double Y) PixelOf(in ElementPart part, in PictureView view)
    {
        var lines = part.LinesIn(view, 0, 0);
        return (lines.SlopeX == 0 ? 0 : Math.Abs(1 / lines.SlopeX), lines.SlopeY == 0 ? 0 : Math.Abs(1 / lines.SlopeY));
    }
}
