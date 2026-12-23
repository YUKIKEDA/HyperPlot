using System.Diagnostics;
using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The ratio that follows the GPU's clock (design §5.5.2 "クロックを追う比", §8.4 "クロックを追う比", §10 R3b5 row, Issue
/// #759): the frames it is taken from, the ring that pairs a frame's estimate with its time, the rise to the lesser of two
/// fed frames, the decay, where it is multiplied, the users that grow it, the trials of a layer that went back to raw points,
/// the reason a layer became a density, and the values.
/// </summary>
/// <remarks>
/// The tick's own steps are driven on a residency cache's tick, its posts made as a plan's choice makes them. The engines and
/// the renderers draw on a null backend that pairs each outermost frame it closes and delivers the GPU times a test gives
/// (<see cref="NullBackend.Deliver"/>); the tick reads a fake clock (<see cref="ManualTime"/>) that moves only when told. A
/// layer is 300,000 seeded uniform points over [0, 100]² of its own pair of columns, drawn on 640 × 360 without guides; its
/// markers are sized from a frame at 1 DIP so that it predicts the time a test asks. A frame "fed a ratio r" is a frame with
/// a mark whose GPU time delivered is r times its estimate. The waits that draw until a state comes end at
/// <see cref="Deadline"/>, 60 s: a watchdog far above the time they take. The way back by the count at the threshold reads
/// the choice's steps on layers set as a full scan leaves them (<see cref="DensitySwitch.SetSums"/>), as the sums' tests do.
/// </remarks>
[Collection(nameof(SharedCacheTests))]
public sealed class ClockRatioTests : IDisposable
{
    private const int Count = 300_000;

    // The estimate of the frames the tick's own tests close, in ms: 1.56 ms and terms of 6.44 ms add to exactly 8.
    private const double Estimate = 8;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private static readonly PanelId Panel = new(0, 0);

    private readonly PlotWorkerPool _pool = new(3);
    private readonly List<IDisposable> _columns = [];
    private readonly ManualTime _clock = new();
    private long _marks;
    private long _frames;

    public void Dispose()
    {
        _pool.Dispose();
        foreach (var column in _columns)
        {
            column.Dispose();
        }
    }

    /// <summary>
    /// The tick's values are the design's (design §5.5.2 "値", Issue #759 decision 27): a floor of 4 ms, h of 1 s, a trial
    /// of 1.5 s, a cap of the wait of 8 s, and a pair's width of 1.5 s. A frame of 3.9 ms gives no ratio and one of 4 ms
    /// does; a ratio of 2 is 1 after 1 s; the ratio is internal and readable.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache's tick on the fake clock, its user entered with a mark.
    ///
    /// Steps:
    /// - Read the values. Close a frame whose estimate is 3.9 ms, then one of 4 ms. Set the ratio to 2 and move the clock 1 s.
    ///
    /// Expected:
    /// - 4 ms, 1 s, 1.5 s, 8 s, 1.5 s. The ring holds no pair after the 3.9 ms frame and one after the 4 ms frame. The ratio
    ///   reads 2, then exactly 1.
    /// </remarks>
    [Fact]
    public void Values_AreTheDesigns()
    {
        var tick = Tick();
        Assert.Equal(
            (4.0, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(1.5)),
            (tick.ClockFloor, tick.ClockHalving, tick.TrialTime, tick.WaitCap, tick.PairWidth)
        );

        var plan = new ResidencyCache.SharingPlan(1);
        Close(tick, plan, 3.9 - PredictedTime.Fixed);
        Assert.Equal(0, tick.PairsHeld);
        Close(tick, plan, 4 - PredictedTime.Fixed);
        Assert.Equal(1, tick.PairsHeld);

        tick.SetRatio(2);
        Assert.Equal(2, tick.ClockRatio);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, tick.ClockRatio);
    }

    /// <summary>
    /// The ratio decays as the ratio itself halves (design §5.5.2 "上げ下げ", Issue #759 decision 20), with no frame that
    /// gives a ratio: from 4, h later it is 2, not the 2.5 of halving the ratio less 1, 2h later exactly 1, and it stays 1.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache's tick on the fake clock, its user entered with a mark; two fed frames of exactly 4 raise it to 4.
    ///
    /// Steps:
    /// - Move the clock h, h, and 10 h, reading the ratio after each.
    ///
    /// Expected:
    /// - 4, then 2, 1, and 1.
    /// </remarks>
    [Fact]
    public void Decay_HalvesTheRatioItselfAndStopsAtOne()
    {
        var tick = Tick();
        var plan = new ResidencyCache.SharingPlan(1);
        Fed(tick, plan, 4);
        Fed(tick, plan, 4);
        var seen = new List<double> { tick.ClockRatio };
        foreach (var halvings in new[] { 1, 1, 10 })
        {
            _clock.Advance(halvings * tick.ClockHalving);
            seen.Add(tick.ClockRatio);
        }

        Assert.Equal([4.0, 2, 1, 1], seen);
    }

    /// <summary>
    /// One frame's jump does not raise the ratio, two fed frames in a row raise it to the lesser, and a lesser under the
    /// ratio now leaves it (design §5.5.2 "2 フレームの小さいほうで上げる", Issue #759 decision 25).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache's tick on the fake clock, which does not move, its user entered with a mark.
    ///
    /// Steps:
    /// - Feed frames of 1, 3, 1; then 3 and 2.5; then 2 and 2.
    ///
    /// Expected:
    /// - The ratio stays 1 through 1, 3, 1. After 3 it is 1, after 2.5 it is 2.5. Through 2 and 2 it stays 2.5.
    /// </remarks>
    [Fact]
    public void Rise_TheLesserOfTwoFedFrames()
    {
        var tick = Tick();
        var plan = new ResidencyCache.SharingPlan(1);
        var seen = new List<double>();
        foreach (var ratio in new[] { 1, 3, 1, 3, 2.5, 2, 2 })
        {
            Fed(tick, plan, ratio);
            seen.Add(tick.ClockRatio);
        }

        Assert.Equal([1.0, 1, 1, 1, 2.5, 2.5, 2.5], seen);
    }

    /// <summary>
    /// The ratio of a fed frame is its GPU time over its estimate (design §5.5.2 "比を取るフレーム", "環"): a time that comes
    /// frames later pairs with the same frame's estimate, two times of one read are both fed, and the pairs older than a time
    /// that comes go.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache's tick, its user entered with a mark.
    ///
    /// Steps:
    /// - Close frames 1, 2, 3, and 4 of estimates 8, 16, 32, and 64 ms. Give frame 2 a time of 48 ms and frame 3 one of
    ///   32 ms one after the other, as one read would. Give frame 1 a time; give frame 4 a time.
    ///
    /// Expected:
    /// - The two fed ratios are 3 and 1, and the ring holds frame 4's pair alone: frame 1's went when frame 2's time came.
    ///   Frame 1's time feeds nothing; frame 4's is fed.
    /// </remarks>
    [Fact]
    public void Ring_PairsATimeWithItsFramesEstimate()
    {
        var tick = Tick();
        var plan = new ResidencyCache.SharingPlan(1);
        foreach (var (frame, estimate) in new[] { (1L, 8.0), (2L, 16.0), (3L, 32.0), (4L, 64.0) })
        {
            tick.Post(plan, estimate - PredictedTime.Fixed, raw: true, trial: false);
            tick.Pair(frame);
        }

        Assert.Equal(4, tick.PairsHeld);
        tick.Timed(new GpuFrameTime(2, TimeSpan.FromMilliseconds(48)));
        tick.Timed(new GpuFrameTime(3, TimeSpan.FromMilliseconds(32)));
        Assert.Equal((3.0, 1.0, 1), (tick.EarlierFed, tick.LastFed, tick.PairsHeld));

        tick.Timed(new GpuFrameTime(1, TimeSpan.FromMilliseconds(80)));
        Assert.Equal((3.0, 1.0), (tick.EarlierFed, tick.LastFed));
        tick.Timed(new GpuFrameTime(4, TimeSpan.FromMilliseconds(64)));
        Assert.Equal((1.0, 1.0, 0), (tick.EarlierFed, tick.LastFed, tick.PairsHeld));
    }

    /// <summary>
    /// The ring holds 128 pairs at most and allocates nothing when 129 frames go with no time: the oldest goes (design §5.5.2
    /// "環", invariant 3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache's tick, its user entered with a mark; a frame closed and timed to warm it.
    ///
    /// Steps:
    /// - Close 129 frames that give a ratio, once to warm, then measuring the allocation; give the frame before the oldest of
    ///   the last 128 a time, then the oldest.
    ///
    /// Expected:
    /// - 0 bytes; the ring holds 128 pairs. The time of the frame before them feeds nothing; the oldest's is fed.
    /// </remarks>
    [Fact]
    public void Ring_129FramesWithNoTime_HoldsTheLast128AndAllocatesNothing()
    {
        var tick = Tick();
        var plan = new ResidencyCache.SharingPlan(1);
        Fed(tick, plan, 1);
        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var i = 0; i < FrameTick.Pairs + 1; i++)
            {
                Close(tick, plan, Estimate - PredictedTime.Fixed);
            }
        });

        Assert.Equal(FrameTick.Pairs, tick.PairsHeld);
        var oldest = _frames - FrameTick.Pairs + 1;
        tick.Timed(new GpuFrameTime(oldest - 1, TimeSpan.FromMilliseconds(5 * Estimate)));
        Assert.Equal(1, tick.LastFed);
        tick.Timed(new GpuFrameTime(oldest, TimeSpan.FromMilliseconds(3 * Estimate)));
        Assert.Equal(3, tick.LastFed);
    }

    /// <summary>
    /// The frames the ratio is not fed from do not break the pair of the fed frames around them (design §5.5.2 "2 フレームの小
    /// さいほうで上げる"): a frame under the floor, a frame with a layer on a trial, and a frame with no Auto layer on raw
    /// points.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache's tick on the fake clock, which does not move, its user entered with a mark.
    ///
    /// Steps:
    /// - Feed a frame of 3; close a frame of 3.9 ms, one posted on a trial, and one posted with no raw Auto layer, each timed
    ///   at 5 times its estimate; feed a frame of 2.5.
    ///
    /// Expected:
    /// - None of the three is held or fed; the ratio is 2.5.
    /// </remarks>
    [Fact]
    public void Rise_FramesNotFed_DoNotBreakThePair()
    {
        var tick = Tick();
        var plan = new ResidencyCache.SharingPlan(1);
        Fed(tick, plan, 3);
        foreach (var (terms, raw, trial) in new[] { (3.9 - PredictedTime.Fixed, true, false), (8.0, true, true), (8.0, false, false) })
        {
            Close(tick, plan, terms, raw, trial);
            Assert.Equal(0, tick.PairsHeld);
            tick.Timed(new GpuFrameTime(_frames, TimeSpan.FromMilliseconds(5 * (PredictedTime.Fixed + terms))));
        }

        Assert.Equal(3, tick.LastFed, 1e-9);
        Fed(tick, plan, 2.5);
        Assert.Equal(2.5, tick.ClockRatio, 1e-9);
    }

    /// <summary>
    /// Two fed frames pair only when the later came at most the pair's width after the earlier (design §5.5.2 "2 フレームの小
    /// さいほうで上げる", Issue #759 decisions 29 and 31): more than 1.5 s apart, the earlier goes and the next frame pairs;
    /// exactly 1.5 s apart, they pair. The width is set apart from the trial's time.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Caches' ticks on the fake clock, their users entered with a mark.
    ///
    /// Steps:
    /// - Feed 3; move 1.5 s and 1 tick; feed 3; feed 3. On another tick: feed 3, move exactly 1.5 s, feed 3. On a third, set
    ///   the width alone to 0.5 s: feed 3, move 0.6 s, feed 3.
    ///
    /// Expected:
    /// - The first: 1 after the second frame, whose earlier went (one fed ratio counts), 3 after the third. The second: 3.
    ///   The third: the trial's time stays 1.5 s and the ratio 1.
    /// </remarks>
    [Fact]
    public void Rise_PairWidth_DropsTheEarlierFrameOnlyPastIt()
    {
        var tick = Tick();
        var plan = new ResidencyCache.SharingPlan(1);
        Fed(tick, plan, 3);
        _clock.Advance(tick.PairWidth + TimeSpan.FromTicks(1));
        Fed(tick, plan, 3);
        Assert.Equal((1.0, double.NaN), (tick.ClockRatio, tick.EarlierFed));
        Fed(tick, plan, 3);
        Assert.Equal(3, tick.ClockRatio, 1e-9);

        var exact = Tick();
        plan = new ResidencyCache.SharingPlan(2);
        Fed(exact, plan, 3);
        _clock.Advance(exact.PairWidth);
        Fed(exact, plan, 3);
        Assert.Equal(3, exact.ClockRatio, 1e-9);

        var narrow = Tick();
        narrow.PairWidth = TimeSpan.FromSeconds(0.5);
        plan = new ResidencyCache.SharingPlan(3);
        Fed(narrow, plan, 3);
        _clock.Advance(TimeSpan.FromSeconds(0.6));
        Fed(narrow, plan, 3);
        Assert.Equal((TimeSpan.FromSeconds(1.5), 1.0), (narrow.TrialTime, narrow.ClockRatio));
    }

    /// <summary>
    /// A device loss empties the ring, the posts of the open frame, the two fed ratios, and the flag of a trial that ran out,
    /// and leaves the ratio (design §5.5.2 "環", "2 フレームの小さいほうで上げる", Issue #759 decision 37): with one fed frame
    /// again, a frame of 3 does not raise it; the next does.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A null backend on the fake clock, its user entered with a mark; two fed frames of 2 raise the ratio to 2; a frame
    ///   closed and not timed; a post in the open frame; a trial marked as ended.
    ///
    /// Steps:
    /// - Lose the device (the cache's reset). Close the frame posted before; feed 3; feed 3.
    ///
    /// Expected:
    /// - After the loss: no pair, no fed ratio, no flag, and the ratio 2. The frame posted before the loss is not held. After
    ///   the first 3, the ratio is 2; after the second, 3.
    /// </remarks>
    [Fact]
    public void Loss_EmptiesTheRingTheFedRatiosAndTheFlag_KeepsTheRatio()
    {
        var backend = Backend();
        var tick = backend.Tick;
        var user = 0L;
        tick.Enter(ref user, Mark());
        var plan = new ResidencyCache.SharingPlan(1);
        Fed(tick, plan, 2);
        Fed(tick, plan, 2);
        Close(tick, plan, 8);
        tick.Post(plan, 8, raw: true, trial: false);
        tick.EndTrial();

        backend.Images.Reset();
        Assert.Equal((0, double.NaN, false), (tick.PairsHeld, tick.LastFed, tick.TrialEnded));
        Assert.Equal(2, tick.ClockRatio, 1e-9);
        tick.Pair(++_frames);
        Assert.Equal(0, tick.PairsHeld);

        Fed(tick, plan, 3);
        Assert.Equal(2, tick.ClockRatio, 1e-9);
        Fed(tick, plan, 3);
        Assert.Equal(3, tick.ClockRatio, 1e-9);
    }

    /// <summary>
    /// The first fed frame raises nothing alone (design §5.5.2 "2 フレームの小さいほうで上げる"): at the start a frame of 3 leaves
    /// the ratio 1.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A cache's tick on the fake clock, its user entered with a mark; nothing fed.
    ///
    /// Steps:
    /// - Feed 3.
    ///
    /// Expected:
    /// - One fed ratio of 3, none before it; the ratio 1.
    /// </remarks>
    [Fact]
    public void Rise_OneFedFrameAtTheStart_DoesNotRaise()
    {
        var tick = Tick();
        Fed(tick, new ResidencyCache.SharingPlan(1), 3);
        Assert.Equal((1.0, double.NaN), (tick.ClockRatio, tick.EarlierFed));
        Assert.Equal(3, tick.LastFed, 1e-9);
    }

    /// <summary>
    /// A plan's estimate pairs with the number of the outermost frame that closes, posted before the frame opened too, and
    /// not with an inner frame's (design §5.5.2 "環", Issue #759 decision 12).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A null backend, its user entered with a mark.
    ///
    /// Steps:
    /// - Post a plan's estimate of 10 ms; open an outer frame and an inner one, close the inner one, then the outer one; give
    ///   the outer frame a time of 30 ms.
    ///
    /// Expected:
    /// - No pair while the outer frame is open; one after it closes; the fed ratio 3.
    /// </remarks>
    [Fact]
    public void Ring_PairsAtTheOutermostClose_PostedBeforeItOpened()
    {
        var backend = Backend();
        var user = 0L;
        backend.Tick.Enter(ref user, Mark());
        backend.Tick.Post(new ResidencyCache.SharingPlan(1), 10 - PredictedTime.Fixed, raw: true, trial: false);
        using (backend.BeginFrame())
        {
            using (backend.BeginFrame()) { }

            Assert.Equal(0, backend.Tick.PairsHeld);
        }

        Assert.Equal(1, backend.Tick.PairsHeld);
        backend.Deliver(backend.OuterFrame, 30);
        Assert.Equal(3, backend.Tick.LastFed, 1e-9);
    }

    /// <summary>
    /// A frame's ratio is its GPU time over its estimate: the fixed term 1.56 ms and the terms of the Auto layer on raw
    /// points, with neither the user's scale nor the ratio (design §5.5.2 "比を取るフレーム", Issue #759 decision 6).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of one Auto layer on a null backend, settled, sized to 6 ms; the user's scale 2.
    ///
    /// Steps:
    /// - Draw a frame with a mark; give it 9 ms.
    ///
    /// Expected:
    /// - The layer draws raw points at 12 ms; the fed ratio is 9 over 1.56 plus the layer's terms, and the ring holds no pair.
    /// </remarks>
    [Fact]
    public void Frame_RatioIsTheTimeOverTheEstimateWithNoScale()
    {
        var backend = Backend();
        var table = Table(Count);
        using var engine = Engine(backend, Spec(table, Auto(table, 0, 1)));
        Settle(backend, engine);
        engine.SetPlot(Spec(table, Auto(table, 0, SizeFor(engine, 6))));
        backend.Tick.GpuTimeScale = 2;
        Draw(backend, engine);
        backend.Deliver(backend.OuterFrame, 9);

        Assert.Equal((false, 12), (Layer(engine).DrewDensity, Math.Round(Layer(engine).Switch.LastTime, 4)));
        Assert.Equal(9 / (PredictedTime.Fixed + Layer(engine).Switch.Terms), backend.Tick.LastFed);
        Assert.Equal(0, backend.Tick.PairsHeld);
    }

    /// <summary>
    /// The estimate of a frame whose Auto layer clamps both axes takes the terms of the piles at the view's corners and edges
    /// too (design §5.5.2 "比を取るフレーム", "端の山", §10 R3b3 row).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of one Auto layer on a null backend whose view is [30, 60]² with both axes clamping, settled at 1 DIP,
    ///   then sized to 6 ms with its piles.
    ///
    /// Steps:
    /// - Draw a frame with a mark; give it 9 ms.
    ///
    /// Expected:
    /// - The layer draws raw points at 6 ms with piles at the corners and edges; the fed ratio is 9 over 1.56 plus the
    ///   layer's terms, which are more than the terms of its view's points alone.
    /// </remarks>
    [Fact]
    public void Frame_ClampingLayer_EstimateTakesThePiles()
    {
        var backend = Backend();
        var table = Table(Count);
        PlotSpec Clamped(float size) =>
            Spec(table, Auto(table, 0, size)) with
            {
                ScaleX = Scale.Linear().WithDomain(30, 60) with { Clamp = true },
                ScaleY = Scale.Linear().WithDomain(30, 60) with { Clamp = true },
            };

        using var engine = Engine(backend, Clamped(1));
        Settle(backend, engine);
        var choice = Layer(engine).Switch;
        var (count, (inView, corner, edge), bin) = (choice.LastCount, choice.LastCounts, choice.LastLargestBin);
        var unit = PredictedTime.PointsUnit;
        var rest = 6 - PredictedTime.Fixed - (PredictedTime.PerPoints * count / unit) - (PredictedTime.Corner * corner / unit);
        var perArea = (PredictedTime.Overlap * inView / unit * Math.Pow(bin, PredictedTime.Exponent)) + (PredictedTime.Edge * edge / unit);
        var size = (float)Math.Sqrt(rest / perArea * 4 / Math.PI);
        engine.SetPlot(Clamped(size));
        Draw(backend, engine);
        backend.Deliver(backend.OuterFrame, 9);

        choice = Layer(engine).Switch;
        Assert.True(choice.LastCounts.Corner > 0 && choice.LastCounts.Edge > 0);
        Assert.Equal((false, 6), (Layer(engine).DrewDensity, Math.Round(choice.LastTime, 4)));
        Assert.Equal(9 / (PredictedTime.Fixed + choice.Terms), backend.Tick.LastFed);
        Assert.True(PredictedTime.Terms(choice.LastCounts.InView, choice.LastCounts.InView, 0, 0, size, choice.LastLargestBin) < choice.Terms);
    }

    /// <summary>
    /// No ratio comes from a frame with no layer on raw points or under the floor (design §5.5.2 "比を取るフレーム"): a
    /// Density layer, an Auto layer drawn as a density, and an Auto layer of 3 ms; one of 6 ms gives one. A Points layer
    /// gives one (Issue #806 Decision 5, Frame_PointsOrPolarAlone_GivesARatio).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine on a null backend, settled with an Auto layer at 1 DIP; the ring emptied before each frame by a time of a
    ///   later frame.
    ///
    /// Steps:
    /// - Draw a frame with a mark of each: the layer as Density, as Auto with a threshold of 1, as Auto at 3 ms, as Auto at
    ///   6 ms.
    ///
    /// Expected:
    /// - The ring holds no pair after the first three, and one after the last.
    /// </remarks>
    [Fact]
    public void Frame_NoRawAutoLayerOrUnderTheFloor_GivesNoRatio()
    {
        var backend = Backend();
        var table = Table(Count);
        using var engine = Engine(backend, Spec(table, Auto(table, 0, 1)));
        Settle(backend, engine);
        var (six, three) = (SizeFor(engine, 6), SizeFor(engine, 3));
        var held = new List<int>();
        foreach (
            var layer in new[]
            {
                Auto(table, 0, six) with
                {
                    Draw = PointDraw.Density,
                },
                Auto(table, 0, six) with
                {
                    DensityThreshold = 1,
                },
                Auto(table, 0, three),
                Auto(table, 0, six),
            }
        )
        {
            engine.SetPlot(Spec(table, layer));
            backend.Deliver(backend.OuterFrame + 1_000, 1);
            Draw(backend, engine);
            held.Add(backend.Tick.PairsHeld);
        }

        Assert.Equal([0, 0, 0, 1], held);
    }

    /// <summary>
    /// The estimate takes the terms of the Points and polar layers at the steps they draw, and the tick's sum does not (design
    /// §5.5.2 "比を取るフレーム", Issue #806 Decision 5). A frame of an Auto layer on raw points, a cartesian Points layer, and
    /// a polar layer at time step 1/2 is fed the GPU time over 1.56 ms, the Auto layer's terms, the Points layer's whole
    /// terms, and the polar layer's of half its count and largest bin. A Points layer at step 1/2 needs a budget under its
    /// bytes, under which every Auto layer is a density (design §5.5.2 "`Points` と予算"), so it is drawn with the polar layer
    /// alone: both add their terms of half their counts and largest bins.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engine A of an Auto layer sized to 6 ms and a Points layer at 1 DIP, engine B of a polar layer of 6 DIPs whose load
    ///   is set to n = 1 and ρ = 100 (time step 1), on a null backend of the default budget. Each layer is 300,000 points of
    ///   its own columns, 3,600,000 B.
    /// - Engines C of the Points layer alone and D of the polar layer, on a null backend of a budget of 0.7 of their
    ///   7,200,000 B (f = 0.7, step 1).
    ///
    /// Steps:
    /// - Draw A and B until the layers settle; empty the ring; draw A and B in one outermost frame and give it 9 ms.
    /// - The same with C and D.
    ///
    /// Expected:
    /// - A and B: the Auto layer on raw points, the Points layer at step 0, the polar layer at time step 1. The fed ratio is 9
    ///   over 1.56 + the Auto layer's terms + Terms(n, d, ρ) of the Points layer + Terms(5e6, 6, 50); A's tick's sum is 1.56 +
    ///   the Auto layer's terms alone.
    /// - C and D: both at step 1. The fed ratio is 9 over 1.56 + Terms(n/2, d, ρ/2) of the Points layer + Terms(5e6, 6, 50).
    /// </remarks>
    [Fact]
    public void Frame_PointsAndPolarLayers_AddTheirTermsAtTheirStepsToTheEstimate()
    {
        const long Bytes = (long)Count * PointPages.PointBytes;
        var table = Table(Count, Count, Count);
        var points = Auto(table, 1, 1) with { Draw = PointDraw.Points };

        var backend = Backend();
        using (var a = Engine(backend, Spec(table, Auto(table, 0, 1), points)))
        using (var b = Engine(backend, Polar(table, 2, 6)))
        {
            Settle(backend, a, b, () => Settled(a) && Role(a, 1) == DensitySwitch.Share.Counted);
            a.SetPlot(Spec(table, Auto(table, 0, SizeFor(a, 6)), points));
            Layer(b).Switch.SetLoad(10_000_000, 100);
            Settle(backend, a, b, () => Role(a, 1) == DensitySwitch.Share.Counted && !Layer(a).DrewDensity && Layer(b).Switch.TimeStep == 1);
            var (cartesian, auto) = (Layer(a, 1).Switch, Layer(a).Switch);
            Assert.Equal((0, 1), (cartesian.DrawnStep, Layer(b).Switch.DrawnStep));
            var terms =
                auto.Terms
                + PredictedTime.Terms(cartesian.LastCount, cartesian.LastCount, 0, 0, 1, cartesian.LastLargestBin)
                + PredictedTime.Terms(5_000_000, 5_000_000, 0, 0, 6, 50);
            Assert.Equal(9 / (PredictedTime.Fixed + terms), Fed(backend, a, b), 1e-12);
            Assert.Equal(PredictedTime.Fixed + auto.Terms, a.Plan!.Budget.LastTickTime, 1e-12);
        }

        var tight = Backend(new ResidencyCache((long)(0.7 * 2 * Bytes)));
        using (var c = Engine(tight, Spec(table, points)))
        using (var d = Engine(tight, Polar(table, 2, 6)))
        {
            Settle(tight, c, d, () => Role(c, 0) == DensitySwitch.Share.Counted);
            Layer(d).Switch.SetLoad(10_000_000, 100);
            Settle(tight, c, d, () => Layer(d).Switch.TimeStep == 1);
            var cartesian = Layer(c).Switch;
            Assert.Equal((1, 1, 1), (cartesian.DrawnStep, Layer(d).Switch.Step, Layer(d).Switch.DrawnStep));
            var terms =
                PredictedTime.Terms(cartesian.LastCount / 2.0, cartesian.LastCount / 2.0, 0, 0, 1, cartesian.LastLargestBin / 2)
                + PredictedTime.Terms(5_000_000, 5_000_000, 0, 0, 6, 50);
            Assert.Equal(9 / (PredictedTime.Fixed + terms), Fed(tight, c, d), 1e-12);
        }

        // Draws both engines in one outermost frame until a condition holds and neither is provisional.
        void Settle(NullBackend on, PlotEngine first, PlotEngine second, Func<bool> done) =>
            Until(
                () => done() && Role(second, 0) == DensitySwitch.Share.Counted && !first.IsProvisional && !second.IsProvisional,
                () => Both(on, first, second),
                () =>
                    $"The first engine provisional {first.IsProvisional}, the polar layer {Role(second, 0)} at time step {Layer(second).Switch.TimeStep}"
            );

        // Empties the ring, draws one outermost frame of both, gives it 9 ms, and returns the ratio fed.
        double Fed(NullBackend on, PlotEngine first, PlotEngine second)
        {
            on.Deliver(on.OuterFrame + 1_000, 1);
            Both(on, first, second);
            on.Deliver(on.OuterFrame, 9);
            return on.Tick.LastFed;
        }

        void Both(NullBackend on, PlotEngine first, PlotEngine second)
        {
            var mark = Mark();
            using (on.BeginFrame())
            {
                foreach (var engine in new[] { first, second })
                {
                    on.Images.Sent();
                    engine.RenderFrame(mark);
                    _ = on.Images.Points.AwaitReads();
                }
            }
        }
    }

    /// <summary>
    /// A frame of a Points layer alone or of a polar layer alone gives a ratio, the GPU time over its estimate, and the
    /// ratio a polar layer is fed lowers its time step; a Points layer at the step that draws no point adds no term and its
    /// frame gives no ratio (design §5.5.2 "比を取るフレーム", Issue #806 Decision 5).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines on null backends of one layer of 300,000 points: a Points layer sized to 6 ms; a polar layer of 6 DIPs whose
    ///   load is set to n = 1 and ρ = 100 (time step 1, 8.763 ms); a Points layer under a budget of 1 B (f = 0).
    ///
    /// Steps:
    /// - Points: draw a frame with a mark and give it 9 ms.
    /// - Polar: draw a frame with a mark and give it 9 ms; then feed two frames 3 times their estimates and draw.
    /// - The Points layer under the budget of 1 B: empty the ring, draw a frame with a mark, and give it 9 ms.
    ///
    /// Expected:
    /// - Points: the fed ratio is 9 over 1.56 + Terms(n, d, ρ) of the layer's count, diameter, and largest bin.
    /// - Polar: the fed ratio is 9 over 1.56 + Terms(5e6, 6, 50); after the two frames of 3 the ratio is 3 and the time step
    ///   is 2 (3 times T̂_1/4, 4.69 ms, is under 14.1 ms; 3 times T̂_1/2 is not).
    /// - Budget of 1 B: the layer draws no point (step 10), its frame gives no ratio, and the ring holds no pair.
    /// </remarks>
    [Fact]
    public void Frame_PointsOrPolarAlone_GivesARatio()
    {
        var backend = Backend();
        var table = Table(Count);
        var points = Auto(table, 0, 1) with { Draw = PointDraw.Points };
        using (var engine = Engine(backend, Spec(table, points)))
        {
            Until(
                () => Role(engine, 0) == DensitySwitch.Share.Counted && !engine.IsProvisional,
                () => Draw(backend, engine),
                () => "The Points layer"
            );
            var size = SizeFor(engine, 6);
            engine.SetPlot(Spec(table, points with { Size = size }));
            Draw(backend, engine);
            backend.Deliver(backend.OuterFrame, 9);
            var layer = Layer(engine).Switch;
            Assert.Equal(0, layer.DrawnStep);
            Assert.Equal(
                9 / (PredictedTime.Fixed + PredictedTime.Terms(layer.LastCount, layer.LastCount, 0, 0, size, layer.LastLargestBin)),
                backend.Tick.LastFed,
                1e-9
            );
        }

        var polarBackend = Backend();
        using (var engine = Engine(polarBackend, Polar(table, 0, 6)))
        {
            Until(
                () => Role(engine, 0) == DensitySwitch.Share.Counted && !engine.IsProvisional,
                () => Draw(polarBackend, engine),
                () => "The polar layer"
            );
            var layer = Layer(engine).Switch;
            layer.SetLoad(10_000_000, 100);
            Draw(polarBackend, engine);
            Assert.Equal(1, layer.TimeStep);
            polarBackend.Deliver(polarBackend.OuterFrame, 9);
            var estimate = PredictedTime.Fixed + PredictedTime.Terms(5_000_000, 5_000_000, 0, 0, 6, 50);
            Assert.Equal(9 / estimate, polarBackend.Tick.LastFed, 1e-12);
            for (var fed = 0; fed < 2; fed++)
            {
                Draw(polarBackend, engine);
                polarBackend.Deliver(
                    polarBackend.OuterFrame,
                    3 * (PredictedTime.Fixed + layer.DrawnTerms(polarBackend.Images.StepsPerHalving)!.Value)
                );
            }

            Draw(polarBackend, engine);
            Assert.Equal(3, polarBackend.Tick.ClockRatio, 1e-4);
            Assert.Equal(2, layer.TimeStep);
        }

        var starved = Backend(new ResidencyCache(1));
        using (var engine = Engine(starved, Spec(table, points with { Size = 6 })))
        {
            Until(
                () => Role(engine, 0) == DensitySwitch.Share.Counted && !engine.IsProvisional,
                () => Draw(starved, engine),
                () => "The Points layer"
            );
            starved.Deliver(starved.OuterFrame + 1_000, 1);
            Draw(starved, engine);
            starved.Deliver(starved.OuterFrame, 9);
            var layer = Layer(engine).Switch;
            Assert.Equal(PointPages.LeastStep(starved.Images.StepsPerHalving) + 1, layer.DrawnStep);
            Assert.Null(layer.DrawnTerms(starved.Images.StepsPerHalving));
            Assert.Equal((double.NaN, 0), (starved.Tick.LastFed, starved.Tick.PairsHeld));
        }
    }

    /// <summary>
    /// A frame that decides nothing gives no ratio (design §5.5.2 "比を取るフレーム"): a skipped tick opens no frame, and a
    /// frame of the mouse alone over the kept plot posts no estimate.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of an Auto layer of 6 ms on a null backend, settled; a hover tool drawing the crosshair; the ring emptied.
    ///
    /// Steps:
    /// - With two unfinished frames, draw a frame with a mark. With none, hover and draw; hover a pixel further and draw.
    ///
    /// Expected:
    /// - The skipped tick opens no outermost frame and the ring holds no pair. The hover's first frame records and holds a
    ///   pair; the second copies the kept plot, records nothing, and adds no pair.
    /// </remarks>
    [Fact]
    public void Frame_SkippedTickAndMouseAlone_GiveNoRatio()
    {
        var backend = Backend();
        var table = Table(Count);
        using var engine = Engine(backend, Spec(table, Auto(table, 0, 1)));
        Hover(engine).Crosshair = HoverCrosshair.Both;
        Settle(backend, engine);
        engine.SetPlot(Spec(table, Auto(table, 0, SizeFor(engine, 6))));
        Draw(backend, engine);
        backend.Deliver(backend.OuterFrame + 1_000, 1);

        var outer = backend.OuterFrame;
        backend.FramesInFlight = 2;
        Draw(backend, engine);
        Assert.Equal((true, outer, 0), (engine.LastFrameSkipped, backend.OuterFrame, backend.Tick.PairsHeld));

        backend.FramesInFlight = 0;
        var at = new Vector2(320, 180);
        engine.OnPointer(Move(at));
        Draw(backend, engine);
        Assert.Equal(1, backend.Tick.PairsHeld);
        var recordings = engine.Plan!.Recordings;
        engine.OnPointer(Move(at + new Vector2(1, 0)));
        Draw(backend, engine);
        Assert.Equal((1, recordings, 1), (backend.CopiesInFrame, engine.Plan.Recordings, backend.Tick.PairsHeld));
    }

    /// <summary>
    /// The ratio multiplies where the user's scale does (design §8.4 "クロックを追う比", Issue #759 decision 8): a ratio of 2
    /// makes the same choices as a user's scale of 2 in a layer's switch, the way back's times and times at four bins, and
    /// the tick's sum of two plans, and a user's 2 with a ratio of 2 the same as a user's 4; the times the switch and the
    /// budget keep are the products.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B of one Auto layer each on a null backend, settled at 1 DIP; the fake clock does not move.
    ///
    /// Steps:
    /// - For each pair of the user's scale and the ratio, (2, 1), (1, 2), (4, 1), and (2, 2): draw A alone at 8, 5.5, 4,
    ///   2.5, and 2.4 ms, then A and B at 5 ms each, reading after each frame whether A's and B's layers draw densities, A's
    ///   time, and the tick's sum B's budget keeps.
    ///
    /// Expected:
    /// - (1, 2) reads as (2, 1), and (2, 2) as (4, 1), every value; at (2, 1) A draws a density at 8 ms (16 ms) and at 5.5 ms
    ///   (held by the time at four bins) and raw points at 4 ms, and B a density with A at 5 ms.
    /// </remarks>
    [Fact]
    public void Scale_RatioMultipliesWhereTheUsersScaleDoes()
    {
        var backend = Backend();
        var table = Table(Count, Count);
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Settle(backend, a, b);
        var sizes = new[] { 8, 5.5, 4, 2.5, 2.4 }.Select(t => SizeFor(a, t)).ToArray();
        var five = (SizeFor(a, 5), SizeFor(b, 5));

        List<(bool, bool, double, double)> Choices(double user, double ratio)
        {
            backend.Tick.GpuTimeScale = user;
            backend.Tick.SetRatio(ratio);
            var seen = new List<(bool, bool, double, double)>();
            foreach (var size in sizes)
            {
                a.SetPlot(Spec(table, Auto(table, 0, size)));
                Draw(backend, a);
                seen.Add((Layer(a).DrewDensity, false, Math.Round(Layer(a).Switch.LastTime, 9), 0));
            }

            a.SetPlot(Spec(table, Auto(table, 0, five.Item1)));
            b.SetPlot(Spec(table, Auto(table, 1, five.Item2)));
            for (var i = 0; i < 3; i++)
            {
                Draw(backend, a);
                Draw(backend, b);
                seen.Add(
                    (Layer(a).DrewDensity, Layer(b).DrewDensity, Math.Round(Layer(a).Switch.LastTime, 9), Math.Round(b.Plan!.Budget.LastTickTime, 9))
                );
            }

            // Back to raw points at the reference times, so that the next pair starts from the same drawings.
            backend.Tick.GpuTimeScale = 1;
            backend.Tick.SetRatio(1);
            a.SetPlot(Spec(table, Auto(table, 0, 1)));
            b.SetPlot(Spec(table, Auto(table, 1, 1)));
            Draw(backend, a);
            Draw(backend, b);
            return seen;
        }

        var (user2, ratio2, user4, both2) = (Choices(2, 1), Choices(1, 2), Choices(4, 1), Choices(2, 2));
        Assert.Equal(user2, ratio2);
        Assert.Equal(user4, both2);
        Assert.Equal([true, true, false], user2.Take(3).Select(c => c.Item1).ToList());
        Assert.Equal(16, user2[0].Item3, 1e-4);
        Assert.Equal((false, true), (user2[^1].Item1, user2[^1].Item2));
    }

    /// <summary>
    /// The ratio does not reach the cap on the points or the budget (design §8.4 "クロックを追う比"): at a ratio of 2, a layer
    /// whose count passes its threshold draws a density and one at it raw points, and a budget the layer fits in leaves it
    /// raw points, as at 1; a budget it does not fit in makes it a density by the budget.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An Auto layer at 3 ms (6 ms at the ratio of 2) on null backends: one of the default budget, one of 1.5 times the
    ///   bytes the layer needs, one of half of them; each with its index whole.
    ///
    /// Steps:
    /// - On the first, at ratios 1 and 2: draw with the threshold at the count, then one under it. On the others, at ratio 2,
    ///   draw.
    ///
    /// Expected:
    /// - At both ratios: raw points at the count, a density by the count one under it. The budget of 1.5 times: raw points;
    ///   of half: a density by the count or the budget.
    /// </remarks>
    [Fact]
    public void Scale_RatioLeavesTheCapAndTheBudget()
    {
        var table = Table(Count);
        var backend = Backend();
        using var engine = Engine(backend, Spec(table, Auto(table, 0, 1)));
        Settle(backend, engine);
        var (size, count, needed) = (SizeFor(engine, 3), Layer(engine).Switch.LastCount, Layer(engine).Switch.Needed);
        var seen = new List<(bool, DensitySwitch.Reason)>();
        foreach (var ratio in new[] { 1.0, 2 })
        {
            backend.Tick.SetRatio(ratio);
            foreach (var threshold in new[] { count, count - 1 })
            {
                engine.SetPlot(Spec(table, Auto(table, 0, size) with { DensityThreshold = threshold }));
                Draw(backend, engine);
                seen.Add((Layer(engine).DrewDensity, Layer(engine).Switch.Why));
            }
        }

        Assert.Equal(seen[..2], seen[2..]);
        Assert.Equal([(false, DensitySwitch.Reason.None), (true, DensitySwitch.Reason.CountOrBudget)], seen[..2]);

        foreach (var (budget, density) in new[] { (needed * 3 / 2, false), (needed / 2, true) })
        {
            var limited = Backend(new ResidencyCache(budget));
            using var other = Engine(limited, Spec(table, Auto(table, 0, 1)));

            // A budget the layer does not fit in leaves it a provisional density: it settles once its index is whole.
            Draw(limited, other);
            Until(
                () => Layer(other).Switch.Role == DensitySwitch.Share.Summed && Layer(other).SpatialIndex is { IsComplete: true },
                () => Draw(limited, other),
                () => $"The engine did not scan its full snapshot at a budget of {budget} bytes"
            );
            other.SetPlot(Spec(table, Auto(table, 0, size)));
            limited.Tick.SetRatio(2);
            Draw(limited, other);
            Assert.Equal(
                (density, density ? DensitySwitch.Reason.CountOrBudget : DensitySwitch.Reason.None),
                (Layer(other).DrewDensity, Layer(other).Switch.Why)
            );
        }
    }

    /// <summary>
    /// Only a RenderFrame with a mark multiplies the ratio and feeds it (design §5.5.2 "クロックを追う比", Issue #759 decision
    /// 10): on the same backend at a ratio of 2, a RenderFrame with no mark and a headless render that waits choose as at 1,
    /// and their times change nothing; two engines with marks read the same ratio.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines M and N of one Auto layer of 8 ms each, and engine U and a headless renderer H of one of 5 ms each, on a
    ///   null backend, settled; the ratio 2. U's and H's sum in the tick stays under the threshold at 1 and passes it at 2.
    ///
    /// Steps:
    /// - Draw M and N with a mark; U with none; H's Render. Give U's and H's outermost frames times of 40 ms each, after
    ///   emptying the ring.
    ///
    /// Expected:
    /// - M and N: densities at 16 ms. U and H: raw points at 5 ms. The ring holds no pair after U and H, and the ratio stays
    ///   2.
    /// </remarks>
    [Fact]
    public void Users_OnlyAFrameWithAMarkMultipliesAndFeeds()
    {
        var backend = Backend();
        var table = Table(Count, Count, Count, Count);
        using var m = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var n = Engine(backend, Spec(table, Auto(table, 1, 1)));
        using var u = Engine(backend, Spec(table, Auto(table, 2, 1)));
        using var h = new HeadlessRenderer(backend, 640, 360, _pool);
        Settle(backend, m, n, u);
        h.Render(Spec(table, Auto(table, 3, 1)));
        var eight = SizeFor(m, 8);
        m.SetPlot(Spec(table, Auto(table, 0, eight)));
        n.SetPlot(Spec(table, Auto(table, 1, SizeFor(n, 8))));
        u.SetPlot(Spec(table, Auto(table, 2, SizeFor(u, 5))));
        var hSpec = Spec(table, Auto(table, 3, SizeFor(Layer(h).Switch, 5)));
        backend.Tick.SetRatio(2);

        Draw(backend, m);
        Draw(backend, n);
        Assert.Equal((true, true), (Layer(m).DrewDensity, Layer(n).DrewDensity));
        Assert.Equal((16, 16), (Math.Round(Layer(m).Switch.LastTime, 4), Math.Round(Layer(n).Switch.LastTime, 4)));

        backend.Deliver(backend.OuterFrame + 1_000, 1);
        Draw(backend, u, marked: false);
        Assert.Equal(0, backend.Tick.PairsHeld);
        backend.Deliver(backend.OuterFrame, 40);
        h.Render(hSpec);
        Assert.Equal(0, backend.Tick.PairsHeld);
        backend.Deliver(backend.OuterFrame, 40);

        Assert.Equal((false, 5), (Layer(u).DrewDensity, Math.Round(Layer(u).Switch.LastTime, 4)));
        Assert.Equal((false, 5), (Layer(h).DrewDensity, Math.Round(Layer(h).Switch.LastTime, 4)));
        Assert.Equal(2, backend.Tick.ClockRatio);
    }

    /// <summary>
    /// A new ratio alone records nothing again and keeps the plot kept for the frames of the mouse alone; a new user's scale
    /// records again; a drawing the ratio changes records again (design §8.4 "クロックを追う比", Issue #759 decision 11).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines P and H of an Auto layer of 4 ms each on a null backend, settled; H's hover tool draws the crosshair.
    ///
    /// Steps:
    /// - P: draw; set the ratio to 1.5 and draw; set the user's scale to 1.25 and draw; set the ratio to 4 and draw.
    /// - H, at the ratio and the user's scale set back to 1: hover and draw; set the ratio to 1.5, hover a pixel further,
    ///   and draw.
    ///
    /// Expected:
    /// - P: after the ratio of 1.5, no recording and raw points at 6 ms; after the user's scale, one more recording; after
    ///   the ratio of 4, a density and one more recording.
    /// - H: the frame after the ratio copies the kept plot and records nothing.
    /// </remarks>
    [Fact]
    public void Record_ANewRatioAloneRecordsNothing()
    {
        var backend = Backend();
        var table = Table(Count, Count);
        using var p = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var h = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Hover(h).Crosshair = HoverCrosshair.Both;
        Settle(backend, p, h);
        p.SetPlot(Spec(table, Auto(table, 0, SizeFor(p, 4))));
        h.SetPlot(Spec(table, Auto(table, 1, SizeFor(h, 4))));
        Draw(backend, p);
        Draw(backend, p);
        var recordings = p.Plan!.Recordings;

        backend.Tick.SetRatio(1.5);
        Draw(backend, p);
        Assert.Equal((recordings, false, 6), (p.Plan.Recordings, Layer(p).DrewDensity, Math.Round(Layer(p).Switch.LastTime, 4)));
        backend.Tick.GpuTimeScale = 1.25;
        Draw(backend, p);
        Assert.Equal(recordings + 1, p.Plan.Recordings);
        backend.Tick.SetRatio(4);
        Draw(backend, p);
        Assert.Equal((true, recordings + 2), (Layer(p).DrewDensity, p.Plan.Recordings));

        backend.Tick.GpuTimeScale = 1;
        backend.Tick.SetRatio(1);
        var at = new Vector2(320, 180);
        h.OnPointer(Move(at));
        Draw(backend, h);
        var drawn = h.Plan!.Recordings;
        backend.Tick.SetRatio(1.5);
        h.OnPointer(Move(at + new Vector2(1, 0)));
        Draw(backend, h);
        Assert.Equal((1, drawn), (backend.CopiesInFrame, h.Plan.Recordings));
    }

    /// <summary>
    /// The ratio decays on the tick's clock, and moving the clock asks for no frame (design §5.5.2 "上げ下げ", Issue #759
    /// decision 13): the next frame chooses by the decayed ratio.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of an Auto layer of 6 ms on a null backend on the fake clock, settled; its requests counted.
    ///
    /// Steps:
    /// - Set the ratio to 3 and draw. Move the clock 1 s, read the ratio and the requests, and draw.
    ///
    /// Expected:
    /// - A density at 18 ms. After the move: the ratio 1.5, no frame asked for; the frame reads 9 ms.
    /// </remarks>
    [Fact]
    public void Clock_MovingItDecaysTheRatioAndAsksForNoFrame()
    {
        var backend = Backend();
        var table = Table(Count);
        using var engine = Engine(backend, Spec(table, Auto(table, 0, 1)));
        Settle(backend, engine);
        engine.SetPlot(Spec(table, Auto(table, 0, SizeFor(engine, 6))));
        backend.Tick.SetRatio(3);
        Draw(backend, engine);
        Assert.Equal((true, 18), (Layer(engine).DrewDensity, Math.Round(Layer(engine).Switch.LastTime, 4)));

        var requests = 0;
        engine.FrameRequested += () => requests++;
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((1.5, 0), (backend.Tick.ClockRatio, requests));
        Draw(backend, engine);
        Assert.Equal(9, Layer(engine).Switch.LastTime, 1e-4);
    }

    /// <summary>
    /// The plans of one outermost frame give one estimate: their terms with the fixed term once, and a plan that chooses
    /// twice in it counts its last choice alone (design §5.5.2 "比を取るフレーム", Issue #759 decisions 14 and 21).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B of one Auto layer each on a null backend, settled; A's sizes for 6 and 5 ms, B's for 5 ms.
    ///
    /// Steps:
    /// - In one outer frame: draw A at 6 ms and B with one mark; give the frame 4 ms, so that no fed ratio reaches 1 and the
    ///   ratio stays 1. In another: draw A at 6 ms, then A at 5 ms with the same mark (a stage of the tick); give it 4 ms. In
    ///   a third: A at 6 ms, B, A at 5 ms; give it 4 ms.
    ///
    /// Expected:
    /// - The fed ratios: 4 over 1.56 plus A's and B's terms; 4 over 1.56 plus A's terms at 5 ms; 4 over 1.56 plus A's
    ///   terms at 5 ms and B's.
    /// </remarks>
    [Fact]
    public void Estimate_PlansOfOneOuterFrame_SumTheirLastTermsWithTheFixedTermOnce()
    {
        var backend = Backend();
        var table = Table(Count, Count);
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Settle(backend, a, b);
        var (six, five) = (Spec(table, Auto(table, 0, SizeFor(a, 6))), Spec(table, Auto(table, 0, SizeFor(a, 5))));
        b.SetPlot(Spec(table, Auto(table, 1, SizeFor(b, 5))));
        a.SetPlot(five);
        Draw(backend, a);
        var aFive = Layer(a).Switch.Terms;

        double Outer(params Action<TimeSpan>[] draws)
        {
            var mark = Mark();
            using (backend.BeginFrame())
            {
                foreach (var draw in draws)
                {
                    draw(mark);
                }
            }

            backend.Deliver(backend.OuterFrame, 4);
            return backend.Tick.LastFed;
        }

        void DrawA(PlotSpec spec, TimeSpan mark)
        {
            a.SetPlot(spec);
            backend.Images.Sent();
            a.RenderFrame(mark);
            _ = backend.Images.Points.AwaitReads();
        }

        void DrawB(TimeSpan mark)
        {
            backend.Images.Sent();
            b.RenderFrame(mark);
            _ = backend.Images.Points.AwaitReads();
        }

        var both = Outer(mark => DrawA(six, mark), DrawB);
        var aSix = Layer(a).Switch.Terms;
        var bTerms = Layer(b).Switch.Terms;
        Assert.Equal(4 / (PredictedTime.Fixed + aSix + bTerms), both, 1e-9);
        Assert.Equal(4 / (PredictedTime.Fixed + aFive), Outer(mark => DrawA(six, mark), mark => DrawA(five, mark)), 1e-9);
        Assert.Equal(4 / (PredictedTime.Fixed + aFive + bTerms), Outer(mark => DrawA(six, mark), DrawB, mark => DrawA(five, mark)), 1e-9);
    }

    /// <summary>
    /// The two fed frames may be of two engines that pass marks (design §5.5.2 "2 フレームの小さいほうで上げる"): the ratio is
    /// one for the backend, and rises to the lesser of A's and B's.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B of one Auto layer of 5 ms each on a null backend, settled.
    ///
    /// Steps:
    /// - Draw A fed 3, then B fed 2.5.
    ///
    /// Expected:
    /// - The ratio 1 after A, 2.5 after B.
    /// </remarks>
    [Fact]
    public void Rise_AcrossTwoEngines()
    {
        var backend = Backend();
        var table = Table(Count, Count);
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Settle(backend, a, b);
        a.SetPlot(Spec(table, Auto(table, 0, SizeFor(a, 5))));
        b.SetPlot(Spec(table, Auto(table, 1, SizeFor(b, 5))));
        Draw(backend, a);
        Draw(backend, b);

        Feed(backend, a, 3);
        Assert.Equal(1, backend.Tick.ClockRatio);
        Feed(backend, b, 2.5);
        Assert.Equal(2.5, backend.Tick.ClockRatio, 1e-3);
    }

    /// <summary>
    /// A density that goes back to raw points in a frame with a mark starts a trial in which its frames give no ratio, the
    /// other raw layer of the same frame and another plan of the same outermost frame with it; after the trial the frames
    /// give ratios again, and another plan's frames give them during it (design §5.5.2 "試しに戻す", "時刻と持ち主", Issue
    /// #759 decision 18). The trial ends by the fake clock at exactly 1.5 s and asks for no frame.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engine A of two Auto layers, 6 ms and 2 ms, and engine B of one of 5 ms, on a null backend, settled.
    ///
    /// Steps:
    /// - Draw A fed 3 twice: A's 6 ms layer becomes a density by the time, its 2 ms layer stays raw. Move 1.5 s and draw
    ///   A: the layer goes back. Draw A fed 3; draw A and B in one outer frame given 30 ms; draw B alone fed 1. Move to
    ///   1.5 s less a tick after the trial began and draw A fed 3; count A's requests while the clock moves a tick; draw A
    ///   fed 1.
    ///
    /// Expected:
    /// - A goes back on a trial; its frames and the outer frame hold no pair and leave the ratio; B's frame is fed. A tick
    ///   before 1.5 s the layer is on the trial and its frame not fed; the clock's move asks for no frame; at 1.5 s the trial
    ///   is over and its frame fed.
    /// </remarks>
    [Fact]
    public void Trial_ItsFramesGiveNoRatio_OthersDo()
    {
        var backend = Backend();
        var table = Table(Count, Count, Count);
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1), Auto(table, 1, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 2, 1)));
        Settle(backend, a, b);
        a.SetPlot(Spec(table, Auto(table, 0, SizeFor(a, 6)), Auto(table, 1, SizeFor(a, 2, layer: 1))));
        b.SetPlot(Spec(table, Auto(table, 2, SizeFor(b, 5))));
        Feed(backend, a, 3);
        Feed(backend, a, 3);
        Draw(backend, a);
        Assert.Equal((true, false, DensitySwitch.Reason.Time), (Layer(a).DrewDensity, Layer(a, 1).DrewDensity, Layer(a).Switch.Why));

        _clock.Advance(TimeSpan.FromSeconds(1.5));
        Draw(backend, a);
        Assert.Equal((false, true), (Layer(a).DrewDensity, Layer(a).Switch.OnTrial));
        var ratio = backend.Tick.ClockRatio;
        Draw(backend, a);
        Assert.Equal(0, backend.Tick.PairsHeld);
        Deliver(backend, a, 3);
        var mark = Mark();
        using (backend.BeginFrame())
        {
            a.RenderFrame(mark);
            b.RenderFrame(mark);
        }

        Assert.Equal(0, backend.Tick.PairsHeld);
        backend.Deliver(backend.OuterFrame, 30);
        Assert.Equal(ratio, backend.Tick.ClockRatio);
        Feed(backend, b, 1);
        Assert.Equal(1, backend.Tick.LastFed, 1e-3);

        var requests = 0;
        a.FrameRequested += () => requests++;
        _clock.Advance(backend.Tick.TrialTime - TimeSpan.FromTicks(1));
        Draw(backend, a);
        Assert.Equal((true, 0), (Layer(a).Switch.OnTrial, backend.Tick.PairsHeld));
        Deliver(backend, a, 3);
        Assert.Equal(1, backend.Tick.LastFed, 1e-3);
        requests = 0;
        _clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(0, requests);
        Feed(backend, a, 1);
        Assert.False(Layer(a).Switch.OnTrial);
        Assert.Equal(1, backend.Tick.LastFed, 1e-3);
    }

    /// <summary>
    /// A layer that goes back after the ratio reached 1 is on a trial too (design §5.5.2 "試しに戻す").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of an Auto layer of 6 ms on a null backend, settled; the ratio set to 3 and the layer drawn a density.
    ///
    /// Steps:
    /// - Move the clock 10 s; draw.
    ///
    /// Expected:
    /// - The ratio 1; the layer draws raw points on a trial.
    /// </remarks>
    [Fact]
    public void Trial_AfterTheRatioReachedOne_StillATrial()
    {
        var (backend, engine) = One(6);
        backend.Tick.SetRatio(3);
        Draw(backend, engine);
        Assert.True(Layer(engine).DrewDensity);
        _clock.Advance(TimeSpan.FromSeconds(10));
        Draw(backend, engine);
        Assert.Equal((1, false, true), (backend.Tick.ClockRatio, Layer(engine).DrewDensity, Layer(engine).Switch.OnTrial));
    }

    /// <summary>
    /// Misses in a row wait 1.5, 3, 6, and 8 s, the cap holding (design §5.5.2 "外れと当たり", "次に試すまでの間", "値"): in the
    /// wait the density stays though the way back lets it, and after it the layer goes back on a trial; the first frame
    /// after a trial pairs with the fed frame before the trial whatever the time between, and raises the ratio (Issue #759
    /// decisions 32 to 34). After the first fed frame the flag is down.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of an Auto layer of 6 ms on a null backend on the fake clock, settled; fed 3 twice and drawn: a density by
    ///   the time.
    ///
    /// Steps:
    /// - Five times: move 0.1 s less than the wait (none the first time) and draw; move 0.1 s and draw (the layer goes back);
    ///   move the trial's 1.5 s and draw it fed 3; draw.
    ///
    /// Expected:
    /// - Each time: a density still before the end of the wait (from the second), raw points on a trial after it; the frame
    ///   after the trial fed with its flag set before it and down after it, the ratio raised to about 3 by it; a density by the
    ///   time; the waits 1.5, 3, 6, 8, and 8 s.
    /// </remarks>
    [Fact]
    public void Miss_InARow_WaitsDoubleUpToTheCap()
    {
        var (backend, engine) = One(6);
        Rise(backend, engine);
        var waits = new List<double>();
        var wait = TimeSpan.Zero;
        for (var miss = 0; miss < 5; miss++)
        {
            if (wait > TimeSpan.Zero)
            {
                _clock.Advance(wait - TimeSpan.FromSeconds(0.1));
                Draw(backend, engine);
                Assert.True(Layer(engine).DrewDensity, $"Miss {miss}: the layer went back in its wait.");
                _clock.Advance(TimeSpan.FromSeconds(0.1));
            }
            else
            {
                _clock.Advance(TimeSpan.FromSeconds(1));
            }

            Draw(backend, engine);
            Assert.Equal((false, true), (Layer(engine).DrewDensity, Layer(engine).Switch.OnTrial));
            _clock.Advance(backend.Tick.TrialTime);
            Draw(backend, engine);
            Assert.True(backend.Tick.TrialEnded);
            Deliver(backend, engine, 3);
            Assert.False(backend.Tick.TrialEnded);
            Assert.Equal(3, backend.Tick.ClockRatio, 1e-3);
            Draw(backend, engine);
            Assert.Equal((true, DensitySwitch.Reason.Time), (Layer(engine).DrewDensity, Layer(engine).Switch.Why));
            wait = Layer(engine).Switch.Wait;
            waits.Add(wait.TotalSeconds);
        }

        Assert.Equal([1.5, 3, 6, 8, 8], waits);
    }

    /// <summary>
    /// A hit, raw points through the watch after the trial, sets the next wait back to the first (design §5.5.2 "外れと当た
    /// り"); the first frame after the hit's trial, of a ratio of 1, pairs with the fed frame of 3 before the trial and
    /// raises nothing, the lesser being 1 (Issue #759 decision 37).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of an Auto layer of 6 ms on a null backend on the fake clock, settled; fed 3 twice: a density; a first
    ///   trial missed, its wait 1.5 s.
    ///
    /// Steps:
    /// - Move 1.5 s and draw (the layer goes back); move 1.5 s and draw it fed 1; move 1.5 s and draw (the watch over). Feed
    ///   3 twice and draw; move 2 s and draw (it goes back); move 1.5 s, draw it fed 3, and draw.
    ///
    /// Expected:
    /// - The first frame after the trial: its two fed ratios 3 and 1, the ratio 1. After the watch: raw points, no wait. The
    ///   density by the fed frames is no miss (no watch); the next miss waits 1.5 s.
    /// </remarks>
    [Fact]
    public void Hit_SetsTheWaitBack_AndARatioOfOneRaisesNothing()
    {
        var (backend, engine) = One(6);
        Rise(backend, engine);
        MissOnce(backend, engine);
        Assert.Equal(TimeSpan.FromSeconds(1.5), Layer(engine).Switch.Wait);

        _clock.Advance(TimeSpan.FromSeconds(1.5));
        Draw(backend, engine);
        Assert.True(Layer(engine).Switch.OnTrial);
        _clock.Advance(backend.Tick.TrialTime);
        Feed(backend, engine, 1, under: true);
        Assert.Equal(3, backend.Tick.EarlierFed, 1e-3);
        Assert.Equal((1.0, false), (backend.Tick.ClockRatio, Layer(engine).DrewDensity));
        _clock.Advance(backend.Tick.TrialTime);
        Draw(backend, engine);
        Assert.Equal((false, TimeSpan.Zero), (Layer(engine).DrewDensity, Layer(engine).Switch.Wait));

        Rise(backend, engine);
        Assert.Equal(TimeSpan.Zero, Layer(engine).Switch.Wait);
        MissOnce(backend, engine, back: TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(1.5), Layer(engine).Switch.Wait);
    }

    /// <summary>
    /// A density during the trial cuts it short: no flag, and the wait stays; a density by the count in the watch is neither
    /// a miss nor a hit (design §5.5.2 "外れと当たり", Issue #759 decision 36).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of an Auto layer of 6 ms in a view of half the data, its threshold 220,000 points: the half view's
    ///   upper count is under 0.8 times it, the whole view's over it, on a null backend on the fake clock, settled; fed 3 twice: a density; a first trial missed, its wait 1.5 s.
    ///
    /// Steps:
    /// - Move 1.5 s and draw (the layer goes back). Show the whole view and draw; move 1.5 s and draw. Show the half view
    ///   and draw (it goes back on a trial); move 1.5 s and draw; show the whole view and draw; move 1.5 s and draw.
    ///
    /// Expected:
    /// - In the whole view the layer is a density by the count, its trial cut short, no flag after 1.5 s, the wait 1.5 s.
    ///   The second trial runs out (the flag); the density by the count in its watch leaves the wait 1.5 s.
    /// </remarks>
    [Fact]
    public void Trial_CutShortOrADensityByTheCount_LeavesTheWait()
    {
        var backend = Backend();
        var table = Table(Count);
        PlotSpec Spec(float size) => ClockRatioTests.Spec(table, Auto(table, 0, size) with { DensityThreshold = 220_000 });
        var (half, whole) = (View(0, 50), View(0, 100));
        using var engine = Engine(backend, Spec(1));
        Draw(backend, engine);
        engine.Views.SetView(Panel, half);
        Settle(backend, engine);
        engine.SetPlot(Spec(SizeFor(engine, 6)));
        engine.Views.SetView(Panel, half);
        Draw(backend, engine);
        Rise(backend, engine);
        MissOnce(backend, engine);
        var wait = Layer(engine).Switch.Wait;

        _clock.Advance(wait);
        Draw(backend, engine);
        Assert.True(Layer(engine).Switch.OnTrial);
        engine.Views.SetView(Panel, whole);
        Draw(backend, engine);
        Assert.Equal(
            (true, DensitySwitch.Reason.CountOrBudget, false),
            (Layer(engine).DrewDensity, Layer(engine).Switch.Why, Layer(engine).Switch.OnTrial)
        );
        _clock.Advance(backend.Tick.TrialTime);
        Draw(backend, engine);
        Assert.Equal((false, wait), (backend.Tick.TrialEnded, Layer(engine).Switch.Wait));

        engine.Views.SetView(Panel, half);
        Draw(backend, engine);
        Assert.True(Layer(engine).Switch.OnTrial);
        _clock.Advance(backend.Tick.TrialTime);
        Draw(backend, engine);
        Assert.True(backend.Tick.TrialEnded);
        engine.Views.SetView(Panel, whole);
        Draw(backend, engine);
        Assert.True(Layer(engine).DrewDensity);
        _clock.Advance(backend.Tick.TrialTime);
        Draw(backend, engine);
        Assert.Equal(wait, Layer(engine).Switch.Wait);
    }

    /// <summary>
    /// A density between fed frames with no trial in it pairs by the width (design §5.5.2 "2 フレームの小さいほうで上げる"): after
    /// 2 s of a density by the count, a frame of 3 does not raise the ratio; the next does.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engine A of an Auto layer of 6 ms in a view of half the data, its threshold 200,000 points, and engine B of one of
    ///   5 ms, on a null backend on the fake clock, settled.
    ///
    /// Steps:
    /// - Draw A fed 3. Show A the whole view; draw A each 0.5 s for 2 s. Draw B fed 3; draw B fed 3.
    ///
    /// Expected:
    /// - A is a density by the count through the 2 s, with no flag. The ratio is 1 after B's first frame and 3 after its
    ///   second.
    /// </remarks>
    [Fact]
    public void Rise_DensityWithNoTrialPastTheWidth_DoesNotPair()
    {
        var backend = Backend();
        var table = Table(Count, Count);
        PlotSpec SpecA(float size) => Spec(table, Auto(table, 0, size) with { DensityThreshold = 200_000 });
        using var a = Engine(backend, SpecA(1));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Draw(backend, a);
        a.Views.SetView(Panel, View(0, 50));
        Settle(backend, a, b);
        a.SetPlot(SpecA(SizeFor(a, 6)));
        a.Views.SetView(Panel, View(0, 50));
        b.SetPlot(Spec(table, Auto(table, 1, SizeFor(b, 5))));
        Draw(backend, a);

        Feed(backend, a, 3);
        a.Views.SetView(Panel, View(0, 100));
        for (var i = 0; i < 4; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(0.5));
            Draw(backend, a);
            Assert.Equal((true, DensitySwitch.Reason.CountOrBudget), (Layer(a).DrewDensity, Layer(a).Switch.Why));
        }

        Assert.False(backend.Tick.TrialEnded);
        Feed(backend, b, 3);
        Assert.Equal(1, backend.Tick.ClockRatio);
        Feed(backend, b, 3);
        Assert.Equal(3, backend.Tick.ClockRatio, 1e-3);
    }

    /// <summary>
    /// Two layers' trials that overlap leave the flag for the first frame after both (design §5.5.2 "2 フレームの小さいほうで上
    /// げる", Issue #759 decisions 33 and 34): the frames while the second is on its trial give no ratio, and the first frame
    /// after both, of 3, raises the ratio with the fed frame before the trials.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of two Auto layers of 4 ms each on a null backend on the fake clock, settled; fed 4 twice and drawn: both
    ///   densities by the time.
    ///
    /// Steps:
    /// - Move 0.75 s and draw (one goes back); move 0.75 s and draw (the other goes back); move 0.8 s and draw fed 4 (the
    ///   first trial is over); move 0.75 s and draw fed 3.
    ///
    /// Expected:
    /// - The trials overlap. The frame after the first trial holds no pair and leaves the ratio; the frame after both is fed
    ///   with the flag set before it, and the ratio rises to 3.
    /// </remarks>
    [Fact]
    public void Trials_Overlapping_TheFirstFrameAfterBothRaises()
    {
        var backend = Backend();
        var table = Table(Count, Count);
        using var engine = Engine(backend, Spec(table, Auto(table, 0, 1), Auto(table, 1, 1)));
        Settle(backend, engine);
        engine.SetPlot(Spec(table, Auto(table, 0, SizeFor(engine, 4)), Auto(table, 1, SizeFor(engine, 4, layer: 1))));
        Draw(backend, engine);
        Feed(backend, engine, 4);
        Feed(backend, engine, 4);
        Draw(backend, engine);
        Assert.Equal((true, true), (Layer(engine).DrewDensity, Layer(engine, 1).DrewDensity));

        _clock.Advance(TimeSpan.FromSeconds(0.75));
        Draw(backend, engine);
        _clock.Advance(TimeSpan.FromSeconds(0.75));
        Draw(backend, engine);
        Assert.Equal((true, true), (Layer(engine).Switch.OnTrial, Layer(engine, 1).Switch.OnTrial));

        _clock.Advance(TimeSpan.FromSeconds(0.8));
        var ratio = backend.Tick.ClockRatio;
        Feed(backend, engine, 4);
        Assert.Equal(1, Layer(engine).Switch.OnTrial ^ Layer(engine, 1).Switch.OnTrial ? 1 : 0);
        Assert.Equal((true, ratio), (backend.Tick.TrialEnded, backend.Tick.ClockRatio));

        _clock.Advance(TimeSpan.FromSeconds(0.75));
        Draw(backend, engine);
        Assert.Equal((false, false), (Layer(engine).Switch.OnTrial, Layer(engine, 1).Switch.OnTrial));
        Assert.True(backend.Tick.TrialEnded);
        Deliver(backend, engine, 3);
        Assert.Equal(3, backend.Tick.ClockRatio, 1e-3);
    }

    /// <summary>
    /// The second fed frame after a trial pairs by the width: the flag goes down with the first (design §5.5.2 "2 フレームの小さ
    /// いほうで上げる", Issue #759 decision 33).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engine A of an Auto layer of 6 ms and engine B of one of 5 ms, on a null backend on the fake clock, settled; A fed 3
    ///   twice: a density; A's first trial missed with a wait of 1.5 s, then A's second wait 3 s: A goes back after 3 s, its
    ///   trial 1.5 s, and its first frame after it fed 3.
    ///
    /// Steps:
    /// - Move 1.6 s; draw B fed 3.
    ///
    /// Expected:
    /// - The first frame after the trial raised the ratio to 3 though 4.5 s passed; B's frame 1.6 s after it raises nothing:
    ///   the ratio is the one decayed for 1.6 s.
    /// </remarks>
    [Fact]
    public void AfterTrial_OnlyTheFirstFrameIgnoresTheWidth()
    {
        var backend = Backend();
        var table = Table(Count, Count);
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Settle(backend, a, b);
        a.SetPlot(Spec(table, Auto(table, 0, SizeFor(a, 6))));
        b.SetPlot(Spec(table, Auto(table, 1, SizeFor(b, 5))));
        Draw(backend, a);
        Rise(backend, a);
        MissOnce(backend, a);
        _clock.Advance(TimeSpan.FromSeconds(1.5));
        MissOnce(backend, a, back: TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromSeconds(3), Layer(a).Switch.Wait);

        _clock.Advance(TimeSpan.FromSeconds(3));
        Draw(backend, a);
        Assert.True(Layer(a).Switch.OnTrial);
        _clock.Advance(backend.Tick.TrialTime);
        Feed(backend, a, 3);
        Assert.Equal(3, backend.Tick.ClockRatio, 1e-3);

        _clock.Advance(TimeSpan.FromSeconds(1.6));
        var decayed = backend.Tick.ClockRatio;
        Feed(backend, b, 3);
        Assert.Equal(decayed, backend.Tick.ClockRatio);
    }

    /// <summary>
    /// A new spec drops the wait and its watch with the layer's state (design §5.5.2 "次に試すまでの間", Issue #759 decision
    /// 38): a layer in its wait after a miss draws raw points at once when the spec changes, as a layer with no drawing
    /// remembered starts (design §5.5.2 "覚えた描き方のない層"), on no trial.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of an Auto layer of 6 ms on a null backend on the fake clock, settled; fed 3 twice: a density; a first
    ///   trial missed, its wait 1.5 s.
    ///
    /// Steps:
    /// - Move 1 s and draw. Set a spec of the same layer with a new threshold, and draw.
    ///
    /// Expected:
    /// - After the move: a density in its wait, though the way back lets it. After the new spec: raw points on no trial,
    ///   the wait 0, and no reason.
    /// </remarks>
    [Fact]
    public void Spec_DropsTheWaitAndItsWatch()
    {
        var backend = Backend();
        var table = Table(Count);
        using var engine = Engine(backend, Spec(table, Auto(table, 0, 1)));
        Settle(backend, engine);
        var size = SizeFor(engine, 6);
        engine.SetPlot(Spec(table, Auto(table, 0, size)));
        Draw(backend, engine);
        Rise(backend, engine);
        MissOnce(backend, engine);
        Assert.Equal(TimeSpan.FromSeconds(1.5), Layer(engine).Switch.Wait);

        _clock.Advance(TimeSpan.FromSeconds(1));
        Draw(backend, engine);
        Assert.Equal((true, DensitySwitch.Reason.Time), (Layer(engine).DrewDensity, Layer(engine).Switch.Why));

        engine.SetPlot(Spec(table, Auto(table, 0, size) with { DensityThreshold = 9_000_000 }));
        Draw(backend, engine);
        Assert.Equal(
            (false, false, TimeSpan.Zero, DensitySwitch.Reason.None),
            (Layer(engine).DrewDensity, Layer(engine).Switch.OnTrial, Layer(engine).Switch.Wait, Layer(engine).Switch.Why)
        );
    }

    /// <summary>
    /// A RenderFrame with no mark and a headless render try nothing and see no wait (design §5.5.2 "印のない使い手"): a density
    /// that goes back in them is on no trial, and one in its wait goes back.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of an Auto layer of 6 ms and a headless renderer of the same, on a null backend on the fake clock, settled.
    ///
    /// Steps:
    /// - The engine: set the user's scale to 3, draw with no mark (a density), set it to 1, draw with no mark. Then with marks:
    ///   fed 3 twice, a trial missed, its wait 1.5 s; move 1 s; draw with no mark. The renderer: render at the user's scale 3,
    ///   then at 1.
    ///
    /// Expected:
    /// - The engine goes back on no trial; in the wait, the frame with no mark goes back. The renderer goes back on no
    ///   trial.
    /// </remarks>
    [Fact]
    public void Unmarked_TryNothingAndSeeNoWait()
    {
        var backend = Backend();
        var table = Table(Count, Count);
        using var engine = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var renderer = new HeadlessRenderer(backend, 640, 360, _pool);
        Settle(backend, engine);
        var spec = Spec(table, Auto(table, 0, SizeFor(engine, 6)));
        engine.SetPlot(spec);

        backend.Tick.GpuTimeScale = 3;
        Draw(backend, engine, marked: false);
        Assert.True(Layer(engine).DrewDensity);
        backend.Tick.GpuTimeScale = 1;
        Draw(backend, engine, marked: false);
        Assert.Equal((false, false), (Layer(engine).DrewDensity, Layer(engine).Switch.OnTrial));

        Draw(backend, engine);
        Rise(backend, engine);
        MissOnce(backend, engine);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Draw(backend, engine);
        Assert.True(Layer(engine).DrewDensity);
        Draw(backend, engine, marked: false);
        Assert.Equal((false, false), (Layer(engine).DrewDensity, Layer(engine).Switch.OnTrial));

        renderer.Render(Spec(table, Auto(table, 1, 1)));
        var rendered = Spec(table, Auto(table, 1, SizeFor(Layer(renderer).Switch, 6)));
        backend.Tick.GpuTimeScale = 3;
        renderer.Render(rendered);
        Assert.True(Layer(renderer).DrewDensity);
        backend.Tick.GpuTimeScale = 1;
        renderer.Render(rendered);
        Assert.Equal((false, false), (Layer(renderer).DrewDensity, Layer(renderer).Switch.OnTrial));
    }

    /// <summary>
    /// A layer remembers why it became a density, whoever draws it (design §5.5.2 "密度に替わった理由", Issue #759 decision 23):
    /// the time for a predicted time past the threshold, the count for a count past its threshold; a new user's scale keeps
    /// the reason, and a new spec forgets it.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of an Auto layer drawn with no mark and a headless renderer of the same, on a null backend, settled.
    ///
    /// Steps:
    /// - The engine: draw at 16 ms; set the user's scale to 1.1 and draw; draw with a new threshold at 3 ms; with the threshold
    ///   one under the count. The renderer: render at 16 ms.
    ///
    /// Expected:
    /// - The engine: the time, the time again after the scale, none after the new threshold (raw points), then the count.
    ///   The renderer: the time.
    /// </remarks>
    [Fact]
    public void Reason_TimeOrCount_AnyUser()
    {
        var backend = Backend();
        var table = Table(Count, Count);
        using var engine = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var renderer = new HeadlessRenderer(backend, 640, 360, _pool);
        Settle(backend, engine);
        var seen = new List<DensitySwitch.Reason>();
        engine.SetPlot(Spec(table, Auto(table, 0, SizeFor(engine, 16))));
        Draw(backend, engine, marked: false);
        seen.Add(Layer(engine).Switch.Why);
        backend.Tick.GpuTimeScale = 1.1;
        Draw(backend, engine, marked: false);
        seen.Add(Layer(engine).Switch.Why);
        backend.Tick.GpuTimeScale = 1;
        var count = Layer(engine).Switch.LastCount;
        var three = SizeFor(engine, 3);
        engine.SetPlot(Spec(table, Auto(table, 0, three) with { DensityThreshold = count + 1 }));
        Draw(backend, engine, marked: false);
        seen.Add(Layer(engine).Switch.Why);
        engine.SetPlot(Spec(table, Auto(table, 0, three) with { DensityThreshold = count - 1 }));
        Draw(backend, engine, marked: false);
        seen.Add(Layer(engine).Switch.Why);

        renderer.Render(Spec(table, Auto(table, 1, 1)));
        renderer.Render(Spec(table, Auto(table, 1, SizeFor(Layer(renderer).Switch, 16))));
        seen.Add(Layer(renderer).Switch.Why);

        Assert.Equal(
            [
                DensitySwitch.Reason.Time,
                DensitySwitch.Reason.Time,
                DensitySwitch.Reason.None,
                DensitySwitch.Reason.CountOrBudget,
                DensitySwitch.Reason.Time,
            ],
            seen
        );
    }

    /// <summary>
    /// The way back by the count reads the reason (design §5.5.2 "密度に替わった理由" "戻り"): with a threshold of 1e7, a layer
    /// the time made a density goes back at a panel's count of exactly 1e7 and not at 1e7 + 1; one the count made does not at
    /// 9e6 and does under 8e6; neither goes back when the times or the budget do not let it.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Layers set as a full scan leaves them: densities in the last frame, a threshold of 1e7, terms of 1 ms (the times
    ///   clear), 8 bytes a point, of the reason given.
    ///
    /// Steps:
    /// - Run the way back (the panel's counts, then the nomination with room) on each: the time at 1e7 and 1e7 + 1; the count
    ///   at 9e6 and 7,999,999; each reason at 1e7 / 7,999,999 with terms of 9.72 ms (11.28 ms), and with no room.
    ///
    /// Expected:
    /// - Back, kept, kept, back; kept for the times and for the budget, whatever the reason.
    /// </remarks>
    [Fact]
    public void Reason_WayBackByTheCount_ReadsTheReason()
    {
        const long Threshold = 10_000_000;
        static bool Back(long count, DensitySwitch.Reason reason, double terms = 1, double room = double.MaxValue)
        {
            var layer = new DensitySwitch(0);
            layer.SetSums(count, Threshold, terms, terms, density: true, wasDensity: true, reason: reason, needed: 8 * count);
            DensitySwitch[] one = [layer];
            PointBudget.Qualify(one);
            return PointBudget.Nominate(one, 0, 0, room) is not null;
        }

        var (time, count) = (DensitySwitch.Reason.Time, DensitySwitch.Reason.CountOrBudget);
        Assert.Equal(
            [true, false, false, true],
            new[] { Back(Threshold, time), Back(Threshold + 1, time), Back(9_000_000, count), Back(7_999_999, count) }
        );
        Assert.Equal(
            [false, false, false, false],
            new[]
            {
                Back(Threshold, time, terms: 9.72),
                Back(7_999_999, count, terms: 9.72),
                Back(Threshold, time, room: 0),
                Back(7_999_999, count, room: 0),
            }
        );
    }

    /// <summary>
    /// At the cap's edge a layer does not flip each frame (design §5.5.2 "上限の際で行き来しないこと"): a layer the time made a
    /// density at a panel's count of 9.9e6 goes back and stays raw points for 300 frames; counts of 1.01e7 and 9.9e6 in turn
    /// make it a density by the count at the first 1.01e7, and it stays one: two changes in all.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A layer set as a full scan leaves it: a density in the last frame by the time, a threshold of 1e7, terms of 1 ms.
    ///
    /// Steps:
    /// - Run the frame's steps (the panel's counts, the tick's sum, the way back) at 9.9e6 for 301 frames, then at 1.01e7 and
    ///   9.9e6 in turn for 100 frames.
    ///
    /// Expected:
    /// - Raw points from the first frame through the 301; a density by the count from the first 1.01e7 to the end; 2 changes.
    /// </remarks>
    [Fact]
    public void Edge_TimeLayerAtTheCap_DoesNotFlip()
    {
        var layer = new DensitySwitch(0);
        layer.SetSums(9_900_000, 10_000_000, 1, 1, density: true, wasDensity: true, reason: DensitySwitch.Reason.Time);
        var (changes, last) = (0, true);
        void Frame(long count)
        {
            layer.SetSums(count, 10_000_000, 1, 1, density: layer.Density, wasDensity: layer.Density);
            DensitySwitch[] one = [layer];
            PointBudget.Raise(one);
            PointBudget.RaiseTime(one, 0);
            PointBudget.Qualify(one);
            PointBudget.Nominate(one, 0, 0, double.MaxValue)?.Release();
            changes += layer.Density != last ? 1 : 0;
            last = layer.Density;
        }

        for (var i = 0; i < 301; i++)
        {
            Frame(9_900_000);
            Assert.False(layer.Density, $"Frame {i}: a density at 9.9e6.");
        }

        for (var i = 0; i < 100; i++)
        {
            Frame(i % 2 == 0 ? 10_100_000 : 9_900_000);
            Assert.Equal((true, DensitySwitch.Reason.CountOrBudget), (layer.Density, layer.Why));
        }

        Assert.Equal(2, changes);
    }

    /// <summary>
    /// The stage that follows the clock allocates nothing in warm frames (design §5.5.2 "環", invariant 3, Zero-Alloc): the
    /// posts, the pairs, the times fed, the rises, the decay, a trial, and its end.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine of an Auto layer of 6 ms on a null backend on the fake clock, settled; warmed by a rise, a trial, and a miss.
    ///
    /// Steps:
    /// - Measure: fed 3 twice, a frame (a density), 1 s and a frame (back on a trial), 1.5 s and a frame fed 3, a frame; then
    ///   frames fed 1.2 each 0.1 s.
    ///
    /// Expected:
    /// - 0 bytes.
    /// </remarks>
    [Fact]
    public void Frames_FollowingTheClock_AllocateNothing()
    {
        var (backend, engine) = One(6);
        Rise(backend, engine);
        MissOnce(backend, engine);
        _clock.Advance(TimeSpan.FromSeconds(10));
        Draw(backend, engine);
        _clock.Advance(TimeSpan.FromSeconds(10));
        Draw(backend, engine);
        PerformanceAssert.DoesNotAllocate(() =>
        {
            Feed(backend, engine, 3);
            Feed(backend, engine, 3);
            Draw(backend, engine);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Draw(backend, engine);
            _clock.Advance(TimeSpan.FromSeconds(1.5));
            Feed(backend, engine, 3);
            Draw(backend, engine);
            for (var i = 0; i < 10; i++)
            {
                _clock.Advance(TimeSpan.FromSeconds(0.1));
                Feed(backend, engine, 1.2);
            }

            _clock.Advance(TimeSpan.FromSeconds(20));
            Draw(backend, engine);
            _clock.Advance(TimeSpan.FromSeconds(10));
            Draw(backend, engine);
        });
    }

    private static IndexedPointPlan Layer(PlotEngine engine, int layer = 0) => (IndexedPointPlan)engine.Plan!.Panels[0].Layers[layer];

    private static PanelView2D View(double from, double to) => new(ViewRange.FromValues(from, to), ViewRange.FromValues(0, 100));

    private static PointerEvent Move(Vector2 at) =>
        new(PointerEventKind.Move, at, PointerButtons.None, PointerButtons.None, ModifierKeys.None, PointerKind.Mouse, 0);

    private static HoverTool Hover(PlotEngine engine) => (HoverTool)engine.Bindings.Single(b => b.Tool is HoverTool).Tool!;

    private static IndexedPointPlan Layer(HeadlessRenderer renderer) => (IndexedPointPlan)renderer.Plan!.Panels[0].Layers[0];

    private static bool Settled(PlotEngine engine) =>
        engine.Plan?.Panels[0].Layers is [IndexedPointPlan part, ..]
        && part.Switch.Role == DensitySwitch.Share.Summed
        && part.SpatialIndex is { IsComplete: true }
        && !engine.IsProvisional;

    /// <summary>Draws until a condition holds, failing past the deadline with what the state is then.</summary>
    private static void Until(Func<bool> done, Action draw, Func<string> what)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed >= Deadline)
            {
                Assert.Fail($"{what()} in {Deadline.TotalSeconds} s.");
            }

            draw();
        }
    }

    private static float SizeFor(PlotEngine engine, double time, int layer = 0) => SizeFor(Layer(engine, layer).Switch, time);

    /// <summary>Returns the markers' diameter, in pixels, that makes a layer's last count and largest bin predict a time.</summary>
    private static float SizeFor(DensitySwitch layer, double time)
    {
        var n = layer.LastCount / PredictedTime.PointsUnit;
        var term = time - PredictedTime.Fixed - (PredictedTime.PerPoints * n);
        var area = term / (PredictedTime.Overlap * n * Math.Pow(layer.LastLargestBin, PredictedTime.Exponent));
        return (float)Math.Sqrt(area * 4 / Math.PI);
    }

    private static PointLayerSpec Auto(DataTable table, int layer, float size) =>
        new()
        {
            X = table.Col<double>($"x{layer}"),
            Y = table.Col<double>($"y{layer}"),
            Size = size,
        };

    private static PlotSpec Spec(DataTable table, params LayerSpec[] layers) => GeomTesting.Spec(table, layers);

    /// <summary>Returns a polar plot of one point layer of a pair of columns, of markers of a diameter in DIPs.</summary>
    private static PlotSpec Polar(DataTable table, int layer, float size) => Spec(table, Auto(table, layer, size)) with { Coord = Coord.Polar() };

    // The new spec's plan replaces the old one at a later frame, so the layer may not be there yet.
    private static DensitySwitch.Share? Role(PlotEngine engine, int layer) =>
        engine.Plan?.Panels[0].Layers is { } layers && layers.Length > layer && layers[layer] is IndexedPointPlan part ? part.Switch.Role : null;

    /// <summary>Returns a cache's tick on the fake clock, its user entered with a mark.</summary>
    private FrameTick Tick()
    {
        var tick = new ResidencyCache().Tick;
        tick.Time = _clock;
        var user = 0L;
        tick.Enter(ref user, Mark());
        return tick;
    }

    /// <summary>Closes an outermost frame of the tick in which a plan posted, as a backend does: the frame's number is the next.</summary>
    private void Close(FrameTick tick, ResidencyCache.SharingPlan plan, double terms, bool raw = true, bool trial = false)
    {
        tick.Post(plan, terms, raw, trial);
        tick.Pair(++_frames);
    }

    /// <summary>Closes a frame of an estimate of <see cref="Estimate"/> and gives it a GPU time of the ratio times it.</summary>
    private void Fed(FrameTick tick, ResidencyCache.SharingPlan plan, double ratio)
    {
        Close(tick, plan, Estimate - PredictedTime.Fixed);
        tick.Timed(new GpuFrameTime(_frames, TimeSpan.FromMilliseconds(ratio * Estimate)));
    }

    private NullBackend Backend(ResidencyCache? images = null)
    {
        var backend = images is null ? new NullBackend() : new NullBackend { Images = images };
        backend.Tick.Time = _clock;
        return backend;
    }

    private TimeSpan Mark() => TimeSpan.FromTicks(++_marks);

    private PlotEngine Engine(NullBackend backend, PlotSpec spec)
    {
        var engine = new PlotEngine(backend, 640, 360, 1, _pool);
        engine.SetPlot(spec);
        return engine;
    }

    /// <summary>Returns an engine of one Auto layer on a backend on the fake clock, settled, sized to a time and drawn.</summary>
    private (NullBackend Backend, PlotEngine Engine) One(double time)
    {
        var backend = Backend();
        var table = Table(Count);
        var engine = Engine(backend, Spec(table, Auto(table, 0, 1)));
        _columns.Add(engine);
        Settle(backend, engine);
        engine.SetPlot(Spec(table, Auto(table, 0, SizeFor(engine, time))));
        Draw(backend, engine);
        return (backend, engine);
    }

    /// <summary>
    /// Draws ticks of the engines in order, one mark a tick as a host passes it, until each scanned its full snapshot and none
    /// is provisional: with a mark each, each engine's frame would start a tick and withdraw the reads the other asked for.
    /// </summary>
    private void Settle(NullBackend backend, params PlotEngine[] engines) =>
        Until(
            () => engines.All(Settled),
            () =>
            {
                var mark = Mark();
                foreach (var engine in engines)
                {
                    backend.Images.Sent();
                    engine.RenderFrame(mark);
                    _ = backend.Images.Points.AwaitReads();
                }
            },
            () =>
                "The engines did not settle: "
                + string.Join(
                    "; ",
                    engines.Select(e =>
                        e.Plan?.Panels[0].Layers is [IndexedPointPlan part, ..]
                            ? $"{part.Switch.Role}, complete {part.SpatialIndex?.IsComplete}, provisional {e.IsProvisional}"
                            : "no point layer"
                    )
                )
        );

    /// <summary>Draws an engine's frame, with a mark or none, the tiles staged before counted as sent, and waits for the reads it asked for.</summary>
    private void Draw(NullBackend backend, PlotEngine engine, bool marked = true)
    {
        backend.Images.Sent();
        engine.RenderFrame(marked ? Mark() : null);
        _ = backend.Images.Points.AwaitReads();
    }

    /// <summary>Draws a frame with a mark and gives it a GPU time of a ratio times its estimate (the fixed term and the plan's last terms).</summary>
    private void Feed(NullBackend backend, PlotEngine engine, double ratio, bool under = false)
    {
        Draw(backend, engine);
        Deliver(backend, engine, ratio, under);
    }

    /// <summary>
    /// Gives the last outermost frame a GPU time of a ratio times the engine's estimate, rounded to the ticks of a time span:
    /// down when asked, so that a ratio of 1 never reads above 1.
    /// </summary>
    private static void Deliver(NullBackend backend, PlotEngine engine, double ratio, bool under = false)
    {
        var ms = ratio * (PredictedTime.Fixed + engine.Plan!.Sharing.Time);
        backend.Deliver(backend.OuterFrame, under ? (Math.Floor(ms * 1e4) / 1e4) - 1e-4 : ms);
    }

    /// <summary>Feeds two frames of 3 and draws: the layer of 6 ms becomes a density by the time.</summary>
    private void Rise(NullBackend backend, PlotEngine engine)
    {
        Feed(backend, engine, 3);
        Feed(backend, engine, 3);
        Draw(backend, engine);
        Assert.Equal((true, DensitySwitch.Reason.Time), (Layer(engine).DrewDensity, Layer(engine).Switch.Why));
    }

    /// <summary>
    /// From a density by the time, moves the clock (1 s by default) and draws, so that the layer goes back on a trial; moves
    /// the trial's time, draws fed 3, and draws: a miss.
    /// </summary>
    private void MissOnce(NullBackend backend, PlotEngine engine, TimeSpan? back = null)
    {
        _clock.Advance(back ?? TimeSpan.FromSeconds(1));
        Draw(backend, engine);
        Assert.True(Layer(engine).Switch.OnTrial, "The layer did not go back on a trial.");
        _clock.Advance(backend.Tick.TrialTime);
        Feed(backend, engine, 3);
        Draw(backend, engine);
        Assert.Equal((true, DensitySwitch.Reason.Time), (Layer(engine).DrewDensity, Layer(engine).Switch.Why));
    }

    /// <summary>Returns a table of a pair of columns (x, y) a layer, each of a count of seeded uniform points over [0, 100]².</summary>
    private DataTable Table(params int[] counts)
    {
        var builder = DataTable.Create();
        for (var layer = 0; layer < counts.Length; layer++)
        {
            var random = new Random(759 + layer);
            var (xs, ys) = (new double[counts[layer]], new double[counts[layer]]);
            for (var i = 0; i < xs.Length; i++)
            {
                (xs[i], ys[i]) = (random.NextDouble() * 100, random.NextDouble() * 100);
            }

            var (x, y) = (Column.Wrap(xs), Column.Wrap(ys));
            _columns.Add(x);
            _columns.Add(y);
            builder = builder.Add($"x{layer}", x).Add($"y{layer}", y);
        }

        return builder.Build();
    }
}
