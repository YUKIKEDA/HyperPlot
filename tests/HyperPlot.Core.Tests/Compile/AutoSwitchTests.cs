using System.Diagnostics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The switch of an Auto point layer by the predicted GPU time of its raw points (design §5.5.2 "`Auto` の切り替え",
/// "予測時間", "点の数の上限", "最大のビン", "密度タイルが付く前", "入れ替わりを抑える", "水準が替わるところ", §10 R3b2 row).
/// </summary>
[Collection("Large data")]
public sealed class AutoSwitchTests
{
    private static readonly PanelId Panel = new(0, 0);
    private static readonly string[] Three = ["a", "b", "c"];
    private static readonly string[] Two = ["p", "q"];

    /// <summary>The 41 scenes of design §5.5.2 "製品の計測", the prototype's sweep 8 measured again on the product's NativeAOT build (Issue #624), in its order.</summary>
    private static readonly DesignScene[] Scenes =
    [
        new("d1-uniform", 10_000_000, 1, 9.58, 7.80, Fit.In, false),
        new("d1-s10-p6", 10_000_000, 1, 28.65, 7.86, Fit.In, false),
        new("d1-s10", 10_000_000, 1, 109.88, 7.98, Fit.In, false),
        new("d6-n5e6-s8.49", 5_000_000, 6, 68.72, 9.28, Fit.In, false),
        new("d10-n5e6", 5_000_000, 10, 5.92, 9.85, Fit.In, false),
        new("d6-n5e6-s7", 5_000_000, 6, 101.09, 10.00, Fit.In, false),
        new("d6-uniform-p8", 10_000_000, 6, 2.76, 10.51, Fit.In, false),
        new("d6-n5e6-s6", 5_000_000, 6, 137.60, 10.65, Fit.In, false),
        new("d6-n5e6-s5", 5_000_000, 6, 198.14, 11.52, Fit.In, false),
        new("d12-n5e6", 5_000_000, 12, 5.92, 12.15, Fit.In, false),
        new("d6-uniform", 10_000_000, 6, 9.58, 12.17, Fit.In, false),
        new("d6-uniform-facet6", 10_000_000, 6, 12.03, 12.57, Fit.In, false),
        new("d4-s9", 10_000_000, 4, 118.10, 12.74, Fit.In, false),
        new("d4-s8", 10_000_000, 4, 149.48, 13.20, Fit.In, false),
        new("d4-s7.5", 10_000_000, 4, 170.07, 13.47, Fit.In, false),
        new("d6-n7.5e6-s10", 7_500_000, 6, 83.60, 13.67, Fit.In, false),
        new("d6-s10-p8", 10_000_000, 6, 21.61, 13.75, Fit.In, false),
        new("d4-s7", 10_000_000, 4, 195.23, 13.77, Fit.In, false),
        new("d4-s6.5", 10_000_000, 4, 226.43, 14.12, Fit.Out, true),
        new("d6-s10-p6", 10_000_000, 6, 28.65, 14.42, Fit.In, true),
        new("d6-n7.5e6-s8", 7_500_000, 6, 112.53, 14.54, Fit.In, true),
        new("d8-s30", 8_516_667, 8, 14.86, 14.78, Fit.In, true),
        new("d6-s18", 9_953_765, 6, 33.91, 14.79, Fit.In, true),
        new("d10-n7.5e6", 7_500_000, 10, 8.03, 14.93, Fit.In, true),
        new("d6-s16", 9_996_464, 6, 42.92, 15.51, Fit.In, true),
        new("d8-uniform", 10_000_000, 8, 9.58, 15.67, Fit.In, true),
        new("d6-s14", 9_997_646, 6, 56.06, 16.32, Fit.In, true),
        new("d6-s10-p2", 10_000_000, 6, 61.63, 16.63, Fit.Out, true),
        new("d8-s26", 9_156_178, 8, 19.79, 16.74, Fit.In, true),
        new("d6-s13", 9_999_893, 6, 65.02, 16.81, Fit.In, true),
        new("d6-s12.5", 9_999_893, 6, 70.32, 17.08, Fit.Split, true),
        new("d6-s12", 9_999_957, 6, 76.30, 17.37, Fit.Out, true),
        new("d6-s11", 10_000_000, 6, 90.81, 18.02, Fit.Out, true),
        new("d6-s10", 10_000_000, 6, 109.88, 18.77, Fit.Out, true),
        new("d12-n7.5e6", 7_500_000, 12, 8.03, 18.79, Fit.Out, true),
        new("d8-s22", 9_703_151, 8, 27.64, 18.98, Fit.Out, true),
        new("d8-s20", 9_865_447, 8, 33.44, 20.13, Fit.Out, true),
        new("d10-n1e7", 10_000_000, 10, 9.58, 20.17, Fit.Out, true),
        new("d8-s18", 9_953_765, 8, 33.91, 20.36, Fit.Out, true),
        new("d8-s16", 9_996_464, 8, 42.92, 21.60, Fit.Out, true),
        new("d12-n1e7", 10_000_000, 12, 9.58, 25.67, Fit.Out, true),
    ];

    /// <summary>The 3 scenes of the same table that the fit did not use (Issue #624): uneven parts, 16 DIP, and 2.5e6 points.</summary>
    private static readonly DesignScene[] Added =
    [
        new("d12-n2.5e6-s5", 2_500_000, 12, 104.83, 14.00, Fit.In, false),
        new("d16-n5e6", 5_000_000, 16, 5.92, 18.00, Fit.Out, true),
        new("d6-s10-p6-uneven", 10_000_000, 6, 100.08, 18.39, Fit.Out, true),
    ];

    private static double _sink;

    /// <summary>
    /// The predicted time of each of the 41 scenes that set the formula equals the design's table to within 0.01 ms, and
    /// the threshold puts every scene that did not fit 16.7 ms on the density side, the 3 scenes the fit did not use
    /// included (design §5.5.2 "予測時間", "境目", "製品の計測").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The design's table of the product's measurement, as it writes it: the upper count of the points in view, the
    ///   markers' diameter in pixels (DIPs at the scale 1), the largest bin of the tiles, the predicted time from the
    ///   written coefficients to 0.01 ms, and whether the scene fit 16.7 ms (in, out, or split between rounds). The facet's
    ///   scene draws 1e7 points over its six panels.
    ///
    /// Steps:
    /// - Compute the product's predicted time of each scene from its count, diameter, and largest bin, and the drawing an
    ///   Auto layer of the default threshold takes from raw points.
    ///
    /// Expected:
    /// - Each time is within 0.01 ms of the table's (the table rounds to 0.01 ms); d6-uniform is 12.17 and d12-n1e7 25.67.
    /// - d4-s6.5 is 14.117 ms and d4-s7 13.773 ms, to within 0.001 ms, on either side of 14.1.
    /// - Each scene's drawing is the table's (a density from 14.12 ms up, raw points to 13.77 ms): the 12 scenes that did
    ///   not fit and the one split between rounds draw a density; 18 stay raw points; 10 scenes that fit draw a density
    ///   too, 23 densities in all.
    /// - Of the 3 scenes the fit did not use, the 2 that did not fit (16 DIP, and 9 points in 10 in one of 6 parts) draw a
    ///   density and the one that fit (2.5e6 points of 12 DIP) stays raw points.
    /// </remarks>
    [Fact]
    public void PredictedTime_OfTheDesignsScenes_MatchesItsTable()
    {
        var (raw, outside, split, fitting) = (0, 0, 0, 0);
        foreach (var scene in Added)
        {
            var time = Of(scene.Points, scene.Diameter, scene.LargestBin);
            Assert.True(Math.Abs(time - scene.Time) <= 0.01, $"{scene.Name}: {time:F4} ms against the table's {scene.Time} ms.");
            Assert.Equal(scene.Fit != Fit.In, scene.Density);
            Assert.Equal(scene.Density, DensitySwitch.Next(false, scene.Points, 10_000_000, time, time));
        }

        foreach (var scene in Scenes)
        {
            var time = Of(scene.Points, scene.Diameter, scene.LargestBin);
            Assert.True(Math.Abs(time - scene.Time) <= 0.01, $"{scene.Name}: {time:F4} ms against the table's {scene.Time} ms.");
            var density = DensitySwitch.Next(density: false, scene.Points, 10_000_000, time, Of(scene.Points, scene.Diameter, 4 * scene.LargestBin));
            Assert.Equal(scene.Density, density);
            switch (scene.Fit)
            {
                case Fit.Out:
                    Assert.True(density, scene.Name);
                    outside++;
                    break;
                case Fit.Split:
                    Assert.True(density, scene.Name);
                    split++;
                    break;
                case Fit.In when density:
                    fitting++;
                    break;
                default:
                    raw++;
                    break;
            }
        }

        Assert.Equal((18, 12, 1, 10), (raw, outside, split, fitting));
        Assert.Equal(14.117, Time("d4-s6.5"), 0.001);
        Assert.Equal(13.773, Time("d4-s7"), 0.001);
        Assert.Equal(12.17, Time("d6-uniform"), 0.01);
        Assert.Equal(25.67, Time("d12-n1e7"), 0.01);

        static double Time(string name)
        {
            var scene = Scenes.Single(s => s.Name == name);
            return Of(scene.Points, scene.Diameter, scene.LargestBin);
        }
    }

    /// <summary>
    /// The predicted time's third term is 0 for a layer of no point or of a largest bin of 0, and it grows with the
    /// largest bin to the power 0.37 (design §5.5.2 "予測時間").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - None.
    ///
    /// Steps:
    /// - Compute the time of 0 points (6 px, a largest bin of 100), of 5e6 points with a largest bin of 0, and of 1e7 points
    ///   of 6 px with largest bins of 1 and 100.
    ///
    /// Expected:
    /// - 1.56 and 1.56 + 3.055 exactly. 1.56 + 6.11 + 0.0690 × 9π and the same with 100^0.37 = 5.4954 times the term (to
    ///   within 1e-4 of the factor), to within 1e-12 for the first and 1e-3 for the second.
    /// </remarks>
    [Fact]
    public void PredictedTime_NoPointOrNoBin_HasNoOverlapTerm()
    {
        Assert.Equal(1.56, Of(0, 6, 100));
        Assert.Equal(1.56 + 3.055, Of(5_000_000, 6, 0), 12);
        var term = 0.0690 * 9 * Math.PI;
        Assert.Equal(1.56 + 6.11 + term, Of(10_000_000, 6, 1), 12);
        Assert.Equal(1.56 + 6.11 + (5.4954 * term), Of(10_000_000, 6, 100), 1e-3);
    }

    /// <summary>
    /// From raw points a layer switches at a predicted time of 14.1 ms or a count above the threshold; from a density it
    /// goes back only when the count is under 0.8 times the threshold, the time under 11.28 ms, and the time of four times
    /// the largest bin under 14.1 ms, each at its exact end (design §5.5.2 "入れ替わりを抑える").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A threshold of 10,000 points; the time's ends as the design writes them, 14.1 ms and 11.28 ms, not from the
    ///   product's constants. 14.1 is a double the code holds as it is; 14.1 × 0.8 in doubles is one unit in the last place
    ///   above the double 11.28, so the back end is checked 1e-9 ms on each side of 11.28.
    ///
    /// Steps:
    /// - From raw points: a time of exactly 14.1 and one unit in the last place under it; a count of 10,000 and 10,001.
    /// - From a density, with the other two conditions met: a time of 11.28 + 1e-9 and 11.28 − 1e-9; a time of four bins of
    ///   exactly 14.1 and just under it; a count of 8,000 and 7,999. Then each condition alone left in its band.
    ///
    /// Expected:
    /// - From raw points: density at 14.1 and above 10,000 points; raw points just under 14.1 and at 10,000.
    /// - From a density: raw points only when all three are under their ends; a density when any one is at its end.
    /// </remarks>
    [Fact]
    public void Next_AtTheEndsOfEachBand_SwitchesOrHolds()
    {
        const long Threshold = 10_000;
        const double Top = 14.1;
        var under = Math.BitDecrement(Top);
        var (overBack, underBack) = (11.28 + 1e-9, 11.28 - 1e-9);

        Assert.True(DensitySwitch.Next(false, 0, Threshold, Top, Top));
        Assert.False(DensitySwitch.Next(false, 0, Threshold, under, 100));
        Assert.False(DensitySwitch.Next(false, Threshold, Threshold, 0, 0));
        Assert.True(DensitySwitch.Next(false, Threshold + 1, Threshold, 0, 0));

        // From a density: the three conditions met, then each alone at its end.
        Assert.False(DensitySwitch.Next(true, 7_999, Threshold, underBack, under));
        Assert.True(DensitySwitch.Next(true, 7_999, Threshold, overBack, under));
        Assert.True(DensitySwitch.Next(true, 7_999, Threshold, underBack, Top));
        Assert.True(DensitySwitch.Next(true, 8_000, Threshold, underBack, under));

        // Each one alone left in its band, the others well under theirs.
        Assert.True(DensitySwitch.Next(true, 9_000, Threshold, 2, 2));
        Assert.True(DensitySwitch.Next(true, 0, Threshold, 12, 12));
        Assert.True(DensitySwitch.Next(true, 0, Threshold, 2, 15));
        Assert.False(DensitySwitch.Next(true, 0, Threshold, 2, 2));
    }

    /// <summary>
    /// A layer drawn as a density whose time falls under 11.28 ms stays a density while the time of four times its
    /// largest bin is 14.1 ms or more (design §5.5.2 "水準が替わるところ"): the scene d6-n5e6-s6 stays, and d6-n5e6-s7 and
    /// d6-n5e6-s8.49 go back.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The three scenes of 5e6 points and 6 px from the design's table, with their largest bins 101.09, 137.60, and 68.72;
    ///   the default threshold, whose 0.8 times is above 5e6 points.
    ///
    /// Steps:
    /// - From a density, compute the drawing of each.
    /// - The design's example: 5e6 points whose third term is 6.665 ms, 11.28 ms and 15.75 ms with four times the bin.
    ///
    /// Expected:
    /// - The times 10.00, 10.65, and 9.28 ms are all under 11.28; four times the bin gives 13.60 (under 14.1), 14.69, and
    ///   under 14.1 ms.
    /// - d6-n5e6-s6 stays a density; d6-n5e6-s7 and d6-n5e6-s8.49 go back to raw points.
    /// - The example's 1.56 + 3.055 + 6.665 × 4^0.37 is 15.75 ms to within 0.01 ms, and it stays a density.
    /// </remarks>
    [Fact]
    public void Next_FromADensity_HoldsWhileFourTimesTheBinReachesTheThreshold()
    {
        bool Back(string name, double expectedTime, double expectedAtFour)
        {
            var scene = Scenes.Single(s => s.Name == name);
            var (time, atFour) = (Of(scene.Points, scene.Diameter, scene.LargestBin), Of(scene.Points, scene.Diameter, 4 * scene.LargestBin));
            Assert.Equal(expectedTime, time, 0.02);
            Assert.True(time < 11.28);
            if (!double.IsNaN(expectedAtFour))
            {
                Assert.Equal(expectedAtFour, atFour, 0.02);
            }

            return !DensitySwitch.Next(true, scene.Points, 10_000_000, time, atFour);
        }

        Assert.True(Back("d6-n5e6-s7", 10.00, 13.60));
        Assert.False(Back("d6-n5e6-s6", 10.65, 14.69));
        Assert.True(Back("d6-n5e6-s8.49", 9.28, double.NaN));
        var example = 1.56 + 3.055 + (6.665 * Math.Pow(4, 0.37));
        Assert.Equal(15.75, example, 0.01);
        Assert.True(DensitySwitch.Next(true, 5_000_000, 10_000_000, 11.28, example));
    }

    /// <summary>
    /// A layer whose largest bin goes back and forth between ρ and up to 4ρ from frame to frame, its count the same,
    /// changes its drawing once at most, whatever ρ and wherever it starts (design §5.5.2 "水準が替わるところ").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Counts of 1e6, 2.5e6, 5e6, and 7.5e6 points (under 0.8 times the default threshold); diameters of 2, 4, 6, 8, 10,
    ///   and 12 px; largest bins ρ from 0.5 to 400 in steps of 2^(1/4); jumps k of 1.01, 1.5, 2, 3, and 4.
    ///
    /// Steps:
    /// - For each case and each start (raw points, a density), draw 12 frames whose largest bin is ρ, kρ, ρ, kρ, ...
    ///
    /// Expected:
    /// - The drawing changes at most once over the 12 frames; the cases include ones that switch once.
    /// </remarks>
    [Fact]
    public void Next_LargestBinWaveringByALevel_SwitchesOnceAtMost()
    {
        var switched = 0;
        foreach (var count in new long[] { 1_000_000, 2_500_000, 5_000_000, 7_500_000 })
        {
            foreach (var diameter in new double[] { 2, 4, 6, 8, 10, 12 })
            {
                for (var rho = 0.5; rho < 400; rho *= Math.Pow(2, 0.25))
                {
                    foreach (var jump in new[] { 1.01, 1.5, 2, 3, 4 })
                    {
                        foreach (var start in new[] { false, true })
                        {
                            var (density, changes) = (start, 0);
                            for (var frame = 0; frame < 12; frame++)
                            {
                                var bin = frame % 2 == 0 ? rho : jump * rho;
                                var next = DensitySwitch.Next(
                                    density,
                                    count,
                                    10_000_000,
                                    Of(count, diameter, bin),
                                    Of(count, diameter, PredictedTime.LevelJump * bin)
                                );
                                changes += next != density ? 1 : 0;
                                density = next;
                            }

                            Assert.True(changes <= 1, $"{changes} changes at {count} points, {diameter} px, ρ {rho}, k {jump}.");
                            switched += changes;
                        }
                    }
                }
            }
        }

        Assert.True(switched > 0);
    }

    /// <summary>
    /// The predicted time and the next drawing allocate nothing (design §5.5.2 "予測時間", invariant 3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - None.
    ///
    /// Steps:
    /// - Compute 1,000 times and drawings, counting the thread's allocations.
    ///
    /// Expected:
    /// - 0 bytes; the sink of the results is not 0.
    /// </remarks>
    [Fact]
    public void PredictedTime_AndNext_AllocateNothing()
    {
        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var i = 0; i < 1_000; i++)
            {
                var time = Of(1_000_000 + i, 6, 10 + i);
                _sink += time + (DensitySwitch.Next(i % 2 == 0, i, 10_000_000, time, time) ? 1 : 0);
            }
        });
        Assert.NotEqual(0, _sink);
    }

    /// <summary>
    /// The count of the points in view is the sum over every part of the layer, its facet panels' included, and the largest
    /// bin the greatest part's, not their sum; one drawing goes to every panel, so a facet whose summed count predicts
    /// 14.1 ms or more draws a density in every panel though each panel alone predicts less (design §5.5.2 "予測時間").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 240,000 seeded uniform points over [0, 100)², colored by 3 names and faceted by 2, row by row: 6 parts of 40,000
    ///   points. Auto, 6 DIPs; the tiles of the parts' indexes made from 2,048 points. An engine that waits for its indexes,
    ///   the view [0, 100]², which holds every point.
    ///
    /// Steps:
    /// - Draw the view. Then set the markers' size so that the summed count predicts 15 ms, and draw again.
    ///
    /// Expected:
    /// - Two panels of three parts, one switch for all six, a panel's own for each three. The count is 240,000, both panels'
    ///   points; the largest bin is the greatest of the parts' tops, less than their sum; the time is the formula's of them.
    /// - At the new size the time is 15 ms to within 1e-9, the time of one panel's 120,000 points under 14.1 ms, and every
    ///   part of both panels draws a density; at the first size, raw points.
    /// </remarks>
    [Fact]
    public void Count_SumsEveryPartOfEveryPanel_AndTheLargestBinIsTheGreatest()
    {
        const int Count = 240_000;
        var random = new Random(601);
        using var xs = Column.Wrap(Enumerable.Range(0, Count).Select(_ => random.NextDouble() * 100).ToArray());
        using var ys = Column.Wrap(Enumerable.Range(0, Count).Select(_ => random.NextDouble() * 100).ToArray());
        var table = DataTable
            .Create()
            .Add("x", xs)
            .Add("y", ys)
            .Add("c", Column.Categorical(Enumerable.Range(0, Count).Select(i => (string?)Three[i % 3]).ToArray()))
            .Add("f", Column.Categorical(Enumerable.Range(0, Count).Select(i => (string?)Two[(i / 3) % 2]).ToArray()))
            .Build();
        PlotSpec Spec(float size) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    ColorBy = table.Cat("c").ToColumnRef(),
                    Size = size,
                }
            ) with
            {
                Facet = new FacetWrapSpec { By = table.Cat("f").ToColumnRef() },
            };

        using var pool = new PlotWorkerPool(4) { IndexTuning = SmallTiles };
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 960, 480, pool: pool) { WaitsForIndexes = true };
        engine.SetPlot(Spec(6));
        engine.RenderFrame();
        var panels = engine.Plan!.Panels;
        Assert.Equal(2, panels.Count);
        var parts = panels.SelectMany(p => ((SplitPlan)p.Layers[0]).Parts.Cast<IndexedPointPlan>()).ToArray();
        Assert.Equal(6, parts.Length);
        Assert.All(parts, p => Assert.Same(parts[0].Switch, p.Switch));
        Assert.NotSame(parts[0].Panel, parts[3].Panel);
        Assert.All(parts[..3], p => Assert.Same(parts[0].Panel, p.Panel));
        var choice = parts[0].Switch;
        Assert.Equal((long)Count, choice.LastCount);
        var tops = parts.Select(p => p.PieceTop).ToArray();
        Assert.All(tops, t => Assert.True(t > 0));
        Assert.Equal(tops.Max(), choice.LastLargestBin);
        Assert.True(choice.LastLargestBin < tops.Sum());
        Assert.Equal(Of(Count, 6, tops.Max()), choice.LastTime);
        Assert.All(parts, p => Assert.False(p.DrewDensity));

        // The diameter whose summed count predicts 15 ms: the third term is 15 − 1.56 − 6.11 n.
        var n = Count / PredictedTime.PointsUnit;
        var term = 15 - PredictedTime.Fixed - (PredictedTime.PerPoints * n);
        var area = term / (PredictedTime.Overlap * n * Math.Pow(choice.LastLargestBin, PredictedTime.Exponent));
        var diameter = (float)Math.Sqrt(area * 4 / Math.PI);
        engine.SetPlot(Spec(diameter));
        engine.RenderFrame();
        Assert.Equal((long)Count, choice.LastCount);
        Assert.Equal(15, choice.LastTime, 1e-4);
        Assert.True(Of(Count / 2, diameter, choice.LastLargestBin) < PredictedTime.Threshold);
        Assert.All(parts, p => Assert.True(p.DrewDensity));
    }

    /// <summary>
    /// Over a zoom in and out, an Auto layer whose count stays under its threshold draws a density exactly when the
    /// predicted time and its band say so, from the last frame's drawing; its largest bin is the greatest of its parts'
    /// tops, and the density's top where it draws one (design §5.5.2 "予測時間", "最大のビン", "入れ替わりを抑える").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12 around (50, 50), colored by 3 names row by row; Auto with the
    ///   default threshold; the tiles of the indexes made from 2,048 points; an engine of 640 × 360 that waits for its
    ///   indexes. The markers' size is set from the first frame so that the whole view predicts 20 ms.
    ///
    /// Steps:
    /// - Zoom from the whole view [0, 100]² to a side of 2 around (50, 50) in 120 steps, and out again, drawing each view.
    ///
    /// Expected:
    /// - At each view: every part draws alike; the drawing is the next one from the last frame's by the summed count, the
    ///   time, and the time of four times the largest bin; the time is the formula's of the count, the diameter, and the
    ///   largest bin; the largest bin is the greatest of the parts' tops, and equals the panel's top where it draws a
    ///   density; the count never passes the threshold.
    /// - The walk draws a density at the whole view and raw points at a side of 2, and holds each drawing over a view whose
    ///   time lies between 11.28 and 14.1 ms: a density zooming in and raw points zooming out.
    /// </remarks>
    [Fact]
    public void Zoom_SwitchesByThePredictedTimeWithItsBand()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 602);
        var (table, categories) = (blob.Table, blob.Categories);
        PlotSpec Spec(float size, long threshold) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    ColorBy = categories,
                    Size = size,
                    DensityThreshold = threshold,
                }
            );

        using var pool = new PlotWorkerPool(4) { IndexTuning = SmallTiles };
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360, pool: pool) { WaitsForIndexes = true };
        engine.SetPlot(Spec(1, 10_000_000));
        engine.RenderFrame();
        IndexedPointPlan[] Parts() => [.. ((SplitPlan)engine.Plan!.Layers[0]).Parts.Cast<IndexedPointPlan>()];
        var choice = Parts()[0].Switch;
        var diameter = DiameterFor(20, choice.LastCount, choice.LastLargestBin);

        // A new threshold forgets the drawing: the walk starts from raw points.
        engine.SetPlot(Spec(diameter, 9_999_999));
        var sides = Enumerable.Range(0, 121).Select(i => 100 * Math.Pow(0.02, i / 120.0)).ToArray();
        var (last, heldDensity, heldPoints) = (false, false, false);
        var drawn = new List<bool>();
        foreach (var side in sides.Concat(sides.Reverse()))
        {
            var half = side / 2;
            engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(50 - half, 50 + half), ViewRange.FromValues(50 - half, 50 + half)));
            backend.Images.Sent();
            engine.RenderFrame();
            var parts = Parts();
            var density = Assert.Single(parts.Select(p => p.DrewDensity).Distinct());
            choice = parts[0].Switch;
            Assert.True(choice.LastCount <= 9_999_999);
            Assert.Equal(DensitySwitch.Next(last, choice.LastCount, 9_999_999, choice.LastTime, choice.LastTimeAtFourBins), density);
            Assert.Equal(Of(choice.LastCount, diameter, choice.LastLargestBin), choice.LastTime);
            Assert.Equal(Of(choice.LastCount, diameter, 4 * choice.LastLargestBin), choice.LastTimeAtFourBins);
            Assert.Equal(parts.Max(p => p.PieceTop), choice.LastLargestBin);
            if (density)
            {
                Assert.Equal(parts[0].Panel.Top, choice.LastLargestBin);
            }

            var band = choice.LastTime >= 11.28 && choice.LastTime < 14.1;
            (heldDensity, heldPoints) = (heldDensity || (band && density), heldPoints || (band && !density));
            last = density;
            drawn.Add(density);
        }

        Assert.True(drawn[0]);
        Assert.False(drawn[120]);
        Assert.True(heldDensity && heldPoints);
    }

    /// <summary>
    /// Before a full snapshot's density tiles come, the largest bin is the estimate from its resident cells in view, the
    /// greatest "points over the area on the screen", a cell smaller than a bin of the chosen level over the bin's area;
    /// a time that reaches 14.1 ms with it draws a density; once the tiles come, the largest bin is the tiles' (design
    /// §5.5.2 "密度タイルが付く前").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 6 around (50, 50); Auto; an engine of 640 × 360 that does not wait, on
    ///   a pool of 4 whose index builds stop after their full snapshot until the test lets them go.
    ///
    /// Steps:
    /// - Draw frames until the part scans a full snapshot; check that it has no tiles. Compute the estimate in the test from
    ///   the snapshot's resident cells, the view [0, 100]², and the panel of 640 × 360 pixels.
    /// - Set the markers' size so that the time with the estimate is 16 ms, and draw a frame.
    /// - Let the build go, and draw until the snapshot has its tiles.
    ///
    /// Expected:
    /// - Before the tiles: the largest bin is the test's estimate to within 1e-9 of it, and above 0; at the new size the
    ///   time is 16 ms, the time of four times the bin is the formula's of four times the estimate, the count is under the
    ///   threshold, and the layer draws a density.
    /// - After: the largest bin is the part's top of its tiles, and the estimate is no greater than it.
    /// </remarks>
    [Fact]
    public void BeforeTheTiles_TheLargestBinIsTheResidentCellsEstimate()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 6, seed: 603);
        var table = blob.Table;
        using var hold = new BuildHold(SpatialJob.PublishFull);
        using var pool = new PlotWorkerPool(4) { IndexTuning = SpatialIndexTuning.Default with { JobEnded = hold.OnJob } };
        PlotSpec Spec(float size) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    Size = size,
                }
            );

        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360, pool: pool);
        var clock = Stopwatch.StartNew();
        try
        {
            engine.SetPlot(Spec(1));
            IndexedPointPlan? plan = null;
            while (plan is null || plan.Switch.LastTime == 0)
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "No full snapshot was scanned in 60 s.");
                backend.Images.Sent();
                engine.RenderFrame();
                plan = engine.Plan?.Layers is [IndexedPointPlan p, ..] ? p : null;
            }

            var snapshot = plan.SpatialIndex!.Acquire();
            try
            {
                Assert.Equal(SpatialStage.Full, snapshot.Stage);
                Assert.Null(snapshot.Tiles);
                var expected = Estimate(snapshot, plan.TileLevel, 640, 360);
                Assert.True(expected > 0);
                Assert.Equal(expected, plan.Switch.LastLargestBin, expected * 1e-9);
                Assert.Equal(plan.Estimate, plan.Switch.LastLargestBin);
            }
            finally
            {
                snapshot.Release();
            }

            var choice = plan.Switch;
            var diameter = DiameterFor(16, choice.LastCount, choice.LastLargestBin);
            engine.SetPlot(Spec(diameter));
            backend.Images.Sent();
            engine.RenderFrame();
            Assert.Same(plan, engine.Plan!.Layers[0]);
            Assert.Equal(16, choice.LastTime, 1e-4);
            Assert.Equal(Of(choice.LastCount, diameter, 4 * plan.Estimate), choice.LastTimeAtFourBins);
            Assert.True(choice.LastCount <= 10_000_000);
            Assert.True(plan.DrewDensity);

            hold.Release();
            Eventually.Completes(plan.SpatialIndex!.WhenComplete());
            backend.Images.Sent();
            engine.RenderFrame();
            Assert.Equal(plan.PieceTop, choice.LastLargestBin);
            Assert.True(plan.Estimate <= plan.PieceTop);
        }
        finally
        {
            hold.Release();
        }
    }

    /// <summary>
    /// On a view whose every piece reads a tile of the chosen level, the estimate from the resident cells is no greater than
    /// the largest bin of the tiles, for uniform, clustered, and coincident points (design §5.5.2 "密度タイルが付く前").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 seeded points of each kind: uniform over [0, 100)²; a normal blob of σ 4 around (50, 50); 120,000 points at
    ///   (50, 50) itself and 80,000 uniform. Auto at 1 DIP; the tiles made from 2,048 points; a plan of 640 × 360 that waits.
    ///
    /// Steps:
    /// - Render the whole view, and squares of sides 100 / 2^k for k from 1 to 6 around (50, 50) and around (35, 60).
    ///
    /// Expected:
    /// - At each view whose pieces all read a tile of the chosen level, the estimate is above 0 and no greater than the
    ///   pieces' top (to within 1e-12 of it); each kind has two such views or more.
    /// </remarks>
    [Theory]
    [InlineData("uniform")]
    [InlineData("cluster")]
    [InlineData("coincident")]
    public void Estimate_WhereTheChosenLevelHasTiles_IsNoGreaterThanTheTiles(string kind)
    {
        const int Count = 200_000;
        var random = new Random(604);
        var (x, y) = (new double[Count], new double[Count]);
        for (var i = 0; i < Count; i++)
        {
            (x[i], y[i]) = kind switch
            {
                "uniform" => (random.NextDouble() * 100, random.NextDouble() * 100),
                "cluster" => Normal(random, 4),
                _ => i < 120_000 ? (50.0, 50.0) : (random.NextDouble() * 100, random.NextDouble() * 100),
            };
        }

        using var xs = Column.Wrap(x);
        using var ys = Column.Wrap(y);
        var table = DataTable.Create().Add("x", xs).Add("y", ys).Build();
        using var pool = new PlotWorkerPool(4) { IndexTuning = SmallTiles };
        using var plan = TestPlans.Create(pool, 640, 360);
        var point = new PointLayerSpec
        {
            X = table.Col<double>("x"),
            Y = table.Col<double>("y"),
            Size = 1,
        };
        var checkedViews = 0;
        foreach (var (cx, cy, side) in Views())
        {
            _ = plan.Render(
                GeomTesting.Spec(table, point) with
                {
                    ScaleX = Scale.Linear().WithDomain(cx - (side / 2), cx + (side / 2)),
                    ScaleY = Scale.Linear().WithDomain(cy - (side / 2), cy + (side / 2)),
                }
            );
            var layer = (IndexedPointPlan)plan.Layers[0];
            var pieces = layer.Pieces.ToArray();
            if (pieces.Length == 0 || !pieces.All(p => p.TileLevel == layer.TileLevel))
            {
                continue;
            }

            Assert.True(layer.Estimate > 0);
            Assert.True(
                layer.Estimate <= layer.PieceTop * (1 + 1e-12),
                $"{kind} at ({cx}, {cy}), side {side}: {layer.Estimate} over {layer.PieceTop}."
            );
            checkedViews++;
        }

        Assert.True(checkedViews >= 2, $"{checkedViews} views of {kind} read tiles of the chosen level alone.");

        static IEnumerable<(double X, double Y, double Side)> Views()
        {
            yield return (50, 50, 100);
            for (var k = 1; k <= 6; k++)
            {
                yield return (50, 50, 100 / Math.Pow(2, k));
                yield return (35, 60, 100 / Math.Pow(2, k));
            }
        }
    }

    /// <summary>
    /// The estimate reads the resident cells that touch the view itself, also on axes that clamp, where the cells outside
    /// the view are drawn at its ends (design §5.5.2 "密度タイルが付く前", "クランプする軸").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 seeded points: 100,000 of a normal blob of σ 1 around (80, 80) and 100,000 uniform over [0, 100)². Auto at
    ///   1 DIP; both scales clamp; a plan of 640 × 360 that waits.
    ///
    /// Steps:
    /// - Render the view [0, 50]², which the blob lies outside.
    ///
    /// Expected:
    /// - The estimate is the test's, over the cells that touch [0, 50]², to within 1e-9 of it; the same estimate over every
    ///   resident cell is more than 10 times greater (the blob's cells).
    /// </remarks>
    [Fact]
    public void Estimate_OnAxesThatClamp_ReadsTheCellsOfTheViewOnly()
    {
        const int Count = 200_000;
        var random = new Random(609);
        var (x, y) = (new double[Count], new double[Count]);
        for (var i = 0; i < Count; i++)
        {
            (x[i], y[i]) =
                i < Count / 2
                    ? (80 + (Normal(random, 1).X - 50), 80 + (Normal(random, 1).Y - 50))
                    : (random.NextDouble() * 100, random.NextDouble() * 100);
        }

        using var xs = Column.Wrap(x);
        using var ys = Column.Wrap(y);
        var table = DataTable.Create().Add("x", xs).Add("y", ys).Build();
        using var pool = new PlotWorkerPool(4);
        using var plan = TestPlans.Create(pool, 640, 360);
        _ = plan.Render(
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    Size = 1,
                }
            ) with
            {
                ScaleX = Scale.Linear().WithDomain(0, 50) with { Clamp = true },
                ScaleY = Scale.Linear().WithDomain(0, 50) with { Clamp = true },
            }
        );
        var layer = (IndexedPointPlan)plan.Layers[0];
        var snapshot = layer.SpatialIndex!.Acquire();
        try
        {
            var inView = Estimate(snapshot, layer.TileLevel, 640, 360, side: 50);
            Assert.Equal(inView, layer.Estimate, inView * 1e-9);
            Assert.True(Estimate(snapshot, layer.TileLevel, 640, 360, side: 50, everyCell: true) > 10 * inView);
        }
        finally
        {
            snapshot.Release();
        }
    }

    /// <summary>
    /// A resident cell's estimate is its count over its area on the screen, or over a bin's area when the cell is smaller;
    /// a collapsed axis, a count of 0, NaN, and areas past a double give 0, never NaN or infinity (design §5.5.2
    /// "密度タイルが付く前").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A count of 1,000 points; pixels a unit of 10 along x and −20 along y (a y axis that points down).
    ///
    /// Steps:
    /// - A cell of 2 × 3 units over a bin of 100 px²; one of 0.1 × 0.1 over a bin of 4 px².
    /// - A width of 0 (0 pixels a unit along x, so a bin of 0 too); a count of 0 on that width and on a cell of positive area;
    ///   NaN pixels a unit, a NaN extent, and a NaN bin; extents of 1e300 at 10 pixels a unit (an area past a double), and
    ///   extents of 1e300 at 1e-300 pixels a unit (an area of 1 px², whose extents' product alone is past a double).
    ///
    /// Expected:
    /// - 1,000 / 1,200 and 1,000 / 4 = 250.
    /// - 0 for each of the others but the last, whose estimate is 1,000 / 4 over a bin of 4 px²; none is NaN or infinite.
    /// </remarks>
    [Fact]
    public void CellEstimate_CollapsedNaNOrHugeArea_IsFinite()
    {
        Assert.Equal(1_000.0 / 1_200, DensityMath.CellEstimate(1_000, 2, 3, 10, -20, 100), 12);
        Assert.Equal(250, DensityMath.CellEstimate(1_000, 0.1, 0.1, 10, 10, 4), 12);
        double[] zeros =
        [
            DensityMath.CellEstimate(1_000, 2, 3, 0, -20, DensityMath.BinArea(2, 3, 0, -20)),
            DensityMath.CellEstimate(0, 2, 3, 0, -20, 0),
            DensityMath.CellEstimate(0, 2, 3, 10, -20, 100),
            DensityMath.CellEstimate(1_000, 2, 3, double.NaN, -20, 100),
            DensityMath.CellEstimate(1_000, double.NaN, 3, 10, -20, 100),
            DensityMath.CellEstimate(1_000, 2, 3, 10, -20, double.NaN),
            DensityMath.CellEstimate(1_000, 1e300, 1e300, 10, 10, 100),
        ];
        Assert.All(zeros, z => Assert.Equal(0.0, z));
        Assert.Equal(0.0, DensityMath.BinArea(2, 3, 0, -20));
        Assert.Equal(250, DensityMath.CellEstimate(1_000, 1e300, 1e300, 1e-300, 1e-300, 4), 9);
    }

    /// <summary>
    /// Points and Density layers read no condition, and a layer on its coarse snapshot predicts no time (design §5.5.2
    /// "`Auto` の切り替え", "スナップショットが確定する前"). A Points layer reads its view's count, for the clock's estimate
    /// alone (design §5.5.2 "比を取るフレーム", Issue #806 Decision 6).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 6 around (50, 50), markers of 64 DIPs, which predict far more than
    ///   14.1 ms at the whole view; an engine of 640 × 360.
    ///
    /// Steps:
    /// - Points, waiting for the index: draw the whole view.
    /// - Density, waiting: draw a square of side 1 around (5, 5), where hardly a point lies.
    /// - Auto, on a pool whose build stops after its coarse snapshot: draw until the coarse density is drawn. Let the build
    ///   go, and draw until a full snapshot is scanned.
    ///
    /// Expected:
    /// - Points draws raw points and Density a density; the switch read no time for either, and a count for Points alone: its
    ///   300,000 points in view.
    /// - The coarse frame draws the coarse density, scanned no full snapshot, and predicted no time; the layer, with no
    ///   decision yet, is on raw points. Its first full frame predicts 14.1 ms or more and draws a density.
    /// </remarks>
    [Fact]
    public void PointsDensityAndCoarse_ReadNoCondition()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 6, seed: 605);
        var table = blob.Table;
        PlotSpec Spec(PointDraw draw) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    Size = 64,
                    Draw = draw,
                }
            );

        var backend = new NullBackend();
        using (var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true })
        {
            engine.SetPlot(Spec(PointDraw.Points));
            engine.RenderFrame();
            var plan = (IndexedPointPlan)engine.Plan!.Layers[0];
            Assert.False(plan.DrewDensity);
            Assert.Equal(((long)Count, 0.0), (plan.Switch.LastCount, plan.Switch.LastTime));

            engine.SetPlot(Spec(PointDraw.Density));
            engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(4.5, 5.5), ViewRange.FromValues(4.5, 5.5)));
            backend.Images.Sent();
            engine.RenderFrame();
            plan = (IndexedPointPlan)engine.Plan!.Layers[0];
            Assert.True(plan.DrewDensity);
            Assert.Equal((0L, 0.0), (plan.Switch.LastCount, plan.Switch.LastTime));
        }

        using var hold = new BuildHold(SpatialJob.PublishCoarse);
        using var pool = new PlotWorkerPool(4) { IndexTuning = SpatialIndexTuning.Default with { JobEnded = hold.OnJob } };
        var coarseBackend = new NullBackend();
        using var coarseEngine = new PlotEngine(coarseBackend, 640, 360, pool: pool);
        var clock = Stopwatch.StartNew();
        try
        {
            coarseEngine.SetPlot(Spec(PointDraw.Auto));
            while (coarseBackend.LastList is not { Images.Length: > 0 })
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "The coarse density was not drawn in 60 s.");
                coarseBackend.Images.Sent();
                coarseEngine.RenderFrame();
            }

            var coarse = (IndexedPointPlan)coarseEngine.Plan!.Layers[0];
            Assert.True(coarse.DrewDensity);
            Assert.Equal((0L, 0.0, 0.0), (coarse.ScannedCount, coarse.Switch.LastTime, coarse.Switch.LastLargestBin));

            // The layer has no decision yet: its drawing is raw points while the part draws the coarse density.
            Assert.False(coarse.Switch.Density);

            // Its first full frame decides from raw points by the conditions.
            hold.Release();
            while (coarse.Switch.LastTime == 0)
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "No full snapshot was scanned in 60 s.");
                coarseBackend.Images.Sent();
                coarseEngine.RenderFrame();
            }

            Assert.True(coarse.Switch.LastTime >= 14.1);
            Assert.True(coarse.Switch.Density && coarse.DrewDensity);
        }
        finally
        {
            hold.Release();
        }
    }

    /// <summary>
    /// The markers' area is a disc of the diameter in physical pixels, Size times the scale, whatever their shape (design
    /// §5.5.2 "予測時間").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12; Auto at 8 DIPs; a plan of 640 × 360 at the scale 1.5 that waits.
    ///
    /// Steps:
    /// - Render the whole view with circles, squares, and crosses.
    ///
    /// Expected:
    /// - The same count, largest bin, and time for the three shapes; the time is the formula's at 12 px, not at 8.
    /// </remarks>
    [Fact]
    public void MarkerArea_IsADiscOfSizeTimesTheScale_WhateverTheShape()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 606);
        var table = blob.Table;
        using var pool = new PlotWorkerPool(4);
        using var plan = new PlotPlan(pool, 640, 360, new TextEngine(new FakeTextBackend()), 1.5f);
        var times = new List<(long, double, double)>();
        foreach (var shape in new[] { MarkerShape.Circle, MarkerShape.Square, MarkerShape.Cross })
        {
            _ = plan.Render(
                GeomTesting.Spec(
                    table,
                    new PointLayerSpec
                    {
                        X = table.Col<double>("x"),
                        Y = table.Col<double>("y"),
                        Size = 8,
                        Shape = shape,
                    }
                )
            );
            var choice = ((IndexedPointPlan)plan.Layers[0]).Switch;
            times.Add((choice.LastCount, choice.LastLargestBin, choice.LastTime));
        }

        var (count, bin, time) = Assert.Single(times.Distinct());
        Assert.True(count > 0 && bin > 0);
        Assert.Equal(Of(count, 12, bin), time);
        Assert.NotEqual(Of(count, 8, bin), time);
    }

    /// <summary>
    /// A layer with no drawing to remember starts from raw points while its time lies in the band, and one that comes from a
    /// density keeps it there (design §5.5.2 "入れ替わりを抑える").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12, Auto; an engine of 640 × 360 that waits for its indexes. The sizes
    ///   that predict 12.7 ms (in the band) and 16 ms at the whole view are set from a first frame.
    ///
    /// Steps:
    /// - Draw at the band's size with a new threshold (nothing remembered). Draw at 16 ms, then at the band's size again.
    /// - Set Points, then Auto again (nothing remembered), at the band's size.
    ///
    /// Expected:
    /// - Raw points at 12.7 ms; a density at 16 ms; still a density at 12.7 ms; raw points again after Draw changed.
    /// </remarks>
    [Fact]
    public void NothingRemembered_InTheBand_StartsFromRawPoints()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 607);
        var table = blob.Table;
        PlotSpec Spec(float size, PointDraw draw, long threshold) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    Size = size,
                    Draw = draw,
                    DensityThreshold = threshold,
                }
            );

        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(Spec(1, PointDraw.Auto, 10_000_000));
        engine.RenderFrame();
        var plan = (IndexedPointPlan)engine.Plan!.Layers[0];
        var (count, bin) = (plan.Switch.LastCount, plan.Switch.LastLargestBin);
        var (band, over) = (DiameterFor(12.7, count, bin), DiameterFor(16, count, bin));

        bool Draw(float size, PointDraw draw, long threshold)
        {
            engine.SetPlot(Spec(size, draw, threshold));
            backend.Images.Sent();
            engine.RenderFrame();
            plan = (IndexedPointPlan)engine.Plan!.Layers[0];
            return plan.DrewDensity;
        }

        Assert.False(Draw(band, PointDraw.Auto, 9_999_999));
        Assert.Equal(12.7, plan.Switch.LastTime, 1e-4);
        Assert.True(Draw(over, PointDraw.Auto, 9_999_999));
        Assert.True(Draw(band, PointDraw.Auto, 9_999_999));
        Assert.False(Draw(band, PointDraw.Points, 9_999_999));
        Assert.False(Draw(band, PointDraw.Auto, 9_999_999));
    }

    /// <summary>
    /// A frame in which no part of the layer scanned a full snapshot reads no condition and keeps the layer's drawing: a
    /// layer drawn as a density stays one, and comes back to the band's choice when a full snapshot is scanned again
    /// (design §5.5.2 "入れ替わりを抑える", "スナップショットが確定する前").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12, colored by 3 names, Auto; an engine of 640 × 360 that waits for its
    ///   indexes. The sizes that predict 16 ms and 12.7 ms (in the band) at the whole view are set from a first frame.
    /// - A part keeps its full snapshot until it is released, so the engine makes no such frame after the first full one;
    ///   the test makes it by opening a frame of the plan's cache in which no part is scanned, and choosing then.
    ///
    /// Steps:
    /// - Draw at 16 ms. Open a frame without a scan and choose the layer's drawing three times in a row, at the size of
    ///   16 ms and then of 12.7 ms. Draw at 12.7 ms through the engine. Draw at 5 ms.
    ///
    /// Expected:
    /// - A density at 16 ms. In the frames without a scan: still a density, and no count and no time read (0 both). At
    ///   12.7 ms through the engine, still a density (the band holds it); at 5 ms, raw points.
    /// - Before the fix the frame without a scan went back to raw points (the first assertion of those frames guards it).
    /// </remarks>
    [Fact]
    public void FrameWithNoFullScan_KeepsTheDrawing()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 610);
        var (table, categories) = (blob.Table, blob.Categories);
        PointLayerSpec Point(float size) =>
            new()
            {
                X = table.Col<double>("x"),
                Y = table.Col<double>("y"),
                ColorBy = categories,
                Size = size,
            };

        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(GeomTesting.Spec(table, Point(1)));
        engine.RenderFrame();
        IndexedPointPlan[] Parts() => [.. ((SplitPlan)engine.Plan!.Layers[0]).Parts.Cast<IndexedPointPlan>()];
        var choice = Parts()[0].Switch;
        var (count, bin) = (choice.LastCount, choice.LastLargestBin);
        var (over, band, under) = (DiameterFor(16, count, bin), DiameterFor(12.7, count, bin), DiameterFor(5, count, bin));

        bool Draw(float size)
        {
            engine.SetPlot(GeomTesting.Spec(table, Point(size)));
            backend.Images.Sent();
            engine.RenderFrame();
            Assert.Same(choice, Parts()[0].Switch);
            return Assert.Single(Parts().Select(p => p.DrewDensity).Distinct());
        }

        Assert.True(Draw(over));
        Assert.Equal(16, choice.LastTime, 1e-4);

        // Frames of the plan's cache in which no part is scanned: no part scanned a full snapshot in them.
        var context = new RecordContext(
            new PlotGuides(new TextEngine(new FakeTextBackend()), 1, 640, 360),
            new M4Batch(),
            new RenderList(),
            new GeomFrame()
        )
        {
            Images = engine.Plan!.Images,
            Space = new PanelSpace3D(PlotWorkerPool.Shared),
        };
        foreach (var size in new[] { over, band, band })
        {
            context.Images.BeginFrame();
            Assert.True(choice.Choose(context, Point(size)));
            Assert.Equal((0L, 0.0), (choice.LastCount, choice.LastTime));
        }

        Assert.True(Draw(band));
        Assert.Equal(12.7, choice.LastTime, 1e-4);
        Assert.False(Draw(under));
    }

    /// <summary>
    /// A new spec whose layers over other columns change places makes every layer again, so no layer takes the drawing
    /// another remembered: both start from raw points with the panel's sum in the band (design §5.5.2 "入れ替わりを抑える",
    /// "重なる層の和", "索引の保管庫").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two point layers of 300,000 seeded points each, Auto: A over (x, y), a normal blob of σ 12 around (50, 50), and B
    ///   over (u, v), another of σ 10. An engine of 640 × 360 that waits for its indexes. A's sizes that predict 16 ms and
    ///   6 ms and B's that predicts 8 ms at the whole view are set from a first frame; the panel's sum of A at 6 ms and B is
    ///   12.44 ms, in the band.
    ///
    /// Steps:
    /// - Draw [A at 16 ms, B at 8 ms], then [A at 6 ms, B at 8 ms]. Then swap them: [B at 8 ms, A at 6 ms].
    ///
    /// Expected:
    /// - Before the swap the plans and their switches stay; A draws a density at 16 ms and holds it at 6 ms (the sum with
    ///   it as raw points is in the band), and B draws raw points.
    /// - After it both positions hold new plans with new switches, and both draw raw points; position 0 does not take the
    ///   density position 0 remembered.
    /// </remarks>
    [Fact]
    public void Reorder_OfLayersOverOtherColumns_ForgetsTheirDrawings()
    {
        const int Count = 300_000;
        var random = new Random(611);
        var (x, y, u, v) = (new double[Count], new double[Count], new double[Count], new double[Count]);
        for (var i = 0; i < Count; i++)
        {
            (x[i], y[i]) = Normal(random, 12);
            (u[i], v[i]) = Normal(random, 10);
        }

        using var xs = Column.Wrap(x);
        using var ys = Column.Wrap(y);
        using var us = Column.Wrap(u);
        using var vs = Column.Wrap(v);
        var table = DataTable.Create().Add("x", xs).Add("y", ys).Add("u", us).Add("v", vs).Build();
        PointLayerSpec A(float size) =>
            new()
            {
                X = table.Col<double>("x"),
                Y = table.Col<double>("y"),
                Size = size,
            };
        PointLayerSpec B(float size) =>
            new()
            {
                X = table.Col<double>("u"),
                Y = table.Col<double>("v"),
                Size = size,
            };

        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        IndexedPointPlan Layer(int at) => (IndexedPointPlan)engine.Plan!.Layers[at];
        void Draw(PointLayerSpec first, PointLayerSpec second)
        {
            engine.SetPlot(GeomTesting.Spec(table, first, second));
            backend.Images.Sent();
            engine.RenderFrame();
        }

        Draw(A(1), B(1));
        float Size(int at, double time) => DiameterFor(time, Layer(at).Switch.LastCount, Layer(at).Switch.LastLargestBin);
        var (overA, bandA, bandB) = (Size(0, 16), Size(0, 6), Size(1, 8));
        var (planA, planB) = (Layer(0), Layer(1));

        Draw(A(overA), B(bandB));
        Assert.True(planA.DrewDensity);
        Draw(A(bandA), B(bandB));
        Assert.Same(planA, Layer(0));
        Assert.Same(planB, Layer(1));
        Assert.Equal(6, planA.Switch.LastTime, 1e-4);
        Assert.Equal(8, planB.Switch.LastTime, 1e-4);
        Assert.InRange(PredictedTime.Fixed + planA.Switch.Terms + planB.Switch.Terms, 11.28, 14.09);
        Assert.True(planA.DrewDensity);
        Assert.False(planB.DrewDensity);

        Draw(B(bandB), A(bandA));
        var (first, second) = (Layer(0), Layer(1));
        Assert.Same(us, ((PointLayerSpec)first.Spec).X.Column);
        Assert.Same(xs, ((PointLayerSpec)second.Spec).X.Column);
        Assert.NotSame(planB, first);
        Assert.NotSame(planA, second);
        Assert.NotSame(planA.Switch, first.Switch);
        Assert.NotSame(planB.Switch, first.Switch);
        Assert.NotSame(planA.Switch, second.Switch);
        Assert.NotSame(planB.Switch, second.Switch);
        Assert.Equal(8, first.Switch.LastTime, 1e-4);
        Assert.Equal(6, second.Switch.LastTime, 1e-4);
        Assert.False(first.DrewDensity);
        Assert.False(second.DrewDensity);
    }

    /// <summary>
    /// Frames of a script whose views switch an Auto layer by its predicted time, both ways, allocate nothing once warm
    /// (invariant 3, design §5.5.2 "確保"), and with both axes clamping, whose scan counts the bands beside the view too
    /// (§5.5.2 "クランプする軸" "数え方", §10 R3b3 row).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12, colored by 3 names; Auto with the default threshold, its markers
    ///   sized from a first frame to predict 20 ms at the whole view, or at the view of side 10 when the axes clamp; an engine
    ///   that waits for its indexes; both axes clamping over [0, 100], or neither.
    /// - A script of square views around (50, 50) of sides 100, 50, 10, 4, 10, 50, and 100, run 6 times.
    ///
    /// Steps:
    /// - Run the script twice more as a warm-up; collect; run it twice again, counting the thread's allocations.
    ///
    /// Expected:
    /// - In the warm-up, the layer draws both a density and raw points with its count under the threshold; no frame is
    ///   provisional at the end.
    /// - 0 bytes.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Frames_SwitchingByThePredictedTime_AllocateNothing(bool clamp)
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 608);
        var (table, categories) = (blob.Table, blob.Categories);
        PlotSpec Spec(float size) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    ColorBy = categories,
                    Size = size,
                }
            ) with
            {
                ScaleX = Scale.Linear().WithDomain(0, 100) with { Clamp = clamp },
                ScaleY = Scale.Linear().WithDomain(0, 100) with { Clamp = clamp },
            };

        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(Spec(1));
        engine.RenderFrame();
        IndexedPointPlan First() => ((SplitPlan)engine.Plan!.Layers[0]).Parts.Cast<IndexedPointPlan>().First();
        double[] sides = [100, 50, 10, 4, 10, 50, 100];
        var views = sides
            .Select(s => new PanelView2D(ViewRange.FromValues(50 - (s / 2), 50 + (s / 2)), ViewRange.FromValues(50 - (s / 2), 50 + (s / 2))))
            .ToArray();

        // Clamping, the zoomed views pile most points at their edges and corners: the markers are sized at the view of side
        // 10 instead, so that the whole view draws raw points and the zoomed ones densities.
        if (clamp)
        {
            Draw(views[2]);
        }

        var diameter = clamp ? DiameterFor(20, First().Switch) : DiameterFor(20, First().Switch.LastCount, First().Switch.LastLargestBin);
        engine.SetPlot(Spec(diameter));
        engine.RenderFrame();
        var part = First();
        var drawn = new bool[views.Length];
        var times = new double[views.Length];
        for (var round = 0; round < 6; round++)
        {
            for (var i = 0; i < views.Length; i++)
            {
                Draw(views[i]);
                Assert.True(part.Switch.LastCount <= 10_000_000);
                (drawn[i], times[i]) = (part.DrewDensity, part.Switch.LastTime);
            }
        }

        var seen = string.Join(", ", times.Select((t, i) => $"{sides[i]}: {t:F2} ms {(drawn[i] ? "density" : "raw")}"));
        Assert.True(drawn.Contains(true) && drawn.Contains(false), seen);
        Assert.False(engine.IsProvisional, "The warm frames ended provisional: the counted frames would not take the final path.");

        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var round = 0; round < 2; round++)
            {
                foreach (var view in views)
                {
                    Draw(view);
                }
            }
        });

        void Draw(PanelView2D view)
        {
            backend.Images.Sent();
            engine.Views.SetView(Panel, view);
            engine.RenderFrame();
        }
    }

    /// <summary>
    /// The machine's time scale multiplies the predicted time before the threshold (design §5.5.2 "ほかの機械"): at 2.0 a layer
    /// whose reference time passes half the threshold (7.05 ms) draws a density, and one under it stays raw; at 1, the
    /// default, the layer is chosen as before the scale. Set while the engine runs, another value asks for a frame and records
    /// the plot again with nothing else changed; the same value does neither.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12, Auto; an engine of 640 × 360 that waits for its indexes. The sizes
    ///   that predict 7.2 ms and 7.0 ms on the reference machine at the whole view are set from a first frame at 1 DIP.
    ///
    /// Steps:
    /// - Draw at 7.2 ms with the default scale. Set the backend tick's scale to 2 and draw a frame without a new spec. Set 2
    ///   again and draw a frame. Draw at 7.0 ms with a new threshold (nothing remembered).
    ///
    /// Expected:
    /// - The default is 1: raw points, a time of 7.2 ms. After 2: no frame asked for (design §8.4 "倍率": the tick knows no
    ///   engine), one more recording, a density, and a time of 14.4 ms (the recorded time is the scaled one), the time at
    ///   four bins twice the reference's.
    /// - After 2 again: no frame asked for and no recording. At 7.0 ms: raw points, a time of 14.0 ms.
    /// </remarks>
    [Fact]
    public void GpuTimeScale_Two_MakesADensityPastHalfTheThreshold()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 632);
        var table = blob.Table;
        PlotSpec Spec(float size, long threshold) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    Size = size,
                    DensityThreshold = threshold,
                }
            );

        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(Spec(1, 10_000_000));
        engine.RenderFrame();
        IndexedPointPlan Layer() => (IndexedPointPlan)engine.Plan!.Layers[0];
        var (count, bin) = (Layer().Switch.LastCount, Layer().Switch.LastLargestBin);
        var (over, under) = (DiameterFor(7.2, count, bin), DiameterFor(7.0, count, bin));
        void Draw(PlotSpec? spec = null)
        {
            if (spec is not null)
            {
                engine.SetPlot(spec);
            }

            backend.Images.Sent();
            engine.RenderFrame();
        }

        Assert.Equal(1, backend.Tick.GpuTimeScale);
        Draw(Spec(over, 10_000_000));
        Assert.False(Layer().DrewDensity);
        Assert.Equal(7.2, Layer().Switch.LastTime, 1e-4);

        var requested = 0;
        engine.FrameRequested += () => requested++;
        var recordings = engine.Plan!.Recordings;
        backend.Tick.GpuTimeScale = 2;
        Assert.Equal((2.0, 0), (backend.Tick.GpuTimeScale, requested));
        Draw();
        var choice = Layer().Switch;
        Assert.Equal(recordings + 1, engine.Plan!.Recordings);
        Assert.True(Layer().DrewDensity);
        Assert.Equal(14.4, choice.LastTime, 1e-4);
        Assert.Equal(2 * Of(choice.LastCount, over, 4 * choice.LastLargestBin), choice.LastTimeAtFourBins, 1e-9);

        backend.Tick.GpuTimeScale = 2;
        Draw();
        Assert.Equal((0, recordings + 1), (requested, engine.Plan!.Recordings));

        Draw(Spec(under, 9_999_999));
        Assert.False(Layer().DrewDensity);
        Assert.Equal(14.0, Layer().Switch.LastTime, 1e-4);
    }

    /// <summary>
    /// The way back compares the scaled times too (design §5.5.2 "ほかの機械", "入れ替わりを抑える", "水準が替わるところ"): the
    /// time with the band's 0.8 and the time at four bins with the threshold, each times the scale. A new scale judges the
    /// drawing the layer remembers by the new times, from the next frame.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12, Auto; an engine of 640 × 360 that waits for its indexes. Sizes for
    ///   reference times of 8, 5.5, 4, 2.5, and 2.4 ms at the whole view are set from a first frame at 1 DIP. At 5.5 ms the
    ///   reference time at four bins is under 14.1 ms and twice it is not; at 2.5 and 2.4 ms, 4.6 times it is under 14.1 ms.
    ///
    /// Steps:
    /// - At scale 2: draw at 8 ms, then at 5.5 ms. Set the scale to 1 and draw a frame without a new spec.
    /// - At scale 4.6: draw at 4 ms, then at 2.5 ms, then at 2.4 ms.
    ///
    /// Expected:
    /// - At 2: a density at 16 ms; still a density at 11 ms (under 11.28 ms), held by the time at four bins. At 1: raw points,
    ///   the remembered density judged again by the reference times.
    /// - At 4.6: a density at 18.4 ms; still a density at 11.5 ms (in the band, the time at four bins under 14.1 ms); raw
    ///   points at 11.04 ms.
    /// </remarks>
    [Fact]
    public void GpuTimeScale_TheWayBack_ComparesTheScaledTimes()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 633);
        var table = blob.Table;
        PlotSpec Spec(float size) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    Size = size,
                }
            );

        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(Spec(1));
        engine.RenderFrame();
        IndexedPointPlan Layer() => (IndexedPointPlan)engine.Plan!.Layers[0];
        var (count, bin) = (Layer().Switch.LastCount, Layer().Switch.LastLargestBin);
        float Size(double time) => DiameterFor(time, count, bin);
        double AtFour(double time) => Of(count, Size(time), 4 * bin);
        bool Draw(PlotSpec? spec = null)
        {
            if (spec is not null)
            {
                engine.SetPlot(spec);
            }

            backend.Images.Sent();
            engine.RenderFrame();
            return Layer().DrewDensity;
        }

        Assert.True(AtFour(5.5) < 14.1 && 2 * AtFour(5.5) >= 14.1, $"At four bins: {AtFour(5.5)} ms.");
        Assert.True(4.6 * AtFour(2.5) < 14.1 && 4.6 * AtFour(2.4) < 14.1, $"At four bins: {AtFour(2.5)} and {AtFour(2.4)} ms.");

        backend.Tick.GpuTimeScale = 2;
        Assert.True(Draw(Spec(Size(8))));
        Assert.Equal(16, Layer().Switch.LastTime, 1e-4);
        Assert.True(Draw(Spec(Size(5.5))));
        Assert.Equal(11, Layer().Switch.LastTime, 1e-4);
        backend.Tick.GpuTimeScale = 1;
        Assert.False(Draw());
        Assert.Equal(5.5, Layer().Switch.LastTime, 1e-4);

        backend.Tick.GpuTimeScale = 4.6;
        Assert.True(Draw(Spec(Size(4))));
        Assert.True(Draw(Spec(Size(2.5))));
        Assert.Equal(11.5, Layer().Switch.LastTime, 1e-4);
        Assert.False(Draw(Spec(Size(2.4))));
        Assert.Equal(11.04, Layer().Switch.LastTime, 1e-4);
    }

    /// <summary>
    /// The machine's time scale does not reach the cap on the points (design §5.5.2 "ほかの機械"): a layer whose count passes
    /// its threshold draws a density at a scale of 0.5 too, whose time is far under the threshold. The scale set before the
    /// spec reaches the plan the spec makes, at its first frame.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12, Auto, 1 DIP; an engine of 640 × 360 that waits for its indexes, the
    ///   backend tick's scale set to 0.5 before any spec.
    ///
    /// Steps:
    /// - Draw with the default threshold; draw with the threshold one under the count read.
    ///
    /// Expected:
    /// - Raw points, the time half the reference's. With the threshold one under the count: a density.
    /// </remarks>
    [Fact]
    public void GpuTimeScale_LeavesTheCapOnThePointsAlone()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 634);
        var table = blob.Table;
        PlotSpec Spec(long threshold) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    Size = 1,
                    DensityThreshold = threshold,
                }
            );

        var backend = new NullBackend();
        backend.Tick.GpuTimeScale = 0.5;
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(Spec(10_000_000));
        engine.RenderFrame();
        var layer = (IndexedPointPlan)engine.Plan!.Layers[0];
        var choice = layer.Switch;
        Assert.False(layer.DrewDensity);
        Assert.Equal(0.5 * Of(choice.LastCount, 1, choice.LastLargestBin), choice.LastTime, 1e-9);

        engine.SetPlot(Spec(choice.LastCount - 1));
        backend.Images.Sent();
        engine.RenderFrame();
        Assert.True(((IndexedPointPlan)engine.Plan!.Layers[0]).DrewDensity);
    }

    /// <summary>
    /// The backend tick's time scale reaches every plan a headless renderer makes and holds (design §5.5.2 "ほかの機械", §7.5,
    /// §8.4 "倍率"): a plot's, a figure's, and each of the figure's plots', and a change records each plot again at the next
    /// render. It reaches the plans an engine's specs make, at their frames.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12. A figure of two plots side by side, each of one Auto layer over the
    ///   blob, on 640 × 360 null backends. The size that predicts 7.2 ms in a cell is set from a figure drawn at 1 DIP at the
    ///   scale 1.
    ///
    /// Steps:
    /// - With the backend's scale 2: render one plot; render the figure at 7.2 ms; set the scale to 1 and render the figure
    ///   again; set 1 again and render the figure again.
    /// - On an engine of another backend: set its scale to 3, then a plot, and draw a frame; set 2.5, then a figure, and draw
    ///   a frame.
    ///
    /// Expected:
    /// - The plot's plan has the scale 2. In the figure, both plots draw densities at 14.4 ms; at 1, both read 7.2 ms, plot 0
    ///   draws raw points and plot 1 stays a density (the tick's sum with both is 12.84 ms, design §5.5.2 "tick の時間の和").
    ///   After the same value again, neither plot records.
    /// - The engine's plot plan has the scale 3, and its figure plan and the figure's plots 2.5.
    /// </remarks>
    [Fact]
    public void GpuTimeScale_ReachesEveryPlanOfTheRendererAndTheEngine()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 635);
        var table = blob.Table;
        PlotSpec Plot(float size) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    Size = size,
                }
            );
        FigureSpec Pair(float size) => Figure.HConcat(Plot(size), Plot(size));
        IndexedPointPlan[] Layers(HeadlessRenderer renderer) => [.. renderer.Figure!.Plans.Select(p => (IndexedPointPlan)p.Layers[0])];

        float size;
        using (var measure = new HeadlessRenderer(new NullBackend(), 640, 360))
        {
            measure.Render(Pair(1));
            var first = Layers(measure)[0].Switch;
            size = DiameterFor(7.2, first.LastCount, first.LastLargestBin);
        }

        var backend = new NullBackend();
        backend.Tick.GpuTimeScale = 2;
        using (var renderer = new HeadlessRenderer(backend, 640, 360))
        {
            renderer.Render(Plot(1));
            Assert.Equal(2, renderer.Plan!.GpuTimeScale);

            // One figure throughout: a new one would record again by its new nodes.
            var pair = Pair(size);
            backend.Images.Sent();
            renderer.Render(pair);
            Assert.Equal(2, renderer.Figure!.GpuTimeScale);
            Assert.All(Layers(renderer), layer => Assert.Equal((true, 14.4), (layer.DrewDensity, Math.Round(layer.Switch.LastTime, 4))));

            // At 1 the way back lets one layer of the figure back a frame, plot 0's first (the same time, the lower key);
            // with it raw, the tick's sum with plot 1's is 12.84 ms, in the band, and plot 1 stays a density.
            backend.Tick.GpuTimeScale = 1;
            backend.Images.Sent();
            renderer.Render(pair);
            Assert.All(Layers(renderer), layer => Assert.Equal(7.2, Math.Round(layer.Switch.LastTime, 4)));
            Assert.Equal([false, true], Layers(renderer).Select(layer => layer.DrewDensity));

            var recordings = renderer.Figure.Plans.Sum(p => p.Recordings);
            backend.Tick.GpuTimeScale = 1;
            backend.Images.Sent();
            renderer.Render(pair);
            Assert.Equal(recordings, renderer.Figure.Plans.Sum(p => p.Recordings));
        }

        var other = new NullBackend();
        using var engine = new PlotEngine(other, 640, 360);
        other.Tick.GpuTimeScale = 3;
        engine.SetPlot(Plot(1));
        engine.RenderFrame();
        Assert.Equal(3, engine.Plan!.GpuTimeScale);
        other.Tick.GpuTimeScale = 2.5;
        engine.SetFigure(Pair(1));
        engine.RenderFrame();
        Assert.Equal(2.5, engine.Figure!.GpuTimeScale);
        Assert.All(engine.Figure.Plans, plan => Assert.Equal(2.5, plan.GpuTimeScale));
    }

    /// <summary>
    /// A time scale that is not finite or not above 0 is refused by the backend's tick (design §5.5.2 "ほかの機械", §8.4
    /// "倍率"), which keeps the value it had.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A null backend whose tick's scale is 1.5.
    ///
    /// Steps:
    /// - Set the value.
    ///
    /// Expected:
    /// - <see cref="ArgumentOutOfRangeException"/>; the tick still reads 1.5.
    /// </remarks>
    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void GpuTimeScale_NotFiniteOrNotAboveZero_Throws(double value)
    {
        var tick = new NullBackend().Tick;
        tick.GpuTimeScale = 1.5;
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => tick.GpuTimeScale = value);
        Assert.Equal(1.5, tick.GpuTimeScale);
    }

    /// <summary>
    /// A very large time scale passes the check and keeps an Auto layer a density (design §5.5.2 "ほかの機械"): the scaled
    /// time is +∞ or near it, past the threshold and never under the band of the way back.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12, Auto, under the cap on the points. A headless renderer of 640 × 360
    ///   of scale 1 and one of scale 1e308.
    ///
    /// Steps:
    /// - Render at 16 DIP on each; then, on the second, at 1 DIP.
    ///
    /// Expected:
    /// - At scale 1 and 16 DIP: a finite time. At 1e308 and 16 DIP: a density, the time and the time at four bins +∞.
    /// - At 1e308 and 1 DIP, the layer coming from a density: still a density, its time finite and past 11.28 ms.
    /// </remarks>
    [Fact]
    public void GpuTimeScale_VeryLarge_KeepsTheLayerADensity()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 636);
        var table = blob.Table;
        PlotSpec Spec(float size) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    Size = size,
                }
            );
        static IndexedPointPlan Layer(HeadlessRenderer renderer) => (IndexedPointPlan)renderer.Plan!.Layers[0];

        using (var reference = new HeadlessRenderer(new NullBackend(), 640, 360))
        {
            reference.Render(Spec(16));
            Assert.True(double.IsFinite(Layer(reference).Switch.LastTime));
        }

        var backend = new NullBackend();
        backend.Tick.GpuTimeScale = 1e308;
        using var renderer = new HeadlessRenderer(backend, 640, 360);
        renderer.Render(Spec(16));
        var choice = Layer(renderer).Switch;
        Assert.True(Layer(renderer).DrewDensity);
        Assert.Equal((double.PositiveInfinity, double.PositiveInfinity), (choice.LastTime, choice.LastTimeAtFourBins));

        backend.Images.Sent();
        renderer.Render(Spec(1));
        choice = Layer(renderer).Switch;
        Assert.True(Layer(renderer).DrewDensity);
        Assert.True(
            double.IsFinite(choice.LastTime) && choice.LastTime >= PredictedTime.Threshold * DensitySwitch.Back,
            $"Time: {choice.LastTime} ms."
        );
    }

    /// <summary>
    /// A subnormal time scale makes the scaled time nearly 0 (design §5.5.2 "ほかの機械"): the time draws no density, and
    /// the cap on the points still does.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12, Auto, 64 DIP. A headless renderer of 640 × 360 of scale 1 and one
    ///   of scale <see cref="double.Epsilon"/>.
    ///
    /// Steps:
    /// - Render with the default threshold on each; on the second, render with the threshold one under the count read.
    ///
    /// Expected:
    /// - At scale 1: a density by the time alone (the count under the cap). At ε: raw points, the time under 1e-300 ms.
    /// - With the threshold one under the count: a density.
    /// </remarks>
    [Fact]
    public void GpuTimeScale_Subnormal_LeavesTheCapOnThePoints()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 637);
        var table = blob.Table;
        PlotSpec Spec(long threshold) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    Size = 64,
                    DensityThreshold = threshold,
                }
            );
        static IndexedPointPlan Layer(HeadlessRenderer renderer) => (IndexedPointPlan)renderer.Plan!.Layers[0];

        using (var reference = new HeadlessRenderer(new NullBackend(), 640, 360))
        {
            reference.Render(Spec(10_000_000));
            var first = Layer(reference);
            Assert.True(first.DrewDensity && first.Switch.LastCount <= 10_000_000, $"Count: {first.Switch.LastCount}.");
        }

        var backend = new NullBackend();
        backend.Tick.GpuTimeScale = double.Epsilon;
        using var renderer = new HeadlessRenderer(backend, 640, 360);
        renderer.Render(Spec(10_000_000));
        var choice = Layer(renderer).Switch;
        Assert.False(Layer(renderer).DrewDensity);
        Assert.True(choice.LastTime < 1e-300, $"Time: {choice.LastTime} ms.");

        backend.Images.Sent();
        renderer.Render(Spec(choice.LastCount - 1));
        Assert.True(Layer(renderer).DrewDensity);
    }

    /// <summary>
    /// A figure that grows takes the backend tick's time scale into the plans of its new plots (design §5.5.2 "ほかの機械",
    /// §7.5): a scale set after a figure of two plots reaches the two plans it holds and the third one a figure of three
    /// makes.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12. Figures of two and of three plots side by side, each of one Auto
    ///   layer over the blob, on 640 × 360 null backends. The size that predicts 7.2 ms in a cell of three is set from the
    ///   figure of three drawn at 1 DIP at the scale 1.
    ///
    /// Steps:
    /// - On a renderer with the backend's scale 1: render the figure of two; set the scale to 2; render the figure of three at 7.2 ms.
    ///
    /// Expected:
    /// - Each of the three plots draws a density at 14.4 ms.
    /// </remarks>
    [Fact]
    public void GpuTimeScale_FigureOfMorePlots_ReachesTheNewPlans()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 638);
        var table = blob.Table;
        PlotSpec Plot(float size) =>
            GeomTesting.Spec(
                table,
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    Size = size,
                }
            );
        FigureSpec Three(float size) => Figure.HConcat(Plot(size), Plot(size), Plot(size));
        IndexedPointPlan[] Layers(HeadlessRenderer renderer) => [.. renderer.Figure!.Plans.Select(p => (IndexedPointPlan)p.Layers[0])];

        float size;
        using (var measure = new HeadlessRenderer(new NullBackend(), 640, 360))
        {
            measure.Render(Three(1));
            var first = Layers(measure)[0].Switch;
            size = DiameterFor(7.2, first.LastCount, first.LastLargestBin);
        }

        var backend = new NullBackend();
        using var renderer = new HeadlessRenderer(backend, 640, 360);
        renderer.Render(Figure.HConcat(Plot(1), Plot(1)));
        backend.Tick.GpuTimeScale = 2;
        backend.Images.Sent();
        renderer.Render(Three(size));
        var layers = Layers(renderer);
        Assert.Equal(3, layers.Length);
        Assert.All(layers, layer => Assert.Equal((true, 14.4), (layer.DrewDensity, Math.Round(layer.Switch.LastTime, 4))));
    }

    /// <summary>
    /// A time scale set while the engine's frames are provisional (design §4.8, §5.5.2 "ほかの機械") is not lost in them: the
    /// layer's first choice on a full snapshot, after the provisional frames, compares the scaled time.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points of a normal blob of σ 12, Auto, 1 DIP; an engine of 640 × 360 that does not wait, on a pool
    ///   of 4 whose index builds stop after their coarse snapshot until the test lets them go.
    ///
    /// Steps:
    /// - Draw a frame. Set the scale to 2 and draw a frame. Let the build go, and draw until the layer scans a full snapshot.
    ///
    /// Expected:
    /// - Both first frames are provisional and read no time.
    /// - On the full snapshot: the time is twice the reference's time of the count and the largest bin read.
    /// </remarks>
    [Fact]
    public void GpuTimeScale_SetDuringAProvisionalFrame_TakesEffectOnTheFullSnapshot()
    {
        const int Count = 300_000;
        using var blob = new Blob(Count, sigma: 12, seed: 639);
        var table = blob.Table;
        using var hold = new BuildHold(SpatialJob.PublishCoarse);
        using var pool = new PlotWorkerPool(4) { IndexTuning = SpatialIndexTuning.Default with { JobEnded = hold.OnJob } };
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360, pool: pool);
        try
        {
            engine.SetPlot(
                GeomTesting.Spec(
                    table,
                    new PointLayerSpec
                    {
                        X = table.Col<double>("x"),
                        Y = table.Col<double>("y"),
                        Size = 1,
                    }
                )
            );
            engine.RenderFrame();
            Assert.True(engine.IsProvisional);
            backend.Tick.GpuTimeScale = 2;
            backend.Images.Sent();
            engine.RenderFrame();
            Assert.True(engine.IsProvisional);
            var layer = (IndexedPointPlan)engine.Plan!.Layers[0];
            Assert.Equal(0, layer.Switch.LastTime);

            hold.Release();
            var clock = Stopwatch.StartNew();
            while (layer.Switch.LastTime == 0)
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "No full snapshot was scanned in 60 s.");
                backend.Images.Sent();
                engine.RenderFrame();
                layer = (IndexedPointPlan)engine.Plan!.Layers[0];
            }

            var choice = layer.Switch;
            Assert.Equal(2 * Of(choice.LastCount, 1, choice.LastLargestBin), choice.LastTime, 1e-9);
        }
        finally
        {
            hold.Release();
        }
    }

    /// <summary>
    /// The largest bin is the largest of the bins in view, widened to blocks of 16 bins, not the tile's whole largest
    /// (design §5.5.2 "最大のビン", Issue #572): a dense spot outside the view by more than a block sets neither the
    /// density's top nor the switch's largest bin, through the root's tile drawn as an ancestor, and one inside does.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - <see cref="Spot"/>: 512 × 512 points 0.5 apart over [0, 256)² and 20,000 more at (200.25, 60.25); the default
    ///   tuning, so the root alone has a tile (its quadrants hold no more than the density split) and every cell drawn reads
    ///   it as an ancestor. Density, then Auto, over a panel of 640 × 360, y over [20, 110].
    ///
    /// Steps:
    /// - Draw x over [100, 185] (the spot 15 units right of the view, a block of 16 root bins away), [111, 196] (the
    ///   spot's block touches the view, the spot 4 units right of it), and [120, 205] (the spot in view), each 85 units wide.
    ///
    /// Expected:
    /// - The density's top over [100, 185] is under a hundredth of that over [120, 205]; over [111, 196] it is that of
    ///   [120, 205] (the bound of a block). The Auto layer's largest bin, read on its own frames, does the same. The values
    ///   themselves, from counts of the data, are in
    ///   <see cref="DensityDrawingTests.Top_AtTheViewsEdge_IsTheLargestOfTheBlocksInView"/>.
    /// </remarks>
    [Fact]
    public void LargestBin_IsTheBinsInView_NotTheTilesWhole()
    {
        using var spot = new Spot();
        using var pool = new PlotWorkerPool(4);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360, pool: pool) { WaitsForIndexes = true };
        var tops = new List<(double Top, double Bin)>();
        foreach (var draw in new[] { PointDraw.Density, PointDraw.Auto })
        {
            engine.SetPlot(spot.Spec(draw, 1));
            backend.Images.Sent();
            engine.RenderFrame();
            foreach (var (left, right) in new[] { (100.0, 185.0), (111.0, 196.0), (120.0, 205.0) })
            {
                engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(left, right), ViewRange.FromValues(20, 110)));
                backend.Images.Sent();
                engine.RenderFrame();
                var plan = (IndexedPointPlan)engine.Plan!.Layers[0];
                var held = plan.SpatialIndex!.Acquire();
                Assert.NotNull(held.Tiles);
                held.Release();
                tops.Add((plan.PieceTop, plan.Switch.LastLargestBin));
            }
        }

        // Each drawing's own reading: the density's top, and the Auto layer's largest bin on frames that may draw raw points.
        var (off, edge, inside) = (tops[0].Top, tops[1].Top, tops[2].Top);
        Assert.True(off * 100 < inside, $"The top off the spot is {off}; in view of it {inside}.");
        Assert.Equal(inside, edge);
        (off, edge, inside) = (tops[3].Bin, tops[4].Bin, tops[5].Bin);
        Assert.True(off * 100 < inside, $"The largest bin off the spot is {off}; in view of it {inside}.");
        Assert.Equal(inside, edge);
    }

    /// <summary>
    /// An Auto layer whose markers make the dense spot's largest bin predict 20 ms draws a density only with the spot's
    /// block in view, and a view that sways off the spot keeps its raw points (design §5.5.2 "水準が替わるところ" "画面の端",
    /// Issue #572): the enter condition and the way back read the bins in view.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - <see cref="Spot"/>, Auto, y over [20, 110], the markers' diameter that predicts 20 ms from the count and the largest
    ///   bin read with the spot in view (x over [120, 205]).
    ///
    /// Steps:
    /// - Draw x over [100, 185] and [95, 180] in turn 6 times, then [120, 205], then [100, 185] again.
    ///
    /// Expected:
    /// - Raw points the 12 swaying frames, a predicted time at four times the bin under 14.1 ms each; a density with the
    ///   spot in view; raw points again off it.
    /// </remarks>
    [Fact]
    public void AnAutoLayer_SwayingOffADenseSpot_KeepsItsRawPoints()
    {
        using var spot = new Spot();
        using var pool = new PlotWorkerPool(4);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360, pool: pool) { WaitsForIndexes = true };
        IndexedPointPlan Frame(double left, double right)
        {
            engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(left, right), ViewRange.FromValues(20, 110)));
            backend.Images.Sent();
            engine.RenderFrame();
            return (IndexedPointPlan)engine.Plan!.Layers[0];
        }

        engine.SetPlot(spot.Spec(PointDraw.Auto, 1));
        backend.Images.Sent();
        engine.RenderFrame();
        var probe = Frame(120, 205).Switch;
        engine.SetPlot(spot.Spec(PointDraw.Auto, DiameterFor(20, probe.LastCount, probe.LastLargestBin)));
        backend.Images.Sent();
        engine.RenderFrame();
        for (var sway = 0; sway < 12; sway++)
        {
            var plan = sway % 2 == 0 ? Frame(100, 185) : Frame(95, 180);
            Assert.False(plan.DrewDensity, $"Sway {sway} drew a density: predicted {plan.Switch.LastTime} ms.");
            Assert.True(plan.Switch.LastTimeAtFourBins < PredictedTime.Threshold);
        }

        Assert.True(Frame(120, 205).DrewDensity);
        Assert.False(Frame(100, 185).DrewDensity);
    }

    /// <summary>
    /// The coarse snapshot's top is the largest of its level-8 counts in the blocks of 16 the view touches, not of every
    /// count (design §5.5.2 "最大のビン", "索引ができるまで", Issue #572).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - <see cref="Spot"/>, Density, its build held after the coarse snapshot is published; y over [20, 110].
    ///
    /// Steps:
    /// - Draw until the coarse density is drawn; then x over [100, 185] and [120, 205].
    ///
    /// Expected:
    /// - The snapshot is coarse each time; the top off the spot is under a hundredth of that with it in view.
    /// </remarks>
    [Fact]
    public void CoarseTop_IsTheCountsInView()
    {
        using var spot = new Spot();
        using var hold = new BuildHold(SpatialJob.PublishCoarse);
        using var pool = new PlotWorkerPool(4) { IndexTuning = SpatialIndexTuning.Default with { JobEnded = hold.OnJob } };
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360, pool: pool);
        var clock = Stopwatch.StartNew();
        try
        {
            engine.SetPlot(spot.Spec(PointDraw.Density, 1));
            while (backend.LastList is not { Images.Length: > 0 })
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "The coarse density was not drawn in 60 s.");
                backend.Images.Sent();
                engine.RenderFrame();
            }

            var tops = new List<double>();
            foreach (var (left, right) in new[] { (100.0, 185.0), (120.0, 205.0) })
            {
                engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(left, right), ViewRange.FromValues(20, 110)));
                backend.Images.Sent();
                engine.RenderFrame();
                var plan = (IndexedPointPlan)engine.Plan!.Layers[0];
                var snapshot = plan.SpatialIndex!.Acquire();
                Assert.Equal(SpatialStage.Coarse, snapshot.Stage);
                snapshot.Release();
                tops.Add(plan.PieceTop);
            }

            Assert.True(tops[0] * 100 < tops[1], $"The coarse top off the spot is {tops[0]}; in view of it {tops[1]}.");
        }
        finally
        {
            hold.Release();
        }
    }

    /// <summary>
    /// Before the tiles, the estimate of the largest bin is taken from the resident cells that touch the view: the dense
    /// spot's cell outside the view does not set it, and in view it does (design §5.5.2 "密度タイルが付く前", Issue #572).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - <see cref="Spot"/>, Auto at 1 DIP, its build held after the full snapshot is published (no tiles yet); y over
    ///   [20, 110].
    ///
    /// Steps:
    /// - Draw until a full snapshot is scanned; then x over [100, 185] and [120, 205].
    ///
    /// Expected:
    /// - No tiles each time; the estimate off the spot is under a quarter of that with it in view (the spot's resident
    ///   cell is larger than a bin, and its count over its area is the estimate), and the switch's
    ///   largest bin is the estimate.
    /// </remarks>
    [Fact]
    public void Estimate_IsTheCellsInView()
    {
        using var spot = new Spot();
        using var hold = new BuildHold(SpatialJob.PublishFull);
        using var pool = new PlotWorkerPool(4) { IndexTuning = SpatialIndexTuning.Default with { JobEnded = hold.OnJob } };
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360, pool: pool);
        var clock = Stopwatch.StartNew();
        try
        {
            engine.SetPlot(spot.Spec(PointDraw.Auto, 1));
            IndexedPointPlan? plan = null;
            while (plan is null || plan.Switch.LastTime == 0)
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "No full snapshot was scanned in 60 s.");
                backend.Images.Sent();
                engine.RenderFrame();
                plan = engine.Plan?.Layers is [IndexedPointPlan p, ..] ? p : null;
            }

            var estimates = new List<double>();
            foreach (var (left, right) in new[] { (100.0, 185.0), (120.0, 205.0) })
            {
                engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(left, right), ViewRange.FromValues(20, 110)));
                backend.Images.Sent();
                engine.RenderFrame();
                var snapshot = plan.SpatialIndex!.Acquire();
                Assert.Null(snapshot.Tiles);
                snapshot.Release();
                Assert.Equal(plan.Estimate, plan.Switch.LastLargestBin);
                estimates.Add(plan.Estimate);
            }

            Assert.True(estimates[0] * 4 < estimates[1], $"The estimate off the spot is {estimates[0]}; in view of it {estimates[1]}.");
        }
        finally
        {
            hold.Release();
        }
    }

    /// <summary>Returns a layer's predicted time alone, as the switch reads it at the reference machine's speed: the fixed term and the others.</summary>
    private static double Of(long points, double diameter, double largestBin) =>
        PredictedTime.Fixed + PredictedTime.Terms(points, points, 0, 0, diameter, largestBin);

    /// <summary>The tuning that makes density tiles from 2,048 points, so that a few hundred thousand points have deep tiles.</summary>
    private static SpatialIndexTuning SmallTiles => SpatialIndexTuning.Default with { DensitySplit = 2_048, TotalShare = 10 };

    /// <summary>
    /// Returns the markers' diameter, in pixels, that makes the counts and the largest bin a switch last read predict a time,
    /// with the terms of the piles a clamping axis puts at the view's corners and edges (design §5.5.2 "端の山").
    /// </summary>
    private static float DiameterFor(double time, DensitySwitch choice)
    {
        var (unit, (inView, corner, edge)) = (PredictedTime.PointsUnit, choice.LastCounts);
        var rest = time - PredictedTime.Fixed - (PredictedTime.PerPoints * choice.LastCount / unit) - (PredictedTime.Corner * corner / unit);
        var perArea =
            (PredictedTime.Overlap * inView / unit * Math.Pow(choice.LastLargestBin, PredictedTime.Exponent)) + (PredictedTime.Edge * edge / unit);
        return (float)Math.Sqrt(rest / perArea * 4 / Math.PI);
    }

    /// <summary>Returns the markers' diameter, in pixels, that makes a count and a largest bin predict a time.</summary>
    private static float DiameterFor(double time, long count, double largestBin)
    {
        var n = count / PredictedTime.PointsUnit;
        var term = time - PredictedTime.Fixed - (PredictedTime.PerPoints * n);
        var area = term / (PredictedTime.Overlap * n * Math.Pow(largestBin, PredictedTime.Exponent));
        return (float)Math.Sqrt(area * 4 / Math.PI);
    }

    /// <summary>
    /// Returns the design's estimate of the largest bin of a full snapshot drawn over the view [0, side]² of a panel of a
    /// width and a height: the greatest count over the area on the screen of the resident cells that touch the view (every
    /// cell when <paramref name="everyCell"/>), a cell's area no less than a bin of the tile level.
    /// </summary>
    private static double Estimate(SpatialSnapshot snapshot, int level, double width, double height, double side = 100, bool everyCell = false)
    {
        var (perX, perY) = (width / side, height / side);
        var (_, _, rangeX, rangeY) = snapshot.CellBox(0, 0);
        var bin = rangeX / Math.Pow(2, level + 8) * perX * (rangeY / Math.Pow(2, level + 8) * perY);
        var (lowX, lowY) = (0.0 - snapshot.XRange.Origin, 0.0 - snapshot.YRange.Origin);
        var largest = 0.0;
        foreach (var cell in snapshot.ResidentCells)
        {
            if (
                everyCell
                || (
                    cell.CornerX <= lowX + side
                    && cell.CornerX + cell.ExtentX >= lowX
                    && cell.CornerY <= lowY + side
                    && cell.CornerY + cell.ExtentY >= lowY
                )
            )
            {
                largest = Math.Max(largest, cell.Count / Math.Max(cell.ExtentX * perX * cell.ExtentY * perY, bin));
            }
        }

        return largest;
    }

    private static (double X, double Y) Normal(Random random, double sigma)
    {
        var r = sigma * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble()));
        var a = 2 * Math.PI * random.NextDouble();
        return (50 + (r * Math.Cos(a)), 50 + (r * Math.Sin(a)));
    }

    /// <summary>A table of a seeded normal blob around (50, 50), with a category of 3 names row by row.</summary>
    private sealed class Blob : IDisposable
    {
        private readonly Column<double> _x;
        private readonly Column<double> _y;

        public Blob(int count, double sigma, int seed)
        {
            var random = new Random(seed);
            var (x, y) = (new double[count], new double[count]);
            for (var i = 0; i < count; i++)
            {
                (x[i], y[i]) = Normal(random, sigma);
            }

            (_x, _y) = (Column.Wrap(x), Column.Wrap(y));
            Table = DataTable
                .Create()
                .Add("x", _x)
                .Add("y", _y)
                .Add("c", Column.Categorical(Enumerable.Range(0, count).Select(i => (string?)Three[i % 3]).ToArray()))
                .Build();
            Categories = Table.Cat("c").ToColumnRef();
        }

        public DataTable Table { get; }

        public ColumnRef Categories { get; }

        public void Dispose()
        {
            _x.Dispose();
            _y.Dispose();
        }
    }

    /// <summary>
    /// A table of 512 × 512 points 0.5 apart over [0, 256)² and a dense spot of 20,000 at (200.25, 60.25) (Issue #572).
    /// </summary>
    private sealed class Spot : IDisposable
    {
        private const int Side = 512;
        private const int SpotPoints = 20_000;
        private readonly Column<double> _x;
        private readonly Column<double> _y;

        public Spot()
        {
            var (x, y) = (new double[(Side * Side) + SpotPoints], new double[(Side * Side) + SpotPoints]);
            for (var j = 0; j < Side; j++)
            {
                for (var i = 0; i < Side; i++)
                {
                    (x[(j * Side) + i], y[(j * Side) + i]) = ((i + 0.5) / 2, (j + 0.5) / 2);
                }
            }

            Array.Fill(x, 200.25, Side * Side, SpotPoints);
            Array.Fill(y, 60.25, Side * Side, SpotPoints);
            (_x, _y) = (Column.Wrap(x), Column.Wrap(y));
            Table = DataTable.Create().Add("x", _x).Add("y", _y).Build();
        }

        public DataTable Table { get; }

        public PlotSpec Spec(PointDraw draw, float size) =>
            GeomTesting.Spec(
                Table,
                new PointLayerSpec
                {
                    X = Table.Col<double>("x"),
                    Y = Table.Col<double>("y"),
                    Draw = draw,
                    Size = size,
                }
            ) with
            {
                ScaleX = Scale.Linear().WithDomain(100, 185),
                ScaleY = Scale.Linear().WithDomain(20, 110),
            };

        public void Dispose()
        {
            _x.Dispose();
            _y.Dispose();
        }
    }

    /// <summary>Stops a pool's index builds after a job until released, so that a snapshot stands at that stage.</summary>
    private sealed class BuildHold : IDisposable
    {
        private readonly ManualResetEventSlim _released = new();

        public BuildHold(SpatialJob job) =>
            OnJob = (ended, elapsed) =>
            {
                if (ended == job)
                {
                    _ = _released.Wait(TimeSpan.FromSeconds(60));
                }
            };

        /// <summary>Gets the hook a build calls after each job: it waits at the held job until the release, 60 s at most.</summary>
        public Action<SpatialJob, long> OnJob { get; }

        public void Release() => _released.Set();

        public void Dispose()
        {
            _released.Set();
            _released.Dispose();
        }
    }

    private enum Fit
    {
        In,
        Out,
        Split,
    }

    private readonly record struct DesignScene(string Name, long Points, double Diameter, double LargestBin, double Time, Fit Fit, bool Density);
}
