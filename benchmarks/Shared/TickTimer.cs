using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HyperPlot.Benchmarks.Shared;

/// <summary>
/// The timer of the scenes that draw a tick every 16.7 ms or more, and the watch of their ticks and sleeps (Issue #702).
/// <see cref="Begin"/> asks Windows never to ignore the process's timer request, then asks for a timer step of 1 ms, so that
/// a thread that sleeps a few milliseconds wakes on time; <see cref="End"/> gives the step back. The file is linked into the
/// end-to-end and the data-path projects.
/// </summary>
/// <remarks>
/// On Windows 11 the timer request counts for the process that makes it, and Windows may ignore it under its power
/// throttling (<c>PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION</c>) unless the process opts out. Ignored, a sleep ends on
/// the default step of 15.625 ms, and the system's timer still reads 1 ms (<c>NtQueryTimerResolution</c>): only the
/// measured sleeps show it. Whether the opt-out is always honored is not known, so a scene sleeps through
/// <see cref="Sleep"/>, which records how late the thread woke past the time it asked for, records each tick with
/// <see cref="Record"/>, and prints both with <see cref="Report"/>. A run whose lateness p95 is over
/// <see cref="LatenessBoundMilliseconds"/> is marked out, and the run scripts run it again (Issue #702, decision 7). The
/// lateness, not the interval, decides: a loop that sleeps 1 ms at a time until a fixed time keeps its intervals' p50 at one
/// default step (15.6 ms) when the request is ignored, and a scene whose frames take longer than the period has long
/// intervals with the request honored.
/// </remarks>
internal static partial class TickTimer
{
    /// <summary>
    /// The bound of the p95 of a run's lateness, in milliseconds: honored, a sleep wakes within about 1 ms of the time it asked
    /// for; ignored, up to 15.6 ms after it.
    /// </summary>
    internal const double LatenessBoundMilliseconds = 4;

    /// <summary>The start of the line that marks a run out; the run scripts look for it.</summary>
    internal const string OutLine = "sleep lateness out of bounds";

    // PROCESS_INFORMATION_CLASS.ProcessPowerThrottling, and the version and the flag of PROCESS_POWER_THROTTLING_STATE.
    private const int ProcessPowerThrottling = 4;
    private const uint ThrottlingVersion = 1;
    private const uint IgnoreTimerResolution = 4;

    // About 36 minutes of ticks at 60 a second, and 18 minutes of sleeps of 1 ms at 16 a tick. The ticks past the first are
    // counted and not recorded; the sleeps past the second are not recorded.
    private static readonly double[] _intervals = new double[1 << 17];
    private static readonly double[] _lateness = new double[1 << 20];
    private static int _count;
    private static int _sleeps;
    private static int _dropped;

    /// <summary>
    /// Opts the process out of the throttling that ignores its timer request, asks for a timer step of 1 ms, and starts a
    /// new run of the watch. Prints a line when Windows refuses the opt-out.
    /// </summary>
    internal static void Begin()
    {
        // ControlMask names the flag that the process decides; a StateMask without it says never to ignore the request.
        var state = new PowerThrottlingState
        {
            Version = ThrottlingVersion,
            ControlMask = IgnoreTimerResolution,
            StateMask = 0,
        };
        if (!SetProcessInformation(-1, ProcessPowerThrottling, ref state, (uint)Unsafe.SizeOf<PowerThrottlingState>()))
        {
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"timer: the opt-out of the timer throttling failed with error {Marshal.GetLastPInvokeError()}"
                )
            );
        }

        _ = TimeBeginPeriod(1);
        (_count, _sleeps, _dropped) = (0, 0, 0);
    }

    /// <summary>Gives back the timer step that <see cref="Begin"/> asked for.</summary>
    internal static void End() => _ = TimeEndPeriod(1);

    /// <summary>
    /// Sleeps the whole milliseconds of <paramref name="duration"/>, as <see cref="Thread.Sleep(TimeSpan)"/> does, and records
    /// how late the thread woke past the time it asked for. A duration under 1 ms yields the thread and records nothing.
    /// </summary>
    /// <param name="duration">The time to sleep; its fraction of a millisecond is dropped.</param>
    internal static void Sleep(TimeSpan duration)
    {
        var milliseconds = (int)duration.TotalMilliseconds;
        if (milliseconds <= 0)
        {
            Thread.Sleep(0);
            return;
        }

        var asked = Stopwatch.GetTimestamp();
        Thread.Sleep(milliseconds);
        var late = Stopwatch.GetElapsedTime(asked).TotalMilliseconds - milliseconds;
        if (_sleeps < _lateness.Length)
        {
            _lateness[_sleeps++] = late;
        }
    }

    /// <summary>
    /// Records the interval of a tick whose wait for the next tick has just ended: the time since its start. The next tick
    /// begins at once, so the interval is the time from this tick's start to the next one's, and a pause between two runs of
    /// ticks is no interval.
    /// </summary>
    /// <param name="start">The tick's start, a <see cref="Stopwatch"/> timestamp.</param>
    internal static void Record(long start)
    {
        if (_count < _intervals.Length)
        {
            _intervals[_count++] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        else
        {
            _dropped++;
        }
    }

    /// <summary>
    /// Prints the p50, the p95, and the mean of the intervals, and the p50, the p95, and the most of the lateness, recorded
    /// since the last report (or <see cref="Begin"/>), in milliseconds; when the lateness p95 is over
    /// <see cref="LatenessBoundMilliseconds"/>, prints the line that marks the run out. Then starts a new run of the watch.
    /// </summary>
    /// <param name="run">The name of the run in the lines, or <see langword="null"/> for the scene's one run.</param>
    /// <returns>Whether the run is out.</returns>
    internal static bool Report(string? run = null)
    {
        var name = run is null ? string.Empty : $" ({run})";
        var intervals = _intervals.AsSpan(0, _count).ToArray();
        var lateness = _lateness.AsSpan(0, _sleeps).ToArray();
        var dropped = _dropped;
        (_count, _sleeps, _dropped) = (0, 0, 0);
        Array.Sort(intervals);
        Array.Sort(lateness);
        Console.WriteLine(
            intervals.Length == 0
                ? $"tick_interval_ms{name}: none"
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"tick_interval_ms{name}: p50={Percentile(intervals, 0.5):F2} p95={Percentile(intervals, 0.95):F2} mean={intervals.Average():F2} ticks={intervals.Length}{(dropped > 0 ? $" not recorded={dropped}" : string.Empty)}"
                )
        );
        if (lateness.Length == 0)
        {
            Console.WriteLine($"sleep_lateness_ms{name}: none");
            return false;
        }

        var p95 = Percentile(lateness, 0.95);
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"sleep_lateness_ms{name}: p50={Percentile(lateness, 0.5):F2} p95={p95:F2} max={lateness[^1]:F2} sleeps={lateness.Length}"
            )
        );
        if (p95 <= LatenessBoundMilliseconds)
        {
            return false;
        }

        // Ignored, a sleep ends on the next default step of 15.625 ms: up to 15.6 ms late (Issue #702).
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{OutLine}{name}: sleep lateness p95 {p95:F2} ms over {LatenessBoundMilliseconds} ms ({(p95 > 10 ? "near the default step of 15.6 ms, the sign that Windows ignored the timer request" : "not the sign of an ignored timer request")}); this run's figures do not count"
            )
        );
        return true;
    }

    // The value at the share of the sorted values, the nearest rank.
    private static double Percentile(double[] sorted, double share) => sorted[Math.Max(0, (int)Math.Ceiling(share * sorted.Length) - 1)];

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(nint process, int informationClass, ref PowerThrottlingState information, uint size);

    [LibraryImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static partial uint TimeBeginPeriod(uint period);

    [LibraryImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static partial uint TimeEndPeriod(uint period);

    // PROCESS_POWER_THROTTLING_STATE.
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }
}
