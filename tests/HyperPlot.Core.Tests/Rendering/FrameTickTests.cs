using System.Diagnostics;
using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The tick of a backend (design §8.4, row R3b4): how its users start and join it with a host's mark or none, the plans'
/// frames in it, the Render of one plan inside another's, the tick's upload count, and the machine's time scale it holds.
/// </summary>
/// <remarks>
/// The loops that draw until a state comes end at <see cref="Deadline"/>, 60 s: a watchdog far above the time they take.
/// </remarks>
public sealed class FrameTickTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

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
    /// The engines of one backend that pass one mark draw in one tick and one frame of the cache; a new mark moves both on
    /// by one (design §8.4 "tick の始め方", "計画のフレーム").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B of a line on one null backend.
    ///
    /// Steps:
    /// - Draw A and B with mark S1, then A and B with S2, reading the tick and the cache's frame after each.
    ///
    /// Expected:
    /// - Ticks 1, 1, 2, 2 and frames 1, 1, 2, 2; the count was read once a tick.
    /// </remarks>
    [Fact]
    public void Mark_SameForTwoEngines_OneTickAndOneFrame()
    {
        var backend = new NullBackend();
        using var a = Engine(backend, Line());
        using var b = Engine(backend, Line());
        var seen = new List<(long, long)>();
        foreach (var mark in new[] { Mark(), Mark() })
        {
            foreach (var engine in new[] { a, b })
            {
                engine.RenderFrame(mark);
                seen.Add((backend.Tick.Number, backend.Images.Frame));
            }
        }

        Assert.Equal([(1L, 1L), (1L, 1L), (2L, 2L), (2L, 2L)], seen);
        Assert.Equal(2, backend.CountReads);
    }

    /// <summary>
    /// With marks, the cache's frames follow the host's ticks when an engine is quiet in one; with none, the order of the
    /// calls tells the ticks, and the frames of a quiet tick drift as the design says (design §8.4 "tick の始め方", §5.5.2
    /// "tick のずれ").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B of a line on one null backend.
    ///
    /// Steps:
    /// - Draw A, B | B | A, B, with marks S1 | S2 | S3, or with none, reading the cache's frame after each.
    ///
    /// Expected:
    /// - With marks: 1, 1 | 2 | 3, 3: the third tick's A starts a tick of its own and does not join the second. With none:
    ///   1, 1 | 2 | 2, 3.
    /// </remarks>
    [Theory]
    [InlineData(true, new long[] { 1, 1, 2, 3, 3 })]
    [InlineData(false, new long[] { 1, 1, 2, 2, 3 })]
    public void Mark_QuietTickOfAnEngine_FramesFollowTheHostsTicks(bool marked, long[] expected)
    {
        var backend = new NullBackend();
        using var a = Engine(backend, Line());
        using var b = Engine(backend, Line());
        var (s1, s2, s3) = (Mark(), Mark(), Mark());
        var frames = new List<long>();
        foreach (var (engine, mark) in new[] { (a, s1), (b, s1), (b, s2), (a, s3), (b, s3) })
        {
            engine.RenderFrame(marked ? mark : null);
            frames.Add(backend.Images.Frame);
        }

        Assert.Equal(expected, frames);
    }

    /// <summary>
    /// A mark is compared for equality only (design §8.4 "tick の始め方"): marks that go down, and 0, start a tick each
    /// when they differ from the current tick's, and an animation moves by the engine's time, not by the marks.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two engine fixtures of the same line, each on a null backend of its own with a fake time; a wheel turn at the
    ///   middle of each panel at the same instant starts a zoom's animation.
    ///
    /// Steps:
    /// - Three times: move both times by 30 ms; draw the first with the marks 5, 0, and −3 ticks in turn, and the second with
    ///   none.
    ///
    /// Expected:
    /// - The first's ticks are 2, 3, 4 (its fixture drew tick 1), and after each frame its view is the second's.
    /// </remarks>
    [Fact]
    public void Mark_ComparedForEqualityOnly_TheAnimationTakesTheEnginesTime()
    {
        using var a = new EngineFixture();
        using var b = new EngineFixture();
        _ = a.Wheel(a.Middle, 1);
        _ = b.Wheel(b.Middle, 1);
        var ticks = new List<long>();
        foreach (var mark in new[] { TimeSpan.FromTicks(5), TimeSpan.Zero, TimeSpan.FromTicks(-3) })
        {
            a.Frame(TimeSpan.FromMilliseconds(30), mark);
            b.Frame(TimeSpan.FromMilliseconds(30));
            ticks.Add(a.Backend.Tick.Number);
            Assert.Equal(b.View(), a.View());
        }

        Assert.Equal([2L, 3L, 4L], ticks);
    }

    /// <summary>
    /// An engine that passes the mark of the current tick again draws a stage of the tick (design §8.4 "同じ印でもう一度入った
    /// 使い手", "tick の中の段"): the tick and the cache's frame stay, and the stage's number moves on.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of a line on a null backend.
    ///
    /// Steps:
    /// - Draw with mark S1; move the view and draw with S1 again.
    ///
    /// Expected:
    /// - The tick and the frame stay 1; the stage is one more; the second frame recorded; the count was read once.
    /// </remarks>
    [Fact]
    public void Mark_SameAgain_IsAStageOfTheTick()
    {
        var backend = new NullBackend();
        using var engine = Engine(backend, Line());
        var s1 = Mark();
        engine.RenderFrame(s1);
        var (stage, recordings) = (backend.Images.Stage, engine.Plan!.Recordings);
        engine.Views.SetView(new PanelId(0, 0), new PanelView2D(ViewRange.FromValues(1, 998), ViewRange.FromValues(-2, 2)));
        engine.RenderFrame(s1);

        Assert.Equal((1L, 1L, stage + 1), (backend.Tick.Number, backend.Images.Frame, backend.Images.Stage));
        Assert.Equal((recordings + 1, 1), (engine.Plan.Recordings, backend.CountReads));
    }

    /// <summary>
    /// A user with no mark joins a tick a mark started, when it is not in it yet (design §8.4 "印のない使い手").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B of a line, and U of a line with no mark, on one null backend.
    ///
    /// Steps:
    /// - Draw A with mark M, U with none, and B with M.
    ///
    /// Expected:
    /// - One tick and one frame of the cache; the count was read once.
    /// </remarks>
    [Fact]
    public void Mark_UserWithNoMarkInAMarkedTick_Joins()
    {
        var backend = new NullBackend();
        using var a = Engine(backend, Line());
        using var b = Engine(backend, Line());
        using var u = Engine(backend, Line());
        var m = Mark();
        a.RenderFrame(m);
        u.RenderFrame();
        b.RenderFrame(m);
        Assert.Equal((1L, 1L, 1), (backend.Tick.Number, backend.Images.Frame, backend.CountReads));
    }

    /// <summary>
    /// A user with no mark that is in the current tick already starts a tick with no mark, though the current tick has a
    /// mark; an engine with the mark then starts one more (design §8.4 "tick の始め方": M, U, U, M are 3 ticks). Each new tick
    /// starts its upload count at 0, and the last engine reads the count again.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B of a line, and U of a line with no mark, on one null backend.
    ///
    /// Steps:
    /// - Draw A with mark M and U with none; count 1,000 bytes staged in the tick. Draw U again; count 1,000 bytes. Draw B
    ///   with M.
    ///
    /// Expected:
    /// - Ticks 1, 1, 2, 3; the upload count is 0 after U's second frame and after B's; the count was read twice.
    /// </remarks>
    [Fact]
    public void Mark_UserWithNoMarkTwice_StartsTwoTicks()
    {
        var backend = new NullBackend();
        using var a = Engine(backend, Line());
        using var b = Engine(backend, Line());
        using var u = Engine(backend, Line());
        var m = Mark();
        var ticks = new List<long>();
        a.RenderFrame(m);
        ticks.Add(backend.Tick.Number);
        u.RenderFrame();
        ticks.Add(backend.Tick.Number);
        backend.Images.Count(1000);
        u.RenderFrame();
        ticks.Add(backend.Tick.Number);
        var afterU = backend.Tick.BytesThisTick;
        backend.Images.Count(1000);
        b.RenderFrame(m);
        ticks.Add(backend.Tick.Number);

        Assert.Equal([1L, 1L, 2L, 3L], ticks);
        Assert.Equal((0L, 0L, 2), (afterU, backend.Tick.BytesThisTick, backend.CountReads));
    }

    /// <summary>
    /// Renders that wait, after an engine with a mark and no other marked call, each end and start a tick with no mark from
    /// the second (design §8.4 "tick の始め方"), whose upload count starts at 0.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engine A of a line, and a headless renderer that waits, of a Points layer of 3 pages, on one null backend.
    ///
    /// Steps:
    /// - Draw A with mark M. Render three times, reading the tick and the tick's upload count after each, within the
    ///   deadline.
    ///
    /// Expected:
    /// - Ticks 1, 2, 3: the first render joins A's tick. The first render staged the 3 pages; the second and third, which
    ///   send nothing new, count 0. None ended at the cap.
    /// </remarks>
    [Fact]
    public void Mark_ThenRendersThatWait_EachEndsInATickOfItsOwn()
    {
        var backend = new NullBackend();
        using var a = Engine(backend, Line());
        using var renderer = new HeadlessRenderer(backend, 640, 360, _pool);
        var points = Points(Table(3));
        a.RenderFrame(Mark());
        var clock = Stopwatch.StartNew();
        var seen = new List<(long, long, bool)>();
        for (var render = 0; render < 3; render++)
        {
            renderer.Render(points);
            seen.Add((backend.Tick.Number, backend.Tick.BytesThisTick, renderer.Capped));
        }

        Assert.True(clock.Elapsed < Deadline, $"The renders took {clock.Elapsed}.");
        var pages = 3 * (long)PointPages.PagePoints * PointPages.PointBytes;
        Assert.Equal([(1L, pages, false), (2L, 0L, false), (3L, 0L, false)], seen);
    }

    /// <summary>
    /// Marks M1, M2, M1 start a tick each (design §8.4 "同じ印が続くとき"): a mark is compared with the current tick's only.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of a line on a null backend.
    ///
    /// Steps:
    /// - Draw with M1, M2, then M1.
    ///
    /// Expected:
    /// - Ticks 1, 2, 3, and frames 1, 2, 3.
    /// </remarks>
    [Fact]
    public void Mark_M1M2M1_StartATickEach()
    {
        var backend = new NullBackend();
        using var engine = Engine(backend, Line());
        var (m1, m2) = (Mark(), Mark());
        var seen = new List<(long, long)>();
        foreach (var mark in new[] { m1, m2, m1 })
        {
            engine.RenderFrame(mark);
            seen.Add((backend.Tick.Number, backend.Images.Frame));
        }

        Assert.Equal([(1L, 1L), (2L, 2L), (3L, 3L)], seen);
    }

    /// <summary>
    /// An engine disposed in the middle of a tick leaves the tick as it was: the other engines with its mark join it (design
    /// §8.4 "途中の破棄").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B of a line on one null backend.
    ///
    /// Steps:
    /// - Draw A with mark S1; dispose A; draw B with S1.
    ///
    /// Expected:
    /// - B draws in tick 1 and frame 1, and records.
    /// </remarks>
    [Fact]
    public void Dispose_InTheMiddleOfATick_TheOtherEnginesJoinIt()
    {
        var backend = new NullBackend();
        var a = Engine(backend, Line());
        using var b = Engine(backend, Line());
        var s1 = Mark();
        a.RenderFrame(s1);
        a.Dispose();
        b.RenderFrame(s1);
        Assert.Equal((1L, 1L, 1, false), (backend.Tick.Number, backend.Images.Frame, b.Plan!.Recordings, b.LastFrameSkipped));
    }

    /// <summary>
    /// A figure is one plan's frame, which its plots do not open again (design §8.4 "計画のフレーム"): an engine of a figure
    /// and an engine of a plot with one mark draw in one frame of the cache, and no plan's frame is left open.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engine A of a figure of two lines side by side on 1,280 × 360, and engine B of a line, on one null backend.
    ///
    /// Steps:
    /// - Draw A and B with mark S1; draw A and B with S2.
    ///
    /// Expected:
    /// - Both of A's plots record in each frame; the frames are 1 then 2; no plan's frame is open after each draw.
    /// </remarks>
    [Fact]
    public void PlanFrame_FiguresPlots_OpenNoneOfTheirOwn()
    {
        var backend = new NullBackend();
        using var a = new PlotEngine(backend, 1280, 360, 1, _pool);
        a.SetFigure(Figure.HConcat(Line(), Line()));
        using var b = Engine(backend, Line());
        var frames = new List<long>();
        foreach (var mark in new[] { Mark(), Mark() })
        {
            a.RenderFrame(mark);
            Assert.False(backend.Tick.PlanFrameOpen);
            b.RenderFrame(mark);
            Assert.False(backend.Tick.PlanFrameOpen);
            frames.Add(backend.Images.Frame);
        }

        Assert.Equal([1L, 2L], frames);
        Assert.Equal((2, 2), (a.Figure!.Plans[0].Recordings, a.Figure.Plans[1].Recordings));
    }

    /// <summary>
    /// A Render that throws in its scan closes its plan's frame (design §8.4 "計画のフレーム": the scope closes on the way
    /// out), so that another plan of the backend draws after it.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engine A of a line whose y scale is a user's <see cref="IScale"/> that throws once its spec is set, and engine B of
    ///   a line, on one null backend.
    ///
    /// Steps:
    /// - Draw A with mark S1; draw B with S1.
    ///
    /// Expected:
    /// - A throws the scale's exception; no plan's frame is open after it; B draws and records.
    /// </remarks>
    [Fact]
    public void PlanFrame_RenderThatThrowsInTheScan_IsClosed()
    {
        var backend = new NullBackend();
        var failure = new InvalidOperationException("The test's scale throws.");
        var throwing = new Throwing(failure);
        using var a = Engine(backend, Line() with { ScaleY = Scale.Transform(throwing).WithDomain(-2, 2) });
        using var b = Engine(backend, Line());
        var s1 = Mark();
        throwing.Armed = true;
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => a.RenderFrame(s1)));
        Assert.False(backend.Tick.PlanFrameOpen);
        b.RenderFrame(s1);
        Assert.Equal((1, false), (b.Plan!.Recordings, b.LastFrameSkipped));
    }

    /// <summary>
    /// A user's <see cref="IScale"/> that draws another engine of the same backend in its scan gets an
    /// <see cref="InvalidOperationException"/> from the inner frame, in every build (design §8.4 "再入", Issue #671): the outer
    /// plan, which the scale goes on with, chooses and records as with no inner call. An engine of another backend draws.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An inner engine of a line, on the outer engine's backend or on another. The outer engine of a line whose y scale
    ///   is a user's identity scale that, at its first call once the specs are set, draws the inner engine and keeps what it
    ///   throws. A reference engine of the same line and the same scale with no inner call, on a backend of its own. The
    ///   outer engine and the reference wait for their indexes.
    ///
    /// Steps:
    /// - Draw the outer engine and the reference.
    ///
    /// Expected:
    /// - On the same backend: the inner frame threw <see cref="InvalidOperationException"/>, and the inner engine drew
    ///   nothing. On another: nothing was thrown, and the inner engine drew. Either way the outer list's segments are the
    ///   reference's, the outer engine recorded once, and no plan's frame is open.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reentry_IScaleDrawsAnEngineOfTheBackend_TheInnerFrameThrows(bool sameBackend)
    {
        var backend = new NullBackend();
        using var inner = Engine(sameBackend ? backend : new NullBackend(), Line());
        var scale = new Reentering(inner);
        using var outer = Engine(backend, Line() with { ScaleY = Scale.Transform(scale).WithDomain(-2, 2) });
        using var reference = Engine(new NullBackend(), Line() with { ScaleY = Scale.Transform(new Reentering(null)).WithDomain(-2, 2) });

        // Both frames wait for the indexes: a frame that does not may learn the x domain before every chunk's statistics,
        // and draw other ticks than the reference's.
        (outer.WaitsForIndexes, reference.WaitsForIndexes) = (true, true);
        scale.Armed = true;
        outer.RenderFrame();
        reference.RenderFrame();

        Assert.Equal(sameBackend, scale.Caught is InvalidOperationException);
        Assert.Equal(sameBackend ? 0 : 1, inner.Plan!.Recordings);
        Assert.Equal(reference.Plan!.List.Segments.ToArray(), outer.Plan!.List.Segments.ToArray());
        Assert.Equal(1, outer.Plan.Recordings);
        Assert.False(backend.Tick.PlanFrameOpen);
    }

    /// <summary>
    /// An engine with no mark that is already in the tick, drawn from inside another engine's frame by a user's
    /// <see cref="IScale"/>, throws before it enters the tick (design §8.4 "再入"): the open frame's tick, its choice, and its
    /// upload count stay as they were. Before the check came first, the entry started a new tick under the open frame.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - On one null backend: engine B of a line, drawn first in the tick with no mark; 1,234 bytes counted as staged in
    ///   the tick. Engine A of a line whose y scale is a user's identity scale that, at its first call once the specs are
    ///   set, reads the tick, draws B with no mark, keeps what it throws, and reads the tick again.
    ///
    /// Steps:
    /// - Draw A with no mark: it joins B's tick.
    ///
    /// Expected:
    /// - B's frame threw <see cref="InvalidOperationException"/> and recorded nothing. Inside A's frame, the tick's number,
    ///   its upload count of 1,234, and the cache's frame are the same after the throw as before it. A recorded once, and
    ///   no plan's frame is open.
    /// </remarks>
    [Fact]
    public void Reentry_NoMarkEngineAlreadyInTheTick_ThrowsBeforeItEnters()
    {
        var backend = new NullBackend();
        using var b = Engine(backend, Line());
        var scale = new Reentering(b, backend);
        using var a = Engine(backend, Line() with { ScaleY = Scale.Transform(scale).WithDomain(-2, 2) });
        b.RenderFrame();
        backend.Images.Count(1234);
        var recordings = b.Plan!.Recordings;
        scale.Armed = true;
        a.RenderFrame();

        Assert.IsType<InvalidOperationException>(scale.Caught);
        Assert.Equal(recordings, b.Plan.Recordings);
        Assert.Equal(scale.Before, scale.After);
        Assert.Equal(1234, scale.Before.Bytes);
        Assert.Equal((1, false), (a.Plan!.Recordings, backend.Tick.PlanFrameOpen));
    }

    /// <summary>
    /// A user's <see cref="IScale"/> that draws its own engine in the engine's scan gets an
    /// <see cref="InvalidOperationException"/> from the inner frame (design §8.4 "再入", PR #737's review, the owner's
    /// decision of 2026-12-05): the inner call changes nothing of the open frame, its tick, or its recording.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - On one null backend, engine A of a line whose y scale is a user's identity scale that, at its first call once the
    ///   spec is set, reads the tick, draws A with no mark, keeps what it throws, and reads the tick again; 1,234 bytes
    ///   counted as staged in the tick, after A's first frame.
    ///
    /// Steps:
    /// - Move A's view, so that its next frame records; draw A with no mark.
    ///
    /// Expected:
    /// - The inner frame threw <see cref="InvalidOperationException"/>. Inside the outer frame, the tick's number, its upload
    ///   count, and the cache's frame are the same after the throw as before it. A's frame recorded once; no plan's frame
    ///   is open after.
    /// </remarks>
    [Fact]
    public void Reentry_IScaleDrawsItsOwnEngine_ThrowsAndChangesNothing()
    {
        var backend = new NullBackend();
        var scale = new Reentering(null, backend);
        using var a = Engine(backend, Line() with { ScaleY = Scale.Transform(scale).WithDomain(-2, 2) });
        a.RenderFrame();
        backend.Images.Count(1234);
        var recordings = a.Plan!.Recordings;
        a.Views.SetView(new PanelId(0, 0), new PanelView2D(ViewRange.FromValues(1, 998), ViewRange.FromValues(-2, 2)));
        (scale.Inner, scale.Armed) = (a, true);
        a.RenderFrame();

        _ = Assert.IsType<InvalidOperationException>(scale.Caught);
        Assert.Equal(scale.Before, scale.After);
        Assert.Equal(recordings + 1, a.Plan.Recordings);
        Assert.False(backend.Tick.PlanFrameOpen);
    }

    /// <summary>
    /// A new time scale makes both engines of the backend record again at their next frames, not copy the plots they kept
    /// for the frames of the mouse alone; the same value again does not; setting it asks neither for a frame (design §8.4
    /// "倍率").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two engine fixtures of a line on one null backend, each hovered at the middle and drawn, so that each keeps its
    ///   plot under the hover; their frame requests counted from then.
    ///
    /// Steps:
    /// - Move each pointer a pixel and draw each: frames of the mouse alone. Set the backend tick's scale to 2; move each
    ///   pointer and draw each. Set 2 again; move each pointer and draw each.
    ///
    /// Expected:
    /// - The frames of the mouse alone copy the kept plots and record nothing. After 2: both record once more. After 2
    ///   again: both copy again and record nothing. No set asked for a frame.
    /// </remarks>
    [Fact]
    public void TimeScale_New_RecordsBothEnginesAgainAndAsksForNoFrame()
    {
        var backend = new NullBackend();
        using var a = new EngineFixture(backend: backend);
        using var b = new EngineFixture(backend: backend);
        var fixtures = new[] { a, b };
        var x = 0f;
        int[] Hover()
        {
            x++;
            foreach (var f in fixtures)
            {
                f.Engine.OnPointer(f.Pointer(PointerEventKind.Move, f.Middle + new Vector2(x, 0)));
                f.Engine.RenderFrame();
            }

            return [a.Engine.Plan!.Recordings, b.Engine.Plan!.Recordings, backend.CopiesInFrame];
        }

        _ = Hover();
        var recordings = Hover();
        Assert.Equal(1, recordings[2]);
        var requests = a.Requests + b.Requests;

        backend.Tick.GpuTimeScale = 2;
        var requested = a.Requests + b.Requests - requests;
        var scaled = Hover();
        requests = a.Requests + b.Requests;
        backend.Tick.GpuTimeScale = 2;
        requested += a.Requests + b.Requests - requests;
        var same = Hover();

        Assert.Equal([recordings[0] + 1, recordings[1] + 1], scaled[..2]);
        Assert.Equal([scaled[0], scaled[1], 1], same);
        Assert.Equal(0, requested);
    }

    /// <summary>
    /// The tick's upload count starts at 0 when a tick starts and a send does not take it back (design §8.4 "1 tick の送り").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A residency cache of its own.
    ///
    /// Steps:
    /// - Enter a tick with mark S1; count 1,000 bytes; send; enter with S1 again; enter with S2.
    ///
    /// Expected:
    /// - 1,000 bytes after the send and after S1 again; 0 after S2.
    /// </remarks>
    [Fact]
    public void Upload_StartsAt0WithATick_NotWithASend()
    {
        var cache = new ResidencyCache();
        var tick = 0L;
        var s1 = Mark();
        cache.Tick.Enter(ref tick, s1);
        cache.Count(1000);
        cache.Sent();
        var sent = cache.BytesThisTick;
        cache.Tick.Enter(ref tick, s1);
        var again = cache.BytesThisTick;
        cache.Tick.Enter(ref tick, Mark());
        Assert.Equal((1000L, 1000L, 0L), (sent, again, cache.BytesThisTick));
    }

    /// <summary>
    /// The tick's entry with a mark, a plan's frame that opens and closes, the choice's read, and the time scale's read
    /// allocate nothing once warm, for one engine and two of one backend (design §8.4, invariant 3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - One engine, or two, of a line on one null backend whose frames wait for the indexes; the first engine's view moves
    ///   between two whole views each tick, so that it records.
    ///
    /// Steps:
    /// - 20 ticks of new marks: move the view; draw each engine with the tick's mark; draw each again with the same mark (a
    ///   stage). Warm up twice, collect, and count one run.
    ///
    /// Expected:
    /// - 0 bytes.
    /// </remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Ticks_WithMarksAndStages_AllocateNothing(int engines)
    {
        var backend = new NullBackend();
        var all = new PlotEngine[engines];
        PanelView2D[] views =
        [
            new(ViewRange.FromValues(0, 999), ViewRange.FromValues(-2, 2)),
            new(ViewRange.FromValues(1, 998), ViewRange.FromValues(-2, 2)),
        ];
        for (var k = 0; k < engines; k++)
        {
            all[k] = Engine(backend, Line());
            all[k].WaitsForIndexes = true;
            all[k].RenderFrame(Mark());
        }

        var turn = 0;
        try
        {
            PerformanceAssert.DoesNotAllocate(
                () =>
                {
                    for (var tick = 0; tick < 20; tick++)
                    {
                        all[0].Views.SetView(new PanelId(0, 0), views[turn++ % 2]);
                        var mark = Mark();
                        foreach (var engine in all)
                        {
                            engine.RenderFrame(mark);
                            engine.RenderFrame(mark);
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
    }

    /// <summary>Returns a new mark of a host's tick: 1, 2, 3, ... ticks of time, compared for equality only.</summary>
    private TimeSpan Mark() => TimeSpan.FromTicks(++_marks);

    private PlotEngine Engine(NullBackend backend, PlotSpec spec)
    {
        var engine = new PlotEngine(backend, 640, 360, 1, _pool);
        engine.SetPlot(spec);
        return engine;
    }

    /// <summary>Returns a plot of a line of 1,000 points, y = sin(i / 100).</summary>
    private PlotSpec Line()
    {
        var x = Column.Wrap(Enumerable.Range(0, 1000).Select(i => (double)i).ToArray());
        var y = Column.Wrap(Enumerable.Range(0, 1000).Select(i => Math.Sin(i * 0.01)).ToArray());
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
        var random = new Random(722);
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

    /// <summary>A user's identity scale that throws once armed: the spec checks before it is.</summary>
    private sealed class Throwing(Exception failure) : IScale
    {
        public bool Armed { get; set; }

        public void Forward(ReadOnlySpan<double> values, Span<double> destination)
        {
            if (Armed)
            {
                throw failure;
            }

            values.CopyTo(destination);
        }

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination) => values.CopyTo(destination);
    }

    /// <summary>
    /// A user's identity scale that draws an engine at its first call once armed (the spec checks before it is), keeps what
    /// the frame throws, and, with a backend, reads its tick before and after the call.
    /// </summary>
    private sealed class Reentering(PlotEngine? inner, NullBackend? backend = null) : IScale
    {
        private bool _drawn;

        /// <summary>Gets or sets the engine drawn at the first call: the scale's own engine too.</summary>
        public PlotEngine? Inner { get; set; } = inner;

        public bool Armed { get; set; }

        public Exception? Caught { get; private set; }

        /// <summary>Gets the tick's number, its upload count, and the cache's frame before the inner call.</summary>
        public (long Number, long Bytes, long Frame) Before { get; private set; }

        /// <summary>Gets the same after the inner call.</summary>
        public (long Number, long Bytes, long Frame) After { get; private set; }

        public void Forward(ReadOnlySpan<double> values, Span<double> destination)
        {
            if (Armed && !_drawn && Inner is { } engine)
            {
                _drawn = true;
                Before = Read();
                try
                {
                    engine.RenderFrame();
                }
                catch (InvalidOperationException e)
                {
                    Caught = e;
                }

                After = Read();
            }

            values.CopyTo(destination);
        }

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination) => values.CopyTo(destination);

        private (long Number, long Bytes, long Frame) Read() =>
            backend is null ? default : (backend.Tick.Number, backend.Tick.BytesThisTick, backend.Images.Frame);
    }
}
