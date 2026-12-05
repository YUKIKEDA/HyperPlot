using System.Diagnostics;
using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The engines that pass a host's mark of its tick skip the tick while the GPU has two outermost frames or more to finish
/// (design §7.1 "tick を飛ばす", §8.4 "飛ばすもの", §5.2 "終わっていないフレーム", §7.5, §10 row R3b4), on a null backend
/// whose count a test sets; the engines that pass none never skip.
/// </summary>
/// <remarks>
/// The loops that draw until a state comes end at <see cref="Deadline"/>, 60 s: a watchdog far above the time they take.
/// The class runs alone: its point layers map several pages of points.
/// </remarks>
[Collection(nameof(TickSkipTests))]
[CollectionDefinition(nameof(TickSkipTests), DisableParallelization = true)]
public sealed class TickSkipTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private static readonly PanelId Panel = new(0, 0);

    // Two views that show every point of the line and have the same ticks: a view moved between them records each frame.
    private static readonly PanelView2D[] Views =
    [
        new(ViewRange.FromValues(0, 999), ViewRange.FromValues(-2, 2)),
        new(ViewRange.FromValues(1, 998), ViewRange.FromValues(-2, 2)),
    ];

    private readonly PlotWorkerPool _pool = new(3);
    private readonly List<IDisposable> _columns = [];
    private long _marks;

    public void Dispose()
    {
        _pool.Dispose();
        foreach (var column in _columns)
        {
            column.Dispose();
        }
    }

    /// <summary>
    /// One unfinished frame draws the tick; two skip it: nothing is recorded or sent, the provisional state and its notice
    /// stay, and the frame is asked for again, once (design §7.1 "tick を飛ばす" "飛ばした tick").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of a line of 1,000 points on a null backend whose frames wait for the indexes, drawn once; its frame
    ///   requests and provisional notices are counted.
    ///
    /// Steps:
    /// - With the count at 1, move the view and draw with a new mark. With the count at 2, move the view and draw with a new
    ///   mark. With the count at 3, draw again with a new mark.
    ///
    /// Expected:
    /// - At 1: one more recording, one more backend frame, the skip flag false, and no frame asked for after it. At 2 and at
    ///   3: the recordings, the backend's frames and draws stay, the skip flag is true, the frame is not provisional before
    ///   or after, no provisional notice comes, and each skipped frame asks for one frame.
    /// </remarks>
    [Fact]
    public void RenderFrame_TwoUnfinishedFrames_SkipsTheTickAndAsksAgain()
    {
        var backend = new NullBackend();
        using var engine = Engine(backend, Line());
        engine.WaitsForIndexes = true;
        var (requests, notices) = (0, 0);
        engine.FrameRequested += () => requests++;
        engine.ProvisionalChanged += () => notices++;
        engine.RenderFrame(Mark());

        backend.FramesInFlight = 1;
        var (recordings, frames) = (engine.Plan!.Recordings, backend.Frames);
        engine.Views.SetView(Panel, Views[1]);
        requests = 0;
        engine.RenderFrame(Mark());
        Assert.Equal((recordings + 1, false, 0), (engine.Plan.Recordings, engine.LastFrameSkipped, requests));
        Assert.True(backend.Frames > frames, "The drawn tick opened no backend frame.");

        foreach (var count in new[] { 2, 3 })
        {
            backend.FramesInFlight = count;
            (recordings, frames) = (engine.Plan.Recordings, backend.Frames);
            var draws = backend.DrawsInFrame;
            engine.Views.SetView(Panel, Views[count % 2]);
            requests = 0;
            engine.RenderFrame(Mark());
            Assert.Equal((recordings, frames, draws), (engine.Plan.Recordings, backend.Frames, backend.DrawsInFrame));
            Assert.Equal((true, false, 0, 1), (engine.LastFrameSkipped, engine.IsProvisional, notices, requests));
        }
    }

    /// <summary>
    /// A frame with no mark never skips and reads no count (design §8.4 "飛ばすもの"): an application's loop, an input script,
    /// or a test draws each time it calls, and a GPU behind waits in the frame's close.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of a line of 1,000 points on a null backend at a count of 2, whose frames wait for the indexes.
    ///
    /// Steps:
    /// - Draw with no mark; move the view and draw with no mark, three times.
    ///
    /// Expected:
    /// - Each frame records (four recordings), the skip flag stays false, and the count was never read.
    /// </remarks>
    [Fact]
    public void RenderFrame_NoMark_DrawsAtTwoAndReadsNoCount()
    {
        var backend = new NullBackend { FramesInFlight = 2 };
        using var engine = Engine(backend, Line());
        engine.WaitsForIndexes = true;
        var skipped = false;
        engine.RenderFrame();
        for (var frame = 0; frame < 3; frame++)
        {
            engine.Views.SetView(Panel, Views[(frame + 1) % 2]);
            engine.RenderFrame();
            skipped |= engine.LastFrameSkipped;
        }

        Assert.Equal((4, false, 0), (engine.Plan!.Recordings, skipped, backend.CountReads));
    }

    /// <summary>
    /// A tick skipped after a provisional frame leaves the frame provisional, with no notice (design §7.1 "飛ばした tick").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of a Points layer of 3 pages on a null backend, whose frames do not wait; the first frame is provisional
    ///   (its index is not built).
    ///
    /// Steps:
    /// - Draw the first frame with a mark; set the count to 2; draw with a new mark.
    ///
    /// Expected:
    /// - Provisional after both frames; the notice came once, from the first; the second skipped.
    /// </remarks>
    [Fact]
    public void RenderFrame_SkippedAfterAProvisionalFrame_StaysProvisional()
    {
        var backend = new NullBackend();
        using var engine = Engine(backend, Points(Table(3)));
        var notices = 0;
        engine.ProvisionalChanged += () => notices++;
        engine.RenderFrame(Mark());
        Assert.True(engine.IsProvisional, "The first frame of a layer whose index is not built is provisional.");

        backend.FramesInFlight = 2;
        engine.RenderFrame(Mark());
        Assert.Equal((true, true, 1), (engine.LastFrameSkipped, engine.IsProvisional, notices));
    }

    /// <summary>
    /// The view and the spec set while ticks are skipped are drawn by the next tick that draws (design §7.1 "飛ばした tick").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of a line of 1,000 points on a null backend, drawn once; another engine on a backend of its own as the
    ///   reference. The frames of both wait for the indexes.
    ///
    /// Steps:
    /// - With the count at 2: set a spec with another line, draw; move the view, draw. Set the count to 1 and draw. Each
    ///   frame passes a new mark. The reference sets the same spec, draws, sets the same view, and draws, with no mark.
    ///
    /// Expected:
    /// - The two frames at 2 skip; the frame at 1 draws, and its segments and texts are the reference's.
    /// </remarks>
    [Fact]
    public void RenderFrame_ViewAndSpecSetWhileSkipping_DrawnByTheNextTick()
    {
        var backend = new NullBackend();
        using var engine = Engine(backend, Line());
        engine.WaitsForIndexes = true;
        engine.RenderFrame(Mark());
        var other = Line(phase: 1);

        backend.FramesInFlight = 2;
        engine.SetPlot(other);
        engine.RenderFrame(Mark());
        var first = engine.LastFrameSkipped;
        engine.Views.SetView(Panel, Views[1]);
        engine.RenderFrame(Mark());
        var second = engine.LastFrameSkipped;
        backend.FramesInFlight = 1;
        engine.RenderFrame(Mark());

        using var reference = Engine(new NullBackend(), other);
        reference.WaitsForIndexes = true;
        reference.RenderFrame();
        reference.Views.SetView(Panel, Views[1]);
        reference.RenderFrame();
        Assert.Equal((true, true, false), (first, second, engine.LastFrameSkipped));
        Assert.Equal(reference.Plan!.List.Segments.ToArray(), engine.Plan!.List.Segments.ToArray());
        Assert.Equal(reference.Plan.List.Texts.ToArray(), engine.Plan.List.Texts.ToArray());
    }

    /// <summary>
    /// A skipped tick moves no animation; the next tick that draws moves it to the engine's time then (design §7.1 "飛ばした
    /// tick", §6.2).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two engines of the same line, each on a null backend of its own with a fake time; a wheel turn at the middle of each
    ///   panel at the same instant starts a zoom's animation.
    ///
    /// Steps:
    /// - Turn the wheel on both. Move the first's time by 30 ms and draw it at a count of 2 with a mark. Move it by 30 ms
    ///   more and draw it at a count of 1 with a new mark. Move the second's time by 60 ms and draw it.
    ///
    /// Expected:
    /// - The first's view after the skipped tick is the view right after the turn; after its next tick, the first's view is
    ///   the second's, and not the view before the turn.
    /// </remarks>
    [Fact]
    public void RenderFrame_Skipped_MovesNoAnimation()
    {
        using var a = new EngineFixture();
        using var b = new EngineFixture();
        var before = a.View();
        _ = a.Wheel(a.Middle, 1);
        _ = b.Wheel(b.Middle, 1);
        var turned = a.View();

        a.Backend.FramesInFlight = 2;
        a.Frame(TimeSpan.FromMilliseconds(30), Mark());
        Assert.True(a.Engine.LastFrameSkipped, "The tick at 2 was not skipped.");
        Assert.Equal(turned, a.View());

        a.Backend.FramesInFlight = 1;
        a.Frame(TimeSpan.FromMilliseconds(30), Mark());
        b.Frame(TimeSpan.FromMilliseconds(60));
        Assert.False(a.Engine.LastFrameSkipped, "The tick at 1 was skipped.");
        Assert.Equal(b.View(), a.View());
        Assert.NotEqual(before, a.View());
    }

    /// <summary>
    /// An engine with no spec does not enter the tick: the other engines' tick and its choice stay (design §8.4 "使い手").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B of a line, and C with no spec, on one null backend.
    ///
    /// Steps:
    /// - Draw A with mark S1 at a count of 0. Set the count to 2; draw C twice with mark S2, then B with S1.
    ///
    /// Expected:
    /// - B draws: it joins A's tick, 1, which C's other mark would have ended. C's skip flag is false, and the count was
    ///   read once, by A.
    /// </remarks>
    [Fact]
    public void RenderFrame_EngineWithNoSpec_DoesNotEnterTheTick()
    {
        var backend = new NullBackend();
        using var a = Engine(backend, Line());
        using var b = Engine(backend, Line());
        using var c = new PlotEngine(backend, 640, 360, 1, _pool);
        var (s1, s2) = (Mark(), Mark());
        a.RenderFrame(s1);
        backend.FramesInFlight = 2;
        c.RenderFrame(s2);
        c.RenderFrame(s2);
        b.RenderFrame(s1);
        Assert.Equal((false, false, 1L, 1), (b.LastFrameSkipped, c.LastFrameSkipped, backend.Tick.Number, backend.CountReads));
    }

    /// <summary>
    /// The engines of one backend share each tick's choice (design §7.1 "tick を飛ばす" "tick の見分け方"): a frame of the
    /// first engine that brings the count to 2 does not make the second skip in the same tick, and both skip, and both draw
    /// again, together; in either order.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B of a line on one null backend whose closed outermost frames each add one to the count; the order A
    ///   then B, or B then A. Each tick passes one mark to both, a new one each tick.
    ///
    /// Steps:
    /// - Tick 1 at a count of 1: draw both. Tick 2 (the count is 3 by then): draw both. Set the count to 1; tick 3: draw both.
    ///
    /// Expected:
    /// - Tick 1: neither skips, though the first engine's frame brought the count to 2. Tick 2: both skip. Tick 3: neither.
    ///   The count is read once a tick.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RenderFrame_EnginesOfOneBackend_ShareEachTicksChoice(bool reversed)
    {
        var backend = new NullBackend { CountsFrames = true, FramesInFlight = 1 };
        using var a = Engine(backend, Line());
        using var b = Engine(backend, Line());
        var (first, second) = reversed ? (b, a) : (a, b);
        var skips = new List<(bool, bool, int)>();
        for (var tick = 0; tick < 3; tick++)
        {
            if (tick == 2)
            {
                backend.FramesInFlight = 1;
            }

            var mark = Mark();
            backend.CountReads = 0;
            first.RenderFrame(mark);
            var skipped = first.LastFrameSkipped;
            second.RenderFrame(mark);
            skips.Add((skipped, second.LastFrameSkipped, backend.CountReads));
        }

        Assert.Equal(new[] { (false, false, 1), (true, true, 1), (false, false, 1) }, skips);
    }

    /// <summary>
    /// An engine late to the ticks does not take the choice of a tick before (design §8.4 "飛ばすもの", PR #705's review,
    /// question 1): a new mark starts a new tick, whose first engine reads the count again.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B of a line on one null backend, both drawn with mark S0 at a count of 0.
    ///
    /// Steps:
    /// - At a count of 2: A and B with S1; B alone with S2. At a count of 1: A, then B, with S3.
    ///
    /// Expected:
    /// - S1: both skip. S2: B skips. S3: A reads the count again and draws, and B draws. The ticks are 4, and the count was
    ///   read once a tick.
    /// </remarks>
    [Fact]
    public void RenderFrame_LateEngine_ReadsTheCountOfItsTick()
    {
        var backend = new NullBackend();
        using var a = Engine(backend, Line());
        using var b = Engine(backend, Line());
        var s0 = Mark();
        a.RenderFrame(s0);
        b.RenderFrame(s0);
        backend.FramesInFlight = 2;
        var s1 = Mark();
        a.RenderFrame(s1);
        b.RenderFrame(s1);
        var first = (a.LastFrameSkipped, b.LastFrameSkipped);
        b.RenderFrame(Mark());
        var second = b.LastFrameSkipped;
        backend.FramesInFlight = 1;
        var s3 = Mark();
        a.RenderFrame(s3);
        var third = a.LastFrameSkipped;
        b.RenderFrame(s3);

        Assert.Equal(((true, true), true, false, false), (first, second, third, b.LastFrameSkipped));
        Assert.Equal((4L, 4), (backend.Tick.Number, backend.CountReads));
    }

    /// <summary>
    /// An engine that has drawn no frame draws its first frame whatever the count, and joins the tick (design §7.1 "tick を
    /// 飛ばす", the owner's decision on PR #705, 2026-12-05): the summary, the hit test, and the views work after it.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of a line of 1,000 points on a null backend whose count is 2, never drawn, whose frames wait for the
    ///   indexes; the backend's tick is 0.
    ///
    /// Steps:
    /// - Draw with a mark; read the skip flag, the recordings, and the tick; ask for the summary, a hit test at the middle of
    ///   the panel, and the panel's view. Draw again at the same count with a new mark.
    ///
    /// Expected:
    /// - The first frame draws (the flag false, one recording) and moves the drawing tick to 1. The summary starts with "Plot:
    ///   line layer.", the hit test answers one series, and the view's x is 0 to 999 (the line's x). The second frame skips
    ///   and moves the tick to 2: only the first frame is kept from skipping.
    /// </remarks>
    [Fact]
    public void RenderFrame_FirstFrameAtCountTwo_DrawsAndJoinsTheTick()
    {
        var backend = new NullBackend { FramesInFlight = 2 };
        using var engine = Engine(backend, Line());
        engine.WaitsForIndexes = true;
        engine.RenderFrame(Mark());
        var first = (engine.LastFrameSkipped, engine.Plan!.Recordings, backend.Tick.Number);
        var summary = engine.Describe();
        var hits = new SeriesHit[4];
        var (left, top, width, height) = engine.PanelRectangle(Panel);
        var found = engine.HitTest(new Vector2(left + (width / 2f), top + (height / 2f)), 2, HitMode.X, hits);
        var view = (PanelView2D)engine.CurrentView(Panel);
        engine.RenderFrame(Mark());

        Assert.Equal((false, 1, 1L), first);
        Assert.StartsWith("Plot: line layer.", summary, StringComparison.Ordinal);
        Assert.Equal(1, found);
        Assert.Equal((0.0, 999.0), (view.X.LowValue, view.X.HighValue));
        Assert.Equal((true, 2L), (engine.LastFrameSkipped, backend.Tick.Number));
    }

    /// <summary>
    /// A new engine that comes into a tick whose choice is to skip draws its first frame and joins that tick without moving
    /// it; its next frame moves the tick on and skips (design §7.1 "tick を飛ばす", the owner's decision on PR #705,
    /// 2026-12-05).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engine A of a line on a null backend, drawn with mark S1 at a count of 0 (tick 1), then with S2 at a count of 2
    ///   (tick 2, skipped). Engine B of a line on the same backend, never drawn. The count stays 2.
    ///
    /// Steps:
    /// - Draw B with S2; read its skip flag, its recordings, and the tick; ask for its summary. Draw A with S2 again. Draw B
    ///   with S3.
    ///
    /// Expected:
    /// - A's second frame skipped. B's first frame draws (the flag false, one recording), and the tick stays 2: B joined A's
    ///   tick, whose choice stays to skip, and A's frame after it in the tick skips. B's frame with S3 moves the tick to 3,
    ///   reads the count, and skips.
    /// </remarks>
    [Fact]
    public void RenderFrame_NewEngineInASkippedTick_DrawsItsFirstFrame()
    {
        var backend = new NullBackend();
        using var a = Engine(backend, Line());
        using var b = Engine(backend, Line());
        a.RenderFrame(Mark());
        backend.FramesInFlight = 2;
        var s2 = Mark();
        a.RenderFrame(s2);
        var skippedA = a.LastFrameSkipped;

        b.RenderFrame(s2);
        var first = (b.LastFrameSkipped, b.Plan!.Recordings, backend.Tick.Number);
        var summary = b.Describe();
        a.RenderFrame(s2);
        var after = (a.LastFrameSkipped, backend.Tick.Skips);
        b.RenderFrame(Mark());

        Assert.True(skippedA, "A's frame at a count of 2 did not skip.");
        Assert.Equal((false, 1, 2L), first);
        Assert.StartsWith("Plot: line layer.", summary, StringComparison.Ordinal);
        Assert.Equal((true, true), after);
        Assert.Equal((true, 3L, 3), (b.LastFrameSkipped, backend.Tick.Number, backend.CountReads));
    }

    /// <summary>
    /// Over many ticks of a GPU that finishes one frame a tick, two engines of one backend skip as many ticks each (design
    /// §7.1 "tick を飛ばす": a choice an engine made alone let the second engine skip more).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B of a line on one null backend whose closed outermost frames each add one to the count; each tick
    ///   starts by taking one from the count (the GPU finishes one frame a tick), down to 0.
    ///
    /// Steps:
    /// - 600 ticks of A then B, each of a new mark.
    ///
    /// Expected:
    /// - A and B each skip 299 ticks, by the fake's rule: ticks 0 and 1 draw (the count is 0 and then 1 when they choose,
    ///   each adds two frames), so tick 2 starts at 3 − 1 = 2 and skips, tick 3 starts at 1 and draws, and the ticks from 2
    ///   to 599 skip and draw in turn: 598 / 2 = 299.
    /// </remarks>
    [Fact]
    public void RenderFrame_GpuOneFrameATick_BothEnginesSkipAlike()
    {
        var backend = new NullBackend { CountsFrames = true };
        using var a = Engine(backend, Line());
        using var b = Engine(backend, Line());
        var (skippedA, skippedB) = (0, 0);
        for (var tick = 0; tick < 600; tick++)
        {
            backend.FramesInFlight = Math.Max(0, backend.FramesInFlight - 1);
            var mark = Mark();
            a.RenderFrame(mark);
            skippedA += a.LastFrameSkipped ? 1 : 0;
            b.RenderFrame(mark);
            skippedB += b.LastFrameSkipped ? 1 : 0;
        }

        Assert.Equal((299, 299), (skippedA, skippedB));
    }

    /// <summary>
    /// A read of the count that sees the device lost throws from the frame, and leaves the tick unchosen: the next engine
    /// with the same mark reads the count again, and draws (design §5.2 "終わっていないフレーム", §8.4 "飛ばす道と喪失").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of a line on a null backend, drawn once with a mark at a count of 0.
    ///
    /// Steps:
    /// - Set the count to 2 and draw with a new mark S2. Make the next read of the count see the device lost (it throws, and
    ///   the count is 0 after), and draw with S3. Draw again with S3.
    ///
    /// Expected:
    /// - The frame with S2 skips. The one with S3 throws GpuDeviceLostException, with the skip flag false, the tick 3, and
    ///   no choice made. The frame after, in the same tick, reads the count again and draws: it does not take a choice made
    ///   at 2.
    /// </remarks>
    [Fact]
    public void RenderFrame_CountSeesTheDeviceLost_ThrowsAndTheNextFrameDraws()
    {
        var backend = new NullBackend();
        using var engine = Engine(backend, Line());
        engine.RenderFrame(Mark());
        backend.FramesInFlight = 2;
        engine.RenderFrame(Mark());
        var skipped = engine.LastFrameSkipped;

        backend.LosesOnCount = true;
        var s3 = Mark();
        _ = Assert.Throws<GpuDeviceLostException>(() => engine.RenderFrame(s3));
        var lost = (engine.LastFrameSkipped, backend.Tick.Number, backend.Tick.Skips, backend.CountReads);
        engine.RenderFrame(s3);

        Assert.Equal((true, (false, 3L, false, 3), false), (skipped, lost, engine.LastFrameSkipped));
        Assert.Equal((3L, 4), (backend.Tick.Number, backend.CountReads));
    }

    /// <summary>
    /// An input script passes no mark, so its frames never skip (design §8.4 "飛ばすもの", invariant 11, PR #705's review,
    /// question 2): each step draws at a count of 2, and the script ends.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of a line on a null backend at a count of 2, whose frames wait for the indexes, drawn once; the script's
    ///   time delegate moves the view at each step.
    ///
    /// Steps:
    /// - A script that waits three steps.
    ///
    /// Expected:
    /// - The skip flag is false at each step and at the end; each step records; the count was never read.
    /// </remarks>
    [Fact]
    public void InputScript_CountTwo_DrawsEveryStep()
    {
        var backend = new NullBackend { FramesInFlight = 2 };
        using var engine = Engine(backend, Line());
        engine.WaitsForIndexes = true;
        engine.RenderFrame();
        var script = new InputScript();
        var (step, skipped) = (0, false);
        var recordings = engine.Plan!.Recordings;
        script.Wait(script.Step * 3);
        script.Run(engine, _ =>
        {
            skipped |= engine.LastFrameSkipped;
            engine.Views.SetView(Panel, Views[++step % 2]);
        });

        Assert.Equal((false, false, 0), (skipped, engine.LastFrameSkipped, backend.CountReads));
        Assert.True(engine.Plan.Recordings - recordings >= 3, $"The script recorded {engine.Plan.Recordings - recordings} times.");
    }

    /// <summary>
    /// A skipped tick does not move the cache's frame, so the reads asked for in the tick before are kept, and the pages
    /// arrive while every other tick is skipped (design §7.1 "キャッシュのフレームと分ける理由").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of a Points layer of 3 pages on a null backend, whose frames do not wait; each frame's reads are waited
    ///   for after it.
    ///
    /// Steps:
    /// - Draw once and wait for the layer's index, so that no page was asked for yet. Then ticks of new marks at a count of
    ///   0 and of 2 in turn, until the frame is not provisional, reading the cache's frame around each skipped tick.
    ///
    /// Expected:
    /// - The frame is not provisional within the deadline; the cache's frame never moves in a skipped tick; at least one
    ///   tick was skipped.
    /// </remarks>
    [Fact]
    public void RenderFrame_EveryOtherTickSkipped_PagesArrive()
    {
        var backend = new NullBackend();
        using var engine = Engine(backend, Points(Table(3)));
        var clock = Stopwatch.StartNew();
        engine.RenderFrame(Mark());
        Eventually.Completes(Layer(engine)!.SpatialIndex!.WhenComplete());

        var (skipped, moved) = (0, 0);
        for (var tick = 0; engine.IsProvisional || tick == 0; tick++)
        {
            Assert.True(clock.Elapsed < Deadline, "The layer stayed provisional while every other tick was skipped.");
            backend.FramesInFlight = tick % 2 == 0 ? 0 : 2;
            var frame = backend.Images.Frame;
            Draw(backend, engine, Mark());
            if (engine.LastFrameSkipped)
            {
                skipped++;
                moved += backend.Images.Frame == frame ? 0 : 1;
            }
        }

        Assert.Equal(0, moved);
        Assert.True(skipped > 0, "No tick was skipped.");
    }

    /// <summary>
    /// A headless render draws whatever the count, the render that waits for its reads included (design §7.5 "GPU の先行").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A null backend at a count of 5; a renderer that waits for its reads (the default) with a Points layer of 3 pages,
    ///   and the same renderer told not to wait, with a line.
    ///
    /// Steps:
    /// - Render the Points layer; render the line without waiting.
    ///
    /// Expected:
    /// - Each render draws: the backend draws a list in each, and the Points layer's 3 pages were sent.
    /// </remarks>
    [Fact]
    public void Render_Headless_DrawsWhateverTheCount()
    {
        var backend = new NullBackend { FramesInFlight = 5 };
        using var renderer = new HeadlessRenderer(backend, 640, 360, _pool);
        renderer.Render(Points(Table(3)));
        var (draws, pages) = (backend.DrawsInFrame, backend.PagesSent);
        renderer.Waits = false;
        renderer.Render(Line());
        Assert.True(draws > 0 && backend.DrawsInFrame > 0, $"The renders drew {draws} and {backend.DrawsInFrame} lists.");
        Assert.Equal(3, pages);
    }

    /// <summary>
    /// Ticks that skip and ticks that draw, in turn, allocate nothing once warm, for one engine and two of one backend
    /// (design §7.1 "飛ばした tick", invariant 3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - One engine, or two, of a line on one null backend, whose frames wait for the indexes, so that the plots are settled
    ///   before the warm-up (.cursor/rules/bench.mdc); the first engine's view moves between two whole views each tick it
    ///   draws, so that it records.
    ///
    /// Steps:
    /// - 20 ticks of new marks, the count 2 and 0 in turn: move the view, draw each engine with the tick's mark. Warm up twice, collect, and count one run.
    ///
    /// Expected:
    /// - 0 bytes; half the ticks were skipped.
    /// </remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Ticks_SkippedAndDrawnInTurn_AllocateNothing(int engines)
    {
        var backend = new NullBackend();
        var all = new PlotEngine[engines];
        for (var k = 0; k < engines; k++)
        {
            all[k] = Engine(backend, Line());
            all[k].WaitsForIndexes = true;
            all[k].RenderFrame(Mark());
            Assert.False(all[k].IsProvisional, "The first frame of an engine that waits for its indexes is provisional.");
        }

        var (turn, skipped) = (0, 0);
        try
        {
            PerformanceAssert.DoesNotAllocate(
                () =>
                {
                    for (var tick = 0; tick < 20; tick++)
                    {
                        backend.FramesInFlight = tick % 2 == 0 ? 2 : 0;
                        all[0].Views.SetView(Panel, Views[turn++ % 2]);
                        var mark = Mark();
                        foreach (var engine in all)
                        {
                            engine.RenderFrame(mark);
                            skipped += engine.LastFrameSkipped ? 1 : 0;
                        }
                    }
                },
                warmUps: 2
            );
        }
        finally
        {
            foreach (var engine in all)
            {
                engine.Dispose();
            }
        }

        Assert.Equal(0, skipped % (10 * engines));
        Assert.True(skipped > 0, "No tick was skipped.");
    }

    private static IndexedPointPlan? Layer(PlotEngine engine) => engine.Plan?.Panels[0].Layers is [IndexedPointPlan part, ..] ? part : null;

    /// <summary>Draws an engine's frame with a mark, the tiles staged before counted as sent, and waits for the reads it asked for.</summary>
    private static void Draw(NullBackend backend, PlotEngine engine, TimeSpan mark)
    {
        backend.Images.Sent();
        engine.RenderFrame(mark);
        _ = backend.Images.Points.AwaitReads();
    }

    /// <summary>Returns a new mark of a host's tick: 1, 2, 3, ... ticks of time, compared for equality only.</summary>
    private TimeSpan Mark() => TimeSpan.FromTicks(++_marks);

    private PlotEngine Engine(NullBackend backend, PlotSpec spec)
    {
        var engine = new PlotEngine(backend, 640, 360, 1, _pool);
        engine.SetPlot(spec);
        return engine;
    }

    /// <summary>Returns a plot of a line of 1,000 points, y = sin(i / 100 + phase).</summary>
    private PlotSpec Line(int phase = 0)
    {
        var x = Column.Wrap(Enumerable.Range(0, 1000).Select(i => (double)i).ToArray());
        var y = Column.Wrap(Enumerable.Range(0, 1000).Select(i => Math.Sin((i * 0.01) + phase)).ToArray());
        _columns.Add(x);
        _columns.Add(y);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        return Plot.Create(table).Line(table.Col<double>("x"), table.Col<double>("y")).ScaleY(Scale.Linear().WithDomain(-2, 2)).Build();
    }

    /// <summary>Returns a plot of a Points layer over a table's x and y.</summary>
    private static PlotSpec Points(DataTable table) =>
        GeomTesting.Spec(
            table,
            new PointLayerSpec
            {
                X = table.Col<double>("x"),
                Y = table.Col<double>("y"),
                Size = 1,
                Draw = PointDraw.Points,
            }
        );

    /// <summary>Returns a table of whole pages of seeded uniform points over [0, 100]².</summary>
    private DataTable Table(int pages)
    {
        var count = pages * PointPages.PagePoints;
        var random = new Random(686);
        var (xs, ys) = (new double[count], new double[count]);
        for (var i = 0; i < count; i++)
        {
            (xs[i], ys[i]) = (random.NextDouble() * 100, random.NextDouble() * 100);
        }

        var (x, y) = (Column.Wrap(xs), Column.Wrap(ys));
        _columns.Add(x);
        _columns.Add(y);
        return DataTable.Create().Add("x", x).Add("y", y).Build();
    }
}
