using System.Globalization;
using System.Numerics;
using System.Text;
using HyperPlot.Rendering;

namespace HyperPlot.Interaction;

/// <summary>
/// The engine of an interactive plot or figure (design §6, §7.1, rows I1a and I1b): it keeps a spec, the views, and the
/// tools, takes the input a host passes, and draws only when something changed. A host draws a frame with
/// <see cref="RenderFrame"/> when <see cref="FrameRequested"/> comes, at its own time to draw.
/// </summary>
/// <remarks>
/// <para>
/// Call it from the thread that made it, the host's UI thread; a call from another thread throws
/// <see cref="InvalidOperationException"/>. Input is handled at once on that thread, and time comes from the engine's
/// <see cref="TimeProvider"/> and the events' timestamps only (design §6.6), so that a sequence of input and a sequence of
/// time give the same views, notices, and frames each time.
/// </para>
/// <para>
/// Each panel has a view of its x and y scales and of its secondary x and y scales (row I1b). A facet's panels share the
/// view of a shared axis; each plot of a figure has its own views and history. A pointer's press picks the plot a drag goes
/// to, a wheel goes to the plot under the cursor, and a key to the plot last operated on (design §6.2).
/// </para>
/// <para>
/// <see cref="RenderFrame"/> waits for the plot's indexes as <see cref="HeadlessRenderer"/> does; row W1 draws what is
/// there and tells the host instead. The size of the target and its scale are fixed (row W1 changes them).
/// </para>
/// </remarks>
public sealed partial class PlotEngine : IDisposable
{
    private readonly HeadlessRenderer _renderer;
    private readonly int _thread;
    private readonly ToolContext _context;
    private readonly ViewProposal _proposal = new();
    private readonly RenderList _overlay = new();
    private readonly char[] _tooltip = new char[HoverTool.TooltipLength];

    // The tooltip shaped outside the shaping cache: it is new in most frames of a hover (Issue #378).
    private readonly OwnedText _tooltipShaped = new();
    private readonly List<(float X, float Y, float Width, float Height)> _lassoFill = [];
    private readonly List<(PanelId Panel, Selection2D Selection, int Start, int Count)> _lassoKeys = [];
    private PlotState[] _states = [];
    private PanelDomains[][] _shownViews = [];
    private PlotSpec? _plot;
    private FigureSpec? _figure;

    // The spec whose frame came last: its layout is what the pixels and the views are read by, until that of one set since.
    private PlotSpec? _drawnPlot;
    private FigureSpec? _drawnFigure;
    private bool _drawn;
    private bool _frameRequested;

    // The last drawing tick of the backend's engines this engine joined (design §7.1 "tick を飛ばす").
    private long _tick;
    private bool _inGesture;
    private PanelId _active;
    private ViewChangeReason _reason = ViewChangeReason.Code;
    private IPlotTool? _captured;
    private PointerEvent _press;
    private HitArea _pressArea;
    private bool _pressed;
    private bool _dragging;
    private PointerEvent _lastClick;
    private bool _hasLastClick;
    private TextWriter? _recording;
    private long _lastRecorded;
    private bool _disposed;
    private bool _quietLinks;

    // The last zoom (design §6.2, Issue #633): its panel, pixel, and shares of the primary and the secondary scales, and the
    // view it left, an axis that follows as none, so that new rows do not drop the shares. A zoom at that pixel over that view
    // takes those shares again; a resize or a new spec drops them.
    private bool _zoomPinned;
    private PanelId _zoomPanel;
    private Vector2 _zoomPixel;
    private ((double X, double Y) Primary, (double X, double Y) Secondary) _zoomShares;
    private PanelDomains _zoomView;

    // The hover (design §6.5, row I2b): the tool that hovers, where, and the hits; a buffer for the next hits and the tooltip.
    private SeriesHit[] _hover = new SeriesHit[16];
    private SeriesHit[] _hits = new SeriesHit[16];
    private int _hoverCount;
    private HoverTool? _hoverTool;
    private Vector2 _hoverPixel;
    private bool _hovered;

    // The selections (design §6.4, row I3a): one a plot, and each lasso's fill as rects of the last layout, a panel's run.
    private Selection2D?[] _selections = [];

    // A number a plot that grows each time its selection changes, or a link stands it on more of its panels (row R3c).
    private long[] _selectionVersions = [];

    // The kept layer (design §5.4, row I2b): what the plot drew last, kept by the renderer, and what it was drawn from. The
    // selections' versions count only for the plots whose point layers highlight a selection in it (row R3c).
    private bool _kept;
    private object? _keptSpec;
    private float _keptScale;
    private double _keptGpuTimeScale;
    private long _keptVersions;
    private long _keptSelections;
    private long _drawnSelections;
    private PanelDomains[][] _keptViews = [];

    /// <summary>Initializes a new instance of the <see cref="PlotEngine"/> class with a target of its own.</summary>
    /// <param name="backend">The backend that draws.</param>
    /// <param name="width">The target's width in device pixels.</param>
    /// <param name="height">The target's height in device pixels.</param>
    /// <param name="scale">The scale from device-independent to device pixels, as <see cref="HeadlessRenderer"/>'s.</param>
    /// <param name="pool">The pool that builds the indexes; null for <see cref="PlotWorkerPool.Shared"/>.</param>
    /// <param name="time">The time of the animations; null for <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="backend"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A size is out of range, or the scale is not finite and above 0.</exception>
    public PlotEngine(IGpuBackend backend, int width, int height, float scale = 1, PlotWorkerPool? pool = null, TimeProvider? time = null)
    {
        // The engine's frame does not wait for the indexes or the workers (invariant 7, row W1b1).
        _renderer = new HeadlessRenderer(backend, width, height, pool, scale) { Waits = false };
        Time = time ?? TimeProvider.System;
        _thread = Environment.CurrentManagedThreadId;
        _context = new ToolContext(this);
        Views = new ViewOperations(this);
        Links = new LinkGroups(this);
    }

    /// <summary>Occurs when the engine needs a frame: once until <see cref="RenderFrame"/> draws it.</summary>
    public event Action? FrameRequested;

    /// <summary>Occurs when a view changes (design §6.2): once a panel and change, with the view it goes to.</summary>
    public event ViewChangedHandler? ViewChanged;

    /// <summary>
    /// Occurs at the end of a <see cref="RenderFrame"/> whose frame is provisional when the one before was not, or the other
    /// way (design §4.8, invariant 4, row W1b1): once each time <see cref="IsProvisional"/> changes.
    /// </summary>
    public event Action? ProvisionalChanged;

    /// <summary>
    /// Occurs when the hover's hits change (design §6.5, row I2b): a move to another row or series, the pointer leaving the
    /// panel or the target, a tool taking the pointer, or a frame drawn again that finds other hits at the same pixel. The
    /// same hits at another distance do not make it occur.
    /// </summary>
    public event Action? HoverChanged;

    /// <summary>
    /// Occurs in a <see cref="RenderFrame"/> that finds a layer's work failed (design §4.8, row W1b1): once a failure. The
    /// frame does not throw it; the layer is not drawn until one of its columns' versions moves, and is then tried again.
    /// </summary>
    public event WorkFailedHandler? WorkFailed;

    /// <summary>
    /// Gets a value indicating whether the last frame was provisional (design §4.8, row W1b1): drawn before the indexes and
    /// the workers' results were all there, so that a coarser picture stood in for them. While it is, each frame asks for the
    /// next. A layer that failed does not make the frame provisional.
    /// </summary>
    public bool IsProvisional { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the last <see cref="RenderFrame"/> skipped its tick (design §7.1 "tick を飛ばす"):
    /// the backend had two closed outermost frames or more the GPU had not finished (<see cref="IGpuBackend.FramesInFlight"/>),
    /// or another engine of the same backend chose so for the same tick, and the engine had drawn a frame before (its first
    /// frame never skips). Such a frame records, draws, and sends nothing, moves
    /// no animation, leaves the target, <see cref="IsProvisional"/>, the hover, and the kept plot as they were, and asks for
    /// the frame again. False after a frame that drew, and after one with no spec. A host that wraps the engine's frame in an
    /// outermost frame of its own reads it, and does not show the target when it is true.
    /// </summary>
    public bool LastFrameSkipped { get; private set; }

    /// <summary>
    /// Gets the least share of the points the last frame that drew the plot or the figure drew of a
    /// <see cref="PointDraw.Points"/> layer, every plot's (design §5.5.2 "`Points` と予算", §7.1), as
    /// <see cref="HeadlessRenderer.PointFraction"/>: 1 when every such layer drew all its points in view; below 1 when their
    /// points in view need more than the GPU budget, and each draws the same first share of every block in view (1/2, 1/4,
    /// ..., 1/512); 0 when the budget leaves no room for a point. The frame is not provisional for it: once the pages are
    /// sent at the share, the engine asks for no more frames, and the picture does not say so. An application that wants to
    /// tell the user reads it after <see cref="RenderFrame"/>. Another engine that shares the backend has a value of its own.
    /// </summary>
    public double PointFraction => _renderer.PointFraction;

    /// <summary>
    /// Gets or sets a value indicating whether the frames wait for the indexes and the workers' results, as a headless render
    /// does (design §4.8). Tests only: the tests of the interaction draw what a frame that waited would, whatever the
    /// workers' speed.
    /// </summary>
    internal bool WaitsForIndexes
    {
        get => _renderer.Waits;
        set => _renderer.Waits = value;
    }

    /// <summary>Gets the operations on the views.</summary>
    public ViewOperations Views { get; }

    /// <summary>
    /// Gets the hits of the hover (design §6.5, row I2b): what <see cref="HitTest"/> answered at the pointer with the
    /// <see cref="HoverTool"/>'s settings, at the last move or the last frame drawn again; empty when no tool hovers or the
    /// pointer is outside a panel. Valid until the next input or frame; read it on the engine's thread. Allocates nothing.
    /// </summary>
    public ReadOnlySpan<SeriesHit> Hover => _hover.AsSpan(0, _hoverCount);

    /// <summary>
    /// Occurs when a plot's selection changes (design §6.4, row I3a): a new one, points added, cleared, or dropped for a spec
    /// whose mapping changed. The argument is the plot's number. When <see cref="SetPlot"/> or <see cref="SetFigure"/> starts
    /// anew, it is told before the change, and the calls still answer for the plots drawn; a selection made then goes with them.
    /// </summary>
    public event Action<int>? SelectionChanged;

    /// <summary>Gets the bindings, in the order the engine tries them: the defaults to start with.</summary>
    public InputBindings Bindings { get; } = InputBindings.CreateDefault();

    /// <summary>Gets the application's constraints of the views, in the order the engine applies them (design §6.2).</summary>
    public List<IViewConstraint> Constraints { get; } = [];

    /// <summary>Gets the settings of the interaction.</summary>
    public InteractionOptions Options { get; } = new();

    /// <summary>Gets the time of the animations.</summary>
    public TimeProvider Time { get; }

    /// <summary>
    /// Gets the render target the engine draws to (design §7.1): a host copies it to its display after each
    /// <see cref="RenderFrame"/>. <see cref="Resize"/> replaces it when the size changes.
    /// </summary>
    public IRenderTarget Target => _renderer.Target;

    /// <summary>Gets the target's width in device pixels.</summary>
    public int Width => _renderer.Width;

    /// <summary>Gets the target's height in device pixels.</summary>
    public int Height => _renderer.Height;

    /// <summary>Gets the scale from device-independent to device pixels.</summary>
    public float Scale => _renderer.Scale;

    internal bool CanGoBack => Active() is { } state && state.Position > 0;

    internal bool CanGoForward => Active() is { } state && state.Position < state.Count - 1;

    internal Theme CurrentTheme => _plot?.Theme ?? _figure?.Theme ?? Theme.Light;

    /// <summary>Gets the plan of the plot drawn. Tests only.</summary>
    internal PlotPlan? Plan => _plot is null ? null : _renderer.Plan;

    /// <summary>Gets the plan of the figure drawn. Tests only.</summary>
    internal FigurePlan? Figure => _figure is null ? null : _renderer.Figure;

    /// <summary>Gets the tool that holds the pointer. Tests only.</summary>
    internal IPlotTool? Captured => _captured;

    /// <summary>Gets the number of entries of the history of the plot last operated on and the place in it. Tests only.</summary>
    internal (int Count, int Position) History => Active() is { } state ? (state.Count, state.Position) : (1, 0);

    /// <summary>Gets the panel last operated on: the one keys go to (row I1b). Tests only.</summary>
    internal PanelId ActivePanel => _active;

    /// <summary>
    /// Gets the number of plots drawn: 1 for a plot, a figure's plots when its cells are drawn, 0 before the first frame.
    /// </summary>
    private int PlotCount =>
        !_drawn ? 0
        : _plot is not null ? 1
        : _renderer.Figure?.Drawn ?? 0;

    /// <summary>Sets the plot to draw (design §7.1). The spec is checked now; it is compiled at the next frame.</summary>
    /// <param name="plot">The plot.</param>
    /// <exception cref="ArgumentNullException"><paramref name="plot"/> or a member is null.</exception>
    /// <exception cref="ArgumentException">The plot does not check, as <see cref="HeadlessRenderer.Render(PlotSpec)"/> says.</exception>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    /// <exception cref="ObjectDisposedException">The engine was disposed.</exception>
    public void SetPlot(PlotSpec plot)
    {
        CheckThread();
        _renderer.Check(plot);
        if (StartsAnew(plotAlone: true, 1))
        {
            LeavePlots();
        }

        // Asked again: what LeavePlots tells may have set another.
        _renderer.UsePlan();
        if (StartsAnew(plotAlone: true, 1))
        {
            NewStates(1);
        }

        (_plot, _figure) = (plot, null);
        DrawsAppendableTable = plot.Data.Rows is not null;
        _kept = false;
        _zoomPinned = false;
        RequestFrame();
    }

    /// <summary>
    /// Sets a figure of several plots to draw (design §7.1, rows G6c and I1b): each plot keeps views and a history of its
    /// own. The figure is checked now (design §4.5); its plots are compiled and checked at the next frame. A figure of as many
    /// plots as the one before keeps their views where the plots' mappings stay, as <see cref="SetPlot"/> does. One of another
    /// number, or after a plot alone, starts anew: until its first frame a hit finds nothing, and a call that needs a panel
    /// throws as before the engine's first frame.
    /// </summary>
    /// <param name="figure">The figure.</param>
    /// <exception cref="ArgumentNullException"><paramref name="figure"/>, a plot, or a cell is null.</exception>
    /// <exception cref="ArgumentException">The figure does not check (design §4.5).</exception>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    /// <exception cref="ObjectDisposedException">The engine was disposed.</exception>
    public void SetFigure(FigureSpec figure)
    {
        CheckThread();
        _renderer.Check(figure);
        var count = FigurePlan.PlotCount(figure);
        if (StartsAnew(plotAlone: false, count))
        {
            LeavePlots();
        }

        // Asked again: what LeavePlots tells may have set another.
        _renderer.UseFigure();
        if (StartsAnew(plotAlone: false, count))
        {
            NewStates(count);
        }

        (_plot, _figure) = (null, figure);
        DrawsAppendableTable = Enumerable.Range(0, count).Any(k => FigurePlan.PlotAt(figure, k).Data?.Rows is not null);
        _kept = false;
        _zoomPinned = false;
        RequestFrame();
    }

    /// <summary>
    /// Changes the target's size and the scale (design §7.1, row W1a): a host calls it when its element's size or DPI
    /// changes. The target is made again only for a new size (<see cref="Target"/> is then a new object); the plot is laid
    /// out again at the next frame, with its views, animations, and history kept, and its indexes kept. The same values do
    /// nothing; others ask for a frame. A text the new scale makes too large fails at the next <see cref="RenderFrame"/>,
    /// as <see cref="SetPlot"/> would.
    /// </summary>
    /// <param name="width">The target's width in device pixels, from 1 to 16,384.</param>
    /// <param name="height">The target's height in device pixels, from 1 to 16,384.</param>
    /// <param name="scale">The scale from device-independent to device pixels: finite and above 0.</param>
    /// <exception cref="ArgumentOutOfRangeException">A size is out of range, or the scale is not finite and above 0.</exception>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    /// <exception cref="ObjectDisposedException">The engine was disposed.</exception>
    /// <exception cref="GpuDeviceLostException">The device was lost while the new target was made.</exception>
    public void Resize(int width, int height, float scale)
    {
        CheckThread();
        if (width == Width && height == Height && scale == Scale)
        {
            return;
        }

        _renderer.Resize(width, height, scale);
        _kept = false;
        _zoomPinned = false;
        RequestFrame();
    }

    /// <summary>
    /// Draws a frame (design §7.1): moves the animations to the engine's time, gives the views to the plans, draws, and draws
    /// the hover and what the tool that holds the pointer draws over it. It does not wait for the indexes or the workers
    /// (design §4.8, invariant 7): it draws what is there, and a layer's work that failed is reported through
    /// <see cref="WorkFailed"/>, not thrown. While an animation runs or the frame is provisional, it asks for the next frame.
    /// A frame that only the hover or a tool's overlay changes copies the plot it kept from the last frame and draws those
    /// over it (design §5.4, row I2b); a frame drawn again hits again at the hover's pixel. While the GPU has two outermost
    /// The frame is in the backend's tick, which the engines and renderers of the backend share (design §8.4): a host with a
    /// display tick passes its mark, and the calls with the same mark are in one tick, which sends at most
    /// <c>4,194,304</c> bytes and in which the GPU's unfinished frames are counted once. With a mark, while the GPU has two
    /// outermost frames or more to finish, it skips the tick instead, draws nothing, and asks for the frame again (design
    /// §7.1 "tick を飛ばす", <see cref="LastFrameSkipped"/>): a host calls it again at its next display tick, not at once. An
    /// engine that has drawn no frame yet never skips: its first <see cref="RenderFrame"/> with a spec draws, so that
    /// <see cref="Describe"/>, <see cref="HitTest"/>, and the view operations work after it. With no mark, it never skips
    /// and reads no count: a call made again starts a new tick, and a GPU behind waits in the frame's close, so that the
    /// same input draws the same pixels.
    /// </summary>
    /// <param name="tick">
    /// The host's mark of its display tick (WPF's count of <c>CompositionTarget.Rendering</c> events), the same for every
    /// engine of the backend it draws in the tick, and compared for equality only; null, the default, for none: an
    /// application's own loop, an input script, or a test.
    /// </param>
    /// <exception cref="InvalidOperationException">The call comes from another thread, or from inside a frame of an engine or a renderer of the same backend, this engine's own included (design §8.4 "再入"), which it leaves as it is, or the plot fails as <see cref="HeadlessRenderer.Render(PlotSpec)"/> says for a cause other than a layer's work, or a <see cref="TooltipFormatter"/> wrote a length outside 0 to its span's.</exception>
    /// <exception cref="ArgumentException">The plot does not check.</exception>
    /// <exception cref="GpuDeviceLostException">The device was lost.</exception>
    /// <exception cref="ObjectDisposedException">The engine was disposed.</exception>
    public void RenderFrame(TimeSpan? tick = null)
    {
        CheckThread();
        _frameRequested = false;
        LastFrameSkipped = false;
        if (_plot is null && _figure is null)
        {
            return;
        }

        // The engine enters the tick whatever it does with the choice (design §8.4 "順"); only a frame with a mark skips, and
        // reads the count once a tick. One that has drawn no frame draws whatever the choice (the owner's decision on PR
        // #705, 2026-12-05): until it draws, it has no layout, and Describe, HitTest, and the view operations would throw
        // after a RenderFrame that a host or an application takes as the first frame.
        var ticks = _renderer.Tick;
        ticks.Enter(ref _tick, tick);
        if (tick is not null && ticks.Choose(_renderer.Backend) && _drawn)
        {
            // Two unfinished frames or more (design §7.1 "tick を飛ばす"): nothing is recorded, sent, or moved, and the frame
            // is asked for again, for the host's next tick.
            LastFrameSkipped = true;
            RequestFrame();
            return;
        }

        var count = PlotCount;
        for (var k = 0; k < count; k++)
        {
            Animate(k);
        }

        using var frame = _renderer.BeginFrame();

        // The kept plot when nothing it was drawn from moved (design §5.4): the data layer is not recorded again.
        var full = !CanRestore() || !_renderer.TryRestore();
        if (full)
        {
            DrawPlot();
        }

        _overlay.Clear();
        DrawSelections(_overlay);
        DrawMeasurement(_overlay);
        DrawHover(_overlay);
        _captured?.Overlay(_overlay, _context);
        if (full)
        {
            // A frame with something over the plot keeps it for the frames of the mouse alone; a provisional one is drawn
            // again each frame anyway.
            _kept = false;
            if (_overlay.Commands.Length > 0 && !IsProvisional)
            {
                _renderer.Keep();
                KeepState();
            }
        }

        _renderer.DrawOver(_overlay);
    }

    /// <summary>
    /// Gets a value indicating whether a plot set draws the table of an <see cref="AppendableTable"/> (design §3.5, §7.1): the
    /// host then calls <see cref="CheckRows"/> at each refresh of the screen, and need not otherwise.
    /// </summary>
    public bool DrawsAppendableTable { get; private set; }

    /// <summary>
    /// Asks for a frame when rows were committed to an <see cref="AppendableTable"/> since the last frame read it (design §3.5,
    /// §7.1): what a host calls at each refresh of the screen, before it decides whether to draw. Reads one number a plot
    /// and allocates nothing; the thread that appends does not call the engine.
    /// </summary>
    /// <returns>Whether a frame is asked for, for the rows or anything before.</returns>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    /// <exception cref="ObjectDisposedException">The engine was disposed.</exception>
    public bool CheckRows()
    {
        CheckThread();
        if (!_frameRequested && DrawsAppendableTable && HasNewRows())
        {
            RequestFrame();
        }

        return _frameRequested;
    }

    /// <summary>Returns whether a plot drawn has rows its last frame did not read. A spec set since asks for a frame itself.</summary>
    private bool HasNewRows()
    {
        for (var k = 0; _drawn && k < PlotCount; k++)
        {
            if (PlanOf(k).HasNewRows)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reads the last frame as RGBA, top row first, alpha not premultiplied (design §7.5).</summary>
    /// <param name="destination">At least Width · Height · 4 bytes.</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is too short.</exception>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    /// <exception cref="ObjectDisposedException">The engine was disposed.</exception>
    public void ReadPixels(Span<byte> destination)
    {
        CheckThread();
        _renderer.ReadPixels(destination);
    }

    /// <summary>
    /// Returns an English summary of the current spec and view (design §7.1, requirement N-10, row W1c): the plot's kind
    /// (its layers' geoms), its title, each axis's title and the range of the current view in the format of its tick labels,
    /// and the series' labels and geoms, those not drawn marked; a figure's plots in order, and a facet's number of panels.
    /// A provisional frame's summary ends with "(provisional)". Made when called, off the frame path.
    /// </summary>
    /// <returns>The summary.</returns>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame, or the call comes from another thread.</exception>
    /// <exception cref="ObjectDisposedException">The engine was disposed.</exception>
    public string Describe()
    {
        CheckThread();
        if (!_drawn)
        {
            throw new InvalidOperationException("The engine has drawn no frame of its plot yet: the summary needs the plot's layout.");
        }

        var text = new StringBuilder();
        if (_plot is not null)
        {
            Plan!.Describe(text, "Plot");
        }
        else
        {
            var plans = _renderer.Figure!.Plans;
            _ = text.Append("Figure");
            if (_figure!.Title is { Length: > 0 } title)
            {
                _ = text.Append(" \"").Append(title).Append('"');
            }

            _ = text.Append(CultureInfo.InvariantCulture, $" of {plans.Count} plots.");
            for (var i = 0; i < plans.Count; i++)
            {
                _ = text.Append(' ');
                plans[i].Describe(text, $"Plot {i + 1}");
            }
        }

        if (IsProvisional)
        {
            _ = text.Append(" (provisional)");
        }

        return text.ToString();
    }

    /// <summary>
    /// Answers a hit test at a pixel (design §6.3, requirement I-2, row I2a): in the panel under the pixel, each series' row
    /// nearest the cursor's x (<see cref="HitMode.X"/>), or its point nearest the cursor within the radius
    /// (<see cref="HitMode.XY"/>). The hits are written in the spec's layer order; outside a panel there are none. Waits for no
    /// worker: a series whose index is being built answers provisionally. Allocates nothing.
    /// </summary>
    /// <param name="pixel">The cursor, in device pixels.</param>
    /// <param name="radius">The radius of <see cref="HitMode.XY"/>, in device pixels; 0 or more.</param>
    /// <param name="mode">What each series looks for.</param>
    /// <param name="results">Where the hits go: as many as fit.</param>
    /// <returns>The number of hits found: more than <paramref name="results"/> holds when it was too short.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="radius"/> is negative, NaN, or infinite, or <paramref name="mode"/> is not a named value.</exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame, or the call comes from another thread.</exception>
    /// <exception cref="ObjectDisposedException">The engine was disposed.</exception>
    public int HitTest(Vector2 pixel, float radius, HitMode mode, Span<SeriesHit> results)
    {
        CheckThread();
        if (PlotCount == 0)
        {
            throw new InvalidOperationException("The engine has drawn no frame of its plot yet: a hit test needs the plot's layout.");
        }

        if (!(radius >= 0) || float.IsInfinity(radius))
        {
            throw new ArgumentOutOfRangeException(nameof(radius), radius, "The radius is 0 or more pixels, and finite.");
        }

        if (mode is not (HitMode.X or HitMode.XY))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "The mode is a named HitMode value.");
        }

        var area = Hit(pixel, out _);
        return area.Kind == HitAreaKind.Panel ? PlanOf(area.Panel.Plot).HitTest(area.Panel.Plot, area.Panel.Panel, pixel, radius, mode, results) : 0;
    }

    /// <summary>
    /// Returns the range of the scale space of the density's bin a hit stands for (design §6.4 "密度のクリック", row R3c): false
    /// for a hit of a row, and when its plot, panel, or layer is not drawn any more.
    /// </summary>
    internal bool BinRange(in SeriesHit hit, out ViewRange x, out ViewRange y)
    {
        (x, y) = (default, default);
        return hit.Plot >= 0 && hit.Plot < PlotCount && PlanOf(hit.Plot).HitBinRange(hit, out x, out y);
    }

    /// <summary>Returns a plot's selection (design §6.4, row I3a), or null when it has none.</summary>
    /// <param name="plot">The plot: 0 for a plot alone, its number in a figure.</param>
    /// <returns>The selection.</returns>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    public Selection? Selection(int plot)
    {
        CheckThread();
        return plot >= 0 && plot < _selections.Length ? _selections[plot] : null;
    }

    /// <summary>
    /// Sets a plot's selection from code (design §6.4, row I3a, requirement I-9): as the selection tool does, it replaces the
    /// plot's selection and tells <see cref="SelectionChanged"/>. An x range takes the panel's current y.
    /// </summary>
    /// <param name="selection">The selection: a <see cref="Selection2D"/> of a drawn panel that is not polar.</param>
    /// <exception cref="ArgumentNullException"><paramref name="selection"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The selection's panel is not drawn.</exception>
    /// <exception cref="ArgumentException">
    /// The selection is not a <see cref="Selection2D"/>, its panel is polar or three-dimensional, or its content does not fit its kind: a range
    /// not finite, reversed, or not a finite double wide, a lasso of fewer than 3 or more than 1,024 vertices or of shares not finite, points none.
    /// </exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame, or the call comes from another thread.</exception>
    public void Select(Selection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        CheckPanel(selection.Panel);
        if (selection is not Selection2D flat)
        {
            throw new ArgumentException("A 2D panel takes a Selection2D.", nameof(selection));
        }

        if (PanelOf(selection.Panel).Polar is not null)
        {
            throw new ArgumentException("A polar panel takes no selection: its pixels do not run along its axes (design §6.4).", nameof(selection));
        }

        ThrowIfSpace(selection.Panel, "selection", nameof(selection));

        static bool Range(in ViewRange r) =>
            double.IsFinite(r.Lower) && double.IsFinite(r.Upper) && r.Lower <= r.Upper && ScaleRange.IsFiniteWidth(r.Lower, r.Upper);
        var good = flat.Kind switch
        {
            SelectionKind.Rectangle => Range(flat.X) && Range(flat.Y),
            SelectionKind.XRange => Range(flat.X),
            SelectionKind.Lasso => Range(flat.X) && Range(flat.Y) && flat.Polygon.Length is >= 3 and <= 1024 && AllFinite(flat.Polygon.Span),
            SelectionKind.Points => flat.Points.Length > 0,
            _ => false,
        };
        if (!good)
        {
            throw new ArgumentException($"The {flat.Kind} selection's content does not fit its kind (design §6.4).", nameof(selection));
        }

        if (flat.Kind == SelectionKind.XRange)
        {
            flat = flat.WithY(CurrentView(selection.Panel) is PanelView2D view ? view.Y : default);
        }

        SetSelection(selection.Panel.Plot, flat);

        static bool AllFinite(ReadOnlySpan<Vector2> points)
        {
            foreach (var point in points)
            {
                if (!float.IsFinite(point.X) || !float.IsFinite(point.Y))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Returns the rows of a layer a plot's selection holds (design §6.4 "行の集合", row I3a, Issue #364 Decisions 4, 9, 10):
    /// for an x range over a layer whose x does not decrease, a run of rows found at once; for a rectangle or a lasso, a bit a
    /// row the workers set, made only now; for points, the rows they hit. A split layer's and a facet's rows are the plot's
    /// table's; a stat's and a stack's are their derived table's (<see cref="RowSelection.Derived"/>). A rule, a segment, a
    /// text, and a user's geom answer an empty set, as does a plot without a selection.
    /// </summary>
    /// <param name="plot">The plot: 0 for a plot alone, its number in a figure.</param>
    /// <param name="layer">The layer's position in the plot's spec.</param>
    /// <returns>
    /// The rows: at once for a run or points, else when the workers are done, which may complete on a worker's thread. The
    /// result does not change, so any thread may read it.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">The plot or the layer is not drawn.</exception>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    public ValueTask<RowSelection> SelectedRowsAsync(int plot, int layer)
    {
        CheckThread();
        if (plot < 0 || plot >= PlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(plot), plot, "The plot is drawn.");
        }

        if (layer < 0 || layer >= SpecOf(plot).Layers.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(layer), layer, "The layer is in the plot's spec.");
        }

        if (_selections[plot] is not { } selection)
        {
            return ValueTask.FromResult(RowSelection.Empty);
        }

        // A link that also stands the selection on more of the plot's panels (a facet's) adds their rows (row I3b).
        var (plan, origin) = (PlanOf(plot), selection.Panel.Panel);
        var answer = plan.SelectRows(origin, layer, selection, _renderer.Pool);
        List<(Task<RowSelection> Rows, (ISourceRows Gather, int Key)? Map)>? parts = null;
        for (var p = 0; p < plan.PanelCount; p++)
        {
            if (p != origin && selection.Kind != SelectionKind.Points && Applied(plot, p))
            {
                parts ??= [(answer.AsTask(), null)];
                parts.Add((plan.SelectRows(p, layer, selection, _renderer.Pool).AsTask(), null));
            }
        }

        return parts is null ? answer : SelectionQuery.Union(parts, derived: false);
    }

    /// <summary>Clears every plot's selection (design §6.4, row I3a): tells <see cref="SelectionChanged"/> for each plot that had one.</summary>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    public void ClearSelection()
    {
        CheckThread();
        _ = ClearSelections();
    }

    /// <summary>Returns a panel's current view: the one drawn, mid-animation included.</summary>
    /// <param name="panel">The panel.</param>
    /// <returns>The view, as a new object.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The panel is not drawn.</exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame, or the call comes from another thread.</exception>
    public PanelView CurrentView(PanelId panel)
    {
        CheckPanel(panel);
        var shown = Resolve(panel.Plot, panel.Panel, _states[panel.Plot].Shown[panel.Panel]);
        return ViewChange.ViewOf(shown, IsSpace(panel));
    }

    /// <summary>
    /// Returns what lies at a pixel (design §6.3): a panel, an axis band, the legend, the title, the figure's space, or
    /// nothing; with the plot and the panel (row I1b).
    /// </summary>
    /// <param name="pixel">The pixel, in device pixels.</param>
    /// <returns>The place; <see cref="HitAreaKind.None"/> before the first frame.</returns>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    public HitArea HitArea(Vector2 pixel)
    {
        CheckThread();
        return Place(pixel, out _);
    }

    /// <summary>
    /// Returns the pixel of a point of the scale space in a panel's current view (design §6.5): the inverse of the tools'
    /// <see cref="ToolContext.PixelToView"/>. A point outside the view gives a pixel outside the panel.
    /// </summary>
    /// <param name="panel">The panel.</param>
    /// <param name="x">The x value, a range of one point (its low end is read).</param>
    /// <param name="y">The y value, a range of one point.</param>
    /// <returns>The pixel, in device pixels.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The panel is not drawn.</exception>
    /// <exception cref="ArgumentException">The panel is three-dimensional: an x and a y name a line in it, not a pixel (design §13.2).</exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame, or the call comes from another thread.</exception>
    public Vector2 ViewToPixel(PanelId panel, ViewRange x, ViewRange y)
    {
        CheckPanel(panel);
        ThrowIfSpace(panel, "map between its pixels and its values", nameof(panel));
        var shown = Resolve(panel.Plot, panel.Panel, _states[panel.Plot].Shown[panel.Panel]);
        var fx = Fraction(x.ToScale(), shown.X);
        var fy = Fraction(y.ToScale(), shown.Y);
        var (spec, guide, flipped) = (SpecOf(panel.Plot), PanelOf(panel), PlanOf(panel.Plot).Guides.Flipped);
        if (Reversed(spec.ScaleX))
        {
            fx = 1 - fx;
        }

        if (Reversed(spec.ScaleY))
        {
            fy = 1 - fy;
        }

        if (guide.Polar is { } polar)
        {
            return polar.Map(fx * polar.AlongSize, fy * polar.AcrossSize);
        }

        var (across, up) = flipped ? (fy, fx) : (fx, fy);
        return new Vector2((float)(guide.Left + (across * guide.Width)), (float)(guide.Top + guide.Height - (up * guide.Height)));
    }

    /// <summary>Takes a pointer's event (design §6.1).</summary>
    /// <param name="e">The event.</param>
    /// <returns>Whether the engine used it; one it did not use the host may pass on.</returns>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    public bool OnPointer(in PointerEvent e)
    {
        CheckThread();
        Record(e);
        _reason = ViewChangeReason.Input;
        try
        {
            return Pointer(e);
        }
        finally
        {
            _reason = ViewChangeReason.Code;
        }
    }

    /// <summary>Takes a wheel's turn (design §6.1): it goes to the plot under the cursor.</summary>
    /// <param name="e">The event.</param>
    /// <returns>Whether the engine used it.</returns>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    public bool OnWheel(in WheelEvent e)
    {
        CheckThread();
        Record(e);
        _reason = ViewChangeReason.Input;
        try
        {
            var area = Place(e.Position, out var inPlot);
            _context.Hit = area;
            if (inPlot)
            {
                _active = area.Panel;
            }

            foreach (var binding in Bindings)
            {
                if (binding.Gesture.Kind == InputGestureKind.Wheel && Matches(binding, e.Modifiers, area.Kind) && binding.Tool is { } tool)
                {
                    if (tool.OnWheel(e, _context) != ToolResult.Ignored)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        finally
        {
            _reason = ViewChangeReason.Code;
        }
    }

    /// <summary>Takes a key (design §6.1): the engine reads keys going down, for the plot last operated on.</summary>
    /// <param name="e">The event.</param>
    /// <returns>Whether the engine used it.</returns>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    public bool OnKey(in KeyEvent e)
    {
        CheckThread();
        Record(e);
        if (e.Kind != KeyEventKind.Down)
        {
            return false;
        }

        _reason = ViewChangeReason.Input;
        try
        {
            _context.Hit = new HitArea(HitAreaKind.None, _active);
            foreach (var binding in Bindings)
            {
                if (binding.Gesture.Kind != InputGestureKind.Key || binding.Gesture.Key != e.Key || binding.Modifiers != e.Modifiers)
                {
                    continue;
                }

                if (binding.Tool is { } tool)
                {
                    if (tool.OnKey(e, _context) != ToolResult.Ignored)
                    {
                        return true;
                    }
                }
                else if (Run(binding.Command))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            _reason = ViewChangeReason.Code;
        }
    }

    /// <summary>Takes a gesture (design §6.1, requirement I-8): it goes to the plot under its place.</summary>
    /// <param name="e">The event.</param>
    /// <returns>Whether the engine used it.</returns>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    public bool OnGesture(in GestureEvent e)
    {
        CheckThread();
        Record(e);
        _reason = ViewChangeReason.Input;
        try
        {
            var area = Place(e.Position, out var inPlot);
            _context.Hit = area;
            if (inPlot)
            {
                _active = area.Panel;
            }

            var kind = e.Kind == GestureKind.Pinch ? InputGestureKind.Pinch : InputGestureKind.Scroll;
            foreach (var binding in Bindings)
            {
                if (binding.Gesture.Kind == kind && Matches(binding, ModifierKeys.None, area.Kind) && binding.Tool is { } tool)
                {
                    if (tool.OnGesture(e, _context) != ToolResult.Ignored)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        finally
        {
            _reason = ViewChangeReason.Code;
        }
    }

    /// <summary>
    /// Starts writing every input the engine takes to a text, one event a line (design §6.6): the first line the target's
    /// size and scale, then each event with the time since the one before. <c>InputReplay</c> of <c>HyperPlot.Testing</c>
    /// plays it back. Writing allocates; it is on the input's path, not the frame's.
    /// </summary>
    /// <param name="writer">The text to write to; the caller disposes it after <see cref="StopRecording"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    public void StartRecording(TextWriter writer)
    {
        CheckThread();
        ArgumentNullException.ThrowIfNull(writer);
        _recording = writer;
        _lastRecorded = Time.GetTimestamp();
        writer.WriteLine(InputLog.Header(Width, Height, Scale));
    }

    /// <summary>Stops writing the input.</summary>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    public void StopRecording()
    {
        CheckThread();
        _recording?.Flush();
        _recording = null;
    }

    /// <summary>Releases the target and the plans. The backend, the pool, and the columns are the caller's.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _renderer.Dispose();
    }

    internal void RequestFrame()
    {
        if (_frameRequested)
        {
            return;
        }

        _frameRequested = true;
        FrameRequested?.Invoke();
    }

    /// <summary>
    /// Returns the y range the rows of a view of x show (row I1a): the work of <see cref="AutoRangeY"/>. A facet's panel keeps
    /// its y: its rows are a part of the columns, which the pyramids do not answer for (row I1b).
    /// </summary>
    internal bool TryVisibleY(PanelId panel, in ViewRange x, out ViewRange y)
    {
        y = default;
        if (panel.Plot < 0 || panel.Plot >= PlotCount || PlanOf(panel.Plot) is not { Facet: null } plan || panel.Panel != 0 || IsSpace(panel.Plot))
        {
            return false;
        }

        if (!plan.TryVisibleY(x.ToScale(), out var range))
        {
            return false;
        }

        y = ViewRange.FromScale(range);
        return true;
    }

    internal bool IsPolar(PanelId panel) => PanelOf(panel).Polar is not null;

    /// <summary>Returns whether a panel is three-dimensional (row K1): its view holds a z range and a camera.</summary>
    internal bool IsSpace(PanelId panel) => IsSpace(panel.Plot);

    /// <summary>Returns whether the plot drawn is three-dimensional: a spec set since the last frame has no layout yet.</summary>
    private bool IsSpace(int plot) => PlanOf(plot).InSpace;

    /// <summary>
    /// Throws when a panel is three-dimensional (row K1): its pixels do not stand for one x and one y (design §13.8, Issue #509
    /// Decision 27). The spec drawn decides, not the box placed: a panel too small for a box has none.
    /// </summary>
    private void ThrowIfSpace(PanelId panel, string what, string parameter)
    {
        if (IsSpace(panel))
        {
            throw new ArgumentException($"A three-dimensional panel takes no {what} of two dimensions (design §13.2).", parameter);
        }
    }

    internal bool Flipped(PanelId panel) => PlanOf(panel.Plot).Guides.Flipped;

    internal (int Left, int Top, int Width, int Height) PanelRectangle(PanelId panel)
    {
        CheckPanel(panel);
        var guide = PanelOf(panel);
        return (guide.Left, guide.Top, guide.Width, guide.Height);
    }

    internal (ViewRange X, ViewRange Y) PixelToView(PanelId panel, Vector2 pixel)
    {
        CheckPanel(panel);
        ThrowIfSpace(panel, "map between its pixels and its values", nameof(panel));
        var shown = Resolve(panel.Plot, panel.Panel, _states[panel.Plot].Shown[panel.Panel]);
        var (fx, fy) = Fractions(panel, pixel, secondary: false);
        if (PanelOf(panel).Polar is { } polar)
        {
            // The angle as a share of the turn from the start, along its scale's direction.
            var theta = Math.Atan2(pixel.X - polar.CenterX, polar.CenterY - pixel.Y);
            var share = (theta - polar.Theta(0)) / (polar.Theta(1) - polar.Theta(0)) / polar.Circumference;
            share -= Math.Floor(share);
            var spec = SpecOf(panel.Plot);
            if (polar.ThetaIsX)
            {
                fx = Reversed(spec.ScaleX) ? 1 - share : share;
            }
            else
            {
                fy = Reversed(spec.ScaleY) ? 1 - share : share;
            }
        }

        // A pixel outside the panel has a share past 1: Moved keeps its value finite whenever it is a double (design §4.8).
        var vx = shown.X.Moved(shown.X.Lower, fx);
        var vy = shown.Y.Moved(shown.Y.Lower, fy);
        return (new ViewRange(shown.X.Origin, vx, vx), new ViewRange(shown.Y.Origin, vy, vy));
    }

    internal void ZoomAt(PanelId panel, Vector2 pixel, double factor, ViewAxes axes, bool animate, bool grouped)
    {
        CheckPanel(panel);
        _active = panel;
        var moves = Movable(panel.Plot, axes);
        var next = Resolve(panel.Plot, panel.Panel, _states[panel.Plot].Target[panel.Panel]);
        if (IsSpace(panel))
        {
            // About the box's center, whatever the pixel (design §13.8): no depth stands under a pixel alone.
            next = PanelDomains.OfSpace(
                (moves & ViewAxes.X) != 0 ? Zoom(next.X, 0.5, factor) : next.X,
                (moves & ViewAxes.Y) != 0 ? Zoom(next.Y, 0.5, factor) : next.Y,
                (moves & ViewAxes.Z) != 0 ? Zoom(next.Z, 0.5, factor) : next.Z,
                next.Camera
            );
            Commit(panel, next, moves, animate, grouped ? HistoryMode.Group : HistoryMode.Push);
            return;
        }

        // At the pixel of the zoom before, over the view it left, the zoom keeps that zoom's shares (design §6.2, Issue
        // #633): the panel the view's tick labels laid out since may have moved under the still pointer.
        var shares =
            _zoomPinned && _zoomPanel == panel && _zoomPixel == pixel && Same(_zoomView, _states[panel.Plot].Target[panel.Panel])
                ? _zoomShares
                : (Fractions(panel, pixel, secondary: false), Fractions(panel, pixel, secondary: true));
        var ((fx, fy), (fx2, fy2)) = shares;
        next = new PanelDomains(
            (moves & ViewAxes.X) != 0 ? Zoom(next.X, fx, factor) : next.X,
            (moves & ViewAxes.Y) != 0 ? Zoom(next.Y, fy, factor) : next.Y,
            (moves & ViewAxes.X2) != 0 ? Zoom(next.X2, fx2, factor) : next.X2,
            (moves & ViewAxes.Y2) != 0 ? Zoom(next.Y2, fy2, factor) : next.Y2
        );
        Commit(panel, next, moves, animate, grouped ? HistoryMode.Group : HistoryMode.Push);
        (_zoomPinned, _zoomPanel, _zoomPixel, _zoomShares) = (true, panel, pixel, shares);
        _zoomView = _states[panel.Plot].Target[panel.Panel];
    }

    /// <summary>
    /// Turns a panel's camera by pixels (design §13.8 "行 K1 の操作", row K1): by π over the panel's width and over its height,
    /// the way a pointer turns a box it holds.
    /// </summary>
    internal void Rotate(PanelId panel, Vector2 pixels)
    {
        CheckPanel(panel);
        if (!IsSpace(panel))
        {
            throw new ArgumentException("A panel that is not three-dimensional has no camera to turn (design §13.8).", nameof(panel));
        }

        _active = panel;
        var guide = PanelOf(panel);
        var next = Resolve(panel.Plot, panel.Panel, _states[panel.Plot].Target[panel.Panel]);
        var camera = next.Camera!.Value;
        var elevation = camera.Elevation + (Math.PI * pixels.Y / Math.Max(guide.Height, 1));
        var turned = new Camera3D(
            camera.Azimuth - (Math.PI * pixels.X / Math.Max(guide.Width, 1)),
            Math.Clamp(elevation, -Math.PI / 2, Math.PI / 2),
            camera.Projection
        );
        Drag(panel, PanelDomains.OfSpace(next.X, next.Y, next.Z, turned), ViewAxes.None, grouped: false);
    }

    /// <summary>Turns a panel's camera to a preset view (design §13.8, row K1), the short way; false on a panel with no camera.</summary>
    private bool Look(PanelId panel, PresetView3D view)
    {
        if (!IsSpace(panel))
        {
            return false;
        }

        var next = Resolve(panel.Plot, panel.Panel, _states[panel.Plot].Target[panel.Panel]);
        var camera = CameraMotion3D.Preset(view, next.Camera!.Value);
        Commit(panel, PanelDomains.OfSpace(next.X, next.Y, next.Z, camera), ViewAxes.None, animate: true, HistoryMode.Push);
        return true;
    }

    internal void Pan(PanelId panel, Vector2 pixels, ViewAxes axes, bool grouped)
    {
        CheckPanel(panel);
        _active = panel;
        var moves = Movable(panel.Plot, axes);
        var next = Resolve(panel.Plot, panel.Panel, _states[panel.Plot].Target[panel.Panel]);
        if (IsSpace(panel))
        {
            var shares = SpaceShares(panel, pixels, next.Camera!.Value);
            next = PanelDomains.OfSpace(
                (moves & ViewAxes.X) != 0 ? Shift(next.X, shares.X) : next.X,
                (moves & ViewAxes.Y) != 0 ? Shift(next.Y, shares.Y) : next.Y,
                (moves & ViewAxes.Z) != 0 ? Shift(next.Z, shares.Z) : next.Z,
                next.Camera
            );
            Drag(panel, next, moves, grouped);
            return;
        }

        var (sx, sy) = PanShares(panel, pixels, secondary: false);
        var (sx2, sy2) = PanShares(panel, pixels, secondary: true);
        next = new PanelDomains(
            (moves & ViewAxes.X) != 0 ? Shift(next.X, sx) : next.X,
            (moves & ViewAxes.Y) != 0 ? Shift(next.Y, sy) : next.Y,
            (moves & ViewAxes.X2) != 0 ? Shift(next.X2, sx2) : next.X2,
            (moves & ViewAxes.Y2) != 0 ? Shift(next.Y2, sy2) : next.Y2
        );
        Drag(panel, next, moves, grouped);
    }

    /// <summary>
    /// Takes the view a move of the pointer gives, at once: into the gesture's one entry of the history, into the group's, or
    /// as an entry of its own.
    /// </summary>
    private void Drag(PanelId panel, in PanelDomains next, ViewAxes moves, bool grouped)
    {
        if (_inGesture)
        {
            _states[panel.Plot].Touched = true;
        }

        var history =
            _inGesture ? HistoryMode.None
            : grouped ? HistoryMode.Group
            : HistoryMode.Push;
        Commit(panel, next, moves, animate: false, history);
    }

    internal void ZoomToRect(PanelId panel, Vector2 corner, Vector2 opposite, ViewAxes axes, bool animate)
    {
        CheckPanel(panel);
        ThrowIfSpace(panel, "zoom to a rectangle", nameof(panel));
        _active = panel;
        var guide = PanelOf(panel);
        var flipped = PlanOf(panel.Plot).Guides.Flipped;
        var least = 4 * Scale;
        var (wide, tall) = (Math.Abs(opposite.X - corner.X) >= least, Math.Abs(opposite.Y - corner.Y) >= least);
        var (xSide, ySide) = flipped ? (tall, wide) : (wide, tall);
        if (guide.Polar is { } polar)
        {
            // The radius's side: the rectangle's span of distances from the center, which a drag spans when it is wide or tall.
            (xSide, ySide) = polar.ThetaIsX ? (false, wide || tall) : (wide || tall, false);
        }

        var moves = Movable(panel.Plot, axes);
        var next = Resolve(panel.Plot, panel.Panel, _states[panel.Plot].Target[panel.Panel]);
        var (a, b) = (Fractions(panel, corner, secondary: false), Fractions(panel, opposite, secondary: false));
        var (a2, b2) = (Fractions(panel, corner, secondary: true), Fractions(panel, opposite, secondary: true));
        if (guide.Polar is { } radial)
        {
            var (near, far) = Distances(radial, corner, opposite);
            var spec = SpecOf(panel.Plot);
            var reverse = Reversed(radial.ThetaIsX ? spec.ScaleY : spec.ScaleX);
            (near, far) = reverse ? (1 - far, 1 - near) : (near, far);
            (a, b) = radial.ThetaIsX ? ((a.X, near), (b.X, far)) : ((near, a.Y), (far, b.Y));
        }

        next = new PanelDomains(
            xSide && (moves & ViewAxes.X) != 0 ? Part(next.X, a.X, b.X) : next.X,
            ySide && (moves & ViewAxes.Y) != 0 ? Part(next.Y, a.Y, b.Y) : next.Y,
            xSide && (moves & ViewAxes.X2) != 0 ? Part(next.X2, a2.X, b2.X) : next.X2,
            ySide && (moves & ViewAxes.Y2) != 0 ? Part(next.Y2, a2.Y, b2.Y) : next.Y2
        );
        Commit(panel, next, moves, animate, HistoryMode.Push);
    }

    internal void SetView(PanelId panel, in PanelDomains view, bool space, bool animate)
    {
        CheckPanel(panel);
        if (space != IsSpace(panel))
        {
            throw new ArgumentException(
                $"The view has {(space ? "three" : "two")} dimensions, and the panel {(space ? "two" : "three")} (design §13.2).",
                nameof(view)
            );
        }

        _active = panel;
        if (space)
        {
            Commit(panel, view, ViewAxes.All, animate, HistoryMode.Push);
            return;
        }

        var (x, y) = (view.X, view.Y);
        var spec = SpecOf(panel.Plot);
        var home = Home(panel.Plot, panel.Panel);
        if (spec.Coord is PolarCoordSpec { Theta: var theta } && !SameRange(theta == PolarTheta.X ? x : y, theta == PolarTheta.X ? home.X : home.Y))
        {
            throw new ArgumentException("The angle of polar coordinates keeps its full turn (design §6.2, row I1b).", nameof(view));
        }

        // The secondary scales follow their primaries by the same shares, so that the lines over both keep their overlap.
        var now = Resolve(panel.Plot, panel.Panel, _states[panel.Plot].Target[panel.Panel]);
        var next = new PanelDomains(
            x,
            y,
            spec.ScaleX2 is null ? now.X2 : Follow(now.X, x, now.X2, Reversed(spec.ScaleX) == Reversed(spec.ScaleX2)),
            spec.ScaleY2 is null ? now.Y2 : Follow(now.Y, y, now.Y2, Reversed(spec.ScaleY) == Reversed(spec.ScaleY2))
        );
        Commit(panel, next, ViewAxes.All, animate, HistoryMode.Push);
    }

    internal void Reset(PanelId panel, bool animate)
    {
        CheckPanel(panel);
        _active = panel;
        var state = _states[panel.Plot];
        state.Target.CopyTo(state.Work, 0);
        state.Work[panel.Panel] = PanelDomains.None;
        Share(panel.Plot, panel.Panel, state.Work);
        Apply(panel.Plot, animate, HistoryMode.Push);
    }

    internal void ResetAll(bool animate)
    {
        CheckThread();
        if (PlotCount == 0)
        {
            throw new InvalidOperationException("The engine has drawn no frame yet: a view needs the plot's layout.");
        }

        // Each plot goes to its own full view: a link copies none of them to the others (row I3b).
        _quietLinks = true;
        try
        {
            for (var k = 0; k < PlotCount; k++)
            {
                _states[k].Work.AsSpan().Fill(PanelDomains.None);
                Apply(k, animate, HistoryMode.Push);
            }
        }
        finally
        {
            _quietLinks = false;
        }
    }

    internal bool MoveInHistory(int step)
    {
        CheckThread();
        if (Active() is not { } state)
        {
            return false;
        }

        var to = state.Position + step;
        if (to < 0 || to >= state.Count)
        {
            return false;
        }

        state.Position = to;
        state.Entry(to).CopyTo(state.Work);
        var reason = _reason;
        _reason = ViewChangeReason.History;
        try
        {
            Apply(_active.Plot, animate: true, HistoryMode.None);
        }
        finally
        {
            _reason = reason;
        }

        return true;
    }

    internal void BeginGesture()
    {
        CheckThread();
        _inGesture = true;
        foreach (var state in _states)
        {
            state.LastWasGroup = false;
        }
    }

    internal void EndGesture()
    {
        CheckThread();
        if (!_inGesture)
        {
            return;
        }

        _inGesture = false;
        foreach (var state in _states)
        {
            if (state.Touched)
            {
                state.Touched = false;
                Push(state);
            }
        }
    }

    private static bool SameRange(in ScaleRange a, in ScaleRange b) => (PlotPlan.IsNone(a) && PlotPlan.IsNone(b)) || a == b;

    private static bool Same(in PanelDomains a, in PanelDomains b) =>
        SameRange(a.X, b.X) && SameRange(a.Y, b.Y) && SameRange(a.X2, b.X2) && SameRange(a.Y2, b.Y2);

    private static bool SameViews(ReadOnlySpan<PanelDomains> a, ReadOnlySpan<PanelDomains> b)
    {
        for (var p = 0; p < a.Length; p++)
        {
            if (!Same(a[p], b[p]))
            {
                return false;
            }
        }

        return a.Length == b.Length;
    }

    private static bool Reversed(ScaleSpec? scale) => scale is ContinuousScaleSpec { Reverse: true };

    private static bool SameKept(PanelDomains[] shown, PanelDomains[] kept)
    {
        if (shown.Length != kept.Length)
        {
            return false;
        }

        for (var p = 0; p < shown.Length; p++)
        {
            if (!Same(shown[p], kept[p]) || shown[p].Viewed != kept[p].Viewed)
            {
                return false;
            }
        }

        return true;
    }

    private static ScaleRange Zoom(in ScaleRange range, double at, double factor)
    {
        if (PlotPlan.IsNone(range))
        {
            return range;
        }

        var width = range.Upper - range.Lower;
        var lower = range.Lower + (at * width) - (at * width / factor);
        return new ScaleRange(range.Origin, lower, lower + (width / factor)).Anchor();
    }

    private static ScaleRange Shift(in ScaleRange range, double share) =>
        PlotPlan.IsNone(range) ? range : new ScaleRange(range.Origin, range.Moved(range.Lower, share), range.Moved(range.Upper, share)).Anchor();

    private static ScaleRange Part(in ScaleRange range, double a, double b)
    {
        if (PlotPlan.IsNone(range))
        {
            return range;
        }

        var (from, to) = (Math.Clamp(Math.Min(a, b), 0, 1), Math.Clamp(Math.Max(a, b), 0, 1));
        var width = range.Upper - range.Lower;
        return new ScaleRange(range.Origin, range.Lower + (from * width), range.Lower + (to * width)).Anchor();
    }

    /// <summary>Returns a point's share of a range: 0 at its low end, 1 at its high end.</summary>
    private static double Fraction(in ScaleRange point, in ScaleRange range) =>
        range.Share(ScaleSpace.Difference(point.Origin, range.Origin) + point.Lower);

    /// <summary>
    /// Returns a secondary range moved as its primary moved, by the same shares of each (row I1b): the primary's new ends as
    /// shares of its old range, taken over the secondary's, mirrored when one of the two is reversed and the other not.
    /// </summary>
    internal static ScaleRange Follow(in ScaleRange from, in ScaleRange to, in ScaleRange second, bool sameDirection)
    {
        if (PlotPlan.IsNone(from) || PlotPlan.IsNone(to) || PlotPlan.IsNone(second) || SameRange(from, to))
        {
            return second;
        }

        var (low, high) = (
            Fraction(new ScaleRange(to.Origin, to.Lower, to.Lower), from),
            Fraction(new ScaleRange(to.Origin, to.Upper, to.Upper), from)
        );
        (low, high) = sameDirection ? (low, high) : (1 - high, 1 - low);
        return new ScaleRange(second.Origin, second.Moved(second.Lower, low), second.Moved(second.Lower, high)).Anchor();
    }

    /// <summary>
    /// Returns a range between two targets of an axis, whose ranges are <paramref name="a"/> and <paramref name="b"/>: none while
    /// the axis has no view in either.
    /// </summary>
    private static ScaleRange Lerp(in ScaleRange from, in ScaleRange to, in ScaleRange a, in ScaleRange b, double t)
    {
        if (PlotPlan.IsNone(from) && PlotPlan.IsNone(to))
        {
            return ScaleRange.None;
        }

        if (PlotPlan.IsNone(a) || PlotPlan.IsNone(b))
        {
            return to;
        }

        // Both ends as differences from the destination's origin, the origins' difference taken exactly: two origins clamped
        // to the ends of long are 2^64 apart (design §3.6).
        var shift = ScaleSpace.Difference(a.Origin, b.Origin);
        return new ScaleRange(b.Origin, Between(a.Lower + shift, b.Lower, t), Between(a.Upper + shift, b.Upper, t)).Anchor();

        // Two ends more than double.MaxValue apart overflow their difference: then the weighted sum, each part finite.
        static double Between(double from, double to, double t)
        {
            var value = from + ((to - from) * t);
            return double.IsFinite(value) ? value : (from * (1 - t)) + (to * t);
        }
    }

    /// <summary>
    /// Returns the radius's shares at a rectangle's nearest and farthest points from a polar panel's center, 0 at the inner
    /// edge and 1 at the outer one.
    /// </summary>
    private static (double Near, double Far) Distances(in PolarTransform polar, Vector2 a, Vector2 b)
    {
        var (left, right, top, bottom) = (Math.Min(a.X, b.X), Math.Max(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y));
        var (cx, cy) = (polar.CenterX, polar.CenterY);
        var near = Distance(Math.Clamp(cx, left, right) - cx, Math.Clamp(cy, top, bottom) - cy);
        var far = Math.Max(
            Math.Max(Distance(left - cx, top - cy), Distance(right - cx, top - cy)),
            Math.Max(Distance(left - cx, bottom - cy), Distance(right - cx, bottom - cy))
        );
        var span = Math.Max(polar.Radius - polar.Inner, 1);
        return ((near - polar.Inner) / span, (far - polar.Inner) / span);

        static double Distance(double dx, double dy) => Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static HitAreaKind AxisKind(PanelGuide guide, TickAxis? axis) =>
        axis is null ? HitAreaKind.Figure
        : axis == guide.X ? HitAreaKind.AxisX
        : axis == guide.Y ? HitAreaKind.AxisY
        : axis == guide.X2 ? HitAreaKind.AxisX2
        : axis == guide.Y2 ? HitAreaKind.AxisY2
        : HitAreaKind.Figure;

    /// <summary>
    /// Returns the axis of a panel in three dimensions whose band holds a pixel (design §13.8): the rectangles of the labels
    /// and the title it draws. Null where there is none.
    /// </summary>
    private static HitAreaKind? SpaceKind(PanelGuide guide, float x, float y)
    {
        foreach (var text in guide.BoxTexts)
        {
            if (text.Contains(new Vector2(x, y)))
            {
                return text.Axis switch
                {
                    0 => HitAreaKind.AxisX,
                    1 => HitAreaKind.AxisY,
                    _ => HitAreaKind.AxisZ,
                };
            }
        }

        return null;
    }

    private static bool Matches(InputBinding binding, ModifierKeys modifiers, HitAreaKind area) =>
        binding.Modifiers == modifiers && (binding.Areas & area) != 0;

    /// <summary>
    /// Returns what lies at a pixel (design §6.3, rows I1a and I1b): the plot whose area holds it, then its panel, an axis band
    /// of a panel beside it, its title, or its legend. <paramref name="inPlot"/> tells whether the pixel lies in a plot's area.
    /// </summary>
    private HitArea Hit(Vector2 pixel, out bool inPlot)
    {
        inPlot = false;
        var count = PlotCount;
        var (x, y) = (pixel.X, pixel.Y);
        if (count == 0 || x < 0 || y < 0 || x >= Width || y >= Height)
        {
            return default;
        }

        for (var k = 0; k < count; k++)
        {
            var guides = PlanOf(k).Guides;
            var (left, top, width, height) = guides.Area;
            if (x < left || y < top || x >= left + width || y >= top + height)
            {
                continue;
            }

            inPlot = true;
            return guides.Empty ? new HitArea(HitAreaKind.Figure, new PanelId(k, 0)) : HitInPlot(k, guides, x, y);
        }

        return new HitArea(HitAreaKind.Figure, new PanelId(0, 0));
    }

    /// <summary>
    /// Returns what lies at a pixel for the bindings and <see cref="HitArea"/> (design §6.3, row I4a): what <see cref="Hit"/>
    /// returns, and over a draggable annotation of a panel <c>Panel | Annotation</c> with its number (Issue #382 Decision 17).
    /// </summary>
    private HitArea Place(Vector2 pixel, out bool inPlot)
    {
        var area = Hit(pixel, out inPlot);
        if (area.Kind != HitAreaKind.Panel)
        {
            return area;
        }

        var index = PlanOf(area.Panel.Plot).HitAnnotation(area.Panel.Panel, pixel, AnnotationRadius * Scale);
        return index < 0 ? area : new HitArea(HitAreaKind.Panel | HitAreaKind.Annotation, area.Panel, index);
    }

    private HitArea HitInPlot(int plot, PlotGuides guides, float x, float y)
    {
        var panels = guides.PanelCount;
        for (var p = 0; p < panels; p++)
        {
            var g = guides.PanelAt(p);
            if (x >= g.Left && x < g.Left + g.Width && y >= g.Top && y < g.Top + g.Height)
            {
                var kind = IsSpace(plot) ? SpaceKind(g, x, y) ?? (HitAreaKind.Panel | HitAreaKind.Panel3D) : HitAreaKind.Panel;
                return new HitArea(kind, new PanelId(plot, p));
            }
        }

        var (left, top, width, _) = guides.Area;
        var padding = guides.Padding;
        if (guides.TitleBand > 0 && y < top + padding + guides.TitleBand)
        {
            return new HitArea(HitAreaKind.Title, new PanelId(plot, 0));
        }

        if (guides.LegendWidth > 0 && x >= left + width - padding - guides.LegendWidth)
        {
            return new HitArea(HitAreaKind.Legend, new PanelId(plot, 0));
        }

        if (IsSpace(plot))
        {
            // The axes of three dimensions lie inside their panels, but for a long text of one at the edge.
            for (var p = 0; p < panels; p++)
            {
                if (SpaceKind(guides.PanelAt(p), x, y) is { } kind)
                {
                    return new HitArea(kind, new PanelId(plot, p));
                }
            }

            return new HitArea(HitAreaKind.Figure, new PanelId(plot, 0));
        }

        // An axis band: beside the nearest panel along the pixel's row or column, on a side that panel draws an axis on.
        var (above, below, before, after) = (-1, -1, -1, -1);
        for (var p = 0; p < panels; p++)
        {
            var g = guides.PanelAt(p);
            if (x >= g.Left && x < g.Left + g.Width)
            {
                if (g.Top + g.Height <= y && (above < 0 || g.Top + g.Height > guides.PanelAt(above).Top + guides.PanelAt(above).Height))
                {
                    above = p;
                }

                if (g.Top > y && (below < 0 || g.Top < guides.PanelAt(below).Top))
                {
                    below = p;
                }
            }

            if (y >= g.Top && y < g.Top + g.Height)
            {
                if (g.Left + g.Width <= x && (before < 0 || g.Left + g.Width > guides.PanelAt(before).Left + guides.PanelAt(before).Width))
                {
                    before = p;
                }

                if (g.Left > x && (after < 0 || g.Left < guides.PanelAt(after).Left))
                {
                    after = p;
                }
            }
        }

        if (Side(above, PlotGuides.SideBottom) is { } bottom)
        {
            return bottom;
        }

        if (Side(below, PlotGuides.SideTop) is { } upper)
        {
            return upper;
        }

        if (Side(after, PlotGuides.SideLeft) is { } leftSide)
        {
            return leftSide;
        }

        if (Side(before, PlotGuides.SideRight) is { } rightSide)
        {
            return rightSide;
        }

        return new HitArea(HitAreaKind.Figure, new PanelId(plot, 0));

        // A panel's side, past its strip (row G6b): the axis it draws there, if any.
        HitArea? Side(int p, int side)
        {
            if (p < 0)
            {
                return null;
            }

            var g = guides.PanelAt(p);
            var distance = side switch
            {
                PlotGuides.SideBottom => y - (g.Top + g.Height),
                PlotGuides.SideTop => g.Top - y,
                PlotGuides.SideLeft => g.Left - x,
                _ => x - (g.Left + g.Width),
            };
            if (!g.Draws[side] || g.Sides[side].Axis is not { } axis || distance < g.Offsets[side])
            {
                return null;
            }

            var kind = AxisKind(g, axis);
            return kind == HitAreaKind.Figure ? null : new HitArea(kind, new PanelId(plot, p));
        }
    }

    /// <summary>
    /// Draws the plots over the views shown (design §7.1): records and draws them, then sizes the views to the panels drawn,
    /// tells their failures and whether the frame is provisional, and hits again at the hover's pixel (row I2b).
    /// </summary>
    private void DrawPlot()
    {
        KeepAnnotationShifts();
        _kept = false;
        ClearLassos();

        // The selections the plots' point layers highlight as they record (row R3c).
        for (var k = 0; k < PlotCount && k < _selections.Length; k++)
        {
            PlanOf(k).SetSelection(_selections[k], k < _applied.Length ? _applied[k] : []);
        }

        TakeFollows();

        // The versions the recording draws: a selection the frame drops after it (a new mapping) is not in the kept layer.
        _drawnSelections = SelectionVersions();

        if (_plot is not null)
        {
            _renderer.Render(_plot, _states[0].Shown, _follows[0]);
        }
        else
        {
            for (var k = 0; k < _states.Length; k++)
            {
                _shownViews[k] = _states[k].Shown;
            }

            _renderer.Render(_figure!, _shownViews, _follows);
        }

        (_drawnPlot, _drawnFigure, _drawn) = (_plot, _figure, true);
        var (remapped, animating) = (false, false);
        var count = PlotCount;
        for (var k = 0; k < count; k++)
        {
            var (state, plan) = (_states[k], PlanOf(k));
            if (plan.ViewsDropped || state.Panels != plan.PanelCount)
            {
                // A new mapping, or other panels: the views over the old ones go back to the full view, and the history with
                // them (design §6.2).
                var told = plan.ViewsDropped;
                state.Size(plan.PanelCount);
                if (told)
                {
                    for (var p = 0; p < state.Panels; p++)
                    {
                        Notify(k, p, ViewChangeReason.Spec);
                    }
                }
            }

            // A new mapping: the measurement's points and range meant the old one too (Issue #390 Decision 9).
            if (plan.MappingChanged && _measurement is { } measured && measured.Panel.Plot == k)
            {
                _ = ClearMeasured();
            }

            // A new mapping: the selection's predicate meant the old one (Issue #364 Decision 8). It is not copied: the
            // members keep theirs until the next change (Issue #373 Decision 15).
            if (plan.MappingChanged)
            {
                SetSelection(k, null, linked: true);
                remapped = true;
            }

            animating |= state.Animating;
        }

        CheckLinkLayout();

        if (remapped)
        {
            // A drag held over the old mapping goes on over none, whether a view was dropped or not: the tool may ask for what
            // the new panel does not have (a camera, a rectangle of two dimensions).
            CancelCaptured();
        }

        // The plots' failures and whether the frame is provisional (row W1b1). An index, not foreach: no enumerator is boxed.
        var provisional = false;
        for (var k = 0; k < count; k++)
        {
            var plan = PlanOf(k);
            provisional |= plan.IsProvisional;
            var failures = plan.Failures;
            for (var f = 0; f < failures.Count; f++)
            {
                WorkFailed?.Invoke(new WorkFailure(k, failures[f].Layer, failures[f].Error));
            }
        }

        if (provisional != IsProvisional)
        {
            IsProvisional = provisional;
            ProvisionalChanged?.Invoke();
        }

        if (animating || provisional)
        {
            RequestFrame();
        }

        TellFullRange();

        // A frame drawn again finds a range's statistics again: new data, or a provisional answer made final (Issue #390 Decision 9).
        MeasureAgain();

        // A frame drawn again (a zoom, new data, a provisional answer made final) hits again where the pointer is, so that no
        // older hit stays under it (design §6.5); a tool taken out of the bindings hovers no more.
        if (_hoverTool is { } hover)
        {
            if (Bound(hover))
            {
                HitAgain();
            }
            else
            {
                ClearHover(request: false);
            }
        }
    }

    /// <summary>
    /// Returns whether the kept plot is what the frame would draw (design §5.4, row I2b): kept from a frame that was not
    /// provisional, of the same spec, scale, views, and column versions. The renderer checks the size and the device.
    /// </summary>
    private bool CanRestore()
    {
        if (
            !_kept
            || IsProvisional
            || !ReferenceEquals(_keptSpec, (object?)_plot ?? _figure)
            || _keptScale != Scale
            || _keptGpuTimeScale != _renderer.Tick.GpuTimeScale
        )
        {
            return false;
        }

        var count = PlotCount;
        if (_keptViews.Length != count)
        {
            return false;
        }

        var versions = 0L;
        for (var k = 0; k < count; k++)
        {
            if (!SameKept(_states[k].Shown, _keptViews[k]))
            {
                return false;
            }

            versions += PlanOf(k).ColumnVersions();
        }

        return versions == _keptVersions && !(DrawsAppendableTable && HasNewRows()) && SelectionVersions() == _keptSelections;
    }

    /// <summary>
    /// Returns the sum of the selections' versions of the plots whose point layers highlight a selection in the kept layer
    /// (design §5.4, row R3c, Issue #471 Decision 6): a new selection draws such a plot again. Allocates nothing.
    /// </summary>
    private long SelectionVersions()
    {
        var sum = 0L;
        for (var k = 0; k < PlotCount && k < _selectionVersions.Length; k++)
        {
            if (PlanOf(k).HighlightsSelection)
            {
                sum += _selectionVersions[k];
            }
        }

        return sum;
    }

    /// <summary>Keeps what the kept plot was drawn from. Allocates only for a new number of plots or panels.</summary>
    private void KeepState()
    {
        var count = PlotCount;
        if (_keptViews.Length != count)
        {
            _keptViews = new PanelDomains[count][];
        }

        var versions = 0L;
        for (var k = 0; k < count; k++)
        {
            var shown = _states[k].Shown;
            if (_keptViews[k] is not { } views || views.Length != shown.Length)
            {
                _keptViews[k] = views = new PanelDomains[shown.Length];
            }

            shown.CopyTo(views, 0);
            versions += PlanOf(k).ColumnVersions();
        }

        (_kept, _keptSpec, _keptScale, _keptVersions) = (true, (object?)_plot ?? _figure, Scale, versions);
        _keptGpuTimeScale = _renderer.Tick.GpuTimeScale;
        _keptSelections = _drawnSelections;
    }

    /// <summary>
    /// Sets a plot's selection, tells it, and asks for a frame (row I3a); a selection made here, not a link's copy or a drop,
    /// is then copied to the panels its selection groups join (row I3b).
    /// </summary>
    internal void SetSelection(int plot, Selection2D? selection, bool linked = false)
    {
        if (plot < 0 || plot >= _selections.Length || ReferenceEquals(_selections[plot], selection))
        {
            return;
        }

        _selections[plot] = selection;
        _selectionVersions[plot]++;
        ClearApplied(plot);
        ClearLassos();
        RequestFrame();
        if (linked || selection is null)
        {
            SelectionChanged?.Invoke(plot);
            return;
        }

        QueueSelection(plot);
        var outer = !_draining;
        _draining = true;
        try
        {
            SelectionChanged?.Invoke(plot);
            if (outer)
            {
                Drain();
            }
        }
        finally
        {
            if (outer)
            {
                _draining = false;
            }
        }
    }

    /// <summary>Forgets the lassos' fills: a selection or the layout changed.</summary>
    private void ClearLassos()
    {
        _lassoKeys.Clear();
        _lassoFill.Clear();
    }

    /// <summary>Clears every plot's selection; returns whether one had any.</summary>
    private bool ClearSelections()
    {
        var had = false;
        for (var k = 0; k < _selections.Length; k++)
        {
            if (_selections[k] is not null)
            {
                had = true;
                SetSelection(k, null);
            }
        }

        return had;
    }

    /// <summary>Hovers at a pixel with a tool's settings (design §6.5, row I2b): called by the tool on a move.</summary>
    internal void HoverAt(HoverTool tool, Vector2 pixel)
    {
        // A panel in three dimensions draws no crosshair (design §13.8), and answers no hits yet: nothing is hovered.
        if ((_context.Hit.Kind & HitAreaKind.Panel3D) != 0)
        {
            return;
        }

        _hovered = true;
        (_hoverTool, _hoverPixel) = (tool, pixel);
        HitAgain();

        // The crosshair follows the pointer even over the same hits.
        RequestFrame();
    }

    /// <summary>Takes a move with no button and no tool holding the pointer (row I2b): the bindings of a move, and the hover.</summary>
    private bool Move(in PointerEvent e)
    {
        _hovered = false;
        var used = false;
        if (e.Buttons == PointerButtons.None)
        {
            var area = Place(e.Position, out _);
            _context.Hit = area;
            foreach (var binding in Bindings)
            {
                if (binding.Gesture.Kind == InputGestureKind.Move && Matches(binding, e.Modifiers, area.Kind) && binding.Tool is { } tool)
                {
                    if (tool.OnPointer(e, _context) != ToolResult.Ignored)
                    {
                        used = true;
                        break;
                    }
                }
            }
        }

        // No hover tool took the move (outside its places, other modifiers, a button held): nothing is hovered.
        if (!_hovered)
        {
            ClearHover(request: true);
        }

        return used;
    }

    /// <summary>Hits again at the hover's pixel with its tool's settings, and keeps the hits (row I2b).</summary>
    private void HitAgain()
    {
        var count = 0;
        if (_hoverTool is { } tool && PlotCount > 0 && Hit(_hoverPixel, out _) is { Kind: HitAreaKind.Panel } area)
        {
            var (plan, radius) = (PlanOf(area.Panel.Plot), tool.Radius * Scale);
            count = plan.HitTest(area.Panel.Plot, area.Panel.Panel, _hoverPixel, radius, tool.Mode, _hits);
            if (count > _hits.Length)
            {
                // More series than ever before: the buffer grows once, and the hits are asked again.
                _hits = new SeriesHit[count];
                count = plan.HitTest(area.Panel.Plot, area.Panel.Panel, _hoverPixel, radius, tool.Mode, _hits);
            }
        }

        SetHover(_hits.AsSpan(0, count));
    }

    /// <summary>Takes the hover's hits, and tells when they are other hits than the ones before: not only other distances.</summary>
    private void SetHover(ReadOnlySpan<SeriesHit> hits)
    {
        var same = hits.Length == _hoverCount;
        for (var i = 0; same && i < hits.Length; i++)
        {
            same = hits[i] with { Distance = 0 } == _hover[i] with { Distance = 0 };
        }

        if (_hover.Length < hits.Length)
        {
            _hover = new SeriesHit[hits.Length];
        }

        hits.CopyTo(_hover);
        _hoverCount = hits.Length;
        if (!same)
        {
            HoverChanged?.Invoke();
        }
    }

    /// <summary>Ends the hover (row I2b): the pointer left, another tool took it, or no hover tool reads it.</summary>
    private void ClearHover(bool request)
    {
        if (_hoverTool is null && _hoverCount == 0)
        {
            return;
        }

        _hoverTool = null;
        if (request)
        {
            RequestFrame();
        }

        SetHover([]);
    }

    /// <summary>
    /// Records the hover over the plot (design §6.5, row I2b): the crosshair through the pointer, a disc at each hit in its
    /// series' color, and the tooltip at the pointer's lower right, on the other side where it would leave the panel.
    /// Allocates nothing once the list's buffers and the tooltip's shaped text have held the longest tooltip.
    /// </summary>
    private void DrawHover(RenderList list)
    {
        if (_hoverTool is not { } tool || PlotCount == 0 || Hit(_hoverPixel, out _) is not { Kind: HitAreaKind.Panel } area)
        {
            return;
        }

        var (guide, theme, plan) = (PanelOf(area.Panel), SpecOf(area.Panel.Plot).Theme, PlanOf(area.Panel.Plot));
        var (left, top, width, height) = (guide.Left, guide.Top, guide.Width, guide.Height);
        var line = MathF.Max(1, MathF.Round(Scale));
        var foreground = theme.Foreground;
        var faint = foreground with { A = (byte)Math.Round(foreground.A * 0.5) };
        var (x, y) = (MathF.Floor(_hoverPixel.X), MathF.Floor(_hoverPixel.Y));
        if (tool.Crosshair is HoverCrosshair.Vertical or HoverCrosshair.Both)
        {
            list.DrawRect(x, top, line, height, faint);
        }

        if (tool.Crosshair is HoverCrosshair.Horizontal or HoverCrosshair.Both)
        {
            list.DrawRect(left, y, width, line, faint);
        }

        var hits = Hover;
        if (tool.Markers)
        {
            // A disc of 3.5 DIPs in the series' color, in a ring of the panel's background, so that it shows on its line.
            var (radius, ring) = (3.5f * Scale, 4.5f * Scale);
            ReadOnlySpan<SectorTrapezoid> outer = [new SectorTrapezoid(0, MathF.Tau, ring, ring, 0, 0)];
            ReadOnlySpan<SectorTrapezoid> inner = [new SectorTrapezoid(0, MathF.Tau, radius, radius, 0, 0)];
            for (var i = 0; i < hits.Length; i++)
            {
                // A density's bin is marked by its frame, not a disc: no point lies at its center (row R3c, Issue #471 Decision 10).
                if (plan.HitBin(hits[i], out var bin))
                {
                    var color = plan.HitColor(hits[i]) with { A = 255 };
                    list.DrawRect(bin.Left, bin.Top, bin.Width, line, color);
                    list.DrawRect(bin.Left, bin.Top + bin.Height - line, bin.Width, line, color);
                    list.DrawRect(bin.Left, bin.Top, line, bin.Height, color);
                    list.DrawRect(bin.Left + bin.Width - line, bin.Top, line, bin.Height, color);
                    continue;
                }

                if (plan.HitPixel(hits[i], out var at) && at.X >= left && at.X <= left + width && at.Y >= top && at.Y <= top + height)
                {
                    list.DrawSectors(outer, at, theme.PanelBackground);
                    list.DrawSectors(inner, at, plan.HitColor(hits[i]));
                }
            }
        }

        if (tool.Tooltip && hits.Length > 0)
        {
            DrawTooltip(list, tool, plan, theme, (left, top, width, height), line);
        }

        DrawLinkedCursor(list, tool, area.Panel);
    }

    /// <summary>
    /// Records each plot's selection over the plot (design §6.4, row I3a, Issue #364 Decision 5): its range, or its lasso's
    /// polygon, in 15 % of the foreground; the lines of its panel within its x range again, twice as wide; and a marker at each
    /// of a selection's points. A link that stands it on more of the plot's panels draws it there too (row I3b). Allocates
    /// nothing once warm: a lasso's fill is made again only when a selection or the layout changes.
    /// </summary>
    private void DrawSelections(RenderList list)
    {
        var count = PlotCount;
        for (var k = 0; k < count && k < _selections.Length; k++)
        {
            var panels = PlanOf(k).PanelCount;
            if (_selections[k] is not { } selection || selection.Panel.Panel >= panels)
            {
                continue;
            }

            DrawSelection(list, k, selection, selection.Panel);
            for (var p = 0; p < panels && selection.Kind != SelectionKind.Points; p++)
            {
                if (p != selection.Panel.Panel && Applied(k, p))
                {
                    DrawSelection(list, k, selection, new PanelId(k, p));
                }
            }
        }
    }

    /// <summary>Records a plot's selection on one of its panels: the one it was made on, or one a link stands it on.</summary>
    private void DrawSelection(RenderList list, int k, Selection2D selection, PanelId panel)
    {
        var (guide, theme, plan) = (PanelOf(panel), SpecOf(k).Theme, PlanOf(k));
        var (left, top, width, height) = (guide.Left, guide.Top, guide.Width, guide.Height);
        var faint = theme.Foreground with { A = (byte)Math.Round(theme.Foreground.A * 0.15) };
        if (selection.Kind == SelectionKind.Points)
        {
            foreach (var point in selection.Points.Span)
            {
                if (point.Panel == panel.Panel && plan.HitPixel(point, out var at))
                {
                    Marker(list, at, plan.HitColor(point), theme);
                }
            }

            return;
        }

        // The x range's span along, and its frame clamped to the panel; an x range runs the panel across.
        var flipped = plan.Guides.Flipped;
        var low = ViewToPixel(panel, selection.X with { Upper = selection.X.Lower }, selection.Y with { Upper = selection.Y.Lower });
        var high = ViewToPixel(panel, selection.X with { Lower = selection.X.Upper }, selection.Y with { Lower = selection.Y.Upper });
        var (x0, x1) = (Math.Clamp(MathF.Min(low.X, high.X), left, left + width), Math.Clamp(MathF.Max(low.X, high.X), left, left + width));
        var (y0, y1) = (Math.Clamp(MathF.Min(low.Y, high.Y), top, top + height), Math.Clamp(MathF.Max(low.Y, high.Y), top, top + height));
        if (selection.Kind == SelectionKind.XRange)
        {
            (x0, x1, y0, y1) = flipped ? ((float)left, (float)(left + width), y0, y1) : (x0, x1, (float)top, (float)(top + height));
        }

        if (selection.Kind == SelectionKind.Lasso)
        {
            FillLasso(list, panel, selection, faint, (left, top, width, height));
        }
        else
        {
            list.DrawRect(x0, y0, x1 - x0, y1 - y0, faint);
        }

        var (alongFrom, alongTo) = flipped ? (y0, y1) : (x0, x1);
        var (clipLeft, clipTop, clipWidth, clipHeight) = flipped
            ? (left, (int)MathF.Floor(alongFrom), width, (int)MathF.Ceiling(alongTo - MathF.Floor(alongFrom)))
            : ((int)MathF.Floor(alongFrom), top, (int)MathF.Ceiling(alongTo - MathF.Floor(alongFrom)), height);
        plan.Highlight(panel.Panel, list, clipLeft, clipTop, clipWidth, clipHeight);
    }

    /// <summary>
    /// Records a lasso's polygon on a panel filled by the even-odd rule, a rect a pixel row a run, from rects made again when a
    /// selection or the layout changes (the frames of the mouse alone reuse them).
    /// </summary>
    private void FillLasso(RenderList list, PanelId on, Selection2D selection, Color color, (int Left, int Top, int Width, int Height) panel)
    {
        var (start, count) = (-1, 0);
        foreach (var key in _lassoKeys)
        {
            if (key.Panel == on && ReferenceEquals(key.Selection, selection))
            {
                (start, count) = (key.Start, key.Count);
                break;
            }
        }

        if (start < 0)
        {
            start = _lassoFill.Count;
            var shares = selection.Polygon.Span;
            Span<Vector2> pixels = shares.Length <= 1024 ? stackalloc Vector2[shares.Length] : new Vector2[shares.Length];
            var (top, bottom) = (float.PositiveInfinity, float.NegativeInfinity);
            for (var i = 0; i < shares.Length; i++)
            {
                var x = selection.X.Lower + (shares[i].X * (selection.X.Upper - selection.X.Lower));
                var y = selection.Y.Lower + (shares[i].Y * (selection.Y.Upper - selection.Y.Lower));
                pixels[i] = ViewToPixel(on, new ViewRange(selection.X.Origin, x, x), new ViewRange(selection.Y.Origin, y, y));
                (top, bottom) = (MathF.Min(top, pixels[i].Y), MathF.Max(bottom, pixels[i].Y));
            }

            Span<float> crossings = stackalloc float[1025];
            for (var row = MathF.Max(MathF.Floor(top), panel.Top); row < MathF.Min(MathF.Ceiling(bottom), panel.Top + panel.Height); row++)
            {
                var (y, n) = (row + 0.5f, 0);
                for (int i = 0, j = pixels.Length - 1; i < pixels.Length; j = i++)
                {
                    var (a, b) = (pixels[i], pixels[j]);
                    if ((a.Y > y) != (b.Y > y) && n < crossings.Length)
                    {
                        crossings[n++] = a.X + ((y - a.Y) * (b.X - a.X) / (b.Y - a.Y));
                    }
                }

                SpanSort.Ascending(crossings[..n]);
                for (var c = 0; c + 1 < n; c += 2)
                {
                    var (from, to) = (
                        Math.Clamp(crossings[c], panel.Left, panel.Left + panel.Width),
                        Math.Clamp(crossings[c + 1], panel.Left, panel.Left + panel.Width)
                    );
                    if (to > from)
                    {
                        _lassoFill.Add((from, row, to - from, 1));
                    }
                }
            }

            count = _lassoFill.Count - start;
            _lassoKeys.Add((on, selection, start, count));
        }

        for (var i = start; i < start + count; i++)
        {
            var (x, y, width, height) = _lassoFill[i];
            list.DrawRect(x, y, width, height, color);
        }
    }

    /// <summary>Records a marker: a disc of 3.5 DIPs in a color, in a ring of the panel's background (rows I2b and I3a).</summary>
    private void Marker(RenderList list, Vector2 at, Color color, Theme theme)
    {
        var (radius, ring) = (3.5f * Scale, 4.5f * Scale);
        ReadOnlySpan<SectorTrapezoid> outer = [new SectorTrapezoid(0, MathF.Tau, ring, ring, 0, 0)];
        ReadOnlySpan<SectorTrapezoid> inner = [new SectorTrapezoid(0, MathF.Tau, radius, radius, 0, 0)];
        list.DrawSectors(outer, at, theme.PanelBackground);
        list.DrawSectors(inner, at, color);
    }

    /// <summary>Records the tooltip's box and lines (Issue #347 Decision 4): the default lines or the tool's formatter's.</summary>
    private void DrawTooltip(
        RenderList list,
        HoverTool tool,
        PlotPlan plan,
        Theme theme,
        (int Left, int Top, int Width, int Height) panel,
        float line
    )
    {
        var length = tool.TooltipFormat is null ? plan.WriteTooltip(Hover, _tooltip) : 0;
        if (tool.TooltipFormat is { } format)
        {
            if (!format(Hover, _tooltip, out length))
            {
                return;
            }

            if (length < 0 || length > _tooltip.Length)
            {
                throw new InvalidOperationException($"The TooltipFormat wrote {length} characters: a length from 0 to {_tooltip.Length}.");
            }
        }

        if (length == 0)
        {
            return;
        }

        DrawBox(list, _tooltip.AsSpan(0, length), _tooltipShaped, _hoverPixel, theme, panel, line);
    }

    /// <summary>
    /// Records a box of text at an anchor (rows I2b and I4b): at its lower right, on the other side where it would leave the
    /// panel; the theme's background with a border of 25 % of the foreground. The text is shaped into <paramref name="owned"/>,
    /// not into the shaping cache (Issue #378): a box's text is new in most frames, and in the cache each would put out a text
    /// the plot draws.
    /// </summary>
    private void DrawBox(
        RenderList list,
        ReadOnlySpan<char> text,
        OwnedText owned,
        Vector2 anchor,
        Theme theme,
        (int Left, int Top, int Width, int Height) panel,
        float line
    )
    {
        var style = new TextStyle(theme.Foreground, theme.TickLabelSize * Scale, theme.FontFamily, Vertical: TextBaseline.Top, Locale: theme.Locale);
        var shaped = owned.Shape(_renderer.Text, text, style);
        var size = shaped.Metrics;
        var (pad, offset) = (MathF.Round(4 * Scale), MathF.Round(12 * Scale));
        var (w, h) = (MathF.Ceiling(size.Width) + (2 * pad), MathF.Ceiling(size.Height) + (2 * pad));

        // At the anchor's lower right; across a side of the panel it would pass, on the other side of the anchor.
        var bx = anchor.X + offset + w > panel.Left + panel.Width ? anchor.X - offset - w : anchor.X + offset;
        var by = anchor.Y + offset + h > panel.Top + panel.Height ? anchor.Y - offset - h : anchor.Y + offset;
        (bx, by) = (MathF.Round(bx), MathF.Round(by));
        var border = theme.Foreground with { A = (byte)Math.Round(theme.Foreground.A * 0.25) };
        list.DrawRect(bx, by, w, h, theme.Background);
        list.DrawRect(bx, by, w, line, border);
        list.DrawRect(bx, by + h - line, w, line, border);
        list.DrawRect(bx, by, line, h, border);
        list.DrawRect(bx + w - line, by, line, h, border);
        list.DrawText(text, new Vector2(bx + pad, by + pad), style, shaped);
    }

    /// <summary>Returns whether a hover tool is still bound to a move.</summary>
    private bool Bound(HoverTool tool)
    {
        foreach (var binding in Bindings)
        {
            if (binding.Gesture.Kind == InputGestureKind.Move && binding.Tool == tool)
            {
                return true;
            }
        }

        return false;
    }

    private bool Pointer(in PointerEvent e)
    {
        // The pointer left the target: no tool reads it, and the hover ends (design §7.2, row I2b).
        if (e.Kind == PointerEventKind.Leave)
        {
            ClearHover(request: true);
            return false;
        }

        if (_captured is { } captured)
        {
            if (e.Kind == PointerEventKind.Cancel)
            {
                CancelCaptured();
                return true;
            }

            // The plot and the place of the press, wherever the pointer goes (design §6.2, row I1b).
            _context.Hit = _pressArea;
            Release(captured.OnPointer(e, _context));
            if (e.Kind == PointerEventKind.Up)
            {
                _pressed = false;
            }

            return true;
        }

        switch (e.Kind)
        {
            case PointerEventKind.Down:
                (_press, _pressArea, _dragging) = (e, Place(e.Position, out var inPlot), false);
                if (inPlot)
                {
                    _active = _pressArea.Panel;
                }

                // A press is taken when a drag or a click of its button may follow on its place (design §6.1).
                _pressed = Bound(e.Button, e.Modifiers, _pressArea.Kind);
                return _pressed;
            case PointerEventKind.Move when _pressed && !_dragging:
                var threshold = Options.DragThreshold * Scale;
                if (Math.Abs(e.Position.X - _press.Position.X) <= threshold && Math.Abs(e.Position.Y - _press.Position.Y) <= threshold)
                {
                    return true;
                }

                _dragging = true;
                StartDrag(e);
                return true;
            case PointerEventKind.Move when _pressed:
                return true;
            case PointerEventKind.Move:
                return Move(e);
            case PointerEventKind.Up when _pressed:
                _pressed = false;
                if (!_dragging)
                {
                    return Click(e);
                }

                return true;
            case PointerEventKind.Cancel:
                var had = _pressed;
                _pressed = false;
                return had;
            default:
                return false;
        }
    }

    private void StartDrag(in PointerEvent move)
    {
        _context.Hit = _pressArea;
        var press = _press with { Kind = PointerEventKind.Down, Button = _press.Button };
        foreach (var binding in Bindings)
        {
            if (
                binding.Gesture.Kind != InputGestureKind.Drag
                || binding.Gesture.Button != _press.Button
                || !Matches(binding, _press.Modifiers, _pressArea.Kind)
                || binding.Tool is not { } tool
            )
            {
                continue;
            }

            var result = tool.OnPointer(press, _context);
            if (result == ToolResult.Ignored)
            {
                continue;
            }

            if (result == ToolResult.Capture)
            {
                // The hover ends while a tool holds the pointer, so that no crosshair stays over the data it moves (row I2b).
                ClearHover(request: true);
                _captured = tool;
                Release(tool.OnPointer(move, _context));
            }

            return;
        }
    }

    private bool Click(in PointerEvent up)
    {
        var distance = Options.DoubleClickDistance * Scale;
        var count =
            _hasLastClick
            && _lastClick.Button == up.Button
            && Time.GetElapsedTime(_lastClick.Timestamp, up.Timestamp) <= Options.DoubleClickTime
            && Math.Abs(up.Position.X - _lastClick.Position.X) <= distance
            && Math.Abs(up.Position.Y - _lastClick.Position.Y) <= distance
                ? 2
                : 1;
        (_lastClick, _hasLastClick) = (up, count == 1);
        _context.Hit = _pressArea;
        foreach (var binding in Bindings)
        {
            if (
                binding.Gesture.Kind != InputGestureKind.Click
                || binding.Gesture.Button != _press.Button
                || binding.Gesture.ClickCount != count
                || !Matches(binding, _press.Modifiers, _pressArea.Kind)
            )
            {
                continue;
            }

            if (binding.Tool is { } tool)
            {
                if (tool.OnPointer(up, _context) != ToolResult.Ignored)
                {
                    return true;
                }
            }
            else if (Run(binding.Command))
            {
                return true;
            }
        }

        return false;
    }

    private bool Bound(PointerButtons button, ModifierKeys modifiers, HitAreaKind area)
    {
        foreach (var binding in Bindings)
        {
            if (
                binding.Gesture.Kind is InputGestureKind.Drag or InputGestureKind.Click
                && binding.Gesture.Button == button
                && Matches(binding, modifiers, area)
            )
            {
                return true;
            }
        }

        return false;
    }

    private void Release(ToolResult result)
    {
        if (result == ToolResult.Release)
        {
            _captured = null;
            RequestFrame();
        }
    }

    private void CancelCaptured()
    {
        if (_captured is { } tool)
        {
            _captured = null;
            tool.Cancel(_context);
            RequestFrame();
        }

        _pressed = false;
    }

    private bool Run(ViewCommand command)
    {
        if (command == ViewCommand.CancelTool)
        {
            var had = _captured is not null;
            CancelCaptured();
            return had;
        }

        // Escape's second entry: with no tool to cancel, the selections go (design §6.5, row I3a).
        if (command == ViewCommand.ClearSelection)
        {
            return ClearSelections();
        }

        // Escape's third entry (row I4b): with no selection to clear, the measurement goes.
        if (command == ViewCommand.ClearMeasurement)
        {
            return ClearMeasured();
        }

        // The plot and the panel last operated on (design §6.2, row I1b).
        var panel = _active;
        if (panel.Plot >= PlotCount || panel.Panel >= _states[panel.Plot].Panels)
        {
            return false;
        }

        var g = PanelOf(panel);
        var middle = new Vector2(g.Left + (g.Width / 2f), g.Top + (g.Height / 2f));
        var step = (float)Options.KeyPanFraction;
        switch (command)
        {
            case ViewCommand.Reset:
                Reset(panel, animate: true);
                return true;
            case ViewCommand.Back:
                return MoveInHistory(-1);
            case ViewCommand.Forward:
                return MoveInHistory(+1);
            case ViewCommand.ZoomIn:
                ZoomAt(panel, middle, Options.KeyZoomFactor, ViewAxes.All, animate: true, grouped: false);
                return true;
            case ViewCommand.ZoomOut:
                ZoomAt(panel, middle, 1 / Options.KeyZoomFactor, ViewAxes.All, animate: true, grouped: false);
                return true;
            case ViewCommand.PanLeft or ViewCommand.PanRight or ViewCommand.PanUp or ViewCommand.PanDown:
                // A key moves the view, so the data move the other way, as when they are dragged.
                var (dx, dy) = command switch
                {
                    ViewCommand.PanLeft => (step * g.Width, 0f),
                    ViewCommand.PanRight => (-step * g.Width, 0f),
                    ViewCommand.PanUp => (0f, step * g.Height),
                    _ => (0f, -step * g.Height),
                };
                Pan(panel, new Vector2(dx, dy), ViewAxes.All, grouped: false);
                return true;
            case ViewCommand.ViewTop:
                return Look(panel, PresetView3D.Top);
            case ViewCommand.ViewFront:
                return Look(panel, PresetView3D.Front);
            case ViewCommand.ViewSide:
                return Look(panel, PresetView3D.Side);
            case ViewCommand.ViewIsometric:
                return Look(panel, PresetView3D.Isometric);
            default:
                return false;
        }
    }

    /// <summary>
    /// Passes a proposal for a panel through the constraints and the limits, gives the shared axes to the panels that share
    /// them, and takes it as the target (design §6.2, row I1b). <paramref name="next"/> holds every axis of the panel, those
    /// that do not move at their target's value; an axis, or a camera, of <paramref name="follows"/> that ends at its range with no view has none.
    /// </summary>
    private void Commit(PanelId panel, PanelDomains next, ViewAxes moves, bool animate, HistoryMode history, LinkKinds follows = LinkKinds.None)
    {
        var (plot, p) = (panel.Plot, panel.Panel);
        var state = _states[plot];
        var spec = SpecOf(plot);
        var guide = PanelOf(panel);
        var now = Resolve(plot, p, state.Target[p]);
        var space = IsSpace(panel);
        _proposal.Start(panel, _reason, (guide.Left, guide.Top, guide.Width, guide.Height), next, space);
        foreach (var constraint in Constraints)
        {
            if (!constraint.Constrain(_proposal))
            {
                return;
            }
        }

        // A secondary scale that moved with its primary follows what the constraints did to the primary.
        var proposed = _proposal.Domains;
        var (x, y) = (proposed.X, proposed.Y);
        var (x2, y2) = space ? (proposed.X2, proposed.Y2) : (next.X2, next.Y2);
        if (!space && (moves & ViewAxes.X2) != 0 && (moves & ViewAxes.X) != 0)
        {
            x2 = Follow(next.X, x, x2, Reversed(spec.ScaleX) == Reversed(spec.ScaleX2));
        }

        if (!space && (moves & ViewAxes.Y2) != 0 && (moves & ViewAxes.Y) != 0)
        {
            y2 = Follow(next.Y, y, y2, Reversed(spec.ScaleY) == Reversed(spec.ScaleY2));
        }

        // The limits come last, so that no constraint takes a view past them.
        var flipped = PlanOf(plot).Guides.Flipped;
        var (alongX, alongY) = flipped ? (guide.Height, guide.Width) : (guide.Width, guide.Height);
        if (guide.Box is { } box)
        {
            // The box spans the shorter side of its rectangle, whichever way an axis runs. The camera, in y2, has no width.
            (alongX, alongY) = (Math.Min(box.Width, box.Height), Math.Min(box.Width, box.Height));
        }

        if (!ZoomLimits.Wide(x, alongX) || !ZoomLimits.Wide(y, alongY) || !ZoomLimits.Wide(x2, alongX) || (!space && !ZoomLimits.Wide(y2, alongY)))
        {
            return;
        }

        // An axis the proposal leaves where it was keeps its target: one with no view goes on following the data, and a camera
        // the spec's. So does a y that an AutoRangeY fitted to x: new rows change its fit. Over an x with no row it has nothing
        // to fit yet, and waits for the rows to come, whatever y was asked for. A table whose rows do not grow has none, and y
        // takes a view.
        var current = state.Target[p];
        var asked = ViewRange.FromScale(x);
        var fitted =
            PlotPlan.IsNone(current.Y)
            && spec.Data.Rows is not null
            && PlanOf(plot).YFits
            && (TryVisibleY(panel, asked, out var fit) ? y == fit.ToScale().Anchor() : PlanOf(plot).ShowsNoRow(asked.ToScale()));
        var followX = (follows & LinkKinds.ViewX) != 0 && SameRange(x, Home(plot, p).X);
        var viewX = Kept(followX, x, now.X, current.X);
        var home = Resolve(plot, p, PanelDomains.None with { X = viewX });
        var followY = fitted || ((follows & LinkKinds.ViewY) != 0 && SameRange(y, home.Y));

        // The z and the camera of three dimensions, in the places of the secondary scales, follow on their own.
        var followX2 = space ? (follows & LinkKinds.ViewZ) != 0 && SameRange(x2, home.X2) : followX;
        var followY2 =
            space ? (follows & LinkKinds.Camera) != 0 && SameRange(y2, home.Y2)
            : fitted ? PlotPlan.IsNone(current.Y2) && (moves & (ViewAxes.Y | ViewAxes.Y2)) != ViewAxes.Y2
            : followY;
        var view = new PanelDomains(
            viewX,
            Kept(followY, y, now.Y, current.Y),
            Kept(followX2, x2, now.X2, current.X2),
            Kept(followY2, y2, now.Y2, current.Y2)
        );
        state.Target.CopyTo(state.Work, 0);
        state.Work[p] = view;
        Share(plot, p, state.Work);
        Apply(plot, animate, history);

        static ScaleRange Kept(bool follows, in ScaleRange next, in ScaleRange now, in ScaleRange current) =>
            follows ? ScaleRange.None
            : SameRange(next, now) ? current
            : next;
    }

    /// <summary>Gives a panel's shared axes to every panel of a facet that shares them (design §6.2, row I1b).</summary>
    private void Share(int plot, int panel, PanelDomains[] views)
    {
        var shared = SharedViews(plot);
        if (shared == LinkKinds.None)
        {
            return;
        }

        var (shareX, shareY) = ((shared & LinkKinds.ViewX) != 0, (shared & LinkKinds.ViewY) != 0);

        // The z and the camera of three dimensions stand in the places of the secondary scales.
        var (shareX2, shareY2) = IsSpace(plot) ? ((shared & LinkKinds.ViewZ) != 0, (shared & LinkKinds.Camera) != 0) : (shareX, shareY);
        var source = views[panel];
        for (var q = 0; q < views.Length; q++)
        {
            var view = views[q];
            views[q] = new PanelDomains(
                shareX ? source.X : view.X,
                shareY ? source.Y : view.Y,
                shareX2 ? source.X2 : view.X2,
                shareY2 ? source.Y2 : view.Y2
            );
        }
    }

    /// <summary>
    /// Takes a plot's work views as its target (design §6.2): animates to them or shows them, writes the history, and tells
    /// each panel whose view changed.
    /// </summary>
    private void Apply(int plot, bool animate, HistoryMode history)
    {
        var state = _states[plot];
        var changed = false;
        for (var p = 0; p < state.Panels && !changed; p++)
        {
            changed = !Same(state.Work[p], state.Target[p]);
        }

        if (!changed)
        {
            return;
        }

        // The view drawn now, the animation moved to this time: a change that comes while one runs starts from where the
        // view is now, not where the last frame drew it. Otherwise a wheel turned at each frame would restart the animation at
        // its start each time, and the view would not move until the turns stop.
        Animate(plot);
        if (animate && Options.ZoomAnimation > TimeSpan.Zero)
        {
            state.Shown.CopyTo(state.From, 0);
            (state.AnimationStart, state.Animating) = (Time.GetTimestamp(), true);
        }
        else
        {
            state.Animating = false;
            state.Work.CopyTo(state.Shown, 0);
        }

        // The old target stays in the work views to tell which panels changed.
        (state.Target, state.Work) = (state.Work, state.Target);
        switch (history)
        {
            case HistoryMode.Push:
                Push(state);
                break;
            case HistoryMode.Group:
                var now = Time.GetTimestamp();
                if (
                    state.LastWasGroup
                    && Time.GetElapsedTime(state.LastGroupTimestamp, now) < Options.WheelGroupGap
                    && state.Position == state.Count - 1
                )
                {
                    state.Target.CopyTo(state.Entry(state.Position));
                }
                else
                {
                    Push(state);
                }

                (state.LastGroupTimestamp, state.LastWasGroup) = (now, true);
                break;
        }

        if (history != HistoryMode.Group)
        {
            state.LastWasGroup = false;
        }

        RequestFrame();

        // A link's commit tells its changes after it, in the order of the panels (row I3b, Issue #373 Decision 10).
        if (_linkCommit)
        {
            for (var p = 0; p < state.Panels; p++)
            {
                if (!Same(state.Work[p], state.Target[p]))
                {
                    _linkNotices.Add(new PanelId(plot, p));
                }
            }

            return;
        }

        // The panels that moved wait to be copied before anyone is told, so that a handler's change is copied after them.
        for (var p = 0; p < state.Panels && !_quietLinks; p++)
        {
            var (before, after) = (state.Work[p], state.Target[p]);

            // A link copies the primary scales (Issue #373 Decision 2): a change of a secondary scale alone copies nothing.
            var kinds =
                (SameRange(before.X, after.X) ? LinkKinds.None : LinkKinds.ViewX) | (SameRange(before.Y, after.Y) ? LinkKinds.None : LinkKinds.ViewY);
            if (IsSpace(plot))
            {
                kinds |= SameRange(before.Z, after.Z) ? LinkKinds.None : LinkKinds.ViewZ;
                kinds |= before.Camera == after.Camera ? LinkKinds.None : LinkKinds.Camera;
            }

            QueueView(plot, p, kinds, animate);
        }

        var outer = !_draining;
        _draining = true;
        try
        {
            for (var p = 0; p < state.Panels; p++)
            {
                if (!Same(state.Work[p], state.Target[p]))
                {
                    Notify(plot, p, _reason);
                }
            }

            if (outer)
            {
                Drain();
            }
        }
        finally
        {
            if (outer)
            {
                _draining = false;
            }
        }
    }

    private void Push(PlotState state)
    {
        if (SameViews(state.Entry(state.Position), state.Target))
        {
            return;
        }

        state.Push(state.Target, Options.HistoryDepth);
    }

    private void Notify(int plot, int panel, ViewChangeReason reason)
    {
        if (ViewChanged is { } handler)
        {
            var view = Resolve(plot, panel, _states[plot].Target[panel]);
            handler(new ViewChange(new PanelId(plot, panel), reason, view, IsSpace(plot)));
        }
    }

    private void Animate(int plot)
    {
        var state = _states[plot];
        if (!state.Animating)
        {
            return;
        }

        var t = Time.GetElapsedTime(state.AnimationStart).TotalMilliseconds / Options.ZoomAnimation.TotalMilliseconds;
        if (t >= 1)
        {
            state.Target.CopyTo(state.Shown, 0);
            state.Animating = false;
            return;
        }

        // A cubic ease out (design §6.2): fast at first, slowing to the end.
        var eased = 1 - Math.Pow(1 - Math.Max(t, 0), 3);
        for (var p = 0; p < state.Panels; p++)
        {
            var (from, to) = (state.From[p], state.Target[p]);
            var (start, end) = (Resolve(plot, p, from), Resolve(plot, p, to));
            if (IsSpace(plot))
            {
                state.Shown[p] = PanelDomains.OfSpace(
                    Lerp(from.X, to.X, start.X, end.X, eased),
                    Lerp(from.Y, to.Y, start.Y, end.Y, eased),
                    Lerp(from.Z, to.Z, start.Z, end.Z, eased),
                    from.Camera is null && to.Camera is null ? null : CameraMotion3D.Interpolate(start.Camera!.Value, end.Camera!.Value, eased)
                );
                continue;
            }

            state.Shown[p] = new PanelDomains(
                Lerp(from.X, to.X, start.X, end.X, eased),
                Lerp(from.Y, to.Y, start.Y, end.Y, eased),
                Lerp(from.X2, to.X2, start.X2, end.X2, eased),
                Lerp(from.Y2, to.Y2, start.Y2, end.Y2, eased)
            );
        }
    }

    /// <summary>Returns whether a plot alone, or a figure of a number of plots, shares no states with what is set now.</summary>
    private bool StartsAnew(bool plotAlone, int count) => (plotAlone ? _figure is not null : _plot is not null) || _states.Length != count;

    /// <summary>
    /// Ends a drag held over the plots drawn and drops their selections, before plots that share no states with them: the tool
    /// and the listeners are told while the plots drawn are still there to ask about.
    /// </summary>
    private void LeavePlots()
    {
        CancelCaptured();
        _ = ClearSelections();
    }

    /// <summary>
    /// Makes the states of another number of plots (design §6.2). Until their first frame no plot is drawn, as before the
    /// engine's first: the layout on the screen is of plots whose states are gone.
    /// </summary>
    private void NewStates(int count)
    {
        // The plans of a figure draw the next figure's plots too: what they keep of the selections and the dragged annotations
        // goes. A plot alone and a figure do not share plans, and the one not set any more has none left here.
        for (var k = 0; _plot is null && k < PlotCount; k++)
        {
            PlanOf(k).SetSelection(null, []);
            PlanOf(k).SetAnnotationShifts([]);
        }

        // From here no plot is drawn.
        _drawn = false;
        _states = new PlotState[count];
        for (var k = 0; k < count; k++)
        {
            _states[k] = new PlotState();
        }

        _selections = new Selection2D?[count];
        _selectionVersions = new long[count];
        _applied = [];

        // The links' slots are built again.
        _linksDirty = true;

        _shownViews = new PanelDomains[count][];
        _follows = new FollowRule[count];
        (_active, _inGesture) = (default, false);
        (_shifts, _sources, _dragPlot) = (new AnnotationShift[count][], new AnnotationSpec[count][], -1);
    }

    private PlotState? Active() => _active.Plot < PlotCount && _states[_active.Plot].Panels > 0 ? _states[_active.Plot] : null;

    private PlotPlan PlanOf(int plot) => _plot is not null ? _renderer.Plan! : _renderer.Figure!.Plans[plot];

    /// <summary>Returns the spec of a plot drawn: a view, a pixel, and a link are of the layout its frame made (design §7.1).</summary>
    private PlotSpec SpecOf(int plot) => _drawnPlot ?? FigurePlan.PlotAt(_drawnFigure!, plot);

    /// <summary>Returns the spec of a plot set, which the next frame draws.</summary>
    private PlotSpec SetSpecOf(int plot) => _plot ?? FigurePlan.PlotAt(_figure!, plot);

    private PanelGuide PanelOf(PanelId panel) => PlanOf(panel.Plot).Guides.PanelAt(panel.Panel);

    /// <summary>Returns what a panel's axes show with no view (row C4b): the full range, or the latest one x follows.</summary>
    private PanelDomains Home(int plot, int panel)
    {
        var home = PlanOf(plot).Home;
        if (panel < home.Length)
        {
            return home[panel];
        }

        // Nothing is laid out yet, as in a target too small: a camera needs no layout.
        return SpecOf(plot).Coord is Cartesian3DCoordSpec space
            ? PanelDomains.OfSpace(ScaleRange.None, ScaleRange.None, ScaleRange.None, space.Camera)
            : PanelDomains.None;
    }

    /// <summary>
    /// Returns a view with each axis that has none at its home range: beside a view of x, a y that an <see cref="AutoRangeY"/>
    /// fits is of that x's rows (row C4b).
    /// </summary>
    private PanelDomains Resolve(int plot, int panel, in PanelDomains view)
    {
        var home = Home(plot, panel);
        if (!PlotPlan.IsNone(view.X) && (PlotPlan.IsNone(view.Y) || PlotPlan.IsNone(view.Y2)))
        {
            home = PlanOf(plot).HomeBeside(panel, view.X, home);
        }

        return new PanelDomains(
            PlotPlan.IsNone(view.X) ? home.X : view.X,
            PlotPlan.IsNone(view.Y) ? home.Y : view.Y,
            PlotPlan.IsNone(view.X2) ? home.X2 : view.X2,
            PlotPlan.IsNone(view.Y2) ? home.Y2 : view.Y2
        );
    }

    /// <summary>
    /// Returns the axes an operation may move on a plot (design §6.2, row I1b): of those asked, a cartesian plot's x, y, and
    /// secondary scales, a polar plot's radius alone, and x, y, and z of a plot in three dimensions. A second axis with no
    /// secondary scale is a transform's, which follows its primary: asking for it moves the primary.
    /// </summary>
    private ViewAxes Movable(int plot, ViewAxes axes)
    {
        axes = WithScales(plot, axes);
        return SpecOf(plot).Coord switch
        {
            PolarCoordSpec { Theta: var theta } => axes & (theta == PolarTheta.X ? ViewAxes.Y : ViewAxes.X),
            Cartesian3DCoordSpec => axes,
            _ => axes & ~ViewAxes.Z,
        };
    }

    /// <summary>Returns axes with each secondary one that has no scale of its own replaced by its primary.</summary>
    private ViewAxes WithScales(int plot, ViewAxes axes)
    {
        var spec = SpecOf(plot);
        if (spec.ScaleX2 is null && (axes & ViewAxes.X2) != 0)
        {
            axes = (axes & ~ViewAxes.X2) | ViewAxes.X;
        }

        if (spec.ScaleY2 is null && (axes & ViewAxes.Y2) != 0)
        {
            axes = (axes & ~ViewAxes.Y2) | ViewAxes.Y;
        }

        return axes;
    }

    /// <summary>
    /// Returns a pixel's share along the x and the y scale over a panel, 0 at the low end and 1 at the high end, each scale's
    /// direction taken (row I1b): of the primary scales, or of the secondary ones. In polar coordinates the radius's share is
    /// the distance from the center's, 0 at the inner edge.
    /// </summary>
    private (double X, double Y) Fractions(PanelId panel, Vector2 pixel, bool secondary)
    {
        var (spec, g) = (SpecOf(panel.Plot), PanelOf(panel));
        var (scaleX, scaleY) = secondary ? ((ScaleSpec?)spec.ScaleX2, (ScaleSpec?)spec.ScaleY2) : (spec.ScaleX, spec.ScaleY);
        double x,
            y;
        if (g.Polar is { } polar)
        {
            var (dx, dy) = (pixel.X - polar.CenterX, pixel.Y - polar.CenterY);
            var radius = (Math.Sqrt((dx * dx) + (dy * dy)) - polar.Inner) / Math.Max(polar.Radius - polar.Inner, 1);
            (x, y) = polar.ThetaIsX ? (0.0, radius) : (radius, 0.0);
        }
        else
        {
            var across = (pixel.X - g.Left) / (double)Math.Max(g.Width, 1);
            var up = (g.Top + g.Height - pixel.Y) / (double)Math.Max(g.Height, 1);
            (x, y) = PlanOf(panel.Plot).Guides.Flipped ? (up, across) : (across, up);
        }

        return (Reversed(scaleX) ? 1 - x : x, Reversed(scaleY) ? 1 - y : y);
    }

    /// <summary>
    /// Returns the shares of the x and the y range a move of pixels shifts the views by, so that the data follow the pointer
    /// (row I1b): each scale's direction taken. In polar coordinates a move up moves the radius's data outward.
    /// </summary>
    private (double X, double Y) PanShares(PanelId panel, Vector2 pixels, bool secondary)
    {
        var (spec, g) = (SpecOf(panel.Plot), PanelOf(panel));
        var (scaleX, scaleY) = secondary ? ((ScaleSpec?)spec.ScaleX2, (ScaleSpec?)spec.ScaleY2) : (spec.ScaleX, spec.ScaleY);
        double x,
            y;
        if (g.Polar is { } polar)
        {
            var outward = -pixels.Y / (double)Math.Max(polar.Radius - polar.Inner, 1);
            (x, y) = polar.ThetaIsX ? (0.0, outward) : (outward, 0.0);
        }
        else
        {
            var (across, up) = (pixels.X / (double)Math.Max(g.Width, 1), -pixels.Y / (double)Math.Max(g.Height, 1));
            (x, y) = PlanOf(panel.Plot).Guides.Flipped ? (up, across) : (across, up);
        }

        return (Reversed(scaleX) ? x : -x, Reversed(scaleY) ? y : -y);
    }

    /// <summary>
    /// Returns the shares of the x, the y, and the z range a move of pixels shifts the view of a panel in three dimensions by
    /// (design §13.8): the move along the screen's right and up, taken into the box's coordinates at the depth of its center,
    /// where the data follow the pointer; each scale's direction taken.
    /// </summary>
    private Double3 SpaceShares(PanelId panel, Vector2 pixels, in Camera3D camera)
    {
        if (PanelOf(panel).Box is not { IsEmpty: false } box)
        {
            return default;
        }

        var spec = SpecOf(panel.Plot);
        var basis = CameraBasis3D.Of(camera);

        // The bounding sphere's plane through the center: 2√3 of the box over the shorter side, less the field of view's part
        // (BoxTransform3D.WriteBoxToClip).
        var perPixel = 2 * BoxExtent3D.Radius / (Math.Cos(camera.Projection.FieldOfView / 2) * Math.Min(box.Width, box.Height));
        var (across, up) = (pixels.X * perPixel, -pixels.Y * perPixel);
        return new Double3(Share(0, Reversed(spec.ScaleX)), Share(1, Reversed(spec.ScaleY)), Share(2, Reversed(spec.ScaleZ)));

        double Share(int axis, bool reversed)
        {
            var share = ((basis.Right[axis] * across) + (basis.Up[axis] * up)) / (2 * box.Extent.Half[axis]);
            return reversed ? share : -share;
        }
    }

    private void CheckPanel(PanelId panel)
    {
        CheckThread();
        if (PlotCount == 0)
        {
            throw new InvalidOperationException("The engine has drawn no frame of its plot yet: a view needs the plot's layout.");
        }

        if (panel.Plot < 0 || panel.Plot >= PlotCount || panel.Panel < 0 || panel.Panel >= _states[panel.Plot].Panels)
        {
            throw new ArgumentOutOfRangeException(nameof(panel), panel, "The engine draws no such panel.");
        }
    }

    private void CheckThread()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Environment.CurrentManagedThreadId != _thread)
        {
            throw new InvalidOperationException("A PlotEngine is called from the thread that made it only (design §6.1).");
        }
    }

    private void Record<T>(in T e)
        where T : struct
    {
        if (_recording is not { } writer)
        {
            return;
        }

        var stamp = e switch
        {
            PointerEvent p => p.Timestamp,
            WheelEvent w => w.Timestamp,
            KeyEvent k => k.Timestamp,
            GestureEvent g => g.Timestamp,
            _ => Time.GetTimestamp(),
        };
        var elapsed = Time.GetElapsedTime(_lastRecorded, stamp);
        _lastRecorded = stamp;
        writer.WriteLine(InputLog.Line(elapsed, e));
    }

    private enum HistoryMode
    {
        None,
        Push,
        Group,
    }

    /// <summary>
    /// The views of a plot (design §6.2, row I1b): the target, what is drawn, where an animation started, each a panel's
    /// domains, and the history, whose entries hold every panel's views.
    /// </summary>
    private sealed class PlotState
    {
        private PanelDomains[] _history = [];

        public PanelDomains[] Target { get; set; } = [];

        public PanelDomains[] Shown { get; private set; } = [];

        public PanelDomains[] From { get; private set; } = [];

        /// <summary>Gets or sets the views a change builds before it is taken; then the target before it.</summary>
        public PanelDomains[] Work { get; set; } = [];

        /// <summary>Gets each panel's full ranges as they were told last (row C4b).</summary>
        public PanelDomains[] Full { get; private set; } = [];

        /// <summary>Gets or sets what the plot's x axis follows with no view (row C4b): it outlives the views and the mappings.</summary>
        public XFollow Follow { get; set; }

        public int Panels { get; private set; }

        public int Count { get; private set; } = 1;

        public int Position { get; set; }

        public long AnimationStart { get; set; }

        public bool Animating { get; set; }

        public long LastGroupTimestamp { get; set; } = long.MinValue;

        public bool LastWasGroup { get; set; }

        /// <summary>Gets or sets a value indicating whether a gesture moved the plot's views.</summary>
        public bool Touched { get; set; }

        /// <summary>Starts over with a number of panels: no view, a history of the full view alone.</summary>
        public void Size(int panels)
        {
            if (panels != Panels)
            {
                (Target, Shown, From, Work) = (
                    new PanelDomains[panels],
                    new PanelDomains[panels],
                    new PanelDomains[panels],
                    new PanelDomains[panels]
                );
                _history = new PanelDomains[panels];
                Full = new PanelDomains[panels];
                Full.AsSpan().Fill(PanelDomains.None);
                Panels = panels;
            }

            Target.AsSpan().Fill(PanelDomains.None);
            Shown.AsSpan().Fill(PanelDomains.None);
            _history.AsSpan().Fill(PanelDomains.None);
            (Count, Position, Animating, LastWasGroup, Touched) = (1, 0, false, false, false);
        }

        public Span<PanelDomains> Entry(int index) => _history.AsSpan(index * Panels, Panels);

        /// <summary>
        /// Adds an entry after the current one, dropping those after it and the oldest past the depth. The entries' room is
        /// taken once, for the whole depth, at the first push, so that the history does not allocate each time it grows.
        /// </summary>
        public void Push(ReadOnlySpan<PanelDomains> views, int depth)
        {
            var room = (depth + 1) * Panels;
            if (_history.Length < room)
            {
                var grown = new PanelDomains[room];
                _history.AsSpan(0, Count * Panels).CopyTo(grown);
                _history = grown;
            }

            var count = Position + 2;
            views.CopyTo(Entry(count - 1));
            while (count > Math.Max(depth, 1))
            {
                _history.AsSpan(Panels, (count - 1) * Panels).CopyTo(_history);
                count--;
            }

            (Count, Position) = (count, count - 1);
        }
    }

    /// <summary>
    /// The limits every view keeps, which no application removes (design §6.2): a range wide enough that the panel's
    /// boundaries increase strictly (§4.8), with both ends finite and a finite width (§4.8 "範囲の幅").
    /// </summary>
    internal static class ZoomLimits
    {
        // 2^-48 of the panel's pixels: past the boundaries' rounding, which differences in [0, 1) bound by about 2^-52 each.
        private const double Least = 1.0 / (1L << 48);

        /// <summary>Returns whether a range keeps the limits; an axis with no range does.</summary>
        public static bool Wide(in ScaleRange range, int pixels) =>
            PlotPlan.IsNone(range)
            || (
                double.IsFinite(range.Lower)
                && double.IsFinite(range.Upper)
                && range.HasFiniteWidth
                && range.Upper - range.Lower > Least * Math.Max(pixels, 1) * Math.Max(1, Math.Abs(range.Upper))
            );
    }
}

/// <summary>The lines of a recording of input (design §6.6): the header and one line an event.</summary>
internal static class InputLog
{
    public const string Magic = "hyperplot-input 1";

    public static string Header(int width, int height, float scale) =>
        string.Create(CultureInfo.InvariantCulture, $"{Magic} width={width} height={height} scale={scale:R}");

    public static string Line<T>(TimeSpan elapsed, in T e)
        where T : struct
    {
        var t = (long)Math.Round(elapsed.TotalMicroseconds);
        return e switch
        {
            PointerEvent p => string.Create(
                CultureInfo.InvariantCulture,
                $"t={t} pointer {p.Kind} x={p.Position.X:R} y={p.Position.Y:R} button={p.Button} buttons={p.Buttons} mods={p.Modifiers} kind={p.Device}"
            ),
            WheelEvent w => string.Create(
                CultureInfo.InvariantCulture,
                $"t={t} wheel x={w.Position.X:R} y={w.Position.Y:R} dx={w.DeltaX:R} dy={w.DeltaY:R} mods={w.Modifiers}"
            ),
            KeyEvent k => string.Create(CultureInfo.InvariantCulture, $"t={t} key {k.Kind} key={k.Key} mods={k.Modifiers} repeat={k.IsRepeat}"),
            GestureEvent g => string.Create(
                CultureInfo.InvariantCulture,
                $"t={t} gesture {g.Kind} x={g.Position.X:R} y={g.Position.Y:R} scale={g.Scale:R} dx={g.Delta.X:R} dy={g.Delta.Y:R}"
            ),
            _ => throw new ArgumentException("Not an input event.", nameof(e)),
        };
    }
}
