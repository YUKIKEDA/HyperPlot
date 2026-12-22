using System.Diagnostics;
using System.Runtime.InteropServices;
using HyperPlot.E2E;
using HyperPlot.Rendering;

namespace HyperPlot.DataPath;

/// <summary>
/// The octree scene of design §9 (row K2): the build over three float columns in arrays, timed as a whole and by stage; the
/// choice of nodes over an orbit; and the point at a pixel. Each figure is one line of <c>key=value</c> pairs, with the cores
/// that other processes used meanwhile.
/// </summary>
internal static partial class OctreeScenes
{
    private const int Width = 1920;
    private const int Height = 1080;
    private const int Builds = 3;
    private const int Frames = 20;
    private const int CursorsPerFrame = 50;
    private const int Repeats = 9;
    private const int BlockLength = 1 << 16;
    private const double Reach = 4;

    // The queries run on this logical processor alone, as in the spike of Issue #477.
    private const int Processor = 2;

    /// <summary>Builds the octree <see cref="Builds"/> times in a row, and asks the last one.</summary>
    internal static void Run(Options options)
    {
        using var ownPool = options.Workers > 0 ? new PlotWorkerPool(options.Workers) : null;
        var pool = ownPool ?? PlotWorkerPool.Shared;
        var values = Make(options);
        var input = new OctreeInput
        {
            X = Column.Wrap(values[0]),
            Y = Column.Wrap(values[1]),
            Z = Column.Wrap(values[2]),
            Rows = RowRange.All,
        };
        var tuning = OctreeTuning.Default;
        tuning = tuning with { BucketTarget = options.BucketTarget > 0 ? options.BucketTarget : tuning.BucketTarget };
        using var process = Process.GetCurrentProcess();
        for (var run = 1; run <= Builds; run++)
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
            if (run == Builds)
            {
                using var pinned = new Pinned(Processor);
                Choose(options, run, snapshot);
                Find(options, run, snapshot, values, Projection3D.Perspective(Math.PI / 4), "perspective");
                Find(options, run, snapshot, values, Projection3D.Orthographic, "orthographic");
            }

            snapshot.Release();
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
    private static void Find(Options options, int run, OctreeSnapshot snapshot, float[][] values, Projection3D projection, string name)
    {
        var random = new Random(unchecked((int)options.Seed));
        var search = new OctreeSearch();
        var all = new List<double>();
        var whole = MachineLoad.Now();
        foreach (var target in (string[])["place", "point"])
        {
            var (first, second) = (new List<double>(), new List<double>());
            var (tested, nodes, hits) = (new List<double>(), new List<double>(), 0);
            var load = MachineLoad.Now();
            for (var frame = 0; frame < Frames; frame++)
            {
                var view = ViewOf(frame, projection);
                for (var cursor = 0; cursor < CursorsPerFrame / 2; cursor++)
                {
                    var row = random.Next(values[0].Length);
                    var place =
                        target == "place"
                            ? new Double3(random.NextDouble() * 2, random.NextDouble() * 2, random.NextDouble() * 2)
                            : new Double3(values[0][row] + 1.0, values[1][row] + 1.0, values[2][row] + 1.0);
                    var pixel = view.Transform.Project(place);
                    var began = Stopwatch.GetTimestamp();
                    _ = search.Find(snapshot, view, pixel.X, pixel.Y, Reach);
                    var middle = Stopwatch.GetTimestamp();
                    var hit = search.Find(snapshot, view, pixel.X, pixel.Y, Reach);
                    second.Add(Stopwatch.GetElapsedTime(middle).TotalMilliseconds);
                    first.Add(Stopwatch.GetElapsedTime(began, middle).TotalMilliseconds);
                    tested.Add(search.TestedCount);
                    nodes.Add(search.NodeCount);
                    hits += hit is null ? 0 : 1;
                }
            }

            foreach (var (times, turn) in ((List<double>, string)[])[(first, "first"), (second, "second")])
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
                    ("tested_p50", At(tested, 0.5)),
                    ("tested_p99", At(tested, 0.99)),
                    ("nodes_p50", At(nodes, 0.5)),
                    ("nodes_p99", At(nodes, 0.99))
                );
            }

            all.AddRange(first);
        }

        // Requirement P-16 is on the 1,000 queries together, each asked for the first time.
        Report(options, run, all, whole, ("find", name), ("target", "all"), ("turn", "first"), ("queries", all.Count));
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

    // Uniform in [−1, 1]³, or normal around its center with a deviation of 0.2 on each axis, held to the same cube.
    private static float[][] Make(Options options)
    {
        var count = checked((int)options.Points);
        float[][] values = [new float[count], new float[count], new float[count]];
        var isClustered = options.Distribution switch
        {
            "uniform" => false,
            "clustered" => true,
            _ => throw new ArgumentException($"Unknown points '{options.Distribution}': name uniform or clustered."),
        };
        Parallel.For(0, (count + BlockLength - 1) / BlockLength, block =>
        {
            var random = new Random(unchecked((int)options.Seed + (block * 7919)));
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
        return values;
    }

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
