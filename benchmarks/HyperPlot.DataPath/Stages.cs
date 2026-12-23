using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace HyperPlot.DataPath;

/// <summary>When each stage of the build of an index ended, from the last of its jobs, and how long its jobs took together.</summary>
/// <typeparam name="TJob">The jobs of the build, numbered from 0 in the order of the stages.</typeparam>
internal sealed class Stages<TJob>
    where TJob : struct, Enum
{
    private readonly long[] _ends = new long[Enum.GetValues<TJob>().Length];
    private readonly long[] _ticks = new long[Enum.GetValues<TJob>().Length];

    /// <summary>Gets or sets the stamp of the start of the build.</summary>
    public long Start { get; set; }

    /// <summary>Adds a job that ended now.</summary>
    /// <param name="job">The job.</param>
    /// <param name="ticks">How long it took.</param>
    public void Add(TJob job, long ticks)
    {
        var now = Stopwatch.GetTimestamp();
        var stage = Unsafe.BitCast<TJob, int>(job);
        Interlocked.Add(ref _ticks[stage], ticks);
        var seen = Volatile.Read(ref _ends[stage]);
        while (now > seen)
        {
            seen = Interlocked.CompareExchange(ref _ends[stage], now, seen);
        }
    }

    /// <summary>Returns the time of each stage in ms, from the end of the one before it, and the sum of its jobs' times. A stage that did not run has none.</summary>
    /// <returns>Two figures a stage.</returns>
    public IEnumerable<(string Key, object Value)> Lines()
    {
        var last = Start;
        foreach (var job in Enum.GetValues<TJob>())
        {
            var end = _ends[Unsafe.BitCast<TJob, int>(job)];
            if (end == 0)
            {
                continue;
            }

            var name = job.ToString().ToLowerInvariant();
            yield return ($"{name}_ms", Stopwatch.GetElapsedTime(last, end).TotalMilliseconds);
            yield return ($"{name}_busy_ms", Stopwatch.GetElapsedTime(0, _ticks[Unsafe.BitCast<TJob, int>(job)]).TotalMilliseconds);
            last = end;
        }
    }
}
