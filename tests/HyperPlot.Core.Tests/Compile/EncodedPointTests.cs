using System.Diagnostics;
using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The colors and the sizes of numbers of a point layer on the index path in the plan (design §5.1, §5.5.2 "行 R3d2 のエンコード
/// の列", §10's R3d2 row): when its encodings are made, which pages it sends, the diameter its times take, and its hits.
/// </summary>
[Collection("Large data")]
public sealed class EncodedPointTests
{
    // 6 whole pages: a frame's 4 MB sends 5 of the points alone and 4 of them with their codes.
    private const int Count = 6 * PointPages.PagePoints;
    private const int Page = PointPages.PagePoints;
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>
    /// A layer draws in one color and one size, provisional, until its encodings are there, and then in codes; a frame sends 4
    /// pages of points with their codes, and 5 of points alone (Issue #499 decisions 6 and 30).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 393,216 seeded points over [0, 100]², 6 pages, drawn as Points, plain or colored and sized by numbers; an engine that
    ///   does not wait, on the null backend.
    ///
    /// Steps:
    /// - Draw frames until one is not provisional, saying before each that the pages before were sent and waiting for the
    ///   reads; keep the bytes each frame sends, from the first frame with codes on.
    ///
    /// Expected:
    /// - Plain: 5 pages of 786,432 B, then 1.
    /// - Colored: a frame with runs before the codes has none that name codes, and is provisional. Each frame from then on sends
    ///   the pages of the codes and of the points missing yet, at most 4 MB; the last frame has 6 runs with a slot for each of
    ///   the two, and 12 pages are in use. The layer has no drawing before its codes.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Frames_SendThePagesOfTheCodesBesideThePoints(bool encoded)
    {
        using var scene = new Scene(Count);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360);
        engine.SetPlot(encoded ? scene.Spec() : scene.Spec(p => p with { ColorBy = null, SizeBy = null }));
        var sent = new List<long>();
        backend.Sending = cache =>
        {
            if (cache.Points.BytesThisFrame > 0)
            {
                sent.Add(cache.Points.BytesThisFrame);
            }
        };
        Settle(engine, backend, () =>
        {
            var drawn = backend.LastList!.ResidentRuns.ToArray();
            var plan = engine.Plan!.Layers[0] as IndexedPointPlan;
            Assert.All(drawn, run => Assert.Equal(plan!.Codes is not null, run.Codes.Drawn));
            Assert.True(!encoded || drawn.Length == 0 || plan!.Codes is not null || engine.IsProvisional);
            Assert.True(!encoded || plan is null || plan.Codes is not null || !plan.HasDrawing);
        });

        var runs = backend.LastList!.ResidentRuns.ToArray();
        Assert.Equal(6, runs.Length);
        Assert.All(runs, run => Assert.True(run.Slot >= 0 && run.Count == Page));
        Assert.All(sent, bytes => Assert.InRange(bytes, 1, 4 << 20));
        Assert.Equal((long)Count * (encoded ? 16 : 12), sent.Sum());
        Assert.Equal(encoded ? 12 : 6, backend.Images.Points.PagesInUse);
        if (encoded)
        {
            Assert.All(runs, run => Assert.True(run.Codes is { Drawn: true, Slot: >= 0, First: 0 } && run.Codes.Slot != run.Slot));
            Assert.True(sent.Count >= 2);
        }
        else
        {
            Assert.Equal([5L * Page * 12, Page * 12L], sent);
        }
    }

    /// <summary>
    /// A layer whose encodings are there has a drawing only once the pages of its points and their codes, or the faces of its
    /// means, are sent, those of a new domain too: what a layer of a growing table waits for (design §4.8 "伸びる表").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The layer of the first test, colored and sized, as Points or as a density; an engine that does not wait, and
    ///   another over a line on the same backend.
    ///
    /// Steps:
    /// - Draw the line, count a whole frame's upload as staged in the tick, and draw the layer in the same tick, until its
    ///   codes are there. Draw until the frame is not provisional. Then the same with another domain of the color.
    ///
    /// Expected:
    /// - In the tick with no room the layer has no drawing, though after the new domain the
    ///   6 pages of its points are still there, recorded with no slot as their codes have none; once settled it has one.
    /// </remarks>
    [Theory]
    [InlineData(PointDraw.Points)]
    [InlineData(PointDraw.Density)]
    public void HasDrawing_IsFalseUntilThePagesOrTheFacesAreSent(PointDraw draw)
    {
        using var scene = new Scene(Count);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360);
        using var other = new PlotEngine(backend, 640, 360);
        var line = DataTable.Create().Add("x", Column.Uniform(0, 1, 10)).Add("y", Column.Wrap(new double[10])).Build();
        other.SetPlot(Plot.Create(line).Line(line.Col<double>("x"), line.Col<double>("y")).Build());
        var (before, frames) = (default(PointEncodingSnapshot), 0);
        foreach (var end in (double[])[1, 0.5])
        {
            var color = Scale.Sequential(ColorMaps.Viridis, Scale.Linear().WithDomain(0, end));
            engine.SetPlot(scene.Spec(p => p with { Draw = draw }) with { ScaleColor = color });
            Eventually.True(
                () =>
                {
                    var mark = TimeSpan.FromSeconds(++frames);
                    backend.Images.Sent();
                    other.RenderFrame(mark);
                    backend.Images.Count(ResidencyCache.FrameUpload);
                    engine.RenderFrame(mark);
                    return engine.Plan!.Layers[0] is IndexedPointPlan { Codes: { } codes } && !ReferenceEquals(codes, before);
                },
                "the codes"
            );
            var plan = (IndexedPointPlan)engine.Plan!.Layers[0];
            Assert.Equal(draw == PointDraw.Density, plan.DrewDensity);
            Assert.False(plan.HasDrawing);
            if (before is not null && draw == PointDraw.Points)
            {
                Assert.All(backend.LastList!.ResidentRuns.ToArray(), run => Assert.True(run.Slot < 0 && run.Codes.Slot < 0));
                Assert.Equal(6, backend.Images.Points.PagesInUse);
            }

            Settle(engine, backend);
            Assert.True(plan.HasDrawing);
            before = plan.Codes;
        }
    }

    /// <summary>
    /// A new color map, palette, or Reverse sends no page and makes no code; a new domain of the color sends the codes alone;
    /// new values of the color's column too (Issue #499 decision 7).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The layer of the first test, colored and sized, drawn until every page is there by an engine that waits.
    ///
    /// Steps:
    /// - Draw it with another map, then reversed, then with another domain, then after a color value changed, counting the bytes
    ///   of the pages sent and comparing the snapshot of the codes.
    ///
    /// Expected:
    /// - The map and Reverse: 0 bytes, the same codes, and runs that name another row of the table and the reversed flag.
    /// - The domain and the value: 393,216 × 4 bytes each, with new codes; the slots of the points' pages stay.
    /// </remarks>
    [Fact]
    public void ChangedScale_SendsTheCodesOnlyForAnotherDomain()
    {
        using var scene = new Scene(Count);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        var sent = 0L;
        backend.Sending = cache => sent += cache.Points.BytesThisFrame;
        var unit = Scale.Linear().WithDomain(0, 1);
        var (codes, slots, table) = Draw(scene.Spec() with { ScaleColor = Scale.Sequential(ColorMaps.Viridis, unit) });
        Assert.Equal(Count * 16L, sent);

        var mapped = Draw(scene.Spec() with { ScaleColor = Scale.Sequential(ColorMaps.Plasma, unit) });
        Assert.Equal((0L, codes), (sent, mapped.Codes));
        Assert.NotEqual(table, mapped.Table);
        var reversed = Draw(scene.Spec() with { ScaleColor = Scale.Sequential(ColorMaps.Plasma, unit with { Reverse = true }) });
        Assert.Equal((0L, codes), (sent, reversed.Codes));
        Assert.All(backend.LastList!.ResidentRuns.ToArray(), run => Assert.True(run.Codes.Reverse));

        var narrowed = Draw(scene.Spec() with { ScaleColor = Scale.Sequential(ColorMaps.Plasma, unit.WithDomain(0, 0.5)) });
        Assert.Equal(Count * 4L, sent);
        Assert.NotSame(codes, narrowed.Codes);
        Assert.Equal(slots, narrowed.Slots);

        scene.Values[7] = 0.123;
        scene.V.Invalidate(7, 1);
        var edited = Draw(null);
        Assert.Equal(Count * 4L, sent);
        Assert.NotSame(narrowed.Codes, edited.Codes);
        Assert.Equal(slots, edited.Slots);

        (PointEncodingSnapshot Codes, int[] Slots, int Table) Draw(PlotSpec? spec)
        {
            sent = 0;
            if (spec is not null)
            {
                engine.SetPlot(spec);
            }

            Settle(engine, backend);
            var runs = backend.LastList!.ResidentRuns.ToArray();
            return (((IndexedPointPlan)engine.Plan!.Layers[0]).Codes!, [.. runs.Select(run => run.Slot)], runs[0].Codes.Table);
        }
    }

    /// <summary>
    /// After a change of x the points are drawn where they were, in their colors and sizes, until the new index has its
    /// encodings, and then where they are.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The layer of the first test, drawn until no frame is provisional by an engine that does not wait.
    ///
    /// Steps:
    /// - Change an x; draw frames until one is not provisional.
    ///
    /// Expected:
    /// - Every frame's layer has codes, and its runs name them; the last snapshot's codes are of the index's new snapshot.
    /// </remarks>
    [Fact]
    public void ChangedX_KeepsTheColorsUntilTheNewOnesAreThere()
    {
        using var scene = new Scene(Count);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360);
        engine.SetPlot(scene.Spec());
        Settle(engine, backend);
        var plan = (IndexedPointPlan)engine.Plan!.Layers[0];
        var before = plan.Codes;

        scene.Xs[5] = 42.5;
        scene.X.Invalidate(5, 1);
        Settle(engine, backend, () =>
        {
            Assert.NotNull(plan.Codes);
            Assert.All(backend.LastList!.ResidentRuns.ToArray(), run => Assert.True(run.Codes.Drawn));
        });

        Assert.NotSame(before, plan.Codes);
        var snapshot = plan.SpatialIndex!.Acquire();
        var (xs, ys, rows) = SpatialReference.ReadAll(snapshot);
        var at = Array.IndexOf(rows, 5L);
        Assert.Equal(42.5, xs[at] + snapshot.XRange.Origin, 9);
        var code = plan.Codes!.Read(at, 1)[0];
        Assert.Equal((uint)ColorMap.IndexOf(scene.Values[5]), code & 0xFF);
        snapshot.Release();
    }

    /// <summary>
    /// <see cref="PointDraw.Auto"/> takes the diameter whose square is the mean of the squares of the drawn points' (Issue #499
    /// decision 34), and the bytes of the codes too (decision 6).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The first test's points, drawn by Auto at a scale of 1.5: sized over 2 to 12 DIPs, one size in 10 missing; a layer in
    ///   one size of 5 DIPs of the same points; and the sized one split by a category of two names whose sizes differ.
    ///
    /// Steps:
    /// - Draw each until it settles; read the switch's terms and the needed bytes.
    ///
    /// Expected:
    /// - The time is that of a layer in one size of √mean(d²) × 1.5 pixels, over the points in view of the parts together, d
    ///   from the loop √(4 + s · (144 − 4)), within 1e-4 of itself.
    /// - The sized layer needs 16 bytes a point and the plain one 12.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Auto_TakesTheMeanOfTheSquaredDiameters(bool split)
    {
        using var scene = new Scene(Count);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360, 1.5f) { WaitsForIndexes = true };
        var sizes = Scale.Size(Scale.Linear().WithDomain(0, 1)) with { RangeMin = 2, RangeMax = 12 };
        engine.SetPlot(
            scene.Spec(p => p with { Draw = PointDraw.Auto, ColorBy = split ? scene.Table.Cat("c").ToColumnRef() : null }) with
            {
                ScaleSize = sizes,
                ScaleColor = split ? Scale.Ordinal() : null,
            }
        );
        Settle(engine, backend);
        var layer = engine.Plan!.Layers[0];
        var parts = layer is SplitPlan plan ? plan.Parts.Cast<IndexedPointPlan>().ToArray() : [(IndexedPointPlan)layer];
        var chosen = parts[0].Switch;

        // Of a split layer, each part's mean is weighted by the points of it in view, drawn or not: here all of its points.
        double Mean(int part) => scene.Sizes.Where((s, i) => double.IsFinite(s) && (!split || i % 2 == part)).Average(s => 4 + (s * 140));
        var mean = split ? (Mean(0) + Mean(1)) / 2 : Mean(0);
        var (inView, corner, edge) = chosen.LastCounts;
        var expected =
            PredictedTime.Fixed + PredictedTime.Terms(chosen.LastCount, inView, corner, edge, (float)Math.Sqrt(mean) * 1.5f, chosen.LastLargestBin);
        Assert.Equal(Count, chosen.LastCount);
        Assert.Equal(expected, chosen.LastTime, expected * 1e-4);
        Assert.Equal(Count * 16L, parts.Sum(part => part.NeededBytes));
    }

    /// <summary>
    /// While the pages of the points and those of their codes hold different steps, every run draws the same points of both:
    /// the first ones of each block, as many as both hold (design §5.1, §5.5.2 "送り直し").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The layer of the first test, 6 pages, in a budget of 5 pages with their codes; an engine that does not wait, on the
    ///   null backend, and another over a line on the same backend. The whole view needs more than the budget and a corner of
    ///   it less.
    ///
    /// Steps:
    /// - Draw the corner until it settles, then the whole view, then the corner again. In each tick the other engine draws
    ///   first and the rest of the frame's upload is counted as staged but for one page of points: 800,000 bytes in the
    ///   corner and 400,000 in the whole view, where a page holds half of its points. At each frame look at each run with
    ///   both slots: the block it begins at in the page of the points and in that of the codes, by the step each page holds.
    ///
    /// Expected:
    /// - The two begin at the same block, at its first point, and the run ends within both pages' blocks: a run of one block
    ///   draws no more than either holds of it, and a longer run only where both hold the same step.
    /// - Some runs have points of more than their codes, and some codes of more than their points.
    /// </remarks>
    [Fact]
    public void Runs_OfPagesAtDifferentSteps_DrawTheSamePointsOfBoth()
    {
        using var scene = new Scene(Count);
        var backend = new NullBackend { Images = new ResidencyCache(5L * Page * 16) };
        using var engine = new PlotEngine(backend, 640, 360);
        using var other = new PlotEngine(backend, 640, 360);
        var line = DataTable.Create().Add("x", Column.Uniform(0, 1, 10)).Add("y", Column.Wrap(new double[10])).Build();
        other.SetPlot(Plot.Create(line).Line(line.Col<double>("x"), line.Col<double>("y")).Build());
        engine.SetPlot(scene.Spec());
        var (finerPoints, finerCodes, frames) = (0, 0, 0);
        foreach (var end in (double[])[40, 100, 40])
        {
            engine.RenderFrame();
            engine.Views.SetView(Panel, new PanelView2D(ViewRange.FromValues(0, end), ViewRange.FromValues(0, end)));
            var room = end < 100 ? 800_000 : 400_000;
            Eventually.True(
                () =>
                {
                    var mark = TimeSpan.FromSeconds(++frames);
                    backend.Images.Sent();
                    other.RenderFrame(mark);
                    backend.Images.Count(ResidencyCache.FrameUpload - room);
                    engine.RenderFrame(mark);
                    Look();
                    _ = backend.Images.Points.AwaitReads();
                    return !engine.IsProvisional;
                },
                "the pages of the view"
            );
            Assert.Equal(end < 100 ? 0 : 1, ((IndexedPointPlan)engine.Plan!.Layers[0]).DrawnStep);
        }

        Assert.True(finerPoints > 0 && finerCodes > 0, $"points finer: {finerPoints}, codes finer: {finerCodes}");

        void Look()
        {
            if (engine.Plan!.Layers[0] is not IndexedPointPlan plan)
            {
                return;
            }

            var (pages, perHalving) = (backend.Images.Points, backend.Images.StepsPerHalving);
            foreach (var run in backend.LastList!.ResidentRuns)
            {
                if (run.Slot < 0)
                {
                    continue;
                }

                var (step, codeStep) = (pages.StepOf(run.Slot), pages.StepOf(run.Codes.Slot));
                var (held, codesHeld) = (PointPages.Kept(plan.Block, step, perHalving), PointPages.Kept(plan.Block, codeStep, perHalving));
                Assert.Equal((0, 0), (run.First % held, run.Codes.First % codesHeld));
                Assert.Equal(run.First / held, run.Codes.First / codesHeld);
                Assert.True(step == codeStep || run.Count <= Math.Min(held, codesHeld), $"{run.Count} points of {held} with {codesHeld} codes");
                finerPoints += step < codeStep ? 1 : 0;
                finerCodes += codeStep < step ? 1 : 0;
            }
        }
    }

    /// <summary>
    /// A hit on the raw points is provisional from the frame a color value changes until the new codes are drawn (design §6.3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The layer of the first test, drawn until no frame is provisional by an engine that does not wait.
    ///
    /// Steps:
    /// - Hit test at the panel's center. Change a color value, draw one frame, and hit test again; then draw until no frame is
    ///   provisional, and hit test once more.
    ///
    /// Expected:
    /// - The first and the last answers are not provisional; the one between, when there is one, is.
    /// </remarks>
    [Fact]
    public void RawPoints_HitWhileTheCodesAreOld_IsProvisional()
    {
        using var scene = new Scene(Count);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360);
        engine.SetPlot(scene.Spec());
        Settle(engine, backend);
        var panel = engine.Plan!.Guides.PanelAt(0);
        var center = new Vector2(panel.Left + (panel.Width / 2), panel.Top + (panel.Height / 2));
        var hits = new SeriesHit[1];
        Assert.Equal((1, false), (engine.HitTest(center, 20, HitMode.XY, hits), hits[0].Provisional));

        scene.Values[7] = 0.123;
        scene.V.Invalidate(7, 1);
        backend.Images.Sent();
        engine.RenderFrame();
        Assert.True(engine.HitTest(center, 20, HitMode.XY, hits) == 0 || hits[0].Provisional);

        Settle(engine, backend);
        Assert.Equal((1, false), (engine.HitTest(center, 20, HitMode.XY, hits), hits[0].Provisional));
    }

    /// <summary>
    /// A figure's plot that does not change keeps the pages of its codes beside those of its points without recording (design
    /// §5.5.2 "予算"): another plot's pages let go of others.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Plot 0: 3 pages of points with their codes. Plot 1: two plain layers of 4 pages, (x, y) and (y, x), the first drawn
    ///   as points and the second as a density, then the other way round. A budget of plot 0's pages and one of plot 1's
    ///   layers, under which no face of a density is sent.
    ///
    /// Steps:
    /// - Render the figure headless, then again with plot 1's layers swapped, plot 0 unchanged. Ask for the pages of plot 0's
    ///   codes.
    ///
    /// Expected:
    /// - Plot 0 did not record, and its codes' pages are in the slots its list names.
    /// </remarks>
    [Fact]
    public void Figure_PlotThatDoesNotChange_KeepsThePagesOfItsCodes()
    {
        using var colored = new Scene(3 * Page);
        using var plain = new Scene(4 * Page);
        var still = colored.Spec();
        var backend = new NullBackend { Images = new ResidencyCache((3L * Page * 16) + (4L * Page * 12)) };
        using var renderer = new HeadlessRenderer(backend, 640, 360);
        renderer.Render(Figure.HConcat(still, Pair(PointDraw.Points, PointDraw.Density)));
        var plan = renderer.Figure!.Plans[0];
        var (recordings, layer) = (plan.Recordings, (IndexedPointPlan)plan.Layers[0]);
        int[] slots = [.. plan.List.ResidentRuns.ToArray().Select(run => run.Codes.Slot)];
        Assert.Equal(3, slots.Distinct().Count(slot => slot >= 0));

        renderer.Render(Figure.HConcat(still, Pair(PointDraw.Density, PointDraw.Points)));
        Assert.Equal(recordings, plan.Recordings);
        var snapshot = layer.SpatialIndex!.Acquire();
        int[] kept = [.. Enumerable.Range(0, 3).Select(page => backend.Images.Points.Request(snapshot, page, layer.Block, 0, layer.Codes))];
        snapshot.Release();
        Assert.Equal(slots, kept);

        // Both layers stay in the plot, so that the pages of the one no longer drawn as points are let go of only for room.
        PlotSpec Pair(PointDraw first, PointDraw second)
        {
            var spec = plain.Spec(p => p with { ColorBy = null, SizeBy = null, Draw = first });
            var layer = (PointLayerSpec)spec.Layers[0];
            return spec with { Layers = [layer, layer with { X = layer.Y, Y = layer.X, Draw = second }] };
        }
    }

    /// <summary>
    /// A point outside the panel is drawn when a marker of the layer's greatest diameter reaches the panel (design §5.5.2
    /// "ページの選び方").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 points with x in [0, 1], and a view of x whose low edge is 10 pixels right of 1; sizes with a range of 1 to 40
    ///   DIPs, whose greatest radius is 20 pixels, or of 1 to 4.
    ///
    /// Steps:
    /// - Draw each until it settles.
    ///
    /// Expected:
    /// - The wide range has runs, and the narrow one none.
    /// </remarks>
    [Theory]
    [InlineData(40, true)]
    [InlineData(4, false)]
    public void PointsOutside_AreDrawnWithinTheGreatestRadius(float greatest, bool drawn)
    {
        using var scene = new Scene(200_000);
        for (var i = 0; i < 200_000; i++)
        {
            scene.Xs[i] /= 100;
        }

        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        var spec = scene.Spec() with { ScaleSize = Scale.Size(Scale.Linear().WithDomain(0, 1)) with { RangeMin = 1, RangeMax = greatest } };
        engine.SetPlot(spec with { ScaleX = Scale.Linear().WithDomain(0, 1) });
        Settle(engine, backend);
        Assert.NotEqual(0, backend.LastList!.ResidentRuns.Length);
        var pixel = 1 / (double)engine.Plan!.Guides.PanelAt(0).Width;
        engine.SetPlot(spec with { ScaleX = Scale.Linear().WithDomain(1 + (10 * pixel), 2 + (10 * pixel)) });
        Settle(engine, backend);
        Assert.Equal(drawn, backend.LastList!.ResidentRuns.Length > 0);
    }

    /// <summary>
    /// The raw points of a layer with sizes answer a hit as the CPU path does: within the radius and the point's own, and never a
    /// point that is not drawn (design §6.3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 seeded points over [0, 100]², drawn over the view [40, 44]²; sizes of 1 to 40 DIPs, one in 10 missing, and one
    ///   color in 7 missing. 300 of the points lie at one place, 299 of them of the least size or not drawn and the last of
    ///   the greatest.
    ///
    /// Steps:
    /// - At 200 cursors over the panel, and 15 pixels from the place, hit test with a radius of 2 in XY and in X.
    /// - Find by a loop the drawn points in the panel whose distance is less than the radius and their own by half a pixel, and
    ///   the least distance among them.
    ///
    /// Expected:
    /// - A hit wherever the loop finds one; every hit's row is drawn, reaches the cursor, and is at most half a pixel farther
    ///   than the least.
    /// - Beside the place the last point answers.
    /// </remarks>
    [Fact]
    public void RawPoints_AnswerWithinTheirOwnRadius()
    {
        const int Many = 200_000;
        using var scene = new Scene(Many, missingColors: true);
        for (var i = 1_000; i < 1_300; i++)
        {
            (scene.Xs[i], scene.Ys[i], scene.Values[i]) = (42, 42, i % 3 == 0 && i < 1_299 ? double.NaN : 0.5);
            scene.Sizes[i] = i == 1_299 ? 1 : 0;
        }

        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(
            scene.Spec() with
            {
                ScaleSize = Scale.Size(Scale.Linear().WithDomain(0, 1)) with { RangeMin = 1, RangeMax = 40 },
                ScaleX = Scale.Linear().WithDomain(40, 44),
                ScaleY = Scale.Linear().WithDomain(40, 44),
            }
        );
        Settle(engine, backend);
        var origin = Pixel(40, 40);
        var perUnit = (Pixel(44, 44) - origin) / 4;
        var hits = new SeriesHit[2];
        var (found, missed) = (0, 0);
        var random = new Random(3);
        for (var k = 0; k < 201; k++)
        {
            var cursor = k == 200 ? Pixel(42, 42) + new Vector2(15, 0) : Pixel(40 + (4 * random.NextDouble()), 40 + (4 * random.NextDouble()));
            foreach (var mode in (HitMode[])[HitMode.XY, HitMode.X])
            {
                var least = double.PositiveInfinity;
                for (var i = 0; i < Many; i++)
                {
                    if (
                        !double.IsFinite(scene.Values[i])
                        || !double.IsFinite(scene.Sizes[i])
                        || scene.Xs[i] is < 40 or > 44
                        || scene.Ys[i] is < 40 or > 44
                    )
                    {
                        continue;
                    }

                    var distance = Distance(i, mode, cursor);
                    if (distance < Reach(i, mode) - 0.5)
                    {
                        least = Math.Min(least, distance);
                    }
                }

                var hit = engine.HitTest(cursor, 2, mode, hits);
                Assert.True(hit == 1 || double.IsInfinity(least), $"{mode} at {cursor}: nothing found, the least distance {least}");
                if (hit == 0)
                {
                    missed++;
                    continue;
                }

                found++;
                var row = (int)hits[0].Row;
                Assert.True(double.IsFinite(scene.Values[row]) && double.IsFinite(scene.Sizes[row]), $"row {row} is not drawn");
                Assert.True(Distance(row, mode, cursor) < Reach(row, mode) + 0.01, $"{mode} at {cursor}: row {row} does not reach");
                Assert.True(Distance(row, mode, cursor) <= least + 0.51, $"{mode} at {cursor}: row {row} is farther than {least}");
            }
        }

        Assert.True(found > 50 && missed > 20, $"{found} cursors hit and {missed} missed.");

        // Beside the place, away from every other point: only the last one's radius of 20 pixels reaches.
        Assert.Equal(1, engine.HitTest(Pixel(42, 42), 0, HitMode.XY, hits));

        double Reach(int row, HitMode mode) => 2 + (mode == HitMode.XY ? Math.Sqrt(1 + (scene.Sizes[row] * 1_599)) / 2 : 0);
        double Distance(int row, HitMode mode, Vector2 cursor)
        {
            var da = origin.X + ((scene.Xs[row] - 40) * perUnit.X) - cursor.X;
            var dc = mode == HitMode.XY ? origin.Y + ((scene.Ys[row] - 40) * perUnit.Y) - cursor.Y : 0;
            return Math.Sqrt((da * da) + (dc * dc));
        }

        Vector2 Pixel(double x, double y) => engine.ViewToPixel(Panel, ViewRange.FromValues(x, x), ViewRange.FromValues(y, y));
    }

    /// <summary>
    /// A density of colors answers with the bin under the cursor, its points, and the mean of their values; where some points are
    /// not drawn, with the drawn points of the bin of the means (design §6.3 "密度で描いている層").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 393,216 points of the first test as a density, whole or with one color in 7 missing; the plot area under 512 pixels.
    ///
    /// Steps:
    /// - Hit test at 60 cursors; find by a loop the drawn points in the bin of 1/256, or 1/128, of the range on each side whose
    ///   center the hit gives, and in the bin of the means that holds it, of 1/128.
    ///
    /// Expected:
    /// - A row of −1, the count of the bin, and the mean of the bin of the means, whose color the bin is drawn in, within 1e-5;
    ///   the cursor lies in the bin.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Density_AnswersWithTheMeanOfTheBin(bool missing)
    {
        using var scene = new Scene(Count, missingColors: missing);
        (scene.Xs[0], scene.Ys[0], scene.Xs[1], scene.Ys[1]) = (0, 0, 100, 100);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 420, 340) { WaitsForIndexes = true };
        engine.SetPlot(scene.Spec(p => p with { Draw = PointDraw.Density, SizeBy = null }));
        Settle(engine, backend);
        Assert.True(((IndexedPointPlan)engine.Plan!.Layers[0]).DrewDensity);
        var side = 100.0 / (missing ? 128 : 256);
        var hits = new SeriesHit[1];
        var random = new Random(5);
        for (var k = 0; k < 60; k++)
        {
            var (x, y) = (random.NextDouble() * 100, random.NextDouble() * 100);
            var cursor = engine.ViewToPixel(Panel, ViewRange.FromValues(x, x), ViewRange.FromValues(y, y));
            Assert.Equal(1, engine.HitTest(cursor, 2, HitMode.XY, hits));
            var hit = hits[0];
            var inside = Inside(side);
            Assert.Equal((-1L, (long)inside.Length), (hit.Row, hit.Count));
            Assert.Equal(Inside(100.0 / 128).Average(), hit.MeanValue!.Value, 1e-5);
            Assert.InRange(Math.Abs(hit.X - x), 0, (side / 2) + 0.01);
            Assert.InRange(Math.Abs(hit.Y - y), 0, (side / 2) + 0.01);

            // The values of the drawn points in the square of a grid of a side that holds the hit's center.
            double[] Inside(double of)
            {
                var (bx, by) = (Math.Floor(hit.X / of), Math.Floor(hit.Y / of));
                return
                [
                    .. Enumerable
                        .Range(0, Count)
                        .Where(i =>
                            Math.Min(Math.Floor(scene.Xs[i] / of), Math.Round(100 / of) - 1) == bx
                            && Math.Min(Math.Floor(scene.Ys[i] / of), Math.Round(100 / of) - 1) == by
                        )
                        .Select(i => scene.Values[i])
                        .Where(double.IsFinite),
                ];
            }
        }
    }

    /// <summary>
    /// A layer sized by a number with missing sizes, in one color, has faces of its drawn points' counts, and one without
    /// missing sizes the faces of the index's tiles; a <see cref="PointLayerSpec.DensityMap"/> takes the counts of a layer
    /// colored by a number.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The first test's points as a density: sized with one in 10 missing, sized with none missing, colored, and colored with
    ///   a DensityMap.
    ///
    /// Steps:
    /// - Draw each until it settles and read the pages of its image calls.
    ///
    /// Expected:
    /// - The colored one alone reads pages of means; the others read pages of numbers. The top of the scale of the one with
    ///   missing sizes is under that of the one without.
    /// </remarks>
    [Fact]
    public void Density_ReadsTheMeansOnlyForTheirColors()
    {
        using var scene = new Scene(Count);
        using var whole = new Scene(Count, missingSizes: false);
        var missing = Draw(scene.Spec(p => p with { Draw = PointDraw.Density, ColorBy = null }));
        var sized = Draw(whole.Spec(p => p with { Draw = PointDraw.Density, ColorBy = null }));
        var colored = Draw(scene.Spec(p => p with { Draw = PointDraw.Density }));
        var counted = Draw(scene.Spec(p => p with { Draw = PointDraw.Density, DensityMap = ColorMaps.Viridis }));

        Assert.Equal((false, false, true, false), (missing.Means, sized.Means, colored.Means, counted.Means));
        Assert.True(missing.Top < sized.Top);
        Assert.Equal(missing.Top, counted.Top, missing.Top * 1e-9);

        (bool Means, double Top) Draw(PlotSpec spec)
        {
            var backend = new NullBackend();
            using var engine = new PlotEngine(backend, 420, 340) { WaitsForIndexes = true };
            engine.SetPlot(spec);
            Settle(engine, backend);
            var calls = backend.LastList!.ImageCalls.ToArray();
            Assert.NotEmpty(calls);
            var means = calls.Count(call => call.Page >= ImagePlan.MeanPages);
            Assert.True(means == 0 || means == calls.Length);
            return (means > 0, ((IndexedPointPlan)engine.Plan!.Layers[0]).Panel.Top);
        }
    }

    /// <summary>A steady pan over raw points with codes, and over a density of means, allocates nothing (design §11 invariant 3).</summary>
    /// <remarks>
    /// Preconditions:
    /// - The first test's layer, drawn as raw points or as a density by an engine that waits, over 5 views, twice.
    ///
    /// Steps:
    /// - Draw the 5 views once more, counting the thread's allocations.
    ///
    /// Expected:
    /// - 0 bytes.
    /// </remarks>
    [Theory]
    [InlineData(PointDraw.Points)]
    [InlineData(PointDraw.Density)]
    public void Frames_AllocateNothing(PointDraw draw)
    {
        using var scene = new Scene(Count);
        var backend = new NullBackend();
        using var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(scene.Spec(p => p with { Draw = draw }));
        Settle(engine, backend);
        var views = Enumerable.Range(0, 5).Select(i => new PanelView2D(ViewRange.FromValues(10 + i, 90), ViewRange.FromValues(10, 90 - i))).ToArray();
        for (var round = 0; round < 2; round++)
        {
            foreach (var view in views)
            {
                Draw(view);
                Settle(engine, backend);
            }
        }

        PerformanceAssert.DoesNotAllocate(() =>
        {
            foreach (var view in views)
            {
                Draw(view);
            }
        });
        Assert.False(engine.IsProvisional);

        void Draw(PanelView2D view)
        {
            backend.Images.Sent();
            engine.Views.SetView(Panel, view);
            engine.RenderFrame();
        }
    }

    // Draws until no frame is provisional.
    private static void Settle(PlotEngine engine, NullBackend backend, Action? after = null)
    {
        var clock = Stopwatch.StartNew();
        var settled = false;
        while (!settled)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "The frames stayed provisional for 60 s.");
            backend.Images.Sent();
            engine.RenderFrame();
            after?.Invoke();
            _ = backend.Images.Points.AwaitReads();
            settled = !engine.IsProvisional;
        }
    }

    /// <summary>Seeded points over [0, 100]² with a value in [0, 1] and a size in [0, 1], one in 10 missing, and a category of two names in turns.</summary>
    private sealed class Scene : IDisposable
    {
        public Scene(int count, bool missingColors = false, bool missingSizes = true)
        {
            var random = new Random(499);
            (Xs, Ys, Values, Sizes) = (new double[count], new double[count], new double[count], new double[count]);
            for (var i = 0; i < count; i++)
            {
                (Xs[i], Ys[i]) = (random.NextDouble() * 100, random.NextDouble() * 100);
                Values[i] = missingColors && i % 7 == 3 ? double.NaN : random.NextDouble();
                Sizes[i] = missingSizes && i % 10 == 9 ? double.NaN : random.NextDouble() * (i % 2 == 0 ? 1 : 0.3);
            }

            (X, V) = (Column.Wrap(Xs), Column.Wrap(Values));
            Table = DataTable
                .Create()
                .Add("x", X)
                .Add("y", Column.Wrap(Ys))
                .Add("v", V)
                .Add("s", Column.Wrap(Sizes))
                .Add("c", Column.Categorical(Enumerable.Range(0, count).Select(i => (string?)(i % 2 == 0 ? "a" : "b")).ToArray()))
                .Build();
        }

        public double[] Xs { get; }

        public double[] Ys { get; }

        public double[] Values { get; }

        public double[] Sizes { get; }

        public Column<double> X { get; }

        public Column<double> V { get; }

        public DataTable Table { get; }

        /// <summary>Returns the plot of a layer of raw points colored by v and sized by s, or changed.</summary>
        public PlotSpec Spec(Func<PointLayerSpec, PointLayerSpec>? change = null)
        {
            var layer = new PointLayerSpec
            {
                X = Table.Col<double>("x"),
                Y = Table.Col<double>("y"),
                ColorBy = Table.Col<double>("v"),
                SizeBy = Table.Col<double>("s"),
                Draw = PointDraw.Points,
            };
            layer = change is null ? layer : change(layer);
            return new PlotSpec
            {
                Data = Table,
                Layers = [layer],
                ScaleX = Scale.Linear().WithDomain(0, 100),
                ScaleY = Scale.Linear().WithDomain(0, 100),
                ScaleColor = layer.ColorBy is null ? null : Scale.Sequential(ColorMaps.Viridis, Scale.Linear().WithDomain(0, 1)),
                ScaleSize = layer.SizeBy is null ? null : Scale.Size(Scale.Linear().WithDomain(0, 1)),
            };
        }

        public void Dispose()
        {
            X.Dispose();
            V.Dispose();
        }
    }
}
