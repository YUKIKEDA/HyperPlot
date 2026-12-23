namespace HyperPlot.Rendering;

/// <summary>
/// Draws into an offscreen render target of any backend and reads it back, as pixels or a PNG (design §7.5). For tests,
/// image output, and the NativeAOT check.
/// </summary>
/// <remarks>One thread at a time uses a renderer and its backend.</remarks>
public sealed class HeadlessRenderer : IDisposable
{
    private readonly IGpuBackend _backend;
    private readonly PlotWorkerPool? _pool;
    private IRenderTarget _target;
    private IRenderTarget? _kept;
    private long _keptGeneration;
    private PlotPlan? _plan;
    private FigurePlan? _figure;
    private bool _disposed;
    private long _tick;

    /// <summary>Initializes a new instance of the <see cref="HeadlessRenderer"/> class with a render target of its own.</summary>
    /// <param name="backend">The backend. Its owner disposes it, after the renderer.</param>
    /// <param name="width">The width in physical pixels, from 1 to 16,384, apart from any screen.</param>
    /// <param name="height">The height in physical pixels, from 1 to 16,384.</param>
    /// <param name="pool">
    /// The pool that builds the pyramids of the plots drawn with <see cref="Render(PlotSpec)"/>, or null for
    /// <see cref="PlotWorkerPool.Shared"/>. Its owner disposes it, after the renderer.
    /// </param>
    /// <param name="scale">
    /// The scale from DIPs to physical pixels that <see cref="Render(PlotSpec)"/> applies to the theme's lengths and the
    /// layers' strokes (1.5 at 150 %, design §4.6); <see cref="Render(RenderList)"/> and <see cref="MeasureText"/> stay in
    /// physical pixels.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">A side is outside 1 to 16,384, or the scale is not finite or not above 0.</exception>
    public HeadlessRenderer(IGpuBackend backend, int width, int height, PlotWorkerPool? pool = null, float scale = 1)
    {
        ArgumentNullException.ThrowIfNull(backend);
        CheckSize(width, height, scale);
        Scale = scale;
        _backend = backend;
        _pool = pool;
        _target = backend.CreateRenderTarget(new RenderTargetDescription(width, height, DepthFormat.Float32));
    }

    /// <summary>Gets the width in physical pixels.</summary>
    public int Width => _target.Description.Width;

    /// <summary>Gets the height in physical pixels.</summary>
    public int Height => _target.Description.Height;

    /// <summary>Gets the scale from DIPs to physical pixels of <see cref="Render(PlotSpec)"/> (design §4.6).</summary>
    public float Scale { get; private set; }

    /// <summary>
    /// Gets the least share of the points the last <see cref="Render(PlotSpec)"/> or <see cref="Render(FigureSpec)"/> drew of
    /// a <see cref="PointDraw.Points"/> layer (design §5.5.2 "`Points` と予算"): 1 when every such layer of every plot drew all
    /// its points in view; below 1 when the layers' points in view needed more than the GPU budget, and each drew the same
    /// first share of every block in view (1/2, 1/4, ..., 1/512); 0 when the budget left no room for a point. The image does
    /// not say so: an application that wants to tell the user reads it. 1 before the first render; a render that throws
    /// leaves it.
    /// </summary>
    public double PointFraction { get; private set; } = 1;

    /// <summary>
    /// Gets a value indicating whether the last <see cref="Render(PlotSpec)"/> or <see cref="Render(FigureSpec)"/> was
    /// provisional (design §5.5.2 "待つ `Render` の印"): true when its last round, the round at the cap on the rounds
    /// included, drew a stand-in for what the budget left out, such as a page of points with no slot on the GPU; for a
    /// figure, when that holds for any of its plots. The image then lacks some points in view. It is the result of the last
    /// render: the pages read already are sent by the next render, which goes on from them. There is no event; an
    /// application that wants to tell the user reads it. False before the first render; a render that throws leaves it,
    /// and <see cref="Render(RenderList)"/> and <see cref="Clear"/> do not change it.
    /// </summary>
    public bool IsProvisional { get; private set; }

    /// <summary>Gets the render target the renderer draws to: <see cref="Interaction.PlotEngine.Target"/>.</summary>
    internal IRenderTarget Target => _target;

    /// <summary>Fills the image with one color.</summary>
    /// <param name="color">The color.</param>
    /// <exception cref="GpuDeviceLostException">The device was lost; the next frame makes it again, and the image is gone.</exception>
    /// <exception cref="InvalidOperationException">After a device loss, the device or the target could not be made again; the next call tries again.</exception>
    /// <exception cref="ObjectDisposedException">The renderer or its backend was disposed.</exception>
    public void Clear(Color color)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _target.Clear(color);
    }

    /// <summary>Draws a list's commands over the image (design §7.5): clear first for a background.</summary>
    /// <param name="list">The commands.</param>
    /// <exception cref="ArgumentNullException"><paramref name="list"/> is null.</exception>
    /// <exception cref="GpuDeviceLostException">The device was lost; the next frame makes it again, and the image is gone.</exception>
    /// <exception cref="InvalidOperationException">After a device loss, the device or the target could not be made again; the next call tries again.</exception>
    /// <exception cref="ObjectDisposedException">The renderer or its backend was disposed.</exception>
    public void Render(RenderList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _backend.Draw(_target, list);
    }

    /// <summary>
    /// Draws a plot over the whole image (design §4.6, §7.5): compiles it against the plot drawn last and does again only
    /// what changed, waits until the indexes are built for the columns' current values, fills the image with the theme's
    /// background, lays out the guides, and draws the lines in the panel and the axes, titles, and legend around it. Once
    /// warm, drawing the same spec again allocates nothing; a new tick label allocates its string and its shaping (row I1
    /// removes that).
    /// </summary>
    /// <param name="plot">The plot. Its columns stay with their owner, who disposes them after the renderer.</param>
    /// <exception cref="ArgumentNullException"><paramref name="plot"/>, one of its members (its theme included), or a layer is null.</exception>
    /// <exception cref="ArgumentException">
    /// The plot does not check (design §4.8): a reference that is default or names another table, a Y, YMin, or YMax column
    /// that is not a <see cref="Column{T}"/>, a layer of a type the plot does not draw, a rule with both X and Y or
    /// neither, a Baseline not finite, a bar's Width not finite and above 0, a CapWidth not finite and at least 0, a step's
    /// Mode not named, a scale that is not one of the position scales of
    /// <see cref="Scale"/>, a domain or a stroke out of range, a time scale over a column that is not a long date-time
    /// column, or an x domain too narrow for the panel's width (in the scale space, or once mapped back to data units). Or
    /// a member of the theme is out of range (design §4.7): a text size not finite, not above 0, or past 512 pixels at the
    /// scale; a width or a length not finite or below 0; a tick spacing not finite or not above 0; a font family or a
    /// locale null or empty.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A learned domain has an end that is not finite, in data units or once the scale maps it (a log scale over a value at
    /// or below 0, design §4.2), or an X column, or a rule's column, decreases or holds NaN. A segment or a rect layer has
    /// more than 131,072 elements (design §5.5.3). A failure to read a column while building its
    /// indexes, or a worker's failure to read a page of a point layer's points (design §5.5.2), is thrown again as it was,
    /// and nothing is drawn. While ticks are chosen (the theme shows axes or a grid): a
    /// time scale's domain reaches outside the years 1 to 9999, a <see cref="TickFormatter"/> or
    /// <see cref="TimeTickFormatter"/> returns false or a length outside 0 to 64, or a default label does not fit 64
    /// characters (design §4.6). Shaping a text failed, or the texts' glyphs need more than 8 atlas pages (design §5.6). An
    /// exception that a user's <see cref="IScale"/>, tick format, or <see cref="IGeom"/> throws comes out as it is. The call
    /// comes from inside a Render of a plan of the same backend, this renderer's own included, on the same thread, such as
    /// from a user's <see cref="IScale"/> (design §8.4 "再入"): nothing of that plan's frame or tick changes.
    /// </exception>
    /// <exception cref="GpuDeviceLostException">The device was lost; the next frame makes it again, and the image is gone.</exception>
    /// <exception cref="ObjectDisposedException">The renderer, its backend, or its pool was disposed.</exception>
    public void Render(PlotSpec plot)
    {
        ArgumentNullException.ThrowIfNull(plot);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // A headless render is a user of the backend's tick with no mark (design §8.4 "tick の始め方"): it joins the tick
        // the engines draw in, or starts a new one when it drew in that tick already. It never skips.
        _backend.Tick.Enter(ref _tick, null);
        Render(plot, [], default(FollowRule));
    }

    /// <summary>
    /// Draws a plot over views (rows I1a, I1b, design §7.1): the engine's frame. Each axis with a view draws its range (§6.2), a
    /// panel each, and an axis with none what the plot follows (row C4b).
    /// </summary>
    internal void Render(PlotSpec plot, ReadOnlySpan<PanelDomains> views, in FollowRule follows)
    {
        ArgumentNullException.ThrowIfNull(plot);
        ObjectDisposedException.ThrowIf(_disposed, this);
        UsePlan();

        // The plan's frame holds every round of a render that waits (design §8.4 "計画のフレーム", "tick の中の段"): a round
        // after the first is a stage of it, which moves no frame of the cache.
        using var planFrame = _backend.Tick.Open(_plan!.Sharing);
        _plan.SetViews(views);
        _plan.SetFollows(follows);

        // A headless image is the same whenever it is drawn: every visible tile of an image is sent, past a frame's budget
        // (design §4.8, row G9). An engine's frame, which does not wait, keeps the budget (Issue #319).
        _backend.Images.Unbounded = Waits;
        try
        {
            var list = _plan.Render(plot);
            using var frame = _backend.BeginFrame();
            _target.Clear(plot.Theme.Background);
            _backend.Draw(_target, list);

            // A render that waits sends what the workers read, ten pages' worth of bytes a round, until the view's pages
            // are on the GPU (design §5.5.2 "ヘッドレス"): the calling thread reads no copy. After each round's draw, whose
            // send freed the room of the reads it sent, it asks again for the reads the round found no room for ("断られた
            // 読みの求め直し"); the engine's frames, which do not wait, do not.
            if (Waits)
            {
                _backend.Images.Points.AskRefused();
            }

            var (rounds, capped, cap) = (1, false, Waits ? RoundCap(plot) : 1);
            while (Waits && _backend.Images.Points.AwaitReads())
            {
                if (rounds >= cap)
                {
                    // The cap on the rounds (design §5.5.2 "ヘッドレス", Issue #688's decision of 2026-11-29): the render
                    // returns with the image drawn last, as the valve below does, and the next render goes on from there.
                    capped = true;
                    break;
                }

                var recordings = _plan.Recordings;
                list = _plan.Render(plot, again: true);
                rounds++;
                if (_plan.Recordings == recordings)
                {
                    // The safety valve (design §5.5.2 "ヘッドレス", Issue #603's decision of 2026-11-27): a round that records
                    // nothing asks for no page and sends none, so the image drawn is the last; the render returns.
                    break;
                }

                _target.Clear(plot.Theme.Background);
                _backend.Draw(_target, list);
                _backend.Images.Points.AskRefused();
            }

            (Rounds, Capped) = (rounds, capped);
            PointFraction = _plan.PointFraction;
            _plan.MarkRounds();
            IsProvisional = _plan.IsProvisional;
        }
        finally
        {
            _backend.Images.Unbounded = false;
        }
    }

    /// <summary>Gets the pool the plans' work runs on (row I3a's selected rows).</summary>
    internal PlotWorkerPool Pool => _pool ?? PlotWorkerPool.Shared;

    /// <summary>Gets the backend's text, which measures what the engine draws over the plot (row I2b).</summary>
    internal TextEngine Text => _backend.Text;

    /// <summary>Opens a frame of the backend: the engine's frame holds the plot, its copies, and what it draws over them.</summary>
    internal FrameScope BeginFrame() => _backend.BeginFrame();

    /// <summary>
    /// Gets the backend's tick (design §8.4): the engine enters its frames into it, and a render of the renderer's own
    /// (<see cref="Render(PlotSpec)"/>, <see cref="Render(FigureSpec)"/>) enters with no mark.
    /// </summary>
    internal FrameTick Tick => _backend.Tick;

    /// <summary>Gets the backend, whose unfinished frames the tick's choice counts (design §8.4 "飛ばすもの").</summary>
    internal IGpuBackend Backend => _backend;

    /// <summary>
    /// Keeps the image drawn so far in a target of the renderer's own (design §5.4, row I2b): the plot, before what the engine
    /// draws over it. The target is made the first time, and again for a new size.
    /// </summary>
    internal void Keep()
    {
        if (_kept is null || _kept.Description != _target.Description)
        {
            _kept?.Dispose();
            _kept = null;
            _kept = _backend.CreateRenderTarget(_target.Description);
        }

        _backend.Copy(_target, _kept);
        _keptGeneration = _backend.DeviceGeneration;
    }

    /// <summary>
    /// Copies the kept image back over the whole target (design §5.4, row I2b), in the frame the caller opened: false, and
    /// nothing copied, when none is kept for the target's size or the device was made again since, which cleared it.
    /// </summary>
    internal bool TryRestore()
    {
        if (_kept is null || _kept.Description != _target.Description || _keptGeneration != _backend.DeviceGeneration)
        {
            return false;
        }

        _backend.Copy(_kept, _target);
        return true;
    }

    /// <summary>Draws a list over the target, as the engine's overlay: nothing for an empty one.</summary>
    internal void DrawOver(RenderList list)
    {
        if (list.Commands.Length > 0)
        {
            _backend.Draw(_target, list);
        }
    }

    /// <summary>
    /// Throws unless a plot checks, as <see cref="Render(PlotSpec)"/> would before it draws (row I1a). What is drawn stays as it
    /// is until <see cref="UsePlan"/>.
    /// </summary>
    internal void Check(PlotSpec plot)
    {
        ArgumentNullException.ThrowIfNull(plot);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var plan = _plan ?? NewPlan();
        try
        {
            plan.Check(plot);
        }
        catch
        {
            if (plan != _plan)
            {
                plan.Dispose();
            }

            throw;
        }

        // The one that checked is the one drawn: a plan's number in the cache is of its making.
        _plan = plan;
    }

    /// <summary>
    /// Throws unless a figure checks, as <see cref="Render(FigureSpec)"/> would before its plots compile (row I1a). What is
    /// drawn stays as it is until <see cref="UseFigure"/>.
    /// </summary>
    internal void Check(FigureSpec figure)
    {
        ArgumentNullException.ThrowIfNull(figure);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var plan = _figure ?? NewFigure();
        try
        {
            _ = plan.Check(figure);
        }
        catch
        {
            if (plan != _figure)
            {
                plan.Dispose();
            }

            throw;
        }

        // The one that checked is the one drawn: a plan's number in the cache is of its making.
        _figure = plan;
    }

    /// <summary>Takes the plans of a figure, releasing the plan of a plot alone.</summary>
    internal void UseFigure()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _plan?.Dispose();
        _plan = null;
        _figure ??= NewFigure();
    }

    /// <summary>Takes the plan of a plot alone, releasing the figure's (design §7.5, row G6c).</summary>
    internal void UsePlan()
    {
        // A plot alone and a figure have plans of their own: the one not drawn any more is released.
        ObjectDisposedException.ThrowIf(_disposed, this);
        _figure?.Dispose();
        _figure = null;
        _plan ??= NewPlan();
    }

    private PlotPlan NewPlan() => new(_pool ?? PlotWorkerPool.Shared, Width, Height, _backend.Text, Scale, _backend.Images) { Waits = Waits };

    private FigurePlan NewFigure() => new(_pool ?? PlotWorkerPool.Shared, Width, Height, _backend.Text, Scale, _backend.Images) { Waits = Waits };

    /// <summary>
    /// Measures a text as <see cref="RenderList.DrawText(string, System.Numerics.Vector2, in TextStyle)"/> draws it with the renderer's backend (design §5.6, §7.5),
    /// through the backend's <see cref="TextEngine"/>, whose cache the next draw of the same text uses. Opens no frame.
    /// </summary>
    /// <param name="text">The text; a line feed starts a new line.</param>
    /// <param name="style">The style; only the font, the size, the weight, and the locale change the size.</param>
    /// <returns>The size in physical pixels.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/>, the font family, or the locale is null.</exception>
    /// <exception cref="ArgumentException">The font family or the locale is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The size is not finite or outside (0, 512], or the weight, an alignment, or the rotation is not a named value.
    /// </exception>
    /// <exception cref="InvalidOperationException">Shaping failed.</exception>
    /// <exception cref="ObjectDisposedException">The renderer was disposed.</exception>
    public TextMetrics MeasureText(string text, in TextStyle style)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _backend.Text.Measure(text, style);
    }

    /// <summary>
    /// Compiles a figure of several plots (design §4.5, §4.8, row G6c), waits until its plots' indexes are built, and draws it
    /// over the whole image: the figure's background, each cell in its plot's background, each plot laid out in its cell as a
    /// plot alone, and the figure's title. Nothing is drawn when a plot throws.
    /// </summary>
    /// <param name="figure">The figure.</param>
    /// <exception cref="ArgumentNullException"><paramref name="figure"/> or a member, a plot, or a cell is null.</exception>
    /// <exception cref="ArgumentException">
    /// The figure does not check (design §4.5): no plot or more than 256, more than 256 panels together, a number of columns,
    /// rows, or a span below 1, a cell outside the grid or over another, a spacing not finite or below 0; or a plot does not
    /// check, as <see cref="Render(PlotSpec)"/> says.
    /// </exception>
    /// <exception cref="InvalidOperationException">A plot fails as <see cref="Render(PlotSpec)"/> says.</exception>
    /// <exception cref="GpuDeviceLostException">The device was lost; the next frame makes it again, and the image is gone.</exception>
    /// <exception cref="ObjectDisposedException">The renderer, its backend, or its pool was disposed.</exception>
    public void Render(FigureSpec figure)
    {
        ArgumentNullException.ThrowIfNull(figure);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // A user of the tick with no mark, as for a plot.
        _backend.Tick.Enter(ref _tick, null);
        Render(figure, null, null);
    }

    /// <summary>
    /// Draws a figure over each plot's views (row I1b, design §7.1) and what its axes with none follow (row C4b): the engine's
    /// frame of a figure.
    /// </summary>
    internal void Render(FigureSpec figure, PanelDomains[][]? views, FollowRule[]? follows)
    {
        ArgumentNullException.ThrowIfNull(figure);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _plan?.Dispose();
        _plan = null;
        _figure ??= new FigurePlan(_pool ?? PlotWorkerPool.Shared, Width, Height, _backend.Text, Scale, _backend.Images) { Waits = Waits };

        // The figure's frame holds every round, as a plot's.
        using var planFrame = _backend.Tick.Open(_figure.Sharing);
        _backend.Images.Unbounded = Waits;
        try
        {
            _figure.Render(figure, views, follows);
            using var frame = _backend.BeginFrame();
            DrawFigure(figure);

            // As for a plot (design §5.5.2 "ヘッドレス"): the plots share the cache's reads, the asks again after each
            // round's draw take the reads every plot found no room for, and the cap counts the Auto layers of all of them.
            if (Waits)
            {
                _backend.Images.Points.AskRefused();
            }

            var (rounds, capped, cap) = (1, false, Waits ? RoundCap(figure) : 1);
            while (Waits && _backend.Images.Points.AwaitReads())
            {
                if (rounds >= cap)
                {
                    // The cap on the rounds, as for a plot.
                    capped = true;
                    break;
                }

                var recordings = Recordings(_figure);
                _figure.Render(figure, views, follows, again: true);
                rounds++;
                if (Recordings(_figure) == recordings)
                {
                    // The safety valve, as for a plot: no plot recorded, so the image drawn is the last.
                    break;
                }

                DrawFigure(figure);
                _backend.Images.Points.AskRefused();
            }

            (Rounds, Capped) = (rounds, capped);
            PointFraction = DrawnFraction(_figure);
            IsProvisional = MarkRounds(_figure);
        }
        finally
        {
            _backend.Images.Unbounded = false;
        }
    }

    private static int Recordings(FigurePlan figure)
    {
        var (plans, count) = (figure.Plans, 0);
        for (var i = 0; i < plans.Count; i++)
        {
            count += plans[i].Recordings;
        }

        return count;
    }

    /// <summary>
    /// Returns the most rounds a render of a plot that waits draws (design §5.5.2 "ヘッドレス", Issue #688's decision of
    /// 2026-11-29, and Issue #742's decision 5): <see cref="MaxRounds"/> when a test set it; else 4 × ⌈the cache's budget ÷
    /// the bytes the reads hold at once⌉ + the plot's point layers drawn with <see cref="PointDraw.Auto"/> + 2: 142 and the
    /// Auto layers at <see cref="ResidencyCache.DefaultBudget"/>. A round sends what the round before read and asks again
    /// for the reads it refused once its send freed their room, so a round sends the reads' bytes (40 pages in 5 rounds,
    /// and 1e8 points in view in 21, Issue #694); the cap is above the rounds that fill the budget, send it all again at
    /// another step, and let each Auto layer back one a round, with as many again to spare.
    /// </summary>
    internal int RoundCap(PlotSpec plot) => MaxRounds ?? Cap(_backend.Images.Budget, AutoLayers(plot));

    /// <summary>Returns the most rounds a render of a figure that waits draws: as for a plot, with the Auto layers of all its plots.</summary>
    internal int RoundCap(FigureSpec figure) => MaxRounds ?? Cap(_backend.Images.Budget, AutoLayers(figure));

    private static int Cap(long budget, int autoLayers) =>
        (int)Math.Min(int.MaxValue, (4 * ((budget / PointPages.ReadBytes) + (budget % PointPages.ReadBytes > 0 ? 1 : 0))) + autoLayers + 2L);

    // The point layers of a plot drawn with Auto, which the cap counts.
    private static int AutoLayers(PlotSpec plot)
    {
        var (layers, count) = (plot.Layers, 0);
        for (var i = 0; i < layers.Count; i++)
        {
            count += layers[i] is PointLayerSpec { Draw: PointDraw.Auto } ? 1 : 0;
        }

        return count;
    }

    // The same over every plot of a figure.
    private static int AutoLayers(FigureSpec figure)
    {
        var count = 0;
        for (var i = 0; i < FigurePlan.PlotCount(figure); i++)
        {
            count += AutoLayers(FigurePlan.PlotAt(figure, i));
        }

        return count;
    }

    // The least share of the figure's plots drawn: a cell under a pixel draws no plot.
    private static double DrawnFraction(FigurePlan figure)
    {
        var (plans, least) = (figure.Plans, 1.0);
        for (var i = 0; i < figure.Drawn; i++)
        {
            least = Math.Min(least, plans[i].PointFraction);
        }

        return least;
    }

    // Marks each drawn plot after the last round and returns whether any is provisional (design §5.5.2 "待つ `Render` の
    // 印"): the same OR as the engine's. A cell under a pixel draws no plot, and so marks none.
    private static bool MarkRounds(FigurePlan figure)
    {
        var (plans, provisional) = (figure.Plans, false);
        for (var i = 0; i < figure.Drawn; i++)
        {
            plans[i].MarkRounds();
            provisional |= plans[i].IsProvisional;
        }

        return provisional;
    }

    private void DrawFigure(FigureSpec figure)
    {
        _target.Clear(figure.Theme.Background);
        _backend.Draw(_target, _figure!.List);
        for (var i = 0; i < _figure.Drawn; i++)
        {
            _backend.Draw(_target, _figure.Plans[i].List);
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether a render waits for the indexes and the workers' results, so that the image is
    /// the same whenever it is drawn (design §4.8), or draws what is there (the engine's frame, row W1b1): true unless the
    /// engine sets it. Set on the plans the renderer holds.
    /// </summary>
    internal bool Waits
    {
        get;
        set
        {
            field = value;
            _plan?.Waits = value;
            _figure?.Waits = value;
        }
    } = true;

    /// <summary>
    /// Gets or sets the most rounds a render that waits draws, 1 or more, in place of the cap the cache's budget and the
    /// Auto layers set (<see cref="RoundCap(PlotSpec)"/>); null for that cap. Tests only.
    /// </summary>
    internal int? MaxRounds { get; set; }

    /// <summary>
    /// Gets the rounds the last render drew, a round that kept its list too: 1 for a render that does not wait; a render
    /// that throws leaves it. Tests only.
    /// </summary>
    internal int Rounds { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the last render ended at the cap on its rounds (<see cref="RoundCap(PlotSpec)"/>)
    /// while the reads asked for another: its image is the last round's, and the next render goes on from there. A render
    /// that throws leaves it. Tests only.
    /// </summary>
    internal bool Capped { get; private set; }

    /// <summary>Gets the compiled plot, or null before the first <see cref="Render(PlotSpec)"/>. Tests only.</summary>
    internal PlotPlan? Plan => _plan;

    /// <summary>Gets the compiled figure, or null while the renderer draws a plot alone (row G6c). Tests only.</summary>
    internal FigurePlan? Figure => _figure;

    /// <summary>Reads the image as RGBA, top row first, alpha not premultiplied. Allocates nothing after the first call.</summary>
    /// <param name="destination">At least Width · Height · 4 bytes.</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is too short.</exception>
    /// <exception cref="GpuDeviceLostException">The device was lost; the next frame makes it again, and the image is gone.</exception>
    /// <exception cref="InvalidOperationException">After a device loss, the device or the target could not be made again; the next call tries again.</exception>
    /// <exception cref="ObjectDisposedException">The renderer or its backend was disposed.</exception>
    public void ReadPixels(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _target.ReadPixels(destination);
    }

    /// <summary>
    /// Writes the image as a PNG: RGBA, 8 bits, with the sRGB chunk (design §7.5). Allocates one image of pixels
    /// (Width · Height · 4 bytes), a 64 KiB buffer, and one row.
    /// </summary>
    /// <param name="stream">Where the PNG goes; it need not seek.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="GpuDeviceLostException">The device was lost; the next frame makes it again, and the image is gone.</exception>
    /// <exception cref="InvalidOperationException">After a device loss, the device or the target could not be made again; the next call tries again.</exception>
    /// <exception cref="ObjectDisposedException">The renderer or its backend was disposed.</exception>
    public void WritePng(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var pixels = new byte[Width * Height * 4];
        _target.ReadPixels(pixels);
        PngWriter.Write(stream, pixels, Width, Height);
    }

    /// <summary>
    /// Changes the target's size and the scale for <see cref="Interaction.PlotEngine.Resize"/> (design §7.1, row W1a): a new target
    /// only for a new size, and the plans keep their pyramids and lay out again at the next render. A renderer of its own
    /// keeps its scale (§7.5); the engine is the one caller.
    /// </summary>
    internal void Resize(int width, int height, float scale)
    {
        CheckSize(width, height, scale);
        if (width != Width || height != Height)
        {
            // The new target first: if it fails, the renderer keeps the old one and its size.
            var target = _backend.CreateRenderTarget(new RenderTargetDescription(width, height, DepthFormat.Float32));
            _target.Dispose();
            _target = target;
            _kept?.Dispose();
            _kept = null;
        }

        Scale = scale;
        _plan?.SetTarget(width, height, scale);
        _figure?.SetTarget(width, height, scale);
    }

    /// <summary>Throws unless the sides are from 1 to 16,384 and the scale is finite and above 0.</summary>
    private static void CheckSize(int width, int height, float scale)
    {
        // Checked here too, so that the exception names the caller's argument, not the backend's description.
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, RenderTargetDescription.MaxSide);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, RenderTargetDescription.MaxSide);
        if (!float.IsFinite(scale) || scale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "The scale is finite and above 0.");
        }
    }

    /// <summary>
    /// Releases the renderer's render target and the pyramids of the plot drawn last. The backend, the pool, and the
    /// columns stay with their owners.
    /// </summary>
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _plan?.Dispose();
            _figure?.Dispose();
            _kept?.Dispose();
            _target.Dispose();
        }
    }
}
