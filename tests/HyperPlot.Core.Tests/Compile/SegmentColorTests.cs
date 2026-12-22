using System.Numerics;
using System.Runtime.CompilerServices;
using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>
/// The rules, segments, and error bars colored one by one by a number (design §4.1 "線分ごとの色", §5.3 "線分ごとの色", §10
/// R3e4 row, Issue #810): the checks, the records of a numeric x, of categories, and of a polar panel.
/// </summary>
public sealed class SegmentColorTests
{
    private const int Size = GeomTesting.Size;

    /// <summary>
    /// A numeric ColorBy passes on rules, segments, and error bars, and stays an ArgumentException on the M4 lines' geoms
    /// (design §4.1 "線分ごとの色").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of 50 rows with an increasing x, a y, a y2, and a number v.
    ///
    /// Steps:
    /// - Render a rule, a segment, and an error bar layer colored by v; render a line, a step, an area, and a band colored by v.
    ///
    /// Expected:
    /// - The first three render, each one call of element lines; each of the other four throws ArgumentException.
    /// </remarks>
    [Fact]
    public void Checks_TakeNumbersOnRulesSegmentsAndErrorBars()
    {
        using var pool = new PlotWorkerPool(1);
        using var data = Rows(50);
        var (t, x, y, y2, v) = data.Refs;
        LayerSpec[] taken =
        [
            new RuleLayerSpec { X = x, ColorBy = v },
            new SegmentLayerSpec
            {
                X = x,
                Y = y,
                XEnd = x,
                YEnd = y2,
                ColorBy = v,
            },
            new ErrorBarLayerSpec
            {
                X = x,
                YMin = y,
                YMax = y2,
                ColorBy = v,
            },
        ];
        foreach (var layer in taken)
        {
            using var plan = TestPlans.Create(pool, Size, Size);
            var list = plan.Render(Colored(t, layer));
            Assert.Single(list.ElementLineCalls.ToArray());
            Assert.Equal(50, list.ElementLines.Length);
        }

        LayerSpec[] refused =
        [
            new LineLayerSpec
            {
                X = x,
                Y = y,
                ColorBy = v,
            },
            new StepLayerSpec
            {
                X = x,
                Y = y,
                ColorBy = v,
            },
            new AreaLayerSpec
            {
                X = x,
                Y = y,
                ColorBy = v,
            },
            new BandLayerSpec
            {
                X = x,
                YMin = y,
                YMax = y2,
                ColorBy = v,
            },
        ];
        foreach (var layer in refused)
        {
            using var plan = TestPlans.Create(pool, Size, Size);
            var e = Assert.Throws<ArgumentException>(() => plan.Render(Colored(t, layer)));
            Assert.Contains("colored by categories only", e.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Rules and error bars past 4W are recorded one element a row in view, in the rows' order, each in its color, not joined
    /// a pixel column; an error bar's bar and two caps are one element of one color; a row whose color or end is NaN is not
    /// recorded (design §4.1 "線分ごとの色", §5.5.3 "errorbar", "rule").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,000 rows over x from 0 to 99.9 (10 a pixel column), a y and y2; v the row's number, NaN every 7th row; y NaN every
    ///   11th row.
    ///
    /// Steps:
    /// - Render the rules colored by v, then the error bars colored by v with caps of 6 DIPs.
    ///
    /// Expected:
    /// - Rules: an element a row whose v is a number, in row order, from the panel's top to its bottom at the row's x, of the
    ///   Viridis color of v / 999 premultiplied, with no cap, in one call of one part. Error bars: an element a row whose v and
    ///   ends are numbers, from YMin to YMax at the row's x, its cap 3 pixels, in one call of 3 parts.
    /// </remarks>
    [Fact]
    public void RulesAndErrorBars_PastFourW_RecordEachElement()
    {
        using var pool = new PlotWorkerPool(1);
        using var data = Rows(1000, nanColorEvery: 7, nanLowEvery: 11);
        var (t, x, y, y2, v) = data.Refs;
        using (var plan = TestPlans.Create(pool, Size, Size))
        {
            var list = plan.Render(Colored(t, new RuleLayerSpec { X = x, ColorBy = v }));
            var g = plan.Guides;
            var rows = Enumerable.Range(0, 1000).Where(i => i % 7 != 0).ToArray();
            var elements = list.ElementLines.ToArray();
            Assert.Equal(rows.Length, elements.Length);
            for (var k = 0; k < rows.Length; k++)
            {
                var px = PixelX(g, data.Xs[rows[k]]);
                Near(new Vector2(px, g.Top), elements[k].A);
                Near(new Vector2(px, g.Top + g.Height), elements[k].B);
                Assert.Equal(0, elements[k].Cap);
                Assert.Equal(Pack(ColorMaps.Viridis.Map(rows[k] / 999.0)), elements[k].Color);
            }

            var call = Assert.Single(list.ElementLineCalls.ToArray());
            Assert.Equal((0, rows.Length, 1), (call.Start, call.Count, call.Parts));
        }

        using (var plan = TestPlans.Create(pool, Size, Size))
        {
            var list = plan.Render(
                Colored(
                    t,
                    new ErrorBarLayerSpec
                    {
                        X = x,
                        YMin = y,
                        YMax = y2,
                        ColorBy = v,
                    }
                )
            );
            var g = plan.Guides;
            var rows = Enumerable.Range(0, 1000).Where(i => i % 7 != 0 && i % 11 != 0).ToArray();
            var elements = list.ElementLines.ToArray();
            Assert.Equal(rows.Length, elements.Length);
            for (var k = 0; k < rows.Length; k++)
            {
                var (i, px) = (rows[k], PixelX(g, data.Xs[rows[k]]));
                Near(new Vector2(px, PixelY(g, data.Lows[i])), elements[k].A);
                Near(new Vector2(px, PixelY(g, data.Highs[i])), elements[k].B);
                Assert.Equal(3, elements[k].Cap);
                Assert.Equal(Pack(ColorMaps.Viridis.Map(i / 999.0)), elements[k].Color);
            }

            var call = Assert.Single(list.ElementLineCalls.ToArray());
            Assert.Equal((0, rows.Length, 3), (call.Start, call.Count, call.Parts));
        }
    }

    /// <summary>
    /// 131,072 rules or error bars in view are drawn one by one; 131,073 throw an InvalidOperationException that names row
    /// R3e3, in the frame; a segment layer of 131,073 elements throws the same (design §4.1 "線分ごとの色").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Layers of 131,072 and of 131,073 rows over x from 0 to 99, all in view, colored by v.
    ///
    /// Steps:
    /// - Render the rules, the error bars, and the segments of each.
    ///
    /// Expected:
    /// - 131,072 rows: 131,072 element records. 131,073: InvalidOperationException whose message holds "131073" and "R3e3".
    /// </remarks>
    [Fact]
    public void ElementsPastTheCap_Throw()
    {
        using var pool = new PlotWorkerPool(1);
        foreach (var rows in (int[])[LayerPlan.MaxElements, LayerPlan.MaxElements + 1])
        {
            using var data = Rows(rows);
            var (t, x, y, y2, v) = data.Refs;
            LayerSpec[] layers =
            [
                new RuleLayerSpec { X = x, ColorBy = v },
                new ErrorBarLayerSpec
                {
                    X = x,
                    YMin = y,
                    YMax = y2,
                    ColorBy = v,
                },
                new SegmentLayerSpec
                {
                    X = x,
                    Y = y,
                    XEnd = x,
                    YEnd = y2,
                    ColorBy = v,
                },
            ];
            foreach (var layer in layers)
            {
                using var plan = TestPlans.Create(pool, Size, Size);
                if (rows == LayerPlan.MaxElements)
                {
                    Assert.Equal(rows, plan.Render(Colored(t, layer)).ElementLines.Length);
                    continue;
                }

                var e = Assert.Throws<InvalidOperationException>(() => plan.Render(Colored(t, layer)));
                Assert.Contains("131073", e.Message, StringComparison.Ordinal);
                Assert.Contains("R3e3", e.Message, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// Rules and error bars over categories colored by a number are an element a row in the rows' order, in the middle of the
    /// row's band where the one color's extreme line of that category stands; 131,072 rows pass, 131,073 throw at the compile
    /// with row R3e3 named (Issue #810 Decision 4).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 30 rows over 3 categories "a", "b", "c" (the row's number mod 3), lows and highs of their own, v the row's number,
    ///   NaN in row 4.
    ///
    /// Steps:
    /// - Render the rules and the error bars colored by v, and the same layers of one color; build tables of 131,072 and
    ///   131,073 rows and render them colored.
    ///
    /// Expected:
    /// - 29 elements in row order, row 4 left out; each at the x where the one color's layer draws its category, its color
    ///   that of v; error bars from YMin to YMax with a cap of 3. 131,072 rows: 131,072 elements. 131,073: an
    ///   InvalidOperationException holding "131073" and "R3e3".
    /// </remarks>
    [Fact]
    public void Categories_RecordARowEach()
    {
        using var pool = new PlotWorkerPool(1);
        string[] names = ["a", "b", "c"];
        var lows = Enumerable.Range(0, 30).Select(i => 10.0 + i).ToArray();
        var highs = lows.Select(l => l + 20).ToArray();
        var values = Enumerable.Range(0, 30).Select(i => i == 4 ? double.NaN : i).ToArray();
        using var low = Column.Wrap(lows);
        using var high = Column.Wrap(highs);
        using var color = Column.Wrap(values);
        var t = DataTable
            .Create()
            .Add("c", Column.Categorical([.. Enumerable.Range(0, 30).Select(i => names[i % 3])], names))
            .Add("lo", low)
            .Add("hi", high)
            .Add("v", color)
            .Build();
        var (c, lo, hi, v) = (
            t.Cat("c").ToColumnRef(),
            t.Col<double>("lo").ToColumnRef(),
            t.Col<double>("hi").ToColumnRef(),
            t.Col<double>("v").ToColumnRef()
        );
        var rows = Enumerable.Range(0, 30).Where(i => i != 4).ToArray();
        foreach (var errorBars in (bool[])[false, true])
        {
            LayerSpec layer = errorBars
                ? new ErrorBarLayerSpec
                {
                    X = c,
                    YMin = lo,
                    YMax = hi,
                }
                : new RuleLayerSpec { X = c };
            using var onePlan = TestPlans.Create(pool, Size, Size);
            var oneList = onePlan.Render(Banded(t, layer, colored: false));
            using var plan = TestPlans.Create(pool, Size, Size);
            var list = plan.Render(Banded(t, layer with { ColorBy = v }, colored: true));
            var g = plan.Guides;
            var elements = list.ElementLines.ToArray();
            Assert.Equal(rows.Length, elements.Length);
            for (var k = 0; k < rows.Length; k++)
            {
                var i = rows[k];
                var one = onePlan.Guides;
                var share = (OneColorX(oneList, i % 3) - one.Left) / one.Width;
                Assert.Equal(g.Left + (share * g.Width), elements[k].A.X, 1e-3f);
                Assert.Equal(elements[k].A.X, elements[k].B.X);
                Assert.Equal(Pack(ColorMaps.Viridis.Map(i / 29.0)), elements[k].Color);
                if (errorBars)
                {
                    Assert.Equal(PixelY(g, lows[i], 0, 60), elements[k].A.Y, 1e-3f);
                    Assert.Equal(PixelY(g, highs[i], 0, 60), elements[k].B.Y, 1e-3f);
                    Assert.Equal(3, elements[k].Cap);
                }
                else
                {
                    Assert.Equal((g.Top, g.Top + g.Height), (elements[k].A.Y, elements[k].B.Y));
                }
            }
        }

        foreach (var count in (int[])[LayerPlan.MaxElements, LayerPlan.MaxElements + 1])
        {
            using var many = Column.Wrap(Enumerable.Range(0, count).Select(i => (double)(i % 50)).ToArray());
            var big = DataTable
                .Create()
                .Add("c", Column.Categorical([.. Enumerable.Range(0, count).Select(i => names[i % 3])], names))
                .Add("v", many)
                .Build();
            var (bc, bv) = (big.Cat("c").ToColumnRef(), big.Col<double>("v").ToColumnRef());
            LayerSpec[] bigLayers =
            [
                new RuleLayerSpec { X = bc, ColorBy = bv },
                new ErrorBarLayerSpec
                {
                    X = bc,
                    YMin = bv,
                    YMax = bv,
                    ColorBy = bv,
                },
            ];
            foreach (var layer in bigLayers)
            {
                using var plan = TestPlans.Create(pool, Size, Size);
                if (count == LayerPlan.MaxElements)
                {
                    Assert.Equal(count, plan.Render(Banded(big, layer, colored: true)).ElementLines.Length);
                    continue;
                }

                var e = Assert.Throws<InvalidOperationException>(() => plan.Render(Banded(big, layer, colored: true)));
                Assert.Contains("131073", e.Message, StringComparison.Ordinal);
                Assert.Contains("R3e3", e.Message, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// A polar panel's rules and error bars record angles and radii (Issue #810 Decision 8): with theta = x a vertical rule is
    /// a radial line and a horizontal one a full circle, an error bar a radial line with caps of half an angle; with theta = y
    /// the same rules are a circle and a radial line, and an error bar an arc with caps of half a length in pixels. The
    /// sectors S are the most an arc that is drawn needs, ⌈√(ρ Δθ² / (8ε))⌉ with ε = 0.25.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 5 rows: x 10, 30, 50, 70, 90; y and y2 of their own; v the row's number. A 100 × 100 target, polar with an inner
    ///   radius of 0.2, theta = x and theta = y.
    ///
    /// Steps:
    /// - Render vertical rules, horizontal rules, and error bars with caps of 6 DIPs, colored by v.
    ///
    /// Expected:
    /// - Each end is (θ(a), r0 + c) of the transform of §4.4, a and c the end's angle and radius pixels; a rule across the
    ///   radius runs from r0 to R; a rule around the angle spans 2π exactly. Caps: 3 · 2π / L radians with theta = x,
    ///   3 pixels with theta = y. The call's S is the most of the formula over its arcs, and each record is 24 bytes.
    /// </remarks>
    [Theory]
    [InlineData(PolarTheta.X)]
    [InlineData(PolarTheta.Y)]
    public void Polar_RulesAndErrorBars_RecordAnglesAndRadii(PolarTheta theta)
    {
        using var pool = new PlotWorkerPool(1);
        double[] xs = [10, 30, 50, 70, 90];
        double[] lows = [5, 20, 40, 60, 80];
        double[] highs = [15, 45, 50, 90, 95];
        using var xc = Column.Wrap(xs);
        using var lc = Column.Wrap(lows);
        using var hc = Column.Wrap(highs);
        using var vc = Column.Wrap(new double[] { 0, 1, 2, 3, 4 });
        var t = DataTable.Create().Add("x", xc).Add("lo", lc).Add("hi", hc).Add("v", vc).Build();
        var (x, lo, hi, v) = (
            t.Col<double>("x").ToColumnRef(),
            t.Col<double>("lo").ToColumnRef(),
            t.Col<double>("hi").ToColumnRef(),
            t.Col<double>("v").ToColumnRef()
        );
        Assert.Equal(24, Unsafe.SizeOf<ElementLineRecord>());
        var thetaIsX = theta == PolarTheta.X;
        foreach (var kind in (int[])[0, 1, 2])
        {
            LayerSpec layer = kind switch
            {
                0 => new RuleLayerSpec { X = x, ColorBy = v },
                1 => new RuleLayerSpec { Y = x, ColorBy = v },
                _ => new ErrorBarLayerSpec
                {
                    X = x,
                    YMin = lo,
                    YMax = hi,
                    ColorBy = v,
                },
            };
            using var plan = TestPlans.Create(pool, Size, Size);
            var list = plan.Render(Colored(t, layer) with { Coord = Coord.Polar(theta, innerRadius: 0.2) });
            var map = plan.Guides.Polar!.Value;
            double Angle(double value) => map.Theta(value / Size * map.Circumference);
            double Rho(double value) => map.RadiusOf(value / Size * (map.Radius - map.Inner));
            var elements = list.ElementLines.ToArray();
            Assert.Equal(5, elements.Length);
            var sectors = 1;
            for (var i = 0; i < 5; i++)
            {
                var e = elements[i];

                // The value on the angle: x for a vertical rule and an error bar with theta = x, y for a horizontal rule.
                var radial = kind == 1 ? !thetaIsX : thetaIsX;
                if (kind < 2 && radial)
                {
                    // Across the radius at one angle, from the inner edge to the outer.
                    Assert.Equal(e.A.X, e.B.X);
                    Near(Angle(xs[i]), e.A.X, 1e-4);
                    Near(map.Inner, Math.Min(e.A.Y, e.B.Y), 1e-3);
                    Near(map.Radius, Math.Max(e.A.Y, e.B.Y), 1e-3);
                }
                else if (kind < 2)
                {
                    // Around the angle at one radius: a full circle.
                    Assert.Equal(e.A.Y, e.B.Y);
                    Near(Rho(xs[i]), e.A.Y, 1e-3);
                    Near(2 * Math.PI, Math.Abs(e.B.X - e.A.X), 1e-5);
                }
                else if (thetaIsX)
                {
                    Assert.Equal(e.A.X, e.B.X);
                    Near(Angle(xs[i]), e.A.X, 1e-4);
                    (double, double) ends = (Rho(lows[i]), Rho(highs[i]));
                    Near(ends.Item1, e.A.Y, 1e-3);
                    Near(ends.Item2, e.B.Y, 1e-3);
                    Near(3 * 2 * Math.PI / map.Circumference, e.Cap, 1e-6);
                }
                else
                {
                    Assert.Equal(e.A.Y, e.B.Y);
                    Near(Rho(xs[i]), e.A.Y, 1e-3);
                    Near(Angle(lows[i]), e.A.X, 1e-4);
                    Near(Angle(highs[i]), e.B.X, 1e-4);
                    Assert.Equal(3, e.Cap);
                }

                if (kind < 2)
                {
                    Assert.Equal(0, e.Cap);
                }

                // S: ⌈√(ρ Δθ² / (8 · 0.25))⌉ over the arcs drawn, a cap's arc spanning twice its half angle.
                if (e.A.X != e.B.X)
                {
                    sectors = Math.Max(sectors, (int)Math.Ceiling(Math.Sqrt(e.A.Y * Math.Pow(e.B.X - e.A.X, 2) / 2)));
                }

                if (kind == 2 && thetaIsX)
                {
                    foreach (var rho in (float[])[e.A.Y, e.B.Y])
                    {
                        sectors = Math.Max(sectors, (int)Math.Ceiling(Math.Sqrt(rho * Math.Pow(2 * e.Cap, 2) / 2)));
                    }
                }
            }

            var call = Assert.Single(list.ElementLineCalls.ToArray());
            Assert.True(call.Polar.Enabled);
            Assert.Equal(thetaIsX, call.Polar.CapsArcs);
            Assert.Equal(sectors, call.Polar.Sectors);
            Assert.Equal(kind == 2 ? 3 : 1, call.Parts);
        }
    }

    /// <summary>
    /// A frame of 131,072 polar rules sends 3,145,728 bytes of records (Issue #810 Decision 8), and a circle of radius 540
    /// is drawn in 104 sectors (design §5.3 "polar").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 131,072 rows over x from 0 to 99, colored by v, on a polar panel of 100 × 100.
    ///
    /// Steps:
    /// - Render the rules; compute ElementLinePolar.SectorsOf(540, 2π).
    ///
    /// Expected:
    /// - 131,072 records of 24 bytes, 3,145,728 bytes; 104 sectors.
    /// </remarks>
    [Fact]
    public void Polar_Upload_IsBoundedByTheElements()
    {
        using var pool = new PlotWorkerPool(1);
        using var data = Rows(LayerPlan.MaxElements);
        var (t, x, _, _, v) = data.Refs;
        using var plan = TestPlans.Create(pool, Size, Size);
        var list = plan.Render(Colored(t, new RuleLayerSpec { X = x, ColorBy = v }) with { Coord = Coord.Polar() });
        Assert.Equal(3_145_728, list.ElementLines.Length * Unsafe.SizeOf<ElementLineRecord>());
        Assert.Equal(104, ElementLinePolar.SectorsOf(540, (float)(2 * Math.PI)));
    }

    /// <summary>
    /// A polar panel's segments are sent as their ends, for the shader to cut into chords (Issue #810 Decisions 3, 11, and
    /// 15): colored by a number, each segment one element record of 24 bytes, its ends the (θ, ρ) of its ends and its cap the
    /// bits of its first chord's number, in one call over the chords in all; in one color, each segment one segment record of
    /// 20 bytes in one polyline over the chords in all, so that the segments stay one shape. Both are bounded by the
    /// segments, not by their chords.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 3 segments on a polar panel (theta = x): a spiral, a radial one, an arc; v the row's number.
    ///
    /// Steps:
    /// - Render them colored by v, and in one color.
    ///
    /// Expected:
    /// - Colored: 3 element records in row order, each end (θ, ρ) of the transform's Theta and RadiusOf, its cap the bits of
    ///   the sum of the earlier segments' Pieces counts, its color that of v; one call of the 3 with the panel's center and
    ///   the sum of the 3 counts as its chords; no polyline of chords. One color: no element line, one polyline of 3
    ///   segment records with the same ends and first chords, the panel's center, and the same chords.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Polar_Segments_AreTheirEndsForTheShadersChords(bool colored)
    {
        using var pool = new PlotWorkerPool(1);
        double[] x0 = [10, 40, 60];
        double[] y0 = [20, 30, 50];
        double[] x1 = [80, 40, 90];
        double[] y1 = [90, 90, 50];
        using var c0 = Column.Wrap(x0);
        using var c1 = Column.Wrap(y0);
        using var c2 = Column.Wrap(x1);
        using var c3 = Column.Wrap(y1);
        using var c4 = Column.Wrap(new double[] { 0, 1, 2 });
        var t = DataTable.Create().Add("x0", c0).Add("y0", c1).Add("x1", c2).Add("y1", c3).Add("v", c4).Build();
        var layer = new SegmentLayerSpec
        {
            X = t.Col<double>("x0"),
            Y = t.Col<double>("y0"),
            XEnd = t.Col<double>("x1"),
            YEnd = t.Col<double>("y1"),
            ColorBy = colored ? t.Col<double>("v") : null,
        };
        using var plan = TestPlans.Create(pool, Size, Size);
        var spec = Colored(t, layer) with
        {
            ScaleColor = colored ? Scale.Sequential(scale: Scale.Linear().WithDomain(0, 2)) : null,
            Coord = Coord.Polar(),
        };
        var list = plan.Render(spec);
        var map = plan.Guides.Polar!.Value;
        var center = new Vector2((float)map.CenterX, (float)map.CenterY);
        Assert.Equal((24, 20), (Unsafe.SizeOf<ElementLineRecord>(), Unsafe.SizeOf<SegmentRecord>()));
        var ends = new (Vector2 Start, Vector2 End, float First)[3];
        var chords = 0;
        for (var s = 0; s < 3; s++)
        {
            var (a0, b0) = (x0[s] / 100 * map.AlongSize, y0[s] / 100 * map.AcrossSize);
            var (a1, b1) = (x1[s] / 100 * map.AlongSize, y1[s] / 100 * map.AcrossSize);
            ends[s] = (
                new Vector2((float)map.Theta(a0), (float)map.RadiusOf(b0)),
                new Vector2((float)map.Theta(a1), (float)map.RadiusOf(b1)),
                BitConverter.Int32BitsToSingle(chords)
            );
            chords += map.Pieces(a0, b0, a1, b1);
        }

        if (colored)
        {
            Assert.DoesNotContain(list.Polylines.ToArray(), polyline => polyline.Chords > 0);
            var elements = list.ElementLines.ToArray();
            Assert.Equal(3, elements.Length);
            for (var s = 0; s < 3; s++)
            {
                Near(ends[s].Start, elements[s].A);
                Near(ends[s].End, elements[s].B);
                Assert.Equal(BitConverter.SingleToInt32Bits(ends[s].First), BitConverter.SingleToInt32Bits(elements[s].Cap));
                Assert.Equal(Pack(ColorMaps.Viridis.Map(s / 2.0)), elements[s].Color);
            }

            var call = Assert.Single(list.ElementLineCalls.ToArray());
            Assert.Equal((0, 3, 1, chords), (call.Start, call.Count, call.Parts, call.Polar.Chords));
            Assert.Equal(center, call.Polar.Center);
            return;
        }

        Assert.Empty(list.ElementLines.ToArray());
        var polyline = Assert.Single(list.Polylines.ToArray());
        Assert.Equal((3, chords, center), (polyline.SegmentCount, polyline.Chords, polyline.Center));
        var segments = list.Segments.Slice(polyline.SegmentStart, 3).ToArray();
        for (var s = 0; s < 3; s++)
        {
            Near(ends[s].Start, segments[s].Start);
            Near(ends[s].End, segments[s].End);
            Assert.Equal(BitConverter.SingleToInt32Bits(ends[s].First), BitConverter.SingleToInt32Bits(segments[s].Along));
        }
    }

    /// <summary>
    /// A builder's numeric ColorBy makes the same records as the spec's, on every geom that takes one, and the geoms and the
    /// stats that take none refuse it at the compile (design §4.1 "ビルダ", row R3e6, Issue #830).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of 30 rows with an increasing x, a y, a y2, a number v, and a category c of 3 names.
    ///
    /// Steps:
    /// - Record a vertical and a horizontal rule at x (a rule's column is non-decreasing), a segment, and an error bar layer
    ///   over x, and a rule and an error bar layer over c, each colored by v, once with the layer of a builder and once
    ///   with a layer spec written by hand.
    /// - Render a line, a step, a density, a moving average, and a summary's range whose builder colors by v.
    ///
    /// Expected:
    /// - Each pair records the same calls and the same 30 elements. Each of the other five throws ArgumentException, whose message names the
    ///   color column of numbers as the reason.
    /// </remarks>
    [Fact]
    public void Builders_ColorByNumbers_RecordAsTheSpecs()
    {
        using var pool = new PlotWorkerPool(1);
        string[] names = ["a", "b", "c"];
        using var xs = Column.Wrap(Enumerable.Range(0, 30).Select(i => i * 3.0).ToArray());
        using var lows = Column.Wrap(Enumerable.Range(0, 30).Select(i => 10.0 + (i % 7)).ToArray());
        using var highs = Column.Wrap(Enumerable.Range(0, 30).Select(i => 30.0 + (i % 11)).ToArray());
        using var values = Column.Wrap(Enumerable.Range(0, 30).Select(i => (double)i).ToArray());
        var t = DataTable
            .Create()
            .Add("x", xs)
            .Add("y", lows)
            .Add("y2", highs)
            .Add("v", values)
            .Add("c", Column.Categorical([.. Enumerable.Range(0, 30).Select(i => names[i % 3])], names))
            .Build();
        var (x, y, y2, v, c) = (t.Col<double>("x"), t.Col<double>("y"), t.Col<double>("y2"), t.Col<double>("v"), t.Cat("c"));
        void ByNumber(LineBuilder b) => b.ColorBy(v);
        LayerSpec Built(Func<PlotBuilder, PlotBuilder> add) => Assert.Single(add(Plot.Create(t)).Build().Layers);

        (LayerSpec Built, LayerSpec Written, bool Banded)[] pairs =
        [
            (Built(b => b.VRule(x, ByNumber)), new RuleLayerSpec { X = x, ColorBy = v }, false),
            (Built(b => b.HRule(x, ByNumber)), new RuleLayerSpec { Y = x, ColorBy = v }, false),
            (
                Built(b => b.Segment(x, y, x, y2, ByNumber)),
                new SegmentLayerSpec
                {
                    X = x,
                    Y = y,
                    XEnd = x,
                    YEnd = y2,
                    ColorBy = v,
                },
                false
            ),
            (
                Built(b => b.ErrorBar(x, y, y2, configure: ByNumber)),
                new ErrorBarLayerSpec
                {
                    X = x,
                    YMin = y,
                    YMax = y2,
                    ColorBy = v,
                },
                false
            ),
            (Built(b => b.VRule(c, ByNumber)), new RuleLayerSpec { X = c.ToColumnRef(), ColorBy = v }, true),
            (
                Built(b => b.ErrorBar(c, y, y2, configure: ByNumber)),
                new ErrorBarLayerSpec
                {
                    X = c.ToColumnRef(),
                    YMin = y,
                    YMax = y2,
                    ColorBy = v,
                },
                true
            ),
        ];
        foreach (var (built, written, banded) in pairs)
        {
            using var builtPlan = TestPlans.Create(pool, Size, Size);
            using var writtenPlan = TestPlans.Create(pool, Size, Size);
            var got = builtPlan.Render(banded ? Banded(t, built, colored: true) : Colored(t, built));
            var want = writtenPlan.Render(banded ? Banded(t, written, colored: true) : Colored(t, written));
            Assert.Equal(want.ElementLineCalls.ToArray(), got.ElementLineCalls.ToArray());
            Assert.Equal(want.ElementLines.ToArray(), got.ElementLines.ToArray());
            Assert.Equal(30, got.ElementLines.Length);
        }

        const string NoElements = "colored by categories only";
        const string NoRows = "a stat's output has no row to color";
        (Func<PlotBuilder, PlotBuilder> Add, string Reason)[] refused =
        [
            (b => b.Line(x, y, ByNumber), NoElements),
            (b => b.Step(x, y, configure: ByNumber), NoElements),
            (b => b.Density(x, configure: ByNumber), NoElements),
            (b => b.Smooth(x, y, 6, configure: ByNumber), NoElements),
            (b => b.ScaleX(Scale.Band()).SummaryRange(c, y, configure: ByNumber), NoRows),
        ];
        foreach (var (add, reason) in refused)
        {
            using var plan = TestPlans.Create(pool, Size, Size);
            var spec = add(Plot.Create(t)).Build();
            var e = Assert.Throws<ArgumentException>(() => plan.Render(spec));
            Assert.Contains(reason, e.Message, StringComparison.Ordinal);
        }
    }

    private static PlotSpec Colored(DataTable table, LayerSpec layer) =>
        GeomTesting.Spec(table, layer) with
        {
            ScaleColor = Scale.Sequential(scale: Scale.Linear().WithDomain(0, table.Col<double>("v").ToColumnRef().Column.Length - 1)),
        };

    /// <summary>Returns a spec of a layer over categories on a band x, y over [0, 60], colored by v over [0, 29] when asked.</summary>
    private static PlotSpec Banded(DataTable table, LayerSpec layer, bool colored) =>
        new()
        {
            Theme = TestPlans.Bare,
            Data = table,
            Layers = [layer],
            ScaleX = Scale.Band(),
            ScaleY = Scale.Linear().WithDomain(0, 60),
            ScaleColor = colored ? Scale.Sequential(scale: Scale.Linear().WithDomain(0, 29)) : null,
        };

    /// <summary>Returns the x of a category's vertical line in a list of one color: its polylines' vertical segments, in order of x.</summary>
    private static float OneColorX(RenderList list, int category) =>
        list.Segments.ToArray().Where(s => s.Start.X == s.End.X && s.Start.Y != s.End.Y).Select(s => s.Start.X).Distinct().Order().ToArray()[
            category
        ];

    private static void Near(double expected, double actual, double within) => Assert.InRange(actual, expected - within, expected + within);

    private static void Near(Vector2 expected, Vector2 actual)
    {
        Near(expected.X, actual.X, 1e-3);
        Near(expected.Y, actual.Y, 1e-3);
    }

    private static float PixelX(PlotGuides g, double x, double size = Size) => (float)(g.Left + (x / size * g.Width));

    private static float PixelY(PlotGuides g, double y, double low = 0, double high = Size) =>
        (float)(g.Top + ((1 - ((y - low) / (high - low))) * g.Height));

    private static uint Pack(Color color)
    {
        uint r = Premultiplied.Multiply(color.R, color.A);
        uint g = Premultiplied.Multiply(color.G, color.A);
        uint b = Premultiplied.Multiply(color.B, color.A);
        return r | (g << 8) | (b << 16) | ((uint)color.A << 24);
    }

    private static Data Rows(int count, int nanColorEvery = 0, int nanLowEvery = 0) => new(count, nanColorEvery, nanLowEvery);

    /// <summary>A table of rows over x from 0 to 100 · (1 − 1 / count): y, y2 above it, and v the row's number.</summary>
    private sealed class Data : IDisposable
    {
        private readonly Column<double> _x;
        private readonly Column<double> _y;
        private readonly Column<double> _y2;
        private readonly Column<double> _v;

        public Data(int count, int nanColorEvery, int nanLowEvery)
        {
            Xs = [.. Enumerable.Range(0, count).Select(i => i * 100.0 / count)];
            Lows = [.. Enumerable.Range(0, count).Select(i => nanLowEvery > 0 && i % nanLowEvery == 0 ? double.NaN : 10 + (i % 40))];
            Highs = [.. Enumerable.Range(0, count).Select(i => 60 + (i % 30.0))];
            var v = Enumerable.Range(0, count).Select(i => nanColorEvery > 0 && i % nanColorEvery == 0 ? double.NaN : i).ToArray();
            (_x, _y, _y2, _v) = (Column.Wrap(Xs), Column.Wrap(Lows), Column.Wrap(Highs), Column.Wrap(v));
            var table = DataTable.Create().Add("x", _x).Add("y", _y).Add("y2", _y2).Add("v", _v).Build();
            Refs = (
                table,
                table.Col<double>("x").ToColumnRef(),
                table.Col<double>("y").ToColumnRef(),
                table.Col<double>("y2").ToColumnRef(),
                table.Col<double>("v").ToColumnRef()
            );
        }

        public double[] Xs { get; }

        public double[] Lows { get; }

        public double[] Highs { get; }

        public (DataTable Table, ColumnRef X, ColumnRef Y, ColumnRef Y2, ColumnRef V) Refs { get; }

        public void Dispose()
        {
            _x.Dispose();
            _y.Dispose();
            _y2.Dispose();
            _v.Dispose();
        }
    }
}
