using System.Diagnostics;

namespace HyperPlot.DataPath;

/// <summary>
/// What appending costs the thread that appends (design §3.5, Issue #835 decision 20): 16 series of <see cref="float"/> get
/// 1e7 rows a second in total, one append at its time after another, and the time spent inside the appends is compared with
/// the time that passed.
/// </summary>
internal static class AppendScene
{
    private const int SeriesCount = 16;
    private const double RowsPerSecond = 1e7;

    public static void Run(Options options)
    {
        var builder = AppendableTable.Create();
        _ = options.StoredX ? builder.Add<double>("x") : builder.AddUniform("x", 0, 1e-6);
        for (var series = 0; series < SeriesCount; series++)
        {
            builder.Add<float>($"y{series}");
        }

        using var table = builder.Build();
        var columns = Enumerable.Range(0, SeriesCount).Select(series => table.Table.Col<float>($"y{series}")).ToArray();
        var time = options.StoredX ? table.Table.Col<double>("x") : default;

        // The values are made before the run: a real source has them in memory, and making them is not the append's cost.
        var random = new Random((int)options.Seed);
        var values = new float[options.Batch + SeriesCount];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = (float)random.NextDouble();
        }

        var times = new double[options.Batch];
        var appends = options.Points / SeriesCount / options.Batch;
        var interval = Stopwatch.Frequency * (double)options.Batch * SeriesCount / RowsPerSecond;
        var spent = new long[appends];
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var began = Stopwatch.GetTimestamp();
        for (long append = 0; append < appends; append++)
        {
            for (var i = 0; i < times.Length && options.StoredX; i++)
            {
                times[i] = ((append * options.Batch) + i) * 1e-6;
            }

            // Spins to the append's time, so that the caches hold what they hold in an application that keeps up.
            var due = began + (long)(append * interval);
            while (Stopwatch.GetTimestamp() < due)
            {
                Thread.SpinWait(20);
            }

            var start = Stopwatch.GetTimestamp();
            using (var batch = table.BeginAppend(options.Batch))
            {
                if (options.StoredX)
                {
                    batch.Write(time, times);
                }

                for (var series = 0; series < SeriesCount; series++)
                {
                    batch.Write(columns[series], values.AsSpan(series, options.Batch));
                }

                batch.Commit();
            }

            spent[append] = Stopwatch.GetTimestamp() - start;
        }

        var passed = Stopwatch.GetTimestamp() - began;
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        var total = spent.Sum();
        Array.Sort(spent);
        var perMicrosecond = Stopwatch.Frequency / 1e6;
        Console.WriteLine(
            FormattableString.Invariant(
                $"append series={SeriesCount} x={(options.StoredX ? "double" : "uniform")} batch={options.Batch} appends={appends} rows_per_s={appends * options.Batch * SeriesCount / ((double)passed / Stopwatch.Frequency):F0} core_percent={100.0 * total / passed:F2} ns_per_value={1e9 * total / Stopwatch.Frequency / (appends * options.Batch * SeriesCount):F2} p50_us={spent[spent.Length / 2] / perMicrosecond:F1} p95_us={spent[(int)(spent.Length * 0.95)] / perMicrosecond:F1} max_us={spent[^1] / perMicrosecond:F1} allocated={allocated}"
            )
        );
    }
}
