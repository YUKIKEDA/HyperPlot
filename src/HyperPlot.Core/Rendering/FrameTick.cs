namespace HyperPlot.Rendering;

/// <summary>
/// The tick of a backend (design §8.4, row R3b4): the round of a host's display in which it draws each view of the backend
/// once. The plans that draw with the backend share the GPU, the residency cache, the tick's upload, and the reads in a
/// tick, and this object counts them: one per backend (<see cref="IGpuBackend.Tick"/>), made by the backend, as its
/// <see cref="ResidencyCache"/> is.
/// </summary>
/// <remarks>
/// The tick's number and mark, the cache's frame, the choice to skip, the tick's upload, the number the reads count their
/// requests by, and the plan's frame open now are internal: the engines, the renderers, the plans, and the cache use them.
/// One thread uses a tick and its backend; the tick does not check the thread.
/// </remarks>
public sealed class FrameTick
{
    /// <summary>
    /// The unfinished outermost frames at which a tick is skipped (design §7.1 "2 つの理由", Issue #677's decision of
    /// 2026-11-29): 1 left the GPU idle between frames and halved the frames one engine drew.
    /// </summary>
    internal const int SkipAt = 2;

    /// <summary>The pairs of a frame's number and estimate the ring holds: the backend's query sets (design §5.5.2 "環").</summary>
    internal const int Pairs = 128;

    /// <summary>The most fed ratios the rise reads (spike #784's buffer).</summary>
    internal const int MaxRiseFrames = 3;

    /// <summary>The plans whose last terms an outermost frame keeps apart (Issue #759 decision 21); more share one slot. Spike #778.</summary>
    internal const int Posters = 8;

    private readonly long[] _pairFrames = new long[Pairs];
    private readonly double[] _pairEstimates = new double[Pairs];
    private readonly object?[] _posters = new object?[Posters];
    private readonly double[] _posterTerms = new double[Posters];
    private readonly byte[] _posterKinds = new byte[Posters];
    private readonly double[] _fed = new double[MaxRiseFrames];
    private int _fedNext;
    private int _fedCount;
    private long _number;
    private bool _stamped;
    private TimeSpan _stamp;
    private Choice _choice;
    private long _frame;
    private long _frameTick = -1;
    private long _stage;
    private long _staged;
    private ResidencyCache.SharingPlan? _open;

    // The ratio that follows the GPU's clock (design §5.5.2 "クロックを追う比", row R3b5, spike Issue #767): the ring of the
    // outermost frames' numbers and estimates whose times have not come, the estimate the plans of the open outermost frame
    // posted, and the ratio of the last raise with the time it was raised at.
    private int _pairOldest;
    private int _pairCount;
    private int _posted;
    private double _raised = 1;
    private long _raisedAt;

    /// <summary>Initializes a new instance of the <see cref="FrameTick"/> class: no tick yet, the cache's frame 0.</summary>
    internal FrameTick() { }

    /// <summary>
    /// Gets or sets the clock the ratio decays by (design §5.5.2 "上げ下げ", Issue #759 decision 13): the system's; tests set
    /// a fake one.
    /// </summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>
    /// Gets or sets a value indicating whether the user drawing now is a RenderFrame with a mark (design §5.5.2 "クロックを追う
    /// 比", decision 10): only its plans read the ratio and post their estimates. Set by each user when it enters.
    /// </summary>
    internal bool Clocked { get; set; }

    /// <summary>Gets or sets the floor of a frame's estimate, in ms, under which a frame gives no ratio (spike #767's candidate).</summary>
    internal double ClockFloor { get; set; }

    /// <summary>Gets or sets the time in seconds in which the ratio halves on its way back to 1 (spike #767's candidate).</summary>
    internal double ClockHalving { get; set; } = 1;

    /// <summary>Gets or sets a value indicating whether the ratio is followed at all: false is the form of main (spike #767's control).</summary>
    internal bool ClockFollows { get; set; } = true;

    /// <summary>
    /// Gets or sets the time W in seconds in which a layer that went back to raw points gives no ratio (Issue #759 decision
    /// 18, design §5.5.2 "試しに戻す", spike #778's candidate); 0 tries nothing (the safe side, decision 7's form).
    /// </summary>
    internal double TrialSeconds { get; set; }

    /// <summary>Gets or sets the cap in seconds of the wait before the next trial, which doubles at each trial that fails (decision 18, spike #778's candidate).</summary>
    internal double WaitCap { get; set; }

    /// <summary>
    /// Gets or sets the fed frames whose least ratio a rise takes (Issue #759 decision 25, spike #784): 2 by default, 1 for
    /// the form of spike #783, up to <see cref="MaxRiseFrames"/>.
    /// </summary>
    internal int RiseFrames { get; set; } = 2;

    /// <summary>Gets the trials started so far. Spike #778 only.</summary>
    internal long Trials { get; private set; }

    /// <summary>Gets the trials missed so far: the layer became a density by the tick's time in the watch after its W. Spike #778 only.</summary>
    internal long TrialsFailed { get; private set; }

    /// <summary>Gets the clock the trials read, in ticks of <see cref="Time"/>.</summary>
    internal long Now => Time.GetTimestamp();

    /// <summary>Gets the ticks of <see cref="Time"/> in the given seconds.</summary>
    internal long TicksOf(double seconds) => (long)(seconds * Time.TimestampFrequency);

    /// <summary>Gets the time the clock's stage took so far, in ticks of <see cref="TimeProvider.System"/>. Spike #767 only.</summary>
    internal long ClockTicks { get; private set; }

    /// <summary>Gets the bytes the clock's stage allocated so far on its thread. Spike #767 only.</summary>
    internal long ClockBytes { get; private set; }

    /// <summary>Gets the frames whose time gave a ratio so far. Spike #767 only.</summary>
    internal long ClockSamples { get; private set; }

    /// <summary>Gets the ratio the last time that came gave (time ÷ estimate), whether or not it raised. Spike #767 only.</summary>
    internal double LastClockSample { get; private set; } = double.NaN;

    /// <summary>
    /// Gets the ratio that follows the GPU's clock (design §5.5.2 "クロックを追う比"), at least 1: the last raise, halved each
    /// <see cref="ClockHalving"/> seconds since it, never under 1.
    /// </summary>
    internal double ClockRatio
    {
        get
        {
            var started = TimeProvider.System.GetTimestamp();
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var ratio = Decayed(Time.GetTimestamp());
            Spent(started, bytes);
            return ratio;
        }
    }

    /// <summary>
    /// Posts a plan's estimate for the open outermost frame (design §5.5.2 "比を取るフレーム", decisions 14, 18, and 21): the
    /// terms past the fixed one of its Auto layers on raw points, whether it has such a layer, and whether one of them is on
    /// a trial. A plan that decides again in the same outermost frame replaces its last post; the plans of one outermost
    /// frame add theirs, the fixed term counts once, and a frame with a layer on a trial gives no ratio.
    /// </summary>
    /// <param name="plan">The plan that posts, which identifies its post in the frame.</param>
    /// <param name="terms">The terms of its Auto layers on raw points, before any scale.</param>
    /// <param name="raw">Whether it has an Auto layer on raw points.</param>
    /// <param name="trial">Whether one of those layers is on a trial.</param>
    internal void Post(object plan, double terms, bool raw, bool trial)
    {
        if (!Clocked || !ClockFollows)
        {
            return;
        }

        var kind = (byte)(
            trial ? 2
            : raw ? 1
            : 0
        );
        var at = 0;
        while (at < _posted && !ReferenceEquals(_posters[at], plan))
        {
            at++;
        }

        if (at == _posted)
        {
            if (_posted == Posters)
            {
                // More plans than slots share the last one, added rather than replaced.
                at = Posters - 1;
                (_posterTerms[at], _posterKinds[at]) = (_posterTerms[at] + terms, Math.Max(_posterKinds[at], kind));
                return;
            }

            _posters[at] = plan;
            _posted++;
        }

        (_posterTerms[at], _posterKinds[at]) = (terms, kind);
    }

    /// <summary>Counts a trial that started or one that failed (spike #778's counts).</summary>
    internal void CountTrial(bool failed)
    {
        if (failed)
        {
            TrialsFailed++;
        }
        else
        {
            Trials++;
        }
    }

    /// <summary>
    /// Pairs the outermost frame that closes with the estimate posted in it (design §5.5.2 "環", decision 12): a frame with
    /// none, or one under the floor, is not kept. A full ring lets its oldest pair go.
    /// </summary>
    /// <param name="frame">The number of the outermost frame (<see cref="GpuFrameTime.Frame"/>).</param>
    internal void Pair(long frame)
    {
        if (_posted == 0)
        {
            return;
        }

        var started = TimeProvider.System.GetTimestamp();
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        var (estimate, raw, trial) = (PredictedTime.Fixed, false, false);
        for (var i = 0; i < _posted; i++)
        {
            (estimate, raw, trial) = (
                _posterKinds[i] == 1 ? estimate + _posterTerms[i] : estimate,
                raw || _posterKinds[i] == 1,
                trial || _posterKinds[i] == 2
            );
        }

        Array.Clear(_posters, 0, _posted);
        _posted = 0;
        if (raw && !trial && estimate >= ClockFloor)
        {
            if (_pairCount == Pairs)
            {
                (_pairOldest, _pairCount) = ((_pairOldest + 1) % Pairs, _pairCount - 1);
            }

            var at = (_pairOldest + _pairCount) % Pairs;
            (_pairFrames[at], _pairEstimates[at]) = (frame, estimate);
            _pairCount++;
        }

        Spent(started, bytes);
    }

    /// <summary>
    /// Takes a frame's GPU time that the timer read (design §5.5.2 "環", "上げ下げ"): the pairs older than it go, and its own
    /// pair's ratio raises the ratio at once when it is above the ratio now.
    /// </summary>
    internal void Timed(GpuFrameTime time)
    {
        if (_pairCount == 0)
        {
            return;
        }

        var started = TimeProvider.System.GetTimestamp();
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        while (_pairCount > 0 && _pairFrames[_pairOldest] < time.Frame)
        {
            (_pairOldest, _pairCount) = ((_pairOldest + 1) % Pairs, _pairCount - 1);
        }

        if (_pairCount > 0 && _pairFrames[_pairOldest] == time.Frame)
        {
            var ratio = time.Duration.TotalMilliseconds / _pairEstimates[_pairOldest];
            (_pairOldest, _pairCount) = ((_pairOldest + 1) % Pairs, _pairCount - 1);
            (LastClockSample, ClockSamples) = (ratio, ClockSamples + 1);

            // Issue #759 decision 25 (spike #784): the ratio rises to the least of the last RiseFrames fed ratios, so that
            // one frame whose time jumps does not raise it.
            (_fed[_fedNext], _fedNext, _fedCount) = (ratio, (_fedNext + 1) % MaxRiseFrames, Math.Min(_fedCount + 1, MaxRiseFrames));
            var least = ratio;
            for (var i = 1; i < Math.Min(RiseFrames, _fedCount); i++)
            {
                least = Math.Min(least, _fed[(_fedNext - 1 - i + MaxRiseFrames) % MaxRiseFrames]);
            }

            var now = Time.GetTimestamp();
            if (least > Decayed(now))
            {
                (_raised, _raisedAt) = (least, now);
            }
        }

        Spent(started, bytes);
    }

    /// <summary>Empties the ring after a device loss (design §5.5.2 "環"): the ratio stays.</summary>
    internal void Forget()
    {
        Array.Clear(_posters);
        (_pairOldest, _pairCount, _posted) = (0, 0, 0);
    }

    /// <summary>Starts the ratio again at 1 with an empty ring, for the next candidate of spike #767. Spike only.</summary>
    internal void ResetClock()
    {
        Forget();
        (_raised, _raisedAt, _fedCount, _fedNext) = (1, 0, 0, 0);
    }

    private double Decayed(long now)
    {
        if (!ClockFollows || _raised <= 1)
        {
            return 1;
        }

        var seconds = Time.GetElapsedTime(_raisedAt, now).TotalSeconds;
        return Math.Max(1, _raised * Math.Pow(2, -seconds / ClockHalving));
    }

    /// <summary>Adds the time and the bytes of a part of the clock's stage since the given readings (spike #767's counts).</summary>
    internal void Spent(long started, long bytes)
    {
        ClockBytes += GC.GetAllocatedBytesForCurrentThread() - bytes;
        ClockTicks += TimeProvider.System.GetTimestamp() - started;
    }

    /// <summary>The choice of a tick for the engines that pass its mark (design §8.4 "飛ばすもの").</summary>
    private enum Choice
    {
        /// <summary>No engine that passes the mark has read the count in the tick yet.</summary>
        None = 0,

        /// <summary>The tick draws.</summary>
        Draw = 1,

        /// <summary>The tick is skipped by every engine that passes its mark and has drawn a frame before.</summary>
        Skip = 2,
    }

    /// <summary>
    /// Gets or sets how much longer this machine's GPU takes to draw raw points than the reference machine's (design §5.5.2
    /// "ほかの機械", §8.4 "倍率"): 1, the default, for the reference machine (an RTX 3060 Ti); 2.0 for a GPU half as fast. A
    /// point layer drawn with <see cref="PointDraw.Auto"/> multiplies its predicted GPU time by it before comparing the time
    /// with the switch's threshold and the band of the way back, so that a higher value draws a density sooner; the plans of
    /// every engine and renderer of the backend read the one value. The cap on the points
    /// (<see cref="PointLayerSpec.DensityThreshold"/>) and the budget's condition take no scale. A plan reads a new value at
    /// its next frame, which records the plot again and judges each layer's remembered drawing by the new times; setting it
    /// asks no engine for a frame. Set it from the thread that uses the backend.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or not above 0; the value stays.</exception>
    public double GpuTimeScale
    {
        get;
        set
        {
            PredictedTime.CheckScale(value);
            field = value;
        }
    } = 1;

    /// <summary>Gets the number of the current tick: 0 before the first, then 1 more for each tick started (design §8.4 "tick の始め方").</summary>
    internal long Number => _number;

    /// <summary>Gets the mark that started the current tick, or null for a tick started with none (design §8.4 "tick の始め方").</summary>
    internal TimeSpan? Stamp => _stamped ? _stamp : null;

    /// <summary>
    /// Gets the number of the cache's frame: the tick the plans last drew in (design §8.4 "計画のフレーム", §5.5.2 "tick の数え
    /// 方"). What is asked for in it is not let go of for another in it, whichever plan asked.
    /// </summary>
    internal long Frame => _frame;

    /// <summary>
    /// Gets the number the reads count their requests by (design §8.4 "tick の中の段", §5.5.2 "読みの場所"): one more at
    /// each frame of the cache and at each stage of a tick, a round of a render that waits or a frame drawn again with the
    /// same mark. A read asked for that the stage before did not ask for again is withdrawn when a stage starts.
    /// </summary>
    internal long Stage => _stage;

    /// <summary>
    /// Gets the bytes the current tick staged to send, every plan's that drew in it (design §8.4 "1 tick の送り", §5.5.2 "1
    /// tick に送る量"): what <see cref="ResidencyCache.FrameUpload"/> bounds. A send does not take it back; a new tick starts
    /// it at 0.
    /// </summary>
    internal long BytesThisTick => _staged;

    /// <summary>Gets a value indicating whether a plan's frame is open (design §8.4 "計画のフレーム"). Tests only.</summary>
    internal bool PlanFrameOpen => _open is not null;

    /// <summary>
    /// Gets a value indicating whether the current tick's choice is to skip (design §8.4 "飛ばすもの"): false before an engine
    /// that passes the mark chose. Tests only.
    /// </summary>
    internal bool Skips => _choice == Choice.Skip;

    /// <summary>
    /// Enters a user into the tick (design §8.4 "tick の始め方"): an engine's frame or a headless render. A mark other than
    /// the current tick's, or any mark when the current tick has none, starts a new tick of that mark; the same mark joins
    /// the current tick. With no mark, a user already in the current tick starts a new tick with no mark, whatever the
    /// current tick's; one not in it joins. Searches nothing, and allocates nothing.
    /// </summary>
    /// <param name="tick">The user's last tick, 0 before its first; set to the tick it is in.</param>
    /// <param name="stamp">The host's mark of its display tick, compared for equality only; null for none.</param>
    /// <exception cref="InvalidOperationException">
    /// A plan's frame is open, the user's own or another's (design §8.4 "再入"): the user's Render would be inside a Render
    /// on the same thread, as from a user's <see cref="HyperPlot.IScale"/>. The check comes before the entry, so that the
    /// open plan's tick, its choice, and its upload count stay as they are. The rounds of a render that waits do not enter
    /// again: they are stages of the frame they opened.
    /// </exception>
    internal void Enter(ref long tick, TimeSpan? stamp)
    {
        if (_open is not null)
        {
            throw Reentered();
        }

        if (stamp is { } mark ? !_stamped || mark != _stamp : tick == _number)
        {
            Start(stamp);
        }

        tick = _number;
    }

    /// <summary>
    /// Starts a new tick with no mark (design §8.4 "tick の始め方"): a plan that keeps a cache of its own, which no other
    /// user shares, and the tests of the cache alone.
    /// </summary>
    internal void Begin() => Start(null);

    /// <summary>
    /// Returns whether the current tick is skipped, for an engine that passes the mark (design §8.4 "飛ばすもの"): the first
    /// such engine in the tick reads the backend's unfinished outermost frames and chooses, skipping at <see cref="SkipAt"/>
    /// or more; the others take its choice without reading. A read that sees the device lost throws, and leaves the tick
    /// unchosen, so that the next engine reads again. Allocates nothing.
    /// </summary>
    /// <param name="backend">The backend whose frames are counted: the tick's.</param>
    /// <returns>True when the tick is skipped.</returns>
    /// <exception cref="GpuDeviceLostException">The count's read saw the device lost; no choice is made.</exception>
    internal bool Choose(IGpuBackend backend)
    {
        if (_choice == Choice.None)
        {
            _choice = backend.FramesInFlight >= SkipAt ? Choice.Skip : Choice.Draw;
        }

        return _choice == Choice.Skip;
    }

    /// <summary>
    /// Opens a plan's frame (design §8.4 "計画のフレーム"): at the start of the plan's Render, before its scan, closed by the
    /// scope's <see cref="PlanFrame.Dispose"/> at its end, an exception included. A plan whose frame is open already opens
    /// nothing more: a round of a render that waits is a stage of the same frame. Allocates nothing.
    /// </summary>
    /// <param name="plan">The plan: a plot's alone or a figure's.</param>
    /// <returns>The scope that closes the frame; a scope that closes nothing when the plan's frame was open already.</returns>
    /// <exception cref="InvalidOperationException">
    /// Another plan's frame is open: a Render of a plan of the backend inside another's, on the same thread (design §8.4
    /// "再入"). Nothing of the open plan changes.
    /// </exception>
    internal PlanFrame Open(ResidencyCache.SharingPlan plan)
    {
        if (_open is null)
        {
            _open = plan;
            return new PlanFrame(this, plan);
        }

        if (ReferenceEquals(_open, plan))
        {
            return default;
        }

        throw Reentered();
    }

    /// <summary>
    /// Returns whether a plan's frame that starts now moves the cache to its next frame (design §8.4 "計画のフレーム"): the
    /// first plan's frame of a tick that is not skipped, and the very first, does; a later one of the same tick joins.
    /// Marks the frame moved for the tick.
    /// </summary>
    internal bool MovesFrame()
    {
        if (_frameTick == _number || (_choice == Choice.Skip && _frame > 0))
        {
            return false;
        }

        _frameTick = _number;
        return true;
    }

    /// <summary>Moves the cache to its next frame (design §5.5.2 "tick の数え方"): the reads count a new stage too.</summary>
    internal void MoveFrame()
    {
        _frame++;
        _stage++;
    }

    /// <summary>Starts a stage in the tick (design §8.4 "tick の中の段"): the reads count anew; the cache's frame stays.</summary>
    internal void MoveStage() => _stage++;

    /// <summary>
    /// Counts bytes staged in the current tick (<see cref="BytesThisTick"/>). A page staged and let go of before it was sent
    /// stays counted: the tick's upload never grows past <see cref="ResidencyCache.FrameUpload"/> by it.
    /// </summary>
    internal void Count(long bytes) => _staged += bytes;

    /// <summary>Closes a plan's frame that the plan opened (<see cref="PlanFrame.Dispose"/>).</summary>
    internal void Close(ResidencyCache.SharingPlan plan)
    {
        if (ReferenceEquals(_open, plan))
        {
            _open = null;
        }
    }

    private static InvalidOperationException Reentered() =>
        new(
            "A Render of the backend started while a plan's frame was open on the same thread: a Render inside a Render, its own or another's, as from a user's IScale (design §8.4)."
        );

    // A new tick: its mark, no choice yet, and nothing staged (design §8.4 "1 tick の送り"). The cache's frame moves only when
    // a plan's frame starts in it.
    private void Start(TimeSpan? stamp)
    {
        _number++;
        (_stamped, _stamp) = stamp is { } mark ? (true, mark) : (false, default);
        _choice = Choice.None;
        _staged = 0;
    }

    /// <summary>
    /// The scope of a plan's frame (design §8.4 "計画のフレーム"): its <see cref="Dispose"/> closes the frame it opened, and
    /// the default closes nothing. Allocates nothing, as <see cref="FrameScope"/>.
    /// </summary>
    internal readonly struct PlanFrame(FrameTick tick, ResidencyCache.SharingPlan plan) : IDisposable
    {
        /// <summary>Closes the plan's frame; nothing for the default.</summary>
        public void Dispose() => tick?.Close(plan);
    }
}
