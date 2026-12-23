using System.Globalization;
using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The hover over lines split into series (design §6.5, row R3g, Issue #840 Decisions 15 and 16): the default hover answers
/// for a layer with a Group with its nearest series alone, and the tooltip names the categories of a line's or a step's
/// series.
/// </summary>
public sealed class GroupHoverTests
{
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>
    /// The default hover of a layer with a Group is the point nearest the pointer of all its series, within the radius, and
    /// nothing when none lies there (Issue #840 Decision 16).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line or a step of 40 groups of 36 seeded rows, their rows in runs, which the layer reads in place, or mixed, which
    ///   it gathers; with a color category of its own a row, or none. 640 × 360; the radius 12 DIPs.
    ///
    /// Steps:
    /// - Move to 60 seeded pixels of the panel.
    ///
    /// Expected:
    /// - The hover holds one hit where a loop over the table's rows, mapped to pixels, finds a row nearer than 12 pixels, and
    ///   none elsewhere: that row, its x and y, and its series' number (the color times 40 plus the group). Both cases occur,
    ///   and so do pixels with more than one series in the radius.
    /// </remarks>
    [Theory]
    [InlineData("line", false, false)]
    [InlineData("line", true, false)]
    [InlineData("line", true, true)]
    [InlineData("step", false, true)]
    [InlineData("step", true, false)]
    public void Default_AnswersTheNearestSeriesOfAGroupedLayer(string geom, bool mixed, bool colored)
    {
        const int Groups = 40;
        const int Rows = 36;
        const float Radius = 12;
        var random = new Random(866);
        var n = Groups * Rows;
        var group = Enumerable.Range(0, n).Select(i => mixed ? (i * 7) % Groups : i / Rows).ToArray();
        var place = Enumerable.Range(0, n).Select(i => mixed ? i / Groups : i % Rows).ToArray();
        var color = group.Select(g => g % 3).ToArray();
        var xs = place.Select(p => (p + 0.5) * 100 / Rows).ToArray();
        var ys = Enumerable.Range(0, n).Select(_ => random.NextDouble() * 40).ToArray();
        using var x = Column.Wrap(xs);
        using var y = Column.Wrap(ys);
        var table = DataTable.Create().Add("x", x).Add("y", y).Add("g", Categories(group, "g", Groups)).Add("k", Categories(color, "k", 3)).Build();
        using var hover = new Hovering(
            Spec(
                table,
                Layer(
                    geom,
                    table.Col<double>("x"),
                    table.Col<double>("y"),
                    group: table.Cat("g").ToColumnRef(),
                    color: colored ? table.Cat("k").ToColumnRef() : null
                )
            )
        );
        hover.Tool.Radius = Radius;
        var engine = hover.Engine;
        var pixels = Enumerable.Range(0, n).Select(i => hover.PixelOf(xs[i], ys[i])).ToArray();
        var guide = engine.Plan!.Guides.PanelAt(0);
        var (found, none, several) = (0, 0, 0);
        for (var k = 0; k < 60; k++)
        {
            var at = new Vector2(
                guide.Left + 1 + (random.NextSingle() * (guide.Width - 2)),
                guide.Top + 1 + (random.NextSingle() * (guide.Height - 2))
            );
            hover.MoveTo(at);
            var near = Enumerable.Range(0, n).Where(i => Vector2.Distance(pixels[i], at) < Radius).ToArray();
            if (near.Length == 0)
            {
                Assert.Equal(0, engine.Hover.Length);
                none++;
                continue;
            }

            var row = near.MinBy(i => Vector2.Distance(pixels[i], at));
            var hit = Assert.Single(engine.Hover.ToArray());
            Assert.Equal((row, xs[row], ys[row]), ((int)hit.Row, hit.X, hit.Y));
            Assert.Equal(group[row] + (colored ? color[row] * Groups : 0), hit.Series);
            Assert.Equal(Vector2.Distance(pixels[row], at), hit.Distance, 0.01f);
            found++;
            several += near.Select(i => group[i]).Distinct().Count() > 1 ? 1 : 0;
        }

        Assert.True(found > 0 && none > 0 && several > 0, $"found {found}, none {none}, several series in the radius {several}");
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
    /// The tooltip adds the names of the categories a line's or a step's series was split by to the layer's name: the color's,
    /// then the group's (Issue #840 Decision 15); the other layers' lines stay as they were.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Three series of 10 rows at y = 10, 20, and 30: groups "s0", "s1", and "s2"; colors "blue", "green", and
    ///   "red", numbered 2, 1, and 0, so that a color's number is no group's.
    ///
    /// Steps:
    /// - Move onto the point at (4, y) and draw. The cases: a line and a step, with a label or without, split by nothing, by
    ///   Group, by ColorBy, and by both; the same column for both; an area split by ColorBy; the default mode,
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
    [InlineData("area", null, null, "k", 10, "area: 4, 30\narea: 4, 20\narea: 4, 10")]
    [InlineData("X line", null, "g", null, 10, "line (s0): 4, 10\nline (s1): 4, 20\nline (s2): 4, 30")]
    public void Tooltip_NamesTheCategoriesOfALine(string geom, string? label, string? group, string? color, double y, string expected)
    {
        using var data = new Levels([10, 20, 30], ["s0", "s1", "s2"], ["blue", "green", "red"]);
        using var hover = new Hovering(Spec(data.Table, data.Layer(geom[^4..], group, color) with { Label = label }));
        hover.Tool.Mode = geom[0] == 'X' ? HitMode.X : null;
        Assert.Equal(expected, hover.TooltipAt(hover.PixelOf(4, y)));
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
