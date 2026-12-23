namespace HyperPlot.Rendering;

/// <summary>The depth texture a render target carries (design §5.2, §13.2).</summary>
public enum DepthFormat
{
    /// <summary>No depth texture: a list with a command that tests depth (<see cref="DepthMode"/>) cannot be drawn.</summary>
    None = 0,

    /// <summary>A 32-bit float depth texture. A backend may make it at the first command that tests depth, so that a target of 2D plots alone takes no memory for it.</summary>
    Float32 = 1,
}

/// <summary>What a render target is made from. After a device loss, the backend makes the target again from it (design §5.3).</summary>
/// <param name="Width">The width in physical pixels, from 1 to 16,384.</param>
/// <param name="Height">The height in physical pixels, from 1 to 16,384.</param>
/// <param name="Depth">The depth texture.</param>
public readonly record struct RenderTargetDescription(int Width, int Height, DepthFormat Depth = DepthFormat.None)
{
    /// <summary>The largest side of a render target: the largest side of a Direct3D 11 texture.</summary>
    public const int MaxSide = 16384;
}

/// <summary>
/// The fixed set of GPU operations a backend implements (design §5.2). A row adds what it implements and tests: row R1 has
/// render targets, clearing, and readback; R2 drawing; S2 frames; T1 text.
/// </summary>
/// <remarks>One thread at a time uses a backend and its render targets.</remarks>
public interface IGpuBackend : IDisposable
{
    /// <summary>Gets a value indicating whether the device is WARP, the software rasterizer.</summary>
    bool IsWarp { get; }

    /// <summary>Makes a render target. After a device loss, makes the device and its targets again first.</summary>
    /// <param name="description">The size and the depth texture.</param>
    /// <returns>The render target; dispose it before the backend.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A side is below 1 or above <see cref="RenderTargetDescription.MaxSide"/>, or <see cref="RenderTargetDescription.Depth"/> is not a named value.</exception>
    /// <exception cref="GpuDeviceLostException">The device was lost; the next frame makes it again.</exception>
    /// <exception cref="InvalidOperationException">After a device loss, the device or a render target could not be made again; the backend stays lost, and the next frame tries again.</exception>
    /// <exception cref="ObjectDisposedException">The backend was disposed.</exception>
    IRenderTarget CreateRenderTarget(in RenderTargetDescription description);

    /// <summary>
    /// Opens a frame and returns its scope, whose <see cref="FrameScope.Dispose"/> closes it (design §5.2): use
    /// <c>using var frame = backend.BeginFrame();</c>. Frames nest; the outermost one gets a number, and its GPU time from its
    /// first call that sends commands (<see cref="CreateRenderTarget"/>, <see cref="Draw"/>, <see cref="Copy"/>,
    /// <see cref="IRenderTarget.Clear"/>, <see cref="IRenderTarget.ReadPixels"/>, a host's copy): one that calls none sends
    /// nothing when it closes, has no time, and is not in <see cref="FramesInFlight"/>. After a device loss, makes the device
    /// and every render target again, cleared to transparent; what they held is gone.
    /// </summary>
    /// <returns>The scope of the frame.</returns>
    /// <exception cref="InvalidOperationException">After a device loss, the device or a render target could not be made again; the backend stays lost, and the next frame tries again.</exception>
    /// <exception cref="GpuDeviceLostException">The device was lost while the render targets were made again.</exception>
    /// <exception cref="ObjectDisposedException">The backend was disposed.</exception>
    FrameScope BeginFrame();

    /// <summary>
    /// Draws a list's commands into a render target in the order they were recorded, in a frame of its own if none is open
    /// (design §5.3, §5.6). Allocates nothing once the backend's buffers have grown to the list's size and its texts are
    /// in <see cref="Text"/>.
    /// </summary>
    /// <param name="target">A render target of this backend.</param>
    /// <param name="list">The commands.</param>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> or <paramref name="list"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="target"/> belongs to another backend, or it has no depth texture and a command of <paramref name="list"/>
    /// tests depth (<see cref="DepthMode"/>); nothing is drawn.
    /// </exception>
    /// <exception cref="GpuDeviceLostException">The device was lost; the next frame makes it again.</exception>
    /// <exception cref="InvalidOperationException">
    /// After a device loss, the device or a render target could not be made again; the backend stays lost, and the next frame
    /// tries again. Or the texts' glyphs need more than 8 atlas pages, or a glyph's rectangle is as wide or as tall as a page,
    /// or shaping or rasterizing failed; nothing is drawn.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The backend or the target was disposed.</exception>
    void Draw(IRenderTarget target, RenderList list);

    /// <summary>
    /// Copies every pixel of a render target into another of the same size, in a frame of its own if none is open (design
    /// §5.2, §5.4, row I2b): the engine keeps the drawn plot in a target of its own and copies it back under what it draws
    /// each frame. Allocates nothing.
    /// </summary>
    /// <param name="source">The target copied from.</param>
    /// <param name="destination">The target copied into.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> or <paramref name="destination"/> is null.</exception>
    /// <exception cref="ArgumentException">A target belongs to another backend, the two are the same, or their sizes differ.</exception>
    /// <exception cref="GpuDeviceLostException">The device was lost; the next frame makes it again.</exception>
    /// <exception cref="InvalidOperationException">After a device loss, the device or a render target could not be made again; the backend stays lost, and the next frame tries again.</exception>
    /// <exception cref="ObjectDisposedException">The backend or a target was disposed.</exception>
    void Copy(IRenderTarget source, IRenderTarget destination);

    /// <summary>
    /// Gets the number of the device the render targets are on (design §5.2, row I2b): it moves each time a device is made
    /// again after a loss, when every target's pixels are gone. A target kept from an earlier frame is drawn again when it
    /// moves.
    /// </summary>
    long DeviceGeneration { get; }

    /// <summary>
    /// Closes the open frame of <paramref name="token"/> and the frames still open inside it; called by
    /// <see cref="FrameScope.Dispose"/>. A token of a frame already closed, or 0, does nothing: closing never throws for
    /// the order of the calls (design §5.2). Closing checks that the device is still there; while it is lost, closing
    /// only unwinds the nesting.
    /// </summary>
    /// <param name="token">The token <see cref="BeginFrame"/> gave the frame.</param>
    /// <exception cref="GpuDeviceLostException">The device was lost during the frame.</exception>
    void EndFrame(long token);

    /// <summary>
    /// Gets the GPU time of the newest outermost frame whose time is known, or null when none is yet (design §5.2). Times
    /// arrive some frames after their frame closes; a frame whose GPU clock was disjoint, or that saw a device loss, has
    /// none.
    /// </summary>
    GpuFrameTime? LastFrameTime { get; }

    /// <summary>
    /// Gets the number of closed outermost frames the GPU is not known to have finished (design §5.2 "終わっていないフレーム"),
    /// read without waiting for the GPU: a <see cref="Interaction.PlotEngine"/> skips a tick while it is 2 or more (design
    /// §7.1 "tick を飛ばす"). An outermost frame that called nothing that sends commands is not counted. A read that sees
    /// the device lost throws, as any call that sees it does, so that an engine that skips its ticks opens no frame and still
    /// learns of the loss. 0 while the device is lost and after <see cref="IDisposable.Dispose"/>; allocates nothing. The
    /// default is 0, for a backend that does not count: its engines never skip a tick.
    /// </summary>
    /// <exception cref="GpuDeviceLostException">The read saw the device lost; the next frame makes it again.</exception>
    int FramesInFlight => 0;

    /// <summary>
    /// Gets the backend's text: the cache of shaped texts and the glyph atlas that <see cref="Draw"/> and measuring share
    /// (design §5.6). One for the backend's life.
    /// </summary>
    TextEngine Text { get; }

    /// <summary>
    /// Gets the backend's residency cache: the slots of the image tiles and color tables it keeps on the GPU, which Core
    /// fills and <see cref="Draw"/> sends (design §5.2, row G9). One for the backend's life.
    /// </summary>
    ResidencyCache Images { get; }

    /// <summary>
    /// Gets the backend's tick (design §8.4): the round of a host's display that the engines and renderers of the backend
    /// share, with the machine's <see cref="FrameTick.GpuTimeScale"/>. One for the backend's life: its residency cache's,
    /// whose frames and upload it counts, so that the two never part.
    /// </summary>
    FrameTick Tick => Images.Tick;
}

/// <summary>A texture a backend draws into (design §5.2).</summary>
public interface IRenderTarget : IDisposable
{
    /// <summary>Gets what the target was made from.</summary>
    RenderTargetDescription Description { get; }

    /// <summary>Fills the target with one color, and its depth texture with the farthest depth, 1, in a frame of its own if none is open.</summary>
    /// <param name="color">The color, premultiplied by the target as design §5.2 writes.</param>
    /// <exception cref="GpuDeviceLostException">The device was lost; the next frame makes it again.</exception>
    /// <exception cref="InvalidOperationException">After a device loss, the device or a render target could not be made again; the backend stays lost, and the next frame tries again.</exception>
    /// <exception cref="ObjectDisposedException">The backend or the target was disposed.</exception>
    void Clear(Color color);

    /// <summary>
    /// Reads the pixels, top row first, as RGBA with the alpha taken out of the colors (design §5.2). Waits for the GPU.
    /// Allocates nothing after the first call.
    /// </summary>
    /// <param name="destination">At least Width · Height · 4 bytes.</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is shorter than Width · Height · 4 bytes.</exception>
    /// <exception cref="GpuDeviceLostException">The device was lost; the next frame makes it again.</exception>
    /// <exception cref="InvalidOperationException">After a device loss, the device or a render target could not be made again; the backend stays lost, and the next frame tries again.</exception>
    /// <exception cref="ObjectDisposedException">The backend or the target was disposed.</exception>
    void ReadPixels(Span<byte> destination);
}

/// <summary>The GPU time of one outermost frame (design §5.2).</summary>
/// <param name="Frame">The frame's number, from 0 for the first outermost frame of the backend.</param>
/// <param name="Duration">The time the GPU took from the frame's start to its end.</param>
public readonly record struct GpuFrameTime(long Frame, TimeSpan Duration);

/// <summary>
/// The scope of an open frame (design §5.2). Disposing it closes the frame; disposing it again, or a default scope, does
/// nothing. Allocates nothing.
/// </summary>
public readonly struct FrameScope : IDisposable, IEquatable<FrameScope>
{
    private readonly IGpuBackend? _backend;
    private readonly long _token;

    /// <summary>Initializes a new instance of the <see cref="FrameScope"/> struct. Backends make it in <see cref="IGpuBackend.BeginFrame"/>.</summary>
    /// <param name="backend">The backend whose frame it is.</param>
    /// <param name="token">The token of the frame, above 0.</param>
    public FrameScope(IGpuBackend backend, long token)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(token);
        (_backend, _token) = (backend, token);
    }

    /// <summary>Gets the token of the frame; 0 for a default scope.</summary>
    public long Token => _token;

    /// <summary>Returns whether two scopes are of the same frame.</summary>
    /// <param name="left">One scope.</param>
    /// <param name="right">The other scope.</param>
    /// <returns>The answer.</returns>
    public static bool operator ==(FrameScope left, FrameScope right) => left.Equals(right);

    /// <summary>Returns whether two scopes are of different frames.</summary>
    /// <param name="left">One scope.</param>
    /// <param name="right">The other scope.</param>
    /// <returns>The answer.</returns>
    public static bool operator !=(FrameScope left, FrameScope right) => !left.Equals(right);

    /// <summary>Closes the frame, and the frames still open inside it, unless it is closed already.</summary>
    /// <exception cref="GpuDeviceLostException">The device was lost during the frame.</exception>
    public void Dispose() => _backend?.EndFrame(_token);

    /// <inheritdoc />
    public bool Equals(FrameScope other) => ReferenceEquals(_backend, other._backend) && _token == other._token;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is FrameScope other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_backend, _token);
}
