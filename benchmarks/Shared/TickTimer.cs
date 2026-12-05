using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HyperPlot.Benchmarks.Shared;

/// <summary>
/// The timer of the scenes that draw a tick every 16.7 ms or more, and the watch of their ticks' intervals (Issue #702).
/// <see cref="Begin"/> asks Windows never to ignore the process's timer request, then asks for a timer step of 1 ms, so that
/// a thread that sleeps a few milliseconds wakes on time; <see cref="End"/> gives the step back. The file is linked into the
/// end-to-end and the data-path projects.
/// </summary>
/// <remarks>
/// On Windows 11 the timer request counts for the process that makes it, and Windows may ignore it under its power
/// throttling (<c>PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION</c>) unless the process opts out. Ignored, a sleep ends on
/// the default step of 15.625 ms, and the system's timer still reads 1 ms (<c>NtQueryTimerResolution</c>): only the measured
/// intervals show it. On the reference machine, ticks meant 16.7 ms apart ran a mean of 26.3 ms apart (p50 30.5 ms) when a
/// loop slept 1 ms at a time until the period had passed, and 31.1 ms (p50 31.3 ms) when it slept the rest of the period at
/// once. Whether the opt-out is always honored is not known, so a scene records each tick with <see cref="Record"/> and
/// prints the intervals with <see cref="Report"/>, which marks the run out when their p50 is over
/// <see cref="BoundMilliseconds"/>; the run scripts run such a run again.
/// </remarks>
internal static partial class TickTimer
{
    /// <summary>The bound of the p50 of a run's intervals, 5 % over the period of 16.7 ms, in milliseconds.</summary>
    internal const double BoundMilliseconds = 17.5;

    /// <summary>The start of the line that marks a run out; the run scripts look for it.</summary>
    internal const string OutLine = "tick interval out of bounds";

    // PROCESS_INFORMATION_CLASS.ProcessPowerThrottling, and the version and the flag of PROCESS_POWER_THROTTLING_STATE.
    private const int ProcessPowerThrottling = 4;
    private const uint ThrottlingVersion = 1;
    private const uint IgnoreTimerResolution = 4;

    // About 36 minutes of ticks at 60 a second; the ticks past it are counted and not recorded.
    private static readonly double[] _intervals = new double[1 << 17];
    private static int _count;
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
        (_count, _dropped) = (0, 0);
    }

    /// <summary>Gives back the timer step that <see cref="Begin"/> asked for.</summary>
    internal static void End() => _ = TimeEndPeriod(1);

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
    /// Prints the p50, the p95, and the mean of the intervals recorded since the last report (or <see cref="Begin"/>), in
    /// milliseconds, and, when the p50 is over <see cref="BoundMilliseconds"/>, the line that marks the run out; then starts
    /// a new run of the watch.
    /// </summary>
    /// <param name="run">The name of the run in the line, or <see langword="null"/> for the scene's one run.</param>
    /// <returns>Whether the run is out.</returns>
    internal static bool Report(string? run = null)
    {
        var name = run is null ? string.Empty : $" ({run})";
        var intervals = _intervals.AsSpan(0, _count).ToArray();
        var dropped = _dropped;
        (_count, _dropped) = (0, 0);
        if (intervals.Length == 0)
        {
            Console.WriteLine($"tick_interval_ms{name}: none");
            return false;
        }

        Array.Sort(intervals);
        var p50 = intervals[(intervals.Length - 1) / 2];
        var p95 = intervals[(int)Math.Ceiling(0.95 * intervals.Length) - 1];
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"tick_interval_ms{name}: p50={p50:F2} p95={p95:F2} mean={intervals.Average():F2} ticks={intervals.Length}{(dropped > 0 ? $" not recorded={dropped}" : string.Empty)}"
            )
        );
        if (p50 <= BoundMilliseconds)
        {
            return false;
        }

        // A p50 near 30 ms is two default steps of 15.625 ms: Windows ignored the timer request (Issue #702).
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{OutLine}{name}: p50 {p50:F2} ms over {BoundMilliseconds} ms ({(p50 > 25 ? "near 30 ms, the sign that Windows ignored the timer request" : "not the sign of an ignored timer request")}); this run's figures do not count"
            )
        );
        return true;
    }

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
