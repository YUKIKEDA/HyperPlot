namespace HyperPlot;

/// <summary>
/// Hands out the numbers of one run of jobs to the threads that take them, and waits for the last to end (design §8.1). The jobs
/// of a frame are run again and again on one object, so a worker that found work may come to take it only after the run has
/// ended, while the next one starts.
/// </summary>
/// <remarks>
/// The number of the jobs and the next one to take are one value, so a late worker sees both of the old run, and gets none, or
/// both of the new one. As two values it could see the new number of jobs with the old next one, and run a job twice.
/// </remarks>
internal sealed class JobTickets
{
    // A plain object, not a Lock: the wait for the last job uses Monitor.Wait and PulseAll on it.
    private readonly object _sync = new();

    // The number of jobs in the upper 32 bits, the next one in the lower.
    private long _state;
    private int _remaining;

    /// <summary>Gets a value indicating whether a job of the run is left to take.</summary>
    public bool HasWork
    {
        get
        {
            var state = Volatile.Read(ref _state);
            return (int)state < (int)(state >> 32);
        }
    }

    /// <summary>Starts a run: every job is left to take. What the jobs read is written before; the last run has ended.</summary>
    /// <param name="count">The number of jobs.</param>
    public void Begin(int count)
    {
        Volatile.Write(ref _remaining, count);
        Volatile.Write(ref _state, (long)count << 32);
    }

    /// <summary>Takes a job that is left. The thread that got it calls <see cref="End"/> after it.</summary>
    /// <param name="index">The job's number.</param>
    /// <returns>False when none was left.</returns>
    public bool TryTake(out int index)
    {
        var state = Interlocked.Increment(ref _state) - 1;
        index = (int)state;
        return index < (int)(state >> 32);
    }

    /// <summary>Tells that a job that was taken has ended.</summary>
    public void End()
    {
        if (Interlocked.Decrement(ref _remaining) == 0)
        {
            lock (_sync)
            {
                Monitor.PulseAll(_sync);
            }
        }
    }

    /// <summary>
    /// Waits until every job of the run has ended. A monitor on an object of the run, not an event: nothing to dispose.
    /// </summary>
    public void Wait()
    {
        lock (_sync)
        {
            while (Volatile.Read(ref _remaining) > 0)
            {
                Monitor.Wait(_sync);
            }
        }
    }
}
