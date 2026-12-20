using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scenes of row R3e1 (docs/benchmarks/r3e1-categorical-x.md, Issue #800): the workers' pass of a categorical line's
/// cells, the pass that writes a categorical x's numbers for the index path, the index's build over them, a frame of the
/// index path with a band x against a numeric x, and the hit test of a categorical line whose categories outnumber the pixel
/// columns. No data file: the numbers are an int array spread by a multiplicative hash, the y a native float column.
/// <code>
///   categorical cells &lt;rows&gt; &lt;categories&gt; [repeats]
///   categorical extremes &lt;rows&gt; &lt;categories&gt; [repeats]
///   categorical counts &lt;rows&gt; &lt;categories&gt; [repeats]
///   categorical numbers &lt;rows&gt; [repeats]
///   categorical index &lt;rows&gt; [repeats] [folder of a mapped y]
///   categorical frame &lt;rows&gt; &lt;categories&gt; &lt;band|numeric&gt; [frames] [one spec's number, built 64 times]
///   categorical hit &lt;rows&gt; &lt;categories&gt; [places]
/// </code>
/// </summary>
internal static class CategoricalScene
{
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("categorical <cells|extremes|counts|numbers|index|frame|hit> <rows> ...");
            return 2;
        }

        var rows = long.Parse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture);
        return args[0] switch
        {
            "cells" => Cells(rows, Arg(args, 2, 10), Arg(args, 3, 3), extremes: false),
            "extremes" => Cells(rows, Arg(args, 2, 10), Arg(args, 3, 3), extremes: true),
            "counts" => Counts(rows, Arg(args, 2, 10), Arg(args, 3, 3)),
            "numbers" => Numbers(rows, Arg(args, 2, 3)),
            "index" => Index(rows, Arg(args, 2, 1), args.Length > 3 ? args[3] : null),
            "frame" => Frame(rows, Arg(args, 2, 100), args.Length > 3 && args[3] == "numeric", Arg(args, 4, 600), Arg(args, 5, -1)),
            "hit" => Hit(rows, Arg(args, 2, 100_000), Arg(args, 3, 1000)),
            _ => 2,
        };
    }

    private static int Arg(ReadOnlySpan<string> args, int i, int otherwise) =>
        args.Length > i ? (int)double.Parse(args[i], CultureInfo.InvariantCulture) : otherwise;

    // The workers' pass of the cells of a categorical line (CategoryCellsWork, design §5.5.3), or of row G7b's least and
    // greatest y a category (CategoryExtremesWork): the time from its start to its end, over the whole Y column, a repeat a
    // fresh pass, and apart the time its last job took to join the parts (design §9).
    private static int Cells(long rows, int categories, int repeats, bool extremes)
    {
        var (x, y, _) = Data(rows, categories);
        using (y)
        {
            var pool = PlotWorkerPool.Shared;
            for (var r = 0; r < repeats; r++)
            {
                var mark = MachineLoad.Now();
                var start = Stopwatch.GetTimestamp();
                long join;
                if (extremes)
                {
                    var pass = pool.StartCategoryExtremes(x, y, new RowRange(0, rows));
                    pass.Completion.GetAwaiter().GetResult();
                    join = pass.JoinTicks;
                }
                else
                {
                    var pass = pool.StartCategoryCells(x, y, new RowRange(0, rows));
                    pass.Completion.GetAwaiter().GetResult();
                    join = pass.JoinTicks;
                }

                var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var (others, own) = MachineLoad.CoresSince(mark);
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{(extremes ? "extremes" : "cells")} rows={rows} categories={categories} repeat={r}: {ms:F1} ms ({rows / ms * 1e3:E3} rows/s), join {join * 1e3 / Stopwatch.Frequency:F1} ms; cores own={own:F1} others={others:F1}; free memory {FreeMemory() / 1e9:F1} GB"
                    )
                );
            }
        }

        return 0;
    }

    // The workers' count of each category's rows for a vertical rule over categories (CategoryCountsWork, Issue #798
    // Decisions 12, 15 and 16): the time from its start to its end, over the whole column, a repeat a fresh pass, and
    // whether it added into the shared counts.
    private static int Counts(long rows, int categories, int repeats)
    {
        var (x, y, _) = Data(rows, categories);
        y.Dispose();
        var pool = PlotWorkerPool.Shared;
        for (var r = 0; r < repeats; r++)
        {
            var mark = MachineLoad.Now();
            var start = Stopwatch.GetTimestamp();
            var counts = pool.StartCategoryCounts(x, new RowRange(0, rows));
            counts.Completion.GetAwaiter().GetResult();
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var (others, own) = MachineLoad.CoresSince(mark);
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"counts rows={rows} categories={categories} shared={counts.Shared} repeat={r}: {ms:F1} ms ({rows / ms * 1e3:E3} rows/s); cores own={own:F1} others={others:F1}"
                )
            );
        }

        return 0;
    }

    // The pass that writes a categorical x's numbers as floats (CategoryNumbersWork, Issue #800 Decision 5): a repeat a
    // column of the same numbers, so that each makes its own.
    private static int Numbers(long rows, int repeats)
    {
        var (x, y, codes) = Data(rows, 100);
        y.Dispose();
        for (var r = 0; r < repeats; r++)
        {
            var column = x.WithCodes(codes);
            var mark = MachineLoad.Now();
            var start = Stopwatch.GetTimestamp();
            var numbers = column.Numbers(PlotWorkerPool.Shared);
            numbers.Completion.GetAwaiter().GetResult();
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var (others, own) = MachineLoad.CoresSince(mark);
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"numbers rows={rows} repeat={r}: {ms:F1} ms ({rows / ms * 1e3:E3} rows/s, {rows * 8 / ms / 1e6:F2} GB/s read and written); cores own={own:F1} others={others:F1}"
                )
            );
        }

        return 0;
    }

    // The index's build over the numbers and the y (design §5.5.2 "行 R3e1 のカテゴリの x"): the numbers' pass, then the
    // build to its full snapshot, timed apart. Given a folder, the y goes to a file there and is mapped, so that the index's
    // copy goes to a temporary file in the same folder, deleted with the index; the y's file is deleted at the end.
    private static int Index(long rows, int repeats, string? folder)
    {
        var (x, native, codes) = Data(rows, 100);
        var y = native;
        string? path = null;
        if (folder is not null)
        {
            path = Path.Combine(folder, "categorical-index.y");
            using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                for (var chunk = 0; chunk < native.ChunkCount; chunk++)
                {
                    file.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(native.GetChunk(chunk)));
                }
            }

            native.Dispose();
            y = Column.MapFile<float>(path);
        }

        using (y)
        {
            for (var r = 0; r < repeats; r++)
            {
                var column = x.WithCodes(codes);
                var mark = MachineLoad.Now();
                var start = Stopwatch.GetTimestamp();
                var numbers = column.Numbers(PlotWorkerPool.Shared);
                numbers.Completion.GetAwaiter().GetResult();
                var pass = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var built = Stopwatch.GetTimestamp();
                using var index = PlotWorkerPool.Shared.BuildSpatialIndex(
                    numbers.Column,
                    y,
                    new SpatialIndexInput { Rows = new RowRange(0, rows), TempFolder = folder }
                );
                index.WhenComplete().GetAwaiter().GetResult();
                var build = Stopwatch.GetElapsedTime(built).TotalMilliseconds;
                var (others, own) = MachineLoad.CoresSince(mark);
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"index rows={rows} repeat={r} y={(path is null ? "native" : "mapped")}: numbers {pass:F1} ms, build {build:F1} ms; cores own={own:F1} others={others:F1}; free memory after {FreeMemory() / 1e9:F1} GB"
                    )
                );
            }
        }

        if (path is not null)
        {
            File.Delete(path);
        }

        return 0;
    }

    // A frame of the index path at 1,920 × 1,080 on the hardware (design §5.5.2): points over the categories on a band, or
    // over the numbers as a numeric x, the same rows. After the first display that is not provisional, each frame sets a
    // spec of another y domain (64 in turn), so that every frame records; the CPU time of RenderFrame, the first 60 left out.
    private static int Frame(long rows, int categories, bool numeric, int frames, int only)
    {
        const int Warmup = 60;
        var (x, y, codes) = Data(rows, categories);
        using (y)
        {
            using var asNumbers = numeric ? Column.Wrap(codes.Select(c => (float)c).ToArray()) : null;
            var builder = DataTable.Create().Add("y", y);
            builder = numeric ? builder.Add("x", asNumbers!) : builder.Add("x", x);
            var table = builder.Build();
            var specs = new PlotSpec[64];
            for (var j = 0; j < specs.Length; j++)
            {
                var plot = numeric
                    ? Plot.Create(table).Point(table.Col<float>("x"), table.Col<float>("y")).ScaleX(Scale.Linear().WithDomain(-0.5, categories - 0.5))
                    : Plot.Create(table).Point(table.Cat("x"), table.Col<float>("y")).ScaleX(Scale.Band());
                specs[j] = plot.ScaleY(Scale.Linear().WithDomain(-10, 10 + (0.1 * (only >= 0 ? only : j)))).Theme(Theme.Light).Build();
            }

            using var backend = D3D11Backend.Create();
            _ = DensityScene.Warm(backend);
            using var engine = new PlotEngine(backend, 1920, 1080);
            if (DensityScene.Show(engine, backend, specs[0]) < 0)
            {
                return 1;
            }

            var times = new double[frames];
            var bytes = new long[frames];
            var gpu = Enumerable.Range(0, specs.Length).Select(_ => new List<double>()).ToArray();
            var lastTimed = 0L;
            var mark = MachineLoad.Now();
            for (var f = 0; f < frames + Warmup; f++)
            {
                engine.SetPlot(specs[f % specs.Length]);
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var start = Stopwatch.GetTimestamp();
                engine.RenderFrame();
                if (f >= Warmup)
                {
                    times[f - Warmup] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    bytes[f - Warmup] = GC.GetAllocatedBytesForCurrentThread() - allocated;
                }

                if (backend.LastFrameTime is { } time && time.Frame > lastTimed)
                {
                    lastTimed = time.Frame;
                    gpu[(int)(time.Frame % specs.Length)].Add(time.Duration.TotalMilliseconds);
                }
            }

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"gpu by frame number mod 64 (ms): {string.Join(' ', Enumerable.Range(0, specs.Length).Select(j => $"{j}:{(gpu[j].Count > 0 ? gpu[j].Average() : double.NaN):F2}"))}"
                )
            );

            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"by spec (ms, bytes): {string.Join(' ', Enumerable.Range(0, specs.Length).Select(j => $"{j}:{Enumerable.Range(0, frames).Where(f => (f + Warmup) % specs.Length == j).Average(f => times[f]):F2}/{Enumerable.Range(0, frames).Where(f => (f + Warmup) % specs.Length == j).Max(f => bytes[f])}"))}"
                )
            );

            var (others, own) = MachineLoad.CoresSince(mark);
            var slow = PointsScene.Percentile(times, 0.5) * 1.5;
            var slowSpecs = Enumerable.Range(0, frames).Where(f => times[f] > slow).Select(f => (f + Warmup) % specs.Length).ToArray();
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"frames over 1.5 × p50: {slowSpecs.Length}, by spec {string.Join(',', slowSpecs.Order().Distinct())}"
                )
            );
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"frame rows={rows} categories={categories} x={(numeric ? "numeric" : "band")} frames={frames}: cpu p50={PointsScene.Percentile(times, 0.5):F3} p95={PointsScene.Percentile(times, 0.95):F3} p99={PointsScene.Percentile(times, 0.99):F3} max={times.Max():F3} ms; density={engine.Plan!.List.Images.Length > 0}; cores own={own:F1} others={others:F1}"
                )
            );
        }

        return 0;
    }

    // The hit test of a categorical line over more categories than pixel columns (design §6.3): after the first display, one
    // PlotEngine.HitTest a seeded place in X mode and in XY mode with the hover's radius, each timed.
    private static int Hit(long rows, int categories, int places)
    {
        var (x, y, _) = Data(rows, categories);
        using (y)
        {
            var table = DataTable.Create().Add("x", x).Add("y", y).Build();
            var spec = Plot.Create(table)
                .Line(table.Cat("x"), table.Col<float>("y"))
                .ScaleX(Scale.Band(0, 0))
                .ScaleY(Scale.Linear().WithDomain(-10, 10))
                .Theme(Theme.Light)
                .Build();
            using var backend = D3D11Backend.Create();
            using var engine = new PlotEngine(backend, 1920, 1080) { WaitsForIndexes = true };
            engine.SetPlot(spec);
            engine.RenderFrame();
            engine.RenderFrame();
            var hits = new SeriesHit[8];
            var random = new Random(504);
            var area = engine.Plan!.Panels[0].Frames.X;
            var (left, width) = (area.Offset, area.Size);
            var (top, height) = (engine.Plan!.Panels[0].Frames.Y.Offset, engine.Plan!.Panels[0].Frames.Y.Size);
            foreach (var mode in new[] { HitMode.X, HitMode.XY })
            {
                var times = new double[places];
                var found = 0;
                var mark = MachineLoad.Now();
                for (var p = -50; p < places; p++)
                {
                    var at = new Vector2((float)(left + (random.NextDouble() * width)), (float)(top + (random.NextDouble() * height)));
                    var start = Stopwatch.GetTimestamp();
                    var count = engine.HitTest(at, 8, mode, hits);
                    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (p >= 0)
                    {
                        (times[p], found) = (ms, found + Math.Min(count, 1));
                    }
                }

                var (others, own) = MachineLoad.CoresSince(mark);
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"hit rows={rows} categories={categories} panel={width}x{height} mode={mode} places={places}: p50={PointsScene.Percentile(times, 0.5) * 1e3:F1} p99={PointsScene.Percentile(times, 0.99) * 1e3:F1} max={times.Max() * 1e3:F1} µs; answered {found}; cores own={own:F1} others={others:F1}"
                    )
                );
            }
        }

        return 0;
    }

    // The rows' numbers spread over the categories by a multiplicative hash, as row G7b's scene, and y a sine of the number
    // with seeded noise, in a native float column.
    private static (CategoricalColumn X, Column<float> Y, int[] Codes) Data(long rows, int categories)
    {
        var names = Enumerable.Range(0, categories).Select(i => (string?)i.ToString("D8", CultureInfo.InvariantCulture)).ToArray();
        var codes = new int[rows];
        Parallel.For(0, (int)((rows + Column.ChunkLength - 1) / Column.ChunkLength), chunk =>
        {
            var end = Math.Min(rows, (long)(chunk + 1) * Column.ChunkLength);
            for (var i = (long)chunk * Column.ChunkLength; i < end; i++)
            {
                codes[i] = (int)(((ulong)i * 2654435761UL) % (ulong)categories);
            }
        });
        var x = Column.Categorical(names).WithCodes(codes);
        var y = Column.CreateNative<float>(rows, (start, values) =>
        {
            var random = new Random((int)(start >> Column.ChunkShift));
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = (float)((5 * Math.Sin(codes[start + i] * 0.01)) + (random.NextDouble() * 4) - 2);
            }
        });
        return (x, y, codes);
    }

    private static double FreeMemory()
    {
        var info = GC.GetGCMemoryInfo();
        return info.TotalAvailableMemoryBytes - info.MemoryLoadBytes;
    }
}
