using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace HyperPlot.DataPath;

/// <summary>
/// The element index scene of design §9 (row R3e3): the build of the index over rectangles, bars, segments, or vertical rules
/// in arrays, timed as a whole and by stage, and the two queries on zooms of both axes and of one. Each figure is one line of
/// <c>key=value</c> pairs.
/// </summary>
internal static class ElementScenes
{
    private const int Width = 1920;
    private const int Height = 1080;
    private const int Builds = 4;
    private const int Repeats = 9;
    private const int BlockLength = 1 << 16;

    // The most elements that a layer draws one by one, LayerPlan.MaxElements.
    private const long Limit = 131_072;

    /// <summary>Builds the index <see cref="Builds"/> times in a row, the first as a warm-up of the pages, and asks the last one.</summary>
    internal static void Run(Options options)
    {
        using var ownPool = options.Workers > 0 ? new PlotWorkerPool(options.Workers) : null;
        var pool = ownPool ?? PlotWorkerPool.Shared;
        var (input, bytes) = Make(options);
        var tuning = ElementIndexTuning.Default;
        tuning = tuning with
        {
            RowsPerUnit = options.RowsPerUnit > 0 ? options.RowsPerUnit : tuning.RowsPerUnit,
            BucketTarget = options.BucketTarget > 0 ? options.BucketTarget : tuning.BucketTarget,
        };
        for (var run = 1; run <= Builds; run++)
        {
            var stages = new Stages();
            var began = Stopwatch.GetTimestamp();
            stages.Start = began;
            using var index = pool.BuildElementIndex(input, tuning with { JobEnded = stages.Add }, SpatialCopyAllocator.Default);
            index.Completion.Wait();
            var seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
            var snapshot = index.Acquire();
            var tableBytes = snapshot.Nodes.Length * (long)Unsafe.SizeOf<ElementNode>();
            Scenes.Report(
                options,
                run,
                [
                    ("elements", options.Distribution),
                    ("points", options.Points),
                    ("workers", pool.ThreadCount),
                    ("rows_per_unit", tuning.RowsPerUnit),
                    ("bucket_target", tuning.BucketTarget),
                    ("seconds", seconds),
                    ("gb_per_s", bytes / seconds / 1e9),
                    ("source_bytes", bytes),
                    ("index_bytes", snapshot.ByteCount),
                    ("table_bytes", tableBytes),
                    ("copy_bytes", snapshot.ByteCount - tableBytes),
                    ("cells", snapshot.Nodes.Length),
                    .. stages.Lines(),
                ]
            );
            if (run == Builds)
            {
                Queries(options, run, snapshot);
            }

            snapshot.Release();
        }
    }

    // Zooms at (0.37, 0.53) of the ranges, as in the spike of Issue #515. Every query is timed Repeats times, the two forms in turn.
    private static void Queries(Options options, int run, ElementSnapshot snapshot)
    {
        var ranges = new ElementRange[1 << 20];
        foreach (var axes in (string[])["both", "x", "y"])
        {
            for (var zoom = 0; zoom <= 20; zoom += 2)
            {
                var (left, right) = Ends(snapshot.XRange, 0.37, axes == "y" ? 0 : zoom);
                var (low, high) = Ends(snapshot.YRange, 0.53, axes == "x" ? 0 : zoom);
                var view = new SpatialRect(left, right, low, high);
                var (pixelWidth, pixelHeight) = ((right - left) / Width, (high - low) / Height);
                var (boundTimes, exactTimes, wholeTimes) = (new double[Repeats], new double[Repeats], new double[Repeats]);
                var (bound, exact, whole) = (default(ElementCount), default(ElementCount), default(ElementCount));
                for (var repeat = 0; repeat < Repeats; repeat++)
                {
                    var began = Stopwatch.GetTimestamp();
                    bound = snapshot.CountAtMost(view, pixelWidth, pixelHeight, long.MaxValue, ranges);
                    boundTimes[repeat] = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                    began = Stopwatch.GetTimestamp();
                    exact = snapshot.CountExact(view, Limit, ranges);
                    exactTimes[repeat] = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                    began = Stopwatch.GetTimestamp();
                    whole = snapshot.CountExact(view, long.MaxValue, default);
                    wholeTimes[repeat] = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                }

                Scenes.Report(
                    options,
                    run,
                    ("elements", options.Distribution),
                    ("points", options.Points),
                    ("axes", axes),
                    ("zoom", string.Create(CultureInfo.InvariantCulture, $"2^{zoom}")),
                    ("bound", bound.Elements),
                    ("bound_cells", bound.Cells),
                    ("bound_ranges", bound.Ranges),
                    ("bound_ms", Median(boundTimes)),
                    ("bound_max_ms", boundTimes.Max()),
                    ("count", whole.Elements),
                    ("count_tested", whole.Tested),
                    ("count_ms", Median(wholeTimes)),
                    ("limited_over", exact.IsOverLimit),
                    ("limited_tested", exact.Tested),
                    ("limited_ms", Median(exactTimes)),
                    ("limited_max_ms", exactTimes.Max())
                );
            }
        }
    }

    private static (double Low, double High) Ends(ScaleRange range, double center, int zoom)
    {
        if (zoom == 0)
        {
            return (range.Lower, range.Upper);
        }

        var width = range.Upper - range.Lower;
        var half = width / (2L << zoom);
        var middle = range.Lower + (center * width);
        return (middle - half, middle + half);
    }

    private static double Median(double[] values) => values.Order().ElementAt(values.Length / 2);

    // The seeded elements and the bytes of their columns: the shapes of the spike of Issue #515, in float columns. The x of a
    // bar is its number as an int, which a float does not hold past 2^24.
    private static (ElementIndexInput Input, long Bytes) Make(Options options)
    {
        var count = checked((int)options.Points);
        var kind = options.Distribution is "segment" or "rule" ? ElementKind.Segment : ElementKind.Rect;
        var (a, b) = (new float[count], new float[count]);
        if (options.Distribution == "bar")
        {
            var number = new int[count];
            Fill(count, options.Seed, (i, random) =>
            {
                number[i] = i;
                a[i] = (float)Math.Clamp(0.5 + (0.3 * Math.Sin(i * 31.4 / count)) + (0.3 * (random.NextDouble() - 0.5)), 0, 1);
            });
            var x = Column.Wrap(number);
            var bar = new ElementIndexInput
            {
                Kind = kind,
                X0 = ElementEdge.Of(x, -0.4),
                X1 = ElementEdge.Of(x, 0.4),
                Y0 = ElementEdge.At(0),
                Y1 = ElementEdge.Of(Column.Wrap(a)),
                Rows = RowRange.All,
            };
            return (bar, 8L * count);
        }

        var (c, d) = (new float[count], new float[count]);
        var name = options.Distribution;
        Fill(count, options.Seed, (i, random) =>
        {
            var (x, y) = (random.NextDouble(), random.NextDouble());
            var (w, h) = name switch
            {
                "rect" => (Size(random, -20, -9), Size(random, -20, -9)),
                "segment" => Turned(Size(random, -20, -6), random.NextDouble()),
                "rule" => (0, random.NextDouble() * 0.1),
                _ => throw new ArgumentException($"Unknown elements '{name}': name rect, bar, segment, or rule."),
            };
            (a[i], b[i], c[i], d[i]) = ((float)x, (float)y, (float)(x + w), (float)(y + h));
        });
        var input = new ElementIndexInput
        {
            Kind = kind,
            X0 = ElementEdge.Of(Column.Wrap(a)),
            Y0 = ElementEdge.Of(Column.Wrap(b)),
            X1 = ElementEdge.Of(Column.Wrap(c)),
            Y1 = ElementEdge.Of(Column.Wrap(d)),
            Rows = RowRange.All,
        };
        return (input, 16L * count);
    }

    // A size whose logarithm is uniform between two powers of two.
    private static double Size(Random random, int from, int to) => Math.Pow(2, from + (random.NextDouble() * (to - from)));

    private static (double X, double Y) Turned(double length, double share) =>
        (length * Math.Cos(2 * Math.PI * share), length * Math.Sin(2 * Math.PI * share));

    private static void Fill(int count, ulong seed, Action<int, Random> make) => Parallel.For(0, (count + BlockLength - 1) / BlockLength, block =>
        {
            var random = new Random(unchecked((int)seed + (block * 7919)));
            var end = (int)Math.Min(count, (block + 1L) * BlockLength);
            for (var i = block * BlockLength; i < end; i++)
            {
                make(i, random);
            }
        });

    // When each stage ended, from the last of its jobs.
    private sealed class Stages
    {
        private readonly long[] _ends = new long[Enum.GetValues<ElementJob>().Length];
        private readonly long[] _ticks = new long[Enum.GetValues<ElementJob>().Length];

        public long Start { get; set; }

        public void Add(ElementJob job, long ticks)
        {
            var now = Stopwatch.GetTimestamp();
            Interlocked.Add(ref _ticks[(int)job], ticks);
            var seen = Volatile.Read(ref _ends[(int)job]);
            while (now > seen)
            {
                seen = Interlocked.CompareExchange(ref _ends[(int)job], now, seen);
            }
        }

        // The time of each stage in ms, from the end of the one before it, and the sum of its jobs' times.
        public IEnumerable<(string Key, object Value)> Lines()
        {
            var last = Start;
            foreach (var job in Enum.GetValues<ElementJob>())
            {
                var end = _ends[(int)job];
                var name = job.ToString().ToLowerInvariant();
                yield return ($"{name}_ms", Stopwatch.GetElapsedTime(last, end).TotalMilliseconds);
                yield return ($"{name}_busy_ms", Stopwatch.GetElapsedTime(0, _ticks[(int)job]).TotalMilliseconds);
                last = end;
            }
        }
    }
}
