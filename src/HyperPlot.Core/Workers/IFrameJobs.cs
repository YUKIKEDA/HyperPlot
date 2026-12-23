namespace HyperPlot;

/// <summary>
/// Jobs of one frame, in the pool's list while they run (design §8.1): the workers and the thread that renders take them, before
/// any work off the frame.
/// </summary>
internal interface IFrameJobs
{
    /// <summary>Gets or sets the next jobs in the pool's list.</summary>
    IFrameJobs? Next { get; set; }

    /// <summary>Gets a value indicating whether a job is left to take.</summary>
    bool HasWork { get; }

    /// <summary>Takes one job that is left and runs it. No exception of a job leaves it.</summary>
    /// <returns>False when none was left.</returns>
    bool TryRunOne();

    /// <summary>Waits until every job that was taken has ended.</summary>
    void Wait();
}
