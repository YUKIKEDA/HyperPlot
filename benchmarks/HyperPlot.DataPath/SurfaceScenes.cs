using System.Diagnostics;
using HyperPlot.E2E;

namespace HyperPlot.DataPath;

/// <summary>
/// The surface scene of design §9 (row K4): the build of the levels of 10,001 × 10,001 heights (1e8 cells) in memory, their
/// bytes, and the choice of the tiles over an orbit of 600 frames. Each figure is one line of <c>key=value</c> pairs.
/// </summary>
internal static class SurfaceScenes
{
    private const int Side = 10_001;
    private const int Builds = 4;
    private const int Frames = 600;
    private const int WarmFrames = 120;
    private const int Width = 1920;
    private const int Height = 1080;
    private const int Spikes = 1000;
    private const double Noise = 0.02;

    // Three quarters of the places of a 256 MiB pool of 260 × 260 slices, the budget of the spike (Issue #489).
    private const int SpikeBudget = 11_904;

    /// <summary>Builds the levels <see cref="Builds"/> times and turns the camera around the last ones.</summary>
    internal static void Run(Options options)
    {
        var parts = options.Distribution.Split('-');
        if (parts[0] is not ("smooth" or "noisy" or "spiky") || parts.Length > 2 || (parts.Length == 2 && parts[1] != "uneven"))
        {
            throw new ArgumentException($"Unknown surface '{options.Distribution}': smooth, noisy, or spiky, with -uneven or without.");
        }

        using var ownPool = options.Workers > 0 ? new PlotWorkerPool(options.Workers) : null;
        var pool = ownPool ?? PlotWorkerPool.Shared;
        using var heights = Make(parts[0]);
        using var positions = Column.Wrap(Positions(options.Seed));
        var axis = parts.Length == 2 ? new SurfaceAxis(positions, 0, null) : new SurfaceAxis(Column.Uniform(-1, 2.0 / (Side - 1), Side), 0, null);
        SurfaceLevels? levels = null;
        for (var run = 1; run <= Builds; run++)
        {
            levels?.Dispose();
            var mark = Start();
            var began = Stopwatch.GetTimestamp();
            levels = SurfaceLevels.Of(heights, Side);
            levels.Update(pool, new SurfaceSpace(axis, axis, 0, null), wait: true);
            var seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
            began = Stopwatch.GetTimestamp();
            levels.Update(pool, new SurfaceSpace(axis, axis, 0, null), wait: true);
            var again = Stopwatch.GetElapsedTime(began).TotalSeconds;
            var bytes = (long)Side * Side * sizeof(float);
            Scenes.Report(
                options,
                run,
                [
                    ("surface", options.Distribution),
                    ("cells", (long)(Side - 1) * (Side - 1)),
                    ("workers", pool.ThreadCount),
                    ("build_seconds", seconds),
                    ("measure_seconds", again),
                    ("source_bytes", bytes),
                    ("level_bytes", levels.LevelBytes),
                    ("bytes", levels.Bytes),
                    ("share", (double)levels.Bytes / bytes),
                    ("others_cores", Others(mark)),
                ]
            );
        }

        using (levels)
        {
            Orbit(options, levels!, "still", null);
            Orbit(options, levels!, "budget", SpikeBudget);
        }
    }

    private static void Orbit(Options options, SurfaceLevels levels, string name, int? budget)
    {
        var choice = new SurfaceChoice();
        var milliseconds = new double[Frames];
        var tiles = new double[Frames];
        var (neighbors, error, reached) = (0, 0.0, 0);
        var (across, z) = (new ScaleRange(0, -1, 1), new ScaleRange(0, -1.1, 2.1));
        var mark = Start();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var frame = -WarmFrames; frame < Frames; frame++)
        {
            before = frame == 0 ? GC.GetAllocatedBytesForCurrentThread() : before;
            var camera = new Camera3D(frame * Math.Tau / Frames, Math.PI / 6, Projection3D.Perspective(Math.PI / 4));
            var transform = BoxTransform3D.Create(
                camera,
                BoxExtent3D.Cube,
                new(across, false),
                new(across, false),
                new(z, false),
                0,
                0,
                Width,
                Height
            );
            var began = Stopwatch.GetTimestamp();
            choice.Choose(levels, transform, across, across, z, 1, budget);
            if (frame >= 0)
            {
                milliseconds[frame] = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                tiles[frame] = choice.Tiles.Length;
                neighbors = Math.Max(neighbors, choice.NeighborSplits);
                error = Math.Max(error, choice.GreatestError);
                reached += choice.ReachedBudget ? 1 : 0;
            }
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Sort(milliseconds);
        Array.Sort(tiles);
        Scenes.Report(
            options,
            1,
            [
                ("surface", options.Distribution),
                ("orbit", name),
                ("budget", (object?)budget ?? "none"),
                ("ms_p50", milliseconds[Frames / 2]),
                ("ms_p95", milliseconds[Frames * 95 / 100]),
                ("ms_max", milliseconds[^1]),
                ("tiles_p50", tiles[Frames / 2]),
                ("tiles_max", tiles[^1]),
                ("neighbor_splits_max", neighbors),
                ("greatest_error_px", error),
                ("frames_at_budget", reached),
                ("allocated_bytes", allocated),
                ("others_cores", Others(mark)),
            ]
        );
    }

    // The heights of the spike of Issue #489: low waves, with white noise at every vertex or single vertices raised by 1.
    private static Column<float> Make(string kind)
    {
        var column = Column.CreateNative<float>((long)Side * Side, (first, chunk) =>
        {
            for (var i = 0; i < chunk.Length; i++)
            {
                var (row, column) = Math.DivRem(first + i, Side);
                var (x, y) = (-1 + (2.0 * column / (Side - 1)), -1 + (2.0 * row / (Side - 1)));
                var z = (0.5 * Math.Sin(2.5 * Math.PI * x) * Math.Cos(1.5 * Math.PI * y)) + (0.3 * Math.Sin((4 * x) + (3 * y))) + (0.2 * x * y);
                z += kind == "noisy" ? Noise * ((2 * Unit((ulong)(first + i))) - 1) : 0;
                chunk[i] = (float)z;
            }

            for (var spike = 0; kind == "spiky" && spike < Spikes; spike++)
            {
                var at = (long)(Unit((ulong)spike) * Side * Side);
                if (at >= first && at < first + chunk.Length)
                {
                    chunk[(int)(at - first)] += 1;
                }
            }
        });
        return column;
    }

    // Steps that swell and shrink three times over the axis, with seeded steps up to 3 times apart side by side.
    private static double[] Positions(ulong seed)
    {
        var positions = new double[Side];
        for (var i = 1; i < Side; i++)
        {
            positions[i] = positions[i - 1] + (Math.Exp(1.5 * Math.Sin(6 * Math.PI * i / Side)) * (0.5 + Unit(seed + (ulong)i)));
        }

        var whole = positions[^1];
        return Array.ConvertAll(positions, p => -1 + (2 * p / whole));
    }

    // SplitMix64, in [0, 1).
    private static double Unit(ulong key)
    {
        var z = key + 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return ((z ^ (z >> 31)) >> 11) * (1.0 / (1UL << 53));
    }

    private static MachineLoad.Mark Start() => MachineLoad.Now();

    private static double Others(MachineLoad.Mark mark) => MachineLoad.CoresSince(mark).Others;
}
