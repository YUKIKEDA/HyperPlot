using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.Wpf;

/// <summary>
/// Shows a plot or a figure in WPF and passes the user's input to it (design §7.2, requirement H-2): set <see cref="Spec"/>,
/// and use <see cref="Engine"/> for the views, the bindings, the constraints, and the notices. The plot is drawn with
/// Direct3D 11 and shown through <c>D3DImage</c>, so WPF elements can be placed over it; when WPF renders in software, its
/// front buffer is lost, or the backend is on another adapter, the frames are read back into a <c>WriteableBitmap</c>
/// instead (requirement H-3).
/// </summary>
/// <remarks>
/// A view is used from its dispatcher's thread. The views of a dispatcher share a backend, released when the dispatcher shuts
/// down; <see cref="Dispose"/> releases a view's own resources earlier.
/// </remarks>
public sealed partial class HyperPlotView : FrameworkElement, IDisposable
{
    /// <summary>Identifies the <see cref="Spec"/> dependency property.</summary>
    public static readonly DependencyProperty SpecProperty = DependencyProperty.Register(
        nameof(Spec),
        typeof(SpecNode),
        typeof(HyperPlotView),
        new PropertyMetadata(null, (view, e) => ((HyperPlotView)view).OnSpecChanged((SpecNode?)e.NewValue)),
        value => value is null or PlotSpec or FigureSpec
    );

    private readonly HostResources _host;
    private readonly D3D11Backend _backend;
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private readonly D3DImage _d3dImage = new();
    private readonly TouchTracker _touch = new();
    private readonly EventHandler _onRendering;

    // The shared textures opened in Direct3D 9Ex, by handle: the two of the shared surface, at most.
    private readonly (nint Handle, nint Surface)[] _opened = new (nint, nint)[2];
    private D3D11SharedSurface? _shared;
    private D3D11ReadbackSurface? _readback;
    private WriteableBitmap? _bitmap;
    private HwndSource? _source;
    private nint _shown;
    private (double X, double Y) _dpi = (1, 1);
    private (int Width, int Height, float Scale) _size = (1, 1, 1);
    private bool _sized;
    private bool _resizing;
    private bool _wanted;
    private bool _polling;
    private bool _pollingShared;
    private bool _hooked;
    private bool _pressed;
    private bool _releasing;

    // WPF still sends a disposed view its input while it stays in a window or the mouse device still holds it as the
    // element under the mouse (Issue #601), and its size and spec can still change: each of those returns at once.
    private bool _disposed;

    static HyperPlotView()
    {
        FocusableProperty.OverrideMetadata(typeof(HyperPlotView), new FrameworkPropertyMetadata(true));
    }

    /// <summary>Initializes a new instance of the <see cref="HyperPlotView"/> class with its dispatcher's backend.</summary>
    /// <exception cref="InvalidOperationException">No Direct3D 11 device could be made, WARP included.</exception>
    public HyperPlotView()
    {
        _host = HostResources.ForCurrentThread();
        _backend = _host.Backend;
        _onRendering = OnRendering;
        Engine = Initialize(null, null);
        WatchSummary();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="HyperPlotView"/> class with a backend of the application's, which it
    /// disposes after the view. A backend on another adapter than WPF's is read back (design §7.2).
    /// </summary>
    /// <param name="backend">The backend; used from this thread only.</param>
    /// <exception cref="ArgumentNullException"><paramref name="backend"/> is null.</exception>
    public HyperPlotView(D3D11Backend backend)
        : this(backend, null, null) { }

    /// <summary>
    /// Initializes a new instance of the <see cref="HyperPlotView"/> class with a backend, the engine's clock, and its workers.
    /// Tests only.
    /// </summary>
    internal HyperPlotView(D3D11Backend backend, TimeProvider? time, PlotWorkerPool? pool)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _host = HostResources.ForCurrentThread();
        _backend = backend;
        _onRendering = OnRendering;
        Engine = Initialize(time, pool);
        WatchSummary();
    }

    /// <summary>
    /// Gets or sets what the view shows: a <see cref="PlotSpec"/> or a <see cref="FigureSpec"/>; null shows nothing. Another
    /// <see cref="SpecNode"/> throws <see cref="ArgumentException"/>, and a spec that does not check throws as
    /// <see cref="PlotEngine.SetPlot"/> and <see cref="PlotEngine.SetFigure"/> do.
    /// </summary>
    public SpecNode? Spec
    {
        get => (SpecNode?)GetValue(SpecProperty);
        set => SetValue(SpecProperty, value);
    }

    /// <summary>Gets the engine that draws and takes the input: its views, bindings, constraints, options, and notices.</summary>
    public PlotEngine Engine { get; }

    /// <summary>
    /// Gets or sets how much longer this machine's GPU takes to draw raw points than the reference machine's (design §5.5.2
    /// "ほかの機械", §7.2, §8.4 "倍率"): the view's backend's <see cref="FrameTick.GpuTimeScale"/>, 1 by default, one value
    /// for every view of the backend, as those of one <c>Dispatcher</c> share. Another value asks this view for a frame,
    /// drawn with the new scale; the other views of the backend take it at their next frame. After <see cref="Dispose"/>,
    /// a set does nothing and checks nothing, as a new size or spec does. The backend's tick does not check the thread; the
    /// view does, as it does for its other members.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or not above 0, on a view not disposed; the value stays.</exception>
    /// <exception cref="InvalidOperationException">The value is set from another thread than the view's, on a view not disposed; the value stays.</exception>
    public double GpuTimeScale
    {
        get => _backend.Tick.GpuTimeScale;
        set => SetGpuTimeScale(value);
    }

    /// <summary>
    /// Gets the least share of the points the last frame drew of a <see cref="PointDraw.Points"/> layer (design §5.5.2
    /// "`Points` と予算", §7.2): the engine's <see cref="PlotEngine.PointFraction"/>, 1 when every such layer drew all its
    /// points in view, below 1 when they were thinned to fit the GPU budget. The picture does not say so.
    /// </summary>
    public double PointFraction => Engine.PointFraction;

    /// <summary>Gets the backend the view draws with.</summary>
    internal D3D11Backend Backend => _backend;

    /// <summary>Gets the resources the view's dispatcher shares.</summary>
    internal HostResources Host => _host;

    /// <summary>Gets a value indicating whether <c>D3DImage</c> has its front buffer, whatever <see cref="FrontBuffer"/> says. Tests only (Issue #299).</summary>
    internal bool FrontBufferAvailable => _d3dImage.IsFrontBufferAvailable;

    /// <summary>Gets the shared surface the frames are copied to, or null. Tests only (Issue #299).</summary>
    internal D3D11SharedSurface? SharedSurface => _shared;

    /// <summary>Gets the surface the frames are read back through, or null. Tests only.</summary>
    internal D3D11ReadbackSurface? ReadbackSurface => _readback;

    /// <summary>Gets the shared texture <c>D3DImage</c> shows, or 0. Tests only.</summary>
    internal nint ShownHandle => _shown;

    /// <summary>Gets the bitmap the read-back frames go to, or null. Tests only.</summary>
    internal WriteableBitmap? Bitmap => _bitmap;

    /// <summary>Gets the image's source: the <c>D3DImage</c>, the bitmap, or null. Tests only.</summary>
    internal ImageSource? Shown => _image.Source;

    /// <summary>Gets a value indicating whether the view waits for <c>CompositionTarget.Rendering</c>. Tests only.</summary>
    internal bool Hooked => _hooked;

    /// <summary>Gets a value indicating whether the view draws a frame at its next tick. Tests only.</summary>
    internal bool Wanted => _wanted;

    /// <summary>
    /// Gets the number of frames the view has drawn and copied, not counting one a device loss stopped (Issue #305). Tests
    /// only: a test that pumps the dispatcher may see WPF's own tick draw a frame it waited for.
    /// </summary>
    internal int FramesDrawn { get; private set; }

    /// <summary>Gets or sets whether the front buffer is there, in place of <c>D3DImage</c>'s; null reads it. Tests only.</summary>
    internal bool? FrontBuffer { get; set; }

    /// <summary>Gets a value indicating whether the frames go through the shared textures (else they are read back).</summary>
    internal bool UsesSharedTextures =>
        _host.D3D9 is { HasDevice: true } d3d9 && _backend.AdapterLuid == d3d9.AdapterLuid && (FrontBuffer ?? _d3dImage.IsFrontBufferAvailable);

    /// <inheritdoc />
    protected override int VisualChildrenCount => 1;

    /// <summary>
    /// Releases the view's engine and surfaces, and the mouse and the touches it captured. The backend stays with its owner.
    /// The view takes no more input, size, or spec.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // A drag the view held would keep the mouse and the fingers on a view that no longer takes their release.
        _pressed = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        ReleaseAllTouchCaptures();
        Detach();
        ReleaseOpened();
        _shared?.Dispose();
        _readback?.Dispose();
        Engine.Dispose();
    }

    /// <summary>
    /// Draws the frame the engine asked for and shows it, or shows a copy that was not done at the last tick (design §7.2).
    /// What <c>CompositionTarget.Rendering</c> runs; the tests call it to draw without waiting for WPF's ticks.
    /// </summary>
    /// <param name="tick">
    /// The mark of WPF's display tick: the <c>Dispatcher</c>'s count of <c>CompositionTarget.Rendering</c> events, the same
    /// for every view of the <c>Dispatcher</c> in the event (design §8.4 "tick の始め方"), passed to
    /// <see cref="PlotEngine.RenderFrame"/>; null for none, which never skips.
    /// </param>
    internal void Render(TimeSpan? tick = null)
    {
        if (_disposed)
        {
            return;
        }

        if (Spec is null || !_sized || !IsVisible)
        {
            // Nothing to draw: the tick is left until a spec, a size, or the view shown again asks again (design §7.2).
            Unhook();
            return;
        }

        if (_wanted && _host.D3D9 is { HasDevice: false } d3d9)
        {
            // The Direct3D 9Ex device could not be made: tried again once a frame, which is read back until it is (design §7.2).
            _ = d3d9.EnsureDevice();
        }

        var shared = UsesSharedTextures;
        if (_polling && shared != _pollingShared)
        {
            // The way changed while a copy waited (the front buffer, the Direct3D 9Ex device): the frame is drawn again.
            (_polling, _wanted) = (false, true);
        }

        try
        {
            if (_wanted)
            {
                _wanted = false;
                bool skipped;
                using (_backend.BeginFrame())
                {
                    if (_resizing)
                    {
                        // A size the device loss kept from the engine: the frame has made the device again.
                        Engine.Resize(_size.Width, _size.Height, _size.Scale);
                        _resizing = false;
                    }

                    Engine.RenderFrame(tick);

                    // A skipped tick (design §7.2 "飛ばした tick") sends no copy, so that the outer frame sends nothing; the
                    // engine asked for the frame again, which stays wanted for the next tick.
                    skipped = Engine.LastFrameSkipped;
                    if (!skipped && shared)
                    {
                        Shared().Present(Engine.Target);
                    }
                    else if (!skipped)
                    {
                        Readback().Present(Engine.Target);
                    }
                }

                if (!skipped)
                {
                    // Counted once drawn and copied: a frame that a device loss stopped is not one.
                    FramesDrawn++;
                    FrameDrawnForSummary();

                    (_polling, _pollingShared) = (true, shared);
                }
                else if (shared == _pollingShared)
                {
                    // A skipped tick goes on taking copies (design §7.2): a wanted frame that is not drawn does not stand in
                    // for the copy still being made, which would stay unshown until the next tick that draws.
                    _polling = shared ? _shared is { HasUnread: true } : _readback is { HasUnread: true };
                }
            }

            if (_polling)
            {
                // A copy taken while a newer one is still made goes on polling for the newest, the last frame shown; a frame
                // wanted meanwhile is drawn at the next tick instead (row W1b1: provisional frames keep coming).
                _polling = !(shared ? ShowShared() && (_wanted || !_shared!.HasUnread) : ShowReadback() && (_wanted || !_readback!.HasUnread));
            }
        }
        catch (GpuDeviceLostException)
        {
            Lost();
        }

        if (_wanted || _polling)
        {
            Hook();
        }
    }

    /// <summary>
    /// The front buffer came or went (design §7.2): a lost one reads back, and <c>D3DImage</c> keeps its back buffer, so that
    /// it can say when the front buffer is there again; a new one opens the textures again.
    /// </summary>
    internal void FrontBufferChanged()
    {
        ReleaseOpened();
        _wanted = true;
        Hook();
    }

    /// <summary>Reads the size in DIPs and the DPI, and resizes the engine's target to the pixels they make (design §7.2).</summary>
    internal void UpdateSize()
    {
        if (_disposed)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        _dpi = (dpi.DpiScaleX, dpi.DpiScaleY);
        var (width, height) = InputTranslator.PixelSize(ActualWidth, ActualHeight, dpi.DpiScaleX, dpi.DpiScaleY);
        _sized = width >= 1 && height >= 1;
        if (!_sized)
        {
            return;
        }

        _size = (Math.Min(width, RenderTargetDescription.MaxSide), Math.Min(height, RenderTargetDescription.MaxSide), (float)dpi.DpiScaleX);
        try
        {
            Engine.Resize(_size.Width, _size.Height, _size.Scale);
        }
        catch (GpuDeviceLostException)
        {
            // Called from WPF's layout, where the application cannot catch it: the next frame resizes (design §7.2).
            _resizing = true;
            Lost();
        }

        // A view shown again at the size it had asks for nothing new; a frame wanted while it was empty is drawn now.
        if (NeedsTick)
        {
            Hook();
        }
    }

    /// <inheritdoc />
    protected override Visual GetVisualChild(int index) =>
        index == 0 ? _image : throw new ArgumentOutOfRangeException(nameof(index), index, "A view has one child.");

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        _image.Measure(availableSize);
        return default;
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        _image.Arrange(new Rect(finalSize));
        return finalSize;
    }

    /// <inheritdoc />
    /// <remarks>The whole rectangle takes the pointer, drawn or not.</remarks>
    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters) =>
        new PointHitTestResult(this, hitTestParameters.HitPoint);

    /// <inheritdoc />
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateSize();
    }

    /// <inheritdoc />
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateSize();
    }

    /// <inheritdoc />
    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (!_disposed && !IsTouch(e))
        {
            e.Handled = Pointer(PointerEventKind.Down, e.GetPosition(this), InputTranslator.Button(e.ChangedButton), Held(e), Device(e));
        }
    }

    /// <inheritdoc />
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_disposed && !IsTouch(e))
        {
            e.Handled = Pointer(PointerEventKind.Move, e.GetPosition(this), PointerButtons.None, Held(e), Device(e));
        }
    }

    /// <inheritdoc />
    /// <remarks>The mouse leaving the view ends the hover (design §7.2, row I2b).</remarks>
    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_disposed && !IsTouch(e))
        {
            _ = Pointer(PointerEventKind.Leave, e.GetPosition(this), PointerButtons.None, Held(e), Device(e));
        }
    }

    /// <inheritdoc />
    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_disposed && !IsTouch(e))
        {
            e.Handled = Pointer(PointerEventKind.Up, e.GetPosition(this), InputTranslator.Button(e.ChangedButton), Held(e), Device(e));
        }
    }

    /// <inheritdoc />
    /// <remarks>A capture lost while a button is down (another window took it) cancels the drag (design §6.1).</remarks>
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!_disposed && _pressed && !_releasing)
        {
            _pressed = false;
            _ = Engine.OnPointer(
                new PointerEvent(
                    PointerEventKind.Cancel,
                    Pixels(e.GetPosition(this)),
                    PointerButtons.None,
                    PointerButtons.None,
                    Modifiers(),
                    Device(e),
                    Engine.Time.GetTimestamp()
                )
            );
        }
    }

    /// <inheritdoc />
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!_disposed)
        {
            e.Handled = Wheel(e.GetPosition(this), 0, InputTranslator.Notches(e.Delta));
        }
    }

    /// <inheritdoc />
    protected override void OnTouchDown(TouchEventArgs e)
    {
        base.OnTouchDown(e);
        if (_disposed)
        {
            return;
        }

        _ = CaptureTouch(e.TouchDevice);
        _ = Touch(_touch.Down(e.TouchDevice.Id), PointerEventKind.Down, e.GetTouchPoint(this).Position);

        // Handled, so that WPF makes no mouse event of the touch; the manipulation still comes.
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnTouchMove(TouchEventArgs e)
    {
        base.OnTouchMove(e);
        if (_disposed)
        {
            return;
        }

        _ = Touch(_touch.Move(e.TouchDevice.Id), PointerEventKind.Move, e.GetTouchPoint(this).Position);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnTouchUp(TouchEventArgs e)
    {
        base.OnTouchUp(e);
        if (_disposed)
        {
            return;
        }

        _ = ReleaseTouchCapture(e.TouchDevice);
        _ = Touch(_touch.Up(e.TouchDevice.Id), PointerEventKind.Up, e.GetTouchPoint(this).Position);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnManipulationStarting(ManipulationStartingEventArgs e)
    {
        base.OnManipulationStarting(e);
        if (_disposed)
        {
            return;
        }

        e.ManipulationContainer = this;
        e.Mode = ManipulationModes.Scale | ManipulationModes.Translate;
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnManipulationDelta(ManipulationDeltaEventArgs e)
    {
        base.OnManipulationDelta(e);
        if (_disposed)
        {
            return;
        }

        Manipulate(e.ManipulationOrigin, e.DeltaManipulation.Scale, e.DeltaManipulation.Translation);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnManipulationInertiaStarting(ManipulationInertiaStartingEventArgs e)
    {
        base.OnManipulationInertiaStarting(e);
        if (_disposed)
        {
            return;
        }

        // WPF's inertia, in DIPs per ms²: 10 inches/s² for a move and 0.1 inches/s² for a scale, the values of Microsoft Learn's
        // "Walkthrough: Creating Your First Touch Application".
        e.TranslationBehavior.DesiredDeceleration = 10.0 * 96 / (1000.0 * 1000.0);
        e.ExpansionBehavior.DesiredDeceleration = 0.1 * 96 / (1000.0 * 1000.0);
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!_disposed)
        {
            e.Handled = Key(KeyEventKind.Down, e);
        }
    }

    /// <inheritdoc />
    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (!_disposed)
        {
            e.Handled = Key(KeyEventKind.Up, e);
        }
    }

    /// <summary>
    /// Passes a pointer's event at a position in DIPs (design §6.1 "WPF の変換"): a press the engine uses takes the focus and
    /// captures the mouse, so that a drag goes on outside the view; the last button up releases it. Returns whether the
    /// engine used it.
    /// </summary>
    internal bool Pointer(PointerEventKind kind, Point at, PointerButtons button, PointerButtons held, PointerKind device)
    {
        if (kind == PointerEventKind.Down)
        {
            _ = Focus();
        }

        var used = Engine.OnPointer(new PointerEvent(kind, Pixels(at), button, held, Modifiers(), device, Engine.Time.GetTimestamp()));
        if (kind == PointerEventKind.Down && used && !_pressed)
        {
            _pressed = true;
            _ = CaptureMouse();
        }
        else if (kind == PointerEventKind.Up && held == PointerButtons.None && _pressed)
        {
            _pressed = false;
            _releasing = true;
            ReleaseMouseCapture();
            _releasing = false;
        }

        return used;
    }

    /// <summary>Passes a turn of the wheel at a position in DIPs, in notches. Returns whether the engine used it.</summary>
    internal bool Wheel(Point at, double notchesX, double notchesY) =>
        Engine.OnWheel(new WheelEvent(Pixels(at), notchesX, notchesY, Modifiers(), Engine.Time.GetTimestamp()));

    /// <summary>
    /// Passes a finger's action at a position in DIPs: the pointer's event of the kind (the contact is the left button), a
    /// cancel, or nothing (design §6.1). A finger down takes the focus. Returns whether the engine used it.
    /// </summary>
    internal bool Touch(TouchTracker.Action action, PointerEventKind kind, Point at)
    {
        if (kind == PointerEventKind.Down)
        {
            _ = Focus();
        }

        if (action == TouchTracker.Action.None)
        {
            return false;
        }

        var (eventKind, button, held) =
            action == TouchTracker.Action.Cancel
                ? (PointerEventKind.Cancel, PointerButtons.None, PointerButtons.None)
                : kind switch
                {
                    PointerEventKind.Down => (kind, PointerButtons.Left, PointerButtons.Left),
                    PointerEventKind.Up => (kind, PointerButtons.Left, PointerButtons.None),
                    _ => (kind, PointerButtons.None, PointerButtons.Left),
                };
        return Engine.OnPointer(new PointerEvent(eventKind, Pixels(at), button, held, Modifiers(), PointerKind.Touch, Engine.Time.GetTimestamp()));
    }

    /// <summary>
    /// Passes a manipulation's step while two or more fingers are down (design §6.1): a pinch by the mean of the scale's
    /// two parts, and a scroll by the move in device pixels; WPF's inertia comes as more steps. Nothing for one finger.
    /// </summary>
    internal void Manipulate(Point origin, System.Windows.Vector scale, System.Windows.Vector translation)
    {
        if (!_touch.Gesturing)
        {
            return;
        }

        var center = Pixels(origin);
        var pinch = (scale.X + scale.Y) / 2;
        if (pinch != 1 && double.IsFinite(pinch) && pinch > 0)
        {
            _ = Engine.OnGesture(new GestureEvent(GestureKind.Pinch, center, pinch, Vector2.Zero, Engine.Time.GetTimestamp()));
        }

        if (translation.X != 0 || translation.Y != 0)
        {
            var delta = new Vector2((float)(translation.X * _dpi.X), (float)(translation.Y * _dpi.Y));
            _ = Engine.OnGesture(new GestureEvent(GestureKind.Scroll, center, 1, delta, Engine.Time.GetTimestamp()));
        }
    }

    /// <summary>Gets the fingers on the view. Tests only.</summary>
    internal TouchTracker Touches => _touch;

    private static bool IsTouch(MouseEventArgs e) => e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Touch;

    private static Interaction.ModifierKeys Modifiers() => InputTranslator.Modifiers(Keyboard.Modifiers);

    private PlotEngine Initialize(TimeProvider? time, PlotWorkerPool? pool)
    {
        var engine = new PlotEngine(_backend, 1, 1, pool: pool, time: time);
        engine.FrameRequested += () =>
        {
            _wanted = true;
            Hook();
        };
        IsManipulationEnabled = true;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.NearestNeighbor);
        AddVisualChild(_image);
        _d3dImage.IsFrontBufferAvailableChanged += (_, _) => FrontBufferChanged();
        Loaded += (_, _) => OnLoaded();
        IsVisibleChanged += (_, _) => OnVisibleChanged();
        Unloaded += (_, _) => Detach();
        return engine;
    }

    private void SetGpuTimeScale(double value)
    {
        if (_disposed)
        {
            return;
        }

        // The backend's tick does not check the thread (design §8.4 "倍率"): a set from another thread would race the view's
        // frames, so the view checks it, as the engine did before row R3b4.
        VerifyAccess();
        if (value == _backend.Tick.GpuTimeScale)
        {
            return;
        }

        // The tick checks the value first: a refused one changes nothing and asks for no frame.
        _backend.Tick.GpuTimeScale = value;
        _wanted = true;
        Hook();
    }

    private void OnSpecChanged(SpecNode? spec)
    {
        if (_disposed)
        {
            return;
        }

        switch (spec)
        {
            case PlotSpec plot:
                Engine.SetPlot(plot);
                break;
            case FigureSpec figure:
                Engine.SetFigure(figure);
                break;
            default:
                _image.Source = null;
                break;
        }

        SpecChangedForSummary();

        // A frame wanted before a null spec left the tick: the engine asks once until it draws, so a new spec asks nothing.
        if (NeedsTick)
        {
            Hook();
        }
    }

    private void OnLoaded()
    {
        // A disposed view put in a window again hooks nothing.
        if (_disposed)
        {
            return;
        }

        _source = PresentationSource.FromVisual(this) as HwndSource;
        _source?.AddHook(WndProc);
        UpdateSize();
        if (NeedsTick)
        {
            Hook();
        }
    }

    /// <summary>
    /// A view collapsed or hidden keeps its size (WPF gives no size change), so the tick is left by <see cref="Render"/>;
    /// shown again, a frame wanted meanwhile is drawn.
    /// </summary>
    private void OnVisibleChanged()
    {
        if (IsVisible && NeedsTick)
        {
            Hook();
        }
    }

    /// <summary>Lets go of WPF's tick, the summary's timer, and the window's hook: the view is unloaded or disposed.</summary>
    private void Detach()
    {
        Unhook();
        StopSummary();
        _source?.RemoveHook(WndProc);
        _source = null;
    }

    // A table that grows is looked at in the tick (design §3.5): nothing else tells that rows came.
    private bool NeedsTick => _wanted || _polling || Engine.DrawsAppendableTable;

    // Through the dispatcher's resources, whatever backend the view draws with: they count the Rendering events before every
    // hooked view's handler (design §8.4 "印のある使い手").
    private void Hook()
    {
        if (!_hooked && IsLoaded && !_disposed)
        {
            _host.Hook(_onRendering);
            _hooked = true;
        }
    }

    private void Unhook()
    {
        if (_hooked)
        {
            _host.Unhook(_onRendering);
            _hooked = false;
        }
    }

    // The event's count is the tick's mark, not RenderingEventArgs.RenderingTime: on CI that time came in steps of
    // 15.625 ms, so two events of a display faster than 64 Hz could bring the same one (design §8.4 "同じ印が続くとき",
    // Issue #747).
    private void OnRendering(object? sender, EventArgs e) => Tick(_host.Mark);

    /// <summary>
    /// What WPF's rendering tick does: draws the frame wanted or shows the copy that waits; a tick that finds neither stops
    /// waiting for the tick, unless the view draws a table that grows. While frames keep coming the view stays subscribed,
    /// since each subscription allocates WPF's handler list; the cost is one tick with nothing to do after the last frame.
    /// </summary>
    /// <param name="tick">The mark of WPF's display tick, as <see cref="Render"/> takes it; null for none.</param>
    internal void Tick(TimeSpan? tick = null)
    {
        // The rows of a table that grows are looked for here, and drawn in the same tick (design §3.5, §7.2): the engine asks
        // for the frame, which sets _wanted.
        if (!_disposed && Engine.DrawsAppendableTable)
        {
            _ = Engine.CheckRows();
        }

        if (!NeedsTick)
        {
            Unhook();
            return;
        }

        Render(tick);
    }

    private D3D11SharedSurface Shared()
    {
        if (_shared is { } shared && shared.Width == Engine.Width && shared.Height == Engine.Height)
        {
            return shared;
        }

        // New handles: the old textures are closed and the image takes the new surface when it comes.
        ReleaseOpened();
        _shared?.Dispose();
        _shared = null;
        _shared = new D3D11SharedSurface(_backend, Engine.Width, Engine.Height);
        return _shared;
    }

    private D3D11ReadbackSurface Readback()
    {
        if (_readback is { } readback && readback.Width == Engine.Width && readback.Height == Engine.Height)
        {
            return readback;
        }

        _readback?.Dispose();
        _readback = null;
        _readback = new D3D11ReadbackSurface(_backend, Engine.Width, Engine.Height);
        return _readback;
    }

    /// <summary>Hands the newest finished copy to <c>D3DImage</c>; false while none is done.</summary>
    private bool ShowShared()
    {
        var d3d9 = _host.D3D9!;
        if (!d3d9.EnsureDevice())
        {
            // The Direct3D 9Ex device was made again: what it had opened is gone (design §7.2).
            ReleaseOpened();
            if (!d3d9.HasDevice)
            {
                // It could not be made: the frame is drawn again, read back (UsesSharedTextures).
                _wanted = true;
                return true;
            }
        }

        if (!_shared!.TryTakeCompleted(out var handle))
        {
            return false;
        }

        var surface = Open(d3d9, handle);

        if (surface == 0)
        {
            return true;
        }

        _d3dImage.Lock();
        try
        {
            if (handle != _shown)
            {
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, surface);
                _shown = handle;
            }

            _d3dImage.AddDirtyRect(new Int32Rect(0, 0, _d3dImage.PixelWidth, _d3dImage.PixelHeight));
        }
        finally
        {
            _d3dImage.Unlock();
        }

        if (_image.Source != _d3dImage)
        {
            _image.Source = _d3dImage;
        }

        return true;
    }

    /// <summary>Reads the newest finished copy into the bitmap; false while none is done.</summary>
    private unsafe bool ShowReadback()
    {
        var (width, height) = (_readback!.Width, _readback.Height);
        if (_bitmap is null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
        {
            _bitmap = new WriteableBitmap(width, height, 96 * _dpi.X, 96 * _dpi.Y, PixelFormats.Pbgra32, null);
        }

        bool read;
        _bitmap.Lock();
        try
        {
            // The back buffer holds BackBufferStride · PixelHeight bytes, valid between Lock and Unlock.
            var stride = _bitmap.BackBufferStride;
            read = _readback.TryRead(new Span<byte>((void*)_bitmap.BackBuffer, stride * height), stride);
            if (read)
            {
                _bitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
            }
        }
        finally
        {
            _bitmap.Unlock();
        }

        if (_image.Source != _bitmap)
        {
            _image.Source = _bitmap;
        }

        return read;
    }

    /// <summary>Returns the surface of a shared texture, opened the first time; the other one stays open, the older goes.</summary>
    private nint Open(D3D9Host d3d9, nint handle)
    {
        foreach (var (opened, surface) in _opened)
        {
            if (opened == handle)
            {
                return surface;
            }
        }

        var made = d3d9.Open(handle, Engine.Width, Engine.Height);
        if (made == 0)
        {
            return 0;
        }

        // The slot that is not shown takes it.
        var slot = _opened[0].Handle == _shown && _shown != 0 ? 1 : 0;
        D3D9Host.Release(_opened[slot].Surface);
        _opened[slot] = (handle, made);
        return made;
    }

    /// <summary>
    /// Releases the surfaces the view opened in Direct3D 9Ex, and takes the shown one from <c>D3DImage</c> while it has its
    /// front buffer (design §7.2).
    /// </summary>
    private void ReleaseOpened()
    {
        if (_shown != 0)
        {
            // Without its front buffer, D3DImage is given no null back buffer: SetBackBuffer detaches the bitmap it had, a
            // detached bitmap tells D3DImage nothing more, and a null makes no new one, so IsFrontBufferAvailable would stay
            // false for good (read in dotnet/wpf's main: D3DImage.SetBackBuffer, CInteropDeviceBitmap::Detach and
            // NotifyAdapterStatusInternal; measured on .NET 10: of 11 lost front buffers none came back with the null, and
            // 15 of 16 without it, Issue #556). WPF has released the surface itself by then, so nothing is held.
            if (_d3dImage.IsFrontBufferAvailable)
            {
                _d3dImage.Lock();
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, 0);
                _d3dImage.Unlock();
            }

            // With the front buffer or without it, the shown surface is released below, so the next shown frame must give
            // D3DImage its back buffer again.
            _shown = 0;
        }

        for (var i = 0; i < _opened.Length; i++)
        {
            D3D9Host.Release(_opened[i].Surface);
            _opened[i] = default;
        }
    }

    /// <summary>
    /// A lost device (design §7.2): the backend makes it again at the next frame; the surfaces and the opened textures are
    /// made again then.
    /// </summary>
    private void Lost()
    {
        ReleaseSurfaces();
        _wanted = true;
        Hook();
    }

    private void ReleaseSurfaces()
    {
        ReleaseOpened();
        _shared?.Dispose();
        _shared = null;
        _readback?.Dispose();
        _readback = null;
        _polling = false;
    }

    private Vector2 Pixels(Point dips) => InputTranslator.ToPixels(dips, _dpi.X, _dpi.Y);

    private static PointerButtons Held(MouseEventArgs e) =>
        InputTranslator.Buttons(e.LeftButton, e.RightButton, e.MiddleButton, e.XButton1, e.XButton2);

    private static PointerKind Device(MouseEventArgs e) => InputTranslator.Kind(e.StylusDevice is not null, IsTouch(e));

    private bool Key(KeyEventKind kind, KeyEventArgs e) => Key(kind, e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key, e.IsRepeat);

    /// <summary>Passes a key the engine knows; a key it does not is not used. Returns whether the engine used it.</summary>
    internal bool Key(KeyEventKind kind, Key key, bool repeat)
    {
        var plotKey = InputTranslator.Key(key);
        return plotKey != PlotKey.None && Engine.OnKey(new KeyEvent(kind, plotKey, Modifiers(), repeat, Engine.Time.GetTimestamp()));
    }

    /// <summary>The horizontal wheel (design §6.1): WPF raises no event for <c>WM_MOUSEHWHEEL</c>, so the window's hook reads it.</summary>
    private nint WndProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        // Dispose removes the hook, but a disposed view still gets messages here: the release of its mouse capture in Dispose
        // sends WM_CAPTURECHANGED before the hook goes (seen in the tests of Issue #601), and the window calls the hooks it
        // had when a message came, so a hook before this one that disposes the view still reaches it (read in dotnet/wpf's
        // main, 2026-11-22: HwndWrapper.WndProc enumerates a CopyOnWriteList, whose Remove copies the list it gave out).
        if (_disposed || message != InputTranslator.WmMouseHWheel || !IsVisible)
        {
            return 0;
        }

        handled = HorizontalWheel(wParam, lParam);
        return 0;
    }

    /// <summary>Reads a <c>WM_MOUSEHWHEEL</c> message's values: a turn over the view goes to the engine. Returns whether it used it.</summary>
    internal bool HorizontalWheel(nint wParam, nint lParam)
    {
        var (notches, x, y) = InputTranslator.HorizontalWheel(wParam, lParam);
        var at = PointFromScreen(new Point(x, y));
        return at.X >= 0 && at.Y >= 0 && at.X < ActualWidth && at.Y < ActualHeight && Wheel(at, notches, 0);
    }
}
