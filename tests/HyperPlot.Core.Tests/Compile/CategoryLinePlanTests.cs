using System.Numerics;
using HyperPlot.Rendering;
using HyperPlot.Testing;
using static HyperPlot.Tests.GeomTesting;

namespace HyperPlot.Tests;

/// <summary>Lines, steps, and points over a categorical x of row R3e1 (design §4.2, §5.5.2, §5.5.3, §6.3, §10 R3e1 row, Issues #504 and #800).</summary>
public sealed class CategoryLinePlanTests
{
    /// <summary>
    /// The workers' first, last, least, and greatest row of each series and category match a brute force over the rows
    /// sorted stably by number, the rows of one number in row order (design §5.5.3, §10 R3e1 row).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,100,000 seeded rows (two chunks) over the categories a to f with the numbers mixed, a category "solo" of one row, a
    ///   category "none" of no row, missing names (number −1) every 11th row, and NaN y every 13th row; then 3,000 rows split
    ///   by a second categorical column of two values taken in turn, so that each series is gathered.
    ///
    /// Steps:
    /// - Render a line over the categories; read the cells of the plan, and of each series' plan when split.
    ///
    /// Expected:
    /// - Each cell's rows and y equal the brute force's: the first and the last row of the category, the first row of its
    ///   least and of its greatest y with NaN left out; −1 and NaN for a row that is not there. A series' rows count from
    ///   the start of its plan's rows.
    /// </remarks>
    [Fact]
    public void Cells_MatchAStableSortOfTheRows()
    {
        const int Rows = 1_100_000;
        using var pool = new PlotWorkerPool(2);
        var random = new Random(3);
        string[] categories = ["a", "b", "c", "d", "e", "f", "solo", "none"];
        var names = Enumerable.Range(0, Rows).Select(i => i % 11 == 0 ? null : $"{(char)('a' + random.Next(6))}").ToArray();
        names[777_777] = "solo";
        var values = Enumerable.Range(0, Rows).Select(i => i % 13 == 0 ? double.NaN : Math.Round((random.NextDouble() * 18) - 9, 2)).ToArray();
        using var y = Column.Wrap(values);
        var x = Column.Categorical(names, categories);
        var t = DataTable.Create().Add("c", x).Add("y", y).Build();
        using var plan = TestPlans.Create(pool, Size, Size);

        _ = plan.Render(Line(t, new LineLayerSpec { X = t.Cat("c").ToColumnRef(), Y = t.Col<double>("y") }));

        var cells = Assert.IsType<CategoryLinePlan>(plan.Layers[0]).Cells!;
        AssertCells(x, values, Enumerable.Range(0, Rows).ToArray(), 0, cells);

        const int Few = 3_000;
        var fewNames = Enumerable.Range(0, Few).Select(i => i % 7 == 0 ? null : $"{(char)('a' + random.Next(4))}").ToArray();
        var fewValues = Enumerable.Range(0, Few).Select(i => i % 5 == 0 ? double.NaN : Math.Round((random.NextDouble() * 18) - 9, 1)).ToArray();
        using var fewY = Column.Wrap(fewValues);
        var fewX = Column.Categorical(fewNames, ["a", "b", "c", "d", "e"]);
        var series = Column.Categorical(Enumerable.Range(0, Few).Select(i => i % 2 == 0 ? "s0" : "s1").ToArray<string?>());
        var split = DataTable.Create().Add("c", fewX).Add("s", series).Add("y", fewY).Build();
        _ = plan.Render(
            Line(
                split,
                new LineLayerSpec
                {
                    X = split.Cat("c").ToColumnRef(),
                    Y = split.Col<double>("y"),
                    ColorBy = split.Cat("s").ToColumnRef(),
                }
            )
        );

        var parts = Assert.IsType<SplitPlan>(plan.Layers[0]).Parts.Cast<CategoryLinePlan>().ToArray();
        Assert.Equal(2, parts.Length);
        for (var s = 0; s < parts.Length; s++)
        {
            var rows = Enumerable.Range(0, Few).Where(i => i % 2 == s).ToArray();
            AssertCells(fewX, fewValues, rows, parts[s].Rows.Start, parts[s].Cells!);
        }
    }

    /// <summary>
    /// A line's points are at most four a category in view, whatever the number of rows (design §5.5.3, §10 R3e1 row).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 100 × 100 target without guides, y domain [−10, 10]; 5 categories with 1,000 and with 100,000 rows, the numbers
    ///   mixed; in each category the first row is 1, then −5, then 5, and the last row 2, the others in (−1, 1).
    ///
    /// Steps:
    /// - Render a line over each table and count its points.
    ///
    /// Expected:
    /// - 20 points (19 segments) both times, at most 4 · 5; each category's at its band's middle, as 1, −5, 5, 2 in row order.
    /// </remarks>
    [Fact]
    public void LinePoints_AtMostFourACategory_WhateverTheRows()
    {
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, Size, Size);
        foreach (var rows in new[] { 1_000, 100_000 })
        {
            using var data = Mixed(5, rows);
            var segments = SegmentsOf(plan.Render(data.Line()), 0);
            var points = segments.Select(s => s.Start).Append(segments[^1].End).ToArray();
            Assert.Equal(19, segments.Length);
            Assert.InRange(points.Length, 1, 4 * 5);
            for (var c = 0; c < 5; c++)
            {
                var middle = (c + 0.5) * 20;
                for (var k = 0; k < 4; k++)
                {
                    Close(middle, points[(4 * c) + k].X);
                }

                Assert.Equal([45f, 75f, 25f, 40f], points.Skip(4 * c).Take(4).Select(p => p.Y));
            }
        }
    }

    /// <summary>
    /// With more categories than pixels, each pixel column's four points equal a brute force over the rows of the categories
    /// whose band starts in it, sorted stably by number (design §5.5.3, §10 R3e1 row).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 100 × 100 target without guides, y domain [−10, 10]; 400 categories on Band(0, 0), a step of 0.25 pixels, so 4
    ///   categories start in each pixel column; 20,000 seeded rows with the numbers mixed and missing names every 9th row.
    ///
    /// Steps:
    /// - Render a line, and the same reversed; read its points.
    ///
    /// Expected:
    /// - Column by column in the order of the numbers, at the column's middle: the column's rows of its first, least,
    ///   greatest, and last y, in the order of their numbers and then rows, a row once; within 1e-3 pixels.
    /// </remarks>
    [Fact]
    public void ManyCategories_PixelColumnsMatchTheBruteForce()
    {
        const int Categories = 400;
        const int Rows = 20_000;
        using var pool = new PlotWorkerPool(2);
        var random = new Random(11);
        var codes = Enumerable.Range(0, Rows).Select(i => i % 9 == 0 ? -1 : random.Next(Categories)).ToArray();
        var values = Enumerable.Range(0, Rows).Select(_ => (random.NextDouble() * 18) - 9).ToArray();
        string[] names = [.. Enumerable.Range(0, Categories).Select(c => $"k{c:000}")];
        using var y = Column.Wrap(values);
        var t = DataTable.Create().Add("c", Column.Categorical(codes.Select(c => c < 0 ? null : names[c]).ToArray(), names)).Add("y", y).Build();
        var spec = Line(t, new LineLayerSpec { X = t.Cat("c").ToColumnRef(), Y = t.Col<double>("y") }) with { ScaleX = Scale.Band(0, 0) };
        using var plan = TestPlans.Create(pool, Size, Size);

        foreach (var reverse in new[] { false, true })
        {
            var segments = SegmentsOf(plan.Render(spec with { ScaleX = Scale.Band(0, 0) with { Reverse = reverse } }), 0);
            var actual = segments.Select(s => s.Start).Append(segments[^1].End).ToArray();
            var expected = new List<Vector2>();
            for (var p = 0; p < Size; p++)
            {
                var column = reverse ? Size - 1 - p : p;
                var mine = Enumerable.Range(0, Rows).Where(i => codes[i] >= 4 * p && codes[i] < (4 * p) + 4).OrderBy(i => codes[i]).ToArray();
                if (mine.Length == 0)
                {
                    continue;
                }

                var min = mine.MinBy(i => values[i]);
                var max = mine.MaxBy(i => values[i]);
                foreach (var row in new[] { mine[0], min, max, mine[^1] }.Distinct().OrderBy(i => Array.IndexOf(mine, i)))
                {
                    expected.Add(new Vector2(column + 0.5f, (float)(50 - (values[row] * 5))));
                }
            }

            Assert.Equal(expected.Count, actual.Length);
            for (var i = 0; i < expected.Count; i++)
            {
                Close(expected[i].X, actual[i].X);
                Close(expected[i].Y, actual[i].Y);
            }
        }
    }

    /// <summary>
    /// A NaN first or last y breaks a categorical line, as M4 does, and a category of NaN rows breaks it too; a category of no
    /// row is passed over (design §5.5.1, §5.5.3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 100 × 100 target without guides, y domain [0, 100], Band(0, 0): categories a to e, 20 pixels each. Rows: a 10, 20;
    ///   b NaN; c 30; d none; e 40, NaN.
    ///
    /// Steps:
    /// - Render the line.
    ///
    /// Expected:
    /// - Two segments: (10, 90)–(10, 80) and (50, 70)–(90, 60); none from a to c, none after e's NaN.
    /// </remarks>
    [Fact]
    public void Line_NaNBreaksIt()
    {
        using var pool = new PlotWorkerPool(1);
        using var y = Column.Wrap(new double[] { 10, double.NaN, 20, 30, 40, double.NaN });
        string?[] names = ["a", "b", "a", "c", "e", "e"];
        var t = DataTable.Create().Add("c", Column.Categorical(names, ["a", "b", "c", "d", "e"])).Add("y", y).Build();
        var spec = Spec(t, new LineLayerSpec { X = t.Cat("c").ToColumnRef(), Y = t.Col<double>("y") }) with { ScaleX = Scale.Band(0, 0) };
        using var plan = TestPlans.Create(pool, Size, Size);

        var segments = SegmentsOf(plan.Render(spec), 0);

        Assert.Equal([(new Vector2(10, 90), new Vector2(10, 80)), (new Vector2(50, 70), new Vector2(90, 60))], segments);
    }

    /// <summary>A step over categories turns between the band middles as its mode says (design §5.5.3).</summary>
    /// <remarks>
    /// Preconditions:
    /// - A 100 × 100 target without guides, y domain [0, 100], Band(0, 0): categories a, b, 50 pixels each. Rows: b 30, a 10.
    ///
    /// Steps:
    /// - Render a step with each mode.
    ///
    /// Expected:
    /// - After: (25, 90), (75, 90), (75, 70). Before: (25, 90), (25, 70), (75, 70). Middle: (25, 90), (50, 90), (50, 70),
    ///   (75, 70).
    /// </remarks>
    [Fact]
    public void Step_TurnsBetweenTheBandMiddles()
    {
        using var pool = new PlotWorkerPool(1);
        using var y = Column.Wrap(new double[] { 30, 10 });
        var t = DataTable.Create().Add("c", Column.Categorical(["b", "a"])).Add("y", y).Build();
        using var plan = TestPlans.Create(pool, Size, Size);
        foreach (
            var (mode, expected) in new (StepMode, Vector2[])[]
            {
                (StepMode.After, [new(25, 90), new(75, 90), new(75, 70)]),
                (StepMode.Before, [new(25, 90), new(25, 70), new(75, 70)]),
                (StepMode.Middle, [new(25, 90), new(50, 90), new(50, 70), new(75, 70)]),
            }
        )
        {
            var layer = new StepLayerSpec
            {
                X = t.Cat("c").ToColumnRef(),
                Y = t.Col<double>("y"),
                Mode = mode,
            };
            var segments = SegmentsOf(plan.Render(Spec(t, layer) with { ScaleX = Scale.Band(0, 0) }), 0);
            Assert.Equal(expected, segments.Select(s => s.Start).Append(segments[^1].End));
        }
    }

    /// <summary>
    /// A point over categories is recorded at <c>BandX(i) + BandWidth / 2</c>, which under the default paddings is
    /// (i + 0.5) · W / n; a row of no category is not drawn (design §4.2, §10 R3e1 row, Issue #504 Decision 10).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 100 × 100 target without guides, y domain [0, 100]; 4 categories with y 10, 20, 30, 40 and a row of no name; a
    ///   user's geom that reads its frame's bands; the default band, and Band(0.5, 0.25, 0.2).
    ///
    /// Steps:
    /// - Render points over the categories with the geom.
    ///
    /// Expected:
    /// - 4 markers, category i's at x BandX(i) + BandWidth / 2 and y 100 − its value; under the default band also
    ///   (i + 0.5) · 25; within 1e-3 pixels.
    /// </remarks>
    [Fact]
    public void Points_AtTheBandMiddles()
    {
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, Size, Size);
        using var data = Points4();
        foreach (var (band, byDefault) in new[] { (Scale.Band(), true), (Scale.Band(0.5, 0.25, 0.2), false) })
        {
            var geom = new BandProbe(4);
            var spec = data.Spec with { Layers = [.. data.Spec.Layers, new CustomLayerSpec(geom)], ScaleX = band };

            var markers = plan.Render(spec).Markers.ToArray();

            Assert.Equal(4, markers.Length);
            for (var i = 0; i < 4; i++)
            {
                Close(geom.Starts[i] + (geom.Width / 2), markers[i].Center.X);
                Close(100 - (10 * (i + 1)), markers[i].Center.Y);
                if (byDefault)
                {
                    Close((i + 0.5) * Size / 4, markers[i].Center.X);
                }
            }
        }
    }

    /// <summary>
    /// A point with categories on y is still refused, and a flipped point over a categorical x stands its categories up the
    /// side, the first at the bottom (design §4.2, §10 R3e1 row, Issue #504 Decision 3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 100 × 100 target without guides, y domain [0, 100]; 4 categories with y 10, 20, 30, 40.
    ///
    /// Steps:
    /// - Render points with the categories on y; render the points over x flipped.
    ///
    /// Expected:
    /// - ArgumentException. Flipped: category i's marker at x its value and y 100 − (i + 0.5) · 25, within 1e-3 pixels.
    /// </remarks>
    [Fact]
    public void Points_RefuseCategoriesOnY_AndStandUpFlipped()
    {
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, Size, Size);
        using var data = Points4();
        var t = data.Spec.Data!;
        var onY = Spec(t, new PointLayerSpec { X = t.Col<double>("y"), Y = t.Cat("c").ToColumnRef() }) with { ScaleY = Scale.Band() };
        _ = Assert.Throws<ArgumentException>(() => plan.Render(onY));
        _ = Assert.Throws<ArgumentException>(() => plan.Render(onY with { ScaleY = Scale.Linear() }));

        var markers = plan.Render(data.Spec with { Coord = Coord.Cartesian(flip: true) }).Markers.ToArray();

        Assert.Equal(4, markers.Length);
        for (var i = 0; i < 4; i++)
        {
            Close(10 * (i + 1), markers[i].Center.X);
            Close(Size - ((i + 0.5) * Size / 4), markers[i].Center.Y);
        }
    }

    /// <summary>Once warm, lines, steps, and points over categories drawn again allocate nothing (design §4.8, perf).</summary>
    /// <remarks>
    /// Preconditions:
    /// - A 640 × 360 target with the light theme; 50 categories and 5,000 (bands under a pixel), 10 rows each, mixed.
    ///
    /// Steps:
    /// - Render a line, a step, and points over each five times as a warm-up; collect; render five times more and count the
    ///   bytes.
    ///
    /// Expected:
    /// - 0 bytes on this thread.
    /// </remarks>
    [Fact]
    public void Warm_AllocatesNothing()
    {
        using var pool = new PlotWorkerPool(1);
        foreach (var count in new[] { 50, 5_000 })
        {
            using var data = Mixed(count, 10 * count);
            using var plan = new PlotPlan(pool, 640, 360, new TextEngine(new FakeTextBackend()), 1);
            var (x, y) = (data.Table.Cat("c").ToColumnRef(), data.Table.Col<double>("y"));
            foreach (
                var layer in new LayerSpec[]
                {
                    new LineLayerSpec { X = x, Y = y },
                    new StepLayerSpec { X = x, Y = y },
                    new PointLayerSpec { X = x, Y = y },
                }
            )
            {
                var spec = data.Line() with { Theme = Theme.Light, Layers = [layer] };
                PerformanceAssert.DoesNotAllocate(
                    () =>
                    {
                        for (var i = 0; i < 5; i++)
                        {
                            _ = plan.Render(spec);
                        }
                    },
                    scenario: $"{layer.GetType().Name}, {count} categories"
                );
            }
        }
    }

    /// <summary>
    /// A step over categories does not turn across a break, and the categories just outside the view carry the line to the
    /// panel's edges (design §5.5.3, §10 R3e1 row, Issue #800 Decision 4).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 100 × 100 target without guides, y domain [0, 100], Band(0, 0); for the step, categories a to d with rows a 10,
    ///   b NaN, c 30, d 40; for the view, 10 categories of one row each, y = 10 · (number + 1), and a user's geom that reads
    ///   the bands.
    ///
    /// Steps:
    /// - Render the step After. Render a line over the 10 categories with the x view [2.25, 5.75].
    ///
    /// Expected:
    /// - The step: (12.5, 90) alone, then (62.5, 70), (87.5, 70), (87.5, 60): no turn from a to c.
    /// - The view: the points of categories 1 to 6 at their bands' middles, 1 and 6 outside the panel; none of 0, 7, 8, 9.
    /// </remarks>
    [Fact]
    public void Step_DoesNotTurnAcrossABreak_AndTheViewsNeighborsAreDrawn()
    {
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, Size, Size);
        using var y = Column.Wrap(new double[] { 10, double.NaN, 30, 40 });
        var t = DataTable.Create().Add("c", Column.Categorical(["a", "b", "c", "d"])).Add("y", y).Build();
        var step = new StepLayerSpec { X = t.Cat("c").ToColumnRef(), Y = t.Col<double>("y") };
        var list = plan.Render(Spec(t, step) with { ScaleX = Scale.Band(0, 0) });
        Assert.Equal([(new Vector2(62.5f, 70), new Vector2(87.5f, 70)), (new Vector2(87.5f, 70), new Vector2(87.5f, 60))], SegmentsOf(list, 0));

        using var ten = Column.Wrap(Enumerable.Range(0, 10).Select(i => 10.0 * (i + 1)).ToArray());
        var wide = DataTable.Create().Add("c", Column.Categorical([.. Enumerable.Range(0, 10).Select(i => (string?)$"k{i}")])).Add("y", ten).Build();
        var probe = new BandProbe(10);
        var spec = Spec(wide, new LineLayerSpec { X = wide.Cat("c").ToColumnRef(), Y = wide.Col<double>("y") }, new CustomLayerSpec(probe)) with
        {
            ScaleX = Scale.Band(0, 0),
        };
        _ = plan.Render(spec);
        var origin = plan.Panels[0].X.Origin;
        plan.SetViews([new PanelDomains(new ScaleRange(origin, 2.25 - origin, 5.75 - origin), ScaleRange.None, ScaleRange.None, ScaleRange.None)]);

        var segments = SegmentsOf(plan.Render(spec), 0);

        var points = segments.Select(s => s.Start).Append(segments[^1].End).ToArray();
        Assert.Equal(6, points.Length);
        for (var i = 0; i < 6; i++)
        {
            Close(probe.Starts[i + 1] + (probe.Width / 2), points[i].X);
            Close(100 - (10 * (i + 2)), points[i].Y);
        }

        Assert.True(points[0].X < 0 && points[^1].X > Size);
    }

    /// <summary>
    /// The compile refuses a stat on a categorical line or step, and a categorical line split by color into more than 2^24
    /// cells (design §5.5.3, §10 R3e1 row, Issue #800 Decision 4).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of 3 rows: x over 65,537 given categories, a color of 256 given categories, and y.
    ///
    /// Steps:
    /// - Render a line and a step with Smooth and with Density over the categories; a line split by the color.
    ///
    /// Expected:
    /// - ArgumentException each time; the last names the bound, 16777216 (2^24).
    /// </remarks>
    [Fact]
    public void Checks_RefuseStatsAndTooManyCells()
    {
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, Size, Size);
        using var y = Column.Wrap(new double[] { 1, 2, 3 });
        string[] xs = [.. Enumerable.Range(0, 65_537).Select(i => $"x{i}")];
        string[] colors = [.. Enumerable.Range(0, 256).Select(i => $"c{i}")];
        var t = DataTable
            .Create()
            .Add("x", Column.Categorical(["x0", "x1", "x2"], xs))
            .Add("k", Column.Categorical(["c0", "c1", "c2"], colors))
            .Add("y", y)
            .Build();
        var (x, v) = (t.Cat("x").ToColumnRef(), t.Col<double>("y"));
        foreach (StatSpec stat in new StatSpec[] { Stat.Smooth(1), Stat.Density() })
        {
            _ = Assert.Throws<ArgumentException>(() =>
                plan.Render(
                    Line(
                        t,
                        new LineLayerSpec
                        {
                            X = x,
                            Y = v,
                            Stat = stat,
                        }
                    )
                )
            );
            _ = Assert.Throws<ArgumentException>(() =>
                plan.Render(
                    Line(
                        t,
                        new StepLayerSpec
                        {
                            X = x,
                            Y = v,
                            Stat = stat,
                        }
                    )
                )
            );
        }

        var split = new LineLayerSpec
        {
            X = x,
            Y = v,
            ColorBy = t.Cat("k").ToColumnRef(),
        };
        Assert.Contains("16777216 (2^24)", Assert.Throws<ArgumentException>(() => plan.Render(Line(t, split))).Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The builder's Line, Step, and Point over categories make the spec's layers and check their columns as
    /// <c>Bar(CategoryRef, …)</c> does (design §4.9, §10 R3e1 row, Issue #800 Decision 1).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of a categorical column, a stored y, and a uniform column; another table of a categorical column.
    ///
    /// Steps:
    /// - Build each over the categories; call each with the default reference, the other table's column, and, for Line,
    ///   Step, and Bar, the uniform column as y.
    ///
    /// Expected:
    /// - The layers' X is the categorical column, Y the y, the step's mode the one given, the point a marker layer.
    ///   ArgumentException in each bad call, from all four alike.
    /// </remarks>
    [Fact]
    public void Builder_TakesCategoriesAsBarDoes()
    {
        using var y = Column.Wrap(new double[] { 1, 2, 3 });
        var t = DataTable.Create().Add("c", Column.Categorical(["a", "b", "a"])).Add("y", y).Add("u", Column.Uniform(0, 1, 3)).Build();
        var other = DataTable.Create().Add("c", Column.Categorical(["a", "b", "a"])).Build();
        var (c, v) = (t.Cat("c"), t.Col<double>("y"));

        var layers = Plot.Create(t).Line(c, v).Step(c, v, StepMode.Before).Point(c, v).Build().Layers;

        var line = Assert.IsType<LineLayerSpec>(layers[0]);
        var step = Assert.IsType<StepLayerSpec>(layers[1]);
        var point = Assert.IsType<PointLayerSpec>(layers[2]);
        Assert.Equal((c.ToColumnRef(), (ColumnRef)v), (line.X, line.Y));
        Assert.Equal((c.ToColumnRef(), (ColumnRef)v, StepMode.Before), (step.X, step.Y, step.Mode));
        Assert.Equal((c.ToColumnRef(), (ColumnRef)v), (point.X, point.Y));

        var u = t.Col<double>("u");
        foreach (var bad in new (CategoryRef X, ColumnRef<double> Y, bool Stored)[] { (default, v, false), (other.Cat("c"), v, false), (c, u, true) })
        {
            _ = Assert.Throws<ArgumentException>(() => Plot.Create(t).Bar(bad.X, bad.Y));
            _ = Assert.Throws<ArgumentException>(() => Plot.Create(t).Line(bad.X, bad.Y));
            _ = Assert.Throws<ArgumentException>(() => Plot.Create(t).Step(bad.X, bad.Y));
            if (!bad.Stored)
            {
                _ = Assert.Throws<ArgumentException>(() => Plot.Create(t).Point(bad.X, bad.Y));
            }
        }
    }

    /// <summary>
    /// A categorical line or step answers a hit test with the drawn point nearest the cursor, as a brute force over the drawn
    /// points finds it, in both modes, with bands wide and under a pixel; never a NaN row nor a step's turn (design §6.3,
    /// §10 R3e1 row, Issue #800 Decision 3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 100 × 100 target without guides, y domain [−10, 10]; 5 categories (bands 20 pixels wide) and 400 (a quarter pixel),
    ///   Band(0, 0); 2,000 seeded rows, the numbers mixed, NaN y every 7th row.
    ///
    /// Steps:
    /// - Render a line, then a step, and hit test a grid of 17 × 13 cursors in X mode and in XY mode with a radius of 6.
    ///
    /// Expected:
    /// - Each answer's row, x (the number), and y are those of the brute force: of the drawn points (each category's first,
    ///   least, greatest, and last row, or each pixel column's four, NaN y left out, at the band's middle or the column's),
    ///   the nearest in x and then in y in X mode, the nearest within the radius in XY mode, none when none is.
    /// </remarks>
    [Fact]
    public void Hit_AnswersTheNearestDrawnPoint()
    {
        const int Rows = 2_000;
        using var pool = new PlotWorkerPool(2);
        using var plan = TestPlans.Create(pool, Size, Size);
        var random = new Random(5);
        var values = Enumerable.Range(0, Rows).Select(i => i % 7 == 0 ? double.NaN : (random.NextDouble() * 18) - 9).ToArray();
        using var y = Column.Wrap(values);
        var hits = new Interaction.SeriesHit[4];
        foreach (var categories in new[] { 5, 400 })
        {
            var codes = Enumerable.Range(0, Rows).Select(_ => random.Next(categories)).ToArray();
            string[] names = [.. Enumerable.Range(0, categories).Select(c => $"k{c:000}")];
            var t = DataTable.Create().Add("c", Column.Categorical(codes.Select(c => (string?)names[c]).ToArray(), names)).Add("y", y).Build();
            var drawn = Drawn(categories, codes, values);
            var (x, v) = (t.Cat("c").ToColumnRef(), t.Col<double>("y"));
            foreach (
                var layer in new LayerSpec[]
                {
                    new LineLayerSpec { X = x, Y = v },
                    new StepLayerSpec { X = x, Y = v },
                }
            )
            {
                _ = plan.Render(Line(t, layer) with { ScaleX = Scale.Band(0, 0) });
                for (var i = 0; i < 17; i++)
                {
                    for (var j = 0; j < 13; j++)
                    {
                        var cursor = new Vector2(3.1f + (5.9f * i), 2.3f + (7.7f * j));
                        foreach (var mode in new[] { Interaction.HitMode.X, Interaction.HitMode.XY })
                        {
                            var found = plan.HitTest(0, 0, cursor, 6, mode, hits);
                            var expected = Nearest(drawn, cursor, mode, 6);
                            if (expected is not { } point)
                            {
                                Assert.Equal(0, found);
                                continue;
                            }

                            var hit = Assert.Single(hits[..found]);
                            Assert.Equal((point.Row, (double)codes[point.Row], values[point.Row]), (hit.Row, hit.X, hit.Y));
                        }
                    }
                }
            }
        }

        // The drawn points of the brute force, in the order of their numbers and then rows: each category's at its band's
        // middle, or each pixel column's four at the column's middle; y in pixels.
        static List<(double X, double Y, long Row)> Drawn(int categories, int[] codes, double[] values)
        {
            var points = new List<(double X, double Y, long Row)>();
            var perColumn = Math.Max(1, categories / Size);
            for (var group = 0; group < categories; group += perColumn)
            {
                var mine = Enumerable
                    .Range(0, codes.Length)
                    .Where(i => codes[i] >= group && codes[i] < group + perColumn)
                    .OrderBy(i => codes[i])
                    .ToArray();
                if (mine.Length == 0)
                {
                    continue;
                }

                var numbers = mine.Where(i => !double.IsNaN(values[i])).ToArray();
                var rows =
                    numbers.Length == 0
                        ? [mine[0], mine[^1]]
                        : new[] { mine[0], numbers.MinBy(i => values[i]), numbers.MaxBy(i => values[i]), mine[^1] };
                var along = perColumn == 1 ? (group + 0.5) * Size / categories : (group / perColumn) + 0.5;
                foreach (var row in rows.Distinct().Where(i => !double.IsNaN(values[i])).OrderBy(i => Array.IndexOf(mine, i)))
                {
                    points.Add((along, 50 - (values[row] * 5), row));
                }
            }

            return points;
        }

        static (double X, double Y, long Row)? Nearest(
            List<(double X, double Y, long Row)> points,
            Vector2 cursor,
            Interaction.HitMode mode,
            double radius
        )
        {
            (double X, double Y, long Row)? best = null;
            var (least, leastAcross) = (mode == Interaction.HitMode.X ? double.PositiveInfinity : radius, double.PositiveInfinity);
            foreach (var p in points)
            {
                var (dx, dy) = (Math.Abs(p.X - cursor.X), Math.Abs(p.Y - cursor.Y));
                var (d, across) = mode == Interaction.HitMode.X ? (dx, dy) : (Math.Sqrt((dx * dx) + (dy * dy)), 0);
                if (d < least || (mode == Interaction.HitMode.X && d == least && across < leastAcross))
                {
                    (best, least, leastAcross) = (p, d, across);
                }
            }

            return best;
        }
    }

    /// <summary>
    /// A point layer over categories of more than 131,072 rows is drawn from its index, each point at its band's middle, a
    /// row of no category left out; its hit's x is the number (design §5.5.2 "行 R3e1 のカテゴリの x", §10 R3e1 row, Issue
    /// #800 Decision 2).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 100 × 100 target without guides, y domain [0, 100]; 131,073 rows over 4 categories, the numbers mixed, every
    ///   10th row of no name; each row's y 10 · (number + 1); the default band and the band reversed; a user's geom that reads
    ///   the bands.
    ///
    /// Steps:
    /// - Render the points; hit test at each category's band middle and y in XY mode with a radius of 1.
    ///
    /// Expected:
    /// - The layer is on the index path; its runs hold 131,073 − 13,108 points (the rows of no name left out). Each hit is
    ///   the category's: x its number, y its value, drawn within 1e-3 pixels of the cursor.
    /// </remarks>
    [Fact]
    public void IndexPath_DrawsAtTheBandMiddles()
    {
        const int Rows = LayerPlan.MaxElements + 1;
        using var pool = new PlotWorkerPool(2);
        using var plan = TestPlans.Create(pool, Size, Size);
        var random = new Random(9);
        var codes = Enumerable.Range(0, Rows).Select(i => i % 10 == 0 ? -1 : random.Next(4)).ToArray();
        string[] names = ["a", "b", "c", "d"];
        using var y = Column.Wrap(codes.Select(c => 10.0 * (c + 1)).ToArray());
        var t = DataTable.Create().Add("c", Column.Categorical(codes.Select(c => c < 0 ? null : names[c]).ToArray(), names)).Add("y", y).Build();
        var hits = new Interaction.SeriesHit[4];
        foreach (var reverse in new[] { false, true })
        {
            var probe = new BandProbe(4);
            var spec = Spec(t, new PointLayerSpec { X = t.Cat("c").ToColumnRef(), Y = t.Col<double>("y") }, new CustomLayerSpec(probe)) with
            {
                ScaleX = Scale.Band() with { Reverse = reverse },
            };

            var list = plan.Render(spec);

            _ = Assert.IsType<IndexedPointPlan>(plan.Layers[0]);
            Assert.Equal(0, list.Markers.Length);
            Assert.Equal(codes.Count(c => c >= 0), list.ResidentRuns.ToArray().Sum(r => r.Count));
            for (var c = 0; c < 4; c++)
            {
                var cursor = new Vector2((float)(probe.Starts[c] + (probe.Width / 2)), Size - (10 * (c + 1)));
                var hit = Assert.Single(hits[..plan.HitTest(0, 0, cursor, 1, Interaction.HitMode.XY, hits)]);
                Assert.Equal(((double)c, 10.0 * (c + 1)), (hit.X, hit.Y));
                Assert.InRange(hit.Distance, 0, 1e-3);
            }
        }
    }

    /// <summary>
    /// The index path keeps a categorical x to 2^24 categories, the numbers a float holds exactly, and to the rows one array
    /// holds (design §5.5.2 "番号の列", §10 R3e1 row, Issue #800 Decision 5).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - None: a column of 2^24 categories holds 2^24 names (about 1 GB with its dictionary), so the check the compile runs on
    ///   a point layer of more than 131,072 rows over categories is called with the counts alone.
    ///
    /// Steps:
    /// - Check 2^24 categories and 2^24 + 1 over 1e9 rows.
    /// - Check 2^24 categories over Array.MaxLength rows and Array.MaxLength + 1.
    ///
    /// Expected:
    /// - 2^24 passes; 2^24 + 1 throws ArgumentException naming the layer and the bound.
    /// - Array.MaxLength rows pass; one more throws ArgumentException naming the layer and the bound.
    /// </remarks>
    [Fact]
    public void IndexPath_KeepsTheCategoriesToTwoToThe24()
    {
        LayerPlan.CheckIndexedCategories(1 << 24, 1_000_000_000, 3);
        LayerPlan.CheckIndexedCategories(1 << 24, Array.MaxLength, 3);

        var error = Assert.Throws<ArgumentException>(() => LayerPlan.CheckIndexedCategories((1 << 24) + 1, 1_000_000_000, 3));
        var rows = Assert.Throws<ArgumentException>(() => LayerPlan.CheckIndexedCategories(1 << 24, Array.MaxLength + 1L, 3));

        Assert.Contains("layer 3", error.Message, StringComparison.Ordinal);
        Assert.Contains("16777216 (2^24)", error.Message, StringComparison.Ordinal);
        Assert.Contains("layer 3", rows.Message, StringComparison.Ordinal);
        Assert.Contains($"at most {Array.MaxLength} rows", rows.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The statistics of an x range sum no categorical line or step, as they sum no rule or text (design §6.5 "統計", §10
    /// R3e1 row, Issue #800 Decision 6).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 100 × 100 target without guides; a line and a step over 3 categories; a line over a numeric x of the same rows.
    ///
    /// Steps:
    /// - Render each plot and read the statistics of an x range that holds every row.
    ///
    /// Expected:
    /// - None for the categorical plot; one series of 3 rows for the numeric one.
    /// </remarks>
    [Fact]
    public void Statistics_LeaveCategoricalLinesOut()
    {
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, Size, Size);
        using var x = Column.Wrap(new double[] { 10, 20, 30 });
        using var y = Column.Wrap(new double[] { 1, 2, 3 });
        var t = DataTable.Create().Add("c", Column.Categorical(["a", "b", "c"])).Add("x", x).Add("y", y).Build();
        var results = new Interaction.SeriesStatistics[4];
        var (c, v) = (t.Cat("c").ToColumnRef(), t.Col<double>("y"));

        _ = plan.Render(
            Line(t, new LineLayerSpec { X = c, Y = v }) with
            {
                Layers = [new LineLayerSpec { X = c, Y = v }, new StepLayerSpec { X = c, Y = v }],
            }
        );
        Assert.Equal(0, plan.Statistics(0, 0, new ScaleRange(0, -100, 100), results));

        _ = plan.Render(Spec(t, new LineLayerSpec { X = t.Col<double>("x"), Y = v }));
        Assert.Equal(1, plan.Statistics(0, 0, new ScaleRange(0, 0, 100), results));
        Assert.Equal(3, results[0].Count);
    }

    /// <summary>Returns a spec of the layer on the default band, y domain [−10, 10].</summary>
    private static PlotSpec Line(DataTable table, LayerSpec layer) =>
        Spec(table, layer) with
        {
            ScaleX = Scale.Band(),
            ScaleY = Scale.Linear().WithDomain(-10, 10),
        };

    /// <summary>Asserts a pass's cells against a brute force over the rows, sorted stably by number.</summary>
    private static void AssertCells(CategoricalColumn x, double[] values, int[] rows, long start, CategoryCells cells)
    {
        var sorted = rows.OrderBy(i => x.GetCode(i)).ToArray();
        for (var c = 0; c < x.CategoryCount; c++)
        {
            var mine = sorted.Where(i => x.GetCode(i) == c).ToArray();
            var numbers = mine.Where(i => !double.IsNaN(values[i])).ToArray();
            var expected = (Func<int, long>)(i => i < 0 ? -1 : Array.IndexOf(rows, i));
            var (first, last) = mine.Length == 0 ? (-1, -1) : (mine[0], mine[^1]);
            var (min, max) = numbers.Length == 0 ? (-1, -1) : (numbers.MinBy(i => values[i]), numbers.MaxBy(i => values[i]));
            Assert.Equal(
                (expected(first), expected(last), expected(min), expected(max)),
                (Rank(cells.FirstRow[c]), Rank(cells.LastRow[c]), Rank(cells.MinRow[c]), Rank(cells.MaxRow[c]))
            );
            Assert.Equal((Value(first), Value(last), Value(min), Value(max)), (cells.First[c], cells.Last[c], cells.Min[c], cells.Max[c]));
        }

        long Rank(long row) => row < 0 ? -1 : row - start;

        double Value(int row) => row < 0 ? double.NaN : values[row];
    }

    /// <summary>
    /// Returns a table of n categories of the given rows, the numbers mixed; each category's first row 1, then −5, then 5,
    /// and its last row 2, the rows between in (−1, 1).
    /// </summary>
    private static CategoryTable Mixed(int categories, int rows)
    {
        var random = new Random(rows);
        var codes = Enumerable.Range(0, rows).Select(i => i % categories).ToArray();
        random.Shuffle(codes.AsSpan(categories * 4, rows - (categories * 8)));
        var values = Enumerable.Range(0, rows).Select(_ => (random.NextDouble() * 1.8) - 0.9).ToArray();
        for (var c = 0; c < categories; c++)
        {
            (values[c], values[categories + c], values[(2 * categories) + c], values[rows - categories + c]) = (1, -5, 5, 2);
        }

        string[] names = [.. Enumerable.Range(0, categories).Select(c => $"k{c:00000}")];
        var y = Column.Wrap(values);
        return new CategoryTable(
            DataTable.Create().Add("c", Column.Categorical(codes.Select(c => names[c]).ToArray<string?>(), names)).Add("y", y).Build(),
            y
        );
    }

    /// <summary>Returns points over 4 categories with y 10, 20, 30, 40 and a row of no name, y domain [0, 100].</summary>
    private static PointsTable Points4()
    {
        var y = Column.Wrap(new double[] { 10, 20, 70, 30, 40 });
        string?[] names = ["a", "b", null, "c", "d"];
        var t = DataTable.Create().Add("c", Column.Categorical(names)).Add("y", y).Build();
        return new PointsTable(
            Spec(t, new PointLayerSpec { X = t.Cat("c").ToColumnRef(), Y = t.Col<double>("y") }) with
            {
                ScaleX = Scale.Band(),
            },
            y
        );
    }

    /// <summary>A table over categories and the Y column it owns.</summary>
    private sealed class CategoryTable(DataTable table, Column<double> y) : IDisposable
    {
        public DataTable Table { get; } = table;

        /// <summary>Returns a spec of a line over the categories.</summary>
        public PlotSpec Line() =>
            CategoryLinePlanTests.Line(Table, new LineLayerSpec { X = Table.Cat("c").ToColumnRef(), Y = Table.Col<double>("y") });

        public void Dispose() => y.Dispose();
    }

    /// <summary>A spec of points and the Y column it owns.</summary>
    private sealed class PointsTable(PlotSpec spec, Column<double> y) : IDisposable
    {
        public PlotSpec Spec { get; } = spec;

        public void Dispose() => y.Dispose();
    }

    /// <summary>A geom that reads its frame's bands.</summary>
    private sealed class BandProbe(int count) : IGeom
    {
        public double[] Starts { get; } = new double[count];

        public double Width { get; private set; }

        public void Learn(GeomRanges ranges) { }

        public void Record(GeomFrame frame, RenderList list)
        {
            for (var i = 0; i < Starts.Length; i++)
            {
                Starts[i] = frame.BandX(i);
            }

            Width = frame.BandWidth;
        }
    }
}
