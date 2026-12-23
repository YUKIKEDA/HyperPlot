namespace HyperPlot.Tests;

/// <summary>The numbers of the jobs of a frame (design §8.1), taken by threads that may come late.</summary>
public sealed class JobTicketsTests
{
    /// <summary>A worker that comes after its run has ended gets no job, a series added since included.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A batch of one series, extracted by a worker alone; a second series added, not extracted.
    ///
    /// Steps:
    /// - Take a job as a late worker does; extract the batch.
    ///
    /// Expected:
    /// - No job for the late worker, and both series' results from the extraction.
    /// </remarks>
    [Fact]
    public void TryRunOne_SeriesAddedAfterTheRun_TakesNoJob()
    {
        using var pool = new PlotWorkerPool(1) { CallerTakesJobs = false };
        using var y = Column.Wrap(new double[] { 1, 3, 2, 4 });
        using var pyramid = MinMaxPyramidTests.Build(pool, y);
        var x = Column.Uniform(0, 1, 4);
        var batch = new M4Batch();
        _ = batch.Add(x, pyramid, new M4Point[M4.MaxPointCount(2)]);
        pool.Extract(batch, default, [0, 2, 4]);

        _ = batch.Add(x, pyramid, new M4Point[M4.MaxPointCount(2)]);
        IFrameJobs jobs = batch;
        Assert.False(jobs.HasWork);
        Assert.False(jobs.TryRunOne());

        pool.Extract(batch, default, [0, 2, 4]);
        Assert.Equal(batch.GetResult(0), batch.GetResult(1));
        Assert.NotEqual(default, batch.GetResult(1));
    }

    /// <summary>Every job is taken once while late threads keep asking across runs of other sizes.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Runs of 1 and 9 jobs in turn, 20,000 in all, and 2 threads that ask for a job all the time.
    ///
    /// Steps:
    /// - Begin each run, take jobs on the test's thread too, and wait for the last.
    ///
    /// Expected:
    /// - Each run's jobs were each taken once.
    /// </remarks>
    [Fact]
    public async Task TryTake_LateThreadsAcrossRuns_EachJobOnce()
    {
        var tickets = new JobTickets();
        var taken = new int[9];
        var stop = false;
        void Take()
        {
            if (tickets.TryTake(out var index))
            {
                Interlocked.Increment(ref taken[index]);
                tickets.End();
            }
        }

        var late = Enumerable
            .Range(0, 2)
            .Select(_ =>
                Task.Run(
                    () =>
                    {
                        while (!Volatile.Read(ref stop))
                        {
                            Take();
                        }
                    },
                    TestContext.Current.CancellationToken
                )
            )
            .ToArray();
        var wrong = 0;
        for (var run = 0; run < 20_000; run++)
        {
            var count = run % 2 == 0 ? 1 : 9;
            Array.Clear(taken);
            tickets.Begin(count);
            while (tickets.HasWork)
            {
                Take();
            }

            tickets.Wait();
            wrong += taken.AsSpan(0, count).ContainsAnyExcept(1) || taken.AsSpan(count).ContainsAnyExcept(0) ? 1 : 0;
        }

        Volatile.Write(ref stop, true);
        await Task.WhenAll(late);
        Assert.Equal(0, wrong);
    }
}
