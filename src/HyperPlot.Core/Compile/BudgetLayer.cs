using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// A layer whose drawing the frame's budget chooses (design §5.5.2 "tick の時間の和", §5.5.3 "塗る画素と記録の時間"): what
/// <see cref="PointBudget"/> reads of a point layer on the index path (<see cref="DensitySwitch"/>) and of a layer of rects,
/// segments, bars, rules, or error bars (<see cref="ElementLayer"/>), whether it draws a density, why, and its trial after
/// it went back.
/// </summary>
/// <remarks>One thread at a time: the frame's. Nothing here allocates.</remarks>
/// <param name="layer">The layer's number in the spec of the plans' making: a tie of the budget is broken by it.</param>
internal abstract class BudgetLayer(int layer)
{
    /// <summary>
    /// The share of each threshold under which a layer drawn as a density goes back to raw points (design §5.5.2
    /// "入れ替わりを抑える"): of <see cref="PointLayerSpec.DensityThreshold"/>, of <see cref="PredictedTime.Threshold"/>, and
    /// of the budget.
    /// </summary>
    internal const double Back = 0.8;

    // The layer's trial after it went back from a density in a frame with a mark (design §5.5.2 "試しに戻す"): whether it is
    // on a trial and when it started, whether the watch after the trial in which a density by the time is a miss is on, the wait before the next
    // trial and when it started, and whether that wait is on. The times are of the tick's clock (FrameTick.Time).
    private bool _onTrial;
    private long _trialStart;
    private bool _watching;
    private TimeSpan _wait;
    private long _waitStart;
    private bool _waiting;

    /// <summary>How a layer takes part in the frame's choice (design §5.5.2 "予算", "重なる層の和").</summary>
    internal enum Share
    {
        /// <summary>The layer reads no condition and draws no page: a density, or no full snapshot scanned.</summary>
        None,

        /// <summary>A <see cref="PointDraw.Points"/> layer: its bytes are in the budget's sum, and nothing changes its drawing.</summary>
        Counted,

        /// <summary>
        /// An <see cref="PointDraw.Auto"/> layer that scanned a full snapshot: in the sums of its panels, which choose its
        /// drawing from the last one, and then in the budget's sum while it draws raw points.
        /// </summary>
        Summed,
    }

    /// <summary>
    /// The condition that made an <see cref="PointDraw.Auto"/> layer a density, which its way back reads (design §5.5.2 "密度
    /// に替わった理由", Issue #759 decision 23).
    /// </summary>
    internal enum Reason
    {
        /// <summary>No density yet, or the spec changed since and the remembered drawing was forgotten.</summary>
        None,

        /// <summary>
        /// A condition of the time: the layer's predicted time, or the tick's sum of the times. The way back compares the
        /// panel's count with the threshold itself.
        /// </summary>
        Time,

        /// <summary>The cap on the points (a panel's sum of the counts) or the budget. The way back compares the count with 0.8 times the threshold.</summary>
        CountOrBudget,
    }

    /// <summary>Gets the layer's number in the spec of the plans' making.</summary>
    public int Layer => layer;

    /// <summary>Gets the number of the layer's plot in its figure, 0 for a plot alone, as the frame's scan entered it.</summary>
    public int Plot { get; private protected set; }

    /// <summary>Gets a value indicating whether the layer draws a density this frame. Valid after <see cref="PointBudget.Decide"/>.</summary>
    public bool Density { get; private protected set; }

    /// <summary>
    /// Gets the bytes the layer needs as raw points this frame (design §5.5.2 "予算"): the parts' that scanned a full
    /// snapshot, summed, whatever the layer draws; 0 for a <see cref="PointDraw.Density"/> layer, whose scan walks no cell.
    /// </summary>
    public long Needed { get; private protected set; }

    /// <summary>Gets how the layer takes part in the choice of the frame it last read its conditions for.</summary>
    internal Share Role { get; private protected set; }

    /// <summary>
    /// Gets the predicted time of drawing the layer as raw points the last choice read, in ms, times the machine's
    /// <see cref="RecordContext.GpuTimeScale"/>: the user's <see cref="FrameTick.GpuTimeScale"/> times the clock's ratio in a
    /// frame with a mark (design §5.5.2 "クロックを追う比"); 0 when it read none.
    /// </summary>
    internal double LastTime { get; private protected set; }

    /// <summary>
    /// Gets the terms of the predicted time past the fixed one, at the reference machine's speed (not times the time scale),
    /// which the tick's sum adds (<see cref="PredictedTime.Terms(double, double, double, double, double, double)"/>).
    /// </summary>
    internal double Terms { get; private protected set; }

    /// <summary>Gets the same terms with four times the largest bin.</summary>
    internal double TermsAtFour { get; private protected set; }

    /// <summary>Gets the machine's time scale the layer was entered with, which the tick's sum takes (design §5.5.2 "ほかの機械").</summary>
    internal double TimeScale { get; private protected set; } = 1;

    /// <summary>
    /// Gets a value indicating whether a <see cref="Share.Summed"/> layer drew a density in the last frame and so may go
    /// back this frame (design §5.5.2 "重なる層の和" "戻り"), rather than be made a density.
    /// </summary>
    internal bool WasDensity { get; private protected set; }

    /// <summary>Gets a value indicating whether every panel's counts' sum of the layer has let it go back so far this frame.</summary>
    internal bool MayReturn { get; private protected set; }

    /// <summary>
    /// Gets the condition that last made the layer a density (design §5.5.2 "密度に替わった理由"): kept until it becomes one
    /// again, through a new <see cref="FrameTick.GpuTimeScale"/> too; <see cref="Reason.None"/> after a new spec.
    /// </summary>
    internal Reason Why { get; private protected set; }

    /// <summary>Gets a value indicating whether the layer is on a trial (design §5.5.2 "試しに戻す"). Tests only.</summary>
    internal bool OnTrial => _onTrial;

    /// <summary>
    /// Gets the wait before the next trial after the last miss (design §5.5.2 "次に試すまでの間"): zero before any miss and
    /// after a hit. Tests only.
    /// </summary>
    internal TimeSpan Wait => _wait;

    /// <summary>
    /// Gets the time the frame's own thread takes to record the layer element by element, in ms, which the tick's sum adds
    /// after the GPU's times took their scale (design §5.5.3 "塗る画素と記録の時間"); 0 for a point layer.
    /// </summary>
    internal double CpuTime { get; private protected set; }

    /// <summary>
    /// Gets a value indicating whether the last recording of a layer that is a density drew its elements in place of a
    /// picture not made yet: such a frame's GPU time is not that of the estimate, and gives no ratio.
    /// </summary>
    internal virtual bool StandsIn => false;

    /// <summary>Reads the layer's conditions for the frame it was entered in, and returns how it takes part in the choice.</summary>
    /// <param name="frame">The cache's stage.</param>
    internal abstract Share Gather(long frame);

    /// <summary>
    /// Returns the terms of the predicted time past the fixed one, in ms and with no scale, of a <see cref="Share.Counted"/>
    /// layer as it is drawn; null when it draws nothing.
    /// </summary>
    /// <param name="perHalving">The steps a halving (<see cref="ResidencyCache.StepsPerHalving"/>).</param>
    internal abstract double? DrawnTerms(int perHalving);

    /// <summary>Sets a <see cref="Share.Counted"/> layer's step from the frame's share of the bytes; nothing for a layer without pages.</summary>
    /// <param name="share">The share of the frame.</param>
    /// <param name="perHalving">The steps a halving.</param>
    /// <param name="band">The share that goes up a step.</param>
    internal virtual void Thin(double share, int perHalving, double band) { }

    /// <summary>
    /// Takes the drawing that the layer to be replaced has in a frame, and its trial and its wait, before a layer that stands by
    /// is scanned aside (design §4.8 "伸びる表"): a table that grows makes the layer again more often than a wait lasts.
    /// </summary>
    /// <param name="layer">The choice of the layer drawn, chosen for the frame.</param>
    /// <param name="frame">The cache's frame.</param>
    internal virtual void Follow(BudgetLayer layer, long frame) =>
        (_onTrial, _trialStart, _watching, _wait, _waitStart, _waiting) = (
            layer._onTrial,
            layer._trialStart,
            layer._watching,
            layer._wait,
            layer._waitStart,
            layer._waiting
        );

    /// <summary>
    /// Chooses the drawing of a layer that stands by, after its scan aside: the frame's budget has chosen without it (design
    /// §4.8 "伸びる表"). Nothing for a layer that takes the choice of the one drawn.
    /// </summary>
    /// <param name="frame">The cache's stage.</param>
    internal virtual void ChooseAside(long frame) { }

    /// <summary>
    /// Makes a layer on raw points a density this frame: a panel's counts, the tick's times, or the budget's sum is over its
    /// threshold. The condition is the layer's reason until it becomes a density again (design §5.5.2 "密度に替わった理由").
    /// </summary>
    /// <param name="reason">The condition: <see cref="Reason.Time"/> for the tick's times, the other for the counts or the budget.</param>
    internal void Hold(Reason reason) => (Density, Why) = (true, reason);

    /// <summary>Makes a layer that drew a density in the last frame draw raw points this frame: its panels' counts, the tick's times, and the budget let it go back.</summary>
    internal void Release() => Density = false;

    /// <summary>Keeps the layer from going back this frame: one of its panels' counts' sums with it as raw points does not let it.</summary>
    internal void Bar() => MayReturn = false;

    /// <summary>
    /// Keeps a density in the wait after a missed trial from going back, in a frame with a mark (design §5.5.2 "次に試すまでの
    /// 間"): within the wait it stays a density even when the way back lets it; after it, the wait is over.
    /// </summary>
    /// <param name="tick">The backend's tick, whose clock the wait is read by.</param>
    /// <param name="now">The time of the frame's choice on the tick's clock.</param>
    internal void StayInWait(FrameTick tick, long now)
    {
        if (!_waiting || Role != Share.Summed || !Density || !WasDensity)
        {
            return;
        }

        if (tick.Time.GetElapsedTime(_waitStart, now) < _wait)
        {
            MayReturn = false;
        }
        else
        {
            _waiting = false;
        }
    }

    /// <summary>
    /// Follows the layer's trial after the frame's choice, in a frame with a mark (design §5.5.2 "試しに戻す", "外れと当たり",
    /// "次に試すまでの間", Issue #759 decisions 18, 33, and 36). A density that went back to raw points starts a trial of
    /// <see cref="FrameTick.TrialTime"/>, whatever the ratio. A trial whose time ran out marks the tick
    /// (<see cref="FrameTick.EndTrial"/>) and starts the watch of the same length: a density by the time in it is a miss,
    /// which waits <see cref="FrameTick.TrialTime"/> at the first miss and twice the last wait at each further one, up to
    /// <see cref="FrameTick.WaitCap"/>; raw points through it are a hit, after which the next wait is the first again. A
    /// density during the trial cuts it short and marks nothing; one by the count or the budget is neither a miss nor a hit.
    /// </summary>
    /// <param name="tick">The backend's tick, which holds the values and the clock.</param>
    /// <param name="now">The time of the frame's choice on the tick's clock.</param>
    /// <returns>Whether the layer draws raw points on a trial this frame, which keeps the frame from giving a ratio.</returns>
    internal bool Follow(FrameTick tick, long now)
    {
        var trial = tick.TrialTime;
        if (_onTrial && tick.Time.GetElapsedTime(_trialStart, now) >= trial)
        {
            (_onTrial, _watching) = (false, true);
            tick.EndTrial();
        }

        if (Role != Share.Summed)
        {
            return _onTrial && !Density;
        }

        if (Density)
        {
            // Made a density this frame: during the trial it cuts the trial short; in the watch by the time, a miss.
            if (!WasDensity)
            {
                if (_onTrial)
                {
                    _onTrial = false;
                }
                else if (_watching && Why == Reason.Time && tick.Time.GetElapsedTime(_trialStart, now) < 2 * trial)
                {
                    _wait = _wait == TimeSpan.Zero ? trial : TimeSpan.FromTicks(Math.Min(2 * _wait.Ticks, tick.WaitCap.Ticks));
                    (_waiting, _waitStart) = (true, now);
                }

                _watching = false;
            }

            return false;
        }

        if (WasDensity)
        {
            (_onTrial, _trialStart, _watching) = (true, now, false);
            return true;
        }

        if (_watching && tick.Time.GetElapsedTime(_trialStart, now) >= 2 * trial)
        {
            (_wait, _watching) = (TimeSpan.Zero, false);
        }

        return _onTrial;
    }

    /// <summary>Cuts a trial, its watch, and its wait short, for a layer whose spec asks for another drawing.</summary>
    private protected void ForgetTrial() => (_onTrial, _watching, _waiting, _wait) = (false, false, false, TimeSpan.Zero);
}
