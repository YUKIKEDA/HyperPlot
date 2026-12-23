namespace HyperPlot.Tests;

/// <summary>The wake of the worker pool's threads (design §8.1): a wake that finds a thread going to sleep still reaches the others.</summary>
[Collection("Large data")]
public sealed class PoolWakeTests
{
    /// <summary>Every sleeping thread comes for a job, however the wakes fall among threads that found none and go to sleep.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A pool of 4 threads, and a work whose jobs each stay in their thread until 4 are in at once.
    ///
    /// Steps:
    /// - 20,000 times: ask for 4 jobs one at a time, with a wake after each; wait until all 4 have been in at once.
    ///
    /// Expected:
    /// - The 4 jobs meet in every round. A thread that clears a wake the others have not seen yet leaves them asleep with
    ///   jobs to take, and the round does not end.
    /// </remarks>
    [Fact]
    public void Wake_WhileAThreadGoesToSleep_ReachesTheOthers()
    {
        using var barrier = new Barrier(Meeting.Size + 1);
        using var stop = new CancellationTokenSource();
        using var pool = new PlotWorkerPool(Meeting.Size);
        var work = new Meeting(barrier, stop.Token);
        Assert.True(pool.Register(work));
        for (var round = 0; round < 20_000; round++)
        {
            for (var job = 0; job < Meeting.Size; job++)
            {
                work.Ask();
                pool.Wake();
            }

            // The threads go when they do not meet, so that the pool can end.
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken))
            {
                stop.Cancel();
                Assert.Fail($"Round {round}: a thread slept while a job was left.");
            }
        }
    }

    /// <summary>Jobs that end only when as many threads as the pool has are in one at once.</summary>
    private sealed class Meeting(Barrier barrier, CancellationToken stop) : PoolWork
    {
        public const int Size = 4;
        private int _left;

        public void Ask() => Interlocked.Increment(ref _left);

        internal override void OnPoolDisposed() { }

        private protected override int TryTake(bool requestedOnly)
        {
            var left = Volatile.Read(ref _left);
            while (left > 0)
            {
                var seen = Interlocked.CompareExchange(ref _left, left - 1, left);
                if (seen == left)
                {
                    return 0;
                }

                left = seen;
            }

            return -1;
        }

        private protected override void Build(int chunk)
        {
            try
            {
                barrier.SignalAndWait(stop);
            }
            catch (OperationCanceledException) { }
        }
    }
}
