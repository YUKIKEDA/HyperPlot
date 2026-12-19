using System.Numerics;
using TerraFX.Interop.DirectX;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>
/// The ratio that follows the GPU's clock on the D3D11 backend (design §5.5.2 "環", §10 R3b5 row, Issue #759 decision 12):
/// the backend pairs the estimate its plans posted with the number of the outermost frame it closes, and its timer gives
/// each time it reads to the tick; a frame whose clock jumped or that saw a loss gives no ratio.
/// </summary>
/// <remarks>
/// A plan's post is made on the backend's tick as a plan's choice makes it, with a mark entered, so that no plot is drawn:
/// the outer frame draws a line on WARP. The draws that wait for a time end at <see cref="MaxFrames"/> frames, and the wait
/// for the timer to read every set it holds at 30 s, as in <c>FrameTests</c>.
/// </remarks>
public sealed class ClockRatioFrameTests
{
    private const int MaxFrames = 400;
    private const double Terms = 8;

    /// <summary>
    /// The tick's ring holds as many pairs as the timer has query sets (design §5.5.2 "環"): every frame the timer can
    /// still read a time of keeps its pair, so that changing one size alone fails here.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - None.
    ///
    /// Steps:
    /// - Read the ring's size and the timer's count of query sets.
    ///
    /// Expected:
    /// - They are equal (128 each now).
    /// </remarks>
    [Fact]
    public void Ring_HoldsAsManyPairsAsTheTimerHasQuerySets() => Assert.Equal(D3D11FrameTimer.Sets, FrameTick.Pairs);

    /// <summary>
    /// The time the timer reads of an outermost frame its plans posted in is fed to the tick: the time over the estimate,
    /// 1.56 ms and the plan's terms; the bare frames after it post nothing and are not held.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend, a 64 × 64 target; the tick entered with a mark; every time read is recorded.
    ///
    /// Steps:
    /// - Open an outer frame, post terms of 8 ms, clear and draw, close it. Draw bare frames until its time comes.
    ///
    /// Expected:
    /// - The fed ratio is the frame's time over 9.56 ms; the ring holds no pair.
    /// </remarks>
    [Fact]
    public void Timer_FeedsTheTimeOfAPostedFrame()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(64, 64));
        var times = new List<GpuFrameTime>();
        backend.Timer.TestTimed = times.Add;
        var frame = Posted(backend, target);
        DrawUntil(backend, target, () => times.Exists(t => t.Frame >= frame));

        var time = Assert.Single(times, t => t.Frame == frame);
        Assert.Equal(time.Duration.TotalMilliseconds / (PredictedTime.Fixed + Terms), backend.Tick.LastFed);
        Assert.Equal(0, backend.Tick.PairsHeld);
    }

    /// <summary>
    /// A frame whose clock jumped gives no ratio (design §5.5.2 "環"): its pair goes when a later frame's time comes.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend and a target; the tick entered with a mark; the timer reads every frame as disjoint.
    ///
    /// Steps:
    /// - Post in an outer frame and close it; draw 50 bare frames; wait until the timer has read every frame's set (the
    ///   timer reads a set as disjoint when it reads it, and the GPU may finish the frames late); let the timer read times
    ///   again; draw until a time comes.
    ///
    /// Expected:
    /// - The pair is held while no time comes; after a later time, no pair is held and no ratio was fed.
    /// </remarks>
    [Fact]
    public void Disjoint_GivesNoRatio()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        var times = new List<GpuFrameTime>();
        backend.Timer.TestTimed = times.Add;
        backend.Timer.TestDisjoint = true;
        var frame = Posted(backend, target);
        for (var i = 0; i < 50; i++)
        {
            backend.Draw(target, Line());
        }

        Assert.True(SpinWait.SpinUntil(() => backend.FramesInFlight == 0, 30_000), "The timer did not read every frame's set.");
        Assert.Equal((1, 0), (backend.Tick.PairsHeld, times.Count));
        backend.Timer.TestDisjoint = false;
        DrawUntil(backend, target, () => times.Exists(t => t.Frame > frame));
        Assert.Equal((0, double.NaN), (backend.Tick.PairsHeld, backend.Tick.LastFed));
    }

    /// <summary>
    /// A loss empties the ring and the posts of the frame that saw it, and leaves the ratio (design §5.5.2 "環"): that
    /// frame gives no ratio.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend and a target; the tick entered with a mark, on a clock that does not move, its ratio set to 2; the
    ///   timer reads no query.
    ///
    /// Steps:
    /// - Post in an outer frame and close it. Open an outer frame, post, lose the device through Map in a ReadPixels inside,
    ///   clear inside (which makes the device again), and close the frame. Let the timer read again; draw until times come.
    ///
    /// Expected:
    /// - One pair held before the loss; none after it, and none for the frame that saw it; the ratio 2; no ratio fed.
    /// </remarks>
    [Fact]
    public void Loss_EmptiesTheRingAndKeepsTheRatio()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        var times = new List<GpuFrameTime>();
        backend.Timer.TestTimed = times.Add;
        backend.Timer.TestHold = _ => true;
        backend.Tick.Time = new StillTime();
        backend.Tick.SetRatio(2);
        _ = Posted(backend, target);
        Assert.Equal(1, backend.Tick.PairsHeld);

        var pixels = new byte[8 * 8 * 4];
        var outer = backend.BeginFrame();
        backend.Tick.Post(new ResidencyCache.SharingPlan(2), Terms, raw: true, trial: false, points: false);
        backend.CheckResult = (call, result) => call == "Map" ? DXGI.DXGI_ERROR_DEVICE_REMOVED : result;
        _ = Assert.Throws<GpuDeviceLostException>(() => target.ReadPixels(pixels));
        backend.CheckResult = null;
        target.Clear(new Color(1, 2, 3, 255));
        outer.Dispose();
        Assert.Equal(0, backend.Tick.PairsHeld);

        backend.Timer.TestHold = null;
        DrawUntil(backend, target, () => times.Count > 0);
        Assert.Equal((0, double.NaN, 2.0), (backend.Tick.PairsHeld, backend.Tick.LastFed, backend.Tick.ClockRatio));
    }

    /// <summary>Opens an outer frame, posts terms as a plan with a mark would, clears, draws, and closes it; returns its number.</summary>
    private static long Posted(D3D11Backend backend, IRenderTarget target)
    {
        var user = 0L;
        backend.Tick.Enter(ref user, TimeSpan.FromTicks(user + 1));
        using var frame = backend.BeginFrame();
        backend.Tick.Post(new ResidencyCache.SharingPlan(1), Terms, raw: true, trial: false, points: false);
        target.Clear(new Color(255, 255, 255, 255));
        backend.Draw(target, Line());
        return backend.FramesBegun - 1;
    }

    private static void DrawUntil(D3D11Backend backend, IRenderTarget target, Func<bool> done)
    {
        for (var i = 0; i < MaxFrames && !done(); i++)
        {
            backend.Draw(target, Line());
        }

        Assert.True(done(), $"No time came in {MaxFrames} frames.");
    }

    private static RenderList Line()
    {
        var list = new RenderList();
        list.DrawPolyline([new Vector2(2, 2), new Vector2(6, 5)], new LineStyle(new Color(0, 0, 0, 255), 2));
        return list;
    }

    /// <summary>A clock that does not move, so that the ratio does not decay during a test.</summary>
    private sealed class StillTime : TimeProvider
    {
        /// <inheritdoc />
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        /// <inheritdoc />
        public override long GetTimestamp() => 0;
    }
}
