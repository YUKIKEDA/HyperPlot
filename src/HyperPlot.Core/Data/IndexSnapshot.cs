namespace HyperPlot;

/// <summary>
/// What an index that the workers build answers from at one moment (design §3.4 "スナップショット", "参照の数"): it is not
/// written after the index publishes it, and its memory is freed when the last borrower has released it.
/// </summary>
/// <param name="pool">The pool that frees the memory of the snapshot.</param>
/// <remarks>
/// <see cref="WorkerIndex{TSnapshot, TBuild, TJob}.Acquire"/> and <see cref="Release"/> are called in pairs, and a snapshot is
/// not touched after its <see cref="Release"/>. A borrowed snapshot stays readable when the index replaces it and when the
/// index is disposed.
/// </remarks>
internal abstract class IndexSnapshot(PlotWorkerPool pool)
{
    private int _references = 1;
    private int _freed;

    /// <summary>Gets a value indicating whether the snapshot came from a build that ended its writing: a rebuild publishes nothing less over it.</summary>
    internal abstract bool IsFull { get; }

    /// <summary>Gets a value indicating whether the versions the build recorded are the columns' versions now.</summary>
    internal abstract bool MatchesColumns { get; }

    /// <summary>Gets a value indicating whether the memory of the snapshot was freed. The tests count the frees with it.</summary>
    internal bool IsFreed => Volatile.Read(ref _freed) != 0;

    /// <summary>Gets or sets the snapshot that was queued for freeing before this one. Only the pool's queue uses it.</summary>
    internal IndexSnapshot? NextFree { get; set; }

    /// <summary>Gets a value indicating whether the snapshot owns memory outside the managed heap, so that its last release queues it for freeing.</summary>
    private protected abstract bool OwnsMemory { get; }

    /// <summary>
    /// Gives a borrowed snapshot back. A worker frees the memory after the last release, so a frame neither waits nor frees
    /// (design §3.4 "参照の数"); once the pool is disposed, this call frees it.
    /// </summary>
    public void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0 && OwnsMemory)
        {
            pool.QueueFree(this);
        }
    }

    /// <summary>Adds a borrower when the snapshot still has one (design §3.4 "参照の数").</summary>
    /// <returns><see langword="false"/> when the last reference was given back, so that the caller reads the index's snapshot again.</returns>
    internal bool TryAddReference()
    {
        var seen = Volatile.Read(ref _references);
        while (seen > 0)
        {
            var was = Interlocked.CompareExchange(ref _references, seen + 1, seen);
            if (was == seen)
            {
                return true;
            }

            seen = was;
        }

        return false;
    }

    /// <summary>Frees the memory of the snapshot. Only the first call does it.</summary>
    internal void Free()
    {
        // Nothing reads the snapshot any more: its references are 0, or it was never published.
        if (Interlocked.Exchange(ref _freed, 1) == 0)
        {
            FreeCore();
        }
    }

    /// <summary>Frees the memory of the snapshot. Called once, when nothing reads the snapshot any more.</summary>
    private protected abstract void FreeCore();
}
