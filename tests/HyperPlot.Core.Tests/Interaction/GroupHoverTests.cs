using System.Globalization;
using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The hover over layers split into series (design §6.5, row R3g, Issue #840 Decisions 15 to 18): the default hover answers
/// for a layer with a Group with its nearest line alone, and the tooltip names the categories of a layer's series.
/// </summary>
public sealed class GroupHoverTests
{
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>
    /// The default hover of a layer with a Group is the line nearest the pointer of all its series, within the radius, as it
    /// is drawn between the points, with the row of the nearer end of the segment found; nothing when no line lies there
    /// (Issue #840 Decisions 16 and 17).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line, or a step of each mode, of 9 groups of 14 seeded rows, their rows in runs, which the layer reads in place, or
    ///   mixed, which it gathers; with a color category of its own a row, or none; every sixth y NaN, or none. The points lie
    ///   about 50 pixels apart, some past each side of the panel. 640 × 360; the radius 6 DIPs. x linear, or a power of ten on a
    ///   log scale; y in [−10, 50) linear, or on a log scale, where a sixth of them does not map.
    ///
    /// Steps:
    /// - Move to 150 seeded pixels of the panel, and onto each point in the panel with no neighbor.
    ///
    /// Expected:
    /// - The hover holds one hit where a loop over the pieces drawn between neighboring rows finds one nearer than 6 pixels,
    ///   and none elsewhere: the distance to that piece, the row of its nearer end with its x and y, and its series' number
    ///   (the color times 9 plus the group).
    /// - The cases include no hit, a hit with no point within the radius, and, with y linear, an answered row past the panel; with rows that
    ///   break the line, a
    ///   pointer on a point with no neighbor, and a straight line across the gap within the radius of a pointer with no hit.
    /// </remarks>
    [Theory]
    [InlineData("line", false, false, false, false, false)]
    [InlineData("line", true, true, true, false, false)]
    [InlineData("line", false, false, true, true, false)]
    [InlineData("After", false, true, false, false, false)]
    [InlineData("After", true, false, true, true, false)]
    [InlineData("Before", true, false, true, false, false)]
    [InlineData("Middle", false, false, true, false, false)]
    [InlineData("Middle", true, true, false, true, false)]
    [InlineData("line", false, false, false, false, true)]
    [InlineData("After", true, false, true, true, true)]
    public void Default_AnswersTheNearestLineOfAGroupedLayer(string geom, bool mixed, bool colored, bool gaps, bool log, bool logY)
    {
        const int Groups = 9;
        const int Rows = 14;
        const float Radius = 6;
        var random = new Random(866);
        const int N = Groups * Rows;
        var group = Enumerable.Range(0, N).Select(i => mixed ? (i * 7) % Groups : i / Rows).ToArray();
        var place = Enumerable.Range(0, N).Select(i => mixed ? i / Groups : i % Rows).ToArray();
        var color = group.Select(g => g % 3).ToArray();
        var places = place.Select(p => p + (random.NextDouble() * 0.8)).ToArray();
        var xs = places.Select(p => log ? Math.Pow(10, p / 4) : p).ToArray();
        var ys = Enumerable.Range(0, N).Select(i => gaps && random.Next(6) == 0 ? double.NaN : (random.NextDouble() * 60) - 10).ToArray();
        using var x = Column.Wrap(xs);
        using var y = Column.Wrap(ys);
        var table = DataTable.Create().Add("x", x).Add("y", y).Add("g", Categories(group, "g", Groups)).Add("k", Categories(color, "k", 3)).Build();
        var layer = Layer(
            geom == "line" ? geom : "step",
            table.Col<double>("x"),
            table.Col<double>("y"),
            table.Cat("g").ToColumnRef(),
            colored ? table.Cat("k").ToColumnRef() : null
        );
        var mode = geom == "line" ? (StepMode?)null : Enum.Parse<StepMode>(geom);
        layer = layer is StepLayerSpec step ? step with { Mode = mode!.Value } : layer;
        ScaleSpec scale = log ? Scale.Log().WithDomain(Math.Pow(10, 0.5), Math.Pow(10, 2.8)) : Scale.Linear().WithDomain(2, 11.2);
        ScaleSpec scaleY = logY ? Scale.Log().WithDomain(1, 50) : Scale.Linear().WithDomain(0, 40);
        using var hover = new Hovering(Spec(table, layer) with { ScaleX = scale, ScaleY = scaleY });
        hover.Tool.Radius = Radius;
        var engine = hover.Engine;
        var guide = engine.Plan!.Guides.PanelAt(0);
        var pixels = Enumerable.Range(0, N).Select(i => Drawn(i) ? hover.PixelOf(OnScale(xs[i]), OnScaleY(ys[i])) : new Vector2(float.NaN)).ToArray();

        // The rows of each series in their order, joined to the one before; a piece is the corners drawn between the two.
        var joined = Enumerable
            .Range(0, Groups)
            .Select(g => Enumerable.Range(0, N).Where(i => group[i] == g).ToArray())
            .SelectMany(rows => rows.Zip(rows.Skip(1)))
            .Where(ends => Drawn(ends.First) && Drawn(ends.Second))
            .Select(ends => (ends.First, ends.Second, Corners: Corners(ends.First, ends.Second)))
            .ToArray();
        var across = Enumerable
            .Range(0, Groups)
            .Select(g => Enumerable.Range(0, N).Where(i => group[i] == g && Drawn(i)).ToArray())
            .SelectMany(rows => rows.Zip(rows.Skip(1)))
            .Where(ends => !joined.Any(j => (j.First, j.Second) == ends))
            .ToArray();
        var alone = Enumerable.Range(0, N).Where(i => Drawn(i) && !joined.Any(j => j.First == i || j.Second == i)).ToArray();
        var panel = new Vector4(guide.Left + 1, guide.Top + 1, guide.Left + guide.Width - 1, guide.Top + guide.Height - 1);
        var pointers = Enumerable
            .Range(0, 150)
            .Select(_ => new Vector2(panel.X + (random.NextSingle() * (panel.Z - panel.X)), panel.Y + (random.NextSingle() * (panel.W - panel.Y))))
            .Concat(alone.Select(i => pixels[i]).Where(Inside))
            .ToArray();
        var (none, noPoint, outside, gap) = (0, 0, 0, 0);
        foreach (var at in pointers)
        {
            hover.MoveTo(at);
            var near = joined.MinBy(j => Distance(j.Corners, at));
            var distance = Distance(near.Corners, at);
            if (distance >= Radius)
            {
                Assert.Equal(0, engine.Hover.Length);
                none++;
                gap += across.Any(ends => Distance(Corners(ends.First, ends.Second), at) < Radius) ? 1 : 0;
                continue;
            }

            var row = Vector2.Distance(pixels[near.Second], at) < Vector2.Distance(pixels[near.First], at) ? near.Second : near.First;
            var hit = Assert.Single(engine.Hover.ToArray());
            Assert.Equal((row, xs[row], ys[row]), ((int)hit.Row, hit.X, hit.Y));
            Assert.Equal(group[row] + (colored ? color[row] * Groups : 0), hit.Series);
            Assert.Equal(distance, hit.Distance, 0.01f);
            noPoint += pixels.All(p => !(Vector2.Distance(p, at) < Radius)) ? 1 : 0;
            outside += Inside(pixels[row]) ? 0 : 1;
        }

        Assert.True(
            none > 0 && noPoint > 0 && (outside > 0 || logY),
            $"none {none}, no point in the radius {noPoint}, rows past the panel {outside}"
        );
        Assert.True(!(gaps || logY) || (gap > 0 && pointers.Length > 150), $"pointers on a gap {gap}, points alone {pointers.Length - 150}");

        // A view's values are the scale's: the exponent on a log scale.
        double OnScale(double value) => log ? Math.Log10(value) : value;

        double OnScaleY(double value) => logY ? Math.Log10(value) : value;

        // A log scale maps no value of 0 or less: its row breaks the line as a NaN does.
        bool Drawn(int row) => !double.IsNaN(ys[row]) && (!logY || ys[row] > 0);

        bool Inside(Vector2 p) => p.X >= panel.X && p.Y >= panel.Y && p.X <= panel.Z && p.Y <= panel.W;

        Vector2[] Corners(int a, int b)
        {
            var (from, to) = (pixels[a], pixels[b]);
            var middle = hover.PixelOf(OnScale((xs[a] + xs[b]) / 2), 1).X;
            return mode switch
            {
                StepMode.After => [from, new(to.X, from.Y), to],
                StepMode.Before => [from, new(from.X, to.Y), to],
                StepMode.Middle => [from, new(middle, from.Y), new(middle, to.Y), to],
                _ => [from, to],
            };
        }
    }

    /// <summary>
    /// Where a pixel column holds many rows, the line found is within half a pixel of the nearest (design §6.3 "HitMode",
    /// Issue #840 Decision 17).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two groups of 60,000 rows over about 600 pixels: a noise with gaps of 200 rows; a slope that nears the pointer with each
    ///   row; a wave whose neighbors lie far apart in y, so that the line crosses the pointer between points. A line and a step.
    ///   The radius 8 DIPs.
    ///
    /// Steps:
    /// - Move to 25 seeded pixels, and measure every piece within 12 pixels along.
    ///
    /// Expected:
    /// - One hit, at most half a pixel farther than the nearest piece and no nearer, where one is nearer than 8 pixels; none
    ///   elsewhere. The shapes hit at least once.
    /// </remarks>
    [Theory]
    [InlineData("line", "noise")]
    [InlineData("step", "noise")]
    [InlineData("line", "slope")]
    [InlineData("line", "wave")]
    [InlineData("step", "wave")]
    public void Default_OverManyRowsAPixel_IsWithinHalfAPixel(string geom, string shape)
    {
        const int Rows = 60_000;
        var random = new Random(17);
        var xs = Enumerable.Range(0, 2 * Rows).Select(i => (i % Rows) / 6000.0).ToArray();
        var ys = Enumerable
            .Range(0, 2 * Rows)
            .Select(i =>
                shape switch
                {
                    "noise" => (i % 3000) < 200 ? double.NaN : 10 + (i / Rows * 12) + (random.NextDouble() * 6),
                    "slope" => (4 * xs[i]) + (i / Rows * 5),
                    _ => (i % 2 == 0 ? 5 : 35) + random.NextDouble(),
                }
            )
            .ToArray();
        using var x = Column.Wrap(xs);
        using var y = Column.Wrap(ys);
        var table = DataTable.Create().Add("x", x).Add("y", y).Add("g", Categories([.. xs.Select((_, i) => i / Rows)], "g", 2)).Build();
        using var hover = new Hovering(Spec(table, Layer(geom, table.Col<double>("x"), table.Col<double>("y"), table.Cat("g").ToColumnRef(), null)));
        var guide = hover.Engine.Plan!.Guides.PanelAt(0);
        var pixels = xs.Zip(ys, (a, b) => hover.PixelOf(a, b)).ToArray();
        var hits = 0;
        for (var k = 0; k < 25; k++)
        {
            var at = new Vector2(
                guide.Left + 20 + (random.NextSingle() * (guide.Width - 40)),
                guide.Top + 1 + (random.NextSingle() * (guide.Height - 2))
            );
            hover.MoveTo(at);
            var least = float.PositiveInfinity;
            for (var i = 1; i < pixels.Length; i++)
            {
                var (a, b) = (pixels[i - 1], pixels[i]);
                if (i % Rows != 0 && !float.IsNaN(a.Y) && !float.IsNaN(b.Y) && MathF.Abs(a.X - at.X) < 12)
                {
                    least = MathF.Min(least, Distance(geom == "line" ? [a, b] : [a, new(b.X, a.Y), b], at));
                }
            }

            if (least >= 8)
            {
                Assert.Equal(0, hover.Engine.Hover.Length);
                continue;
            }

            Assert.InRange(Assert.Single(hover.Engine.Hover.ToArray()).Distance, least - 0.01f, least + 0.51f);
            hits++;
        }

        Assert.True(hits > 0);
    }

    /// <summary>
    /// A range of rows with a value the y scale does not map is searched no deeper than its largest value asks (design §6.3): a
    /// pointer well above the data reads a bounded number of values, not the rows of its columns, and a series with no value
    /// that maps answers nothing.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - One group of 200,000 rows over about 600 pixels, y in [1, 2) and every thousandth −1, on a scale whose transform is a
    ///   logarithm that counts the values it takes, over [1, 100]; the default hover, and the mode XY. Then every y −1 on
    ///   Scale.Log. 640 × 360.
    ///
    /// Steps:
    /// - Move to y = 50 in the middle; move onto y = 1.5 there. With every y −1, move to the middle.
    ///
    /// Expected:
    /// - Above the data no hit, and fewer than 500 values taken; the window of the radius holds over 5,000 rows. On the data one
    ///   hit. With no value that maps, none.
    /// </remarks>
    [Theory]
    [InlineData(null)]
    [InlineData(HitMode.XY)]
    public void ValuesThatDoNotMap_DoNotOpenTheRowsAboveThem(HitMode? mode)
    {
        const int Rows = 200_000;
        var random = new Random(8);
        using var x = Column.Wrap(Enumerable.Range(0, Rows).Select(i => (double)i).ToArray());
        using var y = Column.Wrap(Enumerable.Range(0, Rows).Select(i => i % 1000 == 500 ? -1 : 1 + random.NextDouble()).ToArray());
        using var none = Column.Wrap(Enumerable.Repeat(-1.0, Rows).ToArray());
        var table = DataTable.Create().Add("x", x).Add("y", y).Add("none", none).Add("g", Categories(new int[Rows], "g", 1)).Build();
        var counting = new CountingLog();
        var scale = Scale.Transform(counting).WithDomain(1, 100);
        using var hover = new Hovering(
            Spec(table, Layer("line", table.Col<double>("x"), table.Col<double>("y"), table.Cat("g").ToColumnRef(), null)) with
            {
                ScaleY = scale,
            }
        );
        hover.Tool.Mode = mode;
        var (above, on) = (hover.PixelOf(Rows / 2, Math.Log10(50)), hover.PixelOf(Rows / 2, Math.Log10(1.5)));
        counting.Values = 0;
        hover.MoveTo(above);
        Assert.Equal(0, hover.Engine.Hover.Length);
        Assert.InRange(counting.Values, 1, 499);
        hover.MoveTo(on);
        Assert.Equal(1, hover.Engine.Hover.Length);

        using var empty = new Hovering(
            Spec(table, Layer("line", table.Col<double>("x"), table.Col<double>("none"), table.Cat("g").ToColumnRef(), null)) with
            {
                ScaleY = Scale.Log().WithDomain(1, 100),
            }
        );
        empty.Tool.Mode = mode;
        empty.MoveTo(on);
        Assert.Equal(0, empty.Engine.Hover.Length);
    }

    /// <summary>Of two ends as near the pointer the earlier row answers (design §6.5).</summary>
    /// <remarks>
    /// Preconditions:
    /// - A line of two rows, (2, 20) and (6, 20), in one group; x in [0, 8], y in [0, 40], with no guides, on 640 × 360: the ends
    ///   lie at whole pixels, 160 and 480.
    ///
    /// Steps:
    /// - Move to their middle, then a pixel to each side.
    ///
    /// Expected:
    /// - Row 0 in the middle and a pixel before it, row 1 a pixel after it.
    /// </remarks>
    [Fact]
    public void Default_OfEndsAsNear_AnswersTheEarlierRow()
    {
        using var x = Column.Wrap(new double[] { 2, 6 });
        using var y = Column.Wrap(new double[] { 20, 20 });
        var table = DataTable.Create().Add("x", x).Add("y", y).Add("g", Categories(new int[2], "g", 1)).Build();
        var layer = Layer("line", table.Col<double>("x"), table.Col<double>("y"), table.Cat("g").ToColumnRef(), null);
        using var hover = new Hovering(Spec(table, layer) with { ScaleX = Scale.Linear().WithDomain(0, 8), Theme = TestPlans.Bare });
        Assert.Equal((160, 480), (hover.PixelOf(2, 20).X, hover.PixelOf(6, 20).X));
        foreach (var (at, row) in new[] { (320, 0), (319, 0), (321, 1) })
        {
            hover.MoveTo(new Vector2(at, hover.PixelOf(2, 20).Y));
            Assert.Equal(row, Assert.Single(hover.Engine.Hover.ToArray()).Row);
        }
    }

    /// <summary>The nearest line of a series whose pyramid is still being built is marked provisional (Issue #337 Decision 5).</summary>
    /// <remarks>
    /// Preconditions:
    /// - A pool of 1 thread (`testing.mdc`) whose worker takes no frame job; a line of one group over a Y of two chunks whose
    ///   chunk 1 is held on the worker; the domains given, so that the pyramid's build is the first to read the Y, after the
    ///   rows of the group are found; the default hover with a radius as large as the panel.
    ///
    /// Steps:
    /// - Draw, wait for the worker to reach chunk 1, and draw again; move to the panel's middle. Release the chunk; draw until the frame is not provisional; move again.
    ///
    /// Expected:
    /// - One hit each time, the first provisional and the second not.
    /// </remarks>
    [Fact]
    public void Default_OverABuildingPyramid_IsProvisional()
    {
        const int Rows = 2 * Column.ChunkLength;
        using var pool = new PlotWorkerPool(1) { WorkersTakeJobs = false };
        using var y = TestStorage<float>.MakeColumn([.. Enumerable.Range(0, Rows).Select(i => MathF.Sin(i * 0.001f))], out var storage);
        storage.Hold(1);
        try
        {
            var table = DataTable.Create().Add("x", Column.Uniform(0, 1, Rows)).Add("y", y).Add("g", Categories(new int[Rows], "g", 1)).Build();
            using var engine = new PlotEngine(new NullBackend(), 640, 360, 1, pool);
            var tool = (HoverTool)engine.Bindings.Single(b => b.Tool is HoverTool).Tool!;
            tool.Radius = 400;
            engine.SetPlot(
                Spec(table, Layer("line", table.Col<double>("x"), table.Col<float>("y"), table.Cat("g").ToColumnRef(), null)) with
                {
                    ScaleX = Scale.Linear().WithDomain(0, Rows - 1),
                    ScaleY = Scale.Linear().WithDomain(-1, 1),
                }
            );
            engine.RenderFrame();
            storage.WaitForWorker(1);
            engine.RenderFrame();
            Assert.True(engine.IsProvisional);
            Assert.True(HitAt(new Vector2(320, 180)).Provisional);
            storage.Release(1);
            Eventually.True(
                () =>
                {
                    engine.RenderFrame();
                    return !engine.IsProvisional;
                },
                "a frame that is not provisional"
            );
            Assert.False(HitAt(new Vector2(321, 180)).Provisional);

            SeriesHit HitAt(Vector2 at)
            {
                _ = engine.OnPointer(
                    new PointerEvent(PointerEventKind.Move, at, PointerButtons.None, PointerButtons.None, ModifierKeys.None, PointerKind.Mouse, 0)
                );
                return Assert.Single(engine.Hover.ToArray());
            }
        }
        finally
        {
            storage.Release(1);
        }
    }

    /// <summary>Of two series at the same distance the default hover answers for the later one, which is drawn over the other.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Four groups of 10 rows at the same x; the y of groups 1 and 2 is 20, of groups 0 and 3 it is 10 and 30.
    ///
    /// Steps:
    /// - Move onto the point at (4, 20), then 2 pixels below it.
    ///
    /// Expected:
    /// - One hit each time, of series 2.
    /// </remarks>
    [Fact]
    public void Default_OfEqualDistances_AnswersTheSeriesDrawnOver()
    {
        using var data = new Levels([10, 20, 20, 30]);
        using var hover = new Hovering(Spec(data.Table, data.Layer("line", group: "g")));
        var at = hover.PixelOf(4, 20);
        hover.MoveTo(at);
        Assert.Equal(2, Assert.Single(hover.Engine.Hover.ToArray()).Series);
        hover.MoveTo(at + new Vector2(0, 2));
        Assert.Equal(2, Assert.Single(hover.Engine.Hover.ToArray()).Series);
    }

    /// <summary>
    /// Layers without a Group keep the hover of <see cref="HitMode.X"/> beside one with a Group, each layer with a Group has
    /// a nearest series of its own, and a mode the application set holds for every layer (Issue #840 Decision 16).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Layers over three series of 10 rows at y = 10, 20, and 30, y in [0, 40]: P, one line of the first series; C, a line
    ///   split by ColorBy; G, a line split by Group; S, a step split by Group. 640 × 360, the radius the default 8 DIPs.
    ///
    /// Steps:
    /// - Move onto the point at (4, 30), of the third series; then between the series, at y = 35. The cases: the layers, the
    ///   mode set on the tool, and the numbers of hits a layer expected at the two pixels; 20 P put more hits before the
    ///   Group's than the engine's buffer first holds.
    ///
    /// Expected:
    /// - As many hits of each layer as the case says, in the order of the layers. With no mode the hit of G and of S at
    ///   (4, 30) is the third series'; P's and C's hits are those of the hit test with X.
    /// </remarks>
    [Theory]
    [InlineData("P", null, "1", "1")]
    [InlineData("C", null, "3", "3")]
    [InlineData("G", null, "1", "0")]
    [InlineData("S", null, "1", "0")]
    [InlineData("PGC", null, "113", "103")]
    [InlineData("GP", null, "11", "01")]
    [InlineData("GS", null, "11", "00")]
    [InlineData("PPPPPPPPPPPPPPPPPPPPGC", null, "1111111111111111111113", "1111111111111111111103")]
    [InlineData("PGC", HitMode.X, "133", "133")]
    [InlineData("PGC", HitMode.XY, "011", "000")]
    public void Mode_OfEachLayer(string layers, HitMode? mode, string on, string between)
    {
        using var data = new Levels([10, 20, 30]);
        using var hover = new Hovering(
            Spec(
                data.Table,
                [
                    .. layers.Select(layer =>
                        layer switch
                        {
                            'P' => data.Layer("line", alone: true),
                            'C' => data.Layer("line", color: "k"),
                            'G' => data.Layer("line", group: "g"),
                            _ => data.Layer("step", group: "g"),
                        }
                    ),
                ]
            )
        );
        hover.Tool.Mode = mode;
        foreach (var (y, expected) in new[] { (30.0, on), (35.0, between) })
        {
            var at = hover.PixelOf(4, y);
            hover.MoveTo(at);
            var hits = hover.Engine.Hover.ToArray();
            Assert.Equal(expected, string.Concat(layers.Select((_, i) => hits.Count(h => h.Layer == i))));
            Assert.Equal(hits.Select(h => h.Layer).Order(), hits.Select(h => h.Layer));
            if (mode is null)
            {
                var all = new SeriesHit[128];
                var x = all[..hover.Engine.HitTest(at, 0, HitMode.X, all)];
                Assert.Equal(x.Where(h => layers[h.Layer] is 'P' or 'C'), hits.Where(h => layers[h.Layer] is 'P' or 'C'));
                Assert.All(hits.Where(h => layers[h.Layer] is 'G' or 'S'), h => Assert.Equal((2, 4.0, 30.0), (h.Series, h.X, h.Y)));
            }
        }
    }

    /// <summary>
    /// The segment between the two halves a long run of rows is searched in is found too (Issue #840 Decision 17).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - One group of 200 rows within 6 pixels along: the first 100 at y = 2, the last 100 at y = 38, 640 × 360, y in [0, 40]. The
    ///   search splits runs of more than 64 rows in the middle, here at the jump.
    ///
    /// Steps:
    /// - Move onto the middle of the jump, at y = 19.
    ///
    /// Expected:
    /// - One hit, at a distance under a pixel, of row 99, the jump's lower end.
    /// </remarks>
    [Fact]
    public void Default_OnTheOnlySegmentBetweenTwoHalves_Answers()
    {
        using var x = Column.Wrap(Enumerable.Range(0, 200).Select(i => 4.5 + (i * 0.0005)).ToArray());
        using var y = Column.Wrap(Enumerable.Range(0, 200).Select(i => i < 100 ? 2.0 : 38).ToArray());
        var table = DataTable.Create().Add("x", x).Add("y", y).Add("g", Categories(new int[200], "g", 1)).Build();
        var layer = Layer("line", table.Col<double>("x"), table.Col<double>("y"), table.Cat("g").ToColumnRef(), null);
        using var hover = new Hovering(Spec(table, layer) with { ScaleX = Scale.Linear().WithDomain(0, 9) });
        hover.MoveTo(hover.PixelOf(4.55, 19));
        var hit = Assert.Single(hover.Engine.Hover.ToArray());
        Assert.Equal(99, hit.Row);
        Assert.InRange(hit.Distance, 0, 1);
    }

    /// <summary>
    /// Between two far points of a line the default hover answers, and neither a mode the application set nor the hit test
    /// does: they measure to the points (Issue #840 Decision 17).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Three groups of 10 rows at y = 10, 20, and 30, about 60 pixels apart; a line of it.
    ///
    /// Steps:
    /// - Move to (4.4, 20), on the second line, in the default mode, then in XY; ask the engine's hit test in XY there.
    ///
    /// Expected:
    /// - Default: one hit at a distance of 0, of series 1, with the row at x 4. XY and the hit test: none.
    /// </remarks>
    [Fact]
    public void Default_BetweenPoints_AnswersAndASetModeDoesNot()
    {
        using var data = new Levels([10, 20, 30]);
        using var hover = new Hovering(Spec(data.Table, data.Layer("line", group: "g")));
        var at = hover.PixelOf(4.4, 20);
        hover.MoveTo(at);
        var hit = Assert.Single(hover.Engine.Hover.ToArray());
        Assert.Equal((1, 14L, 4.0, 20.0), (hit.Series, hit.Row, hit.X, hit.Y));
        Assert.Equal(0, hit.Distance, 0.01f);
        hover.Tool.Mode = HitMode.XY;
        hover.MoveTo(at);
        Assert.Equal(0, hover.Engine.Hover.Length);
        Assert.Equal(0, hover.Engine.HitTest(at, 8, HitMode.XY, new SeriesHit[4]));
    }

    /// <summary>
    /// The tooltip adds the names of the categories a line's or a step's series was split by to the layer's name: the color's,
    /// then the group's (Issue #840 Decisions 15 and 18).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Three series of 10 rows at y = 10, 20, and 30: groups "s0", "s1", and "s2"; colors "blue", "green", and
    ///   "red", numbered 2, 1, and 0, so that a color's number is no group's.
    ///
    /// Steps:
    /// - Move onto the point at (4, y) and draw. The cases: a line and a step, with a label or without, split by nothing, by
    ///   Group, by ColorBy, and by both; the same column for both; the default mode,
    ///   and X, which lists every series.
    ///
    /// Expected:
    /// - The one text over the plot is the case's.
    /// </remarks>
    [Theory]
    [InlineData("line", "load", null, null, 10, "load: 4, 10")]
    [InlineData("line", null, "g", null, 10, "line (s0): 4, 10")]
    [InlineData("line", "load", "g", null, 20, "load (s1): 4, 20")]
    [InlineData("step", null, "g", null, 20, "step (s1): 4, 20")]
    [InlineData("step", "load", "g", "k", 20, "load (green, s1): 4, 20")]
    [InlineData("line", null, "g", "k", 10, "line (blue, s0): 4, 10")]
    [InlineData("line", null, "k", "k", 30, "line (red, red): 4, 30")]
    [InlineData("line", null, "g", null, 30, "line (s2): 4, 30")]
    [InlineData("line", null, null, "k", 10, "line (red): 4, 30\nline (green): 4, 20\nline (blue): 4, 10")]
    [InlineData("step", "load", null, "k", 10, "load (red): 4, 30\nload (green): 4, 20\nload (blue): 4, 10")]
    [InlineData("X line", null, "g", null, 10, "line (s0): 4, 10\nline (s1): 4, 20\nline (s2): 4, 30")]
    public void Tooltip_NamesTheCategoriesOfALine(string geom, string? label, string? group, string? color, double y, string expected)
    {
        using var data = new Levels([10, 20, 30], ["s0", "s1", "s2"], ["blue", "green", "red"]);
        using var hover = new Hovering(Spec(data.Table, data.Layer(geom[^4..], group, color) with { Label = label }));
        hover.Tool.Mode = geom[0] == 'X' ? HitMode.X : null;
        Assert.Equal(expected, hover.TooltipAt(hover.PixelOf(4, y)));
    }

    /// <summary>
    /// The tooltip names the color category of every geom's series, whatever the numbers its series take: two a category for a
    /// band, an error bar, and a stack; a layer that no category splits names none (Issue #840 Decision 18).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Three series of 10 rows, x = 0 to 9, over y = 10, 20, and 30, or −10, 20, and 30; colors "blue", "green", and "red",
    ///   numbered 2, 1, and 0. Domain of y [−20, 80].
    ///
    /// Steps:
    /// - Move onto x = 4, y = 20 in HitMode.X and draw. The cases are the geoms, split by ColorBy or FillBy; a stack over a
    ///   numeric and a categorical x, the first series below 0 or not; a mean of each x; points colored by a number.
    ///
    /// Expected:
    /// - The lines of the text are the case's, in any order: those of a stack hold the sums from the last category up.
    /// </remarks>
    [Theory]
    [InlineData("point", 10, "point (red): 4, 30|point (green): 4, 20|point (blue): 4, 10")]
    [InlineData("point by number", 10, "point: 4, 10")]
    [InlineData("area", 10, "area (red): 4, 30|area (green): 4, 20|area (blue): 4, 10")]
    [InlineData("area stack", 10, "area (red): 4, 60|area (green): 4, 30|area (blue): 4, 10")]
    [InlineData("area stack", -10, "area (red): 4, 50|area (green): 4, 20|area (blue): 4, -10")]
    [InlineData("bar", 10, "bar (red): 4, 30|bar (green): 4, 20|bar (blue): 4, 10")]
    [InlineData("bar fill", 10, "bar (red): 4, 30|bar (green): 4, 20|bar (blue): 4, 10")]
    [InlineData("bar stack", -10, "bar (red): 4, 50|bar (green): 4, 20|bar (blue): 4, -10")]
    [InlineData("bar category", 10, "bar (red): c4, 30|bar (green): c4, 20|bar (blue): c4, 10")]
    [InlineData("bar stack category", -10, "bar (red): c4, 50|bar (green): c4, 20|bar (blue): c4, -10")]
    [InlineData("band", 10, "band (red): 4, 30|band (red): 4, 32|band (green): 4, 20|band (green): 4, 22|band (blue): 4, 10|band (blue): 4, 12")]
    [InlineData(
        "error",
        10,
        "error bar (red): 4, 30|error bar (red): 4, 32|error bar (green): 4, 20|error bar (green): 4, 22|error bar (blue): 4, 10|error bar (blue): 4, 12"
    )]
    public void Tooltip_NamesTheColorsOfEveryGeom(string geom, double first, string expected)
    {
        string[] colors = ["red", "green", "blue"];
        const int N = 30;
        double[] levels = [first, 20, 30];
        using var x = Column.Wrap(Enumerable.Range(0, N).Select(i => (double)(i % 10)).ToArray());
        using var y = Column.Wrap(Enumerable.Range(0, N).Select(i => levels[i / 10]).ToArray());
        using var top = Column.Wrap(Enumerable.Range(0, N).Select(i => levels[i / 10] + 2).ToArray());
        var table = DataTable
            .Create()
            .Add("x", x)
            .Add("y", y)
            .Add("top", top)
            .Add("c", Categories([.. Enumerable.Range(0, N).Select(i => i % 10)], "c", 10))
            .Add("k", Column.Categorical([.. Enumerable.Range(0, N).Select(i => (string?)colors[2 - (i / 10)])], colors))
            .Build();
        var (cx, cy, k) = (table.Col<double>("x"), table.Col<double>("y"), table.Cat("k").ToColumnRef());
        PositionSpec position = geom.Contains("stack", StringComparison.Ordinal) ? Position.Stack : Position.Identity;
        var category = geom.EndsWith("category", StringComparison.Ordinal);
        LayerSpec layer = geom.Split(' ')[0] switch
        {
            "point" => new PointLayerSpec
            {
                X = cx,
                Y = cy,
                ColorBy = geom == "point" ? k : cy,
            },
            "area" => new AreaLayerSpec
            {
                X = cx,
                Y = cy,
                ColorBy = k,
                Position = position,
            },
            "band" => new BandLayerSpec
            {
                X = cx,
                YMin = cy,
                YMax = table.Col<double>("top"),
                ColorBy = k,
            },
            "error" => new ErrorBarLayerSpec
            {
                X = cx,
                YMin = cy,
                YMax = table.Col<double>("top"),
                ColorBy = k,
            },
            _ => new BarLayerSpec
            {
                X = category ? table.Cat("c").ToColumnRef() : cx,
                Y = cy,
                ColorBy = geom == "bar fill" ? null : k,
                FillBy = geom == "bar fill" ? k : null,
                Position = position,
            },
        };
        using var hover = new Hovering(
            Spec(table, layer) with
            {
                ScaleX = category ? Scale.Band() : Scale.Linear(),
                ScaleY = Scale.Linear().WithDomain(-20, 80),
            }
        );
        hover.Tool.Mode = HitMode.X;
        var guide = hover.Engine.Plan!.Guides.PanelAt(0);
        var at = category
            ? new Vector2(guide.Left + (guide.Width * 0.45f), hover.PixelOf(0, 20).Y)
            : hover.PixelOf(4, geom == "point by number" ? first : 20);
        Assert.Equal(expected.Split('|').Order(StringComparer.Ordinal), hover.TooltipAt(at).Split('\n').Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The points of a layer on the index path are named by their color category, also when their shape splits them too; points
    /// split by their shape alone are not named (Issue #840 Decision 18).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,073 seeded points, one more than the CPU path draws; colors "k0" to "k2" and shapes "s0" and "s1", mixed. The
    ///   layer draws points, in XY with a radius of 60 DIPs.
    ///
    /// Steps:
    /// - Move to the panel's middle and draw. The cases: split by the color, by the shape, and by both.
    ///
    /// Expected:
    /// - 3, 2, and 6 hits, each of a series of its own, and as many lines, in the hits' order. A line names the color category
    ///   that the hit's row holds in the table, or, split by the shape alone, none.
    /// </remarks>
    [Theory]
    [InlineData(true, false, 3)]
    [InlineData(false, true, 2)]
    [InlineData(true, true, 6)]
    public void Tooltip_NamesTheColorsOfIndexedPoints(bool colored, bool shaped, int series)
    {
        const int N = LayerPlan.MaxElements + 1;
        var random = new Random(18);
        var color = Enumerable.Range(0, N).Select(_ => random.Next(3)).ToArray();
        using var x = Column.Wrap(color.Select(_ => random.NextDouble()).ToArray());
        using var y = Column.Wrap(color.Select(_ => random.NextDouble() * 40).ToArray());
        var table = DataTable
            .Create()
            .Add("x", x)
            .Add("y", y)
            .Add("k", Categories(color, "k", 3))
            .Add("s", Categories([.. color.Select(_ => random.Next(2))], "s", 2))
            .Build();
        var layer = new PointLayerSpec
        {
            X = table.Col<double>("x"),
            Y = table.Col<double>("y"),
            ColorBy = colored ? table.Cat("k").ToColumnRef() : null,
            ShapeBy = shaped ? table.Cat("s").ToColumnRef() : null,
            Draw = PointDraw.Points,
        };
        using var hover = new Hovering(Spec(table, layer));
        (hover.Tool.Mode, hover.Tool.Radius) = (HitMode.XY, 60);
        var guide = hover.Engine.Plan!.Guides.PanelAt(0);
        var lines = hover.TooltipAt(new Vector2(guide.Left + (guide.Width / 2f), guide.Top + (guide.Height / 2f))).Split('\n');
        var hits = hover.Engine.Hover.ToArray();
        Assert.Equal(series, hits.Select(h => h.Series).Distinct().Count());
        Assert.Equal(series, lines.Length);
        foreach (var (hit, line) in hits.Zip(lines))
        {
            Assert.StartsWith(colored ? $"point (k{color[hit.Row]}): " : "point: ", line, StringComparison.Ordinal);
        }
    }

    /// <summary>The lines of a stat split by ColorBy are named too, from the stat's derived table (Issue #840 Decision 15).</summary>
    /// <remarks>
    /// Preconditions:
    /// - Three series of 10 rows at y = 10, 20, and 30, colored "blue", "green", and "red", numbered 2, 1, and 0; a moving
    ///   average of each, 10 points from 0 to 9.
    ///
    /// Steps:
    /// - Move onto the point at (4, 10) and draw.
    ///
    /// Expected:
    /// - Three lines, "line of ... (red)", "(green)", and "(blue)", with y 30, 20, and 10.
    /// </remarks>
    [Fact]
    public void Tooltip_NamesTheColorsOfAStatsLines()
    {
        using var data = new Levels([10, 20, 30], ["s0", "s1", "s2"], ["blue", "green", "red"]);
        var spec = Plot.Create(data.Table)
            .Smooth(data.Table.Col<double>("x"), data.Table.Col<double>("y"), 2, 10, l => l.ColorBy(data.Table.Cat("k")))
            .ScaleY(Scale.Linear().WithDomain(0, 40))
            .Build();
        using var hover = new Hovering(spec);
        var lines = hover.TooltipAt(hover.PixelOf(4, 10)).Split('\n');
        Assert.Equal(3, lines.Length);
        foreach (var (line, name, value) in lines.Zip(["red", "green", "blue"], ["30", "20", "10"]))
        {
            Assert.StartsWith("line of ", line, StringComparison.Ordinal);
            Assert.Contains($" ({name}): ", line, StringComparison.Ordinal);
            Assert.EndsWith($", {value}", line, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A facet's panel hovers its own nearest series: named by its group, with the row of the plot's table (Issue #840
    /// Decisions 15 and 16).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Six series of 10 rows, the rows mixed, at y = 5, 10, ... 30; groups "s0" to "s5"; two panels by the parity of the
    ///   group.
    ///
    /// Steps:
    /// - In each panel move onto the points at x = 4 of its three groups, and draw.
    ///
    /// Expected:
    /// - Each time one hit, in the panel, of the group, whose row in the table holds x 4 and the group; the tooltip names the
    ///   group.
    /// </remarks>
    [Fact]
    public void Facet_NamesTheSeriesOfItsPanel()
    {
        const int Rows = 10;
        var n = 6 * Rows;
        using var x = Column.Wrap(Enumerable.Range(0, n).Select(i => (double)(i / 6)).ToArray());
        using var y = Column.Wrap(Enumerable.Range(0, n).Select(i => 5.0 * ((i % 6) + 1)).ToArray());
        var table = DataTable
            .Create()
            .Add("x", x)
            .Add("y", y)
            .Add("g", Categories([.. Enumerable.Range(0, n).Select(i => i % 6)], "s", 6))
            .Add("f", Categories([.. Enumerable.Range(0, n).Select(i => i % 2)], "f", 2))
            .Build();
        var spec = Plot.Create(table)
            .Line(table.Col<double>("x"), table.Col<double>("y"), l => l.Group(table.Cat("g")))
            .FacetWrap(table.Cat("f"))
            .ScaleY(Scale.Linear().WithDomain(0, 40))
            .Build();
        using var hover = new Hovering(spec);
        for (var group = 0; group < 6; group++)
        {
            var at = hover.PixelOf(4, 5 * (group + 1), new PanelId(0, group % 2));
            var text = hover.TooltipAt(at);
            var hit = Assert.Single(hover.Engine.Hover.ToArray());
            Assert.Equal((group % 2, group, (4L * 6) + group), (hit.Panel, hit.Series, hit.Row));
            Assert.Equal(string.Create(CultureInfo.InvariantCulture, $"line (s{group}): 4, {5 * (group + 1)}"), text);
        }
    }

    /// <summary>
    /// The default hover answers over categories of x too, from the points the line drew, and marks the hit in the series'
    /// color (design §6.3 "カテゴリの x の line・step").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Three groups of 5 rows, one a category of x "c0" to "c4", at y = 10, 20, and 30.
    ///
    /// Steps:
    /// - Move 3 pixels below the point of group 1 at "c2", and draw.
    ///
    /// Expected:
    /// - One hit, of series 1; the tooltip "line (s1): c2, 20"; two discs, a ring and its marker, at the point.
    /// </remarks>
    [Fact]
    public void CategoricalX_NamesTheNearestSeries()
    {
        using var y = Column.Wrap(Enumerable.Range(0, 15).Select(i => 10.0 * ((i / 5) + 1)).ToArray());
        var table = DataTable
            .Create()
            .Add("c", Categories([.. Enumerable.Range(0, 15).Select(i => i % 5)], "c", 5))
            .Add("y", y)
            .Add("g", Categories([.. Enumerable.Range(0, 15).Select(i => i / 5)], "s", 3))
            .Build();
        var layer = Layer("line", table.Cat("c").ToColumnRef(), table.Col<double>("y"), table.Cat("g").ToColumnRef(), null);
        using var hover = new Hovering(Spec(table, layer) with { ScaleX = Scale.Band() });
        var guide = hover.Engine.Plan!.Guides.PanelAt(0);

        // The third of five equal bands lies about the panel's middle, and y = 20 is the middle of [0, 40].
        var point = new Vector2(guide.Left + (guide.Width / 2f), guide.Top + (guide.Height / 2f));
        Assert.Equal("line (s1): c2, 20", hover.TooltipAt(point + new Vector2(0, 3)));
        Assert.Equal(1, Assert.Single(hover.Engine.Hover.ToArray()).Series);
        var discs = hover.Backend.LastList!.SectorCalls.ToArray();
        Assert.Equal(2, discs.Length);
        Assert.InRange(Vector2.Distance(discs[1].Center, point), 0, 1);
    }

    /// <summary>
    /// Over categories of x the default hover measures to the line drawn between the bands' middles too, and not across a
    /// missing value (Issue #840 Decision 17).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Four groups of 8 rows, one a category of x, a seeded y in [0, 40]; the third y of group 0 NaN. A line, and a step of
    ///   each mode. The radius the default 8 DIPs.
    ///
    /// Steps:
    /// - Move to 100 seeded pixels, and to the middle between the points the NaN lies between.
    ///
    /// Expected:
    /// - One hit where a loop over the pieces between neighboring categories finds one nearer than 8 pixels, of the row of its
    ///   nearer end, at that distance, the later series' of two as near; none elsewhere. Both occur.
    /// </remarks>
    [Theory]
    [InlineData(null)]
    [InlineData(StepMode.After)]
    [InlineData(StepMode.Before)]
    [InlineData(StepMode.Middle)]
    public void CategoricalX_AnswersTheNearestLine(StepMode? mode)
    {
        const int Rows = 8;
        const int N = 4 * Rows;
        var random = new Random(840);
        var ys = Enumerable.Range(0, N).Select(i => i == 2 ? double.NaN : random.NextDouble() * 40).ToArray();
        using var y = Column.Wrap(ys);
        var table = DataTable
            .Create()
            .Add("c", Categories([.. Enumerable.Range(0, N).Select(i => i % Rows)], "c", Rows))
            .Add("y", y)
            .Add("g", Categories([.. Enumerable.Range(0, N).Select(i => i / Rows)], "s", 4))
            .Build();
        var layer = Layer(mode is null ? "line" : "step", table.Cat("c").ToColumnRef(), table.Col<double>("y"), table.Cat("g").ToColumnRef(), null);
        layer = layer is StepLayerSpec step ? step with { Mode = mode!.Value } : layer;
        using var hover = new Hovering(Spec(table, layer) with { ScaleX = Scale.Band() });
        var guide = hover.Engine.Plan!.Guides.PanelAt(0);
        var pixels = ys.Select((v, i) => new Vector2(guide.Left + (((i % Rows) + 0.5f) * guide.Width / Rows), hover.PixelOf(0, v).Y)).ToArray();
        var (none, one) = (0, 0);
        for (var k = 0; k <= 100; k++)
        {
            var at =
                k == 100
                    ? (pixels[1] + pixels[3]) / 2
                    : new Vector2(guide.Left + (random.NextSingle() * guide.Width), guide.Top + (random.NextSingle() * guide.Height));
            hover.MoveTo(at);
            var pieces = Enumerable.Range(0, N - 1).Where(i => i % Rows != Rows - 1 && !double.IsNaN(ys[i] + ys[i + 1])).ToArray();
            var distances = pieces.Select(i => Distance(Corners(pixels[i], pixels[i + 1]), at)).ToArray();
            var distance = distances.Min();
            if (distance >= 8)
            {
                Assert.Equal(0, hover.Engine.Hover.Length);
                none++;
                continue;
            }

            // The risers of two series may lie over each other: the later series is drawn over.
            var least = pieces.Where((_, i) => distances[i] <= distance + 0.001f).ToArray();
            var near = least.First(i => i / Rows == least[^1] / Rows);
            var hit = Assert.Single(hover.Engine.Hover.ToArray());
            var row = Vector2.Distance(pixels[near + 1], at) < Vector2.Distance(pixels[near], at) ? near + 1 : near;
            Assert.Equal((row, row / Rows, ys[row]), ((int)hit.Row, hit.Series, hit.Y));
            Assert.Equal(distance, hit.Distance, 0.01f);
            one++;
        }

        Assert.True(none > 0 && one > 0, $"none {none}, one {one}");

        Vector2[] Corners(Vector2 from, Vector2 to) =>
            mode switch
            {
                StepMode.After => [from, new(to.X, from.Y), to],
                StepMode.Before => [from, new(from.X, to.Y), to],
                StepMode.Middle => [from, new((from.X + to.X) / 2, from.Y), new((from.X + to.X) / 2, to.Y), to],
                _ => [from, to],
            };
    }

    /// <summary>
    /// On a panel linked by its cursor the default hover marks no series of a layer with a Group, and the others as before; a
    /// mode the application set marks every series.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A figure of two plots, each a line of one series and a line of three series split by Group; linked with Cursor.
    ///
    /// Steps:
    /// - Move onto the point at (4, 30) of the first plot and draw, in the default mode; then in X.
    ///
    /// Expected:
    /// - Default: 3 markers of two discs each: the line's and the nearest series' on the first plot, the line's alone on the
    ///   second. X: 4 on each plot.
    /// </remarks>
    [Fact]
    public void Link_MarksNoSeriesOfAGroupOnItsMembers()
    {
        using var data = new Levels([10, 20, 30]);
        var plot = Spec(data.Table, data.Layer("line", alone: true), data.Layer("line", group: "g"));
        using var hover = new Hovering(plot);
        hover.Engine.SetFigure(Figure.HConcat([plot, plot]));
        hover.Engine.RenderFrame();
        var link = new LinkGroup(LinkKinds.Cursor);
        _ = link.Add(Panel);
        _ = link.Add(new PanelId(1, 0));
        hover.Engine.Links.Add(link);
        var at = hover.PixelOf(4, 30);
        var second = hover.PixelOf(0, 30, new PanelId(1, 0)).X;

        _ = hover.TooltipAt(at);
        Assert.Equal((2, 1), Markers());
        hover.Tool.Mode = HitMode.X;
        _ = hover.TooltipAt(at);
        Assert.Equal((4, 4), Markers());

        (int First, int Second) Markers()
        {
            var discs = hover.Backend.LastList!.SectorCalls.ToArray();
            return (discs.Count(d => d.Center.X < second) / 2, discs.Count(d => d.Center.X >= second) / 2);
        }
    }

    /// <summary>
    /// Warm frames of the mouse over 3,000 groups allocate nothing and hold one hit, not one a group (invariant 3, Issue #840
    /// Decision 16).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line of 3,000 groups of 4 rows, mixed, so that the layer gathers them, in 3 colors; y seeded in [0, 40]; the
    ///   default hover with a radius of 100 DIPs, which reaches a series from any pixel of the round.
    ///
    /// Steps:
    /// - Move over 8 pixels of the panel in turn and draw after each, 5 rounds to warm; then 5 rounds counted.
    ///
    /// Expected:
    /// - 0 bytes, and one hit after each move.
    /// </remarks>
    [Fact]
    public void ThreeThousandGroups_HoldOneHitAndAllocateNothing()
    {
        const int Groups = 3000;
        const int N = Groups * 4;
        var random = new Random(3);
        using var x = Column.Wrap(Enumerable.Range(0, N).Select(i => (double)(i / Groups)).ToArray());
        using var y = Column.Wrap(Enumerable.Range(0, N).Select(_ => random.NextDouble() * 40).ToArray());
        var table = DataTable
            .Create()
            .Add("x", x)
            .Add("y", y)
            .Add("g", Categories([.. Enumerable.Range(0, N).Select(i => i % Groups)], "s", Groups))
            .Add("k", Categories([.. Enumerable.Range(0, N).Select(i => i % 3)], "k", 3))
            .Build();
        var layer = Layer("line", table.Col<double>("x"), table.Col<double>("y"), table.Cat("g").ToColumnRef(), table.Cat("k").ToColumnRef());
        using var hover = new Hovering(Spec(table, layer));
        hover.Tool.Radius = 100;
        var engine = hover.Engine;
        var guide = engine.Plan!.Guides.PanelAt(0);
        var (moves, single) = (0, 0);
        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var i = 0; i < 40; i++)
            {
                hover.MoveTo(new Vector2(guide.Left + 40 + ((i % 8) * 37), guide.Top + 30 + ((i % 8) * 11)));
                engine.RenderFrame();
                (moves, single) = (moves + 1, single + (engine.Hover.Length == 1 ? 1 : 0));
            }
        });
        Assert.True(moves >= 80);
        Assert.Equal(moves, single);
    }

    /// <summary>Returns the distance from a point to a polyline, by the angles at each segment's ends.</summary>
    private static float Distance(ReadOnlySpan<Vector2> corners, Vector2 at)
    {
        var least = Vector2.Distance(corners[0], at);
        for (var i = 1; i < corners.Length; i++)
        {
            var (a, b) = (corners[i - 1], corners[i]);
            var side = Vector2.Normalize(b - a);
            var between = a != b && Vector2.Dot(at - a, side) > 0 && Vector2.Dot(at - b, side) < 0;
            var height = between ? MathF.Abs((side.X * (at.Y - a.Y)) - (side.Y * (at.X - a.X))) : Vector2.Distance(b, at);
            least = MathF.Min(least, height);
        }

        return least;
    }

    private static CategoricalColumn Categories(int[] codes, string prefix, int count)
    {
        var names = Enumerable.Range(0, count).Select(i => prefix + i.ToString(CultureInfo.InvariantCulture)).ToArray();
        return Column.Categorical([.. codes.Select(c => (string?)names[c])], names);
    }

    private static LayerSpec Layer(string geom, ColumnRef x, ColumnRef y, ColumnRef? group, ColumnRef? color) =>
        geom switch
        {
            "line" => new LineLayerSpec
            {
                X = x,
                Y = y,
                Group = group,
                ColorBy = color,
            },
            "step" => new StepLayerSpec
            {
                X = x,
                Y = y,
                Group = group,
                ColorBy = color,
            },
            _ => new AreaLayerSpec
            {
                X = x,
                Y = y,
                ColorBy = color,
                Position = Position.Identity,
            },
        };

    private static PlotSpec Spec(DataTable table, params LayerSpec[] layers) =>
        new()
        {
            Data = table,
            Layers = layers,
            ScaleX = Scale.Linear(),
            ScaleY = Scale.Linear().WithDomain(0, 40),
        };

    /// <summary>
    /// Series of 10 rows, x = 0 to 9, each at a y of its own, their rows in runs: the group "g" in the series' order, and the
    /// color "k" in the reverse one.
    /// </summary>
    private sealed class Levels : IDisposable
    {
        private const int Rows = 10;
        private readonly Column<double> _x;
        private readonly Column<double> _y;
        private readonly Column<double> _first;

        public Levels(double[] levels, string[]? groups = null, string[]? colors = null)
        {
            groups ??= [.. levels.Select((_, i) => $"s{i}")];
            colors ??= [.. levels.Select((_, i) => $"k{i}")];
            var n = levels.Length * Rows;
            _x = Column.Wrap(Enumerable.Range(0, n).Select(i => (double)(i % Rows)).ToArray());
            _y = Column.Wrap(Enumerable.Range(0, n).Select(i => levels[i / Rows]).ToArray());
            _first = Column.Wrap(Enumerable.Repeat(levels[0], n).ToArray());
            Table = DataTable
                .Create()
                .Add("x", _x)
                .Add("y", _y)
                .Add("first", _first)
                .Add("u", Column.Uniform(0, 1, n))
                .Add("g", Column.Categorical([.. Enumerable.Range(0, n).Select(i => (string?)groups[i / Rows])], groups))
                .Add("k", Column.Categorical([.. Enumerable.Range(0, n).Select(i => (string?)colors[i / Rows])], [.. colors.Reverse()]))
                .Build();
        }

        public DataTable Table { get; }

        /// <summary>Returns a layer over the series: split by the columns named, or, alone, one line at the first series' y.</summary>
        public LayerSpec Layer(string geom, string? group = null, string? color = null, bool alone = false) =>
            GroupHoverTests.Layer(
                geom,
                alone || (group ?? color) is null ? Table.Col<double>("u") : Table.Col<double>("x"),
                alone || (group ?? color) is null ? Table.Col<double>("first") : Table.Col<double>("y"),
                group is null ? null : Table.Cat(group).ToColumnRef(),
                color is null ? null : Table.Cat(color).ToColumnRef()
            );

        public void Dispose()
        {
            _x.Dispose();
            _y.Dispose();
            _first.Dispose();
        }
    }

    /// <summary>The logarithm to 10, which counts the values it maps.</summary>
    private sealed class CountingLog : IScale
    {
        public long Values { get; set; }

        public void Forward(ReadOnlySpan<double> values, Span<double> destination)
        {
            Values += values.Length;
            for (var i = 0; i < values.Length; i++)
            {
                destination[i] = Math.Log10(values[i]);
            }
        }

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination)
        {
            for (var i = 0; i < values.Length; i++)
            {
                destination[i] = Math.Pow(10, values[i]);
            }
        }
    }

    /// <summary>An engine over a plot, 640 × 360, its first frame drawn, and its default hover tool.</summary>
    private sealed class Hovering : IDisposable
    {
        private readonly PlotWorkerPool _pool = new(2);

        public Hovering(PlotSpec spec)
        {
            Engine = new PlotEngine(Backend, 640, 360, 1, _pool) { WaitsForIndexes = true };
            Engine.SetPlot(spec);
            Engine.RenderFrame();
            Tool = (HoverTool)Engine.Bindings.Single(b => b.Tool is HoverTool).Tool!;
        }

        public NullBackend Backend { get; } = new();

        public PlotEngine Engine { get; }

        public HoverTool Tool { get; }

        public Vector2 PixelOf(double x, double y, PanelId panel = default) =>
            Engine.ViewToPixel(panel, ViewRange.FromValues(x, x), ViewRange.FromValues(y, y));

        public void MoveTo(Vector2 at) =>
            Engine.OnPointer(
                new PointerEvent(PointerEventKind.Move, at, PointerButtons.None, PointerButtons.None, ModifierKeys.None, PointerKind.Mouse, 0)
            );

        /// <summary>Moves to a pixel, draws, and returns the one text over the plot.</summary>
        public string TooltipAt(Vector2 at)
        {
            MoveTo(at);
            Engine.RenderFrame();
            return Assert.Single(Backend.LastList!.Texts.ToArray()).Text;
        }

        public void Dispose()
        {
            Engine.Dispose();
            _pool.Dispose();
        }
    }
}
