using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;
using static HyperPlot.Tests.GeomTesting;

namespace HyperPlot.Tests;

/// <summary>
/// The Group of lines and steps (design §4.1, §5.5.3, row R3g): a layer split into any number of series of one look. The
/// reference is the same plot written with one layer a series, over columns of that series' rows alone.
/// </summary>
public sealed class GroupTests
{
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>
    /// A grouped layer records what as many layers of one series record, in the groups' order (design §5.5.3): past 256 groups,
    /// with the rows of a group together or apart, with rows of a missing group, and with more rows a series than M4 draws.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 100 × 100 target without guides and learned domains. 300 groups of 20 rows, or 3 of 1,500 (4W = 400), seeded values
    ///   with some NaN; the rows in runs, in runs with rows of no group between them, mixed row by row, or mixed with every
    ///   7th row of no group. The rows of no group hold y far outside the others'.
    ///
    /// Steps:
    /// - Render a line and a step of each mode over a stored x, a line over an evenly spaced x when mixed, and a line and a
    ///   step over 8 categories; render the reference of one layer a group in the first palette color.
    ///
    /// Expected:
    /// - The same records. The rows are gathered when mixed only, and a layer over a numeric x builds one pyramid.
    /// </remarks>
    [Theory]
    [InlineData(300, 20, "runs")]
    [InlineData(300, 20, "gaps")]
    [InlineData(300, 20, "mixed")]
    [InlineData(300, 20, "missing")]
    [InlineData(3, 1500, "runs")]
    [InlineData(3, 1500, "mixed")]
    public void Group_RecordsAsALayerASeries(int groups, int rows, string order)
    {
        using var pool = new PlotWorkerPool(2);
        using var data = new Data(groups, rows, order);
        string[] kinds = ["line", "after", "before", "middle", "category line", "category step"];
        if (order is "mixed" or "missing")
        {
            kinds = [.. kinds, "uniform"];
        }

        foreach (var kind in kinds)
        {
            using var plan = TestPlans.Create(pool, Size, Size);
            using var reference = TestPlans.Create(pool, Size, Size);
            var x =
                kind.StartsWith("category", StringComparison.Ordinal) ? "c"
                : kind == "uniform" ? "u"
                : "x";
            var actual = plan.Render(data.Spec(x, Data.Layer(kind, data.Table, x, "y").Grouped(data.Group)));
            var expected = reference.Render(data.Reference(kind, x, byColor: false));
            AssertSameList(expected, actual);
            var layer = Assert.IsType<GroupPlan>(plan.Layers[0]);
            Assert.Equal((groups, order is "mixed" or "missing"), (layer.SeriesCount, layer.Gathered));
            Assert.Equal(x == "c" ? 0 : 1, plan.PyramidsBuilt);
        }
    }

    /// <summary>
    /// A series whose rows lie together over the end of a chunk is one run, read in place (design §5.5.3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 3 groups in runs of 360,000 rows; the third lies over row 2^20, the first chunk's end.
    ///
    /// Steps:
    /// - Render the grouped line, and one layer a group over arrays of its rows alone.
    ///
    /// Expected:
    /// - The same records; nothing was gathered.
    /// </remarks>
    [Fact]
    public void Runs_OverAChunksEnd_AreReadInPlace()
    {
        using var pool = new PlotWorkerPool(2);
        var random = new Random(5);
        int[] starts = [0, 360_000, 720_000, 1_080_000];
        var (parts, codes) = (new List<(double[] X, double[] Y)>(), new List<string?>());
        for (var g = 0; g < 3; g++)
        {
            var count = starts[g + 1] - starts[g];
            parts.Add(
                ([.. Enumerable.Range(0, count).Select(i => 100.0 * i / count)], [.. Enumerable.Range(0, count).Select(_ => random.NextDouble())])
            );
            codes.AddRange(Enumerable.Repeat<string?>($"g{g}", count));
        }

        using var x = Column.Wrap(parts.SelectMany(p => p.X).ToArray());
        using var y = Column.Wrap(parts.SelectMany(p => p.Y).ToArray());
        var table = DataTable.Create().Add("x", x).Add("y", y).Add("g", Column.Categorical([.. codes])).Build();
        var spec = new PlotSpec
        {
            Theme = TestPlans.Bare,
            Data = table,
            Layers = [new LineLayerSpec { X = table.Col<double>("x"), Y = table.Col<double>("y") }.Grouped(table.Cat("g").ToColumnRef())],
            ScaleX = Scale.Linear(),
            ScaleY = Scale.Linear(),
        };
        using var plan = TestPlans.Create(pool, Size, Size);
        var actual = plan.Render(spec);

        var alone = DataTable.Create();
        var own = new List<Column<double>>();
        for (var g = 0; g < 3; g++)
        {
            var (ownX, ownY) = (Column.Wrap(parts[g].X), Column.Wrap(parts[g].Y));
            own.AddRange([ownX, ownY]);
            _ = alone.Add($"x{g}", ownX).Add($"y{g}", ownY);
        }

        var built = alone.Build();
        var first = new StrokeSpec(Palettes.Tab10[0]);
        using var reference = TestPlans.Create(pool, Size, Size);
        var expected = reference.Render(
            spec with
            {
                Data = built,
                Layers =
                [
                    .. Enumerable
                        .Range(0, 3)
                        .Select(g => new LineLayerSpec
                        {
                            X = built.Col<double>($"x{g}"),
                            Y = built.Col<double>($"y{g}"),
                            Style = first,
                        }),
                ],
            }
        );
        AssertSameList(expected, actual);
        Assert.False(Assert.IsType<GroupPlan>(plan.Layers[0]).Gathered);
        own.ForEach(c => c.Dispose());
    }

    /// <summary>
    /// With ColorBy too, each pair of a color category and a group that has rows is a series in its color, drawn in the order
    /// of the colors and then of the groups (design §4.1).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 40 groups of 36 rows in runs, mixed, or mixed with rows of no group. The color of a row is one of 3 by its group, or by its row, so that a group has
    ///   rows of every color; or missing for every 4th row of a group.
    ///
    /// Steps:
    /// - Render the line of both columns, and the reference of one layer a pair in Palette[color], the first of a color named
    ///   in the legend by its category.
    ///
    /// Expected:
    /// - The same records, the legend included.
    /// </remarks>
    [Theory]
    [InlineData("runs", "group")]
    [InlineData("mixed", "group")]
    [InlineData("runs", "row")]
    [InlineData("mixed", "row")]
    [InlineData("mixed", "missing")]
    [InlineData("missing", "row")]
    public void ColorByWithGroup_IsASeriesAPair(string order, string color)
    {
        using var pool = new PlotWorkerPool(2);
        using var data = new Data(40, 36, order, color);
        using var plan = TestPlans.Create(pool, Size, Size);
        using var reference = TestPlans.Create(pool, Size, Size);
        var layer = Data.Layer("line", data.Table, "x", "y") with { ColorBy = data.Color };
        var actual = plan.Render(data.Spec("x", layer.Grouped(data.Group)));
        var expected = reference.Render(data.Reference("line", "x", byColor: true));
        AssertSameList(expected, actual);
        Assert.Equal(expected.Texts.ToArray(), actual.Texts.ToArray());
        Assert.Equal(color == "group" ? 40 : 120, Assert.IsType<GroupPlan>(plan.Layers[0]).SeriesCount);
    }

    /// <summary>
    /// The compile refuses a Group it does not split by, and the builder one on a geom that is not split into lines (design
    /// §4.1); a table that grows has no categorical column until row C5, so no group can name one.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of 60 rows with numbers and categories, one of 257 categories, one of 5 rows, and an appendable table.
    ///
    /// Steps:
    /// - Render a line whose Group is the default, another table's, and a column of numbers; one with a Group and a moving
    ///   average, and one with a Group and a ColorBy of 257 categories. Call Group on rules, segments,
    ///   error bars, a density, and a moving average. Ask the appendable table for a category.
    ///
    /// Expected:
    /// - ArgumentException each time, naming the Group; the 257 colors are still refused by ColorBy's limit, whose message
    ///   names the Group and promises no density.
    /// </remarks>
    [Fact]
    public void Checks_RefuseWhatIsNotAGroup()
    {
        using var pool = new PlotWorkerPool(1);
        using var data = new Data(3, 20, "mixed");
        var t = data.Table;
        var line = Data.Layer("line", t, "x", "y");
        using var few = Column.Wrap(new double[60]);
        var wide = DataTable
            .Create()
            .Add("x", few)
            .Add("y", few)
            .Add(
                "many",
                Column.Categorical(Enumerable.Range(0, 60).Select(i => (string?)$"{i}").ToArray(), [.. Enumerable.Range(0, 257).Select(i => $"{i}")])
            )
            .Build();
        var other = DataTable.Create().Add("g", Column.Categorical(["a", "b", "c", "a", "b"])).Build();
        LayerSpec[] refused =
        [
            line.Grouped(default(ColumnRef)),
            line.Grouped(other.Cat("g").ToColumnRef()),
            line.Grouped(t.Col<double>("x")),
            (line with { Stat = Stat.Smooth(5) }).Grouped(data.Group),
        ];
        foreach (var layer in refused)
        {
            using var plan = TestPlans.Create(pool, Size, Size);
            var error = Assert.ThrowsAny<ArgumentException>(() => plan.Render(Spec(t, layer)));
            Assert.Contains("Group", error.Message, StringComparison.Ordinal);
        }

        using var limited = TestPlans.Create(pool, Size, Size);
        var many = wide.Cat("many");
        var limit = Assert.Throws<ArgumentException>(() =>
            limited.Render(Plot.Create(wide).Line(wide.Col<double>("x"), wide.Col<double>("y"), l => l.ColorBy(many).Group(many)).Build())
        );
        Assert.Contains("257", limit.Message, StringComparison.Ordinal);
        Assert.Contains("Group", limit.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("density", limit.Message, StringComparison.Ordinal);

        var (x, y) = (t.Col<double>("x"), t.Col<double>("y"));
        Action<LineBuilder> grouped = l => l.Group(t.Cat("g"));
        Action<PlotBuilder>[] calls =
        [
            p => p.VRule(x, grouped),
            p => p.HRule(y, grouped),
            p => p.Segment(x, y, x, y, grouped),
            p => p.ErrorBar(x, y, y, configure: grouped),
            p => p.Density(x, configure: grouped),
            p => p.Smooth(x, y, 5, configure: grouped),
            p => p.Line(x, y, l => l.Group(other.Cat("g"))),
        ];
        foreach (var call in calls)
        {
            _ = Assert.ThrowsAny<ArgumentException>(() => call(Plot.Create(t)));
        }

        using var growing = AppendableTable.Create().Add<double>("x").Build();
        _ = Assert.Throws<ArgumentException>(() => growing.Table.Cat("x"));
    }

    /// <summary>
    /// The series over a categorical x hold a cell a category each, and past 2^24 cells the compile refuses the layer (design
    /// §5.5.3): the series that have rows count, not the categories no row uses.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300 rows of 300 groups, over an x of 60,000 categories, 1.8e7 cells in all; the same x with 2 groups used out of 300.
    ///
    /// Steps:
    /// - Render both.
    ///
    /// Expected:
    /// - The first throws an ArgumentException that names 60,000, 300, and the limit; the second draws 2 series.
    /// </remarks>
    [Fact]
    public void CategoricalX_LimitsTheCells()
    {
        using var pool = new PlotWorkerPool(1);
        var names = Enumerable.Range(0, 300).Select(i => $"{i}").ToArray();
        using var y = Column.Wrap(new double[300]);
        var x = Column.Categorical([.. names.Select(n => (string?)n)], [.. Enumerable.Range(0, 60_000).Select(i => $"{i}")]);
        var t = DataTable
            .Create()
            .Add("x", x)
            .Add("y", y)
            .Add("g", Column.Categorical([.. names.Select(n => (string?)n)], names))
            .Add("two", Column.Categorical([.. Enumerable.Range(0, 300).Select(i => (string?)names[i % 2])], names))
            .Build();
        PlotSpec Of(string group) => Plot.Create(t).Line(t.Cat("x"), t.Col<double>("y"), l => l.Group(t.Cat(group))).ScaleX(Scale.Band()).Build();

        using var plan = TestPlans.Create(pool, Size, Size);
        var error = Assert.Throws<ArgumentException>(() => plan.Render(Of("g")));
        Assert.All(["60000", "300", "16777216"], part => Assert.Contains(part, error.Message, StringComparison.Ordinal));
        using var drawn = TestPlans.Create(pool, Size, Size);
        _ = drawn.Render(Of("two"));
        Assert.Equal(2, Assert.IsType<GroupPlan>(drawn.Layers[0]).SeriesCount);
    }

    /// <summary>
    /// The legend shows a grouped layer as the line it is, and never its groups (design §4.6, Issue #840 Decision 13); with
    /// ColorBy it lists the color categories.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 12 groups in 3 colors; the light theme's legend beside a bare panel.
    ///
    /// Steps:
    /// - Render a labeled line without and with the Group, and one with ColorBy, without and with the Group.
    ///
    /// Expected:
    /// - The same texts with and without the Group: the label alone, or the 3 colors.
    /// </remarks>
    [Fact]
    public void Legend_DoesNotListTheGroups()
    {
        using var pool = new PlotWorkerPool(1);
        using var data = new Data(12, 10, "mixed", "group");
        var line = Data.Layer("line", data.Table, "x", "y") with { Label = "load" };
        Assert.Equal(["load"], TextsOf(line));
        Assert.Equal(["load"], TextsOf(line.Grouped(data.Group)));
        Assert.Equal(["k0", "k1", "k2"], TextsOf(line with { ColorBy = data.Color }));
        Assert.Equal(["k0", "k1", "k2"], TextsOf((line with { ColorBy = data.Color }).Grouped(data.Group)));

        string[] TextsOf(LayerSpec layer)
        {
            using var plan = TestPlans.Create(pool, Size, Size);
            return [.. plan.Render(Spec(data.Table, layer)).Texts.ToArray().Select(text => text.Text)];
        }
    }

    /// <summary>
    /// A hit test answers for each group with the plot's table's row, numbered by the group, or by the color times the groups
    /// plus the group (design §6.3): as the layers of one series each answer.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 40 groups of 36 rows, in runs or mixed, with rows of no group; without colors, and with 3.
    ///
    /// Steps:
    /// - Hit test 20 seeded cursors with X, and with XY and a radius of 12 pixels, on the grouped layer and on the reference.
    ///
    /// Expected:
    /// - As many hits; each of the same x, y, and distance as the reference's layer of its series, and of a row that holds them
    ///   and belongs to its group and color. XY finds some.
    /// </remarks>
    [Theory]
    [InlineData("gaps", false)]
    [InlineData("missing", false)]
    [InlineData("runs", true)]
    [InlineData("missing", true)]
    public void Hits_AnswerTheRowOfEachSeries(string order, bool colored)
    {
        using var data = new Data(40, 36, order, colored ? "row" : null);
        var layer = Data.Layer("line", data.Table, "x", "y") with { ColorBy = colored ? data.Color : null };
        using var engine = Drawn(data.Spec("x", layer.Grouped(data.Group)));
        using var reference = Drawn(data.Reference("line", "x", colored));
        var keys = data.Series(colored).Select(s => s.Key).ToArray();
        var (hits, expected) = (new SeriesHit[256], new SeriesHit[256]);
        var random = new Random(5);
        var seen = 0;
        for (var i = 0; i < 40; i++)
        {
            var cursor = new Vector2(random.NextSingle() * 640, random.NextSingle() * 360);
            var mode = i % 2 == 0 ? HitMode.X : HitMode.XY;
            var count = engine.HitTest(cursor, 12, mode, hits);
            Assert.Equal(reference.HitTest(cursor, 12, mode, expected), count);
            for (var h = 0; h < count; h++)
            {
                var (hit, other) = (hits[h], expected[h]);
                Assert.Equal((0, keys[other.Layer], other.X, other.Y, other.Distance), (hit.Layer, hit.Series, hit.X, hit.Y, hit.Distance));
                Assert.Equal((hit.X, hit.Y), (data.X[hit.Row], data.Y[hit.Row]));
                Assert.Equal(hit.Series, data.KeyOf((int)hit.Row, colored));
                Assert.False(hit.Derived);
                seen += mode == HitMode.XY ? 1 : 0;
            }
        }

        Assert.True(seen > 0);
    }

    /// <summary>
    /// A selection holds the rows of the plot's table that lie in it and belong to a group (design §6.4), and its highlight
    /// draws the series' lines again.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 40 groups of 30 rows, in runs, in runs with rows of no group between them, or mixed with them.
    ///
    /// Steps:
    /// - Select an x range, then a rectangle, over the grouped line. Draw after the x range.
    ///
    /// Expected:
    /// - The rows a loop over the table finds. The highlight's list holds as many polylines, of width 2, as the reference's.
    /// </remarks>
    [Theory]
    [InlineData("runs")]
    [InlineData("gaps")]
    [InlineData("missing")]
    public async Task Selection_HoldsTheRowsOfTheGroups(string order)
    {
        using var data = new Data(40, 30, order);
        var spec = data.Spec("x", Data.Layer("line", data.Table, "x", "y").Grouped(data.Group));
        using var engine = Drawn(spec, out var backend);
        using var reference = Drawn(data.Reference("line", "x", byColor: false), out var referenceBackend);
        foreach (var rectangle in new[] { false, true })
        {
            var (x, y) = (ViewRange.FromValues(20.0, 60.0), ViewRange.FromValues(30.0, 70.0));
            var selection = rectangle ? Selection2D.Rectangle(Panel, x, y) : Selection2D.XRange(Panel, x);
            engine.Select(selection);
            var rows = await engine.SelectedRowsAsync(0, 0);
            var expected = Enumerable
                .Range(0, data.X.Length)
                .Where(i => data.KeyOf(i, false) >= 0 && data.X[i] is >= 20 and <= 60 && (!rectangle || data.Y[i] is >= 30 and <= 70))
                .ToArray();
            Assert.NotEmpty(expected);
            Assert.Equal(expected.Length, rows.Count);
            Assert.All(expected, i => Assert.True(rows.Contains(i)));
            Assert.False(rows.Derived);
            if (!rectangle)
            {
                reference.Select(selection);
                engine.RenderFrame();
                reference.RenderFrame();
                Assert.Equal(referenceBackend.LastList!.Segments.ToArray(), backend.LastList!.Segments.ToArray());
                Assert.Equal(40, backend.LastList.Polylines.ToArray().Count(p => p.Style.Width == 2));
            }
        }
    }

    /// <summary>
    /// A new look, and new values of a column, are drawn without making the series again, and another Group makes them again
    /// (design §4.8).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300 groups of 20 rows, mixed; a waiting plan that drew them.
    ///
    /// Steps:
    /// - Render the layer 3 DIPs wide; double the y and invalidate it, and render; name the colors as the Group, and render.
    ///
    /// Expected:
    /// - Every polyline 3 wide, over the same layer; the records of a fresh plan of the new values, over the same layer; 3
    ///   series, over another.
    /// </remarks>
    [Fact]
    public void Changes_KeepOrRemakeTheSeries()
    {
        using var pool = new PlotWorkerPool(2);
        using var data = new Data(300, 20, "mixed", "row");
        using var plan = TestPlans.Create(pool, Size, Size);
        var line = Data.Layer("line", data.Table, "x", "y").Grouped(data.Group);
        _ = plan.Render(data.Spec("x", line));
        var layer = plan.Layers[0];
        var wide = data.Spec("x", (LineLayerSpec)line with { Style = new StrokeSpec(null, 3) });
        Assert.All(plan.Render(wide).Polylines.ToArray(), p => Assert.Equal(3, p.Style.Width));
        Assert.Same(layer, plan.Layers[0]);

        data.DoubleY();
        using var fresh = TestPlans.Create(pool, Size, Size);
        AssertSameList(fresh.Render(wide), plan.Render(wide));
        Assert.Same(layer, plan.Layers[0]);

        _ = plan.Render(data.Spec("x", line.Grouped(data.Color)));
        Assert.Equal(3, Assert.IsType<GroupPlan>(plan.Layers[0]).SeriesCount);
    }

    /// <summary>
    /// Once warm, a plot of 300 series drawn over views that move allocates nothing (design §4.8, invariant 3), whether its
    /// rows are in runs or gathered, with colors, as steps, and over categories.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300 groups of 20 rows; 640 × 360 pixels, the light theme; 8 views of x that move by a tenth of their width.
    ///
    /// Steps:
    /// - Render each view twice, then, counting the bytes, all of them 3 times.
    ///
    /// Expected:
    /// - 0 bytes on this thread.
    /// </remarks>
    [Theory]
    [InlineData("runs", "line", false)]
    [InlineData("mixed", "line", true)]
    [InlineData("mixed", "after", false)]
    [InlineData("mixed", "category line", false)]
    public void Warm_AllocatesNothing(string order, string kind, bool colored)
    {
        using var pool = new PlotWorkerPool(1);
        using var data = new Data(300, 20, order, colored ? "row" : null);
        var x = kind == "category line" ? "c" : "x";
        var layer = Data.Layer(kind, data.Table, x, "y") with { ColorBy = colored ? data.Color : null };
        var spec = data.Spec(x, layer.Grouped(data.Group)) with { Theme = Theme.Light };
        using var plan = new PlotPlan(pool, 640, 360, new TextEngine(new FakeTextBackend()), 1);
        PlotSpec[] turns =
        [
            .. Enumerable
                .Range(0, 8)
                .Select(i =>
                    spec with
                    {
                        ScaleX = x == "c" ? spec.ScaleX : Scale.Linear().WithDomain(20 + (3 * i), 50 + (3 * i)),
                        ScaleY = Scale.Linear().WithDomain(0, 100 + i),
                    }
                ),
        ];
        foreach (var turn in turns)
        {
            _ = plan.Render(turn);
            _ = plan.Render(turn);
        }

        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var i = 0; i < 3 * turns.Length; i++)
            {
                _ = plan.Render(turns[i % turns.Length]);
            }
        });
    }

    /// <summary>
    /// A grouped line in three dimensions is a line a group (design §13.2, row K1): the z goes with the x and the y when the
    /// rows are gathered, its axis learns the rows of the groups, and a new version of it is drawn.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 5 groups of 40 rows of seeded x, y, and z with some NaN in z; the rows in runs, in runs with rows of no group between
    ///   them, mixed row by row, or mixed with every 6th row of no group. The rows of no group hold a z of 1,000, the others'
    ///   lie in [0, 1]. Learned domains.
    ///
    /// Steps:
    /// - Render the grouped line, and one line a group over arrays of its rows alone. Then halve half of the z values of the
    ///   wrapped array, invalidate the column, and render both again.
    ///
    /// Expected:
    /// - The same segments and the same number of lines, both times; the segments differ between the two times.
    /// </remarks>
    [Theory]
    [InlineData("runs")]
    [InlineData("gaps")]
    [InlineData("mixed")]
    [InlineData("missing")]
    public void Group_InThreeDimensions_RecordsAsALayerASeries(string order)
    {
        const int Groups = 5;
        const int Rows = 40;
        var random = new Random(866);
        var group = new List<int>();
        for (var i = 0; i < Groups * Rows; i++)
        {
            group.Add(order is "runs" or "gaps" ? i / Rows : (i * 7) % Groups);
            if ((order == "gaps" && i % Rows == Rows - 1) || (order == "missing" && i % 6 == 5))
            {
                group.Add(-1);
            }
        }

        double[] xs = [.. group.Select(_ => random.NextDouble())];
        double[] ys = [.. group.Select(_ => random.NextDouble())];
        double[] zs =
        [
            .. group.Select(
                (g, i) =>
                    g < 0 ? 1000
                    : i % 17 == 3 ? double.NaN
                    : random.NextDouble()
            ),
        ];
        using var x = Column.Wrap(xs);
        using var y = Column.Wrap(ys);
        using var z = Column.Wrap(zs);
        var names = Column.Categorical([.. group.Select(g => g < 0 ? null : $"g{g}")]);
        var table = DataTable.Create().Add("x", x).Add("y", y).Add("z", z).Add("g", names).Build();
        var spec = Plot.Create(table)
            .Line(table.Col<double>("x"), table.Col<double>("y"), table.Col<double>("z"), l => l.Group(table.Cat("g")))
            .Coord(Coord.Cartesian3D())
            .Theme(TestPlans.Bare)
            .Build();
        using var pool = new PlotWorkerPool(2);
        using var plan = TestPlans.Create(pool, Size, Size);
        var first = Same();
        for (var i = 0; i < zs.Length; i += 2)
        {
            zs[i] = group[i] < 0 ? zs[i] : zs[i] / 2;
        }

        z.Invalidate();
        Assert.NotEqual(first, Same());

        // Renders both and returns the segments, once they are found to be the same.
        Segment3DRecord[] Same()
        {
            var list = plan.Render(spec);
            Segment3DRecord[] actual = [.. list.Segments3D];
            var lines = list.Polylines3D.Length;
            Assert.IsType<GroupPlan>(Assert.Single(plan.Layers));

            var owned = new List<Column<double>>();
            var parts = DataTable.Create();
            for (var g = 0; g < Groups; g++)
            {
                foreach (var (name, values) in new[] { ("x", xs), ("y", ys), ("z", zs) })
                {
                    owned.Add(Column.Wrap(values.Where((_, i) => group[i] == g).ToArray()));
                    parts = parts.Add($"{name}{g}", owned[^1]);
                }
            }

            var own = parts.Build();
            var builder = Plot.Create(own).Coord(Coord.Cartesian3D()).Theme(TestPlans.Bare);
            for (var g = 0; g < Groups; g++)
            {
                builder = builder.Line(own.Col<double>($"x{g}"), own.Col<double>($"y{g}"), own.Col<double>($"z{g}"));
            }

            using var reference = TestPlans.Create(pool, Size, Size);
            var expected = reference.Render(builder.Build());
            Assert.Equal(expected.Segments3D.ToArray(), actual);
            Assert.Equal(expected.Polylines3D.Length, lines);
            owned.ForEach(c => c.Dispose());
            return actual;
        }
    }

    private static PlotEngine Drawn(PlotSpec spec) => Drawn(spec, out _);

    private static PlotEngine Drawn(PlotSpec spec, out NullBackend backend)
    {
        backend = new NullBackend();
        var engine = new PlotEngine(backend, 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(spec);
        engine.RenderFrame();
        return engine;
    }

    /// <summary>
    /// Rows of groups, seeded: x increasing over the rows of a group, y in [0, 100] with a NaN now and then, an evenly spaced u,
    /// and 8 categories c; and the reference tables of one series each, found by a loop over the rows.
    /// </summary>
    private sealed class Data : IDisposable
    {
        private readonly List<IDisposable> _owned = [];
        private readonly string?[] _c;
        private readonly int[] _group;
        private readonly int[] _color;
        private readonly int _groups;
        private readonly Column<double> _y;

        public Data(int groups, int rows, string order, string? color = null)
        {
            _groups = groups;
            var random = new Random((groups * 31) + rows);
            var group = new List<int>();
            for (var i = 0; i < groups * rows; i++)
            {
                group.Add(order is "runs" or "gaps" ? i / rows : (i * 7) % groups);
                if ((order == "gaps" && i % rows == rows - 1) || (order == "missing" && i % 6 == 5))
                {
                    group.Add(-1);
                }
            }

            _group = [.. group];
            var n = _group.Length;
            var together = order is "runs" or "gaps";
            var met = new int[groups];
            var place = new int[n];
            X = new double[n];
            for (var i = 0; i < n; i++)
            {
                place[i] = _group[i] < 0 ? i % rows : met[_group[i]]++;
                X[i] =
                    _group[i] < 0 ? -500
                    : together ? (place[i] + 0.5) * 100 / rows
                    : (i + 0.5) * 100 / n;
            }

            Y =
            [
                .. Enumerable
                    .Range(0, n)
                    .Select(i =>
                        _group[i] < 0 ? 5000 + i
                        : random.Next(40) == 0 ? double.NaN
                        : random.NextDouble() * 100
                    ),
            ];
            _c = [.. Enumerable.Range(0, n).Select(_ => (string?)$"c{random.Next(8)}")];

            // By the row, a group has as many rows of each color, which lie together when the group's do.
            _color =
            [
                .. Enumerable
                    .Range(0, n)
                    .Select(i =>
                        color switch
                        {
                            "row" => together ? place[i] * 3 / rows : place[i] % 3,
                            "missing" => place[i] % 4 == 3 ? -1 : place[i] % 4,
                            _ => Math.Max(_group[i], 0) % 3,
                        }
                    ),
            ];
            _y = Own([.. Y]);
            Table = DataTable
                .Create()
                .Add("x", Own([.. X]))
                .Add("y", _y)
                .Add("u", Column.Uniform(3, 0.5, n))
                .Add("c", Column.Categorical(_c, CategoryNames))
                .Add("g", Column.Categorical([.. _group.Select(g => g < 0 ? null : $"g{g}")], [.. Enumerable.Range(0, groups).Select(g => $"g{g}")]))
                .Add("k", Column.Categorical([.. _color.Select(k => k < 0 ? null : $"k{k}")], ["k0", "k1", "k2"]))
                .Build();
        }

        public DataTable Table { get; }

        public double[] X { get; }

        public double[] Y { get; }

        public ColumnRef Group => Table.Cat("g").ToColumnRef();

        public ColumnRef Color => Table.Cat("k").ToColumnRef();

        private static string[] CategoryNames => [.. Enumerable.Range(0, 8).Select(i => $"c{i}")];

        /// <summary>Returns the number of a row's series, or −1.</summary>
        public int KeyOf(int row, bool byColor) =>
            _group[row] < 0 || (byColor && _color[row] < 0) ? -1 : _group[row] + (byColor ? _color[row] * _groups : 0);

        /// <summary>Returns the series that have rows, in the order they are drawn, with their rows.</summary>
        public (int Key, int[] Rows)[] Series(bool byColor) =>
            [
                .. Enumerable
                    .Range(0, _group.Length)
                    .Where(i => KeyOf(i, byColor) >= 0)
                    .GroupBy(i => KeyOf(i, byColor))
                    .OrderBy(s => s.Key)
                    .Select(s => (s.Key, s.ToArray())),
            ];

        public PlotSpec Spec(string x, params LayerSpec[] layers) =>
            new()
            {
                Theme = TestPlans.Bare,
                Data = Table,
                Layers = layers,
                ScaleX = x == "c" ? Scale.Band() : Scale.Linear(),
                ScaleY = Scale.Linear(),
            };

        /// <summary>Returns one layer a series over columns of its rows alone, each in the color of the grouped layer's.</summary>
        public PlotSpec Reference(string kind, string x, bool byColor)
        {
            var series = Series(byColor);
            var table = DataTable.Create();
            foreach (var (key, rows) in series)
            {
                _ = table.Add($"y{key}", Own([.. rows.Select(i => Y[i])]));
                _ = x switch
                {
                    "c" => table.Add($"c{key}", Column.Categorical([.. rows.Select(i => _c[i])], CategoryNames)),
                    "u" => table.Add($"u{key}", Own([.. rows.Select(i => 3 + (0.5 * i))])),
                    _ => table.Add($"x{key}", Own([.. rows.Select(i => X[i])])),
                };
            }

            // The first series of each color carries its legend row, which the split layer has for the color's category.
            var built = table.Build();
            return Spec(x) with
            {
                Data = built,
                Layers =
                [
                    .. series.Select(
                        (s, i) =>
                        {
                            var named = byColor && (i == 0 || series[i - 1].Key / _groups != s.Key / _groups);
                            var style = new StrokeSpec(Palettes.Tab10[byColor ? s.Key / _groups : 0]);
                            var layer = Layer(kind, built, $"{x}{s.Key}", $"y{s.Key}") with { Label = named ? $"k{s.Key / _groups}" : null };
                            return layer is StepLayerSpec step
                                ? (LayerSpec)(step with { Style = style })
                                : (LineLayerSpec)layer with
                                {
                                    Style = style,
                                };
                        }
                    ),
                ],
            };
        }

        public static LayerSpec Layer(string kind, DataTable table, string x, string y)
        {
            var ofX = kind.StartsWith("category", StringComparison.Ordinal) ? table.Cat(x).ToColumnRef() : table.Col<double>(x);
            return kind is "line" or "uniform" or "category line"
                ? new LineLayerSpec { X = ofX, Y = table.Col<double>(y) }
                : new StepLayerSpec
                {
                    X = ofX,
                    Y = table.Col<double>(y),
                    Mode = kind switch
                    {
                        "before" => StepMode.Before,
                        "middle" => StepMode.Middle,
                        _ => StepMode.After,
                    },
                };
        }

        public void DoubleY()
        {
            for (var i = 0; i < Y.Length; i++)
            {
                Y[i] *= 2;
                _source![i] = Y[i];
            }

            _y.Invalidate();
        }

        public void Dispose()
        {
            foreach (var owned in _owned)
            {
                owned.Dispose();
            }
        }

        // The array the table's y wraps.
        private double[]? _source;

        private Column<double> Own(double[] values)
        {
            _source ??= values;
            var column = Column.Wrap(values);
            _owned.Add(column);
            return column;
        }
    }
}

file static class Grouping
{
    public static LayerSpec Grouped(this LayerSpec layer, ColumnRef group) =>
        layer is StepLayerSpec step ? step with { Group = group } : (LineLayerSpec)layer with { Group = group };
}
