using System.Numerics;
using HyperPlot.Rendering;
using HyperPlot.Testing;
using static HyperPlot.Tests.GeomTesting;

namespace HyperPlot.Tests;

/// <summary>Lines, steps, and points over a categorical x of row R3e1 (design §4.2, §5.5.3, §10 R3e1 row, Issue #504).</summary>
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
