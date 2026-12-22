namespace HyperPlot;

/// <summary>
/// A pass over the chunks of columns on the workers (row G7c): one call of a delegate a chunk, in any order and at once on
/// several workers, and a completion when the last one returns. The compile starts it and waits; it is not on the frame
/// path.
/// </summary>
/// <param name="pool">The pool.</param>
/// <param name="chunks">The number of calls.</param>
/// <param name="build">The delegate.</param>
/// <param name="first">Whether the workers take the calls before those of a build that runs, as they take what a frame asked for.</param>
/// <param name="most">The most calls that run at once.</param>
internal sealed class ChunkWork(PlotWorkerPool pool, int chunks, Action<int> build, bool first = false, int most = int.MaxValue) : PoolWork
{
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int _chunks = chunks;
    private int _next;
    private int _running;
    private int _remaining = chunks;

    /// <summary>Gets a task that ends when every chunk has run, or with the first exception a chunk threw.</summary>
    public Task Completion => _completion.Task;

    internal override void OnPoolDisposed() => _completion.TrySetException(new ObjectDisposedException(nameof(PlotWorkerPool)));

    private protected override int TryTake(bool requestedOnly)
    {
        if (requestedOnly && !first)
        {
            return -1;
        }

        // A worker turned away here is not missed: each of those that run looks for the next call when it ends its own. The
        // count never passes the most, not for a moment, or one that ends its call could be turned away by one that is.
        var running = Volatile.Read(ref _running);
        while (true)
        {
            if (running >= most)
            {
                return -1;
            }

            var seen = Interlocked.CompareExchange(ref _running, running + 1, running);
            if (seen == running)
            {
                break;
            }

            running = seen;
        }

        var chunk = Interlocked.Increment(ref _next) - 1;
        if (chunk < _chunks)
        {
            return chunk;
        }

        _ = Interlocked.Decrement(ref _running);
        return -1;
    }

    private protected override void Build(int chunk)
    {
        try
        {
            build(chunk);
        }
        catch (Exception exception)
        {
            _completion.TrySetException(exception);
        }

        _ = Interlocked.Decrement(ref _running);
        if (Interlocked.Decrement(ref _remaining) == 0)
        {
            pool.Unregister(this);
            _completion.TrySetResult();
        }
    }
}
