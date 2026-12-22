namespace HyperPlot;

/// <summary>
/// The choice between the elements and the density of a layer (design §5.5.3 "行 R3e3 の大きなデータの道", Issue #504 Decisions 7,
/// 12, 26, 31), one for all of its series in all panels: the bound of the elements in view, summed over them, against
/// <see cref="LayerPlan.MaxElements"/>.
/// </summary>
/// <remarks>The frame's thread only, but for the exact count, which a worker makes. A frame that starts none allocates nothing.</remarks>
internal sealed class ElementLayer
{
    private readonly List<(ElementPart Part, PictureView View)> _seen = [];
    private readonly List<(ElementPart Part, PictureView View)> _counted = [];
    private Task<long>? _counting;
    private long _exact = -1;
    private long _stage = -1;
    private long _bound;
    private bool _chosen;
    private ElementDraw _draw;

    /// <summary>Gets a value indicating whether the layer is drawn as a density.</summary>
    public bool IsDensity { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the choice is the frame's own: <see langword="false"/> while a worker counts the
    /// elements that <see cref="ElementDraw.Elements"/> asks for, and the choice before stands.
    /// </summary>
    public bool IsSettled { get; private set; } = true;

    /// <summary>Adds the elements that a series shows in a panel, before any layer of the frame records.</summary>
    /// <param name="stage">The number of the frame.</param>
    /// <param name="part">The series, with its snapshot.</param>
    /// <param name="view">The panel's view.</param>
    public void Scan(long stage, in ElementPart part, in PictureView view)
    {
        if (stage != _stage)
        {
            (_stage, _bound, _chosen) = (stage, 0, false);
            _seen.Clear();
        }

        var rect = part.RectOf(view, 0, view.Along.Size, 0, view.Across.Size);
        var (pixelX, pixelY) = PixelOf(part, view);
        _bound += part.Snapshot!.CountAtMost(rect, pixelX, pixelY, LayerPlan.MaxElements, default).Elements;
        _seen.Add((part, view));
    }

    /// <summary>Chooses once a frame, after every series was scanned.</summary>
    /// <param name="draw">What the layer asks for.</param>
    /// <param name="pool">The pool that counts exactly.</param>
    /// <param name="waits">Whether the frame waits for that count.</param>
    public void Choose(ElementDraw draw, PlotWorkerPool pool, bool waits)
    {
        if (_chosen)
        {
            return;
        }

        // Another way to draw forgets the choice before, as a point layer's does.
        (_chosen, IsSettled, IsDensity, _draw) = (true, true, IsDensity && _draw == draw, draw);
        switch (draw)
        {
            case ElementDraw.Density:
                IsDensity = true;
                break;
            case ElementDraw.Auto:
                IsDensity = _bound > (IsDensity ? (long)(LayerPlan.MaxElements * DensitySwitch.Back) : LayerPlan.MaxElements);
                break;
            default:
                if (_bound <= LayerPlan.MaxElements)
                {
                    IsDensity = false;
                    break;
                }

                Count(pool, waits);
                break;
        }
    }

    // The bound is past the limit: the exact count decides, once a worker has made it for these views (Decisions 26 and 31).
    private void Count(PlotWorkerPool pool, bool waits)
    {
        Take();
        if (!Matches() && _counting is null)
        {
            _counted.Clear();
            _counted.AddRange(_seen);
            _counting = CountExact(pool, [.. _seen]);
            if (waits)
            {
                _ = _counting.GetAwaiter().GetResult();
                Take();
            }
        }

        if (Matches())
        {
            IsDensity = _exact > LayerPlan.MaxElements;
            return;
        }

        // Until then the layer stays as it was drawn, a density at first: that is what a view of many elements ends as.
        (IsSettled, IsDensity) = (false, IsDensity || _exact < 0);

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
