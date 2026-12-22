using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using HyperPlot.E2E;

namespace HyperPlot.DataPath;

/// <summary>
/// Spike #517 (row R3d2), throwaway: the ways to put a 4-byte encoding column into the Morton order of a spatial tile index.
/// (a) the write stage of the index writes it beside x and y; (b) a pass after the index is full reads the column at the
/// copy's original rows, on 8 threads; (c) no copy: a page of 65,536 points gathers its values when it is read. Then the
/// tiles of the sums of the bins over the index's density tiles, and the exactness of the packed color index.
/// </summary>
internal static unsafe class EncodeScene
{
    private const int Threads = 8;
    private const int Unit = 1 << 16;
    private const int Pages = 400;

    /// <summary>Runs the rounds: in memory with "--file -", or over mapped files.</summary>
    internal static void Run(Options options)
    {
        var n = options.Points;
        var mapped = options.File != "-";
        var prefix = mapped ? options.File : Path.Combine(options.Temp ?? Path.GetTempPath(), $"s517-{Environment.ProcessId}");
        var (xPath, yPath) = PointFiles.Paths(prefix);
        var vPath = prefix + ".v";
        var began = Stopwatch.GetTimestamp();
        PointFiles.Write(prefix, n, options.Seed, options.Distribution);
        Column<float> x, y, v;
        try
        {
            if (mapped)
            {
                WriteValues(vPath, n);
                (x, y, v) = (Column.MapFile<float>(xPath), Column.MapFile<float>(yPath), Column.MapFile<float>(vPath));
            }
            else
            {
                var (xs, ys, vs) = (ReadAll(xPath, n), ReadAll(yPath, n), new float[n]);
                Parallel.For(0, (int)((n + Unit - 1) / Unit), u =>
                {
                    for (var i = (long)u * Unit; i < Math.Min(n, ((long)u + 1) * Unit); i++)
                    {
                        vs[i] = (float)((0.7 * (0.5 + (0.5 * Math.Sin(xs[i] / 2e5)))) + (0.3 * Hash(i)));
                    }
                });
                (x, y, v) = (Column.Wrap(xs), Column.Wrap(ys), Column.Wrap(vs));
            }

            Console.WriteLine(Line($"data n={n} {options.Distribution} mapped={mapped} made in {Stopwatch.GetElapsedTime(began).TotalSeconds:F1} s"));
            using (x)
            using (y)
            using (v)
            using (var pool = new PlotWorkerPool(Threads))
            {
                for (var round = 1; round <= options.Rounds; round++)
                {
                    // The order of the two builds is turned each round.
                    var first = round % 2 == 1;
                    Build(pool, x, y, v, options, round, together: !first, mapped);
                    Build(pool, x, y, v, options, round, together: first, mapped);
                }
            }
        }
        finally
        {
            File.Delete(xPath);
            File.Delete(yPath);
            File.Delete(vPath);
        }
    }

    private static void Build(PlotWorkerPool pool, Column<float> x, Column<float> y, Column<float> v, Options options, int round, bool together, bool mapped)
    {
        var n = x.Length;
        var recorder = new SpatialScenes.JobRecorder();
        var tuning = SpatialIndexTuning.Default with { JobEnded = recorder.Add };
        tuning = options.DensitySplit > 0 ? tuning with { DensitySplit = options.DensitySplit } : tuning;
        var copies = new SpatialScenes.Copies();
        EncodingSpike.Values = together ? v : null;
        EncodingSpike.Made = null;
        var load = MachineLoad.Now();
        recorder.Start = Stopwatch.GetTimestamp();
        var index = pool.BuildSpatialIndex(x, y, new SpatialIndexInput { Rows = RowRange.All, TempFolder = options.Temp }, tuning, copies);
        try
        {
            index.Completion.Wait();
            var (others, own) = MachineLoad.CoresSince(load);
            EncodingSpike.Values = null;
            Console.WriteLine(
                Line($"round={round} build form={(together ? "a-together" : "plain")} others={others:F1} own={own:F1} ")
                    + string.Join(' ', recorder.Stages().Select(s => Line($"{s.Key}={s.Value:F3}")))
            );
            var snapshot = index.Acquire();
            try
            {
                var copy = snapshot.SpikeCopy!;
                if (together)
                {
                    Check(copy, v, EncodingSpike.Made!, snapshot.PointCount, "a");
                    return;
                }

                var began = Stopwatch.GetTimestamp();
                var made = copies.Allocate(n, [], mapped, options.Temp);
                var allocated = Stopwatch.GetElapsedTime(began).TotalSeconds;
                try
                {
                    // Fresh: the target's pages are touched for the first time. Again: only the values changed.
                    foreach (var (name, prefetch) in ((string, bool)[])[("fresh", false), ("again", false), ("again-prefetch", true), ("again", false), ("again-prefetch", true)])
                    {
                        load = MachineLoad.Now();
                        var seconds = Gather(copy, v, made, snapshot.PointCount, prefetch);
                        (others, own) = MachineLoad.CoresSince(load);
                        Console.WriteLine(Line($"round={round} gather form=b-{name} seconds={seconds:F3} allocate_s={allocated:F3} others={others:F1} own={own:F1}"));
                    }

                    if (round == 1)
                    {
                        Check(copy, v, made, snapshot.PointCount, "b");
                    }

                    PageTimes(snapshot, copy, v, made, round);
                    Sums(snapshot, made, options, round);
                }
                finally
                {
                    made.Dispose();
                }
            }
            finally
            {
                snapshot.Release();
            }
        }
        finally
        {
            index.Dispose();
            EncodingSpike.Made?.Dispose();
            EncodingSpike.Made = null;
            copies.WaitClosed();
        }
    }

    // Reads the column at the original rows of every place of the copy, 65,536 places a unit, on 8 threads of its own.
    private static double Gather(SpatialCopy copy, Column<float> v, SpatialCopy made, long points, bool prefetch)
    {
        // Contiguous: an array on the pinned handle, or a mapped view.
        fixed (float* source = v.GetChunk(0))
        {
            var values = source;
            long next = 0;
            var units = (points + Unit - 1) / Unit;
            var began = Stopwatch.GetTimestamp();
            var threads = new Thread[Threads];
            for (var t = 0; t < Threads; t++)
            {
                threads[t] = new Thread(() =>
                {
                    long unit;
                    while ((unit = Interlocked.Increment(ref next) - 1) < units)
                    {
                        var first = unit * Unit;
                        var count = (int)Math.Min(Unit, points - first);
                        GatherUnit(values, copy.GetRegion<uint>(2).Read(first, count), made.GetRegion<float>(0).Write(first, count), prefetch);
                    }
                });
                threads[t].Start();
            }

            foreach (var thread in threads)
            {
                thread.Join();
            }

            return Stopwatch.GetElapsedTime(began).TotalSeconds;
        }
    }

    private static void GatherUnit(float* values, ReadOnlySpan<uint> rows, Span<float> target, bool prefetch)
    {
        target = target[..rows.Length];
        if (!prefetch)
        {
            for (var i = 0; i < rows.Length; i++)
            {
                target[i] = values[rows[i]];
            }

            return;
        }

        const int Ahead = 32;
        for (var i = 0; i < rows.Length; i++)
        {
            if (i + Ahead < rows.Length)
            {
                Sse.Prefetch0(values + rows[i + Ahead]);
            }

            target[i] = values[rows[i]];
        }
    }

    private static void Check(SpatialCopy copy, Column<float> v, SpatialCopy made, long points, string form)
    {
        long wrong = 0;
        Parallel.For(0, (int)((points + Unit - 1) / Unit), u =>
        {
            var first = (long)u * Unit;
            var count = (int)Math.Min(Unit, points - first);
            var rows = copy.GetRegion<uint>(2).Read(first, count);
            var values = made.GetRegion<float>(0).Read(first, count);
            long bad = 0;
            for (var i = 0; i < count; i++)
            {
                bad += v.GetValue(rows[i]) == values[i] ? 0 : 1;
            }

            Interlocked.Add(ref wrong, bad);
        });
        Console.WriteLine(Line($"check form={form} points={points} wrong={wrong}"));
    }

    // Form (c): a page's 65,536 values gathered on one thread when the page is read, against the read of the reordered copy
    // and the read of the page's points.
    private static void PageTimes(SpatialSnapshot snapshot, SpatialCopy copy, Column<float> v, SpatialCopy made, int round)
    {
        var count = (int)(snapshot.PointCount / Unit);
        var (direct, stored, block) = (new double[Pages], new double[Pages], new double[Pages]);
        var target = new float[Unit];
        var points = new ResidentPoint[Unit];
        var random = new Random(round);
        var sum = 0f;
        fixed (float* source = v.GetChunk(0))
        {
            for (var p = 0; p < Pages; p++)
            {
                var first = (long)random.Next(count) * Unit;
                var began = Stopwatch.GetTimestamp();
                snapshot.ReadBlock(first, points);
                block[p] = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                began = Stopwatch.GetTimestamp();
                GatherUnit(source, copy.GetRegion<uint>(2).Read(first, Unit), target, prefetch: true);
                direct[p] = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                sum += target[p];
                began = Stopwatch.GetTimestamp();
                made.GetRegion<float>(0).Read(first, Unit).CopyTo(target);
                stored[p] = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                sum += target[p];
            }
        }

        Console.WriteLine(Line($"round={round} page points_ms {P(block)} direct_ms {P(direct)} stored_ms {P(stored)} check={sum:F0}"));
    }

    // The tiles of the sums (float a bin) over the index's density tiles: the points under a tile's quadrant with no tile of
    // its own are read from the copy and the reordered values, a quadrant with a tile is the 2 × 2 sums of it.
    private static void Sums(SpatialSnapshot snapshot, SpatialCopy made, Options options, int round)
    {
        var tiles = snapshot.Tiles!;
        var rows = snapshot.Rows.ToArray();
        var of = new int[rows.Length];
        Array.Fill(of, -1);
        var list = new List<int>();
        for (var r = 0; r < rows.Length; r++)
        {
            if (rows[r].FirstChild >= 0 && tiles.TryGetTile(rows[r].Code, rows[r].Level, out _))
            {
                of[r] = list.Count;
                list.Add(r);
            }
        }

        var sums = new nint[list.Count];
        var load = MachineLoad.Now();
        var began = Stopwatch.GetTimestamp();
        long read = 0;
        foreach (var level in list.GroupBy(r => rows[r].Level).OrderByDescending(g => g.Key))
        {
            var here = level.ToArray();
            var next = 0;
            var threads = Enumerable
                .Range(0, Threads)
                .Select(_ => new Thread(() =>
                {
                    var (work, codes) = (new double[DensityTiles.BinCount], new ulong[1 << 14]);
                    int at;
                    while ((at = Interlocked.Increment(ref next) - 1) < here.Length)
                    {
                        SumTile(here[at], work, codes);
                    }
                }))
                .ToArray();
            Array.ForEach(threads, t => t.Start());
            Array.ForEach(threads, t => t.Join());
        }

        var seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
        var (others, _) = MachineLoad.CoresSince(load);
        var total = 0.0;
        if (list.Count > 0)
        {
            var root = new ReadOnlySpan<float>((void*)sums[of[0]], DensityTiles.BinCount);
            foreach (var bin in root)
            {
                total += bin;
            }
        }

        var source = 8.0 * snapshot.PointCount;
        var bins = (double)list.Count * DensityTiles.BinCount;
        Console.WriteLine(
            Line(
                $"round={round} sums tiles={list.Count} split={(options.DensitySplit > 0 ? options.DensitySplit : 262144)} seconds={seconds:F3} others={others:F1} points_read={read} mean={total / snapshot.PointCount:F5} table%={3200.0 * rows.Length / source:F2} counts%={100 * tiles.ByteCount / source:F2} f32%={400 * bins / source:F2} u16%={200 * bins / source:F2} f32half%={100 * bins / source:F2}"
            )
        );
        foreach (var block in sums)
        {
            NativeMemory.AlignedFree((void*)block);
        }

        void SumTile(int row, double[] work, ulong[] codes)
        {
            var cell = rows[row];
            var shift = 2 * (32 - (cell.Level + DensityTiles.BinLevels));
            Array.Clear(work);
            for (var q = 0; q < 4; q++)
            {
                var child = rows[cell.FirstChild + q];
                if (of[cell.FirstChild + q] is var below and >= 0)
                {
                    var packed = new ReadOnlySpan<float>((void*)sums[below], DensityTiles.BinCount);
                    var corner = ((q >> 1) * 128 * 256) + ((q & 1) * 128);
                    for (var i = 0; i < DensityTiles.BinCount; i++)
                    {
                        work[corner + ((i >> 9) * 256) + ((i & 255) >> 1)] += packed[i];
                    }

                    continue;
                }

                for (var first = child.First; first < child.First + child.Count; first += codes.Length)
                {
                    var count = (int)Math.Min(codes.Length, child.First + child.Count - first);
                    snapshot.ReadCodes(first, codes.AsSpan(0, count));
                    var values = made.GetRegion<float>(0).Read(first, count);
                    for (var i = 0; i < count; i++)
                    {
                        var bin = (codes[i] >> shift) & 0xFFFF;
                        work[(SpatialCode.Axis2(bin, 1) << 8) | SpatialCode.Axis2(bin, 0)] += values[i];
                    }

                    Interlocked.Add(ref read, count);
                }
            }

            var block = (float*)NativeMemory.AlignedAlloc(DensityTiles.BinCount * sizeof(float), 64);
            for (var i = 0; i < work.Length; i++)
            {
                block[i] = (float)work[i];
            }

            sums[of[row]] = (nint)block;
        }
    }

    /// <summary>
    /// The exactness of the packed color (Issue #499 Decision 21): the CPU's index, ⌊t · 256⌋ of ColorMap.Map with t or 1 − t,
    /// against what each packing gives, over t at k / 256 and up to 3 steps of the double to each side, over the positions of
    /// whole values in whole domains, and over seeded values.
    /// </summary>
    internal static void Exactness()
    {
        static int Cpu(double t) => t < 0 ? 0 : t * 256 >= 256 ? 255 : (int)(t * 256);
        static double Clamp(double t) => Math.Clamp(t, 0, 1);
        (string Name, Func<double, bool, int> Index)[] forms =
        [
            // Rounded to 16 bits and scaled in float, as a shader does with a UNORM value.
            ("round16-unorm", (t, r) => { var u = (float)Math.Round(Clamp(t) * 65535) / 65535f; u = r ? 1 - u : u; return Math.Min(255, (int)(u * 256f)); }),
            // Cut to 16 bits, the index its upper byte; reversed by the complement.
            ("floor16", (t, r) => { var q = (int)Math.Min(65535, Math.Floor(Clamp(t) * 65536)); return r ? 255 - (q >> 8) : q >> 8; }),
            // Cut to 8 bits, the index itself; reversed by the table turned round.
            ("index8", (t, r) => { var i = Cpu(t); return r ? 255 - i : i; }),
            // The index and one bit: whether the CPU's reversed index is one more than the turned table's.
            ("index8+bit", (t, r) => { var i = Cpu(t); var bit = Cpu(1 - t) != 255 - i ? 1 : 0; return r ? 255 - i + bit : i; }),
            // A float of 32 bits, as if the 4 bytes held nothing else.
            ("float32", (t, r) => { var u = (float)t; u = r ? 1 - u : u; return u < 0 ? 0 : Math.Min(255, (int)(u * 256f)); }),
        ];
        var sets = new (string Name, List<double> Values)[]
        {
            ("k/256 and 3 steps each side", []),
            ("whole v over domain 0..256", []),
            ("whole v over domains 1..1000", []),
            ("v = 0.00..100.00 by 0.01 over 0..100", []),
            ("random double t in -0.1..1.1", []),
        };
        for (var k = 0; k <= 256; k++)
        {
            var (up, down) = (k / 256.0, k / 256.0);
            sets[0].Values.Add(up);
            for (var s = 0; s < 3; s++)
            {
                sets[0].Values.AddRange([up = Math.BitIncrement(up), down = Math.BitDecrement(down)]);
            }

            sets[1].Values.Add(k / 256.0);
        }

        for (var d = 1; d <= 1000; d++)
        {
            for (var i = 0; i <= d; i++)
            {
                sets[2].Values.Add((double)i / d);
            }
        }

        for (var i = 0; i <= 10_000; i++)
        {
            sets[3].Values.Add(i / 100.0 / 100.0);
        }

        var random = new Random(1);
        for (var i = 0; i < 10_000_000; i++)
        {
            sets[4].Values.Add((random.NextDouble() * 1.2) - 0.1);
        }

        foreach (var (name, values) in sets)
        {
            foreach (var form in forms)
            {
                var (wrong, wrongReversed, most) = (0, 0, 0);
                foreach (var t in values)
                {
                    var (a, b) = (Math.Abs(form.Index(t, false) - Cpu(t)), Math.Abs(form.Index(t, true) - Cpu(1 - t)));
                    (wrong, wrongReversed, most) = (wrong + (a > 0 ? 1 : 0), wrongReversed + (b > 0 ? 1 : 0), Math.Max(most, Math.Max(a, b)));
                }

                Console.WriteLine(Line($"exact set=\"{name}\" n={values.Count} form={form.Name} wrong={wrong} wrong_reverse={wrongReversed} most={most}"));
            }
        }

        // The diameter's error of 8 and 16 bits (code 0 is "not drawn"), linear in the diameter and in the area, 2 to 12 DIP and 1 to 100.
        foreach (var (min, max) in ((double, double)[])[(2, 12), (1, 100)])
        {
            foreach (var top in (int[])[255, 65535])
            {
                var (linear, area) = (0.0, 0.0);
                for (var i = 0; i <= 1_000_000; i++)
                {
                    var t = i / 1e6;
                    var d = Math.Sqrt((min * min) + (t * ((max * max) - (min * min))));
                    var code = 1 + Math.Round((d - min) / (max - min) * (top - 1));
                    linear = Math.Max(linear, Math.Abs(min + ((code - 1) / (top - 1) * (max - min)) - d));
                    code = 1 + Math.Round(t * (top - 1));
                    area = Math.Max(area, Math.Abs(Math.Sqrt((min * min) + ((code - 1) / (top - 1) * ((max * max) - (min * min)))) - d));
                }

                Console.WriteLine(Line($"size range={min}..{max} codes={top} largest_error linear_diameter={linear:F5} linear_area={area:F5} DIP"));
            }
        }
    }

    private static string P(double[] values)
    {
        Array.Sort(values);
        return Line($"p50={values[values.Length / 2]:F3} p95={values[values.Length * 95 / 100]:F3} max={values[^1]:F3}");
    }

    private static double Hash(long i)
    {
        var z = ((ulong)i + 1) * 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return ((z ^ (z >> 31)) >> 11) * (1.0 / (1UL << 53));
    }

    private static float[] ReadAll(string path, long n)
    {
        var values = new float[n];
        using var stream = File.OpenRead(path);
        var bytes = 1 << 28;
        for (long at = 0; at < n; at += bytes / 4)
        {
            stream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan((int)at, (int)Math.Min(bytes / 4, n - at))));
        }

        return values;
    }

    // Unbuffered, as PointFiles writes, so that the file is not in the page cache after it.
    private static void WriteValues(string path, long n)
    {
        const int Batch = 1 << 24;
        var block = (float*)NativeMemory.AlignedAlloc(Batch * sizeof(float), 4096);
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Create, FileAccess.Write, FileShare.None, (FileOptions)0x20000000 | FileOptions.WriteThrough);
            for (long first = 0; first < n; first += Batch)
            {
                var start = first;
                Parallel.For(0, Batch / Unit, u =>
                {
                    for (var i = u * Unit; i < (u + 1) * Unit; i++)
                    {
                        block[i] = (float)Hash(start + i);
                    }
                });
                var length = (int)Math.Min(Batch * 4L, (((n - first) * 4) + 4095) & -4096);
                RandomAccess.Write(handle, new ReadOnlySpan<byte>(block, length), first * 4);
            }

            RandomAccess.SetLength(handle, n * 4);
        }
        finally
        {
            NativeMemory.AlignedFree(block);
        }
    }

    private static string Line(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
