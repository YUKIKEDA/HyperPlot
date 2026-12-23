using System.Numerics;
using System.Runtime.InteropServices;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// The drawing of one point layer on the index path (design §5.5.2 "`Auto` の切り替え"): raw points or density, chosen once
/// a frame for all its parts, those of every facet panel included, from what each part's scan before the recording found
/// (<see cref="IndexedPointPlan.Scan"/>): the upper counts of the points the parts draw, summed (on a clamping axis with the
/// points piled at the view's edges, design §5.5.2 "クランプする軸"), the largest bin, the greatest
/// of the parts', and the bytes the parts need as raw points, summed. <see cref="PointBudget"/> sets the counts against
/// the threshold summed over the <see cref="PointDraw.Auto"/> layers of each panel, the predicted times summed over the
/// tick (design §5.5.2 "tick の時間の和"), and the bytes against the budget with every other layer's.
/// </summary>
/// <remarks>One thread at a time: the frame's. After the parts' list has grown, a frame allocates nothing.</remarks>
/// <param name="layer">The layer's number in the spec of the plans' making: a tie of the budget is broken by it.</param>
internal sealed class DensitySwitch(int layer)
{
    /// <summary>
    /// The share of each threshold under which a layer drawn as a density goes back to raw points (design §5.5.2
    /// "入れ替わりを抑える"): of <see cref="PointLayerSpec.DensityThreshold"/>, of <see cref="PredictedTime.Threshold"/>, and
    /// of the budget.
    /// </summary>
    internal const double Back = 0.8;

    private readonly List<IndexedPointPlan> _parts = [];
    private long _frame = -1;
    private long _entered = -1;
    private PointDraw _draw;
    private long _threshold = -1;
    private bool _density;
    private PointLayerSpec? _point;
    private float _scale;
    private double _timeScale = 1;

    // Whether the layer is in a polar plot (row R3e2), entered with its frame, and the steps a halving of the cache then.
    private bool _polar;
    private int _perHalving = 1;

    // The load a test sets in place of the parts' scans (SetLoad), or null.
    private (long Points, double Rho)? _load;

    // The markers' diameter in physical pixels a Points or polar layer read last, for its terms at the step it draws.
    private double _diameter;

    // What the panels' and the tick's sums read of the layer this frame (design §5.5.2 "重なる層の和", "tick の時間の和"): its
    // two terms of the predicted time, with the largest bin and with four times it, whether it drew a density in the last
    // frame, and whether every panel of the layer lets it go back.
    private double _terms;
    private double _termsAtFour;
    private bool _wasDensity;
    private bool _mayReturn;

    // Why the layer became a density (design §5.5.2 "密度に替わった理由", Issue #759 decision 23), and its trial after it
    // went back to raw points in a frame with a mark (design §5.5.2 "試しに戻す"): whether it is on a trial and when it
    // started, whether the watch after the trial in which a density by the time is a miss is on, the wait before the next
    // trial and when it started, and whether that wait is on. The times are of the tick's clock (FrameTick.Time).
    private Reason _reason;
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
    public int Plot { get; private set; }

    /// <summary>Gets a value indicating whether the layer draws a density this frame. Valid after <see cref="Choose"/>.</summary>
    public bool Density => _density;

    /// <summary>
    /// Gets the bytes the layer needs as raw points this frame (design §5.5.2 "予算"): the parts' that scanned a full
    /// snapshot, summed, whatever the layer draws; 0 for a <see cref="PointDraw.Density"/> layer, whose scan walks no cell.
    /// </summary>
    public long Needed { get; private set; }

    /// <summary>Gets how the layer takes part in the choice of the frame it last read its conditions for.</summary>
    internal Share Role { get; private set; }

    /// <summary>
    /// Gets the upper count of the points the layer draws the last choice read, summed over the parts: those in the view, and
    /// on a clamping axis those it piles at the view's edges too (design §5.5.2 "クランプする軸" "数え方").
    /// </summary>
    internal long LastCount { get; private set; }

    /// <summary>
    /// Gets the upper count of the view itself and the points piled at its corners and along its edges the last choice read,
    /// summed over the parts (design §5.5.2 "クランプする軸" "数え方", "端の山"): the count and 0 and 0 when no axis clamps.
    /// Tests only.
    /// </summary>
    internal (long InView, long Corner, long Edge) LastCounts { get; private set; }

    /// <summary>Gets the <see cref="PointLayerSpec.DensityThreshold"/> the last choice read.</summary>
    internal long Threshold => _threshold;

    /// <summary>Gets the largest bin the last choice read, the greatest of the parts', in points a physical pixel. Tests only.</summary>
    internal double LastLargestBin { get; private set; }

    /// <summary>
    /// Gets the predicted time of drawing the layer as raw points the last choice read, in ms, times the machine's
    /// <see cref="RecordContext.GpuTimeScale"/>: the user's <see cref="FrameTick.GpuTimeScale"/> times the clock's ratio in a
    /// frame with a mark (design §5.5.2 "クロックを追う比"); 0 when it read none.
    /// </summary>
    internal double LastTime { get; private set; }

    /// <summary>Gets the predicted time the last choice read with four times the largest bin, in ms, times the machine's scale. Tests only.</summary>
    internal double LastTimeAtFourBins { get; private set; }

    /// <summary>
    /// Gets the terms of the predicted time past the fixed one, at the reference machine's speed (not times the time scale),
    /// which the tick's sum adds (<see cref="PredictedTime.Terms(double, double, double, double, double, double)"/>).
    /// </summary>
    internal double Terms => _terms;

    /// <summary>Gets the same terms with four times the largest bin.</summary>
    internal double TermsAtFour => _termsAtFour;

    /// <summary>Gets the machine's time scale the layer was entered with, which the tick's sum takes (design §5.5.2 "ほかの機械").</summary>
    internal double TimeScale => _timeScale;

    /// <summary>
    /// Gets a value indicating whether a <see cref="Share.Summed"/> layer drew a density in the last frame and so may go
    /// back this frame (design §5.5.2 "重なる層の和" "戻り"), rather than be made a density.
    /// </summary>
    internal bool WasDensity => _wasDensity;

    /// <summary>Gets a value indicating whether every panel's counts' sum of the layer has let it go back so far this frame.</summary>
    internal bool MayReturn => _mayReturn;

    /// <summary>
    /// Gets the condition that last made the layer a density (design §5.5.2 "密度に替わった理由"): kept until it becomes one
    /// again, through a new <see cref="FrameTick.GpuTimeScale"/> too; <see cref="Reason.None"/> after a new spec.
    /// </summary>
    internal Reason Why => _reason;

    /// <summary>Gets a value indicating whether the layer is on a trial (design §5.5.2 "試しに戻す"). Tests only.</summary>
    internal bool OnTrial => _onTrial;

    /// <summary>
    /// Gets the wait before the next trial after the last miss (design §5.5.2 "次に試すまでの間"): zero before any miss and
    /// after a hit. Tests only.
    /// </summary>
    internal TimeSpan Wait => _wait;

    /// <summary>
    /// Gets the step a <see cref="PointDraw.Points"/> layer draws at (design §5.5.2 "`Points` と予算" "段"): 0 for every
    /// point, up to <see cref="PointPages.LeastStep"/>, or past it for none; −1 before a choice set one, and after the layer's
    /// drawing changed. The parts' recordings take it; an Auto layer is never thinned.
    /// </summary>
    public int Step { get; private set; } = -1;

    /// <summary>
    /// Gets the time step of a polar <see cref="PointDraw.Auto"/> or <see cref="PointDraw.Density"/> layer (design §5.5.2
    /// "予算と時間の段" "時間の段", row R3e2): the step of the predicted time, from 0 for every point to
    /// <see cref="PointPages.LeastStep"/>; −1 before a full scan set one, and after the layer's drawing changed. Every other
    /// layer has none.
    /// </summary>
    public int TimeStep { get; private set; } = -1;

    /// <summary>
    /// Gets the step a polar layer or a <see cref="PointDraw.Points"/> layer draws at (design §5.5.2 "描く段"): the greater,
    /// that of fewer points, of its <see cref="Step"/> and its <see cref="TimeStep"/>, 0 for neither.
    /// </summary>
    public int DrawnStep => Math.Max(0, Math.Max(Step, TimeStep));

    /// <summary>
    /// Returns the terms of the predicted time past the fixed one, in ms, of a <see cref="Share.Counted"/> layer at the step
    /// it draws, s of its count and of its largest bin (design §5.5.2 "比を取るフレーム", Issue #806 Decision 5): the
    /// reference machine's, no scale; null at the step past the least, which draws no point.
    /// </summary>
    /// <param name="perHalving">The steps a halving (<see cref="ResidencyCache.StepsPerHalving"/>).</param>
    internal double? DrawnTerms(int perHalving)
    {
        var step = DrawnStep;
        if (step > PointPages.LeastStep(perHalving))
        {
            return null;
        }

        var share = PointPages.Fraction(step, perHalving);
        var (inView, corner, edge) = LastCounts;
        return PredictedTime.Terms(share * LastCount, share * inView, share * corner, share * edge, _diameter, share * LastLargestBin);
    }

    /// <summary>
    /// Sets a <see cref="PointDraw.Points"/> layer's step from the frame's share of the budget (design §5.5.2 "`Points` と予算"
    /// "段の帯と、f が飛ぶ所"): the step of the largest fraction at most the share at the first choice, and when the share
    /// falls under the step's fraction; a step of more points only once 0.8 times the share reaches the fraction of the step
    /// above, the step of the largest fraction at most that.
    /// </summary>
    /// <param name="share">The share f of the frame: the room left over the bytes every plan's Points layers need.</param>
    /// <param name="perHalving">The steps a halving (<see cref="ResidencyCache.StepsPerHalving"/>).</param>
    /// <param name="band">The share of f that goes up a step (<see cref="ResidencyCache.StepBand"/>, 0.8).</param>
    internal void Thin(double share, int perHalving, double band)
    {
        var at = PointPages.StepFor(share, perHalving);
        var up = PointPages.StepFor(band * share, perHalving);
        Step =
            Step < 0 || at > Step ? at
            : up < Step ? up
            : Step;
    }

    /// <summary>Adds a part of the layer, of any panel.</summary>
    public void Add(IndexedPointPlan part) => _parts.Add(part);

    /// <summary>
    /// Enters the layer into its frame's budget (<see cref="RecordContext.Budget"/>) when a part is scanned: once a frame,
    /// with the spec, the scale, and the machine's time scale its drawing is chosen by and its plot's number, and once a
    /// panel, the panel being scanned (<see cref="RecordContext.PanelNumber"/>), whose sums it takes part in.
    /// </summary>
    public void Enter(RecordContext context, PointLayerSpec point)
    {
        var frame = context.Images.Stage;
        if (_entered != frame)
        {
            (_entered, _point, _scale, _timeScale, Plot) = (frame, point, context.Scale, context.GpuTimeScale, context.Plot);
            (_polar, _perHalving) = (context.Polar, context.Images.StepsPerHalving);
            context.Budget.Enter(this);
        }

        context.Budget.EnterPanel(this, context.Plot, context.PanelNumber);
    }

    /// <summary>
    /// Returns the drawing of the layer for a frame (design §5.5.2 "`Auto` の切り替え", "予算"): the one the frame's budget
    /// chose for every layer before any recorded, or, for a frame whose budget did not choose, the one the time and the
    /// count give alone (<see cref="Next"/>).
    /// </summary>
    /// <returns>Whether the layer draws a density this frame.</returns>
    public bool Choose(RecordContext context, PointLayerSpec point)
    {
        var frame = context.Images.Stage;
        if (frame != _frame && Gather(frame, point, context.Scale, context.GpuTimeScale) == Share.Summed)
        {
            _density = Next(_wasDensity, LastCount, _threshold, LastTime, LastTimeAtFourBins, _reason == Reason.Time);
            if (_density && !_wasDensity)
            {
                _reason = LastCount > _threshold ? Reason.CountOrBudget : Reason.Time;
            }
        }

        return _density;
    }

    /// <summary>
    /// Takes the drawing and the step that the layer to be replaced has in a frame, and what they came from: a layer that
    /// stands by gets ready what it will draw, and the budget's next choice goes on from there (design §4.8 "伸びる表").
    /// </summary>
    /// <param name="drawn">The choice of the layer drawn, chosen for the frame.</param>
    /// <param name="frame">The cache's frame.</param>
    internal void Follow(DensitySwitch drawn, long frame) =>
        (_frame, _draw, _threshold, _density, _reason, Step, TimeStep) = (
            frame,
            drawn._draw,
            drawn._threshold,
            drawn._density,
            drawn._reason,
            drawn.Step,
            drawn.TimeStep
        );

    /// <summary>
    /// Reads the layer's conditions for the frame it was entered in, from the spec and the scales entered with it; a
    /// <see cref="Share.Summed"/> layer keeps the last frame's drawing until its panels and the budget choose.
    /// </summary>
    internal Share Gather(long frame) => Gather(frame, _point!, _scale, _timeScale);

    /// <summary>
    /// Makes a layer on raw points a density this frame: a panel's counts, the tick's times, or the budget's sum is over its
    /// threshold. The condition is the layer's reason until it becomes a density again (design §5.5.2 "密度に替わった理由").
    /// </summary>
    /// <param name="reason">The condition: <see cref="Reason.Time"/> for the tick's times, the other for the counts or the budget.</param>
    internal void Hold(Reason reason) => (_density, _reason) = (true, reason);

    /// <summary>Makes a layer that drew a density in the last frame draw raw points this frame: its panels' counts, the tick's times, and the budget let it go back.</summary>
    internal void Release() => _density = false;

    /// <summary>Keeps the layer from going back this frame: one of its panels' counts' sums with it as raw points does not let it.</summary>
    internal void Bar() => _mayReturn = false;

    /// <summary>
    /// Keeps a density in the wait after a missed trial from going back, in a frame with a mark (design §5.5.2 "次に試すまでの
    /// 間"): within the wait it stays a density even when the way back lets it; after it, the wait is over.
    /// </summary>
    /// <param name="tick">The backend's tick, whose clock the wait is read by.</param>
    /// <param name="now">The time of the frame's choice on the tick's clock.</param>
    internal void StayInWait(FrameTick tick, long now)
    {
        if (!_waiting || Role != Share.Summed || !_density || !_wasDensity)
        {
            return;
        }

        if (tick.Time.GetElapsedTime(_waitStart, now) < _wait)
        {
            _mayReturn = false;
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
            return _onTrial && !_density;
        }

        if (_density)
        {
            // Made a density this frame: during the trial it cuts the trial short; in the watch by the time, a miss.
            if (!_wasDensity)
            {
                if (_onTrial)
                {
                    _onTrial = false;
                }
                else if (_watching && _reason == Reason.Time && tick.Time.GetElapsedTime(_trialStart, now) < 2 * trial)
                {
                    _wait = _wait == TimeSpan.Zero ? trial : TimeSpan.FromTicks(Math.Min(2 * _wait.Ticks, tick.WaitCap.Ticks));
                    (_waiting, _waitStart) = (true, now);
                }

                _watching = false;
            }

            return false;
        }

        if (_wasDensity)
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

    /// <summary>
    /// Sets what a frame's choice reads of an <see cref="PointDraw.Auto"/> layer, as a full scan would leave it: for tests
    /// of the panels' and the tick's sums at counts no test's data reaches (the points' term of 9e6 points and more in
    /// view). Tests only.
    /// </summary>
    /// <param name="count">The upper count of the points in the view.</param>
    /// <param name="threshold">The layer's <see cref="PointLayerSpec.DensityThreshold"/>.</param>
    /// <param name="terms">The terms of the predicted time past the fixed one, in ms.</param>
    /// <param name="termsAtFour">The same with four times the largest bin.</param>
    /// <param name="density">Whether the layer draws a density in the frame so far.</param>
    /// <param name="wasDensity">Whether the layer drew a density in the last frame.</param>
    /// <param name="timeScale">The machine's time scale.</param>
    /// <param name="plot">The number of the layer's plot in its figure.</param>
    /// <param name="reason">The condition that made the layer a density; null keeps the one it has.</param>
    internal void SetSums(
        long count,
        long threshold,
        double terms,
        double termsAtFour,
        bool density,
        bool wasDensity,
        double timeScale = 1,
        int plot = 0,
        Reason? reason = null
    )
    {
        (Role, LastCount, _threshold, _terms, _termsAtFour, _timeScale, Plot) = (Share.Summed, count, threshold, terms, termsAtFour, timeScale, plot);
        (LastTime, LastTimeAtFourBins) = (timeScale * (PredictedTime.Fixed + terms), timeScale * (PredictedTime.Fixed + termsAtFour));
        (_density, _wasDensity, _mayReturn, _reason) = (density, wasDensity, true, reason ?? _reason);
    }

    /// <summary>
    /// Sets the load a polar layer's time step reads in place of its parts' scans (design §5.5.2 "予算と時間の段"): for tests
    /// of the steps at loads no test's data reaches, as <see cref="SetSums"/> is for the sums. Tests only.
    /// </summary>
    /// <param name="points">The points of the cells the layer draws: n times 1e7.</param>
    /// <param name="rho">ρ, in points a square physical pixel.</param>
    internal void SetLoad(long points, double rho) => _load = (points, rho);

    /// <summary>
    /// Returns the drawing of an <see cref="PointDraw.Auto"/> layer after a frame by the time and the count (design §5.5.2
    /// "`Auto` の切り替え", "入れ替わりを抑える", "水準が替わるところ"): from raw points, a density when the upper count passes
    /// the threshold or the predicted time reaches <see cref="PredictedTime.Threshold"/> (<see cref="Raises"/>); from a
    /// density, raw points only when the count is under 0.8 times the threshold, the time under 0.8 times its threshold, and
    /// the time with four times the largest bin under its threshold (<see cref="Lowers"/>), the count at most the threshold
    /// itself for a layer the time made a density. A layer with no decision yet comes from raw points. The budget's
    /// condition comes after (<see cref="PointBudget"/>).
    /// </summary>
    /// <param name="density">Whether the layer drew a density in the last frame.</param>
    /// <param name="count">The upper count of the points the layer draws, summed over the parts.</param>
    /// <param name="threshold">The layer's <see cref="PointLayerSpec.DensityThreshold"/>.</param>
    /// <param name="time">The predicted time, in ms (<see cref="PredictedTime.Fixed"/> plus <see cref="PredictedTime.Terms(double, double, double, double, double, double)"/>), times the machine's time scale.</param>
    /// <param name="timeAtFourBins">The predicted time with four times the largest bin, in ms, times the machine's time scale.</param>
    /// <param name="byTime">Whether a condition of the time made the density (design §5.5.2 "密度に替わった理由").</param>
    internal static bool Next(bool density, long count, long threshold, double time, double timeAtFourBins, bool byTime = false) =>
        density ? !Lowers(count, threshold, time, timeAtFourBins, byTime) : Raises(count, threshold, time);

    /// <summary>
    /// Returns whether a layer's count and predicted time alone (<see cref="Next"/>, for a frame whose budget did not choose), make raw
    /// points a density: the count passes the threshold, or the time reaches <see cref="PredictedTime.Threshold"/>.
    /// </summary>
    internal static bool Raises(long count, long threshold, double time) => count > threshold || PredictedTime.Reaches(time);

    /// <summary>
    /// Returns whether a layer's count and predicted times alone (<see cref="Next"/>), let a
    /// density go back to raw points: the count under 0.8 times the threshold, or at most the threshold for a density the
    /// time made (<see cref="CountLets"/>), and the times under their bounds (<see cref="PredictedTime.Clears"/>).
    /// </summary>
    internal static bool Lowers(long count, long threshold, double time, double timeAtFourBins, bool byTime = false) =>
        CountLets(count, threshold, byTime) && PredictedTime.Clears(time, timeAtFourBins);

    /// <summary>
    /// Returns the predicted time of drawing a polar layer at a step (design §5.5.2 "予算と時間の段" "時間の段"): T̂_s = 1.56 +
    /// 6.11 s n + 0.0690 s n A (s ρ)^0.37 ms, s the step's share of each block's points, times the machine's time scale.
    /// </summary>
    /// <param name="step">The step, from 0 to <see cref="PointPages.LeastStep"/>.</param>
    /// <param name="points">The points of the cells the layer draws, summed over its parts: n times 1e7.</param>
    /// <param name="diameter">The markers' diameter in physical pixels.</param>
    /// <param name="rho">ρ, in points a square physical pixel.</param>
    /// <param name="timeScale">The machine's time scale: the user's times the clock's ratio.</param>
    /// <param name="perHalving">The steps a halving (<see cref="ResidencyCache.StepsPerHalving"/>).</param>
    internal static double StepTime(int step, long points, double diameter, double rho, double timeScale, int perHalving)
    {
        var share = PointPages.Fraction(step, perHalving);
        return timeScale * (PredictedTime.Fixed + PredictedTime.Terms(share * points, share * points, 0, 0, diameter, share * rho));
    }

    /// <summary>
    /// Returns a polar layer's time step for a frame (design §5.5.2 "予算と時間の段" "時間の段", Issue #806 Decision 3). With
    /// no step yet, the largest share whose predicted time is under <see cref="PredictedTime.Threshold"/>. From a step whose
    /// time reaches it, the same. From one under it, the largest share above whose time is under 0.8 times the threshold
    /// and whose time with four times ρ is under the threshold (<see cref="PredictedTime.Clears"/>), as the way back of an
    /// <see cref="PointDraw.Auto"/> layer; the step stays when none is. Where no step is under the threshold, the least,
    /// 1/512: the time step alone never draws no point.
    /// </summary>
    /// <param name="current">The layer's step, or −1 for none yet.</param>
    /// <param name="points">The points of the cells the layer draws.</param>
    /// <param name="diameter">The markers' diameter in physical pixels.</param>
    /// <param name="rho">ρ, in points a square physical pixel.</param>
    /// <param name="timeScale">The machine's time scale: the user's times the clock's ratio.</param>
    /// <param name="perHalving">The steps a halving (<see cref="ResidencyCache.StepsPerHalving"/>).</param>
    internal static int NextTimeStep(int current, long points, double diameter, double rho, double timeScale, int perHalving)
    {
        var least = PointPages.LeastStep(perHalving);

        // The time grows with the share, so the steps under the threshold are those from the first one under it on.
        if (current < 0 || PredictedTime.Reaches(StepTime(current, points, diameter, rho, timeScale, perHalving)))
        {
            for (var step = 0; step < least; step++)
            {
                if (!PredictedTime.Reaches(StepTime(step, points, diameter, rho, timeScale, perHalving)))
                {
                    return step;
                }
            }

            return least;
        }

        for (var step = 0; step < current; step++)
        {
            var time = StepTime(step, points, diameter, rho, timeScale, perHalving);
            var timeAtFour = StepTime(step, points, diameter, PredictedTime.LevelJump * rho, timeScale, perHalving);
            if (PredictedTime.Clears(time, timeAtFour))
            {
                return step;
            }
        }

        return current;
    }

    /// <summary>
    /// Returns whether a count lets a density go back (design §5.5.2 "入れ替わりを抑える", "密度に替わった理由" "戻り", Issue
    /// #759 decision 23): at most the threshold for a density a condition of the time made, under 0.8 times it for one the
    /// count or the budget made. Every comparison of a count with the bound of the way back goes through here.
    /// </summary>
    /// <param name="count">The count with the layer as raw points: its own, or its panel's sum.</param>
    /// <param name="threshold">The threshold: the layer's, or the least of its panel's.</param>
    /// <param name="byTime">Whether a condition of the time made the density.</param>
    internal static bool CountLets(long count, long threshold, bool byTime) => byTime ? count <= threshold : count < threshold * Back;

    /// <summary>
    /// Reads the layer's conditions for a frame, once a frame (design §5.5.2 "`Auto` の切り替え", "入れ替わりを抑える"): for
    /// <see cref="PointDraw.Auto"/>, the summed upper count and the predicted times of the parts the frame scanned on a full
    /// snapshot, with the last drawing kept for the panels' and the tick's sums to choose from (<see cref="PointBudget"/>, or
    /// <see cref="Next"/> alone in <see cref="Choose"/>); <see cref="PointDraw.Points"/> and <see cref="PointDraw.Density"/>
    /// read nothing. A frame in which no part scanned a full snapshot predicts no time and keeps the last drawing: raw points
    /// for a layer with no decision yet. Returns how the layer takes part in the frame's choice, which <see cref="Role"/>
    /// keeps.
    /// </summary>
    /// <param name="frame">The cache's frame.</param>
    /// <param name="point">The layer's spec.</param>
    /// <param name="scale">The scale from DIPs to physical pixels, which the markers' diameter takes.</param>
    /// <param name="timeScale">The machine's time scale (<see cref="RecordContext.GpuTimeScale"/>), which the times and the tick's sum take.</param>
    private Share Gather(long frame, PointLayerSpec point, float scale, double timeScale) => Role = Read(frame, point, scale, timeScale);

    /// <summary>Reads the layer's conditions for a frame: the work of <see cref="Gather(long, PointLayerSpec, float, double)"/>.</summary>
    private Share Read(long frame, PointLayerSpec point, float scale, double timeScale)
    {
        _frame = frame;
        Needed = 0;

        // A new drawing or threshold forgets the last frame's choice: the layer is counted again from raw points, with no
        // reason (design §5.5.2 "密度に替わった理由" "持つ間"), and its trial is cut short without marking the tick (Issue
        // #759 decision 36), its watch and its wait with it.
        if (point.Draw != _draw || point.DensityThreshold != _threshold)
        {
            (Step, TimeStep) = point.Draw != _draw ? (-1, -1) : (Step, TimeStep);
            (_draw, _threshold, _density, _reason) = (point.Draw, point.DensityThreshold, false, Reason.None);
            (_onTrial, _watching, _waiting, _wait) = (false, false, false, TimeSpan.Zero);
        }

        var (count, largest, needed, full) = (0L, 0.0, 0L, false);
        var (inView, corner, edge) = (0L, 0L, 0L);
        var (squares, sized) = (0.0, false);
        foreach (var part in CollectionsMarshal.AsSpan(_parts))
        {
            if (part.ScannedFull(frame))
            {
                (count, largest, needed, full) = (
                    count + part.ScannedCount,
                    Math.Max(largest, part.ScannedLargestBin),
                    needed + part.NeededBytes,
                    true
                );
                (inView, corner, edge) = (inView + part.ScannedInView, corner + part.ScannedCorner, edge + part.ScannedEdge);
                squares += (part.MeanSquaredDiameter ?? ((double)point.Size * point.Size)) * part.ScannedCount;
                sized |= part.MeanSquaredDiameter is not null;
            }
        }

        // The markers' diameter in physical pixels, as the recording scales it: of points with a size each, the one whose
        // square is the mean of the squares, since the times take the markers' area (design §5.5.2 "行 R3d2 のエンコードの列").
        var diameter = (sized && count > 0 ? (float)Math.Sqrt(squares / count) : point.Size) * scale;

        // A polar layer has no density (design §5.5.2 "索引の道の polar" "予算の役", row R3e2): whatever its drawing, it is
        // counted in the budget as a Points layer, out of the panels' and the tick's sums; an Auto or a Density one also
        // has its time step. Its count is the points of the cells it draws and its largest bin is ρ (Issue #806 Decision 7).
        if (_polar)
        {
            (count, largest) = _load ?? (count, largest);
            (_density, Needed, _terms, _termsAtFour, LastCount, LastLargestBin) = (false, needed, 0, 0, count, largest);
            LastCounts = (count, 0, 0);
            if (!full)
            {
                (LastTime, LastTimeAtFourBins) = (0, 0);
                return Share.None;
            }

            _diameter = diameter;
            TimeStep = point.Draw == PointDraw.Points ? -1 : NextTimeStep(TimeStep, count, diameter, largest, timeScale, _perHalving);
            (LastTime, LastTimeAtFourBins) =
                TimeStep < 0
                    ? (0, 0)
                    : (
                        StepTime(TimeStep, count, diameter, largest, timeScale, _perHalving),
                        StepTime(TimeStep, count, diameter, PredictedTime.LevelJump * largest, timeScale, _perHalving)
                    );
            return Share.Counted;
        }

        // A Points layer's count and largest bin are an Auto layer's (Issue #806 Decision 6): the clock's estimate takes its
        // terms at the step it draws.
        if (point.Draw != PointDraw.Auto)
        {
            (_density, Needed, LastCount, LastLargestBin, _diameter) = (point.Draw == PointDraw.Density, needed, count, largest, diameter);
            LastCounts = (inView, corner, edge);
            return _density || !full ? Share.None : Share.Counted;
        }

        // A frame in which no part scanned a full snapshot reads no condition and keeps the drawing: a layer with no
        // decision yet stays on raw points, and one that drew a density stays one (design §5.5.2 "入れ替わりを抑える").
        if (!full)
        {
            (LastCount, LastLargestBin, LastTime, LastTimeAtFourBins, LastCounts) = (0, 0, 0, 0, (0, 0, 0));
            return Share.None;
        }

        // Both times are this machine's: the reference machine's times the scale (design §5.5.2 "ほかの機械"); the count and
        // the budget take no scale.
        (_terms, _termsAtFour) = (
            PredictedTime.Terms(count, inView, corner, edge, diameter, largest),
            PredictedTime.Terms(count, inView, corner, edge, diameter, PredictedTime.LevelJump * largest)
        );
        LastCounts = (inView, corner, edge);
        (LastCount, LastLargestBin, LastTime, LastTimeAtFourBins, Needed) = (
            count,
            largest,
            timeScale * (PredictedTime.Fixed + _terms),
            timeScale * (PredictedTime.Fixed + _termsAtFour),
            needed
        );
        (_wasDensity, _mayReturn) = (_density, true);
        return Share.Summed;
    }
}

/// <summary>
/// The choice over the point layers that draw with one residency cache in a frame (design §5.5.2 "重なる層の和", "予算", "替
/// える順", "入れ替わりを抑える", "tick の時間の和"), made once before any layer records. First each panel's sum of the upper
/// counts of the points in view of the <see cref="PointDraw.Auto"/> layers that lie over one another in it, against the
/// least <see cref="PointLayerSpec.DensityThreshold"/>; over it, raw layers become densities, the most points first. Then
/// the tick's sum of the predicted times: the terms of every raw Auto layer of the drawing plan, a figure's plots all in
/// it, and the other plans' last terms, the fixed term counted once a tick, times the drawing plan's time scale, against
/// <see cref="PredictedTime.Threshold"/>; over it, the drawing plan's raw layers become densities, the longest time first.
/// Then the budget: the sum of the bytes of the density and raster tiles the last frame used and the bytes every layer
/// that draws raw points needs, those of a figure's other plots and the other plans' last raw bytes too, against the
/// cache's budget; over it, the Auto layers on raw points become densities, the one that needs the most bytes first, until
/// the sum is within it. Last the way back: the drawing plan lets back at most one density a frame, the shortest time
/// first, whose panels' counts with it as raw points, whose tick's sums with it as raw points, and whose bytes, leaving
/// the budget's sum under 0.8 times the budget, all let it. The residency cache has one (design §5.5.2 "キャッシュを分け合う
/// 計画"), which each plan that draws with the cache, a plot alone or a figure of all its plots, begins in its frame: only
/// the drawing plan's layers change.
/// </summary>
/// <remarks>One thread at a time: the frame's. After its lists have grown, a frame allocates nothing.</remarks>
internal sealed class PointBudget
{
    private readonly List<DensitySwitch> _entered = [];
    private readonly List<PanelLayer> _panels = [];
    private readonly List<DensitySwitch> _members = [];
    private readonly List<DensitySwitch> _raw = [];
    private long _stage = -1;

    // The plan that draws (design §5.5.2 "予算の並び"): the layers entered are its own.
    private ResidencyCache.SharingPlan? _plan;

    /// <summary>Gets the sum of the bytes the last choice left against the budget; a frame with no layer entered leaves it. Tests and measurements only.</summary>
    internal long LastSum { get; private set; }

    /// <summary>Gets the number of panels whose sums the last choice read. Tests only.</summary>
    internal int LastPanels { get; private set; }

    /// <summary>
    /// Gets the time the last choice took (<see cref="Decide"/>: the panels' counts, the tick's sum, the budget, and the way
    /// back), in ticks of <see cref="TimeProvider.System"/>: the stage the measurements of design §9 time. Measurements only.
    /// </summary>
    internal long DecideTicks { get; private set; }

    /// <summary>Gets the sum of the other plans' raw bytes the last choice counted (design §5.5.2 "ほかの計画の最後の値"); a frame with no layer entered leaves it. Tests only.</summary>
    internal long LastOthers { get; private set; }

    /// <summary>
    /// Gets the sum of the other plans' last terms of the predicted times the last choice counted (design §5.5.2 "tick の時間の
    /// 和", ΣU), in ms at the reference machine's speed; a frame with no layer entered leaves it. Tests and measurements only.
    /// </summary>
    internal double LastOthersTime { get; private set; }

    /// <summary>
    /// Gets the tick's sum of the predicted times the last choice left (design §5.5.2 "tick の時間の和"): the fixed term, the
    /// terms of the drawing plan's Auto layers on raw points, and the other plans' last terms, times the drawing plan's time
    /// scale; a frame with no layer entered leaves it. Tests and measurements only.
    /// </summary>
    internal double LastTickTime { get; private set; }

    /// <summary>
    /// Gets the share f of the <see cref="PointDraw.Points"/> layers the last choice found (design §5.5.2 "`Points` と予算"
    /// "f"): infinity when no Points layer needs a byte; a frame with no layer entered leaves it. Tests and measurements only.
    /// </summary>
    internal double LastShare { get; private set; } = double.PositiveInfinity;

    /// <summary>
    /// Gets the time the last choice took for the share of the Points layers and their steps (part of <see cref="DecideTicks"/>),
    /// in ticks of <see cref="TimeProvider.System"/>: the stage the measurements of design §9 time. Measurements and tests
    /// only.
    /// </summary>
    internal long ShareTicks { get; private set; }

    /// <summary>
    /// Begins a plan's frame of the cache (design §5.5.2 "予算の並び"): the layers entered so far, an earlier plan's of the
    /// same frame or of an earlier frame, are let go of, and the layers entered from now on are the plan's.
    /// </summary>
    /// <param name="plan">The drawing plan.</param>
    /// <param name="stage">The stage of the cache's frame the plan draws in (<see cref="ResidencyCache.Stage"/>).</param>
    public void Begin(ResidencyCache.SharingPlan plan, long stage)
    {
        _entered.Clear();
        _panels.Clear();
        (_plan, _stage) = (plan, stage);
    }

    /// <summary>Enters a layer the drawing plan scanned in its frame.</summary>
    public void Enter(DensitySwitch layer) => _entered.Add(layer);

    /// <summary>
    /// Enters a layer entered this frame (<see cref="Enter"/>) into the sums of a panel of its plot, once for the parts of
    /// one panel scanned one after another.
    /// </summary>
    public void EnterPanel(DensitySwitch layer, int plot, int panel)
    {
        if (_panels.Count > 0 && _panels[^1] is var last && last.Plot == plot && last.Panel == panel && ReferenceEquals(last.Layer, layer))
        {
            return;
        }

        _panels.Add(new PanelLayer(plot, panel, layer));
    }

    /// <summary>
    /// Chooses the drawing of every layer the drawing plan entered in the cache's current frame, before any of them records:
    /// by the panels' sums of the counts, then by the tick's sum of the times over them and the other plans' last terms,
    /// then by the budget over them and the other plans' last raw bytes, then the way back; and keeps the plan's own raw
    /// bytes and terms for the other plans' choices. In a frame with a mark, the densities in their waits stay, and the
    /// trials are followed (design §5.5.2 "試しに戻す"). Last it posts the plan's estimate for the clock's ratio
    /// (<see cref="FrameTick.Post"/>). A frame with no layer entered chooses nothing, and the plan's raw bytes and terms are 0.
    /// </summary>
    public void Decide(ResidencyCache cache)
    {
        if (cache.Stage != _stage)
        {
            return;
        }

        var frame = cache.Frame;

        // A frame with no layer entered draws no raw point: the plan's raw bytes and terms are 0, and the values the tests
        // read stay the last choice's.
        if (_entered.Count == 0)
        {
            if (_plan is { } drawing)
            {
                (drawing.Auto, drawing.Points, drawing.Time, drawing.TimeAtFour) = (0, 0, 0, 0);
                cache.Tick.Post(drawing, 0, raw: false, trial: false);
            }

            return;
        }

        var started = TimeProvider.System.GetTimestamp();
        _raw.Clear();

        // The tiles every plan used in the frame before, and what each other plan that is not quiet drew as raw points at
        // its last choice, in this frame or the one before (design §5.5.2 "キャッシュを分け合う計画" "予算の合計", "tick の時間
        // の和"): its Auto layers' bytes and its Points layers' apart, for the share of the Points layers, and its Auto layers'
        // terms of the times, with the largest bins and with four times them.
        var (othersAuto, othersPoints, othersTime, othersTimeAtFour) = (0L, 0L, 0.0, 0.0);
        foreach (var plan in cache.Plans)
        {
            if (plan != _plan && plan.Frame >= frame - 1)
            {
                (othersAuto, othersPoints, othersTime, othersTimeAtFour) = (
                    othersAuto + plan.Auto,
                    othersPoints + plan.Points,
                    othersTime + plan.Time,
                    othersTimeAtFour + plan.TimeAtFour
                );
            }
        }

        (LastOthers, LastOthersTime) = (othersAuto + othersPoints, othersTime);
        var sum = cache.TileBytesLastFrame + LastOthers;
        foreach (var layer in CollectionsMarshal.AsSpan(_entered))
        {
            if (layer.Gather(_stage) == DensitySwitch.Share.Counted)
            {
                sum += layer.Needed;
            }
        }

        // The panels of the frame in the order of their plot and number, a panel's layers in their order and each once: the
        // counts' sum of each, before the tick's sum of the times reads the layers left (design §5.5.2 "替える層と順").
        var panels = CollectionsMarshal.AsSpan(_panels);
        panels.Sort(
            static (a, b) =>
                a.Plot != b.Plot ? a.Plot.CompareTo(b.Plot)
                : a.Panel != b.Panel ? a.Panel.CompareTo(b.Panel)
                : a.Layer.Layer.CompareTo(b.Layer.Layer)
        );
        var count = 0;
        for (var start = 0; start < panels.Length; count++)
        {
            start = Members(panels, start);
            Raise(CollectionsMarshal.AsSpan(_members));
        }

        LastPanels = count;
        var entered = CollectionsMarshal.AsSpan(_entered);
        RaiseTime(entered, othersTime);

        foreach (var layer in entered)
        {
            if (layer.Role == DensitySwitch.Share.Summed && !layer.Density)
            {
                sum += layer.Needed;
                _raw.Add(layer);
            }
        }

        // Over the budget: the Auto layers on raw points become densities, the most bytes first, ties by the plot's and the
        // layer's numbers, until the sum is within it.
        if (sum > cache.Budget)
        {
            var raw = CollectionsMarshal.AsSpan(_raw);
            raw.Sort(static (a, b) => a.Needed != b.Needed ? b.Needed.CompareTo(a.Needed) : First(a, b));
            foreach (var layer in raw)
            {
                sum -= layer.Needed;
                layer.Hold(DensitySwitch.Reason.CountOrBudget);
                if (sum <= cache.Budget)
                {
                    break;
                }
            }
        }

        // The way back: each panel's counts with a density as raw points, read for every density of the panel; then the one
        // density of the plan, the shortest time first, whose panels all let it, whose tick's sums with it let it, and whose
        // bytes leave the sum under 0.8 times the budget.
        for (var start = 0; start < panels.Length; )
        {
            start = Members(panels, start);
            Qualify(CollectionsMarshal.AsSpan(_members));
        }

        // A frame with a mark keeps a density in its wait after a missed trial (design §5.5.2 "次に試すまでの間"); a frame
        // with none sees no wait (decision 10).
        var tick = cache.Tick;
        var now = tick.Clocked ? tick.Now : 0;
        if (tick.Clocked)
        {
            foreach (var layer in entered)
            {
                layer.StayInWait(tick, now);
            }
        }

        if (Nominate(entered, othersTime, othersTimeAtFour, (cache.Budget * DensitySwitch.Back) - sum) is { } back)
        {
            sum += back.Needed;
            back.Release();
        }

        // The trials, in a frame with a mark only (design §5.5.2 "試しに戻す", "印のない使い手"): a layer that went back starts
        // one, and a frame with a layer on raw points on a trial gives no ratio.
        var trial = false;
        if (tick.Clocked)
        {
            foreach (var layer in entered)
            {
                trial |= layer.Follow(tick, now);
            }
        }

        // What the plan draws as raw points, which the other plans' choices count (design §5.5.2 "ほかの計画の最後の値", "tick
        // の時間の和" "最後の値"): its Auto layers on raw points, their bytes and their terms of the times, and its Points
        // layers before any is thinned.
        var (auto, points, time, timeAtFour, rawAuto) = (0L, 0L, 0.0, 0.0, false);
        foreach (var layer in entered)
        {
            if (layer.Role == DensitySwitch.Share.Counted)
            {
                points += layer.Needed;
            }
            else if (layer.Role == DensitySwitch.Share.Summed && !layer.Density)
            {
                (auto, time, timeAtFour, rawAuto) = (auto + layer.Needed, time + layer.Terms, timeAtFour + layer.TermsAtFour, true);
            }
        }

        // The share f of the Points layers (design §5.5.2 "`Points` と予算" "f", "キャッシュを分け合う計画" "替える層"): the
        // budget less the last frame's tiles and every plan's Auto layers on raw points, over every plan's Points layers'
        // bytes before thinning, one share for all of them whichever plan draws; 0 when no room is left. The Auto layers are
        // all densities before it falls under 1, as the sum above counts the Points layers whole.
        var shared = TimeProvider.System.GetTimestamp();
        var room = cache.Budget - cache.TileBytesLastFrame - auto - othersAuto;
        var need = points + othersPoints;
        LastShare =
            need <= 0 ? double.PositiveInfinity
            : room <= 0 ? 0
            : (double)room / need;
        foreach (var layer in entered)
        {
            if (layer.Role == DensitySwitch.Share.Counted)
            {
                layer.Thin(LastShare, cache.StepsPerHalving, cache.StepBand);
            }
        }

        ShareTicks = TimeProvider.System.GetTimestamp() - shared;

        // The frame's estimate for the clock's ratio (design §5.5.2 "比を取るフレーム", Issue #806 Decision 5): the terms of the
        // plan's Auto layers on raw points, and those of its Points and polar layers at the step each draws, at the reference
        // machine's speed with no scale; the tick adds the fixed term once a frame. A frame with any layer on raw points gives
        // a ratio. The Points and polar layers' terms are in the estimate alone, not in the tick's sum.
        if (_plan is { } poster)
        {
            var (estimate, raw) = (time, rawAuto);
            foreach (var layer in entered)
            {
                if (layer.Role == DensitySwitch.Share.Counted && layer.DrawnTerms(cache.StepsPerHalving) is { } terms)
                {
                    (estimate, raw) = (estimate + terms, true);
                }
            }

            tick.Post(poster, estimate, raw, trial);
        }

        if (_plan is { } own)
        {
            (own.Auto, own.Points, own.Time, own.TimeAtFour) = (auto, points, time, timeAtFour);
        }

        (LastSum, LastTickTime) = (sum, TimeScale(entered) * (PredictedTime.Fixed + time + othersTime));
        DecideTicks = TimeProvider.System.GetTimestamp() - started;
    }

    /// <summary>
    /// Makes a panel's raw layers densities while the sum of their upper counts of the points in view passes the least
    /// <see cref="PointLayerSpec.DensityThreshold"/> of the layers left in it (design §5.5.2 "重なる層の和" "点の数の和"), the
    /// most points first, ties in the layers' order. A layer alone in its panel compares its own count.
    /// </summary>
    internal static void Raise(ReadOnlySpan<DensitySwitch> members)
    {
        while (true)
        {
            var (count, limit, most) = (0L, long.MaxValue, (DensitySwitch?)null);
            foreach (var layer in members)
            {
                if (!layer.Density)
                {
                    (count, limit) = (count + layer.LastCount, Math.Min(limit, layer.Threshold));
                    most = most is null || layer.LastCount > most.LastCount ? layer : most;
                }
            }

            if (most is null || count <= limit)
            {
                break;
            }

            most.Hold(DensitySwitch.Reason.CountOrBudget);
        }
    }

    /// <summary>
    /// Makes the drawing plan's raw Auto layers densities while the tick's sum of the predicted times reaches
    /// <see cref="PredictedTime.Threshold"/> (design §5.5.2 "tick の時間の和" "和", "替える層と順"): the fixed term once, the
    /// terms of the plan's <see cref="DensitySwitch.Share.Summed"/> layers on raw points, a figure's plots all and a facet's
    /// layer once, and the other plans' last terms, times the plan's time scale; the longest predicted time first, ties by
    /// the plot's and the layer's numbers. Once every layer of the plan is a density, it stops: the other plans' layers
    /// change in their own choices.
    /// </summary>
    /// <param name="layers">The layers the drawing plan entered this frame.</param>
    /// <param name="others">The other plans' last terms (ΣU), in ms at the reference machine's speed.</param>
    internal static void RaiseTime(ReadOnlySpan<DensitySwitch> layers, double others)
    {
        var scale = TimeScale(layers);
        while (true)
        {
            var (time, longest) = (PredictedTime.Fixed + others, (DensitySwitch?)null);
            foreach (var layer in layers)
            {
                if (layer.Role == DensitySwitch.Share.Summed && !layer.Density)
                {
                    time += layer.Terms;
                    longest = longest is null || Longer(layer, longest) ? layer : longest;
                }
            }

            // The machine's time scale multiplies the whole sum, the fixed term and the other plans' terms too (design
            // §5.5.2 "ほかの機械", "tick の時間の和" "倍率").
            if (longest is null || !PredictedTime.Reaches(scale * time))
            {
                break;
            }

            longest.Hold(DensitySwitch.Reason.Time);
        }

        static bool Longer(DensitySwitch a, DensitySwitch b) => a.LastTime > b.LastTime || (a.LastTime == b.LastTime && First(a, b) < 0);
    }

    /// <summary>
    /// Bars from going back each density of a panel whose counts' sum with it as raw points does not let it (design §5.5.2
    /// "重なる層の和" "戻り"): the counts of the raw layers and its own against 0.8 times the least threshold among them, or
    /// against that threshold itself for a density a condition of the time made (design §5.5.2 "密度に替わった理由" "戻り",
    /// <see cref="DensitySwitch.CountLets"/>). The times are the tick's (<see cref="Nominate"/>).
    /// </summary>
    internal static void Qualify(ReadOnlySpan<DensitySwitch> members)
    {
        var (count, limit) = (0L, long.MaxValue);
        foreach (var layer in members)
        {
            if (!layer.Density)
            {
                (count, limit) = (count + layer.LastCount, Math.Min(limit, layer.Threshold));
            }
        }

        foreach (var layer in members)
        {
            if (
                layer.Density
                && layer.WasDensity
                && !DensitySwitch.CountLets(count + layer.LastCount, Math.Min(limit, layer.Threshold), layer.Why == DensitySwitch.Reason.Time)
            )
            {
                layer.Bar();
            }
        }
    }

    /// <summary>
    /// Returns the one density of the drawing plan to go back this frame, or null (design §5.5.2 "tick の時間の和" "戻り"): of
    /// its densities that drew one in the last frame and that every panel lets (<see cref="Qualify"/>), whose bytes fit in
    /// the room under 0.8 times the budget, and whose tick's sums with it as raw points clear the bounds of the way back
    /// (<see cref="PredictedTime.Clears"/>: the times with the largest bins, and with four times every layer's, the other
    /// plans' too, the fixed term once, times the plan's time scale), the shortest predicted time, ties by the plot's and the
    /// layer's numbers.
    /// </summary>
    /// <param name="layers">The layers the drawing plan entered this frame.</param>
    /// <param name="others">The other plans' last terms (ΣU), in ms at the reference machine's speed.</param>
    /// <param name="othersAtFour">The same with four times their largest bins (ΣU₄).</param>
    /// <param name="room">The bytes under 0.8 times the budget left over the sum.</param>
    internal static DensitySwitch? Nominate(ReadOnlySpan<DensitySwitch> layers, double others, double othersAtFour, double room)
    {
        var (scale, terms, termsAtFour) = (TimeScale(layers), others, othersAtFour);
        foreach (var layer in layers)
        {
            if (layer.Role == DensitySwitch.Share.Summed && !layer.Density)
            {
                (terms, termsAtFour) = (terms + layer.Terms, termsAtFour + layer.TermsAtFour);
            }
        }

        DensitySwitch? shortest = null;
        foreach (var layer in layers)
        {
            if (
                layer.Role == DensitySwitch.Share.Summed
                && layer.Density
                && layer.WasDensity
                && layer.MayReturn
                && layer.Needed < room
                && PredictedTime.Clears(
                    scale * (PredictedTime.Fixed + terms + layer.Terms),
                    scale * (PredictedTime.Fixed + termsAtFour + layer.TermsAtFour)
                )
                && (shortest is null || layer.LastTime < shortest.LastTime || (layer.LastTime == shortest.LastTime && First(layer, shortest) < 0))
            )
            {
                shortest = layer;
            }
        }

        return shortest;
    }

    /// <summary>Orders two layers of the drawing plan by the plot's number, then the layer's (design §5.5.2 "同じ値のときの順").</summary>
    private static int First(DensitySwitch a, DensitySwitch b) => a.Plot != b.Plot ? a.Plot.CompareTo(b.Plot) : a.Layer.CompareTo(b.Layer);

    /// <summary>
    /// Returns the drawing plan's time scale (design §5.5.2 "tick の時間の和" "倍率"): its engine's, which every layer it entered
    /// was entered with; 1 when none takes part in the sums.
    /// </summary>
    private static double TimeScale(ReadOnlySpan<DensitySwitch> layers)
    {
        foreach (var layer in layers)
        {
            if (layer.Role == DensitySwitch.Share.Summed)
            {
                return layer.TimeScale;
            }
        }

        return 1;
    }

    /// <summary>
    /// Fills <see cref="_members"/> with the <see cref="DensitySwitch.Share.Summed"/> layers of the panel whose entries begin
    /// at a position of the sorted entries, each once, and returns the position after them.
    /// </summary>
    private int Members(ReadOnlySpan<PanelLayer> panels, int start)
    {
        _members.Clear();
        var end = start;
        for (; end < panels.Length && panels[end].Plot == panels[start].Plot && panels[end].Panel == panels[start].Panel; end++)
        {
            var layer = panels[end].Layer;
            if (layer.Role == DensitySwitch.Share.Summed && (_members.Count == 0 || !ReferenceEquals(_members[^1], layer)))
            {
                _members.Add(layer);
            }
        }

        return end;
    }

    /// <summary>A layer's entry into the sums of a panel of a plot.</summary>
    private readonly record struct PanelLayer(int Plot, int Panel, DensitySwitch Layer);
}

/// <summary>
/// What the parts of one point layer on the index path share in a panel (design §5.5.2 "ブロック", "濃さの上端 m"): their
/// rows, of which each part's share sets the points of a block of its pages, and the top of the density's scale, the
/// largest normalized bin of every part's drawn pieces. Another panel's parts are not among them.
/// </summary>
/// <remarks>One thread at a time: the frame's. After the parts' list has grown, a frame allocates nothing.</remarks>
internal sealed class DensityPanel
{
    private readonly List<IndexedPointPlan> _parts = [];
    private long _frame = -1;

    /// <summary>
    /// Gets the greatest of the parts' largest bins this frame, in points a square physical pixel; 0 when nothing is drawn. It
    /// is the top of the density's scale of a layer without a split; a split layer's is the largest sum of its parts, which
    /// the resolve finds on the GPU (design §5.5.2 "合計の上端 m").
    /// </summary>
    public double Top { get; private set; }

    /// <summary>Gets the greatest alpha of the colors of the parts that added to the density sums since the last resolve; −1 when none did.</summary>
    public int Alpha { get; private set; } = -1;

    /// <summary>Counts a part's color in the sums of the next resolve (design §5.5.2 "行 R3d1 のカテゴリの密度の合成").</summary>
    public void Added(Color color) => Alpha = Math.Max(Alpha, color.A);

    /// <summary>Forgets the additions: their resolve was recorded.</summary>
    public void Resolved() => Alpha = -1;

    /// <summary>
    /// Gets the rows of the layer's parts in the panel, those of a part of no finite point too (design §5.5.2 "部分の行"):
    /// the rows of the parts that lie over one another, R of each part's share. The parts are all added when the plan is
    /// made, before any recording, and a column's length never changes, so it stays the same for the plan's life.
    /// </summary>
    public long Rows { get; private set; }

    /// <summary>Adds a part of the layer in the panel, of the given number of rows.</summary>
    public void Add(IndexedPointPlan part, long rows)
    {
        _parts.Add(part);
        Rows += rows;
    }

    /// <summary>
    /// Sets each part's drawing for the frame, once a frame, and takes the top: the largest of the parts' that draw a
    /// density, a part still on its coarse snapshot too.
    /// </summary>
    public void Prepare(RecordContext context, bool density)
    {
        var frame = context.Images.Stage;
        if (frame == _frame)
        {
            return;
        }

        _frame = frame;
        var top = 0.0;
        foreach (var part in CollectionsMarshal.AsSpan(_parts))
        {
            top = Math.Max(top, part.PlanDensity(density));
        }

        Top = top;
    }
}

/// <summary>
/// The predicted GPU time of drawing a point layer as raw points (design §5.5.2 "予測時間"): T̂ = 1.56 + 6.11 n + 0.0690
/// n_in A ρ^0.37 + 41.17 n_c + 0.2107 n_e A ms, with n the points the layer draws over 1e7, n_in those in the view, n_c
/// and n_e those a clamping axis piles at the view's corners and along its edges (design §5.5.2 "クランプする軸" "端の山",
/// Issue #712), A the area of a disc of the markers' diameter in square physical pixels, and ρ the largest bin in points a
/// physical pixel. The coefficients and the threshold are the reference machine's
/// (an RTX 3060 Ti, the product's NativeAOT build, Issue #624); another machine is not promised to fit 16.7 ms under the
/// threshold. A machine's <c>GpuTimeScale</c> multiplies the time before it is compared (design §5.5.2 "ほかの機械").
/// </summary>
internal static class PredictedTime
{
    /// <summary>The fixed term, in ms.</summary>
    internal const double Fixed = 1.56;

    /// <summary>The term of the points, in ms a unit of <see cref="PointsUnit"/> points.</summary>
    internal const double PerPoints = 6.11;

    /// <summary>The coefficient of the overlap term: n_in · A · ρ^<see cref="Exponent"/>, n_in the points in the view, A in square physical pixels, ρ in points a physical pixel.</summary>
    internal const double Overlap = 0.0690;

    /// <summary>The exponent of the largest bin in the overlap term.</summary>
    internal const double Exponent = 0.37;

    /// <summary>
    /// The term of the points piled at the view's corners, in ms a unit of <see cref="PointsUnit"/> points, whatever the
    /// markers' area (design §5.5.2 "端の山", Issue #712's spike: the time of a corner pile did not grow with the area).
    /// </summary>
    internal const double Corner = 41.17;

    /// <summary>The coefficient of the term of the points piled along the view's edges: n_e · A, A in square physical pixels.</summary>
    internal const double Edge = 0.2107;

    /// <summary>The points of one unit of n.</summary>
    internal const double PointsUnit = 1e7;

    /// <summary>The predicted time, in ms, from which an <see cref="PointDraw.Auto"/> layer draws a density (design §5.5.2 "境目").</summary>
    internal const double Threshold = 14.1;

    /// <summary>
    /// The most the largest bin grows when the chosen tile level gets one deeper (design §5.5.2 "水準が替わるところ"): a bin's
    /// area on the screen is a quarter, so its points a pixel are 1 to 4 times the shallower level's.
    /// </summary>
    internal const double LevelJump = 4;

    /// <summary>
    /// Throws unless the value a property setter took as a machine's time scale is finite and above 0 (design §5.5.2
    /// "ほかの機械").
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is 0, below 0, NaN, or infinite.</exception>
    public static void CheckScale(double value)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "The GPU time scale is finite and above 0.");
        }
    }

    /// <summary>
    /// Returns the terms of the predicted time past the fixed one, in ms: those of the points and of the overlap, which a
    /// tick's sum adds layer by layer with the fixed term counted once (design §5.5.2 "重なる層の和", "tick の時間の和").
    /// </summary>
    /// <param name="points">
    /// The points the layer draws, summed over its parts: the upper count of the view, and on a clamping axis the points it
    /// piles at the view's edges too (design §5.5.2 "クランプする軸" "数え方"); or the points a step draws, a share of them
    /// (design §5.5.2 "予算と時間の段").
    /// </param>
    /// <param name="inView">The upper count of the view, summed over the parts: the points the overlap term takes.</param>
    /// <param name="corner">The points piled at the view's corners, summed over the parts: 0 unless both axes clamp.</param>
    /// <param name="edge">The points piled along the view's edges, summed over the parts: 0 unless an axis clamps.</param>
    /// <param name="diameter">The markers' diameter in physical pixels, whatever their shape.</param>
    /// <param name="largestBin">The largest bin in the view, in points a physical pixel.</param>
    public static double Terms(double points, double inView, double corner, double edge, double diameter, double largestBin)
    {
        var area = Math.PI * diameter * diameter / 4;
        var n = inView / PointsUnit;
        var overlap = n > 0 && largestBin > 0 ? Overlap * n * area * Math.Pow(largestBin, Exponent) : 0;
        return (PerPoints * (points / PointsUnit)) + overlap + (Corner * (corner / PointsUnit)) + (Edge * (edge / PointsUnit) * area);
    }

    /// <summary>
    /// Returns whether a predicted time, a layer's or the tick's sum, draws raw points as a density (design §5.5.2 "境目"):
    /// it is <see cref="Threshold"/> or more. Every comparison of a time with the threshold that makes a density goes
    /// through here.
    /// </summary>
    public static bool Reaches(double time) => time >= Threshold;

    /// <summary>
    /// Returns whether predicted times, a layer's or the tick's sums, let a density go back to raw points (design §5.5.2
    /// "入れ替わりを抑える", "水準が替わるところ"): the time under 0.8 times <see cref="Threshold"/> and the time with four times
    /// the largest bin under it. Every comparison of a time with the bounds of the way back goes through here.
    /// </summary>
    public static bool Clears(double time, double timeAtFourBins) => time < Threshold * DensitySwitch.Back && timeAtFourBins < Threshold;
}

/// <summary>
/// One piece of a density a part draws (design §5.5.2 "水準の選び方"): a cell of the snapshot's table, drawn from the tile
/// of the cell itself or of its deepest ancestor that has one, or as one fill of its count when no ancestor has a tile.
/// </summary>
/// <param name="CellCode">The cell's code at its level.</param>
/// <param name="CellLevel">The cell's level.</param>
/// <param name="TileCode">The code of the cell whose tile is read, at <paramref name="TileLevel"/>; or the coarse grid's 0.</param>
/// <param name="TileLevel">The level of the tile read: the cell's, an ancestor's, or −1 for a fill.</param>
/// <param name="Count">A fill's points a square physical pixel: its count over the cell's area on the screen.</param>
internal readonly record struct DensityPiece(ulong CellCode, int CellLevel, ulong TileCode, int TileLevel, double Count);

/// <summary>The density's arithmetic of design §5.5.2, apart from the plan so that tests read it.</summary>
internal static class DensityMath
{
    /// <summary>The deepest level a density tile is drawn at.</summary>
    internal const int DeepestLevel = DensityTiles.DeepestTileLevel;

    /// <summary>
    /// Returns the level of the tiles to draw (design §5.5.2 "水準の選び方"): the deepest whose bins, cells of 8 levels
    /// deeper, are at least a physical pixel wide on both axes, from 0 to 24.
    /// </summary>
    /// <param name="pixelsX">The pixels the whole range of x spans: the range's width times the pixels of one unit.</param>
    /// <param name="pixelsY">The pixels the whole range of y spans.</param>
    public static int TileLevel(double pixelsX, double pixelsY)
    {
        // A bin of level L is the range over 2^(L + 8): at least a pixel while 2^(L + 8) is at most the range's pixels.
        var pixels = Math.Min(Math.Abs(pixelsX), Math.Abs(pixelsY));
        if (!(pixels >= 1 << DensityTiles.BinLevels))
        {
            return 0;
        }

        return Math.Clamp((int)Math.Floor(Math.Log2(pixels)) - DensityTiles.BinLevels, 0, DeepestLevel);
    }

    /// <summary>Returns the level whose cells are about a physical pixel wide on both axes, for counting the view (design §5.5.2).</summary>
    public static int PixelLevel(double pixelsX, double pixelsY)
    {
        var pixels = Math.Max(Math.Abs(pixelsX), Math.Abs(pixelsY));
        return !(pixels > 1) ? 0 : Math.Clamp((int)Math.Ceiling(Math.Log2(pixels)), 0, 32);
    }

    /// <summary>
    /// Returns the level to count a band beside the view at, on a clamping axis (design §5.5.2 "クランプする軸" "数え方"): the
    /// deepest at which each of the band's two long edges cuts no more cells than the view's physical pixels along them, and
    /// never deeper than the view's level, so that the work does not grow with the zoom.
    /// </summary>
    /// <param name="viewPixels">The view's physical pixels along the band's long edges.</param>
    /// <param name="rootExtent">The root cell's extent along them, in the units of the band's length.</param>
    /// <param name="length">The band's length along them.</param>
    /// <param name="viewLevel">The level the view is counted at (<see cref="PixelLevel"/>).</param>
    public static int BandLevel(double viewPixels, double rootExtent, double length, int viewLevel)
    {
        // A long edge cuts about length / (rootExtent · 2^-L) cells at level L: at most the pixels while 2^L ≤ pixels · rootExtent / length.
        var ratio = Math.Abs(viewPixels) * rootExtent / length;
        return !(length > 0) ? viewLevel
            : !(ratio >= 1) ? 0
            : Math.Min(viewLevel, Math.Clamp((int)Math.Floor(Math.Log2(ratio)), 0, 32));
    }

    /// <summary>
    /// Returns the area on the screen, in square physical pixels, of a bin of a cell's tile: the cell's extent over 256 on
    /// each axis times the physical pixels of a unit (design §5.5.2 "広さで正規化する").
    /// </summary>
    /// <param name="extentX">The cell's extent along x, in units of the snapshot's scale space.</param>
    /// <param name="extentY">The cell's extent along y.</param>
    /// <param name="perUnitX">The physical pixels of a unit along x, signed.</param>
    /// <param name="perUnitY">The physical pixels of a unit along y, signed.</param>
    public static double BinArea(double extentX, double extentY, double perUnitX, double perUnitY) =>
        Math.Abs(extentX * perUnitX * (extentY * perUnitY)) / ((double)DensityTiles.Side * DensityTiles.Side);

    /// <summary>
    /// Returns a resident cell's estimate of the largest bin (design §5.5.2 "密度タイルが付く前"): its count over its area on
    /// the screen, or over a bin's area when the cell is smaller than a bin; 0 when neither area is positive, so that the
    /// estimate is never NaN or infinite.
    /// </summary>
    /// <param name="count">The cell's points.</param>
    /// <param name="extentX">The cell's extent along x, in units of the snapshot's scale space.</param>
    /// <param name="extentY">The cell's extent along y.</param>
    /// <param name="perUnitX">The physical pixels of a unit along x, signed.</param>
    /// <param name="perUnitY">The physical pixels of a unit along y, signed.</param>
    /// <param name="binArea">The area of a bin of the chosen level on the screen (<see cref="BinArea"/>).</param>
    public static double CellEstimate(long count, double extentX, double extentY, double perUnitX, double perUnitY, double binArea) =>
        Normalized(count, Math.Max(Math.Abs(extentX * perUnitX * (extentY * perUnitY)), binArea));

    /// <summary>
    /// Returns the area on the target, in square physical pixels, of the sector a cell of a polar panel's stretched space
    /// covers (design §5.5.2 "予算と時間の段" "ρ", row R3e2): min(Δa, L) · π / L · ((r0 + c1)² − (r0 + c0)²), its radius pixels
    /// [c0, c1] cut to [0, R − r0] first; 0 when nothing of them is left.
    /// </summary>
    /// <param name="angle">The cell's width Δa in angle pixels.</param>
    /// <param name="c0">The cell's least radius pixel.</param>
    /// <param name="c1">The cell's greatest radius pixel.</param>
    /// <param name="polar">The panel's polar transform.</param>
    public static double SectorArea(double angle, double c0, double c1, in PolarTransform polar)
    {
        var (low, high) = (Math.Max(0, c0), Math.Min(polar.Radius - polar.Inner, c1));
        if (!(high > low) || !(angle > 0))
        {
            return 0;
        }

        var (inner, length) = (polar.Inner, (double)polar.Circumference);
        return Math.Min(angle, length) * Math.PI / length * (((inner + high) * (inner + high)) - ((inner + low) * (inner + low)));
    }

    /// <summary>
    /// Returns the points a square physical pixel of a polar panel's cell in the ring (design §5.5.2 "予算と時間の段" "ρ",
    /// Issue #806 Decision 14): the cell's points over the area of its sector (<see cref="SectorArea"/>), at least a square
    /// pixel. A cell that [0, R − r0] cuts gives its points over the sector of a band of its own radius width, placed in
    /// the ring from where the cut starts and moved in to stay within it, so that a cell barely touching an edge has the
    /// density it has inside, not its count over a sliver. A cell wider than the ring gives all its points over the band
    /// from the inner edge, c from 0 to its width, which goes past the ring and is not cut to it (Decision 15). A cell
    /// that does not touch the ring gives 0.
    /// </summary>
    /// <param name="count">The cell's points.</param>
    /// <param name="angle">The cell's width Δa in angle pixels.</param>
    /// <param name="c0">The cell's least radius pixel.</param>
    /// <param name="c1">The cell's greatest radius pixel.</param>
    /// <param name="polar">The panel's polar transform.</param>
    public static double SectorDensity(long count, double angle, double c0, double c1, in PolarTransform polar)
    {
        var (span, width) = (polar.Radius - polar.Inner, c1 - c0);
        if (c1 < 0 || c0 > span)
        {
            return 0;
        }

        // A cell inside the ring stays where it is; a cut one moves to the nearest place where all of it is in the ring, or
        // to the inner edge when it is wider than the ring. The band's sector is not cut to the ring.
        var low = Math.Clamp(c0, 0, Math.Max(0, span - width));
        var (inner, length) = (polar.Inner + low, (double)polar.Circumference);
        var area = Math.Min(angle, length) * Math.PI / length * (((inner + width) * (inner + width)) - (inner * inner));
        return count / Math.Max(1, area);
    }

    /// <summary>
    /// Returns a count normalized to the points of a square physical pixel: the count over the area of its bin or cell on
    /// the screen (design §5.5.2 "広さで正規化する"), so that the same density has the same value whatever the bin's level
    /// and whatever the part's range.
    /// </summary>
    public static double Normalized(double count, double area) => area > 0 ? count / area : 0;

    /// <summary>
    /// Returns where a count lies from 0 to 1 under the top (design §5.5.2 "描き方"): log(1 + c) / log(1 + m), c / m, or
    /// ∛c / ∛m; 0 for a count of 0 or a top of 0.
    /// </summary>
    public static double Position(DensityNorm norm, double count, double top)
    {
        if (!(count > 0) || !(top > 0))
        {
            return 0;
        }

        var t = norm switch
        {
            DensityNorm.Linear => count / top,
            DensityNorm.Cbrt => Math.Cbrt(count) / Math.Cbrt(top),
            _ => Math.Log(1 + count) / Math.Log(1 + top),
        };
        return Math.Clamp(t, 0, 1);
    }

    /// <summary>
    /// Returns how the image command paints a tile whose bins cover an area on the screen (design §5.5.2 "広さで正規化する"):
    /// the transform's kind as the image's flags read it, its constant, and the domain's high end, so that the shader's
    /// value of a bin's count c equals the value of c / area under the top.
    /// </summary>
    /// <param name="norm">The layer's norm.</param>
    /// <param name="top">The top of the scale, in points a square physical pixel.</param>
    /// <param name="area">The area of a bin of the tile on the screen, in square physical pixels (<see cref="BinArea"/>).</param>
    public static (uint Kind, float Constant, float High) Paint(DensityNorm norm, double top, double area) =>
        norm switch
        {
            // Linear: c / (m · area).
            DensityNorm.Linear => (0u, 0f, (float)(top * area)),

            // Pow 1/3: ∛c / (∛m · ∛area).
            DensityNorm.Cbrt => (3u, 1f / 3, (float)(Math.Cbrt(top) * Math.Cbrt(area))),

            // Symlog of constant area: log10(1 + c / area) over log10(1 + m).
            _ => (2u, (float)area, (float)Math.Log10(1 + top)),
        };

    /// <summary>Returns the density's color table of a layer drawn in its own color: from transparent to the color.</summary>
    public static ColorMap Ramp(Color color) => new(color with { A = 0 }, color);

    /// <summary>Returns a vector's components in screen order: swapped when the plot is flipped.</summary>
    public static Vector2 Screen(double along, double across, bool flipped) =>
        flipped ? new Vector2((float)across, (float)along) : new Vector2((float)along, (float)across);
}
