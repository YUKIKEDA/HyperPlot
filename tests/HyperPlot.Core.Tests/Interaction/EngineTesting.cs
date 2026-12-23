using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>A time the tests move by hand (design §8.3): it starts at 0 and moves only when told.</summary>
internal sealed class ManualTime : TimeProvider
{
    private long _ticks;

    /// <inheritdoc />
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Moves the time forward.</summary>
    public void Advance(TimeSpan by) => _ticks += by.Ticks;

    /// <inheritdoc />
    public override long GetTimestamp() => _ticks;

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(_ticks);
}

/// <summary>A backend that draws nothing and keeps the lists of the last frame (design §6.6): no GPU, so Linux runs it.</summary>
internal sealed class NullBackend : IGpuBackend
{
    private long _frame;
    private int _depth;
    private int _framesInFlight;

    public bool IsWarp => true;

    public GpuFrameTime? LastFrameTime => null;

    /// <summary>
    /// Gets or sets the closed outermost frames the GPU has not finished (design §5.2 "終わっていないフレーム"): 0 unless a test
    /// sets it, so that the engines draw every tick; <see cref="CountsFrames"/> adds the frames that close.
    /// </summary>
    public int FramesInFlight
    {
        get => ReadCount();
        set => _framesInFlight = value;
    }

    /// <summary>Gets or sets the reads of <see cref="FramesInFlight"/> (design §8.4 "飛ばすもの": one a tick, by an engine that passes a mark).</summary>
    public int CountReads { get; set; }

    /// <summary>Gets or sets a value indicating whether the next read of <see cref="FramesInFlight"/> sees the device lost: it throws, and the count is 0 after.</summary>
    public bool LosesOnCount { get; set; }

    /// <summary>Gets or sets a value indicating whether each outermost frame that closes adds one to <see cref="FramesInFlight"/>, as on a GPU that finishes none.</summary>
    public bool CountsFrames { get; set; }

    public TextEngine Text { get; } = new(new FakeTextBackend { RecordShapes = false });

    public ResidencyCache Images { get; init; } = new();

    /// <summary>Gets the backend's tick: its cache's (design §8.4).</summary>
    public FrameTick Tick => Images.Tick;

    /// <summary>Gets the frames begun.</summary>
    public int Frames { get; private set; }

    /// <summary>Gets the number of lists drawn in the last frame.</summary>
    public int DrawsInFrame { get; private set; }

    /// <summary>Gets the last list drawn: the overlay when one is drawn.</summary>
    public RenderList? LastList { get; private set; }

    /// <summary>Gets the copies between targets in the last frame (row I2b): the kept plot's.</summary>
    public int CopiesInFrame { get; private set; }

    /// <summary>Gets or sets the device's number: a test moves it as a device loss would (row I2b).</summary>
    public long DeviceGeneration { get; set; } = 1;

    public IRenderTarget CreateRenderTarget(in RenderTargetDescription description) => new Target(description);

    public FrameScope BeginFrame()
    {
        Frames++;
        DrawsInFrame = 0;
        CopiesInFrame = 0;
        if (_depth++ == 0)
        {
            OuterFrame = _frame + 1;
        }

        return new(this, ++_frame);
    }

    /// <summary>
    /// Gets the number of the last outermost frame begun (design §5.2), which the tick pairs with its plans' estimate when
    /// it closes (design §5.5.2 "環"), and which <see cref="Deliver"/> gives a GPU time.
    /// </summary>
    public long OuterFrame { get; private set; }

    /// <summary>
    /// Delivers the GPU time of an outermost frame to the tick, as a backend's timer does when it reads it (design §5.5.2
    /// "環"): the frames whose times are not delivered are those whose times never come.
    /// </summary>
    /// <param name="frame">The outermost frame's number (<see cref="OuterFrame"/>).</param>
    /// <param name="milliseconds">Its GPU time, in ms.</param>
    public void Deliver(long frame, double milliseconds) => Tick.Timed(new GpuFrameTime(frame, TimeSpan.FromMilliseconds(milliseconds)));

    /// <summary>Gets the pages of points the draws sent, as a backend sends them (row R3b2): their reads are free again after.</summary>
    public int PagesSent { get; private set; }

    /// <summary>Gets the pages of points the last draw sent.</summary>
    public int PagesInDraw { get; private set; }

    /// <summary>
    /// Gets or sets a hook a draw calls with the cache before it sends the pages, so that a test reads what is staged.
    /// </summary>
    public Action<ResidencyCache>? Sending { get; set; }

    public void Draw(IRenderTarget target, RenderList list)
    {
        DrawsInFrame++;
        LastList = list;

        // A backend sends the staged pages in its draw, which frees their reads (design §5.5.2 "ページの読み出し"); the
        // tiles' staging is left to the tests, which count it.
        Sending?.Invoke(Images);
        PagesInDraw = Images.Points.Uploads.Length;
        PagesSent += PagesInDraw;
        Images.Points.Sent();
    }

    public void Copy(IRenderTarget source, IRenderTarget destination) => CopiesInFrame++;

    public void EndFrame(long token)
    {
        if (_depth > 0 && --_depth == 0)
        {
            // The estimate the frame's plans posted pairs with its number (design §5.5.2 "環").
            Tick.Pair(OuterFrame);
            if (CountsFrames)
            {
                _framesInFlight++;
            }
        }
    }

    public void Dispose() { }

    private int ReadCount()
    {
        CountReads++;
        return LosesOnCount ? LoseOnCount() : _framesInFlight;
    }

    /// <summary>Throws as a backend that sees the loss while it counts: it releases its frames, and the next read is 0.</summary>
    private int LoseOnCount()
    {
        (LosesOnCount, _framesInFlight) = (false, 0);
        throw new GpuDeviceLostException("The device was lost while the unfinished frames were counted.");
    }

    private sealed class Target(RenderTargetDescription description) : IRenderTarget
    {
        public RenderTargetDescription Description => description;

        public void Clear(Color color) { }

        public void ReadPixels(Span<byte> destination) { }

        public void Dispose() { }
    }
}

/// <summary>
/// An engine over a line of 1,000 points, or over a spec made from its table, and the tools to drive it in the tests of row I1a.
/// </summary>
internal sealed class EngineFixture : IDisposable
{
    public const int Width = 640;
    public const int Height = 360;

    private readonly Column<float> _y;

    public EngineFixture(Func<PlotBuilder, PlotBuilder>? configure = null, NullBackend? backend = null, Func<DataTable, PlotSpec>? make = null)
    {
        Backend = backend ?? new();
        var values = new float[1000];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = MathF.Sin(i * 0.02f) * 10;
        }

        _y = Column.Wrap(values);
        Table = DataTable.Create().Add("x", Column.Uniform(0, 1, values.Length)).Add("y", _y).Build();
        var builder = Plot.Create(Table).Line(Table.Col<double>("x"), Table.Col<float>("y")).ScaleY(Scale.Linear().WithDomain(-20, 20));
        Spec = make?.Invoke(Table) ?? (configure?.Invoke(builder) ?? builder).Build();

        // The frames wait for the indexes, so that a test of the interaction sees what the workers make, whatever their speed;
        // the frames that do not wait have tests of their own (row W1b1).
        Engine = new PlotEngine(Backend, Width, Height, 1, Pool, Time) { WaitsForIndexes = true };
        Engine.FrameRequested += () => Requests++;
        Engine.ViewChanged += (in ViewChange change) => Changes.Add(change);
        Engine.SetPlot(Spec);
        Engine.RenderFrame();
    }

    public PlotWorkerPool Pool { get; } = new(2);

    public ManualTime Time { get; } = new();

    public NullBackend Backend { get; }

    public DataTable Table { get; }

    public PlotSpec Spec { get; }

    public PlotEngine Engine { get; }

    public int Requests { get; set; }

    public List<ViewChange> Changes { get; } = [];

    public static PanelId Panel => new(0, 0);

    /// <summary>Gets the panel's rectangle.</summary>
    public (int Left, int Top, int Width, int Height) Rect => Engine.Plan!.Guides is var g ? (g.Left, g.Top, g.Width, g.Height) : default;

    /// <summary>Gets the middle of the panel.</summary>
    public Vector2 Middle => new(Rect.Left + (Rect.Width / 2f), Rect.Top + (Rect.Height / 2f));

    /// <summary>Returns the panel's current x and y ranges.</summary>
    public (ViewRange X, ViewRange Y) View()
    {
        var view = (PanelView2D)Engine.CurrentView(Panel);
        return (view.X, view.Y);
    }

    /// <summary>Moves the time and draws a frame.</summary>
    public void Frame(TimeSpan after, TimeSpan? tick = null)
    {
        Time.Advance(after);
        Engine.RenderFrame(tick);
    }

    /// <summary>Moves the time past any animation and draws.</summary>
    public void Settle() => Frame(TimeSpan.FromSeconds(1));

    public PointerEvent Pointer(
        PointerEventKind kind,
        Vector2 at,
        PointerButtons button = PointerButtons.None,
        ModifierKeys modifiers = ModifierKeys.None
    ) => new(kind, at, button, kind == PointerEventKind.Down ? button : PointerButtons.None, modifiers, PointerKind.Mouse, Time.GetTimestamp());

    /// <summary>Drags a button from one point to another in steps of 10 ms.</summary>
    public void Drag(Vector2 from, Vector2 to, PointerButtons button = PointerButtons.Left, ModifierKeys modifiers = ModifierKeys.None, int steps = 4)
    {
        Engine.OnPointer(Pointer(PointerEventKind.Down, from, button, modifiers));
        for (var i = 1; i <= steps; i++)
        {
            Time.Advance(TimeSpan.FromMilliseconds(10));
            Engine.OnPointer(
                Pointer(PointerEventKind.Move, Vector2.Lerp(from, to, i / (float)steps), PointerButtons.None, modifiers) with
                {
                    Buttons = button,
                }
            );
        }

        Engine.OnPointer(Pointer(PointerEventKind.Up, to, button, modifiers));
    }

    /// <summary>Turns the wheel at a point.</summary>
    public bool Wheel(Vector2 at, double notches, ModifierKeys modifiers = ModifierKeys.None) =>
        Engine.OnWheel(new WheelEvent(at, 0, notches, modifiers, Time.GetTimestamp()));

    /// <summary>Presses a key.</summary>
    public bool Key(PlotKey key, ModifierKeys modifiers = ModifierKeys.None) =>
        Engine.OnKey(new KeyEvent(KeyEventKind.Down, key, modifiers, false, Time.GetTimestamp()));

    public void Dispose()
    {
        Engine.Dispose();
        _y.Dispose();
        Pool.Dispose();
    }
}
