using System.Diagnostics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The tick's sum of the predicted times of the plans that share one residency cache (design §5.5.2 "キャッシュを分け合う
/// 計画" "tick の時間の和", §10 R3b2 row, Issue #680): the fixed term once a tick, the drawing plan's raw Auto layers, a
/// figure's plots all, and the other plans' last terms, times the drawing plan's time scale, against 14.1 ms; the change of
/// the drawing plan's layers only, the longest first; the way back one layer a frame of the drawing plan; and the values a
/// plan writes for the others.
/// </summary>
/// <remarks>
/// The engines and renderers draw on one null backend. A layer is 300,000 seeded uniform points over [0, 100]² of its own
/// pair of columns, drawn whole on 640 × 360 without guides; its markers are sized from a frame at 1 DIP so that it predicts
/// the time a test asks (its count and largest bin do not depend on the size). An engine's frame is followed by the wait
/// for the reads, so that the ticks a page takes do not depend on the workers' speed. The waits that draw until a state
/// comes end at <see cref="Deadline"/>, 60 s: a watchdog, far above the time they take; a test that reaches it fails. The
/// sums at the bounds and the orders read the choice's steps on layers set as a full scan leaves them
/// (<see cref="DensitySwitch.SetSums"/>), as the panels' sums' tests do.
/// </remarks>
[Collection(nameof(SharedCacheTests))]
public sealed class TickSumTests : IDisposable
{
    private const int Count = 300_000;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private static readonly PanelId Panel = new(0, 0);

    private readonly PlotWorkerPool _pool = new(3);
    private readonly List<IDisposable> _columns = [];

    public void Dispose()
    {
        _pool.Dispose();
        foreach (var column in _columns)
        {
            column.Dispose();
        }
    }

    /// <summary>
    /// Two plans whose layers each predict under 14.1 ms and whose tick's sum, the fixed term once, reaches it: the plan
    /// that draws when the sum passes changes its layer, the later one in the tick; the other stays raw points, and no tick
    /// after swaps them, in either order of drawing (design §5.5.2 "tick の時間の和" "替わる側").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B on one null backend, each an Auto layer, drawn A then B each tick at 1 DIP until neither is
    ///   provisional. A's layer sized to 9.86 ms and B's to 9.84 ms (the Result's uniform pair).
    ///
    /// Steps:
    /// - Draw a tick of A then B. Draw ticks until neither is provisional, then 100 ticks of A then B, then 100 ticks of B
    ///   then A.
    ///
    /// Expected:
    /// - The times read 9.86 and 9.84 ms; the tick's sum is 18.14 ms. In the first tick A, which reads B's value of the tick
    ///   at 1 DIP, draws raw points, and B a density. Through the 200 ticks the drawings stay so, and neither records.
    /// </remarks>
    [Fact]
    public void Sum_PastTheThresholdTogether_TheLaterPlansLayerChanges()
    {
        var table = Table(Count, Count);
        var backend = new NullBackend();
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Settle(backend, a, b);
        a.SetPlot(Spec(table, Auto(table, 0, SizeFor(a, 9.86))));
        b.SetPlot(Spec(table, Auto(table, 1, SizeFor(b, 9.84))));

        Tick(backend, a, b);
        Assert.Equal((9.86, 9.84), (Math.Round(Layer(a).Switch.LastTime, 4), Math.Round(Layer(b).Switch.LastTime, 4)));
        Assert.Equal(18.14, PredictedTime.Fixed + Layer(a).Switch.Terms + Layer(b).Switch.Terms, 1e-3);
        Assert.Equal((false, true), (Layer(a).DrewDensity, Layer(b).DrewDensity));

        Until(() => !a.IsProvisional && !b.IsProvisional, () => Tick(backend, a, b), "A and B stayed provisional");
        var recordings = (a.Plan!.Recordings, b.Plan!.Recordings);
        foreach (var (first, second) in new[] { (a, b), (b, a) })
        {
            for (var tick = 0; tick < 100; tick++)
            {
                Tick(backend, first, second);
                Assert.Equal((false, true), (Layer(a).DrewDensity, Layer(b).DrewDensity));
                Assert.Equal(recordings, (a.Plan.Recordings, b.Plan.Recordings));
            }
        }
    }

    /// <summary>
    /// The fixed term is counted once a tick, not once a plan: two plans whose times added reach 14.1 ms, and whose tick's
    /// sum with the fixed term once does not, both stay raw points.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B, each an Auto layer, settled at 1 DIP, then sized to 7.4 ms each.
    ///
    /// Steps:
    /// - Draw 3 ticks of A then B.
    ///
    /// Expected:
    /// - The two times added are 14.8 ms, at or over 14.1; the tick's sum is 13.24 ms. Both draw raw points.
    /// </remarks>
    [Fact]
    public void Sum_FixedTermOnceATick_LeavesBothRaw()
    {
        var table = Table(Count, Count);
        var backend = new NullBackend();
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Settle(backend, a, b);
        a.SetPlot(Spec(table, Auto(table, 0, SizeFor(a, 7.4))));
        b.SetPlot(Spec(table, Auto(table, 1, SizeFor(b, 7.4))));
        for (var tick = 0; tick < 3; tick++)
        {
            Tick(backend, a, b);
        }

        Assert.True(Layer(a).Switch.LastTime + Layer(b).Switch.LastTime >= PredictedTime.Threshold);
        Assert.Equal(13.24, PredictedTime.Fixed + Layer(a).Switch.Terms + Layer(b).Switch.Terms, 1e-3);
        Assert.Equal(13.24, b.Plan!.Budget.LastTickTime, 1e-3);
        Assert.Equal((false, false), (Layer(a).DrewDensity, Layer(b).DrewDensity));
    }

    /// <summary>
    /// The drawing plan's raw layers change the longest predicted time first, and of the same time the lower key (the plot's
    /// number, then the layer's), until the tick's sum is under 14.1 ms (design §5.5.2 "替える層と順").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Layers set as a full scan leaves them, of the drawing plan: terms of 5 ms (plot 0, layer 0) and 6 ms (plot 0, layer
    ///   1), the other plans' terms 4 ms (a sum of 16.56 ms). Then terms of 5 ms at plot 1, layer 0 and at plot 0, layer 1.
    ///
    /// Steps:
    /// - Raise by the tick's sum (<see cref="PointBudget.RaiseTime"/>) each set.
    ///
    /// Expected:
    /// - The layer of 6 ms becomes a density; the sum left, 10.56 ms, leaves the other raw. Of the same time, plot 0's layer
    ///   1 becomes the density, before plot 1's layer 0.
    /// </remarks>
    [Fact]
    public void Change_LongestFirst_TiesByThePlotThenTheLayer()
    {
        var (five, six) = (new DensitySwitch(0), new DensitySwitch(1));
        five.SetSums(1_000, 10_000_000, 5, 5, density: false, wasDensity: false);
        six.SetSums(1_000, 10_000_000, 6, 6, density: false, wasDensity: false);
        PointBudget.RaiseTime([five, six], 4);
        Assert.Equal((false, true), (five.Density, six.Density));

        var (later, earlier) = (new DensitySwitch(0), new DensitySwitch(1));
        later.SetSums(1_000, 10_000_000, 5, 5, density: false, wasDensity: false, plot: 1);
        earlier.SetSums(1_000, 10_000_000, 5, 5, density: false, wasDensity: false, plot: 0);
        PointBudget.RaiseTime([later, earlier], 4);
        Assert.Equal((false, true), (later.Density, earlier.Density));
    }

    /// <summary>
    /// The other plans' values alone at or over 14.1 ms make every raw layer of the drawing plan a density, and the other
    /// plan's layer stays as its own choice left it (design §5.5.2 "替える層と順": the others change in their own choices).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engine A: an Auto layer settled at 1 DIP alone, then sized to 14.05 ms and settled alone again. Engine B, made
    ///   then: two Auto layers at 1 DIP.
    ///
    /// Steps:
    /// - Draw ticks of A then B until both settle; draw 3 ticks of A then B.
    ///
    /// Expected:
    /// - A's tick's sum is 14.05 ms, B's densities writing 0, and A draws raw points. B's sum of A's value alone is
    ///   14.05 ms (A's terms and the fixed term), under 14.1, and with each of B's layers past it: both of B's layers draw
    ///   densities, and B's sum left is A's 14.05 ms.
    /// </remarks>
    [Fact]
    public void Change_OtherPlansAloneOver_EveryLayerOfTheDrawingPlan()
    {
        var table = Table(Count, Count, Count);
        var backend = new NullBackend();
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        Settle(backend, a);
        a.SetPlot(Spec(table, Auto(table, 0, SizeFor(a, 14.05))));
        Settle(backend, a);
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1), Auto(table, 2, 1)));
        Settle(backend, a, b);
        for (var tick = 0; tick < 3; tick++)
        {
            Tick(backend, a, b);
        }

        Assert.Equal(14.05, Layer(a).Switch.LastTime, 1e-3);
        Assert.False(Layer(a).DrewDensity);
        Assert.True(PredictedTime.Fixed + Layer(a).Switch.Terms + Layer(b, 1).Switch.Terms >= PredictedTime.Threshold);
        Assert.Equal((true, true), (Layer(b, 0).DrewDensity, Layer(b, 1).DrewDensity));
        Assert.Equal(14.05, b.Plan!.Budget.LastTickTime, 1e-3);
    }

    /// <summary>
    /// What the tick's sum leaves out of the other plans (design §5.5.2 "入る層"): their Points layers, their Density layers,
    /// and their Auto layers drawn as densities; a plan whose Auto layer draws a density writes 0.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engine A: a Points layer, a Density layer, and an Auto layer of a DensityThreshold of 1 (a density by its count),
    ///   each over its own columns and sized as an Auto layer of 9 ms would be. Engine B: an Auto layer of 9 ms.
    ///
    /// Steps:
    /// - Draw 3 ticks of A then B.
    ///
    /// Expected:
    /// - A's value is 0. B's tick's sum is its own 9 ms, and B draws raw points; with any of A's layers it would be past 14.1.
    /// </remarks>
    [Fact]
    public void Sum_LeavesOutOtherPlansPointsDensityAndDensities()
    {
        var table = Table(Count, Count, Count, Count);
        var backend = new NullBackend();
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1), Auto(table, 1, 1), Auto(table, 2, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 3, 1)));
        Settle(backend, a, b);
        var sizes = (SizeFor(a, 9, 0), SizeFor(a, 9, 1), SizeFor(a, 9, 2));
        a.SetPlot(
            Spec(
                table,
                Auto(table, 0, sizes.Item1) with
                {
                    Draw = PointDraw.Points,
                },
                Auto(table, 1, sizes.Item2) with
                {
                    Draw = PointDraw.Density,
                },
                Auto(table, 2, sizes.Item3) with
                {
                    DensityThreshold = 1,
                }
            )
        );
        b.SetPlot(Spec(table, Auto(table, 3, SizeFor(b, 9))));
        for (var tick = 0; tick < 3; tick++)
        {
            Tick(backend, a, b);
        }

        Assert.True(Layer(a, 2).DrewDensity);
        Assert.Equal((0.0, 0.0), (Sharing(backend, 0).Time, Sharing(backend, 0).TimeAtFour));
        Assert.Equal(9, b.Plan!.Budget.LastTickTime, 1e-3);
        Assert.False(Layer(b).DrewDensity);
    }

    /// <summary>
    /// A quiet plan, in neither the current frame nor the one before, is out of the tick's sum: the other plan's density goes
    /// back by the way back's condition (design §5.5.2 "入る層", "予算の合計").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B, settled at 1 DIP, then A sized to 9.86 ms and B to 7 ms (a tick's sum of 15.30 ms; B alone, 7 ms and
    ///   with four times its bin under 14.1 ms, may go back).
    ///
    /// Steps:
    /// - Draw a tick of A then B. Draw B alone, and again.
    ///
    /// Expected:
    /// - B draws a density and A raw points. B's first tick alone still counts A's value (A drew in the frame before) and
    ///   stays a density; its second counts nothing of A, and B draws raw points.
    /// </remarks>
    [Fact]
    public void Quiet_PlanLeavesTheSum()
    {
        var table = Table(Count, Count);
        var backend = new NullBackend();
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Settle(backend, a, b);
        a.SetPlot(Spec(table, Auto(table, 0, SizeFor(a, 9.86))));
        b.SetPlot(Spec(table, Auto(table, 1, SizeFor(b, 7))));
        Tick(backend, a, b);
        Assert.Equal((false, true), (Layer(a).DrewDensity, Layer(b).DrewDensity));
        Assert.True(PredictedTime.Clears(Layer(b).Switch.LastTime, Layer(b).Switch.LastTimeAtFourBins));

        Draw(backend, b);
        Assert.Equal(Layer(a).Switch.Terms, b.Plan!.Budget.LastOthersTime, 1e-9);
        Assert.True(Layer(b).DrewDensity);
        Draw(backend, b);
        Assert.Equal(0, b.Plan.Budget.LastOthersTime);
        Assert.False(Layer(b).DrewDensity);
    }

    /// <summary>
    /// A figure's plots all enter one tick's sum (design §5.5.2 "図のプロット"), and only the counts' sum stays a panel's: of
    /// two plots each under 14.1 ms and past it together, the longer becomes a density; two plots whose counts pass a
    /// DensityThreshold together, each within it, both stay raw.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A figure of two plots side by side on a headless renderer of 1,280 × 360, each an Auto layer over its own columns,
    ///   number 0 of its plot, sized from a first render to 9 ms (plot 0) and 8.5 ms (plot 1). Then both at 1 DIP of a
    ///   DensityThreshold of 400,000.
    ///
    /// Steps:
    /// - Render the figure sized; render it at 1 DIP of the threshold.
    ///
    /// Expected:
    /// - The choice reads two panels; the tick's sum is 15.94 ms. Plot 0's layer draws a density and plot 1's raw points.
    /// - At 1 DIP, the counts (300,000 each) add to 600,000 past 400,000 over the figure, and both draw raw points.
    /// </remarks>
    [Fact]
    public void Figure_PlotsInOneTicksSum_CountsApart()
    {
        var table = Table(Count, Count);
        using var renderer = new HeadlessRenderer(new NullBackend(), 1280, 360, _pool);
        FigureSpec Figure(PointLayerSpec first, PointLayerSpec second) => HyperPlot.Figure.HConcat(Spec(table, first), Spec(table, second));
        IndexedPointPlan Of(int plot) => (IndexedPointPlan)renderer.Figure!.Plans[plot].Panels[0].Layers[0];
        renderer.Render(Figure(Auto(table, 0, 1), Auto(table, 1, 1)));
        var (zero, one) = (Of(0).Switch, Of(1).Switch);
        renderer.Render(
            Figure(
                Auto(table, 0, DiameterFor(9, zero.LastCount, zero.LastLargestBin)),
                Auto(table, 1, DiameterFor(8.5, one.LastCount, one.LastLargestBin))
            )
        );
        Assert.Equal(2, renderer.Figure!.Plans[0].Budget.LastPanels);
        Assert.Equal(15.94, PredictedTime.Fixed + Of(0).Switch.Terms + Of(1).Switch.Terms, 1e-3);
        Assert.Equal((true, false), (Of(0).DrewDensity, Of(1).DrewDensity));

        renderer.Render(Figure(Auto(table, 0, 1) with { DensityThreshold = 400_000 }, Auto(table, 1, 1) with { DensityThreshold = 400_000 }));
        Assert.Equal((300_000L, 300_000L), (Of(0).Switch.LastCount, Of(1).Switch.LastCount));
        Assert.Equal((false, false), (Of(0).DrewDensity, Of(1).DrewDensity));
    }

    /// <summary>
    /// A facet's layer enters the tick's sum once, whatever its panels (design §5.5.2 "入る層"): two layers whose terms
    /// counted for each of 6 panels pass 14.1 ms, and counted once do not, both stay raw.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two Auto layers of 300,000 points each, faceted by 6 names row by row (6 panels), on an engine of 960 × 480 that
    ///   waits for its indexes; sized from a first frame to 6 ms each from all panels' counts and bins.
    ///
    /// Steps:
    /// - Draw.
    ///
    /// Expected:
    /// - 6 panels; the tick's sum is 10.44 ms. Both layers draw raw points in every panel.
    /// </remarks>
    [Fact]
    public void Facet_LayerInTheSumOnce()
    {
        var table = Table(Count, Count);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 960, 480, 1, _pool) { WaitsForIndexes = true };
        void Show(float first, float second)
        {
            var spec = Spec(table, Auto(table, 0, first), Auto(table, 1, second));
            engine.SetPlot(spec with { Facet = new FacetWrapSpec { By = table.Cat("f").ToColumnRef() } });
            backend.Images.Sent();
            engine.RenderFrame();
        }

        Show(1, 1);
        DensitySwitch Switch(int layer) => ((IndexedPointPlan)engine.Plan!.Panels[0].Layers[layer]).Switch;
        Show(SizeFor(Switch(0), 6), SizeFor(Switch(1), 6));
        Assert.Equal(6, engine.Plan!.Panels.Count);
        Assert.Equal(10.44, engine.Plan.Budget.LastTickTime, 1e-3);
        Assert.True(PredictedTime.Fixed + (6 * (Switch(0).Terms + Switch(1).Terms)) >= PredictedTime.Threshold);
        Assert.All(engine.Plan.Panels, p => Assert.False(((IndexedPointPlan)p.Layers[0]).DrewDensity));
        Assert.All(engine.Plan.Panels, p => Assert.False(((IndexedPointPlan)p.Layers[1]).DrewDensity));
    }

    /// <summary>
    /// The two values a plan writes at the end of its choice (design §5.5.2 "最後の値"): the terms of its Auto layers on raw
    /// points and the same with four times the bins, without the fixed term or the time scale; 0 after a choice that draws
    /// no raw Auto layer; the last choice's values after a Render that throws before it chooses.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engine A of a time scale of 1.5, with axes (the light theme) whose x tick labels a formatter writes, which throws
    ///   while a flag is set: an Auto layer settled at 1 DIP, then sized to 9 ms.
    ///
    /// Steps:
    /// - Draw. Set the flag, move the view, and draw (it throws). Clear the flag; draw a line in the layer's place (a frame
    ///   that enters no layer). Draw the layer at 9 ms again until it writes its terms; draw it as a Density.
    ///
    /// Expected:
    /// - After the first draw the layer draws raw points (13.5 ms at the scale) and A writes its terms (7.44 ms) and its terms
    ///   at four times the bin, neither 9, 13.5, nor 11.16 ms. After the draw that threw, both stay. After the line, and after
    ///   the Density, both are 0; the plan is the same throughout.
    /// </remarks>
    [Fact]
    public void LastValues_TermsWithoutFixedOrScale()
    {
        var table = Table(Count);
        var backend = new NullBackend();
        var throws = false;
        bool Format(double value, Span<char> destination, out int written)
        {
            if (throws)
            {
                throw new InvalidOperationException("The test's formatter throws.");
            }

            return value.TryFormat(destination, out written, default, System.Globalization.CultureInfo.InvariantCulture);
        }

        PlotSpec Axes(PointLayerSpec layer)
        {
            var spec = Spec(table, layer);
            return spec with { Theme = Theme.Light, ScaleX = ((LinearScaleSpec)spec.ScaleX) with { TickFormat = Format } };
        }

        backend.Tick.GpuTimeScale = 1.5;
        using var a = Engine(backend, Axes(Auto(table, 0, 1)));
        Until(() => Settled(backend, a), () => Draw(backend, a), "A did not settle");
        var nine = SizeFor(a, 9);
        a.SetPlot(Axes(Auto(table, 0, nine)));
        Draw(backend, a);
        var plan = Sharing(backend, 0);
        Assert.Equal(13.5, Layer(a).Switch.LastTime, 1e-3);
        Assert.False(Layer(a).DrewDensity);
        Assert.Equal((7.44, Layer(a).Switch.TermsAtFour), (Math.Round(plan.Time, 4), plan.TimeAtFour));
        Assert.True(plan.TimeAtFour > plan.Time);

        var (time, timeAtFour) = (plan.Time, plan.TimeAtFour);
        throws = true;
        a.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(13, 57), ViewRange.FromValues(13, 57)));
        backend.Images.Sent();
        _ = Assert.Throws<InvalidOperationException>(() => a.RenderFrame());
        Assert.Equal((time, timeAtFour), (plan.Time, plan.TimeAtFour));

        // A frame that enters no layer: the plot's point layer swapped for a line, on the same plan.
        throws = false;
        var line = new LineLayerSpec { X = table.Col<double>("x0"), Y = table.Col<double>("y0") };
        var lines = Spec(table, line);
        a.SetPlot(lines with { Theme = Theme.Light, ScaleX = ((LinearScaleSpec)lines.ScaleX) with { TickFormat = Format } });
        Draw(backend, a);
        Assert.Same(plan, Sharing(backend, 0));
        Assert.Equal((0.0, 0.0), (plan.Time, plan.TimeAtFour));

        a.SetPlot(Axes(Auto(table, 0, nine)));
        Until(() => plan.Time > 0, () => Draw(backend, a), "A did not draw raw points again");
        a.SetPlot(Axes(Auto(table, 0, 1) with { Draw = PointDraw.Density }));
        Draw(backend, a);
        Assert.Same(plan, Sharing(backend, 0));
        Assert.Equal((0.0, 0.0), (plan.Time, plan.TimeAtFour));
    }

    /// <summary>
    /// A density of the drawing plan that would go back alone stays one while the tick's sum with it, the other plan's value
    /// in it, is at or over 11.28 ms (design §5.5.2 "戻り").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B, settled at 1 DIP. A sized to 6 ms, B to 16 ms.
    ///
    /// Steps:
    /// - Draw a tick of A then B. Size B to 7 ms; draw 3 ticks. Size A to 3 ms; draw a tick.
    ///
    /// Expected:
    /// - B draws a density. At 7 ms B alone would go back (7 ms, its time at four times the bin under 14.1, its count), but
    ///   the tick's sum with A's value is 11.44 ms, in the band (and the sum of four times past 14.1: uniform points' terms
    ///   are mostly the overlap's, so the two bounds are not apart here; <see cref="Back_FourTimesOfTheOtherPlans_AndTheBounds"/>
    ///   sets them apart), and it stays a density. With A at 3 ms the sums are 8.44 ms and under 14.1, and B goes back.
    /// </remarks>
    [Fact]
    public void Back_SumWithTheOtherPlanInTheBand_KeepsADensity()
    {
        var table = Table(Count, Count);
        var backend = new NullBackend();
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Settle(backend, a, b);
        var (six, three, over, back) = (SizeFor(a, 6), SizeFor(a, 3), SizeFor(b, 16), SizeFor(b, 7));
        a.SetPlot(Spec(table, Auto(table, 0, six)));
        b.SetPlot(Spec(table, Auto(table, 1, over)));
        Tick(backend, a, b);
        Assert.True(Layer(b).DrewDensity);

        b.SetPlot(Spec(table, Auto(table, 1, back)));
        for (var tick = 0; tick < 3; tick++)
        {
            Tick(backend, a, b);
        }

        var alone = Layer(b).Switch;
        Assert.False(DensitySwitch.Next(true, alone.LastCount, alone.Threshold, alone.LastTime, alone.LastTimeAtFourBins));
        Assert.Equal(11.44, PredictedTime.Fixed + Layer(a).Switch.Terms + alone.Terms, 1e-3);
        Assert.Equal((false, true), (Layer(a).DrewDensity, Layer(b).DrewDensity));

        a.SetPlot(Spec(table, Auto(table, 0, three)));
        Tick(backend, a, b);
        Assert.Equal((false, false), (Layer(a).DrewDensity, Layer(b).DrewDensity));
    }

    /// <summary>
    /// The way back's four times the bin takes the other plans' values at four times too (design §5.5.2 "4 倍をほかの計画にも
    /// 掛ける理由"), and the way back's bounds themselves keep a density (design §5.5.2 "戻り").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A density of the drawing plan drawn as one in the last frame, of terms 1 ms and 1 ms at four times the bin; no other
    ///   layer of the plan. The other plans' terms 5 ms, and at four times 11 ms or 12 ms. Then the other plans' terms set so
    ///   that the sum with the density is exactly 11.28 ms, or its sum at four times exactly 14.1 ms.
    ///
    /// Steps:
    /// - Nominate the way back (<see cref="PointBudget.Nominate"/>) with room for its bytes.
    ///
    /// Expected:
    /// - With the others' four times 11 ms (the sum at four times 13.56 ms) the density goes back; with 12 ms (14.56 ms; with
    ///   their terms once, 7.56 ms, it would) it does not. With the others' terms 9.5 ms at both (points' terms alone), the
    ///   sum is 12.06 ms and it does not, though the sum of four times is under 14.1. At exactly 11.28 ms or exactly 14.1 ms
    ///   it does not; a step under both, it does.
    /// </remarks>
    [Fact]
    public void Back_FourTimesOfTheOtherPlans_AndTheBounds()
    {
        DensitySwitch? Back(double others, double othersAtFour)
        {
            var density = new DensitySwitch(0);
            density.SetSums(1_000, 10_000_000, 1, 1, density: true, wasDensity: true);
            return PointBudget.Nominate([density], others, othersAtFour, double.PositiveInfinity);
        }

        Assert.NotNull(Back(5, 11));
        Assert.Null(Back(5, 12));

        // The others' terms in the sum once: 12.06 ms with them, in the band, though the sums of four times are under 14.1.
        Assert.Null(Back(9.5, 9.5));
        Assert.True(PredictedTime.Clears(PredictedTime.Fixed + 5 + 1, PredictedTime.Fixed + 5 + 1));

        var back = PredictedTime.Threshold * DensitySwitch.Back;
        var (atBack, atBound) = (back - (PredictedTime.Fixed + 1), PredictedTime.Threshold - (PredictedTime.Fixed + 1));
        Assert.Equal(back, PredictedTime.Fixed + atBack + 1);
        Assert.Equal(PredictedTime.Threshold, PredictedTime.Fixed + atBound + 1);
        var (under, underBound) = (atBack - 1e-12, atBound - 1e-12);
        Assert.Null(Back(atBack, underBound));
        Assert.Null(Back(under, atBound));
        Assert.NotNull(Back(under, underBound));
    }

    /// <summary>
    /// A tick's sum of exactly 14.1 ms makes a density; a step under, it does not (design §5.5.2 "tick の時間の和" "和").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A raw layer of the drawing plan of terms 7 ms; the other plans' terms the rest of 14.1 ms past the fixed term, and a
    ///   step under it (checked to the last bit).
    ///
    /// Steps:
    /// - Raise by the tick's sum each.
    ///
    /// Expected:
    /// - At 14.1 ms the layer becomes a density; a step under, it stays raw.
    /// </remarks>
    [Fact]
    public void Sum_AtTheThreshold_MakesADensity()
    {
        var rest = PredictedTime.Threshold - (PredictedTime.Fixed + 7);
        Assert.Equal(PredictedTime.Threshold, PredictedTime.Fixed + rest + 7);
        Assert.True(PredictedTime.Fixed + Math.BitDecrement(rest) + 7 < PredictedTime.Threshold);
        var layer = new DensitySwitch(0);
        layer.SetSums(1_000, 10_000_000, 7, 7, density: false, wasDensity: false);
        PointBudget.RaiseTime([layer], rest);
        Assert.True(layer.Density);

        layer.SetSums(1_000, 10_000_000, 7, 7, density: false, wasDensity: false);
        PointBudget.RaiseTime([layer], Math.BitDecrement(rest));
        Assert.False(layer.Density);
    }

    /// <summary>
    /// Of a figure's two plots whose densities may both go back, one goes back a frame, the shorter time first, though it is
    /// the higher plot's number and needs more bytes (design §5.5.2 "戻り": one layer a frame of the drawing plan).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A figure of two plots side by side on an engine of 1,280 × 360 that waits for its indexes: plot 0 an Auto layer of
    ///   300,000 points, plot 1 an Auto layer of 400,000 points. Both sized to 16 ms, then plot 0 to 3 ms and plot 1 to 2 ms.
    ///
    /// Steps:
    /// - Draw at 16 ms. Draw at 3 and 2 ms. Draw again.
    ///
    /// Expected:
    /// - At 16 ms both draw densities. In the next frame plot 1, the shorter time, goes back and plot 0 stays a density,
    ///   though the tick's sums with both as raw points (3.44 ms) let both. In the frame after, plot 0 goes back too.
    /// </remarks>
    [Fact]
    public void Back_FiguresTwoPlots_OneAFrameTheShorterFirst()
    {
        var table = Table(Count, 400_000);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 1280, 360, 1, _pool) { WaitsForIndexes = true };
        IndexedPointPlan Of(int plot) => (IndexedPointPlan)engine.Figure!.Plans[plot].Panels[0].Layers[0];
        void Show(float first, float second)
        {
            engine.SetFigure(Figure.HConcat(Spec(table, Auto(table, 0, first)), Spec(table, Auto(table, 1, second))));
            backend.Images.Sent();
            engine.RenderFrame();
        }

        Show(1, 1);
        var (over0, over1, back0, back1) = (SizeFor(Of(0).Switch, 16), SizeFor(Of(1).Switch, 16), SizeFor(Of(0).Switch, 3), SizeFor(Of(1).Switch, 2));
        Show(over0, over1);
        Assert.Equal((true, true), (Of(0).DrewDensity, Of(1).DrewDensity));

        Show(back0, back1);
        Assert.True(Of(1).Switch.Needed > Of(0).Switch.Needed);
        Assert.Equal(3.44, PredictedTime.Fixed + Of(0).Switch.Terms + Of(1).Switch.Terms, 1e-3);
        Assert.Equal((true, false), (Of(0).DrewDensity, Of(1).DrewDensity));

        Show(back0, back1);
        Assert.Equal((false, false), (Of(0).DrewDensity, Of(1).DrewDensity));
    }

    /// <summary>
    /// The choice reads another plan's value as that plan last wrote it (design §5.5.2 "1 tick の遅れ"): in ticks of A then
    /// B, a change of B's layer in tick t reaches A's choice in tick t + 1, not in tick t.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B, each an Auto layer, settled at 1 DIP; B sized to 3 ms.
    ///
    /// Steps:
    /// - Draw a tick of A then B. Size B to 5 ms; draw a tick (t), then another (t + 1).
    ///
    /// Expected:
    /// - In tick t, A's choice reads B's terms of 3 ms (B's value of the tick before), and B's choice writes 5 ms's. In tick
    ///   t + 1, A's choice reads 5 ms's.
    /// </remarks>
    [Fact]
    public void Lag_OtherPlansChangeReachesTheNextTick()
    {
        var table = Table(Count, Count);
        var backend = new NullBackend();
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Settle(backend, a, b);
        var (three, five) = (SizeFor(b, 3), SizeFor(b, 5));
        b.SetPlot(Spec(table, Auto(table, 1, three)));
        Tick(backend, a, b);
        var before = Sharing(backend, 1).Time;
        Assert.Equal(3 - PredictedTime.Fixed, before, 1e-3);

        b.SetPlot(Spec(table, Auto(table, 1, five)));
        Draw(backend, a);
        Assert.Equal(before, a.Plan!.Budget.LastOthersTime);
        Draw(backend, b);
        Assert.Equal(5 - PredictedTime.Fixed, Sharing(backend, 1).Time, 1e-3);

        Draw(backend, a);
        Assert.Equal(Sharing(backend, 1).Time, a.Plan.Budget.LastOthersTime);
    }

    /// <summary>
    /// The backend's one time scale multiplies the whole tick's sum of each engine's choice, the other plans' values too
    /// (design §5.5.2 "倍率", §8.4 "倍率"): two plans of a sum of 7.14 ms without the scale, each alone under 14.1 ms even
    /// at 2.0, see 14.28 ms at 2.0, whichever chooses first.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B on one null backend, each an Auto layer, settled at 1 DIP at the scale 1.0; A sized to 4.5 ms and B
    ///   to 4.2 ms at the reference machine's speed, and drawn 3 ticks: both raw.
    ///
    /// Steps:
    /// - Set the backend tick's scale to 2.0. Draw a tick of A then B, or of B then A.
    ///
    /// Expected:
    /// - At 1.0, the sum without the scale is 7.14 ms and both draw raw points. At 2.0, the engine that chooses first counts
    ///   the other's terms, sees 14.28 ms, and its layer draws a density; the sum it leaves is the other's layer alone at
    ///   2.0 (9 ms for A, 8.4 ms for B), past which it would not have switched. The other sees the same sum, its own layer
    ///   alone, and stays raw. Each writes its terms without the scale.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TimeScale_OfTheBackend_MultipliesEachChoicesWholeSum(bool bFirst)
    {
        var table = Table(Count, Count);
        var backend = new NullBackend();
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Settle(backend, a, b);
        a.SetPlot(Spec(table, Auto(table, 0, SizeFor(a, 4.5))));
        b.SetPlot(Spec(table, Auto(table, 1, SizeFor(b, 4.2))));
        for (var tick = 0; tick < 3; tick++)
        {
            Tick(backend, a, b);
        }

        Assert.Equal(7.14, PredictedTime.Fixed + Layer(a).Switch.Terms + Layer(b).Switch.Terms, 1e-3);
        Assert.Equal((false, false), (Layer(a).DrewDensity, Layer(b).DrewDensity));

        backend.Tick.GpuTimeScale = 2;
        var (first, second) = bFirst ? (b, a) : (a, b);

        // The cache's one budget keeps the last choice's values: the first's are read before the second draws.
        Draw(backend, first);
        var (others, left) = (first.Plan!.Budget.LastOthersTime, first.Plan.Budget.LastTickTime);
        Draw(backend, second);
        var otherAlone = bFirst ? 9 : 8.4;
        Assert.Equal((true, false), (Layer(first).DrewDensity, Layer(second).DrewDensity));
        Assert.Equal(Layer(second).Switch.Terms, others, 1e-9);
        Assert.Equal(otherAlone, left, 1e-3);
        Assert.Equal(otherAlone, second.Plan!.Budget.LastTickTime, 1e-3);
        Assert.Equal(Layer(second).Switch.Terms, Sharing(backend, bFirst ? 0 : 1).Time);
    }

    /// <summary>
    /// Ticks of two engines whose tick's sum switches a layer both ways allocate nothing once warm (invariant 3, design
    /// §5.5.2 "実装").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B, each an Auto layer, settled at 1 DIP; A sized to 6 ms and B to 10 ms at the whole view (a tick's
    ///   sum of 14.44 ms). Views of sides 100 and 25 around (50, 50) for B, with the same ticks (the plots have no guides).
    ///
    /// Steps:
    /// - Draw ticks of A then B, B's view the two in turn, for 6 rounds; draw ticks until neither is provisional; collect;
    ///   count 2 rounds.
    ///
    /// Expected:
    /// - In the warm-up, B draws both a density (the whole view's sum) and raw points (the zoomed view's, a sixteenth of the
    ///   points); A draws raw points. 0 bytes.
    /// </remarks>
    [Fact]
    public void Ticks_SwitchingByTheSum_AllocateNothing()
    {
        var table = Table(Count, Count);
        var backend = new NullBackend();
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Settle(backend, a, b);
        a.SetPlot(Spec(table, Auto(table, 0, SizeFor(a, 6))));
        b.SetPlot(Spec(table, Auto(table, 1, SizeFor(b, 10))));
        PanelView2D[] views = [View(100), View(25)];
        var drawn = new bool[views.Length];
        for (var round = 0; round < 6; round++)
        {
            for (var i = 0; i < views.Length; i++)
            {
                b.Views.SetView(Panel, views[i]);
                Tick(backend, a, b);
                drawn[i] = Layer(b).DrewDensity;
                Assert.False(Layer(a).DrewDensity);
            }
        }

        Assert.Equal((true, false), (drawn[0], drawn[1]));
        Until(() => !a.IsProvisional && !b.IsProvisional, () => Tick(backend, a, b), "A and B stayed provisional");
        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var round = 0; round < 2; round++)
            {
                foreach (var view in views)
                {
                    // Each engine drawn alone: Tick's array of params would allocate 40 bytes a tick.
                    b.Views.SetView(Panel, view);
                    Draw(backend, a);
                    Draw(backend, b);
                }
            }
        });

        static PanelView2D View(double side) =>
            new(ViewRange.FromValues(50 - (side / 2), 50 + (side / 2)), ViewRange.FromValues(50 - (side / 2), 50 + (side / 2)));
    }

    /// <summary>
    /// Ticks of A then B with an input that does not change keep both drawings and record nothing (design §5.5.2 "替わる側"):
    /// the density of B, which would go back alone, stays one while A's value is in the sum.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B, settled at 1 DIP, then A sized to 9.86 ms and B to 7 ms (a tick's sum of 15.30 ms; B alone, 7 ms
    ///   and with four times its bin under 14.1 ms, would go back).
    ///
    /// Steps:
    /// - Draw a tick of A then B, then ticks until neither is provisional, then 50 ticks of A then B.
    ///
    /// Expected:
    /// - B draws a density and A raw points in every one of the 50 ticks, and neither records.
    /// </remarks>
    [Fact]
    public void Ticks_InTurnOfAnInputThatStays_KeepTheDrawings()
    {
        var table = Table(Count, Count);
        var backend = new NullBackend();
        using var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        Settle(backend, a, b);
        a.SetPlot(Spec(table, Auto(table, 0, SizeFor(a, 9.86))));
        b.SetPlot(Spec(table, Auto(table, 1, SizeFor(b, 7))));
        Tick(backend, a, b);
        Assert.True(PredictedTime.Clears(Layer(b).Switch.LastTime, Layer(b).Switch.LastTimeAtFourBins));
        Until(() => !a.IsProvisional && !b.IsProvisional, () => Tick(backend, a, b), "A and B stayed provisional");
        var recordings = (a.Plan!.Recordings, b.Plan!.Recordings);
        for (var tick = 0; tick < 50; tick++)
        {
            Tick(backend, a, b);
            Assert.Equal((false, true), (Layer(a).DrewDensity, Layer(b).DrewDensity));
            Assert.Equal(recordings, (a.Plan.Recordings, b.Plan.Recordings));
        }
    }

    /// <summary>
    /// A plan disposed while it draws raw points leaves the tick's sum at the next choice (design §5.5.2 "計画の登録と外し"),
    /// before it would turn quiet: the other plan's density goes back in the next tick.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Engines A and B, settled at 1 DIP, then A sized to 9.86 ms and B to 7 ms: B draws a density, A raw points (A's
    ///   value is its terms, 8.30 ms).
    ///
    /// Steps:
    /// - Draw a tick of A then B. Dispose A. Draw B.
    ///
    /// Expected:
    /// - Before the dispose, B's choice counts A's terms. After it, B's choice counts no other plan, only B is registered,
    ///   and B draws raw points (A, still registered, would have been counted in this tick: it drew in the frame before).
    /// </remarks>
    [Fact]
    public void Dispose_OfAPlanOfTerms_LeavesTheSum()
    {
        var table = Table(Count, Count);
        var backend = new NullBackend();
        var a = Engine(backend, Spec(table, Auto(table, 0, 1)));
        using var b = Engine(backend, Spec(table, Auto(table, 1, 1)));
        try
        {
            Settle(backend, a, b);
            a.SetPlot(Spec(table, Auto(table, 0, SizeFor(a, 9.86))));
            b.SetPlot(Spec(table, Auto(table, 1, SizeFor(b, 7))));
            Tick(backend, a, b);
            Assert.Equal((false, true), (Layer(a).DrewDensity, Layer(b).DrewDensity));
            Assert.Equal(Layer(a).Switch.Terms, b.Plan!.Budget.LastOthersTime, 1e-9);
            Assert.True(Sharing(backend, 0).Time > 0);
        }
        finally
        {
            a.Dispose();
        }

        Draw(backend, b);
        Assert.Equal(1, backend.Images.Plans.Length);
        Assert.Equal(0, b.Plan!.Budget.LastOthersTime);
        Assert.False(Layer(b).DrewDensity);
    }

    /// <summary>
    /// A waiting headless Render's rounds are stages of one tick (design §8.4 "tick の中の段", §5.5.2 "待つヘッドレスの
    /// `Render`"): the cache's frame does not move between them, and another plan that does not draw counts in every
    /// round's sum, the third and later included, so the density the first round chose stays one.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Renderers P and Q on one null backend, each an Auto layer over its own 300,000 points, sized from a first render
    ///   to 9.86 ms (P) and 7 ms (Q): the tick's sum with both is 15.30 ms; Q alone, 7 ms and with four times its bin under
    ///   14.1 ms, may go back.
    ///
    /// Steps:
    /// - Render P. Render Q with a Points layer of 1,400,000 other points added (22 pages not read yet, so the Render waits
    ///   for three rounds or more).
    ///
    /// Expected:
    /// - P's value is its terms. Q's Render took three rounds or more, did not end at the cap, and moved the cache's frame
    ///   by one at most. Q's last round counts P's terms, and Q draws a density.
    /// </remarks>
    [Fact]
    public void WaitingRender_EveryRound_CountsTheOtherPlan()
    {
        var table = Table(Count, Count, 1_400_000);
        var backend = new NullBackend();
        using var p = new HeadlessRenderer(backend, 640, 360, _pool);
        using var q = new HeadlessRenderer(backend, 640, 360, _pool);
        p.Render(Spec(table, Auto(table, 0, 1)));
        q.Render(Spec(table, Auto(table, 1, 1)));
        var (sizeP, sizeQ) = (SizeFor(Layer(p).Switch, 9.86), SizeFor(Layer(q).Switch, 7));

        p.Render(Spec(table, Auto(table, 0, sizeP)));
        Assert.False(Layer(p).DrewDensity);
        Assert.Equal(Layer(p).Switch.Terms, Sharing(backend, 0).Time);

        // A Points layer of 22 pages not read yet: ten reads a round, so the Render waits for three rounds or more.
        var frame = backend.Images.Frame;
        q.Render(Spec(table, Auto(table, 1, sizeQ), Auto(table, 2, 1) with { Draw = PointDraw.Points }));
        Assert.True(q.Rounds >= 3 && !q.Capped, $"The Render took {q.Rounds} rounds, capped {q.Capped}.");
        Assert.InRange(backend.Images.Frame - frame, 0, 1);
        Assert.Equal(Layer(p).Switch.Terms, q.Plan!.Budget.LastOthersTime);
        Assert.True(Layer(q).DrewDensity);
    }

    /// <summary>
    /// Of a figure's two plots whose layers predict the same time to the bit, the tick's sum makes plot 0's layer the
    /// density, and of two such densities plot 0's goes back first (design §5.5.2 "同じ値のときの順": the plot's number,
    /// then the layer's).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A figure of two plots side by side on an engine of 1,280 × 360 that waits for its indexes, each an Auto layer over
    ///   the same 300,000 points at the same size: the same count, bin, and time. Sized from a first frame to 9 ms (a sum of
    ///   16.44 ms), then 16 ms, then 3 ms.
    ///
    /// Steps:
    /// - Draw at 9 ms. Draw at 16 ms. Draw at 3 ms.
    ///
    /// Expected:
    /// - At 9 ms the two times are equal bit for bit; plot 0's layer draws a density and plot 1's raw points. At 16 ms both
    ///   draw densities. At 3 ms plot 0's goes back and plot 1's stays a density.
    /// </remarks>
    [Fact]
    public void Ties_FiguresPlots_ThePlotsNumberFirst()
    {
        var table = Table(Count);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 1280, 360, 1, _pool) { WaitsForIndexes = true };
        IndexedPointPlan Of(int plot) => (IndexedPointPlan)engine.Figure!.Plans[plot].Panels[0].Layers[0];
        void Show(float size)
        {
            engine.SetFigure(Figure.HConcat(Spec(table, Auto(table, 0, size)), Spec(table, Auto(table, 0, size))));
            backend.Images.Sent();
            engine.RenderFrame();
        }

        Show(1);
        var (nine, over, back) = (SizeFor(Of(0).Switch, 9), SizeFor(Of(0).Switch, 16), SizeFor(Of(0).Switch, 3));
        Show(nine);
        Assert.Equal(Of(0).Switch.LastTime, Of(1).Switch.LastTime);
        Assert.Equal((true, false), (Of(0).DrewDensity, Of(1).DrewDensity));

        Show(over);
        Assert.Equal((true, true), (Of(0).DrewDensity, Of(1).DrewDensity));
        Show(back);
        Assert.Equal((false, true), (Of(0).DrewDensity, Of(1).DrewDensity));
    }

    private static IndexedPointPlan Layer(HeadlessRenderer renderer) => (IndexedPointPlan)renderer.Plan!.Panels[0].Layers[0];

    private static IndexedPointPlan Layer(PlotEngine engine, int layer = 0) => (IndexedPointPlan)engine.Plan!.Panels[0].Layers[layer];

    private static ResidencyCache.SharingPlan Sharing(NullBackend backend, int index) => backend.Images.Plans[index];

    private static bool Settled(NullBackend backend, PlotEngine engine) =>
        engine.Plan?.Panels[0].Layers is [IndexedPointPlan part, ..]
        && part.Switch.Role == DensitySwitch.Share.Summed
        && part.SpatialIndex is { IsComplete: true }
        && !engine.IsProvisional;

    /// <summary>Draws ticks of the engines in order until each scanned its full snapshot and none is provisional.</summary>
    private static void Settle(NullBackend backend, params PlotEngine[] engines) =>
        Until(
            () => engines.All(e => Settled(backend, e)),
            () => Tick(backend, engines),
            () =>
                "The engines did not settle: "
                + string.Join(
                    "; ",
                    engines.Select(e =>
                        e.Plan?.Panels[0].Layers is [IndexedPointPlan part, ..]
                            ? $"summed {part.Switch.Role}, complete {part.SpatialIndex?.IsComplete}, provisional {e.IsProvisional}"
                            : "no point layer"
                    )
                )
        );

    /// <summary>Draws a frame of each engine in order: a tick.</summary>
    private static void Tick(NullBackend backend, params PlotEngine[] engines)
    {
        foreach (var engine in engines)
        {
            Draw(backend, engine);
        }
    }

    /// <summary>Draws an engine's frame, the tiles staged before counted as sent, and waits for the reads it asked for.</summary>
    private static void Draw(NullBackend backend, PlotEngine engine)
    {
        backend.Images.Sent();
        engine.RenderFrame();
        _ = backend.Images.Points.AwaitReads();
    }

    /// <summary>Draws until a condition holds, failing past the deadline.</summary>
    private static void Until(Func<bool> done, Action draw, string what) => Until(done, draw, () => what);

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

    /// <summary>Returns the markers' size that makes an engine's layer predict a time, from its last frame's count and bin.</summary>
    private static float SizeFor(PlotEngine engine, double time, int layer = 0) => SizeFor(Layer(engine, layer).Switch, time);

    private static float SizeFor(DensitySwitch layer, double time) => DiameterFor(time, layer.LastCount, layer.LastLargestBin);

    /// <summary>Returns the markers' diameter, in pixels, that makes a count and a largest bin predict a time.</summary>
    private static float DiameterFor(double time, long count, double largestBin)
    {
        var n = count / PredictedTime.PointsUnit;
        var term = time - PredictedTime.Fixed - (PredictedTime.PerPoints * n);
        var area = term / (PredictedTime.Overlap * n * Math.Pow(largestBin, PredictedTime.Exponent));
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

    private PlotEngine Engine(NullBackend backend, PlotSpec spec)
    {
        var engine = new PlotEngine(backend, 640, 360, 1, _pool);
        engine.SetPlot(spec);
        return engine;
    }

    /// <summary>
    /// Returns a table of a pair of columns (x, y) a layer, each of a count of seeded uniform points over [0, 100]² and NaN
    /// in the rows past them, and a facet column of 6 names (f) row by row.
    /// </summary>
    private DataTable Table(params int[] counts)
    {
        var builder = DataTable.Create();
        var rows = counts.Max();
        for (var layer = 0; layer < counts.Length; layer++)
        {
            var random = new Random(680 + layer);
            var (xs, ys) = (new double[rows], new double[rows]);
            for (var i = 0; i < rows; i++)
            {
                (xs[i], ys[i]) = i < counts[layer] ? (random.NextDouble() * 100, random.NextDouble() * 100) : (double.NaN, double.NaN);
            }

            var (x, y) = (Column.Wrap(xs), Column.Wrap(ys));
            _columns.Add(x);
            _columns.Add(y);
            builder = builder.Add($"x{layer}", x).Add($"y{layer}", y);
        }

        string[] six = ["a", "b", "c", "d", "e", "f"];
        return builder.Add("f", Column.Categorical(Enumerable.Range(0, rows).Select(i => (string?)six[i % 6]).ToArray())).Build();
    }
}
