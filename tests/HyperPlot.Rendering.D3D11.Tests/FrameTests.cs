using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Testing;
using HyperPlot.Tests;
using TerraFX.Interop.DirectX;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>Frames, their scopes, and their GPU time on WARP (design §5.2, §5.3, §10 "フレームと GPU 時間（S2）").</summary>
public sealed class FrameTests
{
    private const int MaxFrames = 400;

    private static long _marks;

    /// <summary>
    /// Drawing with no read back still brings GPU times, numbered by outermost frames only, in order, before the frame that
    /// asks, and above 0 (design §5.2, §5.3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend, a 64 × 64 target, a list with one line; every time read is recorded.
    ///
    /// Steps:
    /// - 100 outer frames, each with a clear and two draws inside; then bare draws, each its own frame, until a time of a
    ///   bare frame arrives (at most 400).
    ///
    /// Expected:
    /// - Times arrive with no ReadPixels; their numbers increase and stay below the frames opened; their durations are
    ///   above 0 and below 1 s (seconds, not GPU ticks); a time numbered 100 or above arrives, so inner calls did not take numbers (else the 100 outer frames
    ///   would have used 300).
    /// </remarks>
    [Fact]
    public void LastFrameTime_DrawsOnly_ArrivesInOrder()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(64, 64));
        var list = Line();
        var times = new List<GpuFrameTime>();
        backend.Timer.TestTimed = times.Add;
        long opened = 0;

        for (var i = 0; i < 100; i++)
        {
            using var frame = backend.BeginFrame();
            target.Clear(new Color(255, 255, 255, 255));
            backend.Draw(target, list);
            backend.Draw(target, list);
            opened++;
        }

        // CreateRenderTarget opened frame 0 before the loop, so the loop's frames are 1 to 100.
        for (var i = 0; i < MaxFrames && !times.Exists(t => t.Frame > 100); i++)
        {
            backend.Draw(target, list);
            opened++;
        }

        Assert.NotEmpty(times);
        Assert.Contains(times, t => t.Frame > 100);
        Assert.All(times, t => Assert.InRange(t.Duration, TimeSpan.FromTicks(1), TimeSpan.FromSeconds(1)));
        Assert.Equal(times.Select(t => t.Frame).Order(), times.Select(t => t.Frame));
        Assert.True(times[^1].Frame <= opened, $"A time of frame {times[^1].Frame} came after {opened} frames opened.");
        Assert.Equal(times[^1], backend.LastFrameTime);
    }

    /// <summary>
    /// Scopes close what they opened and never throw for the order: closing an outer frame closes the inner ones; closed,
    /// default, and twice-disposed scopes do nothing (design §5.2).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend.
    ///
    /// Steps:
    /// - Open an outer and an inner frame; close the outer; close the inner; dispose the outer again and a default scope;
    ///   open a frame.
    ///
    /// Expected:
    /// - 2 frames open, then 0 after the outer closes; no exception; the next frame opens at depth 1.
    /// </remarks>
    [Fact]
    public void Scopes_AnyOrder_CloseWhatTheyOpenedAndNeverThrow()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        var outer = backend.BeginFrame();
        var inner = backend.BeginFrame();
        Assert.Equal(2, backend.OpenFrames);

        outer.Dispose();
        Assert.Equal(0, backend.OpenFrames);
        inner.Dispose();
        outer.Dispose();
        default(FrameScope).Dispose();
        backend.EndFrame(12345);

        using var next = backend.BeginFrame();
        Assert.Equal(1, backend.OpenFrames);
        Assert.NotEqual(outer, next);
    }

    /// <summary>
    /// A loss inside a call's own frame leaves nothing open; a frame that saw a loss gets no time even when an inner call
    /// made the device again, and closing it does not throw (design §5.2).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend and a target; every time read is recorded.
    ///
    /// Steps:
    /// - Lose the device through Map in a bare ReadPixels; then open an outer frame, lose the device in a ReadPixels
    ///   inside, clear inside (which makes the device again), and close the outer frame; then draw until times arrive.
    ///
    /// Expected:
    /// - No frame is open after the bare loss; the outer frame closes without an exception; its number never appears
    ///   among the times; times arrive afterwards, from the queries made again.
    /// </remarks>
    [Fact]
    public void Loss_InsideFrames_LeavesNothingOpenAndNoTime()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        var times = new List<GpuFrameTime>();
        backend.Timer.TestTimed = times.Add;
        var pixels = new byte[8 * 8 * 4];
        backend.CheckResult = (call, result) => call == "Map" ? DXGI.DXGI_ERROR_DEVICE_REMOVED : result;
        _ = Assert.Throws<GpuDeviceLostException>(() => target.ReadPixels(pixels));
        Assert.Equal(0, backend.OpenFrames);

        // The frames so far: 0 (CreateRenderTarget), 1 (the ReadPixels that lost the device). The outer frame is 2.
        var outer = backend.BeginFrame();
        _ = Assert.Throws<GpuDeviceLostException>(() => target.ReadPixels(pixels));
        backend.CheckResult = null;
        target.Clear(new Color(1, 2, 3, 255));
        outer.Dispose();
        Assert.Equal(0, backend.OpenFrames);

        var list = Line();
        for (var i = 0; i < MaxFrames && times.Count == 0; i++)
        {
            backend.Draw(target, list);
        }

        Assert.NotEmpty(times);
        Assert.DoesNotContain(times, t => t.Frame == 2);
    }

    /// <summary>
    /// Closing a frame never waits for the GPU: with every query read as not ready, the ring fills, frames go on untimed,
    /// and times come again when the queries are ready (design §5.3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend and a target; the timer reads every query as not ready.
    ///
    /// Steps:
    /// - Draw the ring's number of frames and 20 more; let the queries be read; draw until a time of a frame after the ring's
    ///   arrives.
    ///
    /// Expected:
    /// - The frames end with no time; afterwards the first times are those of frames 0 to 127, the 128 the ring held, and
    ///   the next is of a frame after 148, so the frames that found the ring full have no time.
    /// </remarks>
    [Fact]
    public void Close_RingFull_GoesOnWithoutWaiting()
    {
        // The hooks come before CreateRenderTarget, whose frame 0 may be read as it closes on a fast runner.
        using var backend = D3D11Backend.Create(useWarp: true);
        var times = new List<GpuFrameTime>();
        backend.Timer.TestTimed = times.Add;
        backend.Timer.TestHold = _ => true;
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        var list = Line();

        for (var i = 0; i < D3D11FrameTimer.Sets + 20; i++)
        {
            backend.Draw(target, list);
        }

        Assert.Empty(times);
        Assert.Null(backend.LastFrameTime);
        backend.Timer.TestHold = null;
        for (var i = 0; i < MaxFrames && !times.Exists(t => t.Frame >= D3D11FrameTimer.Sets); i++)
        {
            backend.Draw(target, list);
        }

        // Frame 0 was CreateRenderTarget's; the ring held the first 128 frames, 0 to 127, while every read was held; frames
        // 128 to 148 found it full, and so did 149, whose close read it.
        Assert.Equal(Enumerable.Range(0, D3D11FrameTimer.Sets).Select(f => (long)f), times.Take(D3D11FrameTimer.Sets).Select(t => t.Frame));
        Assert.True(
            times[D3D11FrameTimer.Sets].Frame > D3D11FrameTimer.Sets + 20,
            $"Frame {times[D3D11FrameTimer.Sets].Frame} was timed while the ring was full."
        );
    }

    /// <summary>
    /// A frame is timed while the GPU finishes each frame only 64 frames after it begins, as the reference machine's driver
    /// let the CPU run that far ahead of a busy GPU (observed; design §5.3, Issue #675).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend and a target; the timer reads the queries of a frame as not ready until 64 more frames have begun.
    ///
    /// Steps:
    /// - Draw 300 frames, each its own frame.
    ///
    /// Expected:
    /// - Every frame from 0 to the newest timed one has a time, in order, and at least 200 frames are timed. The last 64
    ///   frames are not ready when the draws end, so about 300 − 64 = 236 are timed; 200 leaves room under that and stays far
    ///   above the few dozen that a ring of 4 sets times.
    /// </remarks>
    [Fact]
    public void Poll_GpuSixtyFourFramesBehind_TimesEveryFrame()
    {
        const int Behind = 64;
        using var backend = D3D11Backend.Create(useWarp: true);
        var times = new List<GpuFrameTime>();
        long begun = 1;
        backend.Timer.TestTimed = times.Add;
        backend.Timer.TestHold = frame => begun - frame <= Behind;
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        var list = Line();

        // Frame 0 was CreateRenderTarget's; the draws are frames 1 to 300.
        for (var i = 0; i < 300; i++)
        {
            begun++;
            backend.Draw(target, list);
        }

        Assert.True(times.Count >= 200, $"{times.Count} frames of 301 were timed.");
        Assert.Equal(Enumerable.Range(0, times.Count).Select(f => (long)f), times.Select(t => t.Frame));
    }

    /// <summary>
    /// Times arrive in the order of the frames: while an older frame's queries are not ready, the newer frames' times wait
    /// for it, even if theirs are (design §5.3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend and a target; the timer reads the queries of frame 2 as not ready.
    ///
    /// Steps:
    /// - Draw until the time of frame 1 arrives (the times before the held frame come, whatever the runner's speed); draw
    ///   20 frames more; let frame 2 be read; draw until a time of a frame above 2 arrives.
    ///
    /// Expected:
    /// - While frame 2 is held, no time of a frame above 2 arrives; afterwards the times go on from frame 2, in order.
    /// </remarks>
    [Fact]
    public void Poll_OlderFrameNotReady_NewerTimesWait()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        var times = new List<GpuFrameTime>();
        backend.Timer.TestTimed = times.Add;
        backend.Timer.TestHold = frame => frame == 2;
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        var list = Line();

        // Wait for an arrival, not for a number of frames: WARP on a shared runner may not have finished frame 1 after 20.
        for (var i = 0; i < MaxFrames && !times.Exists(t => t.Frame == 1); i++)
        {
            backend.Draw(target, list);
        }

        Assert.Contains(times, t => t.Frame == 1);
        for (var i = 0; i < 20; i++)
        {
            backend.Draw(target, list);
        }

        Assert.All(times, t => Assert.True(t.Frame < 2, $"Frame {t.Frame} came while frame 2 was held."));
        var before = times.Count;
        backend.Timer.TestHold = null;
        for (var i = 0; i < MaxFrames && !times.Exists(t => t.Frame > 2); i++)
        {
            backend.Draw(target, list);
        }

        Assert.Equal(2, times[before].Frame);
        Assert.Equal(times.Select(t => t.Frame).Order(), times.Select(t => t.Frame));
    }

    /// <summary>
    /// A frame whose GPU clock was disjoint gets no time, and its query set is free again: times come when the clock is
    /// steady (design §5.2, §5.3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend and a target; the timer reads every set as disjoint (WARP never is).
    ///
    /// Steps:
    /// - Draw 100 frames; let the sets read as steady; draw until a time arrives.
    ///
    /// Expected:
    /// - The 100 frames bring no time and LastFrameTime stays null; afterwards a time arrives.
    /// </remarks>
    [Fact]
    public void Disjoint_Frames_GetNoTime()
    {
        // The hooks come before CreateRenderTarget, whose frame 0 may be read as it closes on a fast runner.
        using var backend = D3D11Backend.Create(useWarp: true);
        var times = new List<GpuFrameTime>();
        backend.Timer.TestTimed = times.Add;
        backend.Timer.TestDisjoint = true;
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        var list = Line();

        for (var i = 0; i < 100; i++)
        {
            backend.Draw(target, list);
        }

        Assert.Empty(times);
        Assert.Null(backend.LastFrameTime);
        backend.Timer.TestDisjoint = false;
        for (var i = 0; i < MaxFrames && times.Count == 0; i++)
        {
            backend.Draw(target, list);
        }

        Assert.NotEmpty(times);
    }

    /// <summary>
    /// Drawing frames again allocates nothing, timing included (design §5.2, invariant 3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend, a 64 × 64 target, a list with one line; 50 frames to warm up.
    ///
    /// Steps:
    /// - 50 outer frames, each with a clear and a draw, reading LastFrameTime, as a warm-up; collect; 50 more, counting the
    ///   bytes.
    ///
    /// Expected:
    /// - 0 bytes on this thread.
    /// </remarks>
    [Fact]
    public void Frames_SteadyState_AllocateNothing()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(64, 64));
        var list = Line();
        long sink = 0;
        for (var i = 0; i < 50; i++)
        {
            Frame();
        }

        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var i = 0; i < 50; i++)
            {
                Frame();
            }
        });
        Assert.True(sink >= 0);

        void Frame()
        {
            using var frame = backend.BeginFrame();
            target.Clear(new Color(255, 255, 255, 255));
            backend.Draw(target, list);
            sink += backend.LastFrameTime?.Frame ?? 0;
        }
    }

    /// <summary>
    /// <see cref="D3D11Backend.FramesInFlight"/> counts each closed outermost frame the GPU is not known to have finished, and
    /// falls back to 0 without waiting once they are done, their times arriving in the order of the frames (design §5.2
    /// "終わっていないフレーム", §5.3 "GPU の先行" "数え方").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend and a target (frame 0); a read back (frame 1) and reads of the count until it is 0; then the timer
    ///   reads the sets of frames 2 and above as not ready, and every time read from then on is recorded.
    ///
    /// Steps:
    /// - Read the count; draw a frame and read it, three times. Let the sets be read; read the count until it is 0.
    ///
    /// Expected:
    /// - The count is 0, 1, 2, 3. It comes back to 0, and the times of frames 2, 3, and 4 arrive, in that order, and no other.
    ///   Frames 0 and 1 are not compared: frame 0's time may be read in its own close, inside CreateRenderTarget, before
    ///   any hook can be set (Issue #740).
    /// </remarks>
    [Fact]
    public void FramesInFlight_HeldFrames_CountsEachAndFallsBackWhenDone()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        Settle(backend, target);
        var times = new List<GpuFrameTime>();
        backend.Timer.TestTimed = times.Add;
        backend.Timer.TestHold = frame => frame >= 2;
        var list = Line();

        var counts = new List<int> { backend.FramesInFlight };
        for (var i = 0; i < 3; i++)
        {
            backend.Draw(target, list);
            counts.Add(backend.FramesInFlight);
        }

        Assert.Equal([0, 1, 2, 3], counts.ToArray());
        backend.Timer.TestHold = null;
        Assert.True(SpinWait.SpinUntil(() => backend.FramesInFlight == 0, 30_000), "The count did not come back to 0.");
        Assert.Equal([2L, 3, 4], times.Select(t => t.Frame).ToArray());
    }

    /// <summary>
    /// An outermost frame that calls nothing that sends commands is not counted, keeps the last time, and leaves its query
    /// set to the next frame that sends (design §5.2 "終わっていないフレーム", §5.3 "何も送らないフレーム").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend and a target, settled to no unfinished frame as in the test above (frames 0 and 1); the timer reads
    ///   the sets of frames 2 and above as not ready, and every time read from then on is recorded.
    ///
    /// Steps:
    /// - Note the set the next frame takes and the last time; open and close an outermost frame (frame 2) with nothing in
    ///   it, and one with a frame inside it that sends nothing either (frame 3); then draw (frame 4). Let the sets be read.
    ///
    /// Expected:
    /// - After the empty frames the count is 0, the set the next frame takes and the last time are as noted. After the draw
    ///   the count is 1, and the next set is the one after the noted set. The only time that arrives is frame 4's: the empty
    ///   frames have none. Frames 0 and 1 are not compared, as in the test above.
    /// </remarks>
    [Fact]
    public void FramesInFlight_FrameThatSendsNothing_IsNotCountedAndTakesNoSet()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        Settle(backend, target);
        var times = new List<GpuFrameTime>();
        backend.Timer.TestTimed = times.Add;
        backend.Timer.TestHold = frame => frame >= 2;
        var (set, last) = (backend.Timer.NextSet, backend.LastFrameTime);

        using (backend.BeginFrame()) { }

        using (backend.BeginFrame())
        {
            using var inner = backend.BeginFrame();
        }

        Assert.Equal((0, set, last), (backend.FramesInFlight, backend.Timer.NextSet, backend.LastFrameTime));
        backend.Draw(target, Line());
        Assert.Equal((1, (set + 1) % D3D11FrameTimer.Sets), (backend.FramesInFlight, backend.Timer.NextSet));
        backend.Timer.TestHold = null;
        Assert.True(SpinWait.SpinUntil(() => backend.FramesInFlight == 0, 30_000), "The count did not come back to 0.");
        Assert.Equal([4L], times.Select(t => t.Frame).ToArray());
    }

    /// <summary>
    /// An outermost frame's query set starts at the frame's first call that sends commands, not when it opens, and the frame
    /// still has a GPU time above 0 (design §5.2 "フレームと GPU 時間", §5.3 "何も送らないフレーム").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend and a target (frame 0); every time read is recorded.
    ///
    /// Steps:
    /// - Open an outermost frame (frame 1) and look whether its set started; open and close a frame inside it, and look
    ///   again; clear the target and look again; draw a line and close the frame. Read the count until it is 0.
    ///
    /// Expected:
    /// - The set has not started after the opening and after the inner frame, and has after the clear. Frame 1's time
    ///   arrives, above 0.
    /// </remarks>
    [Fact]
    public void OutermostFrame_StartsTimingAtItsFirstSend()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        var times = new List<GpuFrameTime>();
        backend.Timer.TestTimed = times.Add;
        var started = new List<bool>();
        using (backend.BeginFrame())
        {
            started.Add(backend.Timer.Timing);
            using (backend.BeginFrame())
            {
                started.Add(backend.Timer.Timing);
            }

            started.Add(backend.Timer.Timing);
            target.Clear(new Color(255, 255, 255, 255));
            started.Add(backend.Timer.Timing);
            backend.Draw(target, Line());
        }

        Assert.Equal([false, false, false, true], started.ToArray());
        Assert.True(SpinWait.SpinUntil(() => backend.FramesInFlight == 0, 30_000), "The count did not come back to 0.");
        var time = Assert.Single(times, t => t.Frame == 1);
        Assert.True(time.Duration > TimeSpan.Zero, $"Frame 1 took {time.Duration}.");
    }

    /// <summary>
    /// Each call that sends commands, alone in an outermost frame, starts the frame's set, and the frame is counted (design
    /// §5.3 "何も送らないフレーム": <c>CreateRenderTarget</c>, <c>Clear</c>, <c>ReadPixels</c>, <c>Draw</c>, <c>Copy</c>, and
    /// the making and the <c>Present</c> of the host's two surfaces).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A backend on adapter 0 (a shared texture opens on its own adapter only), two 16 × 16 targets and a shared and a
    ///   read-back surface of that size, settled to no unfinished frame; the timer reads the sets of the frames that follow
    ///   as not ready. Cases: each of the nine calls.
    ///
    /// Steps:
    /// - Open an outermost frame; look whether its set started; make the call; look again; close the frame; read the count.
    ///
    /// Expected:
    /// - Not started before the call, started after it; the count is 1.
    /// </remarks>
    [Theory]
    [InlineData("CreateRenderTarget")]
    [InlineData("Clear")]
    [InlineData("ReadPixels")]
    [InlineData("Draw")]
    [InlineData("Copy")]
    [InlineData("SharedSurface")]
    [InlineData("SharedPresent")]
    [InlineData("ReadbackSurface")]
    [InlineData("ReadbackPresent")]
    public void OutermostFrame_EachSendingCall_StartsItsSet(string call)
    {
        using var d3d9 = new D3D9Reader();
        using var backend = D3D11Backend.Create(adapterLuid: d3d9.AdapterLuid);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(16, 16));
        using var other = backend.CreateRenderTarget(new RenderTargetDescription(16, 16));
        using var shared = new D3D11SharedSurface(backend, 16, 16);
        using var readback = new D3D11ReadbackSurface(backend, 16, 16);
        Settle(backend, target);

        // Frames 0 to 4 were the targets', the surfaces', and the read back's.
        backend.Timer.TestHold = frame => frame >= 5;
        var made = new List<IDisposable>();
        bool before;
        bool after;
        using (backend.BeginFrame())
        {
            before = backend.Timer.Timing;
            switch (call)
            {
                case "CreateRenderTarget":
                    made.Add(backend.CreateRenderTarget(new RenderTargetDescription(16, 16)));
                    break;
                case "Clear":
                    target.Clear(new Color(1, 2, 3, 255));
                    break;
                case "ReadPixels":
                    target.ReadPixels(new byte[16 * 16 * 4]);
                    break;
                case "Draw":
                    backend.Draw(target, Line());
                    break;
                case "Copy":
                    backend.Copy(target, other);
                    break;
                case "SharedSurface":
                    made.Add(new D3D11SharedSurface(backend, 16, 16));
                    break;
                case "SharedPresent":
                    shared.Present(target);
                    break;
                case "ReadbackSurface":
                    made.Add(new D3D11ReadbackSurface(backend, 16, 16));
                    break;
                default:
                    readback.Present(target);
                    break;
            }

            after = backend.Timer.Timing;
        }

        var count = backend.FramesInFlight;
        foreach (var item in made)
        {
            item.Dispose();
        }

        Assert.Equal((false, true, 1), (before, after, count));
    }

    /// <summary>
    /// A frame of the WPF host's shape, a draw and a copy to a shared surface in one outermost frame, sends twice and is
    /// counted once (design §5.3 "WPF の道の 2 回の送り", §7.2).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A backend on adapter 0 (a shared texture opens on its own adapter only), a 64 × 48 target and a shared surface of
    ///   that size, settled to no unfinished frame; the timer reads the sets of the frames that follow as not ready.
    ///
    /// Steps:
    /// - In one outermost frame, draw a line and present the target to the surface; read the count. Do it again.
    ///
    /// Expected:
    /// - The count is 1, then 2.
    /// </remarks>
    [Fact]
    public void FramesInFlight_DrawAndSharedCopyInOneFrame_CountsOne()
    {
        using var d3d9 = new D3D9Reader();
        using var backend = D3D11Backend.Create(adapterLuid: d3d9.AdapterLuid);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(64, 48));
        using var surface = new D3D11SharedSurface(backend, 64, 48);
        Settle(backend, target);

        // Frames 0 to 2 were the target's, the surface's, and the read back's.
        backend.Timer.TestHold = frame => frame >= 3;
        var counts = new List<int>();
        for (var i = 0; i < 2; i++)
        {
            using (backend.BeginFrame())
            {
                backend.Draw(target, Line());
                surface.Present(target);
            }

            counts.Add(backend.FramesInFlight);
        }

        Assert.Equal([1, 2], counts.ToArray());
    }

    /// <summary>
    /// With every set pending the count is the ring's size, and a frame that finds the ring full is not counted (design §5.3
    /// "数えないフレーム").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend whose timer reads every set as not ready, and a target (frame 0, held too).
    ///
    /// Steps:
    /// - draw 127 frames and read the count; draw 5 more and read it; let the sets be read; read it until it is 0.
    ///
    /// Expected:
    /// - 128, then still 128; then 0.
    /// </remarks>
    [Fact]
    public void FramesInFlight_RingFull_IsTheRingAndCountsNoMore()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        backend.Timer.TestHold = _ => true;
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        var list = Line();
        for (var i = 0; i < D3D11FrameTimer.Sets - 1; i++)
        {
            backend.Draw(target, list);
        }

        var full = backend.FramesInFlight;
        for (var i = 0; i < 5; i++)
        {
            backend.Draw(target, list);
        }

        Assert.Equal((D3D11FrameTimer.Sets, D3D11FrameTimer.Sets), (full, backend.FramesInFlight));
        backend.Timer.TestHold = null;
        Assert.True(SpinWait.SpinUntil(() => backend.FramesInFlight == 0, 30_000), "The count did not come back to 0.");
    }

    /// <summary>
    /// The count is 0 while the device is lost and after the backend is disposed, and reading it does not throw (design §5.2
    /// "終わっていないフレーム").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend whose timer reads every set as not ready, a target, and three frames drawn.
    ///
    /// Steps:
    /// - Read the count; lose the device through Map in a read back and read it; open a frame (which makes the device again)
    ///   and read it; draw a frame; dispose the backend and read it.
    ///
    /// Expected:
    /// - 4 (the target's frame and the three); 0 while lost; 0 inside the frame that made the device again, which counts 1
    ///   once closed (making the targets again cleared them, so it sent); 2 after the draw; 0 after the disposal, with no
    ///   exception.
    /// </remarks>
    [Fact]
    public void FramesInFlight_LostAndDisposed_IsZero()
    {
        var backend = D3D11Backend.Create(useWarp: true);
        backend.Timer.TestHold = _ => true;
        var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        var list = Line();
        for (var i = 0; i < 3; i++)
        {
            backend.Draw(target, list);
        }

        var counts = new List<int> { backend.FramesInFlight };
        backend.CheckResult = (call, result) => call == "Map" ? DXGI.DXGI_ERROR_DEVICE_REMOVED : result;
        _ = Assert.Throws<GpuDeviceLostException>(() => target.ReadPixels(new byte[8 * 8 * 4]));
        backend.CheckResult = null;
        counts.Add(backend.FramesInFlight);
        using (backend.BeginFrame())
        {
            counts.Add(backend.FramesInFlight);
        }

        counts.Add(backend.FramesInFlight);
        backend.Draw(target, list);
        counts.Add(backend.FramesInFlight);
        target.Dispose();
        backend.Dispose();
        counts.Add(backend.FramesInFlight);

        Assert.Equal([4, 0, 0, 1, 2, 0], counts.ToArray());
    }

    /// <summary>Reading the count allocates nothing, with frames pending and with frames read (design §5.2, invariant 3).</summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend and a target; 20 frames drawn with their sets read as not ready.
    ///
    /// Steps:
    /// - Count the bytes of 100 reads of the count while the sets are held; let them be read, and count the bytes of the
    ///   reads until the count is 0.
    ///
    /// Expected:
    /// - 0 bytes on this thread each time; the first reads saw 21 frames.
    /// </remarks>
    [Fact]
    public void FramesInFlight_Read_AllocatesNothing()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        backend.Timer.TestHold = _ => true;
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(8, 8));
        var list = Line();
        for (var i = 0; i < 20; i++)
        {
            backend.Draw(target, list);
        }

        long sink = 0;
        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                sink += backend.FramesInFlight;
            }
        });
        Assert.Equal(21, backend.FramesInFlight);
        backend.Timer.TestHold = null;
        var bytes = 0L;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var count = -1;
        while (count != 0 && watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            count = backend.FramesInFlight;
            bytes += GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal((0, 0L), (count, bytes));
        Assert.True(sink > 0);
    }

    /// <summary>
    /// A device lost while an engine skips its ticks is reported by the count's read, which the skipping frame still makes:
    /// the frame throws, the count is 0, and the next frame makes the device again and draws (design §5.2 "終わっていないフレー
    /// ム", §7.1 "tick を飛ばす"). Cases: the event's read returns DEVICE_REMOVED, or it keeps answering not done while the
    /// device's removed reason is DEVICE_REMOVED.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of a line, 64 × 48, on a WARP backend, drawn once; then the timer reads every event as not done, and the
    ///   engine draws, moving its view each time, until a frame skips (at most 10 frames).
    ///
    /// Steps:
    /// - Make the device lost as the case says (the GetData seam, or the removed reason's); draw; remove the seam and the
    ///   hold; read the count; draw.
    ///
    /// Expected:
    /// - A frame skipped before the loss. The frame drawn with the loss throws GpuDeviceLostException; the count is 0 after;
    ///   the next frame draws (it does not skip).
    /// </remarks>
    [Theory]
    [InlineData("GetData")]
    [InlineData("RemovedReason")]
    public void FramesInFlight_DeviceLostWhileTicksSkip_ThrowsAndTheNextFrameDraws(string seen)
    {
        using var pool = new PlotWorkerPool(2);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var y = LineY();
        using var engine = new PlotEngine(backend, 64, 48, 1, pool) { WaitsForIndexes = true };
        engine.SetPlot(LinePlot(y));
        engine.RenderFrame();
        backend.Timer.TestHold = _ => true;
        var skipped = SkipATick(engine) is not null;

        if (seen == "GetData")
        {
            backend.CheckResult = (call, result) => call == "GetData" ? DXGI.DXGI_ERROR_DEVICE_REMOVED : result;
        }
        else
        {
            backend.RemovedReason = () => DXGI.DXGI_ERROR_DEVICE_REMOVED;
        }

        _ = Assert.Throws<GpuDeviceLostException>(() => engine.RenderFrame(Mark()));
        (backend.CheckResult, backend.RemovedReason, backend.Timer.TestHold) = (null, null, null);
        var count = backend.FramesInFlight;
        engine.RenderFrame(Mark());

        Assert.Equal((true, 0, false), (skipped, count, engine.LastFrameSkipped));
    }

    /// <summary>
    /// On the D3D11 backend's real count, an engine made while the GPU has two unfinished outermost frames or more draws its
    /// first frame, in the tick the other engine chose to skip, and skips its next one (design §7.1 "tick を飛ばす", the
    /// owner's decision on PR #705, 2026-12-05).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engine A of a line, 64 × 48, on a WARP backend, drawn once; then the timer reads every event as not done, and A
    ///   draws, moving its view each time, until a frame skips (at most 10 frames). Engine B of the same line, 64 × 48, on
    ///   the same backend, made after that.
    ///
    /// Steps:
    /// - Read the count. Draw B with the mark of A's skipped tick; read its skip flag and the count; ask for its summary and
    ///   a hit test at the middle of its panel. Draw B again with a new mark; read its skip flag.
    ///
    /// Expected:
    /// - A frame of A skipped, and the count is 2 or more before B draws. B's first frame draws (the flag false) and is
    ///   counted: the count grows by one. The summary starts with "Plot: line layer.", and the hit test answers one series.
    ///   B's second frame skips.
    /// </remarks>
    [Fact]
    public void FramesInFlight_NewEngineWhileTwoUnfinished_DrawsItsFirstFrame()
    {
        using var pool = new PlotWorkerPool(2);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var y = LineY();
        using var a = new PlotEngine(backend, 64, 48, 1, pool) { WaitsForIndexes = true };
        a.SetPlot(LinePlot(y));
        a.RenderFrame();
        backend.Timer.TestHold = _ => true;
        try
        {
            var skippedA = SkipATick(a);
            using var b = new PlotEngine(backend, 64, 48, 1, pool) { WaitsForIndexes = true };
            b.SetPlot(LinePlot(y));
            var before = backend.FramesInFlight;
            b.RenderFrame(skippedA);
            var first = (b.LastFrameSkipped, backend.FramesInFlight - before);
            var summary = b.Describe();
            var (left, top, width, height) = b.PanelRectangle(new PanelId(0, 0));
            var found = b.HitTest(new Vector2(left + (width / 2f), top + (height / 2f)), 2, HitMode.X, new SeriesHit[4]);
            b.RenderFrame(Mark());

            Assert.True(skippedA is not null, "No frame of A skipped with every event held.");
            Assert.True(before >= 2, $"The count was {before} before B drew.");
            Assert.Equal((false, 1), first);
            Assert.StartsWith("Plot: line layer.", summary, StringComparison.Ordinal);
            Assert.Equal(1, found);
            Assert.True(b.LastFrameSkipped, "B's second frame did not skip.");
        }
        finally
        {
            backend.Timer.TestHold = null;
        }
    }

    /// <summary>
    /// Skipped ticks allocate nothing on the D3D11 backend, where the count's read reads the oldest query set and asks the
    /// device each tick, for two engines that move the tick and join it in turn (design §7.1 "飛ばした tick", invariant 3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two engines of a line, 64 × 48, on one WARP backend, each drawn once; then the timer reads every event as not done,
    ///   and the first engine draws, moving its view each time, until a frame skips (at most 10 frames).
    ///
    /// Steps:
    /// - Count the bytes of 50 ticks of both engines, each tick of a new mark, after one warm-up run.
    ///
    /// Expected:
    /// - 0 bytes; every tick of both engines skipped.
    /// </remarks>
    [Fact]
    public void SkippedTicks_D3D11Count_AllocateNothing()
    {
        using var pool = new PlotWorkerPool(2);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var y = LineY();
        using var a = new PlotEngine(backend, 64, 48, 1, pool) { WaitsForIndexes = true };
        using var b = new PlotEngine(backend, 64, 48, 1, pool) { WaitsForIndexes = true };
        a.SetPlot(LinePlot(y));
        b.SetPlot(LinePlot(y));
        a.RenderFrame();
        b.RenderFrame();
        backend.Timer.TestHold = _ => true;
        Assert.True(SkipATick(a) is not null, "No frame skipped with every event held.");

        var drawn = 0;
        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var tick = 0; tick < 50; tick++)
            {
                var mark = Mark();
                a.RenderFrame(mark);
                drawn += a.LastFrameSkipped ? 0 : 1;
                b.RenderFrame(mark);
                drawn += b.LastFrameSkipped ? 0 : 1;
            }
        });
        backend.Timer.TestHold = null;
        Assert.Equal(0, drawn);
    }

    /// <summary>
    /// An input script passes no mark, so its frames never skip on the D3D11 backend's real count, and it gives the pixels it
    /// gives with no frame unfinished (design §8.4 "飛ばすもの", invariant 11, PR #705's review, question 2).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of a line, 64 × 48, on a WARP backend, with a time the script moves, drawn once; then, in one run, the
    ///   timer reads every event as not done, so that each closed frame stays counted; in the other, it does not.
    ///
    /// Steps:
    /// - A script that turns the wheel 2 notches at the middle of the panel and waits 500 ms; read the count; read the
    ///   pixels back.
    ///
    /// Expected:
    /// - With the timer held, the count is 2 or more at the end, and no frame of the script skipped. The pixels are the
    ///   same in both runs.
    /// </remarks>
    [Fact]
    public void InputScript_CountTwoOrMore_DrawsEveryStepAndTheSamePixels()
    {
        var held = Play(hold: true);
        var free = Play(hold: false);

        Assert.True(held.Count >= 2, $"The count was {held.Count} with the timer held.");
        Assert.False(held.Skipped, "A frame of the script skipped.");
        Assert.Equal(free.Pixels, held.Pixels);
    }

    /// <summary>Runs <see cref="InputScript_CountTwoOrMore_DrawsEveryStepAndTheSamePixels"/>'s script once.</summary>
    private static (byte[] Pixels, int Count, bool Skipped) Play(bool hold)
    {
        using var pool = new PlotWorkerPool(2);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var y = LineY();
        var time = new ScriptTime();
        using var engine = new PlotEngine(backend, 64, 48, 1, pool, time) { WaitsForIndexes = true };
        engine.SetPlot(LinePlot(y));
        engine.RenderFrame();
        backend.Timer.TestHold = hold ? _ => true : null;
        try
        {
            var (left, top, width, height) = engine.PanelRectangle(new PanelId(0, 0));
            var script = new InputScript().Wheel(ScriptPoint.Pixel(left + (width / 2f), top + (height / 2f)), 2).Wait(TimeSpan.FromMilliseconds(500));
            var skipped = false;
            script.Run(engine, by =>
            {
                skipped |= engine.LastFrameSkipped;
                time.Advance(by);
            });
            skipped |= engine.LastFrameSkipped;
            var count = backend.FramesInFlight;
            var pixels = new byte[64 * 48 * 4];
            engine.ReadPixels(pixels);
            return (pixels, count, skipped);
        }
        finally
        {
            backend.Timer.TestHold = null;
        }
    }

    /// <summary>
    /// Draws the engine with a new mark each time, moving its view between two, until a frame skips; at most 10 frames.
    /// Returns the mark of the skipped tick, or null when none skipped.
    /// </summary>
    private static TimeSpan? SkipATick(PlotEngine engine)
    {
        var panel = new PanelId(0, 0);
        for (var i = 0; i < 10; i++)
        {
            engine.Views.SetView(panel, new PanelView2D(ViewRange.FromValues(i % 2, 99), ViewRange.FromValues(0, 99)));
            var mark = Mark();
            engine.RenderFrame(mark);
            if (engine.LastFrameSkipped)
            {
                return mark;
            }
        }

        return null;
    }

    /// <summary>Returns a new mark of a host's tick (design §8.4 "tick の始め方"): only a frame with a mark skips.</summary>
    private static TimeSpan Mark() => TimeSpan.FromTicks(Interlocked.Increment(ref _marks));

    /// <summary>Returns a column of 100 values, y = x, for <see cref="LinePlot"/>.</summary>
    private static Column<float> LineY() => Column.Wrap(Enumerable.Range(0, 100).Select(i => (float)i).ToArray());

    /// <summary>Returns a plot of a line of 100 points over x = 0, 1, … and the given y.</summary>
    private static PlotSpec LinePlot(Column<float> y)
    {
        var table = DataTable.Create().Add("x", Column.Uniform(0, 1, 100)).Add("y", y).Build();
        return Plot.Create(table).Line(table.Col<double>("x"), table.Col<float>("y")).Build();
    }

    /// <summary>Reads back (which waits for the GPU) and reads the count until no frame is unfinished.</summary>
    private static void Settle(D3D11Backend backend, IRenderTarget target)
    {
        target.ReadPixels(new byte[target.Description.Width * target.Description.Height * 4]);
        Assert.True(SpinWait.SpinUntil(() => backend.FramesInFlight == 0, 30_000), "The frames before the test did not end.");
    }

    private static RenderList Line()
    {
        var list = new RenderList();
        list.DrawPolyline([new Vector2(2, 2), new Vector2(60, 50)], new LineStyle(new Color(0, 0, 0, 255), 2));
        return list;
    }

    /// <summary>A time the script moves (design §8.3): it starts at 0 and moves only when told.</summary>
    private sealed class ScriptTime : TimeProvider
    {
        private long _ticks;

        /// <inheritdoc />
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        /// <summary>Moves the time forward.</summary>
        public void Advance(TimeSpan by) => _ticks += by.Ticks;

        /// <inheritdoc />
        public override long GetTimestamp() => _ticks;
    }
}
