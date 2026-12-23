using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.Rendering.D3D11;

/// <summary>
/// The Direct3D 11 backend (design §5.3): one device, hardware or WARP, and the offscreen render targets made on it. Use
/// <see cref="Shared"/>, or make one of your own with <see cref="Create"/> and dispose it.
/// </summary>
/// <remarks>
/// One thread at a time uses a backend and its render targets: the immediate context is not free-threaded, and the backend
/// does not check the thread. After a device loss, the call that saw it throws <see cref="GpuDeviceLostException"/>, and
/// the next frame makes the device and the render targets again.
/// </remarks>
public sealed unsafe class D3D11Backend : IGpuBackend
{
    private static readonly Lazy<D3D11Backend> _shared = new(
        () => new D3D11Backend(useWarp: false, adapterLuid: null, isShared: true, createDevice: null, text: null),
        LazyThreadSafetyMode.ExecutionAndPublication
    );

    private readonly bool _useWarp;
    private readonly long? _adapterLuid;
    private readonly bool _isShared;

    // The render targets and the host's surfaces: released on a device loss and made again with the device (design §5.3).
    private readonly List<IDeviceResource> _resources = [];
    private readonly D3D11LinePipeline _lines;
    private readonly D3D11GlyphPipeline _glyphs;
    private readonly D3D11RectPipeline _rects;
    private readonly D3D11ColumnPipeline _columns;
    private readonly D3D11MarkerPipeline _markers;
    private readonly D3D11ResidentMarkerPipeline _residentMarkers;
    private readonly D3D11SectorPipeline _sectors;
    private readonly D3D11ElementLinePipeline _elementLines;
    private readonly D3D11ImagePipeline _images;
    private readonly D3D11DensityPipeline _densities;
    private readonly D3D11DepthStates _depthStates;
    private readonly D3D11Line3DPipeline _lines3D;
    private readonly D3D11Marker3DPipeline _markers3D;
    private readonly D3D11Highlights _highlights;
    private readonly DWriteTextBackend? _directWrite;
    private readonly D3D11FrameTimer _timer;
    private long[] _open = new long[8];
    private int _depth;
    private long _nextToken = 1;
    private long _frames;
    private ID3D11Device* _device;
    private ID3D11DeviceContext* _context;
    private State _state;

    private D3D11Backend(
        bool useWarp,
        long? adapterLuid,
        bool isShared,
        Func<D3D_DRIVER_TYPE, int>? createDevice,
        TextEngine? text,
        ResidencyCache? images = null
    )
    {
        Images = images ?? new();
        (_useWarp, _adapterLuid) = (useWarp, adapterLuid);
        _isShared = isShared;
        CreateDevice = createDevice;
        _lines = new D3D11LinePipeline(this);
        _glyphs = new D3D11GlyphPipeline(this);
        _rects = new D3D11RectPipeline(this);
        _columns = new D3D11ColumnPipeline(this);
        _markers = new D3D11MarkerPipeline(this);
        _depthStates = new D3D11DepthStates(this);
        _lines3D = new D3D11Line3DPipeline(this, _depthStates);
        _markers3D = new D3D11Marker3DPipeline(this, _depthStates);
        _residentMarkers = new D3D11ResidentMarkerPipeline(this);
        _sectors = new D3D11SectorPipeline(this);
        _elementLines = new D3D11ElementLinePipeline(this);
        _images = new D3D11ImagePipeline(this);
        _densities = new D3D11DensityPipeline(this, _images);
        _highlights = new D3D11Highlights(this);
        _timer = new D3D11FrameTimer(this);
        if (text is null)
        {
            _directWrite = new DWriteTextBackend();
            text = new TextEngine(_directWrite);
        }

        Text = text;
        try
        {
            MakeDevice();
        }
        catch
        {
            _directWrite?.Dispose();
            throw;
        }
    }

    private enum State
    {
        Ready,
        Lost,
        Disposed,
    }

    /// <summary>
    /// Gets the backend every plot shares, made when first read: hardware, or WARP when there is none. It lives until the
    /// process ends; its <see cref="Dispose"/> does nothing.
    /// </summary>
    /// <exception cref="InvalidOperationException">No device could be made, WARP included.</exception>
    public static D3D11Backend Shared => _shared.Value;

    /// <inheritdoc />
    public bool IsWarp { get; private set; }

    /// <summary>
    /// Gets the locally unique identifier of the device's adapter, as a 64-bit value (the high part above the low part): a
    /// host compares it with the adapter it shows on, since a shared texture opens on the same adapter only (design §7.2).
    /// It changes when the device is made again after a loss.
    /// </summary>
    public long AdapterLuid { get; private set; }

    /// <inheritdoc />
    public GpuFrameTime? LastFrameTime => _timer.Last;

    /// <inheritdoc />
    public long DeviceGeneration { get; private set; }

    /// <inheritdoc />
    /// <remarks>Shapes and rasterizes with DirectWrite (design §5.6).</remarks>
    public TextEngine Text { get; }

    /// <inheritdoc />
    public ResidencyCache Images { get; }

    /// <inheritdoc />
    public FrameTick Tick => Images.Tick;

    /// <summary>Gets or sets a test hook that replaces the HRESULT of a checked call; the name of the call comes first.</summary>
    internal Func<string, int, int>? CheckResult { get; set; }

    /// <summary>Gets or sets a test hook that replaces what <c>GetDeviceRemovedReason</c> returns.</summary>
    internal Func<int>? RemovedReason { get; set; }

    /// <summary>Gets or sets a test hook that replaces the HRESULT of <c>D3D11CreateDevice</c> for a driver type.</summary>
    internal Func<D3D_DRIVER_TYPE, int>? CreateDevice { get; set; }

    internal ID3D11Device* Device => _device;

    internal ID3D11DeviceContext* Context => _context;

    internal D3D11LinePipeline Lines => _lines;

    internal D3D11GlyphPipeline Glyphs => _glyphs;

    internal D3D11RectPipeline Rects => _rects;

    internal D3D11ColumnPipeline Columns => _columns;

    /// <summary>Gets the pipeline of the element lines (row R3e4), for the tests of its buffer.</summary>
    internal D3D11ElementLinePipeline ElementLines => _elementLines;

    /// <summary>Gets the pipeline of the markers, for the tests of its buffer.</summary>
    internal D3D11MarkerPipeline Markers => _markers;

    /// <summary>Gets the pipeline of the polylines in three dimensions, for the tests of its buffer.</summary>
    internal D3D11Line3DPipeline Lines3D => _lines3D;

    /// <summary>Gets the pipeline of the markers in three dimensions, for the tests of its buffer.</summary>
    internal D3D11Marker3DPipeline Markers3D => _markers3D;

    /// <summary>Gets the pipeline of the resident markers, for the tests of its pages.</summary>
    internal D3D11ResidentMarkerPipeline ResidentMarkers => _residentMarkers;

    /// <summary>Gets the regions of the selections of the list being drawn (row R3c): the resident markers and the images read them.</summary>
    internal D3D11Highlights Highlights => _highlights;

    /// <summary>Gets the view of the color tables, which the resident markers with colors of their own read (row R3d2).</summary>
    internal ID3D11ShaderResourceView* ColorTables => _images.Tables;

    /// <summary>Gets the polar trapezoids' pipeline, for the tests of its buffer.</summary>
    internal D3D11SectorPipeline Sectors => _sectors;

    /// <summary>Gets the DirectWrite text backend, or null when a test gave the backend a text engine of its own.</summary>
    internal DWriteTextBackend? DirectWrite => _directWrite;

    internal D3D11FrameTimer Timer => _timer;

    /// <summary>Gets the number of frames open, for the tests of nesting.</summary>
    internal int OpenFrames => _depth;

    /// <summary>
    /// Gets the number of outermost frames begun so far, the number <see cref="GpuFrameTime.Frame"/> gives the next one: a
    /// scene puts each GPU time on the frame it timed (design §9, Issue #697). Measurements only.
    /// </summary>
    internal long FramesBegun => _frames;

    /// <summary>Makes a backend with a device of its own.</summary>
    /// <param name="useWarp">Use WARP even when there is hardware: for tests, which need the same pixels on every machine.</param>
    /// <param name="adapterLuid">
    /// The hardware adapter to use, by its <see cref="AdapterLuid"/>; null for the default one. When that adapter has no
    /// device of feature level 11_0 (or no adapter has the identifier), the backend falls back to WARP, as without one, and
    /// <see cref="AdapterLuid"/> tells (design §7.2).
    /// </param>
    /// <returns>The backend. Dispose it after its render targets.</returns>
    /// <exception cref="InvalidOperationException">No device could be made.</exception>
    public static D3D11Backend Create(bool useWarp = false, long? adapterLuid = null) =>
        new(useWarp, adapterLuid, isShared: false, createDevice: null, text: null);

    /// <inheritdoc />
    public IRenderTarget CreateRenderTarget(in RenderTargetDescription description)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(description.Width, 1, nameof(description));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(description.Width, RenderTargetDescription.MaxSide, nameof(description));
        ArgumentOutOfRangeException.ThrowIfLessThan(description.Height, 1, nameof(description));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(description.Height, RenderTargetDescription.MaxSide, nameof(description));
        if ((uint)description.Depth > (uint)DepthFormat.Float32)
        {
            throw new ArgumentOutOfRangeException(nameof(description), description.Depth, "The depth is a named DepthFormat value.");
        }

        using var frame = BeginSending();
        var target = new D3D11RenderTarget(this, description);
        _resources.Add(target);
        return target;
    }

    /// <inheritdoc />
    public FrameScope BeginFrame()
    {
        ObjectDisposedException.ThrowIf(_state == State.Disposed, this);
        var remade = _state == State.Lost;
        if (remade)
        {
            MakeAgain();
        }

        if (_depth == _open.Length)
        {
            Array.Resize(ref _open, _open.Length * 2);
        }

        var token = _nextToken++;
        _open[_depth++] = token;
        if (_depth == 1)
        {
            // The outermost frame: it gets a number, and its GPU time and its count start at its first call that sends
            // commands (design §5.2 "何も送らないフレーム").
            _timer.Open(_frames++);
        }

        if (remade)
        {
            // Making the targets again cleared them: the frame sends those clears.
            _timer.Send();
        }

        return new FrameScope(this, token);
    }

    /// <summary>
    /// Gets the closed outermost frames the GPU is not known to have finished (design §5.2 "終わっていないフレーム", §5.3
    /// "GPU の先行"): each read reads the query sets that are ready, oldest first, without waiting for the GPU. A frame that
    /// sent nothing is not counted, nor one that found every set pending or saw a device loss. A read that leaves frames
    /// counted asks the device whether it is still there, as closing a frame does: an engine that skips its tick opens no
    /// frame. 0 while the device is lost and after <see cref="Dispose"/>: both release the queries and the sets with them.
    /// Allocates nothing.
    /// </summary>
    /// <exception cref="GpuDeviceLostException">The read saw the device lost; the next frame makes it again.</exception>
    public int FramesInFlight
    {
        get
        {
            var count = _timer.Count();
            if (count > 0 && ReadRemovedReason() is var reason && reason != S.S_OK)
            {
                Lose(reason, reason, "The device was lost while the unfinished frames were counted.");
            }

            return count;
        }
    }

    /// <summary>
    /// Opens a frame for a call that sends commands (design §5.2 "何も送らないフレーム"): as <see cref="BeginFrame"/>, and the
    /// outermost frame's query set starts at the first such call. Every call of this assembly that sends opens its frame so.
    /// </summary>
    internal FrameScope BeginSending()
    {
        var frame = BeginFrame();
        _timer.Send();
        return frame;
    }

    /// <inheritdoc />
    public void Draw(IRenderTarget target, RenderList list)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(list);
        if (target is not D3D11RenderTarget own || !own.BelongsTo(this))
        {
            throw new ArgumentException("The render target belongs to another backend.", nameof(target));
        }

        own.ThrowIfDisposed();
        if (list.NeedsDepth && own.Description.Depth == DepthFormat.None)
        {
            throw new ArgumentException("The render target has no depth texture, and a command of the list tests depth.", nameof(target));
        }

        using var frame = BeginSending();

        // Shaping and the atlas come first, so that a text that fails draws nothing of the list (design §5.6).
        var width = own.Description.Width;
        var height = own.Description.Height;
        Text.Prepare(list, width, height);
        var steps = Text.Steps;
        _glyphs.Upload(Text.Atlas, Text.Instances);

        // The tiles the frame sends go before the steps are looked at: the cache's staging is free once sent (row G9).
        // The pages of points first: the image pipeline tells the cache that the frame's uploads were sent (row R3a).
        _residentMarkers.UploadPages(Images.Points);
        _images.Upload(Images, list.Images);
        if (steps.IsEmpty)
        {
            return;
        }

        // The two-dimensional commands neither test nor write depth, whatever the target has (design §5.3 "深度"); a step in
        // three dimensions sets its own state and puts this one back.
        _context->OMSetDepthStencilState(_depthStates.None, 0);
        _lines.Upload(list);
        _lines3D.Upload(list);
        _markers3D.Upload(list.Markers3D);
        _rects.Upload(list.Rects);
        _columns.Upload(list.Columns);
        _markers.Upload(list.Markers);
        _residentMarkers.Upload(list.ResidentCells, list.ResidentTurns);
        _highlights.Upload(list.Highlights, list.HighlightMasks);
        var residentRuns = list.ResidentRuns;
        _sectors.Upload(list.Sectors);
        _elementLines.Upload(list.ElementLines);
        var polylines = list.Polylines;
        var polylines3D = list.Polylines3D;
        var marker3DCalls = list.Marker3DCalls;
        var elementLineCalls = list.ElementLineCalls;
        var sectorCalls = list.SectorCalls;
        var densityResolves = list.DensityResolves;
        DrawStepKind? bound = null;
        foreach (ref readonly var step in steps)
        {
            // The steps go in the list's order; each pipeline binds what it shares when the kind changes.
            if (step.Kind != bound)
            {
                Unbind(bound);
                switch (step.Kind)
                {
                    case DrawStepKind.Polyline:
                        _lines.Bind(own);
                        break;
                    case DrawStepKind.Glyphs:
                        _glyphs.Bind(own);
                        break;
                    case DrawStepKind.Rects:
                        _rects.Bind(own);
                        break;
                    case DrawStepKind.Sectors:
                        _sectors.Bind(own);
                        break;
                    case DrawStepKind.Images:
                        _images.Bind(own);
                        break;
                    case DrawStepKind.DensityAdds:
                        _densities.BindAdds(own);
                        break;
                    case DrawStepKind.DensityResolve:
                        _densities.BindResolve(own);
                        break;
                    case DrawStepKind.Markers:
                        _markers.Bind(own);
                        break;
                    case DrawStepKind.ResidentMarkers:
                        _residentMarkers.Bind(own);
                        break;
                    case DrawStepKind.ElementLines:
                        _elementLines.Bind(own);
                        break;
                    case DrawStepKind.Polyline3D:
                        _lines3D.Bind(own);
                        break;
                    case DrawStepKind.Markers3D:
                        _markers3D.Bind(own);
                        break;
                    default:
                        _columns.Bind(own);
                        break;
                }

                bound = step.Kind;
            }

            switch (step.Kind)
            {
                case DrawStepKind.Polyline:
                    _lines.Draw(own, polylines[step.Index]);
                    break;
                case DrawStepKind.Glyphs:
                    _glyphs.Draw(own, step);
                    break;
                case DrawStepKind.Rects:
                    _rects.Draw(own, step);
                    break;
                case DrawStepKind.Sectors:
                    _sectors.Draw(own, sectorCalls[step.Index]);
                    break;
                case DrawStepKind.Images:
                case DrawStepKind.DensityAdds:
                    _images.Draw(own, step);
                    break;
                case DrawStepKind.DensityResolve:
                    _densities.Resolve(own, densityResolves[step.Index]);
                    break;
                case DrawStepKind.Markers:
                    _markers.Draw(own, step);
                    break;
                case DrawStepKind.ResidentMarkers:
                    _residentMarkers.Draw(own, residentRuns[step.Index]);
                    break;
                case DrawStepKind.ElementLines:
                    _elementLines.Draw(own, elementLineCalls[step.Index]);
                    break;
                case DrawStepKind.Polyline3D:
                    _lines3D.Draw(own, polylines3D[step.Index]);
                    break;
                case DrawStepKind.Markers3D:
                    _markers3D.Draw(own, marker3DCalls[step.Index]);
                    break;
                default:
                    _columns.Draw(own, step);
                    break;
            }
        }

        // Nothing stays bound, so that a readback, a clear, or a page update finds every texture free.
        Unbind(bound);
    }

    /// <inheritdoc />
    public void Copy(IRenderTarget source, IRenderTarget destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (source is not D3D11RenderTarget from || !from.BelongsTo(this) || destination is not D3D11RenderTarget to || !to.BelongsTo(this))
        {
            throw new ArgumentException("A render target belongs to another backend.", nameof(source));
        }

        if (from == to || from.Description.Width != to.Description.Width || from.Description.Height != to.Description.Height)
        {
            throw new ArgumentException("The targets are two of the same size.", nameof(destination));
        }

        from.ThrowIfDisposed();
        to.ThrowIfDisposed();
        using var frame = BeginSending();
        _context->CopyResource((ID3D11Resource*)to.Texture, (ID3D11Resource*)from.Texture);
    }

    private void Unbind(DrawStepKind? kind)
    {
        switch (kind)
        {
            case DrawStepKind.Polyline:
                _lines.Unbind();
                break;
            case DrawStepKind.Glyphs:
                _glyphs.Unbind();
                break;
            case DrawStepKind.Rects:
                _rects.Unbind();
                break;
            case DrawStepKind.Columns:
                _columns.Unbind();
                break;
            case DrawStepKind.Sectors:
                _sectors.Unbind();
                break;
            case DrawStepKind.Images:
            case DrawStepKind.DensityAdds:
            case DrawStepKind.DensityResolve:
                _images.Unbind();
                break;
            case DrawStepKind.Markers:
                _markers.Unbind();
                break;
            case DrawStepKind.ResidentMarkers:
                _residentMarkers.Unbind();
                break;
            case DrawStepKind.ElementLines:
                _elementLines.Unbind();
                break;
            case DrawStepKind.Polyline3D:
                _lines3D.Unbind();
                break;
            case DrawStepKind.Markers3D:
                _markers3D.Unbind();
                break;
            default:
                break;
        }
    }

    /// <inheritdoc />
    public void EndFrame(long token)
    {
        // A token that is not open (closed already, 0, or of a disposed backend) does nothing: closing never throws for
        // the order of the calls (design §5.2).
        if (token <= 0 || _depth == 0)
        {
            return;
        }

        var at = Array.LastIndexOf(_open, token, _depth - 1, _depth);
        if (at < 0)
        {
            return;
        }

        // The frame and every frame still open inside it close.
        _depth = at;
        if (_state != State.Ready)
        {
            return;
        }

        // Clears and copies return no HRESULT, so closing asks the device once whether it is still there.
        var reason = ReadRemovedReason();
        if (reason != S.S_OK)
        {
            Lose(reason, reason, "The device was lost during the frame.");
        }

        // A frame that saw a loss has no time, even if an inner call made the device again: the loss released its queries,
        // and the timer made again has no frame open (design §5.2).
        if (_depth == 0)
        {
            // The estimate the frame's plans posted pairs with its number, for the ratio that follows the GPU's clock
            // (design §5.5.2 "環", Issue #759 decision 12).
            Tick.Pair(_frames - 1);
            _timer.End();
        }
    }

    /// <summary>Releases the device and every render target still alive. Does nothing for <see cref="Shared"/>.</summary>
    public void Dispose()
    {
        if (_isShared || _state == State.Disposed)
        {
            return;
        }

        foreach (var resource in _resources.ToArray())
        {
            resource.Dispose();
        }

        ReleaseDevice();
        _directWrite?.Dispose();

        // The backend's cache lets its page readers go (design §5.5.2 "ページの読み出し").
        Images.Detach();
        _state = State.Disposed;
    }

    /// <summary>Throws for a failed HRESULT: <see cref="GpuDeviceLostException"/> for a loss, after marking the backend lost.</summary>
    internal void Check(int result, string call)
    {
        if (CheckResult is { } hook)
        {
            result = hook(call, result);
        }

        if (result >= 0)
        {
            return;
        }

        if (IsDeviceLost(result))
        {
            var reason = ReadRemovedReason();
            Lose(result, reason == S.S_OK ? result : reason, $"The device was lost in {call}.");
        }

        throw new InvalidOperationException($"{call} failed with 0x{result:X8}.") { HResult = result };
    }

    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_state == State.Disposed, this);

    /// <summary>Adds a resource made on the device, so that a loss releases it and the next frame makes it again.</summary>
    internal void Add(IDeviceResource resource) => _resources.Add(resource);

    internal void Remove(IDeviceResource resource) => _resources.Remove(resource);

    /// <summary>Gets a value indicating whether the device is there: false between a loss and the next frame.</summary>
    internal bool IsReady => _state == State.Ready;

    private static bool IsDeviceLost(int result) =>
        result
            is DXGI.DXGI_ERROR_DEVICE_REMOVED
                or DXGI.DXGI_ERROR_DEVICE_RESET
                or DXGI.DXGI_ERROR_DEVICE_HUNG
                or DXGI.DXGI_ERROR_DRIVER_INTERNAL_ERROR;

    private int ReadRemovedReason() => RemovedReason is { } hook ? hook() : (int)_device->GetDeviceRemovedReason();

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private void Lose(int result, int reason, string message)
    {
        foreach (var resource in _resources)
        {
            resource.ReleaseResources();
        }

        ReleaseDevice();

        // The tiles were on the lost device: the cache forgets them and sends the visible ones again (invariant 10).
        Images.Reset();
        _state = State.Lost;
        throw new GpuDeviceLostException(message, result, reason);
    }

    private void MakeAgain()
    {
        MakeDevice();
        try
        {
            foreach (var resource in _resources)
            {
                resource.MakeResources();
            }
        }
        catch (InvalidOperationException)
        {
            // A target that failed to come back leaves the backend lost, with nothing half made, so that the next frame
            // tries the whole remake again (design §5.3). A loss in the middle has already done this through Lose.
            foreach (var resource in _resources)
            {
                resource.ReleaseResources();
            }

            ReleaseDevice();
            _state = State.Lost;
            throw;
        }
    }

    /// <summary>Makes the device: hardware first unless WARP is asked for, then WARP. Leaves the backend lost if both fail.</summary>
    private void MakeDevice()
    {
        var result = _useWarp ? E.E_FAIL : TryMakeDevice(D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE);
        if (result < 0)
        {
            result = TryMakeDevice(D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP);
        }

        if (result < 0)
        {
            _state = State.Lost;
            throw new InvalidOperationException($"D3D11CreateDevice failed with 0x{result:X8}, WARP included.") { HResult = result };
        }

        _state = State.Ready;
        DeviceGeneration++;
        try
        {
            _lines.Make();
            _glyphs.Make();
            _rects.Make();
            _columns.Make();
            _markers.Make();
            _residentMarkers.Make();
            _sectors.Make();
            _elementLines.Make();
            _depthStates.Make();
            _lines3D.Make();
            _markers3D.Make();
            _images.Make();
            _densities.Make();
            _timer.Make();
        }
        catch (InvalidOperationException)
        {
            // The pipeline is part of the device: without it the backend stays lost, and the next frame tries again.
            ReleaseDevice();
            _state = State.Lost;
            throw;
        }
    }

    private int TryMakeDevice(D3D_DRIVER_TYPE driver)
    {
        if (CreateDevice is { } hook && hook(driver) is var forced && forced < 0)
        {
            return forced;
        }

        // The adapter asked for (design §7.2): hardware only, found by its identifier. A device on an adapter is made with
        // the unknown driver type.
        IDXGIAdapter* adapter = null;
        if (driver == D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE && _adapterLuid is { } luid)
        {
            var found = FindAdapter(luid, &adapter);
            if (found < 0)
            {
                return found;
            }
        }

        // Feature level 11_0 or above (requirement §3); BGRA for the WPF host's shared textures and the render targets.
        var levels = stackalloc D3D_FEATURE_LEVEL[] { D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0 };
        ID3D11Device* device;
        ID3D11DeviceContext* context;
        D3D_FEATURE_LEVEL level;
        var result = DirectX.D3D11CreateDevice(
            adapter,
            adapter == null ? driver : D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_UNKNOWN,
            HMODULE.NULL,
            (uint)D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            levels,
            2,
            TerraFX.Interop.DirectX.D3D11.D3D11_SDK_VERSION,
            &device,
            &level,
            &context
        );
        if (adapter != null)
        {
            _ = adapter->Release();
        }

        if (result.FAILED)
        {
            return result;
        }

        _device = device;
        _context = context;
        IsWarp = driver == D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP;
        AdapterLuid = ReadAdapterLuid(device);
        return result;
    }

    /// <summary>Finds the adapter with an identifier through DXGI; the caller releases it.</summary>
    private static int FindAdapter(long luid, IDXGIAdapter** adapter)
    {
        IDXGIFactory4* factory;
        var iid = IID.IID_IDXGIFactory4;
        var result = DirectX.CreateDXGIFactory2(0, &iid, (void**)&factory);
        if (result.FAILED)
        {
            return result;
        }

        var id = new LUID { LowPart = (uint)luid, HighPart = (int)(luid >> 32) };
        var adapterId = IID.IID_IDXGIAdapter;
        result = factory->EnumAdapterByLuid(id, &adapterId, (void**)adapter);
        _ = factory->Release();
        return result;
    }

    /// <summary>Reads the identifier of a device's adapter.</summary>
    private static long ReadAdapterLuid(ID3D11Device* device)
    {
        IDXGIDevice* dxgi;
        var iid = IID.IID_IDXGIDevice;
        if (((IUnknown*)device)->QueryInterface(&iid, (void**)&dxgi).FAILED)
        {
            return 0;
        }

        IDXGIAdapter* adapter;
        var result = dxgi->GetAdapter(&adapter);
        _ = dxgi->Release();
        if (result.FAILED)
        {
            return 0;
        }

        DXGI_ADAPTER_DESC description;
        result = adapter->GetDesc(&description);
        _ = adapter->Release();
        return result.FAILED ? 0 : ((long)description.AdapterLuid.HighPart << 32) | description.AdapterLuid.LowPart;
    }

    private void ReleaseDevice()
    {
        _timer.Release();
        _densities.Release();
        _images.Release();
        _markers3D.Release();
        _lines3D.Release();
        _depthStates.Release();
        _elementLines.Release();
        _sectors.Release();
        _columns.Release();
        _markers.Release();
        _residentMarkers.Release();
        _highlights.Release();
        _rects.Release();
        _glyphs.Release();
        _lines.Release();
        if (_context != null)
        {
            _context->ClearState();
            _ = _context->Release();
            _context = null;
        }

        if (_device != null)
        {
            _ = _device->Release();
            _device = null;
        }
    }

    /// <summary>Makes a backend for a test: a hook on making the device, and a text engine of the test's own (design §10).</summary>
    internal static D3D11Backend CreateForTest(bool useWarp, Func<D3D_DRIVER_TYPE, int>? createDevice, TextEngine? text = null) =>
        new(useWarp, adapterLuid: null, isShared: false, createDevice, text);

    /// <summary>
    /// Makes a backend for a test whose residency cache has another budget than <see cref="ResidencyCache.DefaultBudget"/>
    /// (Issue #674): a host's test draws a <see cref="PointDraw.Points"/> layer past the budget with few points. Tests only.
    /// </summary>
    internal static D3D11Backend CreateForTest(bool useWarp, long budget) =>
        new(useWarp, adapterLuid: null, isShared: false, createDevice: null, text: null, new ResidencyCache(budget));
}
