using System.Diagnostics;
using System.Runtime.InteropServices;
using HyperPlot.E2E;
using HyperPlot.Rendering;

namespace HyperPlot.DataPath;

/// <summary>
/// The octree scene of design §9 (row K2): the build over three float columns, in arrays or mapped files, timed as a whole and by stage; the
/// choice of nodes over an orbit; and the point at a pixel. Each figure is one line of <c>key=value</c> pairs, with the cores
/// that other processes used meanwhile.
/// </summary>
internal static partial class OctreeScenes
{
    private const int Width = 1920;
    private const int Height = 1080;
    private const int Frames = 20;
    private const int CursorsPerFrame = 50;
    private const int Repeats = 9;
    private const int BlockLength = 1 << 16;
    private const int BlocksPerWrite = 256;
    private const double Reach = 4;

    // The queries run on this logical processor alone, as in the spike of Issue #477.
    private const int Processor = 2;

    /// <summary>Builds the octree some times in a row, and asks the last one.</summary>
    internal static void Run(Options options)
    {
        using var ownPool = options.Workers > 0 ? new PlotWorkerPool(options.Workers) : null;
        var pool = ownPool ?? PlotWorkerPool.Shared;
        var values = Read(options);
        var input = new OctreeInput
        {
            X = values[0],
            Y = values[1],
            Z = values[2],
            Rows = RowRange.All,
            TempFolder = options.Temp,
        };
        var tuning = OctreeTuning.Default;
        tuning = tuning with { BucketTarget = options.BucketTarget > 0 ? options.BucketTarget : tuning.BucketTarget };
        using var process = Process.GetCurrentProcess();
        var snapshots = new List<OctreeSnapshot>();
        for (var run = 1; run <= options.Builds; run++)
        {
            process.Refresh();
            var before = process.WorkingSet64;
            var stages = new Stages<OctreeJob>();
            var load = MachineLoad.Now();
            stages.Start = Stopwatch.GetTimestamp();
            using var index = pool.BuildOctree(input, tuning with { JobEnded = stages.Add }, SpatialCopyAllocator.Default);
            index.Completion.Wait();
            var seconds = Stopwatch.GetElapsedTime(stages.Start).TotalSeconds;
            var (others, own) = MachineLoad.CoresSince(load);

            // The peak is over the whole process so far, so the first run's figure is the one of a build alone.
            process.Refresh();
            var snapshot = index.Acquire();
            Scenes.Report(
                options,
                run,
                [
                    ("octree", options.Distribution),
                    ("points", options.Points),
                    ("workers", pool.ThreadCount),
                    ("bucket_target", tuning.BucketTarget),
                    ("seconds", seconds),
                    ("other_cores", others),
                    ("own_cores", own),
                    ("nodes", snapshot.Nodes.Length),
                    ("index_bytes", snapshot.ByteCount),
                    ("working_set_before", before),
                    ("peak_working_set", process.PeakWorkingSet64),
                    .. stages.Lines(),
                ]
            );
            snapshots.Add(snapshot);
            if (run == options.Builds)
            {
                Remember(options, run, process, snapshots);
                using var pinned = new Pinned(Processor);
                Choose(options, run, snapshot);
                Find(options, run, snapshot, values, Projection3D.Perspective(Math.PI / 4), "perspective");
                Find(options, run, snapshot, values, Projection3D.Orthographic, "orthographic");
            }

            snapshot.Release();
        }

        foreach (var column in values)
        {
            column.Dispose();
        }
    }

    /// <summary>Writes the three files of a mapped octree scene: the same points as the arrays of <c>--file -</c>.</summary>
    internal static void Write(Options options)
    {
        var isClustered = IsClustered(options);
        using var x = File.OpenHandle(options.File + ".x", FileMode.CreateNew, FileAccess.Write);
        using var y = File.OpenHandle(options.File + ".y", FileMode.CreateNew, FileAccess.Write);
        using var z = File.OpenHandle(options.File + ".z", FileMode.CreateNew, FileAccess.Write);
        const int Length = BlockLength * BlocksPerWrite;
        float[][] values = [new float[Length], new float[Length], new float[Length]];
        for (var first = 0L; first < options.Points; first += Length)
        {
            var count = (int)Math.Min(Length, options.Points - first);
            Fill(values, first, count, options.Seed, isClustered);
            RandomAccess.Write(x, MemoryMarshal.AsBytes(values[0].AsSpan(0, count)), first * sizeof(float));
            RandomAccess.Write(y, MemoryMarshal.AsBytes(values[1].AsSpan(0, count)), first * sizeof(float));
            RandomAccess.Write(z, MemoryMarshal.AsBytes(values[2].AsSpan(0, count)), first * sizeof(float));
        }
    }

    // What the builds left behind: the managed heap and the working set, before and after a collection, and the copies of
    // earlier builds that were not freed.
    private static void Remember(Options options, int run, Process process, List<OctreeSnapshot> snapshots)
    {
        foreach (var state in (string[])["left", "collected"])
        {
            if (state == "collected")
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }

            process.Refresh();
            Scenes.Report(
                options,
                run,
                [
                    ("octree", options.Distribution),
                    ("memory", state),
                    ("gc_heap", GC.GetTotalMemory(forceFullCollection: false)),
                    ("gc_committed", GC.GetGCMemoryInfo().TotalCommittedBytes),
                    ("working_set", process.WorkingSet64),
                    ("private_bytes", process.PrivateMemorySize64),
                    ("snapshots_not_freed", snapshots.Count(static snapshot => !snapshot.IsFreed)),
                    ("copy_resident", ResidentPages.ShareOf(snapshots[^1])),
                ]
            );
        }
    }

    // One turn around the box, 30° above it, with a field of view of 45°.
    private static OctreeView ViewOf(int frame, Projection3D projection)
    {
        var camera = new Camera3D(2 * Math.PI * frame / Frames, Math.PI / 6, projection);
        var range = new ScaleRange(0, -1, 1);
        var axis = new BoxTransform3D.Axis(range, false);
        return new OctreeView(BoxTransform3D.Create(camera, BoxExtent3D.Cube, axis, axis, axis, 0, 0, Width, Height), range, range, range);
    }

    private static void Choose(Options options, int run, OctreeSnapshot snapshot)
    {
        var selection = new OctreeSelection();
        foreach (var budget in (long[])[OctreeSelection.DefaultBudget, 5 * OctreeSelection.DefaultBudget])
        {
            var times = new List<double>();
            var (nodes, points) = (0L, 0L);
            var load = MachineLoad.Now();
            for (var frame = 0; frame < Frames * Repeats; frame++)
            {
                var view = ViewOf(frame % Frames, Projection3D.Perspective(Math.PI / 4));
                var began = Stopwatch.GetTimestamp();
                selection.Begin(snapshot, view);
                selection.Extend(snapshot, view, budget);
                times.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                (nodes, points) = (Math.Max(nodes, selection.Nodes.Length), Math.Max(points, selection.PointCount));
            }

            Report(options, run, times, load, ("choose_budget", budget), ("most_nodes", nodes), ("most_points", points));
        }
    }

    // The queries of the spike of Issue #477: in each frame 50 cursors, half at the pixels of random places in the box and half
    // at those of points. Each is asked twice in a row: the second time shows what the caches give.
    private static void Find(Options options, int run, OctreeSnapshot snapshot, Column<float>[] values, Projection3D projection, string name)
    {
        var random = new Random(unchecked((int)options.Seed));
        var found = 0L;
        var search = new OctreeSearch { NearestFound = () => found = Stopwatch.GetTimestamp() };
        var (all, allAgain) = (new List<double>(), new List<double>());
        var whole = MachineLoad.Now();
        foreach (var target in (string[])["place", "point"])
        {
            var (first, second, firstNearest, secondNearest) = (new List<double>(), new List<double>(), new List<double>(), new List<double>());
            var (firstLeastRow, secondLeastRow) = (new List<double>(), new List<double>());
            var (nearestTested, leastRowTested, nearestNodes, leastRowNodes) = (
                new List<double>(),
                new List<double>(),
                new List<double>(),
                new List<double>()
            );
            var hits = 0;
            var faults = ResidentPages.Faults();
            var load = MachineLoad.Now();
            for (var frame = 0; frame < Frames; frame++)
            {
                var view = ViewOf(frame, projection);
                for (var cursor = 0; cursor < CursorsPerFrame / 2; cursor++)
                {
                    var row = random.Next((int)values[0].Length);
                    var place =
                        target == "place"
                            ? new Double3(random.NextDouble() * 2, random.NextDouble() * 2, random.NextDouble() * 2)
                            : new Double3(values[0].GetValue(row) + 1.0, values[1].GetValue(row) + 1.0, values[2].GetValue(row) + 1.0);
                    var pixel = view.Transform.Project(place);
                    var began = Stopwatch.GetTimestamp();
                    _ = search.Find(snapshot, view, pixel.X, pixel.Y, Reach);
                    var middle = Stopwatch.GetTimestamp();
                    firstNearest.Add(Stopwatch.GetElapsedTime(began, found).TotalMilliseconds);
                    firstLeastRow.Add(Stopwatch.GetElapsedTime(found, middle).TotalMilliseconds);
                    var hit = search.Find(snapshot, view, pixel.X, pixel.Y, Reach);
                    var ended = Stopwatch.GetTimestamp();
                    second.Add(Stopwatch.GetElapsedTime(middle, ended).TotalMilliseconds);
                    secondNearest.Add(Stopwatch.GetElapsedTime(middle, found).TotalMilliseconds);
                    secondLeastRow.Add(Stopwatch.GetElapsedTime(found, ended).TotalMilliseconds);
                    first.Add(Stopwatch.GetElapsedTime(began, middle).TotalMilliseconds);
                    nearestTested.Add(search.TestedCounts.Nearest);
                    leastRowTested.Add(search.TestedCounts.LeastRow);
                    nearestNodes.Add(search.NodeCounts.Nearest);
                    leastRowNodes.Add(search.NodeCounts.LeastRow);
                    hits += hit is null ? 0 : 1;
                }
            }

            faults = ResidentPages.Faults() - faults;
            (List<double>, List<double>, List<double>, string)[] turns =
            [
                (first, firstNearest, firstLeastRow, "first"),
                (second, secondNearest, secondLeastRow, "second"),
            ];
            foreach (var (times, nearest, leastRow, turn) in turns)
            {
                Report(
                    options,
                    run,
                    times,
                    load,
                    ("find", name),
                    ("target", target),
                    ("turn", turn),
                    ("queries", times.Count),
                    ("hits", hits),
                    ("page_faults", faults),
                    ("nearest_nodes_p50", At(nearestNodes, 0.5)),
                    ("nearest_nodes_p99", At(nearestNodes, 0.99)),
                    ("nearest_tested_p50", At(nearestTested, 0.5)),
                    ("nearest_tested_p99", At(nearestTested, 0.99)),
                    ("nearest_p50_ms", At(nearest, 0.5)),
                    ("nearest_p99_ms", At(nearest, 0.99)),
                    ("least_row_nodes_p50", At(leastRowNodes, 0.5)),
                    ("least_row_nodes_p99", At(leastRowNodes, 0.99)),
                    ("least_row_tested_p50", At(leastRowTested, 0.5)),
                    ("least_row_tested_p99", At(leastRowTested, 0.99)),
                    ("least_row_p50_ms", At(leastRow, 0.5)),
                    ("least_row_p99_ms", At(leastRow, 0.99))
                );
            }

            all.AddRange(first);
            allAgain.AddRange(second);
        }

        // Requirement P-16 is on the 1,000 queries together, each asked for the first time.
        Report(options, run, all, whole, ("find", name), ("target", "all"), ("turn", "first"), ("queries", all.Count));
        Report(options, run, allAgain, whole, ("find", name), ("target", "all"), ("turn", "second"), ("queries", allAgain.Count));
    }

    private static void Report(Options options, int run, List<double> times, MachineLoad.Mark load, params (string Key, object Value)[] figures) =>
        Scenes.Report(
            options,
            run,
            [
                ("octree", options.Distribution),
                ("points", options.Points),
                .. figures,
                ("p50_ms", At(times, 0.5)),
                ("p99_ms", At(times, 0.99)),
                ("max_ms", At(times, 1)),
                ("other_cores", MachineLoad.CoresSince(load).Others),
            ]
        );

    private static double At(List<double> values, double share)
    {
        values.Sort(static (a, b) => a.CompareTo(b));
        return values[Math.Min(values.Count - 1, (int)(share * values.Count))];
    }

    // The columns: mapped files, or arrays with the same values.
    private static Column<float>[] Read(Options options)
    {
        if (options.File != "-")
        {
            return
            [
                Column.MapFile<float>(options.File + ".x"),
                Column.MapFile<float>(options.File + ".y"),
                Column.MapFile<float>(options.File + ".z"),
            ];
        }

        var count = checked((int)options.Points);
        float[][] values = [new float[count], new float[count], new float[count]];
        Fill(values, 0, count, options.Seed, IsClustered(options));
        return Array.ConvertAll(values, static axis => Column.Wrap(axis));
    }

    private static bool IsClustered(Options options) =>
        options.Distribution switch
        {
            "uniform" => false,
            "clustered" => true,
            _ => throw new ArgumentException($"Unknown points '{options.Distribution}': name uniform or clustered."),
        };

    // Uniform in [−1, 1]³, or normal around its center with a deviation of 0.2 on each axis, held to the same cube. The first
    // point is that of a block, and each block has a generator of its own.
    private static void Fill(float[][] values, long firstPoint, int count, ulong seed, bool isClustered) =>
        Parallel.For(0, (count + BlockLength - 1) / BlockLength, block =>
        {
            var number = (firstPoint / BlockLength) + block;
            var random = new Random(unchecked((int)seed + ((int)number * 7919)));
            var end = (int)Math.Min(count, (block + 1L) * BlockLength);
            for (var i = block * BlockLength; i < end; i++)
            {
                foreach (var axis in values)
                {
                    var value = isClustered ? 0.2 * Normal(random) : (2 * random.NextDouble()) - 1;
                    axis[i] = (float)Math.Clamp(value, -1, 1);
                }
            }
        });

    private static double Normal(Random random) => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    // Holds the thread on one logical processor.
    private sealed partial class Pinned : IDisposable
    {
        private readonly nuint _before;

        public Pinned(int processor)
        {
            Thread.BeginThreadAffinity();
            _before = OperatingSystem.IsWindows() ? SetThreadAffinityMask(GetCurrentThread(), (nuint)1 << processor) : 0;
        }

        public void Dispose()
        {
            if (_before != 0)
            {
                _ = SetThreadAffinityMask(GetCurrentThread(), _before);
            }

            Thread.EndThreadAffinity();
        }

        [LibraryImport("kernel32.dll")]
        private static partial nint GetCurrentThread();

        [LibraryImport("kernel32.dll")]
        private static partial nuint SetThreadAffinityMask(nint thread, nuint mask);
    }
}
