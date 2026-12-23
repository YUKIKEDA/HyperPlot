namespace HyperPlot;

/// <summary>
/// The first exception of a work whose jobs run at once on several workers. The work's task fails only when its last job has
/// returned: whoever waits for it frees or writes again the memory the jobs write.
/// </summary>
internal struct WorkFault
{
    private Exception? _first;

    /// <summary>Gets a value indicating whether a job threw: the jobs not started yet have nothing left to do.</summary>
    public readonly bool Any => Volatile.Read(in _first) is not null;

    /// <summary>Keeps the exception of a job, unless another job threw before.</summary>
    /// <param name="exception">The exception.</param>
    public void Keep(Exception exception) => _ = Interlocked.CompareExchange(ref _first, exception, null);

    /// <summary>Ends the work's task, once no job of it runs.</summary>
    /// <param name="completion">The source of the task.</param>
    public readonly void End(TaskCompletionSource completion)
    {
        if (Volatile.Read(in _first) is { } fault)
        {
            _ = completion.TrySetException(fault);
        }
        else
        {
            _ = completion.TrySetResult();
        }
    }
}
