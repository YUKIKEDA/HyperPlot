using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;
using Data = HyperPlot.Tests.PlotGrowthTests.Data;

namespace HyperPlot.Tests;

/// <summary>
/// A plot of a table that keeps its latest rows only (design §3.5 "行を捨てる表", §10 "追記（C4c）"): the picture is that of a
/// table built whole of those rows, in every layer, while the table goes round; selections, hits, and following give the rows'
/// own numbers. The reference is a new plot over a plain table, which drops nothing and whose rows start at 0.
/// </summary>
[Collection("Large data")]
public sealed class PlotRingTests
{
    private static readonly PanelId Panel = new(0, 0);

    public static TheoryData<string, bool, bool, int> Layers
    {
        get
        {
            var data = new TheoryData<string, bool, bool, int>();
            foreach (var row in PlotGrowthTests.Layers)
            {
                var (geom, stored, nan) = row.Data;
                data.Add(geom, stored, nan, 1_234);
                if (geom is not ("rect" or "segment"))
                {
                    data.Add(geom, stored, nan, 700_001);
                }
            }

            data.Add("uniform point", true, false, 1_234);
            return data;
        }
    }

    /// <summary>One plan that draws a table as it drops rows records, at each count, what a new plan records of a table of the rows kept.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A layer of the geom over an evenly spaced or a stored x, and y values with NaN, or with none; a render that waits. A
    ///   table that keeps 1,234 or 700,001 rows.
    ///
    /// Steps:
    /// - Append to counts below the capacity, at it, one past it, and on past four or two capacities and the edges of chunks, one
    ///   append of more rows than are kept among them. After each, render the same spec with the plan; render a spec of the
    ///   same layer over a DataTable of the rows kept with a new plan.
    ///
    /// Expected:
    /// - The same x and y domains, and the same commands and records, entry for entry.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Layers))]
    public void Render_AsTheTableDropsRows_EqualsATableOfTheRowsKept(string geom, bool stored, bool nan, int keep)
    {
        int[] counts =
            keep == 1_234
                ? [0, 1, 1_000, 1_234, 1_235, 1_300, 2_468, 2_468, 6_000, 6_063, 6_064, 6_065]
                :
                [
                    600_000,
                    700_001,
                    700_002,
                    Column.ChunkLength,
                    Column.ChunkLength + 700_003,
                    2 * Column.ChunkLength,
                    (2 * Column.ChunkLength) + 700_010,
                ];
        var data = new Data(counts[^1], nan);
        using var pool = new PlotWorkerPool(2);
        using var table = Data.Create(stored, keep);
        using var plan = TestPlans.Create(pool, 200, 100);
        plan.Waits = true;
        var spec = PlotGrowthTests.Spec(table.Table, geom, stored);
        foreach (var rows in counts)
        {
            data.AppendTo(table, rows, stored);
            var drawn = plan.Render(spec);

            using var whole = TestPlans.Create(pool, 200, 100);
            whole.Waits = true;
            var expected = whole.Render(PlotGrowthTests.Spec(data.Whole(rows, stored, Math.Max(0, rows - keep)), geom, stored));
            Assert.Equal((whole.XDomain, whole.YDomain), (plan.XDomain, plan.YDomain));
            GeomTesting.AssertSameList(expected, drawn);
        }
    }

    /// <summary>
    /// A frame draws the rows kept at the count it read, while another thread appends and uses the memory of dropped chunks
    /// again, and layers that are made slowly hold older rows.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps 300,000 rows; an engine that does not wait, over a line, a step, and an area, and another over a
    ///   figure of a line and a moving average, and of the three. A thread that appends 5,000,000 rows in batches of up to 9,999, and waits for a
    ///   frame every 20 batches.
    ///
    /// Steps:
    /// - Draw frames until every row is drawn; compare every 25th frame, and the last, with a new plan over the rows kept.
    ///
    /// Expected:
    /// - The lists compared are equal, entry for entry; the figure's plots read one count; no layer fails and no thread throws; the moving average is replaced
    ///   while the table grows.
    /// - Every chunk not freed is one the table keeps or a layer reads: never more than 4. After the engines are disposed and
    ///   what they were making ended, at most 2.
    /// </remarks>
    [Fact]
    public void RenderFrame_WhileAnotherThreadAppends_DrawsTheRowsKept()
    {
        const int Keep = 300_000;
        var data = new Data(5_000_000, nan: false);
        using var pool = new PlotWorkerPool(2);
        using var table = Data.Create(stored: true, Keep);
        var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        var slow = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        List<WorkFailure> failures = [];
        engine.WorkFailed += (in WorkFailure failure) => failures.Add(failure);
        slow.WorkFailed += (in WorkFailure failure) => failures.Add(failure);
        engine.SetPlot(PlotGrowthTests.Lines(table.Table));
        slow.SetFigure(Figure.HConcat(PlotGrowthTests.Beside(table.Table, "smooth"), PlotGrowthTests.Lines(table.Table)));
        var (drawnFrames, stop) = (0, false);
        Exception? thrown = null;
        var writer = new Thread(() =>
            thrown = Record.Exception(() =>
            {
                var random = new Random(3);
                for (var (rows, batch) = (0, 0); rows < data.Length && !Volatile.Read(ref stop); batch++)
                {
                    rows = Math.Min(rows + random.Next(1, 10_000), data.Length);
                    data.AppendTo(table, rows, stored: true);
                    if (batch % 20 == 19)
                    {
                        var before = Volatile.Read(ref drawnFrames);
                        Eventually.True(() => Volatile.Read(ref drawnFrames) > before || Volatile.Read(ref stop), "a frame");
                    }
                }
            })
        );
        writer.Start();
        var (frames, replaced, layer) = (0, 0, (LayerPlan?)null);
        try
        {
            Eventually.True(
                () =>
                {
                    engine.RenderFrame();
                    slow.RenderFrame();
                    var (rows, plans) = ((int)engine.Plan!.RowsRead, slow.Figure!.Plans);
                    Assert.Equal(plans[0].RowsRead, plans[1].RowsRead);
                    Assert.InRange(table.Table.Rows!.Kept!.ChunkCount, 0, 4);
                    if (plans[0].Layers.Count > 1 && !ReferenceEquals(layer, plans[0].Layers[1]))
                    {
                        (replaced, layer) = (replaced + 1, plans[0].Layers[1]);
                    }

                    if (rows > 0 && (frames++ % 25 == 0 || rows == data.Length))
                    {
                        AssertKept(engine.Plan, data, rows, Keep, pool);
                    }

                    _ = Interlocked.Increment(ref drawnFrames);
                    return rows == data.Length;
                },
                "every row drawn"
            );
        }
        finally
        {
            Volatile.Write(ref stop, true);
            writer.Join();
        }

        Assert.Null(thrown);
        Assert.Empty(failures);
        Assert.True(replaced >= 3, $"the moving average was replaced {replaced} times");
        engine.Dispose();
        slow.Dispose();
        Eventually.True(
            () =>
            {
                // A making given up holds its rows until it ends; an append of no rows frees what was let go.
                data.AppendTo(table, (int)table.Length, stored: true);
                return table.Table.Rows!.Kept!.ChunkCount <= 2;
            },
            "the chunks let go"
        );
    }

    /// <summary>
    /// Layers over all their rows draw what they drew until the rows kept now are ready, and settle on those, on the CPU path
    /// and on the index path.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait and a pool of 1 thread; a line, and beside it points, a density, points, rects, segments,
    ///   or bars of a number, or a moving average, of a table that keeps 100,000 or 200,000 rows and dropped 1,000,000.
    ///
    /// Steps:
    /// - 3 times: append 60,000 rows; draw one frame; draw until a frame is not provisional.
    ///
    /// Expected:
    /// - The first frame has the new rows in the line and the layer as it was; points and rects of 100,000 rows follow in it, for
    ///   the rows kept stay below the limit of the CPU path. The settled one equals a new engine's over a
    ///   table of the rows kept: the list where no page or tile is used, else the points drawn, the codes, and the density's top.
    /// </remarks>
    [Theory]
    [InlineData("point", 100_000)]
    [InlineData("raw point", 200_000)]
    [InlineData("density", 200_000)]
    [InlineData("raw number point", 200_000)]
    [InlineData("rect", 100_000)]
    [InlineData("wide rect", 200_000)]
    [InlineData("segment", 200_000)]
    [InlineData("number bar", 200_000)]
    [InlineData("smooth", 100_000)]
    public void RenderFrame_LayerOverAllRows_SettlesOnTheRowsKept(string geom, int keep)
    {
        var rows = 1_000_000 + keep;
        var data = new Data(rows + 180_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true, keep);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        data.AppendTo(table, rows, stored: true);
        engine.SetPlot(PlotGrowthTests.Beside(table.Table, geom));
        PlotGrowthTests.Settle(engine);
        while (rows < data.Length)
        {
            var before = rows;
            rows += 60_000;
            data.AppendTo(table, rows, stored: true);
            engine.RenderFrame();
            var follows = geom is "point" or "rect";
            Assert.Equal(!follows, engine.IsProvisional);
            Assert.Equal((rows, follows ? rows : before), PlotGrowthTests.Rows(engine));

            PlotGrowthTests.Settle(engine);
            Assert.Equal((rows, rows), PlotGrowthTests.Rows(engine));
            using var whole = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
            whole.SetPlot(PlotGrowthTests.Beside(data.Whole(rows, stored: true, rows - keep), geom));
            PlotGrowthTests.Settle(whole);
            var (expected, drawn) = (whole.Plan!, engine.Plan!);
            Assert.Equal((expected.XDomain, expected.YDomain), (drawn.XDomain, drawn.YDomain));
            Assert.Equal(expected.List.Images.Length, drawn.List.Images.Length);
            if (drawn.Layers[1] is IndexedPointPlan points)
            {
                var reference = (IndexedPointPlan)expected.Layers[1];
                Assert.Equal(PlotGrowthTests.Points(expected.List), PlotGrowthTests.Points(drawn.List));
                Assert.Equal(geom == "density" ? 0 : keep, PlotGrowthTests.Points(drawn.List));
                Assert.Equal((reference.Panel.Rows, reference.Panel.Top), (points.Panel.Rows, points.Panel.Top));
                Assert.Equal(geom == "raw number point", points.Codes is not null);
                if (points.Codes is { } codes)
                {
                    Assert.Equal(reference.Codes!.Read(0, 60_000).ToArray(), codes.Read(0, 60_000).ToArray());
                }
            }
            else
            {
                GeomTesting.AssertSameList(expected.List, drawn.List);
            }
        }
    }

    /// <summary>
    /// The rows of a selection are the rows' own numbers, of the ones kept, for a line, for points on the CPU path, and on the
    /// index path.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps 100,000 or 300,000 rows, with 1,234,567 appended: the first row kept is no multiple of 64 and the
    ///   rows lie in two chunks. An engine that waits.
    ///
    /// Steps:
    /// - Select a rectangle over a middle part of x and y, draw, and ask the rows of the layer.
    ///
    /// Expected:
    /// - Contains, Count, and Ranges give the rows of a loop over the values kept, by their numbers.
    /// </remarks>
    [Theory]
    [InlineData("line", 100_000)]
    [InlineData("point", 100_000)]
    [InlineData("raw point", 300_000)]
    [InlineData("rect", 100_000)]
    [InlineData("wide rect", 300_000)]
    public void SelectedRows_AreTheRowsOwnNumbers(string geom, int keep)
    {
        var data = new Data(1_234_567, nan: false);
        using var pool = new PlotWorkerPool(2);
        using var table = Data.Create(stored: true, keep);
        using var engine = new PlotEngine(new NullBackend(), 640, 360, 1, pool) { WaitsForIndexes = true };
        data.AppendTo(table, data.Length, stored: true);
        engine.SetPlot(PlotGrowthTests.Spec(table.Table, geom, stored: true));
        engine.RenderFrame();
        var first = data.Length - keep;
        var (low, high) = (data.T[first + (keep / 4)], data.T[first + (keep / 2)]);
        engine.Select(Selection2D.Rectangle(Panel, ViewRange.FromValues(low, high), ViewRange.FromValues(-40.0, 60.0)));
        engine.RenderFrame();
        var rows = Selected(engine);

        List<long> expected = [];
        for (var i = first; i < data.Length; i++)
        {
            // A rect is selected when it meets the selection, a point when it lies in it.
            var ((x0, x1), (y0, y1)) = geom switch
            {
                "rect" => ((data.T[i], data.T[i]), (data.A[i], data.B[i])),
                "wide rect" => ((data.T[i], i * 0.5), (data.A[i], data.B[i])),
                _ => ((data.T[i], data.T[i]), (data.A[i], data.A[i])),
            };
            if (Math.Min(x0, x1) <= high && Math.Max(x0, x1) >= low && Math.Min(y0, y1) <= 60 && Math.Max(y0, y1) >= -40)
            {
                expected.Add(i);
            }
        }

        Assert.NotEmpty(expected);
        Assert.Equal(expected.Count, rows.Count);
        Assert.All(expected, i => Assert.True(rows.Contains(i)));
        Assert.False(rows.Contains(0) || rows.Contains(first - 1));
        Assert.Equal(expected, rows.Ranges().SelectMany(r => Enumerable.Range((int)r.Start, (int)(r.End - r.Start)).Select(i => (long)i)));
    }

    /// <summary>
    /// The rows asked of a selection are read from the values there were, though the engine is disposed and the table goes
    /// round before the workers come to them.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps 100,000 rows, full; points drawn; a pool of 1 thread, which another job holds.
    ///
    /// Steps:
    /// - Select a rectangle and ask the rows. Dispose the engine. Append 3 chunks of rows, 100,000 at a time. Let the thread go
    ///   and wait for the rows. Append once more.
    ///
    /// Expected:
    /// - The rows are a loop's over the values at the time of the call. After them the table frees the chunks they held.
    /// </remarks>
    [Fact]
    public async Task SelectedRows_OfRowsDroppedMeanwhile_AreReadBeforeTheirMemoryIsUsedAgain()
    {
        const int Keep = 100_000;
        var data = new Data(Keep + (31 * Keep) + 10, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true, Keep);
        using var go = new ManualResetEventSlim();
        var engine = new PlotEngine(new NullBackend(), 640, 360, 1, pool) { WaitsForIndexes = true };
        data.AppendTo(table, Keep, stored: true);
        engine.SetPlot(PlotGrowthTests.Spec(table.Table, "point", stored: true));
        engine.RenderFrame();
        var (low, high) = (data.T[20_000], data.T[70_000]);
        engine.Select(Selection2D.Rectangle(Panel, ViewRange.FromValues(low, high), ViewRange.FromValues(-0.5, 0.5)));
        var held = pool.RunChunks(1, _ => go.Wait(TimeSpan.FromSeconds(60)));
        Task<RowSelection> asked;
        try
        {
            asked = engine.SelectedRowsAsync(0, 0).AsTask();
            Assert.False(asked.IsCompleted);
            engine.Dispose();
            for (var rows = 2 * Keep; rows <= 32 * Keep; rows += Keep)
            {
                data.AppendTo(table, rows, stored: true);
            }
        }
        finally
        {
            go.Set();
        }

        // The engine is gone: nothing below needs its thread.
        var answer = await asked;
        await held;
        var expected = Enumerable.Range(0, Keep).Where(i => data.T[i] >= low && data.T[i] <= high && data.A[i] is >= -0.5f and <= 0.5f).ToArray();
        Assert.Equal(expected.Length, answer.Count);
        Assert.All(expected, i => Assert.True(answer.Contains(i)));
        data.AppendTo(table, data.Length, stored: true);
        Assert.InRange(table.Table.Rows!.Kept!.ChunkCount, 1, 2);
    }

    /// <summary>
    /// The layers drawn while a new spec's are made keep the rows they read, though the plan's pins went on without them.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait, over 200,000 points of a table that keeps as many, settled; then a pool whose only
    ///   thread another job holds.
    ///
    /// Steps:
    /// - Append rows past the first chunk without a frame, so that the new plot's pins hold none of the points' rows. Set a plot
    ///   of a moving average, which takes over the points' pin, or of a histogram, which lets it go; its layer cannot be made.
    ///   Append 2 chunks of rows, 100,000 at a time, a frame before each. Let the thread go and draw until settled; append once
    ///   more.
    ///
    /// Expected:
    /// - Meanwhile the layer drawn is the points', and its columns give the values of the rows they had. Once it is replaced,
    ///   its chunks are freed.
    /// </remarks>
    [Theory]
    [InlineData("smooth")]
    [InlineData("histogram")]
    public void SetPlot_WhileTheNewLayersAreMade_TheOldOnesKeepTheirRows(string next)
    {
        const int Keep = 200_000;
        var data = new Data((3 * Column.ChunkLength) + (2 * Keep), nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true, Keep);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        using var go = new ManualResetEventSlim();
        data.AppendTo(table, Keep, stored: true);
        engine.SetPlot(PlotGrowthTests.Spec(table.Table, "raw point", stored: true));
        PlotGrowthTests.Settle(engine);
        var old = engine.Plan!.Layers[0];
        _ = pool.RunChunks(1, _ => go.Wait(TimeSpan.FromSeconds(60)));
        try
        {
            const int Later = Column.ChunkLength + (2 * Keep);
            data.AppendTo(table, Later, stored: true);
            engine.SetPlot(PlotGrowthTests.Spec(table.Table, next, stored: true));
            for (var rows = Later + 100_000; rows < data.Length - 100_000; rows += 100_000)
            {
                engine.RenderFrame();
                data.AppendTo(table, rows, stored: true);
            }

            Assert.Same(old, engine.Plan.Layers[0]);
            Assert.Equal(data.T[..Keep], ((Column<double>)old.Columns[0]).GetChunk(0)[..Keep]);
        }
        finally
        {
            go.Set();
        }

        PlotGrowthTests.Settle(engine);
        Assert.NotSame(old, engine.Plan.Layers[0]);
        data.AppendTo(table, data.Length, stored: true);
        Assert.InRange(table.Table.Rows!.Kept!.ChunkCount, 1, 2);
    }

    /// <summary>
    /// A making given up for a plot whose layers the frame makes itself holds the rows it reads until it ends, though the pin of the lines it was
    /// made over moves on with the frames.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait, over a line and a histogram of a table that keeps 200,000 rows, settled in the first
    ///   chunk.
    ///
    /// Steps:
    /// - Append rows into the fourth chunk without a frame. Set the plot with a step in place of the line, on a scale whose
    ///   transform holds the workers that call it, and wait until one does: the making runs over the newest rows for the step
    ///   and over the first ones for the histogram, whose pin stayed.
    /// - Set a plot of the line and an area, which are not made beside the frames and keep the plan's shared pin, and append
    ///   rows into the fifth and the sixth chunk, a frame after each. Let the thread go; append no rows until the chunks are gone.
    ///
    /// Expected:
    /// - The frames draw the line over the newest rows, and while the making waits the fourth chunk, which no pin of the plan's
    ///   has any more, is not freed. Afterwards it is.
    /// </remarks>
    [Fact]
    public void SetPlot_OfFollowingLayersWhileOthersAreMade_TheMakingKeepsItsRowsUntilItEnds()
    {
        const int Keep = 200_000;
        var data = new Data((5 * Column.ChunkLength) + (2 * Keep), nan: false);
        using var pool = new PlotWorkerPool(4);
        using var table = Data.Create(stored: true, Keep);
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        using var go = new ManualResetEventSlim();
        var scale = new HoldsOffThread(Environment.CurrentManagedThreadId, go);
        data.AppendTo(table, Keep, stored: true);
        var line = PlotGrowthTests.Spec(table.Table, "line", stored: true);
        var histogram = PlotGrowthTests.Spec(table.Table, "histogram", stored: true);
        engine.SetPlot(histogram with { Layers = [.. line.Layers, .. histogram.Layers] });
        PlotGrowthTests.Settle(engine);
        try
        {
            data.AppendTo(table, (3 * Column.ChunkLength) + (2 * Keep), stored: true);
            engine.SetPlot(
                histogram with
                {
                    Layers = [.. PlotGrowthTests.Spec(table.Table, "step", stored: true).Layers, .. histogram.Layers],
                    ScaleX = Scale.Transform(scale) with { Domain = (-1_000, 1_000) },
                }
            );
            engine.RenderFrame();
            Eventually.True(() => scale.Held, "a worker in the transform");
            engine.SetPlot(line with { Layers = [.. line.Layers, .. PlotGrowthTests.Spec(table.Table, "area", stored: true).Layers] });
            for (var rows = (4 * Column.ChunkLength) + (2 * Keep); rows <= data.Length; rows += Column.ChunkLength / 2)
            {
                data.AppendTo(table, rows, stored: true);
                engine.RenderFrame();
            }

            Assert.Equal(table.Length, ((Column<double>)engine.Plan!.Layers[0].Columns[0]).Length);
            Assert.True(table.Table.Rows!.Kept!.TryHold(3, 4, 0, 0), "the chunk of the rows the making reads was freed");
            table.Table.Rows.Kept.Drop(3, 4, 0, 0);
        }
        finally
        {
            go.Set();
        }

        Eventually.True(
            () =>
            {
                engine.RenderFrame();
                data.AppendTo(table, (int)table.Length, stored: true);
                return table.Table.Rows!.Kept!.ChunkCount <= 2;
            },
            "the making's chunks let go"
        );
    }

    /// <summary>
    /// A making given up with its engine holds the rows it reads until it ends, and then lets them go.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine that does not wait, over a histogram of a table that keeps 200,000 rows, on a scale whose transform holds the
    ///   workers that call it.
    ///
    /// Steps:
    /// - Draw a frame, and wait until a worker is in the transform: the making runs. Dispose the engine; append 3 chunks of
    ///   rows, 100,000 at a time. Let the thread go, and append no rows until the chunks are gone.
    ///
    /// Expected:
    /// - While the making waits, the table still has the chunk of its rows beside its own. Afterwards it has its own alone.
    /// </remarks>
    [Fact]
    public void Dispose_WhileALayerIsMade_KeepsItsRowsUntilItEnds()
    {
        const int Keep = 200_000;
        var data = new Data((3 * Column.ChunkLength) + Keep, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true, Keep);
        using var go = new ManualResetEventSlim();
        data.AppendTo(table, Keep, stored: true);
        var scale = new HoldsOffThread(Environment.CurrentManagedThreadId, go);
        try
        {
            using (var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool))
            {
                engine.SetPlot(
                    PlotGrowthTests.Spec(table.Table, "histogram", stored: true) with
                    {
                        ScaleX = Scale.Transform(scale) with { Domain = (-1_000, 1_000) },
                    }
                );
                engine.RenderFrame();
                Eventually.True(() => scale.Held, "a worker in the transform");
            }

            for (var rows = 2 * Keep; rows <= data.Length; rows += 100_000)
            {
                data.AppendTo(table, rows, stored: true);
            }

            Assert.True(table.Table.Rows!.Kept!.TryHold(0, 1, 0, 0), "the chunk of the rows the making reads was freed");
            table.Table.Rows.Kept.Drop(0, 1, 0, 0);
        }
        finally
        {
            go.Set();
        }

        Eventually.True(
            () =>
            {
                data.AppendTo(table, (int)table.Length, stored: true);
                return table.Table.Rows!.Kept!.ChunkCount <= 2;
            },
            "the making's chunks let go"
        );
    }

    /// <summary>
    /// A hit names the row by its own number, and the tooltip's values are that row's, on every path of a hit.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps 1,000 or 200,000 rows, with 1,100,000 appended; an engine that waits.
    ///
    /// Steps:
    /// - Test the pixel of each of 20 rows' values within 4 pixels.
    ///
    /// Expected:
    /// - Each finds a hit; its row is kept, and its x and y are the values of that row in the arrays.
    /// </remarks>
    [Theory]
    [InlineData("line", 1_000)]
    [InlineData("step", 200_000)]
    [InlineData("point", 1_000)]
    [InlineData("raw point", 200_000)]
    public void HitTest_NamesTheRowsOwnNumber(string geom, int keep)
    {
        var data = new Data(1_100_000, nan: false);
        using var pool = new PlotWorkerPool(2);
        using var table = Data.Create(stored: true, keep);
        using var engine = new PlotEngine(new NullBackend(), 640, 360, 1, pool) { WaitsForIndexes = true };
        data.AppendTo(table, data.Length, stored: true);
        engine.SetPlot(PlotGrowthTests.Spec(table.Table, geom, stored: true));
        engine.RenderFrame();
        var first = data.Length - keep;
        var results = new SeriesHit[8];
        for (var i = 0; i < 20; i++)
        {
            var row = first + (i * (keep / 20)) + 7;
            var pixel = engine.ViewToPixel(Panel, ViewRange.FromValues(data.T[row], data.T[row]), ViewRange.FromValues(data.A[row], data.A[row]));
            var count = engine.HitTest(pixel, 4, HitMode.XY, results);
            Assert.True(count > 0, $"no hit at row {row}");
            var hit = results[0];
            Assert.InRange(hit.Row, first, data.Length - 1);
            Assert.Equal((data.T[(int)hit.Row], (double)data.A[(int)hit.Row]), (hit.X, hit.Y));
        }
    }

    /// <summary>
    /// A selected point whose row is dropped leaves the selection, with a notice; the others stay, and the last one takes the
    /// selection with it. A range stays, whatever is dropped (design §6.4 "行を捨てる表").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps 1,000 rows, with 1,000; an engine that waits; the points of rows 100, 500, and 900 selected.
    ///
    /// Steps:
    /// - Append to 1,100 rows, then 1,101, 1,501, 1,502, and 1,901, a frame each. Then select an x range and a rectangle and
    ///   append 5,000 rows.
    ///
    /// Expected:
    /// - The points are 3, 2, 1 (row 900 alone), 1, and none, and the notices 0, 1, 2, 2, 3 in all; the hits left are as they
    ///   were taken. The rectangle is the same object after its rows are gone, without a notice, and holds no rows.
    /// </remarks>
    [Fact]
    public void Selection_PointsLeaveWithTheirRowsAndRangesStay()
    {
        var data = new Data(10_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true, 1_000);
        using var engine = new PlotEngine(new NullBackend(), 640, 360, 1, pool) { WaitsForIndexes = true };
        data.AppendTo(table, 1_000, stored: true);
        engine.SetPlot(PlotGrowthTests.Spec(table.Table, "point", stored: true));
        engine.RenderFrame();
        var results = new SeriesHit[8];
        List<SeriesHit> picked = [];
        foreach (var row in (int[])[100, 500, 900])
        {
            var pixel = engine.ViewToPixel(Panel, ViewRange.FromValues(data.T[row], data.T[row]), ViewRange.FromValues(data.A[row], data.A[row]));
            var count = engine.HitTest(pixel, 6, HitMode.XY, results);
            picked.Add(results.AsSpan(0, count).ToArray()[0] with { Row = row });
        }

        engine.Select(Selection2D.OfPoints(Panel, picked.ToArray()));
        List<int> told = [];
        engine.SelectionChanged += told.Add;
        foreach (var (rows, left, notices) in ((int, int, int)[])[(1_100, 3, 0), (1_101, 2, 1), (1_501, 1, 2), (1_502, 1, 2), (1_901, 0, 3)])
        {
            data.AppendTo(table, rows, stored: true);
            engine.RenderFrame();
            Assert.Equal((left, notices), (engine.Selection(0)?.Points.Length ?? 0, told.Count));
            Assert.Equal(picked.TakeLast(left), engine.Selection(0)?.Points.ToArray() ?? []);
        }

        Assert.All(told, plot => Assert.Equal(0, plot));
        Assert.Null(engine.Selection(0));

        engine.Select(Selection2D.Rectangle(Panel, ViewRange.FromValues(data.T[1_000], data.T[1_500]), ViewRange.FromValues(-10.0, 10.0)));
        engine.RenderFrame();
        var (rectangle, before) = (engine.Selection(0), told.Count);
        Assert.True(Selected(engine).Count > 0);
        data.AppendTo(table, 6_901, stored: true);
        engine.RenderFrame();
        Assert.Same(rectangle, engine.Selection(0));
        Assert.Equal(before, told.Count);
        Assert.Equal(0, Selected(engine).Count);
    }

    /// <summary>
    /// The full range is that of the rows kept, so a following axis leaves the dropped ones; the latest width and the latest
    /// rows are held to the rows kept; a view stays where it is.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A line of a table that keeps 1,000 rows, whose values widen with the rows, then narrow; an engine that waits and
    ///   follows the full range, the latest 50 of x, or the latest 300 or 5,000 rows, with an AutoRangeY or none.
    ///
    /// Steps:
    /// - Append 700 rows 8 times, a frame each. Then take the constraint out, give x and y a view, and append 5,000 rows.
    ///
    /// Expected:
    /// - In each frame x is the range by a loop over the rows kept. y is that of the rows kept, or of those shown with an
    ///   AutoRangeY. The view stays, and the full range is the last rows'.
    /// </remarks>
    [Theory]
    [InlineData("full", false)]
    [InlineData("width", false)]
    [InlineData("width", true)]
    [InlineData("rows", true)]
    [InlineData("more rows", false)]
    public void Follow_OfATableThatDropsRows_HoldsTheRowsKept(string mode, bool fits)
    {
        const int Keep = 1_000;
        var data = new Data(20_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true, Keep);
        using var engine = new PlotEngine(new NullBackend(), 640, 360, 1, pool) { WaitsForIndexes = true };
        engine.Options.ZoomAnimation = TimeSpan.Zero;
        engine.SetPlot(PlotGrowthTests.Spec(table.Table, "line", stored: true));
        engine.Views.SetFollow(
            mode switch
            {
                "full" => XFollow.Full,
                "width" => XFollow.LatestWidth(50),
                "rows" => XFollow.LatestRows(300),
                _ => XFollow.LatestRows(5_000),
            }
        );
        if (fits)
        {
            engine.Constraints.Add(new AutoRangeY(engine));
        }

        for (var rows = 700; rows <= 5_600; rows += 700)
        {
            data.AppendTo(table, rows, stored: true);
            engine.RenderFrame();
            var first = Math.Max(0, rows - Keep);
            var shown = mode switch
            {
                "rows" => Math.Max(first, rows - 300),
                "width" => Enumerable.Range(first, rows - first).First(i => data.T[i] >= data.T[rows - 1] - 50),
                _ => first,
            };

            // A y fits every row kept whose x is in the view: those that repeat the first one's too.
            var fitted = Enumerable.Range(first, rows - first).First(i => data.T[i] >= data.T[shown]);
            var view = (PanelView2D)engine.CurrentView(Panel);
            Assert.Equal((mode == "width" ? data.T[rows - 1] - 50 : data.T[shown], data.T[rows - 1]), (view.X.LowValue, view.X.HighValue));
            Assert.Equal(Range(fits ? fitted : first, rows), (view.Y.LowValue, view.Y.HighValue));
            AssertFull(first, rows);
        }

        var kept = new PanelView2D(ViewRange.FromValues(10, 20), ViewRange.FromValues(-1, 1));

        // A frame takes the constraints there are: y stops fitting with the next one.
        engine.Constraints.Clear();
        engine.RenderFrame();
        engine.Views.SetView(Panel, kept);
        data.AppendTo(table, 10_600, stored: true);
        engine.RenderFrame();
        Assert.Equal(kept, engine.CurrentView(Panel));
        AssertFull(9_600, 10_600);

        (double Low, double High) Range(int start, int end)
        {
            var values = data.A[start..end].ToArray();
            return (values.Min(), values.Max());
        }

        void AssertFull(int first, int rows)
        {
            var (x, y) = (engine.FullRange(Panel, ViewAxes.X), engine.FullRange(Panel, ViewAxes.Y));
            Assert.Equal((data.T[first], data.T[rows - 1]), (x.LowValue, x.HighValue));
            Assert.Equal(Range(first, rows), (y.LowValue, y.HighValue));
        }
    }

    /// <summary>
    /// A line whose x is out of order fails alone and draws again once the row that broke the order is dropped, with no new
    /// spec (design §4.8 "伸びる表").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps 1,000 rows of x, the row's number, and y; an engine that does not wait, over a line, settled at 500.
    ///
    /// Steps:
    /// - Append row 500 with x 3; draw. Append to 1,400 rows; draw. Append to 1,501, whose first kept row is 501; draw until
    ///   settled.
    ///
    /// Expected:
    /// - One failure in all, and no layer while the row is kept. Then the layer draws the rows from 501 on.
    /// </remarks>
    [Fact]
    public void RenderFrame_TheRowOutOfOrderIsDropped_DrawsTheLayerAgain()
    {
        using var pool = new PlotWorkerPool(1);
        using var table = AppendableTable.Create().Add<double>("x").Add<double>("y").KeepLatest(1_000).Build();
        var (x, y) = (table.Table.Col<double>("x"), table.Table.Col<double>("y"));
        using var engine = new PlotEngine(new NullBackend(), 200, 100, 1, pool);
        List<WorkFailure> failures = [];
        engine.WorkFailed += (in WorkFailure failure) => failures.Add(failure);
        Append(500);
        engine.SetPlot(Plot.Create(table.Table).Theme(TestPlans.Bare).Line(x, y).Build());
        PlotGrowthTests.Settle(engine);
        Assert.NotEmpty(engine.Plan!.List.Polylines.ToArray());

        Append(501, 3);
        engine.RenderFrame();
        _ = Assert.Single(failures);
        Append(1_400);
        engine.RenderFrame();
        Assert.Empty(engine.Plan.List.Polylines.ToArray());

        Append(1_501);
        PlotGrowthTests.Settle(engine);
        _ = Assert.Single(failures);
        Assert.NotEmpty(engine.Plan.List.Polylines.ToArray());
        Assert.Equal((501.0, 1_500.0), (engine.FullRange(Panel, ViewAxes.X).LowValue, engine.FullRange(Panel, ViewAxes.X).HighValue));

        void Append(int rows, double? value = null)
        {
            var values = Enumerable.Range((int)table.Length, rows - (int)table.Length).Select(i => value ?? i).ToArray();
            using var batch = table.BeginAppend(values.Length);
            batch.Write(x, values);
            batch.Write(y, values);
            batch.Commit();
        }
    }

    /// <summary>A frame that drops rows allocates nothing when no tick label changes (requirement P-9).</summary>
    /// <remarks>
    /// Preconditions:
    /// - A line, a step, and an area over a stored x of a table that keeps 200,000 rows, full, across a chunk's edge; both
    ///   axes' domains given, so that no label changes; an engine that waits, warmed with 10 frames of new rows.
    ///
    /// Steps:
    /// - Append 500 rows, check the rows, and draw, measured.
    ///
    /// Expected:
    /// - 0 bytes on the drawing thread; the frame extracted the rows and dropped 500.
    /// </remarks>
    [Fact]
    public void RenderFrame_DroppingRowsWithTheSameLabels_AllocatesNothing()
    {
        var rows = Column.ChunkLength + 50_000;
        var data = new Data(rows + 50_000, nan: false);
        using var pool = new PlotWorkerPool(1);
        using var table = Data.Create(stored: true, 200_000);
        using var engine = new PlotEngine(new NullBackend(), 640, 360, 1, pool) { WaitsForIndexes = true };
        data.AppendTo(table, rows, stored: true);
        engine.SetPlot(
            PlotGrowthTests.Lines(table.Table) with
            {
                ScaleX = Scale.Linear().WithDomain(0, 1_000_000),
                ScaleY = Scale.Linear().WithDomain(-200, 200),
            }
        );
        engine.RenderFrame();
        var (extractions, first) = (engine.Plan!.Extractions, engine.Plan.FirstRowRead);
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
        Assert.Equal((extractions + 11, first + 5_500), (engine.Plan.Extractions, engine.Plan.FirstRowRead));
    }

    // On the test's thread, which made the engine.
    private static RowSelection Selected(PlotEngine engine) => engine.SelectedRowsAsync(0, 0).AsTask().GetAwaiter().GetResult();

    private static void AssertKept(PlotPlan drawn, Data data, int rows, int keep, PlotWorkerPool pool)
    {
        using var whole = TestPlans.Create(pool, 200, 100);
        whole.Waits = true;
        var expected = whole.Render(PlotGrowthTests.Lines(data.Whole(rows, stored: true, Math.Max(0, rows - keep))));
        Assert.Equal((whole.Panels[0].LearnedX, whole.Panels[0].LearnedY), (drawn.Panels[0].LearnedX, drawn.Panels[0].LearnedY));
        GeomTesting.AssertSameList(expected, drawn.List);
    }

    /// <summary>The identity, which holds every thread but one until it is let go.</summary>
    private sealed class HoldsOffThread(int thread, ManualResetEventSlim go) : IScale
    {
        private volatile bool _held;

        public bool Held => _held;

        public void Forward(ReadOnlySpan<double> values, Span<double> destination)
        {
            if (Environment.CurrentManagedThreadId != thread)
            {
                _held = true;
                _ = go.Wait(TimeSpan.FromSeconds(60));
            }

            values.CopyTo(destination);
        }

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination) => values.CopyTo(destination);
    }
}
