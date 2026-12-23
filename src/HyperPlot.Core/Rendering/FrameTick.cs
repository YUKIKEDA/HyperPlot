using System.Runtime.InteropServices;

namespace HyperPlot.Rendering;

/// <summary>
/// The tick of a backend (design §8.4, row R3b4): the round of a host's display in which it draws each view of the backend
/// once. The plans that draw with the backend share the GPU, the residency cache, the tick's upload, and the reads in a
/// tick, and this object counts them: one per backend (<see cref="IGpuBackend.Tick"/>), made by the backend, as its
/// <see cref="ResidencyCache"/> is.
/// </summary>
/// <remarks>
/// The tick's number and mark, the cache's frame, the choice to skip, the tick's upload, the number the reads count their
/// requests by, the plan's frame open now, and the ratio that follows the GPU's clock (design §5.5.2 "クロックを追う比", row
/// R3b5) with its ring, its clock, and its values are internal: the engines, the renderers, the plans, the cache, and the
/// backend use them.
/// One thread uses a tick and its backend; the tick does not check the thread.
/// </remarks>
public sealed class FrameTick
{
    /// <summary>
    /// The unfinished outermost frames at which a tick is skipped (design §7.1 "2 つの理由", Issue #677's decision of
    /// 2026-11-29): 1 left the GPU idle between frames and halved the frames one engine drew.
    /// </summary>
    internal const int SkipAt = 2;

    /// <summary>
    /// The pairs of an outermost frame's number and estimate the ring of the clock's ratio holds (design §5.5.2 "環", Issue
    /// #759 decision 12): as many as the backend's timer has query sets.
    /// </summary>
    internal const int Pairs = 128;

    // The ring of the clock's ratio (design §5.5.2 "環"): the outermost frames' numbers and estimates whose GPU times have
    // not come, oldest first, made once at the size of the timer's query sets.
    private readonly long[] _pairFrames = new long[Pairs];
    private readonly double[] _pairEstimates = new double[Pairs];

    // The plans that posted an estimate in the outermost frame open now (design §5.5.2 "比を取るフレーム", decisions 14 and
    // 21): each once, its last post kept on its own entry. The list grows to the most plans of one frame, then allocates
    // nothing.
    private readonly List<ResidencyCache.SharingPlan> _posters = [];

    private long _number;
    private bool _stamped;
    private TimeSpan _stamp;
    private Choice _choice;
    private long _frame;
    private long _frameTick = -1;
    private long _stage;
    private long _staged;
    private ResidencyCache.SharingPlan? _open;
    private bool _clocked;

    // The clock's ratio (design §5.5.2 "上げ下げ", "2 フレームの小さいほうで上げる"): the ring's oldest pair and its count, the
    // round of posts of the open outermost frame, the ratio of the last rise and its time, the last two fed ratios and the
    // times they came, how many of them count, and the flag of a trial that ran out.
    private int _pairOldest;
    private int _pairCount;
    private long _postRound = 1;
    private double _raised = 1;
    private long _raisedAt;
    private double _earlier;
    private double _newer;
    private long _newerAt;
    private int _fed;
    private bool _trialEnded;

    /// <summary>Initializes a new instance of the <see cref="FrameTick"/> class: no tick yet, the cache's frame 0.</summary>
    internal FrameTick() { }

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
    /// with the switch's threshold and the band of the way back, so that a higher value draws a density sooner, and a polar
    /// panel's <see cref="PointDraw.Auto"/> or <see cref="PointDraw.Density"/> layer multiplies the times of its steps by it, so
    /// that a higher value draws fewer points; the times of layers of elements take it the same way
    /// (<see cref="ElementDraw"/>); the plans of every engine and renderer of the backend read the one value. The plans also
    /// multiply it by a ratio that follows the GPU's clock, which only the frames that draw a raw-point
    /// <see cref="PointDraw.Auto"/> layer, a <see cref="PointDraw.Points"/> layer, a polar layer, or a layer of elements
    /// feed: each such layer adds its term at the step it draws to the frame's estimate, which the frame's GPU time is divided by (design §5.5.2
    /// "比を取るフレーム", Issue #806 Decision 5). The cap on the points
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

    /// <summary>
    /// Gets or sets the clock the ratio decays by and the trials and their waits end by (design §5.5.2 "上げ下げ", "時刻と持ち
    /// 主", Issue #759 decision 13): the system's by default; tests set a fake one. Nothing waits on it: a new time takes
    /// effect at the next frame's choice, and asks for no frame.
    /// </summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>
    /// Gets or sets the least estimate of a frame, in ms at the reference machine's speed, from which the frame gives a ratio
    /// (design §5.5.2 "値", decision 27): 4 by default; tests set others.
    /// </summary>
    internal double ClockFloor { get; set; } = 4;

    /// <summary>Gets or sets the time h in which the ratio halves on its way back to 1 (design §5.5.2 "上げ下げ", "値"): 1 s by default; tests set others.</summary>
    internal TimeSpan ClockHalving { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets or sets the time of a trial (design §5.5.2 "試しに戻す", "値"): a layer that went back to raw points in a frame with
    /// a mark gives no ratio for it, and a density by the time in the same length after it is a miss. 1.5 s by default;
    /// tests set others.
    /// </summary>
    internal TimeSpan TrialTime { get; set; } = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Gets or sets the cap of the wait before the next trial, which starts at <see cref="TrialTime"/> and doubles at each
    /// further miss (design §5.5.2 "次に試すまでの間", "値"): 8 s by default; tests set others.
    /// </summary>
    internal TimeSpan WaitCap { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Gets or sets the longest time between the coming of two fed frames that pair for a rise (design §5.5.2 "2 フレームの小
    /// さいほうで上げる", "値", decision 31): 1.5 s by default, apart from <see cref="TrialTime"/>; tests set others.
    /// </summary>
    internal TimeSpan PairWidth { get; set; } = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Gets a value indicating whether the user that entered the tick last passed a mark (design §5.5.2 "クロックを追う比",
    /// decision 10): only its plans multiply the ratio, post their estimates, and try their layers.
    /// </summary>
    internal bool Clocked => _clocked;

    /// <summary>
    /// Gets the ratio that follows the GPU's clock (design §5.5.2 "上げ下げ", decision 16): the last rise, halved each
    /// <see cref="ClockHalving"/> since it, never under 1; 1 before any rise.
    /// </summary>
    internal double ClockRatio => Decayed(Time.GetTimestamp());

    /// <summary>
    /// Gets the ratio the plans of the user drawing now multiply the user's <see cref="GpuTimeScale"/> by (design §5.5.2
    /// "クロックを追う比"): <see cref="ClockRatio"/> for a user that passed a mark, 1 for any other.
    /// </summary>
    internal double UserRatio => _clocked ? ClockRatio : 1;

    /// <summary>Gets the time now on <see cref="Time"/>, which the trials and their waits are read by.</summary>
    internal long Now => Time.GetTimestamp();

    /// <summary>Gets the pairs the ring holds whose times have not come (design §5.5.2 "環"). Tests only.</summary>
    internal int PairsHeld => _pairCount;

    /// <summary>Gets the last fed frame's ratio, or NaN when no fed frame counts (design §5.5.2 "2 フレームの小さいほうで上げる"). Tests and measurements only.</summary>
    internal double LastFed => _fed > 0 ? _newer : double.NaN;

    /// <summary>Gets the ratio of the fed frame before the last, or NaN when fewer than two count. Tests and measurements only.</summary>
    internal double EarlierFed => _fed > 1 ? _earlier : double.NaN;

    /// <summary>
    /// Gets a value indicating whether a layer's trial ran out since the last fed frame (design §5.5.2 "2 フレームの小さいほうで
    /// 上げる", decisions 33 and 36): the next fed frame pairs with the last whatever the time between. Tests only.
    /// </summary>
    internal bool TrialEnded => _trialEnded;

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
        _clocked = stamp is not null;
    }

    /// <summary>
    /// Starts a new tick with no mark (design §8.4 "tick の始め方"): a plan that keeps a cache of its own, which no other
    /// user shares, and the tests of the cache alone. Its plans take the ratio as 1.
    /// </summary>
    internal void Begin()
    {
        Start(null);
        _clocked = false;
    }

    /// <summary>
    /// Posts a plan's estimate for the outermost frame open now, at the end of its choice (design §5.5.2 "比を取るフレーム",
    /// "環", decisions 12, 14, 18, and 21, Issue #806 Decision 5): the terms past the fixed one of its Auto layers on raw
    /// points and of its Points and polar layers at the step each draws, at the reference machine's speed with no scale,
    /// whether it has a layer on raw points, and whether a layer of it draws raw points on a trial. A plan's later post in
    /// the same outermost frame replaces its earlier one. Only a user that passed a mark posts. Allocates nothing once the
    /// list of the posters has grown.
    /// </summary>
    /// <param name="plan">The plan that chose.</param>
    /// <param name="terms">The terms of its layers on raw points, in ms.</param>
    /// <param name="raw">Whether it has a layer on raw points: an Auto layer, or a Points or polar layer at a step that draws.</param>
    /// <param name="trial">Whether one of its layers draws raw points on a trial.</param>
    internal void Post(ResidencyCache.SharingPlan plan, double terms, bool raw, bool trial)
    {
        if (!_clocked)
        {
            return;
        }

        if (plan.PostRound != _postRound)
        {
            plan.PostRound = _postRound;
            _posters.Add(plan);
        }

        (plan.PostTerms, plan.PostRaw, plan.PostTrial) = (terms, raw, trial);
    }

    /// <summary>
    /// Pairs the outermost frame that closes with the estimate its plans posted (design §5.5.2 "環", "比を取るフレーム",
    /// decisions 12 and 14, Issue #806 Decision 5): the fixed term once and every plan's last terms. A frame with no post,
    /// with no layer on raw points, with a layer on a trial, or whose estimate is under <see cref="ClockFloor"/> is not
    /// kept. A full ring lets its oldest pair go. The backend calls it when it closes an outermost frame that saw no loss. Allocates nothing.
    /// </summary>
    /// <param name="frame">The outermost frame's number, as <see cref="GpuFrameTime.Frame"/> will give it.</param>
    internal void Pair(long frame)
    {
        if (_posters.Count == 0)
        {
            return;
        }

        var (estimate, raw, trial) = (PredictedTime.Fixed, false, false);
        foreach (var plan in CollectionsMarshal.AsSpan(_posters))
        {
            (estimate, raw, trial) = (estimate + plan.PostTerms, raw || plan.PostRaw, trial || plan.PostTrial);
        }

        Unpost();
        if (!raw || trial || estimate < ClockFloor)
        {
            return;
        }

        if (_pairCount == Pairs)
        {
            (_pairOldest, _pairCount) = ((_pairOldest + 1) % Pairs, _pairCount - 1);
        }

        var at = (_pairOldest + _pairCount) % Pairs;
        (_pairFrames[at], _pairEstimates[at]) = (frame, estimate);
        _pairCount++;
    }

    /// <summary>
    /// Takes an outermost frame's GPU time that the backend's timer read, one at a time in the order of the frames (design
    /// §5.5.2 "環", "上げ下げ", "2 フレームの小さいほうで上げる"): the pairs older than it go; the frame's own pair gives its
    /// ratio, the time over the estimate, which is fed. The ratio rises to the lesser of the last two fed ratios when that
    /// is above the ratio now. The earlier of the two is dropped when it came more than <see cref="PairWidth"/> before,
    /// unless a trial ran out since it came. Allocates nothing.
    /// </summary>
    /// <param name="time">The frame's number and GPU time.</param>
    internal void Timed(GpuFrameTime time)
    {
        while (_pairCount > 0 && _pairFrames[_pairOldest] < time.Frame)
        {
            (_pairOldest, _pairCount) = ((_pairOldest + 1) % Pairs, _pairCount - 1);
        }

        if (_pairCount == 0 || _pairFrames[_pairOldest] != time.Frame)
        {
            return;
        }

        var ratio = time.Duration.TotalMilliseconds / _pairEstimates[_pairOldest];
        (_pairOldest, _pairCount) = ((_pairOldest + 1) % Pairs, _pairCount - 1);

        var now = Time.GetTimestamp();
        if (_fed > 0 && !_trialEnded && Time.GetElapsedTime(_newerAt, now) > PairWidth)
        {
            _fed = 0;
        }

        (_earlier, _newer, _newerAt, _fed, _trialEnded) = (_newer, ratio, now, Math.Min(_fed + 1, 2), false);
        var least = Math.Min(_earlier, _newer);
        if (_fed == 2 && least > Decayed(now))
        {
            (_raised, _raisedAt) = (least, now);
        }
    }

    /// <summary>
    /// Marks that a layer's trial ran out (design §5.5.2 "2 フレームの小さいほうで上げる", decisions 33 and 36): the next fed
    /// frame pairs with the last fed one whatever the time between. A trial cut short marks nothing.
    /// </summary>
    internal void EndTrial() => _trialEnded = true;

    /// <summary>
    /// Forgets the frames whose times will not come after a device loss (design §5.5.2 "環", decision 37): the ring, the
    /// posts of the open outermost frame, the two fed ratios, and the flag of a trial that ran out. The ratio stays.
    /// </summary>
    internal void Forget()
    {
        Unpost();
        (_pairOldest, _pairCount, _fed, _trialEnded) = (0, 0, 0, false);
    }

    /// <summary>Sets the ratio as a rise to it now would (design §5.5.2 "上げ下げ"), for the tests of where it is multiplied. Tests only.</summary>
    internal void SetRatio(double ratio) => (_raised, _raisedAt) = (ratio, Time.GetTimestamp());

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

    // The ratio at a time (design §5.5.2 "上げ下げ", decision 20): s = max(1, s0 · 2^(−τ / h)), the ratio itself halved, so
    // that it reaches 1 in a finite time.
    private double Decayed(long now) =>
        _raised <= 1 ? 1 : Math.Max(1, _raised * Math.Pow(2, -Time.GetElapsedTime(_raisedAt, now).TotalSeconds / ClockHalving.TotalSeconds));

    // Ends the round of posts of an outermost frame: the next post of any plan starts the next frame's.
    private void Unpost()
    {
        _posters.Clear();
        _postRound++;
    }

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
