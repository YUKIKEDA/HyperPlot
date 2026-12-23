using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// A plot of a table that grows (design §3.5, §4.8 "伸びる表", §10 "追記（C4a）"): a frame's picture is the picture of a table
/// built whole of the rows the frame read, in the frame itself for the layers that follow and once their work is done for the
/// others; and what the frames ask for and allocate. The reference is a new plan over such a table, which appends nothing.
/// </summary>
[Collection("Large data")]
public sealed class PlotGrowthTests
{
    private const int Limit = 131_072;

    public static TheoryData<string, bool, bool> Layers
    {
        get
        {
            var data = new TheoryData<string, bool, bool>();
            foreach (var geom in (string[])["line", "step", "area", "band", "bar", "error", "point", "rule", "smooth", "histogram"])
            {
                if (geom != "point")
                {
                    // More than 131,072 points are drawn over stored columns only.
                    data.Add(geom, false, false);
                }

                data.Add(geom, true, false);
                data.Add(geom, true, true);
            }

            data.Add("rect", true, false);
            data.Add("segment", true, false);
            return data;
        }
    }

    /// <summary>
    /// One plan that draws a table as it grows records, at each count, what a new plan records of a table of those rows.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A layer of the geom over an evenly spaced or a stored x, and y values with NaN, or with none; a render that waits.
    ///   The rows end at, before, and past the edges of the buckets and of a chunk, from 0 rows; segments and rects end at
    ///   131,072, past which they are on the index path.
    ///
    /// Steps:
    /// - After each append, render the same spec with the plan; render a spec of the same layer over a DataTable of the rows
    ///   so far with a new plan.
    ///
    /// Expected:
    /// - The same x and y domains, and the same commands and records, entry for entry.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Layers))]
    public void Render_AsTheTableGrows_EqualsATableBuiltWhole(string geom, bool stored, bool nan)
    {
        var bounded = geom is "rect" or "segment";
        var data = new Data(bounded ? Limit : Column.ChunkLength + 5_000, nan);
        using var pool = new PlotWorkerPool(2);
        using var table = Data.Create(stored);
        using var plan = TestPlans.Create(pool, 200, 100);
        plan.Waits = true;
        var spec = Spec(table.Table, geom, stored);
        foreach (var rows in AppendableTableTests.Edges(data.Length, 9))
        {
            data.AppendTo(table, rows, stored);
            var grown = plan.Render(spec);

            using var whole = TestPlans.Create(pool, 200, 100);
            whole.Waits = true;
            var expected = whole.Render(Spec(data.Whole(rows, stored), geom, stored));
            Assert.Equal((whole.XDomain, whole.YDomain), (plan.XDomain, plan.YDomain));
            GeomTesting.AssertSameList(expected, grown);
        }

        // Rows alone compile nothing again: a layer that follows keeps its pyramid's plan.
        if (geom is "line" or "step" or "area")
        {
            Assert.Equal(1, plan.PyramidsBuilt);
        }
    }

    /// <summary>
    /// An engine's frame, which does not wait, draws the rows committed before it in the frame itself for lines, steps, and
    /// areas, and is not provisional.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait, over a line, a step, and an area of one table, 1,000 rows drawn.
    ///
    /// Steps:
    /// - 20 times: append 7,001 rows; check the rows; draw one frame.
    ///
    /// Expected:
    /// - Each time a frame is asked for, the frame is not provisional, and its list equals the one of a table built whole.
    ///   With no rows appended, no frame is asked for.
    /// </remarks>
    [Fact]
    public void RenderFrame_AfterAnAppend_DrawsItsRowsInThatFrame()
    {
        var data = new Data(150_000, nan: true);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        data.AppendTo(table, 1_000, stored: true);
        engine.SetPlot(Lines(table.Table));
        Assert.True(engine.DrawsAppendableTable);
        engine.RenderFrame();
        Assert.False(engine.CheckRows());
        for (var rows = 8_001; rows < data.Length; rows += 7_001)
        {
            data.AppendTo(table, rows, stored: true);
            Assert.True(engine.CheckRows());
            engine.RenderFrame();
            Assert.False(engine.IsProvisional);
            Assert.False(engine.CheckRows());

            using var whole = TestPlans.Create(pool, 200, 100);
            whole.Waits = true;
            GeomTesting.AssertSameList(whole.Render(Lines(data.Whole(rows, stored: true))), engine.Plan!.List);
        }
    }

    /// <summary>
    /// A frame draws one count of rows in every layer and every pass of the workers, whatever another thread commits while it
    /// is drawn, in a figure too.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait, over a figure of two plots of a line, a step, and an area each, of one table; a thread
    ///   that appends 1,500,000 rows in batches of 1 to 1,000 as fast as it can.
    ///
    /// Steps:
    /// - Draw frames until every row is drawn.
    ///
    /// Expected:
    /// - In each frame, the count both plots read is the same and is the length of every column of every layer; it never goes
    ///   down. Every 50th frame's learned domains equal those of a table built
    ///   whole of that count. No layer fails.
    /// </remarks>
    [Fact]
    public void RenderFrame_WhileAnotherThreadAppends_DrawsTheRowsReadAtItsStart()
    {
        var data = new Data(1_500_000, nan: false);
        using var pool = new PlotWorkerPool(2);
        using var table = Data.Create(stored: true);
        using var engine = new PlotEngine(new NullBackend(), 400, 200, 1, pool);
        var failures = 0;
        engine.WorkFailed += (in WorkFailure _) => failures++;
        engine.SetFigure(Figure.HConcat(Lines(table.Table), Lines(table.Table)));
        Exception? thrown = null;
        var writer = new Thread(() =>
            thrown = Record.Exception(() =>
            {
                var random = new Random(3);
                for (var rows = 0; rows < data.Length; )
                {
                    rows = Math.Min(rows + random.Next(1, 1_000), data.Length);
                    data.AppendTo(table, rows, stored: true);
                }
            })
        );
        writer.Start();
        var (last, frames) = (0L, 0);
        Eventually.True(
            () =>
            {
                engine.RenderFrame();
                var plans = engine.Figure!.Plans;
                var rows = plans[0].RowsRead;
                Assert.Equal(rows, plans[1].RowsRead);
                Assert.True(rows >= last, "the count went down");
                Assert.All(plans.SelectMany(p => p.Layers), l => Assert.All(l.Columns.ToArray(), c => Assert.Equal(rows, c.Length)));
                last = rows;
                if (frames++ % 50 == 0 && rows > 0)
                {
                    AssertWhole(plans[0], data, (int)rows, pool);
                }

                return rows == data.Length;
            },
            "every row drawn"
        );
        writer.Join();
        Assert.Null(thrown);
        Assert.Equal(0, failures);
        AssertWhole(engine.Figure!.Plans[1], data, data.Length, pool);
    }

    /// <summary>
    /// Layers that compute over all their rows, and points, rects, segments, and bars of a numeric color past 131,072 rows,
    /// draw what they drew, marked provisional, until their work over the new rows is done, and then draw those; a line beside
    /// them follows meanwhile.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait and a pool of 1 thread; a line, and beside it points, points drawn as a density in a
    ///   color map, points colored and sized by a number, rects, segments, bars colored by a number, or a moving average, of
    ///   100,000 or 200,000 rows, drawn until the frame is not provisional.
    ///
    /// Steps:
    /// - Append 50,000 rows; draw one frame; append 1,000 more; draw until a frame is not provisional. The clock of the cache
    ///   moves 10 s a frame for points of a number, past the 5 s after which a layer is replaced without all it draws.
    ///
    /// Expected:
    /// - The first frame is provisional, its line has the new rows, and the other layer the old. The last has all the rows in
    ///   both layers, on the index path for points and elements past the limit. It equals a table built whole where the layer
    ///   is not on the index path; points past the limit colored and sized by a number are drawn so in every frame, first by the
    ///   scales of the rows before and at last by those of all the rows (row R3d2); a density of points has the rows and the top of the scale of one built whole, and elements
    ///   the same commands and the same choice between elements and a density.
    /// </remarks>
    [Theory]
    [InlineData("point", 100_000)]
    [InlineData("point", 200_000)]
    [InlineData("density", 200_000)]
    [InlineData("number point", 100_000)]
    [InlineData("number point", 200_000)]
    [InlineData("rect", 100_000)]
    [InlineData("rect", 200_000)]
    [InlineData("segment", 100_000)]
    [InlineData("number bar", 100_000)]
    [InlineData("smooth", 100_000)]
    public void RenderFrame_LayerOverAllRows_DrawsTheOldOnesUntilTheNewAreReady(string geom, int start)
    {
        var data = new Data(start + 51_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        var (backend, time) = (new NullBackend(), new ManualTime());
        backend.Images.Tick.Time = time;
        using var engine = new PlotEngine(backend, 200, 100, 1, pool);
        data.AppendTo(table, start, stored: true);
        engine.SetPlot(Beside(table.Table, geom));
        Settle(engine);
        Assert.Equal((start, start), Rows(engine));

        data.AppendTo(table, start + 50_000, stored: true);
        engine.RenderFrame();
        Assert.True(engine.IsProvisional);
        Assert.Equal((start + 50_000, start), Rows(engine));

        data.AppendTo(table, data.Length, stored: true);
        Settle(engine, () =>
        {
            time.Advance(TimeSpan.FromSeconds(geom == "number point" ? 10 : 0));
            Assert.True(
                geom != "number point" || engine.Plan!.Layers[1] is not IndexedPointPlan { Codes: null },
                "a frame drew the points in one color and one size"
            );
        });
        Assert.Equal((data.Length, data.Length), Rows(engine));
        if (geom == "number point")
        {
            using var whole = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
            whole.SetPlot(Beside(data.Whole(data.Length, stored: true), geom));
            Settle(whole);
            var (grown, expected) = ((IndexedPointPlan)engine.Plan!.Layers[1], (IndexedPointPlan)whole.Plan!.Layers[1]);
            Assert.Equal(expected.Codes!.Map, grown.Codes!.Map);
            Assert.Equal(expected.Codes.Read(0, 60_000).ToArray(), grown.Codes.Read(0, 60_000).ToArray());
        }
        else if (geom == "point")
        {
            Assert.True(engine.Plan!.Layers[1] is IndexedPointPlan, "points past the limit are on the index path");
        }
        else if (geom == "density")
        {
            using var whole = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
            whole.SetPlot(Beside(data.Whole(data.Length, stored: true), geom));
            Settle(whole);
            var (grown, expected) = ((IndexedPointPlan)engine.Plan!.Layers[1], (IndexedPointPlan)whole.Plan!.Layers[1]);
            Assert.Equal(data.Length, grown.Panel.Rows);
            Assert.True(grown.Panel.Top > 0, "the density is drawn");
            Assert.Equal(expected.Panel.Top, grown.Panel.Top);
            Assert.Equal(whole.Plan.List.Images.Length, engine.Plan.List.Images.Length);
        }
        else if (geom is not "smooth")
        {
            using var whole = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
            whole.SetPlot(Beside(data.Whole(data.Length, stored: true), geom));
            Settle(whole);
            var (grown, expected) = ((IndexedElementPlan)engine.Plan!.Layers[1], (IndexedElementPlan)whole.Plan!.Layers[1]);
            Assert.Equal(expected.Panel.ShowsElements, grown.Panel.ShowsElements);
            Assert.Equal(whole.Plan.List.Images.Length, engine.Plan.List.Images.Length);
            GeomTesting.AssertSameList(whole.Plan.List, engine.Plan.List);
        }
        else
        {
            using var whole = TestPlans.Create(pool, 200, 100);
            whole.Waits = true;
            GeomTesting.AssertSameList(whole.Render(Beside(data.Whole(data.Length, stored: true), geom)), engine.Plan!.List);
        }
    }

    /// <summary>
    /// A layer on the index path that is made again for more rows is replaced once the new one has something to draw: no frame
    /// is without it, while its index, its elements, its picture, and its pages or tiles are made (design §4.8 "伸びる表").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait and a pool of 1 thread; a line, and beside it rects, segments, or bars colored by a number,
    ///   of 100,000 rows, or points, raw or as a density, of 1,000,000 rows, whose pages take 4 frames to send; also points
    ///   colored, sized, or both by a number (row R3d2), whose range every append widens, over scales that learn it and, for the
    ///   raw points of both, over scales with domains given (Issue #876). Drawn until the frame is not provisional.
    ///
    /// Steps:
    /// - Append 2,000 rows before every second frame, the elements past 131,072, until the layer was replaced 6 times.
    ///
    /// Expected:
    /// - Every frame draws the layer: thousands of elements, or images, or as many resident points as the layer has rows, with
    ///   the pages of their codes; the density with every tile sent. Points of a number are always drawn by it. The layer's
    ///   rows never go down, and it is replaced each time by one of more rows. The learned color and size domains widened at
    ///   every replacement.
    /// - The density does not guard the wait before the replacement: its few tiles at this size are all sent in the first frame
    ///   that asks for them, so it is whole without the wait too.
    /// </remarks>
    [Theory]
    [InlineData("raw point", false)]
    [InlineData("density", false)]
    [InlineData("raw number point", true)]
    [InlineData("raw number point", false)]
    [InlineData("raw color point", false)]
    [InlineData("raw size point", false)]
    [InlineData("number density", false)]
    [InlineData("color density", false)]
    [InlineData("size density", false)]
    [InlineData("wide rect", false)]
    [InlineData("segment", false)]
    [InlineData("number bar", false)]
    public void RenderFrame_RowsBeforeEveryOtherFrame_NeverLacksTheLayer(string geom, bool given)
    {
        var data = new Data(6_000_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        var (byColor, bySize) = (
            geom is "raw number point" or "raw color point" or "number density" or "color density",
            geom.Contains("size", StringComparison.Ordinal) || geom is "raw number point" or "number density"
        );
        var byNumber = byColor || bySize;
        var rows = byNumber || geom is "raw point" or "density" ? 1_000_000 : 100_000;
        data.AppendTo(table, rows, stored: true);
        var spec = Beside(table.Table, geom);
        var domain = Scale.Linear().WithDomain(-1_000, 1_000);
        engine.SetPlot(given ? spec with { ScaleColor = Scale.Sequential(ColorMaps.Viridis, domain), ScaleSize = Scale.Size(domain) } : spec);
        Settle(engine);
        var (replaced, drawn, frames) = (0, engine.Plan!.Layers[1], 0);
        var (color, size) = (engine.Plan.Color?.Domain, engine.Plan.Size?.Domain);
        Eventually.True(
            () =>
            {
                if (frames++ % 2 == 0)
                {
                    rows = Math.Min(rows + 2_000, data.Length);
                    data.AppendTo(table, rows, stored: true);
                }

                engine.RenderFrame();
                engine.Plan!.Images.Sent();
                var (list, layer) = (engine.Plan.List, engine.Plan.Layers[1]);
                var length = layer.Columns[0].Length;
                var elements = list.Rects.Length + list.Segments.Length + list.Markers.Length + list.ElementLines.Length;
                var points = Points(list);
                Assert.True(
                    list.Images.Length > 0 || (layer is IndexedPointPlan ? points >= length : elements > 50_000),
                    $"frame {frames}, replaced {replaced} times: {elements} elements, {points} points of {length}"
                );
                Assert.True(!byNumber || layer is IndexedPointPlan { Codes: not null }, "a frame drew the points in one color and one size");
                Assert.True(geom is not "density" || layer.HasDrawing, $"frame {frames}, replaced {replaced} times: tiles are missing");
                if (!ReferenceEquals(layer, drawn))
                {
                    Assert.True(length > drawn.Columns[0].Length || replaced == 0);
                    (replaced, drawn) = (replaced + 1, layer);
                    var (toColor, toSize) = (engine.Plan.Color?.Domain, engine.Plan.Size?.Domain);
                    Assert.True(given || !byColor || toColor != color, "the color domain did not widen");
                    Assert.True(given || !bySize || toSize != size, "the size domain did not widen");
                    (color, size) = (toColor, toSize);
                }

                return replaced == 6;
            },
            "six replacements"
        );
    }

    /// <summary>
    /// The codes of a point layer made for more rows are made once, with the color and size domains it is drawn with: the
    /// domain found ahead of the replacement is the one learned after it (design §4.8 "伸びる表", Issue #876).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait and a pool of 1 thread; a line and raw points of 200,000 rows, colored and sized by a
    ///   number whose range every append widens. The color scale is sequential, sequential with nice, over a symlog scale with
    ///   nice, diverging about the middle of its domain with nice or without, or diverging about 1.
    ///
    /// Steps:
    /// - Append 40,000 rows and draw until the layer was replaced, then until the frame is not provisional; 4 times.
    ///
    /// Expected:
    /// - At the replacement the size domain is wider than before, and the layer draws codes. Once settled, it draws the same
    ///   codes object, made with the axes of the plot's scales. Nice widened the color domain past the column's range, and the
    ///   color domain, with nice too, is wider at the end than at the start.
    /// </remarks>
    [Theory]
    [InlineData("sequential", false)]
    [InlineData("sequential", true)]
    [InlineData("symlog", true)]
    [InlineData("diverging", true)]
    [InlineData("diverging", false)]
    [InlineData("diverging about 1", false)]
    public void RenderFrame_NewRowsWidenTheScales_MakesTheCodesOnce(string kind, bool nice)
    {
        var data = new Data(400_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        using var engine = new PlotEngine(new NullBackend(), 200, 400, 1, pool);
        data.AppendTo(table, 200_000, stored: true);
        var inner = Scale.Linear() with { Nice = nice };
        engine.SetPlot(
            Beside(table.Table, "raw number point") with
            {
                Theme = TestPlans.Bare with { TickSpacingY = 40 },
                ScaleColor = kind switch
                {
                    "symlog" => Scale.Sequential(ColorMaps.Viridis, Scale.Symlog(1) with { Nice = nice }),
                    "diverging" => Scale.Diverging(ColorMaps.Viridis, null, inner),
                    "diverging about 1" => Scale.Diverging(ColorMaps.Viridis, 1, inner),
                    _ => Scale.Sequential(ColorMaps.Viridis, inner),
                },
            }
        );
        Settle(engine);
        var start = engine.Plan!.Color!.Axis;
        for (var rows = 240_000; rows <= 360_000; rows += 40_000)
        {
            var plan = engine.Plan!;
            var size = plan.Size!.Axis;
            data.AppendTo(table, rows, stored: true);
            Eventually.True(
                () =>
                {
                    engine.RenderFrame();
                    plan.Images.Sent();
                    return plan.Layers[1].Columns[0].Length == rows;
                },
                "the replacement"
            );
            var layer = Assert.IsType<IndexedPointPlan>(plan.Layers[1]);
            var codes = layer.Codes;
            Assert.NotNull(codes);
            Assert.True(plan.Size.Axis.Low < size.Low && plan.Size.Axis.High > size.High);
            Settle(engine);
            Assert.Same(layer, plan.Layers[1]);
            Assert.Same(codes, layer.Codes);
            Assert.Equal((plan.Color!.Axis, plan.Size.Axis), (codes.Map.Color!.Value, codes.Map.Size!.Value));
            Assert.True(table.Table.Col<float>("b").Column.TryGetRange(out _, out var high));
            Assert.Equal(nice, plan.Color.Axis.High > plan.Color.Forward(high.Value));
        }

        Assert.True(kind == "symlog" || engine.Plan.Color.Axis.High > start.High);
    }

    /// <summary>
    /// The layers that learn one color or size scale are replaced in one frame, with codes made for the domain of all of them:
    /// no frame lacks either while the rows widen it (design §4.8 "伸びる表", Issue #499 decision 44).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait and a pool of 1 thread; a line and two layers of 600,000 rows: raw points that share the
    ///   color scale, the size scale, or both, by columns of other ranges; points by color beside points by size, joined by
    ///   others by both; or 2D bins beside raw points, whose counts and colors share the color scale. The learned ranges widen
    ///   with every append. Settled.
    ///
    /// Steps:
    /// - Append 2,000 rows before every second frame, until the layers were replaced 5 times; none while the table has
    ///   40,000 rows more than the layers drawn.
    ///
    /// Expected:
    /// - Every frame draws as many resident points as the point layers have rows, codes too, and all the layers have the same
    ///   number of rows. Once settled, each point layer still draws the codes of its replacement.
    /// </remarks>
    [Theory]
    [InlineData("color")]
    [InlineData("size")]
    [InlineData("both")]
    [InlineData("joined")]
    [InlineData("bins")]
    public void RenderFrame_LayersShareAScale_AreReplacedTogether(string kind)
    {
        var data = new Data(6_000_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        var rows = 600_000;
        data.AppendTo(table, rows, stored: true);
        engine.SetPlot(Shared(table.Table, kind));
        Settle(engine);
        var plan = engine.Plan!;
        var (replaced, frames, last) = (0, 0, plan.Layers[1]);
        var codes = Codes();
        Eventually.True(
            () =>
            {
                // Bounded past the layers' rows: frames with no pace add rows faster than one worker makes the layers of them.
                if (frames++ % 2 == 0 && rows < plan.Layers[1].Columns[0].Length + 40_000)
                {
                    rows = Math.Min(rows + 2_000, data.Length);
                    data.AppendTo(table, rows, stored: true);
                }

                Draw();
                if (!ReferenceEquals(plan.Layers[1], last))
                {
                    (replaced, last, codes) = (replaced + 1, plan.Layers[1], Codes());
                }

                return replaced == 5;
            },
            "five replacements"
        );

        // Until the next replacement or the end of the work, the codes are those the layers came with.
        for (var i = 0; i < 30 && ReferenceEquals(plan.Layers[1], last); i++)
        {
            Assert.Equal(codes, Codes());
            Draw();
        }

        // No work of the workers is left to read the table when it is disposed.
        Settle(engine);

        PointEncodingSnapshot?[] Codes() => [.. plan.Layers.OfType<IndexedPointPlan>().Select(l => l.Codes)];

        void Draw()
        {
            engine.RenderFrame();
            plan.Images.Sent();
            var layers = plan.Layers.Skip(1).ToArray();
            Assert.All(layers, l => Assert.Equal(layers[0].Columns[0].Length, l.Columns[0].Length));
            var expected = layers.OfType<IndexedPointPlan>().Sum(l => l.Columns[0].Length);
            Assert.True(
                Points(plan.List) == expected,
                $"{kind}: frame {frames}, replaced {replaced} times: {Points(plan.List)} points of {expected}"
            );
        }
    }

    /// <summary>
    /// Points that follow the rows frame by frame are not made again beside 2D bins that share their color scale: they have no
    /// codes (design §5.5.2 "行 R3d2 のエンコードの列").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait; 2D bins and points of 1,000 rows that share a learned color scale, settled.
    ///
    /// Steps:
    /// - Append 100 rows and settle; 3 times.
    ///
    /// Expected:
    /// - The bins are replaced each time. The points' plan stays, over the new rows in the first frame.
    /// </remarks>
    [Fact]
    public void RenderFrame_FewPointsBesideBins_KeepTheirLayer()
    {
        var data = new Data(1_300, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        data.AppendTo(table, 1_000, stored: true);
        engine.SetPlot(Shared(table.Table, "bins"));
        Settle(engine);
        var points = engine.Plan!.Layers[2];
        for (var rows = 1_100; rows <= data.Length; rows += 100)
        {
            var bins = engine.Plan.Layers[1];
            data.AppendTo(table, rows, stored: true);
            engine.RenderFrame();
            Assert.Equal(rows, engine.Plan.Layers[2].Columns[0].Length);
            Settle(engine, () => Assert.Same(points, engine.Plan.Layers[2]));
            Assert.NotSame(bins, engine.Plan.Layers[1]);
        }
    }

    /// <summary>
    /// A layer whose work does not end keeps the one that shares its scale from being replaced for 5 seconds, not longer (design
    /// §4.8 "伸びる表", Issue #499 decision 44, Issue #504 decision 33).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait on a clock that stands still, and a pool of 2 threads; raw points of 200,000 rows colored by
    ///   one column, and others colored by another and sized by the first, so that both learn the color scale. The size scale's
    ///   transform blocks a worker at one of the new values while it is told to, so that the other worker still makes the first
    ///   layer and reads its pages. Settled.
    ///
    /// Steps:
    /// - Block, append 2,000 rows, and draw 500 frames; move the clock by 1 second before each frame until a layer is replaced; let
    ///   the worker go, and settle. Before the worker goes, append 1,000 rows more and draw 300 frames a second apart.
    ///
    /// Expected:
    /// - No layer is replaced while the clock stands still, every frame draws all the points, and the pages of
    ///   the layer that waits are used in each frame, so that the cache keeps them. The first layer is then
    ///   replaced alone, after 5 frames or more, and is not made for the rows after them before the slow one is replaced: the two
    ///   start together. Settled, both have the newest rows.
    /// </remarks>
    [Fact]
    public void RenderFrame_ALayerOfAGroupIsSlow_ReplacesTheOtherAfterFiveSeconds()
    {
        const int Longer = 202_000;
        const float Held = 500;
        var data = new Data(203_000, nan: false);
        data.SetB(201_000, Held);
        using var gate = new ManualResetEventSlim(true);
        using var pool = new PlotWorkerPool(2);
        using var table = Data.Create(stored: true);
        var (backend, time) = (new NullBackend(), new ManualTime());
        backend.Images.Tick.Time = time;
        using var engine = new PlotEngine(backend, 200, 100, 1, pool);
        data.AppendTo(table, 200_000, stored: true);
        var joined = Shared(table.Table, "joined");
        var size = Scale.Size(Scale.Transform(new WaitsOffThread(Environment.CurrentManagedThreadId, gate, Held)));
        var slow = (PointLayerSpec)joined.Layers[3] with { SizeBy = table.Table.Col<float>("b") };
        engine.SetPlot(joined with { Layers = [joined.Layers[0], joined.Layers[1], slow], ScaleSize = size });
        Settle(engine);
        var plan = engine.Plan!;
        var pages = backend.Images.Points;
        var (drawn, ticks) = (pages.UsedThisFrame, 0L);
        gate.Reset();
        try
        {
            data.AppendTo(table, Longer, stored: true);
            for (var i = 0; i < 500; i++)
            {
                Draw();
                Assert.Equal((200_000, 200_000, 400_000), (plan.Layers[1].Columns[0].Length, plan.Layers[2].Columns[0].Length, Points(plan.List)));
                Thread.Sleep(1);
            }

            Eventually.True(
                () =>
                {
                    Draw();
                    return pages.UsedThisFrame > drawn;
                },
                "the pages of the layer that waits"
            );
            for (var i = 0; i < 10; i++)
            {
                Draw();
                Assert.True(pages.UsedThisFrame > drawn, "the pages of the layer that waits were not used");
            }

            var frames = 0;
            Eventually.True(
                () =>
                {
                    time.Advance(TimeSpan.FromSeconds(1));
                    frames++;
                    Draw();
                    return plan.Layers[1].Columns[0].Length == Longer;
                },
                "the first layer's replacement"
            );
            Assert.True(frames >= 5, $"{frames} seconds");
            Assert.Equal(200_000, plan.Layers[2].Columns[0].Length);

            data.AppendTo(table, data.Length, stored: true);
            for (var i = 0; i < 300; i++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                Draw();
                Assert.Equal((Longer, 200_000), (plan.Layers[1].Columns[0].Length, plan.Layers[2].Columns[0].Length));
                Thread.Sleep(1);
            }
        }
        finally
        {
            gate.Set();
        }

        Settle(engine);
        Assert.Equal((data.Length, 2 * data.Length), (plan.Layers[2].Columns[0].Length, Points(plan.List)));

        // A display tick each: the clock stands still, and what is sent in one tick is bounded.
        void Draw()
        {
            engine.RenderFrame(TimeSpan.FromTicks(++ticks));
            backend.Images.Sent();
        }
    }

    /// <summary>
    /// A split layer has its encodings only when each of its parts does: what a layer that stands by is asked for the scales it
    /// will be drawn with (design §4.8 "伸びる表", §5.5.2 "行 R3d2 のエンコードの列").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait and a pool of 2 threads; raw points of 200,000 rows, split by a category of 2 and sized by a
    ///   number, settled. A growing table has no column of categories yet (row C5), and a split layer of a whole table takes
    ///   changed columns in place, so the layer is asked itself. The size scale's transform blocks a worker at one value of the
    ///   first part while it is told to.
    ///
    /// Steps:
    /// - Block, and ask the layer for its encodings with a size domain twice as wide until the second part has them; let the worker
    ///   go, and ask until it answers yes.
    ///
    /// Expected:
    /// - The answer is no as long as the first part has none, with the second part's there too. After it, both parts' codes are of
    ///   the wide domain.
    /// </remarks>
    [Fact]
    public void PollEncodings_SplitLayer_IsReadyWithTheLastOfItsParts()
    {
        const int Rows = 200_000;
        const float Held = 500;
        var sizes = Enumerable.Range(0, Rows).Select(i => (float)(i % 100)).ToArray();
        sizes[150_000] = Held;
        var table = DataTable
            .Create()
            .Add("x", Column.Wrap([.. Enumerable.Range(0, Rows).Select(i => (double)i)]))
            .Add("y", Column.Wrap([.. Enumerable.Range(0, Rows).Select(i => MathF.Sin(i * 0.001f))]))
            .Add("s", Column.Wrap(sizes))
            .Add("c", Column.Categorical([.. Enumerable.Range(0, Rows).Select(i => i % 2 == 0 ? "even" : "odd")]))
            .Build();
        using var gate = new ManualResetEventSlim(true);
        using var pool = new PlotWorkerPool(2);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        var points = new PointLayerSpec
        {
            X = table.Col<double>("x"),
            Y = table.Col<float>("y"),
            ColorBy = table.Cat("c").ToColumnRef(),
            SizeBy = table.Col<float>("s"),
            Draw = PointDraw.Points,
        };
        var spec = Plot.Create(table).Theme(TestPlans.Bare).Line(table.Col<double>("x"), table.Col<float>("y")).Build();
        var scale = Scale.Size(Scale.Transform(new WaitsOffThread(Environment.CurrentManagedThreadId, gate, Held)));
        engine.SetPlot(spec with { Layers = [points], ScaleSize = scale });
        Settle(engine);
        var plan = engine.Plan!;
        var layer = Assert.IsType<SplitPlan>(plan.Layers[0]);
        var parts = layer.Parts.Cast<IndexedPointPlan>().ToArray();
        Assert.Equal(2, parts.Length);
        var wide = new SizeScale();
        wide.Take(plan.Size!);
        wide.Domain = new ScaleRange(0, 0, 2 * Held);
        Assert.True(layer.PollEncodings(plan.Color, plan.Size));
        gate.Reset();
        try
        {
            Eventually.True(
                () =>
                {
                    Assert.False(layer.PollEncodings(plan.Color, wide));
                    return parts[1].Codes?.Map.Size == wide.Axis;
                },
                "the second part's codes"
            );
            Assert.False(layer.PollEncodings(plan.Color, wide));
        }
        finally
        {
            gate.Set();
        }

        Eventually.True(() => layer.PollEncodings(plan.Color, wide), "the first part's codes");
        Assert.All(parts, part => Assert.Equal(wide.Axis, part.Codes!.Map.Size));
    }

    /// <summary>
    /// A layer that has the newest rows already is made again with one that shares its scale and does not: the other's rows
    /// change its codes (Issue #499 decision 44).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait and a pool of 2 threads; two raw point layers of 600,000 rows that share a learned color
    ///   scale, settled. The scale's transform blocks a worker at one of the first layer's new values while it is told to, so
    ///   that the frames before the replacement can be seen.
    ///
    /// Steps:
    /// - Block, append 100,000 rows, and set a spec whose second layer is colored by another column, so that it alone is made
    ///   over the new rows. Draw until both layers are there with their codes; let the worker go, and draw until the first has the
    ///   new rows.
    ///
    /// Expected:
    /// - That frame of both draws 600,000 and 700,000 rows. From then on, every frame draws all the points of both, and the
    ///   second layer is replaced in the frame the first is.
    /// </remarks>
    [Fact]
    public void RenderFrame_LayerWithoutNewRowsSharesAScale_IsMadeAgainWithTheOther()
    {
        const float Held = 500;
        var data = new Data(700_000, nan: false);
        data.SetB(650_000, Held);
        using var gate = new ManualResetEventSlim(true);
        using var pool = new PlotWorkerPool(2);
        using var table = Data.Create(stored: true);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        data.AppendTo(table, 600_000, stored: true);
        var inner = Scale.Transform(new WaitsOffThread(Environment.CurrentManagedThreadId, gate, Held));
        var spec = Shared(table.Table, "color") with { ScaleColor = Scale.Sequential(ColorMaps.Viridis, inner) };
        engine.SetPlot(spec);
        Settle(engine);
        gate.Reset();
        data.AppendTo(table, data.Length, stored: true);
        var other = (PointLayerSpec)spec.Layers[2] with { ColorBy = table.Table.Col<double>("t") };
        engine.SetPlot(spec with { Layers = [spec.Layers[0], spec.Layers[1], other] });
        var plan = engine.Plan!;
        try
        {
            Eventually.True(
                () =>
                {
                    Draw();
                    return Points(plan.List) == 1_300_000 && plan.Layers.Skip(1).All(l => l is IndexedPointPlan { Codes: not null });
                },
                "both layers, one with the old rows"
            );
        }
        finally
        {
            gate.Set();
        }

        var second = plan.Layers[2];
        Assert.Equal((600_000, 700_000), (plan.Layers[1].Columns[0].Length, second.Columns[0].Length));
        Eventually.True(
            () =>
            {
                Draw();
                var length = plan.Layers[1].Columns[0].Length;
                Assert.Equal(length + 700_000, Points(plan.List));
                Assert.Equal(length == 700_000, !ReferenceEquals(second, plan.Layers[2]));
                return length == 700_000;
            },
            "the first layer's new rows"
        );
        Settle(engine, () => Assert.Equal(1_400_000, Points(plan.List)));

        void Draw()
        {
            engine.RenderFrame();
            plan.Images.Sent();
        }
    }

    /// <summary>
    /// A layer that stands by while the color bar's ticks change with the plot's height has its codes made again and their pages
    /// sent before it is drawn (design §4.8 "伸びる表", Issue #876).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait, on a clock that stands still, over a line and 200,000 raw points, colored by a symlog scale with nice and
    ///   sized by a number, settled at a height of 400 pixels.
    ///
    /// Steps:
    /// - Append 2,000 rows and draw until the new layer's pages are read, and in every second round one frame more, then
    ///   make the plot 60 pixels high, so that the height changes in the frame that finds the new layer whole or the one before,
    ///   and draw until the layer was replaced; settle at 400 pixels again. 6 times.
    ///
    /// Expected:
    /// - Nice widens the color domain at 400 pixels only, where the ticks fit. The frame that replaces the layer draws all its points, unless it is the frame
    ///   of the new height itself, which finds the new ticks after the layer came in: a known limit, which the rounds without the frame more never meet.
    /// </remarks>
    [Fact]
    public void RenderFrame_ColorBarChangesWhileALayerStandsBy_SendsItsNewCodesFirst()
    {
        var data = new Data(216_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        var backend = new NullBackend { Images = new ResidencyCache(1L << 30) };
        backend.Images.Tick.Time = new ManualTime();
        using var engine = new PlotEngine(backend, 200, 400, 1, pool);
        data.AppendTo(table, 200_000, stored: true);
        var color = Scale.Sequential(ColorMaps.Viridis, Scale.Symlog(1) with { Nice = true });
        engine.SetPlot(Beside(table.Table, "raw number point") with { Theme = TestPlans.Bare with { TickSpacingY = 40 }, ScaleColor = color });
        Settle(engine);
        var plan = engine.Plan!;
        for (var round = 0; round < 6; round++)
        {
            var (rows, before) = (202_000 + (round * 2_000), plan.Color!.Axis);
            data.AppendTo(table, rows, stored: true);
            Eventually.True(() => Draw() || backend.Images.Points.ReadsInUse > 0, "the pages of a layer that stands by");
            Thread.Sleep(20);
            if (round % 2 == 1)
            {
                _ = Draw();
                Thread.Sleep(20);
            }

            Assert.True(round % 2 == 1 || plan.Layers[1].Columns[0].Length < rows);

            if (plan.Layers[1].Columns[0].Length < rows)
            {
                engine.Resize(200, 60, 1);
                var replaced = Draw();
                Assert.True(round % 2 == 1 || !replaced);
                if (!replaced)
                {
                    Eventually.True(Draw, "the replacement");
                    Assert.NotEqual(before, plan.Color.Axis);
                    Assert.Equal(rows, Points(plan.List));
                }
            }

            engine.Resize(200, 400, 1);
            Settle(engine);

            bool Draw()
            {
                engine.RenderFrame();
                plan.Images.Sent();
                return plan.Layers[1].Columns[0].Length == rows;
            }
        }
    }

    /// <summary>
    /// The frames that draw the old layer while the new one stands by allocate nothing, the look at its scales ahead included
    /// (requirement P-9, design §4.8 "伸びる表").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait on a clock that stands still, over a line and 1,000,000 raw points, colored with nice and
    ///   sized by a number, settled. 5,000 rows more, and frames in one display tick, whose 4 MB hold a part of the new layer's
    ///   pages, until it stands by; 200 frames more, for the workers to end.
    ///
    /// Steps:
    /// - Draw, measured.
    ///
    /// Expected:
    /// - 0 bytes on the drawing thread. The new layer still stands by, and the frame looked at its scales.
    /// </remarks>
    [Fact]
    public void RenderFrame_LayerStandsBy_AllocatesNothing()
    {
        var data = new Data(1_005_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        var backend = new NullBackend { Images = new ResidencyCache(1L << 30) };
        backend.Images.Tick.Time = new ManualTime();
        using var engine = new PlotEngine(backend, 200, 400, 1, pool);
        data.AppendTo(table, 1_000_000, stored: true);
        var color = Scale.Sequential(ColorMaps.Viridis, Scale.Linear() with { Nice = true });
        engine.SetPlot(Beside(table.Table, "raw number point") with { ScaleColor = color });
        Settle(engine);
        data.AppendTo(table, data.Length, stored: true);
        var (plan, tick) = (engine.Plan!, TimeSpan.FromTicks(1));
        Eventually.True(
            () =>
            {
                engine.RenderFrame(tick);
                backend.Images.Sent();
                return plan.StandsBy(1) && plan.AheadTicks > 0;
            },
            "a layer that stands by"
        );
        for (var i = 0; i < 200; i++)
        {
            engine.RenderFrame(tick);
            backend.Images.Sent();
            Thread.Sleep(1);
        }

        PerformanceAssert.DoesNotAllocate(() => engine.RenderFrame(tick), warmUps: 10);
        Assert.True(plan.StandsBy(1));
        Assert.True(plan.AheadTicks > 0);
        Assert.Equal(1_000_000, Points(plan.List));
    }

    /// <summary>
    /// A point layer made again under a budget too small for it asks for what the drawn one draws, and is replaced though the
    /// cache has no room for both (design §4.8 "伸びる表").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait, on a clock that stands still, over a line and points, settled. Auto over 1,500,000
    ///   points with a budget of 64 tiles, the least that holds any and 17,040,384 bytes, under the 18,000,000 of the points,
    ///   so that the budget alone makes it a density. Points over 200,000 with a budget of 4 pages of 65,536 points, which
    ///   holds the 4 of the drawn layer and none of the new one.
    ///
    /// Steps:
    /// - Append 5,000 rows and draw until the layer was replaced; 3 times.
    ///
    /// Expected:
    /// - The layer is replaced each time, and settles after it. Every frame of Auto draws images and holds no page. Points,
    ///   whose old pages leave only once they are not drawn, are drawn from pages again when they settle.
    /// </remarks>
    [Theory]
    [InlineData(PointDraw.Auto, 1_500_000, ResidencyCache.PageSlots * ResidencyCache.FaceBytes)]
    [InlineData(PointDraw.Points, 200_000, 4 * PointPages.PagePoints * PointPages.PointBytes)]
    public void RenderFrame_UnderASmallBudget_ReplacesPointsAsTheyAreDrawn(PointDraw draw, int start, long budget)
    {
        var data = new Data(start + 15_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        var backend = new NullBackend { Images = new ResidencyCache(budget) };
        backend.Images.Tick.Time = new ManualTime();
        using var engine = new PlotEngine(backend, 200, 100, 1, pool);
        data.AppendTo(table, start, stored: true);
        var spec = Beside(table.Table, "point");
        engine.SetPlot(spec with { Layers = [spec.Layers[0], (PointLayerSpec)spec.Layers[1] with { Draw = draw }] });
        Settle(engine);
        for (var rows = start + 5_000; rows <= data.Length; rows += 5_000)
        {
            data.AppendTo(table, rows, stored: true);
            Eventually.True(
                () =>
                {
                    engine.RenderFrame();
                    backend.Images.Sent();
                    var list = engine.Plan!.List;
                    Assert.Equal(draw == PointDraw.Auto, list.Images.Length > 0);
                    Assert.True(draw == PointDraw.Points || (backend.Images.Points.PagesInUse == 0 && backend.Images.Points.ReadsInUse == 0));
                    return engine.Plan.Layers[1].Columns[0].Length == rows;
                },
                "the replacement"
            );
            Settle(engine);
            Assert.Equal(draw == PointDraw.Points ? rows : 0, Points(engine.Plan!.List));
        }
    }

    /// <summary>
    /// A table that never stops growing does not keep a slow layer from being replaced: one making runs to its end, and the
    /// next takes the rows that came meanwhile.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait; a moving average of 1,000 rows, drawn.
    ///
    /// Steps:
    /// - Append 10 rows before every frame, for 5 replacements of the layer.
    ///
    /// Expected:
    /// - The layer's rows rise 5 times within the watchdog, though every frame found new rows.
    /// </remarks>
    [Fact]
    public void RenderFrame_RowsBeforeEveryFrame_StillReplacesALayerOverAllRows()
    {
        var data = new Data(1_000_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        data.AppendTo(table, 1_000, stored: true);
        engine.SetPlot(Beside(table.Table, "smooth"));
        Settle(engine);
        var (replaced, rows, drawn) = (0, 1_000, 1_000L);
        Eventually.True(
            () =>
            {
                rows = Math.Min(rows + 10, data.Length);
                data.AppendTo(table, rows, stored: true);
                engine.RenderFrame();
                var now = Rows(engine).Layer;
                Assert.True(now >= drawn, "the layer's rows went down");
                (replaced, drawn) = (now > drawn ? replaced + 1 : replaced, now);
                return replaced == 5;
            },
            "five replacements"
        );
        Assert.True(rows < data.Length, "the table still grew at the last replacement");
    }

    /// <summary>
    /// A point layer made again whose colors cannot be made fails at once, not after the time a layer waits for what it
    /// draws, and is made again for the next rows (design §4.8 "伸びる表").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait, on a clock that stands still; a line, and beside it 200,000 points colored by a number
    ///   through a user's transform with a domain given, settled.
    ///
    /// Steps:
    /// - Have the transform throw on the workers, append 2,000 rows, and draw until a failure is told. Then have it map again,
    ///   append 2,000 more, and draw until a frame is not provisional.
    ///
    /// Expected:
    /// - WorkFailed occurs once, for layer 1, with the transform's exception, though no time passed. The line has every row at
    ///   each step, and at last the points too, in their colors.
    /// </remarks>
    [Fact]
    public void RenderFrame_ColorsOfTheNewRowsFail_FailsTheLayerAtOnce()
    {
        var data = new Data(204_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        var backend = new NullBackend();
        backend.Images.Tick.Time = new ManualTime();
        using var engine = new PlotEngine(backend, 200, 100, 1, pool);
        List<WorkFailure> failures = [];
        engine.WorkFailed += (in WorkFailure failure) => failures.Add(failure);
        var transform = new FailsOffThread(Environment.CurrentManagedThreadId);
        data.AppendTo(table, 200_000, stored: true);
        var spec = Beside(table.Table, "raw number point");
        var scale = Scale.Transform(transform) with { Domain = (-1_000, 1_000) };
        engine.SetPlot(spec with { ScaleColor = Scale.Sequential(ColorMaps.Viridis, scale) });
        Settle(engine);
        Assert.Empty(failures);

        transform.Fails = true;
        data.AppendTo(table, 202_000, stored: true);
        Eventually.True(
            () =>
            {
                engine.RenderFrame();
                backend.Images.Sent();
                return failures.Count > 0;
            },
            "the failure"
        );
        var failed = Assert.Single(failures);
        Assert.Equal(1, failed.Layer);
        Assert.Equal("The colors' transform.", Assert.IsType<InvalidOperationException>(failed.Exception).Message);
        Assert.Equal(202_000, Rows(engine).Line);

        transform.Fails = false;
        data.AppendTo(table, data.Length, stored: true);
        Settle(engine);
        Assert.Single(failures);
        Assert.Equal((data.Length, data.Length), Rows(engine));
        Assert.Equal(data.Length, Points(engine.Plan!.List));
        Assert.True(engine.Plan.Layers[1] is IndexedPointPlan { Codes: not null });
    }

    /// <summary>
    /// New rows whose colors give no domain fail the layer once it is drawn with them, not while the old one is (design §4.8
    /// "伸びる表", Issue #876).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait; a line and 200,000 raw points colored and sized by a number, over scales that learn their
    ///   domains, settled. The next 2,000 rows hold an infinity in that column.
    ///
    /// Steps:
    /// - Append them, and draw until a failure is reported.
    ///
    /// Expected:
    /// - One failure, the second layer's, in the frame that has its new rows. Every frame before draws the 200,000 points.
    /// </remarks>
    [Fact]
    public void RenderFrame_NewRowsGiveNoDomain_FailsTheLayerOnceItIsReplaced()
    {
        var data = new Data(202_000, nan: false);
        data.SetB(201_000, float.PositiveInfinity);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        List<int> failures = [];
        engine.WorkFailed += (in WorkFailure failure) => failures.Add(failure.Layer);
        data.AppendTo(table, 200_000, stored: true);
        engine.SetPlot(Beside(table.Table, "raw number point"));
        Settle(engine);
        data.AppendTo(table, data.Length, stored: true);
        Eventually.True(
            () =>
            {
                engine.RenderFrame();
                engine.Plan!.Images.Sent();
                Assert.Equal(failures.Count > 0 ? data.Length : 200_000, Rows(engine).Layer);
                Assert.True(failures.Count > 0 || Points(engine.Plan.List) == 200_000);
                return failures.Count > 0;
            },
            "the failure"
        );
        Assert.Equal([1], failures);
    }

    /// <summary>
    /// A layer whose rows pass its geom's limit as the table grows fails alone, once, and the others go on; a render that waits
    /// throws.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait, over a line and rects in polar coordinates, or points over an evenly spaced x, of 131,072
    ///   rows; a render that waits over the same spec.
    ///
    /// Steps:
    /// - Append 1 row, twice, drawing a frame after each; render with the plan that waits.
    ///
    /// Expected:
    /// - WorkFailed occurs once, for layer 1, with the exception the spec's check gives; the line has every row. The render
    ///   that waits throws the same type.
    /// </remarks>
    [Theory]
    [InlineData("polar rect", typeof(InvalidOperationException))]
    [InlineData("uniform point", typeof(ArgumentException))]
    public void RenderFrame_RowsPassALayersLimit_FailsTheLayerAlone(string geom, Type error)
    {
        var data = new Data(Limit + 2, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        List<WorkFailure> failures = [];
        engine.WorkFailed += (in WorkFailure failure) => failures.Add(failure);
        data.AppendTo(table, Limit, stored: true);
        var spec = Beside(table.Table, geom);
        engine.SetPlot(spec);
        Settle(engine);
        Assert.Empty(failures);

        for (var more = 1; more <= 2; more++)
        {
            data.AppendTo(table, Limit + more, stored: true);
            Assert.True(engine.CheckRows());
            engine.RenderFrame();
            Assert.Equal(Limit + more, Rows(engine).Line);
        }

        var failure = Assert.Single(failures);
        Assert.Equal(1, failure.Layer);
        Assert.IsType(error, failure.Exception);
        using var plan = TestPlans.Create(pool, 200, 100);
        plan.Waits = true;
        Assert.IsType(error, Record.Exception(() => plan.Render(spec)));
    }

    /// <summary>
    /// A new spec of the same columns with other looks keeps what the plot built, and the table goes on growing under it.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait, over a line and a moving average, settled.
    ///
    /// Steps:
    /// - Set the same layers with a title and another color; draw; append; draw until settled. Then set the same plot over
    ///   another table that grows.
    ///
    /// Expected:
    /// - The first frame of the new looks is not provisional and has the color. The rows are drawn after. The other table's
    ///   rows are drawn, and the first table's no longer ask for a frame.
    /// </remarks>
    [Fact]
    public void SetPlot_OtherLooksOverTheSameTable_KeepsTheLayers()
    {
        var data = new Data(20_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        data.AppendTo(table, 10_000, stored: true);
        var spec = Beside(table.Table, "smooth");
        engine.SetPlot(spec);
        Settle(engine);
        var layer = engine.Plan!.Layers[1];

        var red = new StrokeSpec(new Color(255, 0, 0, 255));
        engine.SetPlot(spec with { Title = "t", Layers = [(LineLayerSpec)spec.Layers[0] with { Style = red }, spec.Layers[1]] });
        engine.RenderFrame();
        Assert.False(engine.IsProvisional);
        Assert.Same(layer, engine.Plan.Layers[1]);
        Assert.Equal(red, ((LineLayerSpec)engine.Plan.Layers[0].Spec).Style);

        data.AppendTo(table, data.Length, stored: true);
        Settle(engine);
        Assert.Equal((data.Length, data.Length), Rows(engine));

        using var other = Data.Create(stored: true);
        engine.SetPlot(Beside(other.Table, "smooth"));
        Settle(engine);
        Assert.Equal((0, 0), Rows(engine));
        using (var batch = table.BeginAppend(1))
        {
            batch.Write(table.Table.Col<double>("t"), [1e9]);
            foreach (var name in Data.Names)
            {
                batch.Write(table.Table.Col<float>(name), [0]);
            }

            batch.Commit();
        }

        Assert.False(engine.CheckRows());
    }

    /// <summary>
    /// Rows committed after a frame that kept its plot for the hover are drawn by the next one, which does not copy the kept
    /// plot; with none, it does.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that waits, over a line of a table that grows, with the hover on the line, drawn twice.
    ///
    /// Steps:
    /// - Move the pointer and draw; append, move it back, and draw.
    ///
    /// Expected:
    /// - The first of the two copies the kept plot and extracts nothing; the second extracts, and the line has the rows.
    /// </remarks>
    [Fact]
    public void RenderFrame_KeptPlot_IsNotCopiedOnceRowsCame()
    {
        var data = new Data(3_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: false);
        var backend = new NullBackend();
        var time = new ManualTime();
        using var engine = new PlotEngine(backend, 640, 360, 1, pool, time) { WaitsForIndexes = true };
        data.AppendTo(table, 1_000, stored: false);
        engine.SetPlot(Plot.Create(table.Table).Line(table.Table.Col<double>("x"), table.Table.Col<float>("a")).Build());
        engine.RenderFrame();
        Hover(300);
        engine.RenderFrame();
        engine.RenderFrame();
        var extractions = engine.Plan!.Extractions;
        Hover(310);
        engine.RenderFrame();
        Assert.Equal((extractions, 1), (engine.Plan.Extractions, backend.CopiesInFrame));

        data.AppendTo(table, data.Length, stored: false);
        Hover(300);
        engine.RenderFrame();
        Assert.Equal(extractions + 1, engine.Plan.Extractions);
        Assert.Equal(data.Length, engine.Plan.Layers[0].Columns[0].Length);

        void Hover(float x) =>
            engine.OnPointer(
                new PointerEvent(
                    PointerEventKind.Move,
                    new(x, 180),
                    PointerButtons.None,
                    PointerButtons.None,
                    ModifierKeys.None,
                    PointerKind.Mouse,
                    time.GetTimestamp()
                )
            );
    }

    /// <summary>
    /// A frame of new rows allocates nothing when no tick label changes (requirement P-9), the look at the rows included.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line, a step, and an area over a stored x of 200,000 rows, both axes' domains given, so that no label changes; an
    ///   engine that waits, warmed with 10 frames of new rows. Appends of 500 rows stay inside a chunk.
    ///
    /// Steps:
    /// - Append, check the rows, and draw, measured.
    ///
    /// Expected:
    /// - 0 bytes on the drawing thread, and the frame extracted the rows.
    /// </remarks>
    [Fact]
    public void RenderFrame_FollowingWithTheSameLabels_AllocatesNothing()
    {
        var data = new Data(300_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true);
        using var engine = new PlotEngine(new NullBackend(), 640, 360, 1, pool) { WaitsForIndexes = true };
        var rows = 200_000;
        data.AppendTo(table, rows, stored: true);
        engine.SetPlot(Lines(table.Table) with { ScaleX = Scale.Linear().WithDomain(0, 1_000), ScaleY = Scale.Linear().WithDomain(-10, 10) });
        engine.RenderFrame();
        Assert.False(engine.IsProvisional);
        var extractions = engine.Plan!.Extractions;
        PerformanceAssert.DoesNotAllocate(
            () =>
            {
                rows += 500;
                data.AppendTo(table, rows, stored: true);
                Assert.True(engine.CheckRows());
                engine.RenderFrame();
            },
            warmUps: 10
        );
        Assert.Equal(extractions + 11, engine.Plan.Extractions);
        Assert.Equal(rows, engine.Plan.Layers[0].Columns[0].Length);
    }

    /// <summary>
    /// A plot of a table that does not grow is compiled as the application gave it, and its host has nothing to look at.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine over a DataTable.
    ///
    /// Steps:
    /// - Set it, draw, and check the rows.
    ///
    /// Expected:
    /// - DrawsAppendableTable is false, no frame is asked for, and the layer's node is the spec's.
    /// </remarks>
    [Fact]
    public void CheckRows_TableOfAFixedLength_AsksForNothing()
    {
        var data = new Data(1_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool) { WaitsForIndexes = true };
        var spec = Lines(data.Whole(1_000, stored: true));
        engine.SetPlot(spec);
        engine.RenderFrame();
        Assert.False(engine.DrawsAppendableTable);
        Assert.False(engine.CheckRows());
        Assert.Same(spec.Layers[0], engine.Plan!.Layers[0].Spec);
    }

    private static void AssertWhole(PlotPlan drawn, Data data, int rows, PlotWorkerPool pool)
    {
        using var whole = TestPlans.Create(pool, 200, 100);
        whole.Waits = true;
        _ = whole.Render(Lines(data.Whole(rows, stored: true)));
        Assert.Equal((whole.Panels[0].LearnedX, whole.Panels[0].LearnedY), (drawn.Panels[0].LearnedX, drawn.Panels[0].LearnedY));
    }

    private static (long Line, long Layer) Rows(PlotEngine engine) =>
        (engine.Plan!.Layers[0].Columns[0].Length, engine.Plan.Layers[1].Columns[0].Length);

    // The points of the pages that are there: a run without a slot, or without one for its codes, draws nothing.
    private static long Points(RenderList list)
    {
        var points = 0L;
        foreach (ref readonly var run in list.ResidentRuns)
        {
            points += run.Slot < 0 || run.Codes is { Drawn: true, Slot: < 0 } ? 0 : run.Count;
        }

        return points;
    }

    private static void Settle(PlotEngine engine, Action? after = null) =>
        Eventually.True(
            () =>
            {
                engine.RenderFrame();
                after?.Invoke();
                engine.Plan!.Images.Sent();
                return !engine.IsProvisional;
            },
            "a frame that is not provisional"
        );

    private static PlotSpec Lines(DataTable table)
    {
        var (t, a, b) = (table.Col<double>("t"), table.Col<float>("a"), table.Col<float>("b"));
        return Plot.Create(table).Theme(TestPlans.Bare).Line(t, a).Step(t, b).Area(t, a).Build();
    }

    private static PlotSpec Beside(DataTable table, string geom)
    {
        var line = Plot.Create(table).Theme(TestPlans.Bare).Line(table.Col<double>("t"), table.Col<float>("a")).Build();
        return line with
        {
            Layers = [line.Layers[0], Spec(table, geom, stored: true).Layers[0]],
            Coord = geom == "polar rect" ? new PolarCoordSpec() : line.Coord,
        };
    }

    private static PlotSpec Shared(DataTable table, string kind)
    {
        var (x, a, b) = (table.Col<double>("t"), table.Col<float>("a"), table.Col<float>("b"));
        var plot = Plot.Create(table).Theme(TestPlans.Bare).Line(x, a);
        return (
            kind switch
            {
                "color" => Add(Add(plot, p => p.ColorBy(b)), p => p.ColorBy(a)),
                "size" => Add(Add(plot, p => p.SizeBy(b)), p => p.SizeBy(a)),
                "both" => Add(Add(plot, p => p.ColorBy(b).SizeBy(a)), p => p.ColorBy(a).SizeBy(b)),
                "joined" => Add(Add(Add(plot, p => p.ColorBy(b)), p => p.SizeBy(b)), p => p.ColorBy(a).SizeBy(a)),
                "bins" => Add(plot.Bin2D(x, a), p => p.ColorBy(b)),
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
            }
        ).Build();

        PlotBuilder Add(PlotBuilder to, Action<PointBuilder> looks) => to.Point(x, a, p =>
            {
                _ = p.Draw(PointDraw.Points);
                looks(p);
            });
    }

    private static PlotSpec Spec(DataTable table, string geom, bool stored)
    {
        var x = table.Col<double>(stored ? "t" : "x");
        var (a, b) = (table.Col<float>("a"), table.Col<float>("b"));
        var plot = Plot.Create(table).Theme(TestPlans.Bare);
        return (
            geom switch
            {
                "line" => plot.Line(x, a),
                "step" => plot.Step(x, a, StepMode.Middle),
                "area" => plot.Area(x, a),
                "band" => plot.Band(x, a, b),
                "bar" => plot.Bar(x, a),
                "error" => plot.ErrorBar(x, a, b),
                "point" => plot.Point(x, a),
                "number point" => plot.Point(x, a, p => p.ColorBy(b).SizeBy(b)),
                "raw point" => plot.Point(x, a, p => p.Draw(PointDraw.Points)),
                "raw number point" => plot.Point(x, a, p => p.Draw(PointDraw.Points).ColorBy(b).SizeBy(b)),
                "raw color point" => plot.Point(x, a, p => p.Draw(PointDraw.Points).ColorBy(b)),
                "raw size point" => plot.Point(x, a, p => p.Draw(PointDraw.Points).SizeBy(b)),
                "color density" => plot.Point(x, a, p => p.Draw(PointDraw.Density).ColorBy(b)),
                "size density" => plot.Point(x, a, p => p.Draw(PointDraw.Density).SizeBy(b)),
                "number density" => plot.Point(x, a, p => p.Draw(PointDraw.Density).ColorBy(b).SizeBy(b)),
                "density" => plot.Point(x, a, p => p.Draw(PointDraw.Density).Density(map: ColorMaps.Viridis)),
                "uniform point" => plot.Point(table.Col<double>("x"), a),
                "rule" => plot.VRule(x),
                "rect" or "polar rect" => plot.Rect(x, x, a, b),
                "wide rect" => plot.Rect(x, table.Col<double>("x"), a, b),
                "number bar" => plot.Bar(x, a, configure: s => s.ColorBy(b)),
                "segment" => plot.Segment(x, a, x, b),
                "histogram" => plot.Histogram(a),
                "smooth" => plot.Smooth(x, a, 50),
                _ => throw new ArgumentOutOfRangeException(nameof(geom), geom, null),
            }
        ).Build();
    }

    /// <summary>The identity, which throws on every thread but one while it is told to: the workers' calls fail.</summary>
    private sealed class FailsOffThread(int thread) : IScale
    {
        private volatile bool _fails;

        public bool Fails
        {
            get => _fails;
            set => _fails = value;
        }

        public void Forward(ReadOnlySpan<double> values, Span<double> destination)
        {
            if (_fails && Environment.CurrentManagedThreadId != thread)
            {
                throw new InvalidOperationException("The colors' transform.");
            }

            values.CopyTo(destination);
        }

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination) => values.CopyTo(destination);
    }

    /// <summary>The identity, which waits for a gate on every thread but one: at any value, or at the one given.</summary>
    private sealed class WaitsOffThread(int thread, ManualResetEventSlim gate, double? at = null) : IScale
    {
        public void Forward(ReadOnlySpan<double> values, Span<double> destination)
        {
            if (Environment.CurrentManagedThreadId != thread && (at is not { } held || values.Contains(held)))
            {
                gate.Wait();
            }

            values.CopyTo(destination);
        }

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination) => values.CopyTo(destination);
    }

    /// <summary>The rows of the tests: x evenly spaced, t with uneven steps and repeats, a and b waves of other periods.</summary>
    private sealed class Data
    {
        public static readonly string[] Names = ["a", "b"];
        private readonly double[] _t;
        private readonly float[] _a;
        private readonly float[] _b;

        public Data(int length, bool nan)
        {
            (_t, _a, _b) = (new double[length], new float[length], new float[length]);
            var random = new Random(17);
            var t = 0.0;
            for (var i = 0; i < length; i++)
            {
                t += random.Next(4) == 0 ? 0 : random.NextDouble();
                _t[i] = t;

                // The range widens with the rows, so that a plot of fewer learns another domain.
                var size = 1 + (i / 10_000f);
                _a[i] = nan && random.Next(50) == 0 ? float.NaN : size * MathF.Sin(i * 0.001f);
                _b[i] = (size * MathF.Cos(i * 0.0017f)) + (float)random.NextDouble();
            }
        }

        public int Length => _t.Length;

        public void SetB(int row, float value) => _b[row] = value;

        public static AppendableTable Create(bool stored)
        {
            var builder = AppendableTable.Create().AddUniform("x", 0, 0.5);
            return (stored ? builder.Add<double>("t") : builder).Add<float>("a").Add<float>("b").Build();
        }

        /// <summary>Appends the rows from the table's length to a count.</summary>
        public void AppendTo(AppendableTable table, int rows, bool stored)
        {
            var first = (int)table.Length;
            using var batch = table.BeginAppend(rows - first);
            if (stored)
            {
                batch.Write(table.Table.Col<double>("t"), _t.AsSpan(first..rows));
            }

            batch.Write(table.Table.Col<float>("a"), _a.AsSpan(first..rows));
            batch.Write(table.Table.Col<float>("b"), _b.AsSpan(first..rows));
            batch.Commit();
        }

        /// <summary>Returns a table built whole of the first rows, over arrays of its own.</summary>
        public DataTable Whole(int rows, bool stored)
        {
            var builder = DataTable.Create().Add("x", Column.Uniform(0, 0.5, rows));
            builder = stored ? builder.Add("t", Column.Wrap(_t[..rows])) : builder;
            return builder.Add("a", Column.Wrap(_a[..rows])).Add("b", Column.Wrap(_b[..rows])).Build();
        }
    }
}
