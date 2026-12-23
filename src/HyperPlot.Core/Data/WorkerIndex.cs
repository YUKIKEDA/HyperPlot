namespace HyperPlot;

/// <summary>
/// An index over columns that a <see cref="PlotWorkerPool"/> builds in the background (design §3.4 "状態と公開"): its
/// states, its snapshots, its rebuilds, its failures, and its disposal. A type of index gives the stages of its build.
/// </summary>
/// <typeparam name="TSnapshot">What the index answers from.</typeparam>
/// <typeparam name="TBuild">One build of the index.</typeparam>
/// <typeparam name="TJob">The jobs of a build.</typeparam>
/// <remarks>
/// <see cref="Acquire"/> may run on any thread while the index is built, and neither allocates nor waits. The index
/// is built again when a column's <see cref="Column.Version"/> has moved: at the end of a build that the change
/// overlapped, and otherwise when <see cref="Acquire"/> or <see cref="WhenComplete"/> finds the difference. Dispose the
/// index before its columns.
/// </remarks>
internal abstract class WorkerIndex<TSnapshot, TBuild, TJob> : IDisposable
    where TSnapshot : IndexSnapshot
    where TBuild : IndexBuild<TJob>
    where TJob : struct, Enum
{
    // The state is the number of the build in the upper bits and one of these in the lower three (design §3.4 "状態").
    private const int Waiting = (int)SpatialIndexState.Waiting;
    private protected const int Counting = (int)SpatialIndexState.Counting;
    private protected const int Writing = (int)SpatialIndexState.Writing;
    private protected const int Density = (int)SpatialIndexState.Density;
    private const int Complete = (int)SpatialIndexState.Complete;
    private const int Failed = (int)SpatialIndexState.Failed;
    private const int Disposed = (int)SpatialIndexState.Disposed;
    private const int KindBits = 3;
    private const long KindMask = (1 << KindBits) - 1;

    // What TryTake hands to Build: a group of units, the start of a build, or the single job of a build.
    private const int StartToken = SpatialIndexTuning.GroupCount;
    private const int SingleToken = StartToken + 1;

    // The build that TryTake entered, for the Build that the same thread calls next.
    [ThreadStatic]
    private static TBuild? _taken;

    private readonly Lock _gate = new();
    private readonly Lock _waiterGate = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Column[] _columns;
    private long _state;
    private long _version;
    private TSnapshot _current = null!;
    private TBuild? _build;
    private Exception? _fault;
    private Exception? _lastFailure;
    private ObjectDisposedException? _poolGone;
    private long[] _failedVersions = [];
    private TaskCompletionSource? _waiter;

    /// <summary>Initializes a new instance of the <see cref="WorkerIndex{TSnapshot, TBuild, TJob}"/> class.</summary>
    /// <param name="pool">The pool that builds the index.</param>
    /// <param name="columns">The columns whose versions the index follows.</param>
    private protected WorkerIndex(PlotWorkerPool pool, Column[] columns)
    {
        Pool = pool;
        _columns = columns;
        Work = new WorkItem(this);
    }

    /// <summary>Gets a number that grows by one each time the index replaces its snapshot.</summary>
    public long Version => Volatile.Read(ref _version);

    /// <summary>
    /// Gets a value indicating whether the last build ended and its snapshot was built from the current
    /// <see cref="Column.Version"/> of both columns.
    /// </summary>
    public bool IsComplete => KindOf(Volatile.Read(ref _state)) == Complete && Volatile.Read(ref _current).MatchesColumns;

    /// <summary>
    /// Gets a task that ends when a build first ends. It ends with the exception of a build that throws before that, and
    /// with <see cref="ObjectDisposedException"/> when the index or the pool is disposed before that.
    /// </summary>
    public Task Completion => _completion.Task;

    /// <summary>
    /// Gets the first exception that stopped a build, or the <see cref="ObjectDisposedException"/> of a disposed pool, or
    /// <see langword="null"/>. It is not cleared: the snapshot of the last build that ended stays in use.
    /// </summary>
    public Exception? Fault => Volatile.Read(ref _fault);

    /// <summary>Gets the state of the index (design §3.4 "状態"). The tests follow the moves of the state with it.</summary>
    internal SpatialIndexState State => (SpatialIndexState)KindOf(Volatile.Read(ref _state));

    /// <summary>Gets the part of the index that the pool drives.</summary>
    internal PoolWork Work { get; }

    /// <summary>Gets the pool that builds the index and frees the snapshots it has replaced.</summary>
    internal PlotWorkerPool Pool { get; }

    /// <summary>
    /// Lends the current snapshot (design §3.4 "参照の数"). Give it back with <see cref="IndexSnapshot.Release"/>.
    /// Neither allocates nor waits. When a column's version has moved since the last build, the call queues a new build
    /// and returns the snapshot there is, which is provisional.
    /// </summary>
    /// <returns>The snapshot, which stays readable until its release, also after the index replaces it or is disposed.</returns>
    /// <exception cref="ObjectDisposedException">The index is disposed.</exception>
    public TSnapshot Acquire()
    {
        while (true)
        {
            ObjectDisposedException.ThrowIf(KindOf(Volatile.Read(ref _state)) == Disposed, this);
            Reconsider();

            // A snapshot whose last reference went back has been replaced: the read after it sees the new one.
            var snapshot = Volatile.Read(ref _current);
            if (snapshot.TryAddReference())
            {
                return snapshot;
            }
        }
    }

    /// <summary>
    /// Returns a task that ends when <see cref="IsComplete"/> is true (design §3.4 "完了を待つ"): at once when it is. A
    /// call that finds a column's version moved queues a new build. The task ends with the exception of the last build
    /// when that build threw and the versions have not moved since, with the exception of a build that throws during the wait, and
    /// with <see cref="ObjectDisposedException"/> when the index or the pool is disposed. Calls during one wait get the
    /// same task.
    /// </summary>
    /// <returns>The task.</returns>
    internal Task WhenComplete()
    {
        if (KindOf(Volatile.Read(ref _state)) == Disposed)
        {
            return Task.FromException(new ObjectDisposedException(Name));
        }

        if (IsComplete)
        {
            return Task.CompletedTask;
        }

        if (Volatile.Read(ref _poolGone) is { } gone)
        {
            return Task.FromException(gone);
        }

        // A failed build is not queued again until a version moves (rule 4), so a wait for it would not end.
        Reconsider();
        if (KindOf(Volatile.Read(ref _state)) == Failed && Volatile.Read(ref _lastFailure) is { } failure)
        {
            return Task.FromException(failure);
        }

        Task task;
        lock (_waiterGate)
        {
            _waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            task = _waiter.Task;
        }

        // A build may have ended between the checks above and the start of the waiter: look again once it is there.
        EndWaitIfDone();
        return task;
    }

    /// <summary>
    /// Stops the build and gives back the index's reference to its snapshot (design §3.4 "破棄"). Waits for the jobs of
    /// the index that workers are running: at most 8 units, or one single job. A snapshot that a caller still borrows
    /// stays readable until its release. A second call does nothing.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            // A job that publishes reads the state in this lock (rule 5): after it, no snapshot becomes the current one.
            var state = Volatile.Read(ref _state);
            if (KindOf(state) == Disposed)
            {
                return;
            }

            // A unit that writes the copy sees the stop at its next check and writes no more: its first units take
            // 0.6 to 3.4 s over 1e9 points (docs/benchmarks/c3a-spatial-index.md). Before the state, so that whoever
            // reads Disposed finds the build stopped.
            Volatile.Read(ref _build)?.Stop();
            Interlocked.Exchange(ref _state, Pack(state >> KindBits, Disposed));

            // A worker that had read the state before may have put its build here since: it reads the state again
            // after it, and this reads the build again after the state.
            Volatile.Read(ref _build)?.Stop();
        }

        // Outside the lock, which a job in flight may be waiting for. After this, no job of the index runs.
        Work.BeginDispose();
        Pool.Unregister(Work);
        Withdraw();
        Volatile.Read(ref _current).Release();
        OnDisposed();
        var disposed = new ObjectDisposedException(Name);
        _completion.TrySetException(disposed);
        EndWait(disposed);
    }

    /// <summary>Gets the name of the index in the exceptions of a disposed one.</summary>
    private protected abstract string Name { get; }

    /// <summary>Gets the job that <see cref="Allocate"/> is.</summary>
    private protected abstract TJob FirstJob { get; }

    /// <summary>Gets what a worker calls after each job that did not throw, with the job and its time.</summary>
    private protected abstract Action<TJob, long>? JobEnded { get; }

    /// <summary>
    /// Gets a number that grows when something other than a column's values changes what the index holds. A build records it
    /// after the versions of the columns, and the index is built again when it has moved.
    /// </summary>
    private protected virtual long SettingsVersion => 0;

    /// <summary>Frees what the index itself owns. <see cref="Dispose"/> calls it once, when no job of the index runs any more.</summary>
    private protected virtual void OnDisposed() { }

    /// <summary>Sets the snapshot that holds nothing. The constructor of a type of index calls it last.</summary>
    /// <param name="empty">The snapshot.</param>
    private protected void Begin(TSnapshot empty) => _current = empty;

    /// <summary>Makes a build. The versions were read before: it may take the settings that <see cref="SettingsVersion"/> counts.</summary>
    /// <param name="sequence">The number of the build among the builds of the index.</param>
    /// <returns>The build.</returns>
    private protected abstract TBuild MakeBuild(long sequence);

    /// <summary>Runs the first job of a build: it cuts the rows into units and takes the memory of the build.</summary>
    /// <param name="build">The build.</param>
    /// <returns>The job that follows.</returns>
    private protected abstract TJob Allocate(TBuild build);

    /// <summary>Runs a single job.</summary>
    /// <param name="build">The build.</param>
    /// <param name="job">The job.</param>
    /// <returns>The job that follows, or <see langword="null"/> after the last one.</returns>
    private protected abstract TJob? RunSingle(TBuild build, TJob job);

    /// <summary>Runs one unit of the stage that <see cref="IndexBuild{TJob}.UnitJob"/> names.</summary>
    /// <param name="build">The build.</param>
    /// <param name="group">The group of the unit, which the calling worker has.</param>
    /// <param name="unit">The unit.</param>
    private protected abstract void RunUnit(TBuild build, int group, long unit);

    /// <summary>Queues what follows a single job: a stage of units, or another single job.</summary>
    /// <param name="build">The build.</param>
    /// <param name="next">The job.</param>
    private protected abstract void Queue(TBuild build, TJob next);

    /// <summary>Adds to the published snapshot what the build made after it (design §3.4 rule 5): not after the index is disposed.</summary>
    /// <param name="amend">What adds it.</param>
    /// <returns><see langword="false"/> when the index is disposed, and <paramref name="amend"/> did not run.</returns>
    private protected bool TryAmend(Action amend)
    {
        lock (_gate)
        {
            if (KindOf(Volatile.Read(ref _state)) == Disposed)
            {
                return false;
            }

            amend();
            Volatile.Write(ref _version, _version + 1);
            return true;
        }
    }

    /// <summary>Ends a build whose last stage is done: the index is complete, or is built again when a column changed meanwhile.</summary>
    /// <param name="build">The build.</param>
    /// <param name="from">The state the build is in.</param>
    private protected void End(TBuild build, int from)
    {
        build.Stop();
        Interlocked.CompareExchange(ref _build, null, build);
        if (!Moved(build.Versions))
        {
            // The job that ran tells the waiters, after JobEnded: what waits for the index finds every job reported.
            build.Completed = TryMove(build, from, Complete);
        }
        else if (TryMove(build, from, Waiting))
        {
            // A column changed during the build: the index is built again (rule 2).
            Pool.Wake();
        }
    }

    /// <summary>Moves the state of the index while a build runs.</summary>
    /// <param name="build">The build.</param>
    /// <param name="from">The state the build is in.</param>
    /// <param name="to">The state it goes to.</param>
    /// <returns><see langword="false"/> when the index was disposed meanwhile: only that moves the state under the one job of a build.</returns>
    private protected bool TryMove(TBuild build, int from, int to) =>
        Interlocked.CompareExchange(ref _state, Pack(build.Sequence, to), Pack(build.Sequence, from)) == Pack(build.Sequence, from);

    /// <summary>Makes a snapshot the current one, or frees it.</summary>
    /// <param name="made">The snapshot, which nothing else has.</param>
    /// <param name="unlessFull">Whether a full snapshot stays: a rebuild publishes nothing less over it.</param>
    /// <returns>Whether the snapshot became the current one.</returns>
    private protected bool Publish(TSnapshot made, bool unlessFull)
    {
        TSnapshot? replaced = null;
        lock (_gate)
        {
            // Dispose sets its state in this lock (rule 5), so a snapshot is not published after the index gave its
            // reference back.
            if (KindOf(Volatile.Read(ref _state)) != Disposed && !(unlessFull && _current.IsFull))
            {
                replaced = _current;
                Volatile.Write(ref _current, made);
                Volatile.Write(ref _version, _version + 1);
            }
        }

        if (replaced is null)
        {
            made.Free();
            return false;
        }

        replaced.Release();
        return true;
    }

    private static long Pack(long sequence, int kind) => (sequence << KindBits) | (uint)kind;

    private static int KindOf(long state) => (int)(state & KindMask);

    private long[] VersionsNow()
    {
        var versions = new long[_columns.Length + 1];
        for (var i = 0; i < _columns.Length; i++)
        {
            versions[i] = _columns[i].Version;
        }

        versions[^1] = SettingsVersion;
        return versions;
    }

    private bool Moved(long[] versions)
    {
        for (var i = 0; i < _columns.Length; i++)
        {
            if (_columns[i].Version != versions[i])
            {
                return true;
            }
        }

        return SettingsVersion != versions[^1];
    }

    private int TryTake(bool requestedOnly)
    {
        // No query asks an index for a job: its jobs come after the requested chunks of the pyramids.
        if (requestedOnly)
        {
            return -1;
        }

        var state = Volatile.Read(ref _state);
        switch (KindOf(state))
        {
            case Waiting:
                // The worker that moves the state starts the build (rule 1).
                var counting = Pack((state >> KindBits) + 1, Counting);
                return Interlocked.CompareExchange(ref _state, counting, state) == state ? StartToken : -1;
            case Counting:
            case Writing:
            case Density:
                var build = Volatile.Read(ref _build);
                if (build is null || !build.Enter())
                {
                    return -1;
                }

                var token = build.TryTakeSingle() ? SingleToken : build.TryTakeGroup();

                // A unit that sees the stop leaves the rest of its rows and still ends its stage, which queues the single
                // job that follows. This worker entered before the stop: it must not run that job over the half-done
                // stage (PublishFull would publish a copy that was not written to the end).
                if (token < 0 || (token == SingleToken && build.IsStopped))
                {
                    build.Leave();
                    return -1;
                }

                _taken = build;
                return token;
            default:
                return -1;
        }
    }

    private void RunJob(int token)
    {
        var build = _taken;
        _taken = null;
        var began = TimeProvider.System.GetTimestamp();
        try
        {
            if (token < StartToken)
            {
                var job = build!.UnitJob;
                RunUnit(build, token, build.NextUnit(token));
                JobEnded?.Invoke(job, TimeProvider.System.GetTimestamp() - began);
                if (build.EndUnit(token))
                {
                    Pool.Wake();
                }

                return;
            }

            TJob ran;
            TJob? next;
            if (token == StartToken)
            {
                var state = Volatile.Read(ref _state);
                if (KindOf(state) != Counting)
                {
                    // The index was disposed before the build began.
                    return;
                }

                // The versions are read before any value or setting, those that MakeBuild takes included, so that a change
                // during the build shows at its end (rule 2).
                var versions = VersionsNow();
                build = MakeBuild(state >> KindBits);
                build.Versions = versions;

                // A disposal that began before the build was here found none to stop. Each side writes with a full
                // barrier and then reads the other's word, so one of them sees the other: the build never runs on
                // under a Dispose that waits for it.
                Interlocked.Exchange(ref _build, build);
                if (KindOf(Volatile.Read(ref _state)) != Counting || Pool.IsDisposed)
                {
                    build.Stop();
                    return;
                }

                ran = FirstJob;
                next = Allocate(build);
            }
            else
            {
                ran = build!.SingleJob;
                next = RunSingle(build, ran);
            }

            try
            {
                JobEnded?.Invoke(ran, TimeProvider.System.GetTimestamp() - began);
            }
            finally
            {
                // The index is complete whatever the listener does.
                if (build.Completed)
                {
                    _completion.TrySetResult();
                    EndWaitIfDone();
                }
            }

            if (next is { } job2)
            {
                // The last thing the job does to the build, for a worker may take what is queued at once.
                Queue(build, job2);
                Pool.Wake();
            }
        }
        catch (Exception exception)
        {
            // Whatever a build throws stops it and becomes the fault (design §3.4 "失敗").
            Fail(build, exception);
        }
        finally
        {
            build?.Leave();
        }
    }

    private void Fail(TBuild? build, Exception exception)
    {
        // Only the first job that fails a build goes on: the units of the others end on their own.
        if (build is not null && !build.Stop())
        {
            return;
        }

        Interlocked.CompareExchange(ref _build, null, build);
        Interlocked.CompareExchange(ref _fault, exception, null);

        // What rule 4 and a waiter read is there before the state says the build failed.
        Volatile.Write(ref _lastFailure, exception);
        Volatile.Write(ref _failedVersions, build is { Versions.Length: > 0 } ? build.Versions : VersionsNow());
        var state = Volatile.Read(ref _state);
        var kind = KindOf(state);
        if (
            (kind != Counting && kind != Writing && kind != Density)
            || Interlocked.CompareExchange(ref _state, Pack(state >> KindBits, Failed), state) != state
        )
        {
            // The index was disposed meanwhile.
            return;
        }

        _completion.TrySetException(exception);
        EndWait(exception);
    }

    // Rules 3 and 4: a finished or a failed index whose columns have moved waits for a build again. Neither allocates
    // nor waits; an index that is waiting or being built is left alone.
    private void Reconsider()
    {
        if (Volatile.Read(ref _poolGone) is not null)
        {
            return;
        }

        var state = Volatile.Read(ref _state);
        var stale = KindOf(state) switch
        {
            Complete => !Volatile.Read(ref _current).MatchesColumns,
            Failed => Moved(Volatile.Read(ref _failedVersions)),
            _ => false,
        };
        if (stale && Interlocked.CompareExchange(ref _state, Pack(state >> KindBits, Waiting), state) == state)
        {
            Pool.Wake();
        }
    }

    private void EndWaitIfDone()
    {
        if (Volatile.Read(ref _waiter) is null)
        {
            return;
        }

        if (KindOf(Volatile.Read(ref _state)) == Disposed)
        {
            EndWait(new ObjectDisposedException(Name));
        }
        else if (Volatile.Read(ref _poolGone) is { } gone)
        {
            EndWait(gone);
        }
        else if (IsComplete)
        {
            EndWait(null);
        }
        else
        {
            // A build that ended for older versions is queued again, and the wait goes on.
            Reconsider();
            if (KindOf(Volatile.Read(ref _state)) == Failed && Volatile.Read(ref _lastFailure) is { } failure)
            {
                EndWait(failure);
            }
        }
    }

    private void EndWait(Exception? exception)
    {
        TaskCompletionSource? waiter;
        lock (_waiterGate)
        {
            waiter = _waiter;
            _waiter = null;
        }

        if (exception is null)
        {
            waiter?.TrySetResult();
        }
        else
        {
            waiter?.TrySetException(exception);
        }
    }

    // Frees the build that was running. No job of the index runs: the caller waited for them, or the pool has stopped.
    private void Withdraw()
    {
        if (Interlocked.Exchange(ref _build, null) is { } build)
        {
            build.Stop();
            build.Free();
        }
    }

    private void OnPoolDisposed()
    {
        // Nothing builds the index again: its snapshot stays, and what waits for a build ends (design §3.4 "プールの破棄").
        var gone = new ObjectDisposedException(nameof(PlotWorkerPool));
        Volatile.Write(ref _poolGone, gone);
        Interlocked.CompareExchange(ref _fault, gone, null);
        Withdraw();
        _completion.TrySetException(gone);
        EndWait(gone);
    }

    private sealed class WorkItem(WorkerIndex<TSnapshot, TBuild, TJob> index) : PoolWork
    {
        internal override void OnPoolDisposed() => index.OnPoolDisposed();

        // The pool waits for the unit in flight: one that writes the copy stops at its next check, as for Dispose.
        // A worker that puts a build here afterwards reads the pool's flag after it (RunJob).
        internal override void OnPoolDisposing() => Volatile.Read(ref index._build)?.Stop();

        private protected override int TryTake(bool requestedOnly) => index.TryTake(requestedOnly);

        private protected override void Build(int chunk) => index.RunJob(chunk);
    }
}
