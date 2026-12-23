namespace HyperPlot;

/// <summary>
/// One build of an index by the workers (design §3.4 "構築の段", "状態"): the units of its stages, the groups that hand the
/// units to the workers, and the single jobs between the stages. A type of index adds its work areas and what its stages
/// made so far.
/// </summary>
/// <typeparam name="TJob">The jobs of the build.</typeparam>
/// <remarks>
/// A job enters the build before it reads anything of it and leaves it at its end. A stopped build is freed when the last
/// job has left, so the job that fails a build does not free the counters under the unit of another worker.
/// </remarks>
internal abstract class IndexBuild<TJob>
    where TJob : struct, Enum
{
    /// <summary>The number of groups of units: at most this many workers build one index at a time.</summary>
    private protected const int Groups = SpatialIndexTuning.GroupCount;

    private readonly Group[] _groups = new Group[Groups];
    private long _remaining;
    private int _single;

    // A stage whose units any worker takes next (BeginSharedUnits).
    private bool _shared;
    private long _sharedNext;
    private long _sharedCount;

    // The job that makes the build is in it from the start.
    private int _active = 1;
    private int _stopped;
    private int _freed;

    /// <summary>Initializes a new instance of the <see cref="IndexBuild{TJob}"/> class.</summary>
    /// <param name="sequence">The number of the build among the builds of the index.</param>
    private protected IndexBuild(long sequence)
    {
        Sequence = sequence;
        for (var group = 0; group < Groups; group++)
        {
            _groups[group] = new Group();
        }
    }

    /// <summary>Gets the number of the build among the builds of the index: the upper bits of the state of the index while the build runs.</summary>
    public long Sequence { get; }

    /// <summary>Gets or sets the versions of the columns when the build began, in the order the index has them.</summary>
    public long[] Versions { get; set; } = [];

    /// <summary>Gets the first row the build reads.</summary>
    public long Start { get; private set; }

    /// <summary>Gets the row after the last row the build reads.</summary>
    public long End { get; private set; }

    /// <summary>Gets the number of units: the rows from <see cref="Start"/> to <see cref="End"/> cut at the multiples of the rows of a unit.</summary>
    public long UnitCount { get; private set; }

    /// <summary>Gets what the units do now.</summary>
    public TJob UnitJob { get; private set; }

    /// <summary>Gets the single job that follows the units, or that is queued now.</summary>
    public TJob SingleJob { get; private set; }

    /// <summary>Gets a value indicating whether the build has ended, failed, or been withdrawn: no job starts in it any more.</summary>
    public bool IsStopped => Volatile.Read(ref _stopped) != 0;

    /// <summary>Gets or sets a value indicating whether the build made the index complete. Only the last job of the build, which publishes the density tiles, writes it.</summary>
    public bool Completed { get; set; }

    /// <summary>Gets the most rows of a unit.</summary>
    private protected int UnitLength => (int)Math.Min(RowsPerUnit, End - Start);

    private int RowsPerUnit { get; set; }

    private long FirstUnit { get; set; }

    /// <summary>Cuts the rows into units and gives each group its run of units (design §3.4: group i has the units ⌊i × U / 8⌋ to ⌊(i + 1) × U / 8⌋ − 1).</summary>
    /// <param name="start">The first row.</param>
    /// <param name="end">The row after the last row: no less than <paramref name="start"/>.</param>
    /// <param name="rowsPerUnit">The rows of a unit: a power of two no greater than a chunk.</param>
    public void Lay(long start, long end, int rowsPerUnit)
    {
        // Nothing is taken while the ends of the groups are written (see Group.Next).
        foreach (var cursor in _groups)
        {
            Volatile.Write(ref cursor.Next, long.MaxValue);
        }

        Start = start;
        End = end;
        RowsPerUnit = rowsPerUnit;
        FirstUnit = start / rowsPerUnit;
        UnitCount = end > start ? ((end - 1) / rowsPerUnit) - FirstUnit + 1 : 0;
        for (var group = 0; group < Groups; group++)
        {
            var cursor = _groups[group];
            cursor.Begin = (long)((Int128)group * UnitCount / Groups);
            cursor.End = (long)((Int128)(group + 1) * UnitCount / Groups);

            // Nothing is taken until a stage begins.
            Volatile.Write(ref cursor.Next, cursor.End);
        }
    }

    /// <summary>Returns the rows of a unit.</summary>
    /// <param name="unit">The unit, from 0.</param>
    /// <returns>The first row and the number of rows, which lie in one chunk.</returns>
    public (long First, int Count) RowsOf(long unit)
    {
        var first = Math.Max(Start, (FirstUnit + unit) * RowsPerUnit);
        var last = Math.Min(End, (FirstUnit + unit + 1) * RowsPerUnit);
        return (first, (int)(last - first));
    }

    /// <summary>Enters the build, as every job does before it reads the build.</summary>
    /// <returns><see langword="false"/> when the build is stopped: the caller has left it again and does nothing.</returns>
    public bool Enter()
    {
        Interlocked.Increment(ref _active);
        if (IsStopped)
        {
            Leave();
            return false;
        }

        return true;
    }

    /// <summary>Leaves the build. The last job to leave a stopped build frees it.</summary>
    public void Leave()
    {
        if (Interlocked.Decrement(ref _active) == 0 && IsStopped)
        {
            Free();
        }
    }

    /// <summary>Stops the build: no job starts in it any more.</summary>
    /// <returns>Whether this call stopped it.</returns>
    public bool Stop() => Interlocked.Exchange(ref _stopped, 1) == 0;

    /// <summary>Frees what the build owns and no snapshot has taken. Only the first call does it. No job is in the build.</summary>
    public void Free()
    {
        if (Interlocked.Exchange(ref _freed, 1) == 0)
        {
            FreeCore();
        }
    }

    /// <summary>
    /// Begins a stage of units, or, when the build has no unit, queues the single job that follows the stage (design §3.4
    /// rule 1). The caller is the one job that runs in the build, and this is the last thing it does to the build.
    /// </summary>
    /// <param name="units">What the units do.</param>
    /// <param name="next">The single job that follows the last unit.</param>
    public void BeginUnits(TJob units, TJob next)
    {
        UnitJob = units;
        SingleJob = next;
        if (UnitCount == 0)
        {
            Volatile.Write(ref _single, 1);
            return;
        }

        // The count is there before a group has a unit to take, so that no unit ends before it.
        Volatile.Write(ref _remaining, UnitCount);
        foreach (var group in _groups)
        {
            Volatile.Write(ref group.Next, group.Begin);
        }
    }

    /// <summary>
    /// Begins a stage whose units have no order: the group a worker takes is only its work area, and each worker takes the
    /// next unit, so that units of unequal sizes end together. A build that has begun one begins no stage of
    /// <see cref="BeginUnits"/> after it. The caller is the one job that runs in the build, and this is the last thing it
    /// does to the build.
    /// </summary>
    /// <param name="units">What the units do.</param>
    /// <param name="count">The number of units.</param>
    /// <param name="next">The single job that follows the last unit.</param>
    public void BeginSharedUnits(TJob units, long count, TJob next)
    {
        UnitJob = units;
        SingleJob = next;
        if (count == 0)
        {
            Volatile.Write(ref _single, 1);
            return;
        }

        // Nothing is taken while the count of the stage is written: a worker reads the next unit before the count.
        Volatile.Write(ref _sharedNext, long.MaxValue);
        Volatile.Write(ref _sharedCount, count);
        Volatile.Write(ref _remaining, count);
        Volatile.Write(ref _shared, true);
        Volatile.Write(ref _sharedNext, 0);
    }

    /// <summary>Queues a single job. The caller is the one job that runs in the build, and this is the last thing it does to the build.</summary>
    /// <param name="job">The single job.</param>
    public void QueueSingle(TJob job)
    {
        SingleJob = job;
        Volatile.Write(ref _single, 1);
    }

    /// <summary>Takes the queued single job.</summary>
    /// <returns>Whether the caller has it.</returns>
    public bool TryTakeSingle() => Volatile.Read(ref _single) != 0 && Interlocked.CompareExchange(ref _single, 0, 1) == 1;

    /// <summary>Takes a group that has a unit left and that no worker has (design §3.4: one worker at a time runs the units of a group, in the order of the rows).</summary>
    /// <returns>The group, or −1.</returns>
    public int TryTakeGroup()
    {
        if (Volatile.Read(ref _shared))
        {
            return TryTakeShared();
        }

        for (var group = 0; group < Groups; group++)
        {
            var cursor = _groups[group];
            if (Volatile.Read(ref cursor.Next) < cursor.End && Interlocked.CompareExchange(ref cursor.Busy, 1, 0) == 0)
            {
                // Another worker may have run the last unit of the group between the read and the flag.
                if (Volatile.Read(ref cursor.Next) < cursor.End)
                {
                    return group;
                }

                Volatile.Write(ref cursor.Busy, 0);
            }
        }

        return -1;
    }

    /// <summary>Returns the next unit of a group the caller has taken.</summary>
    /// <param name="group">The group.</param>
    /// <returns>The unit.</returns>
    public long NextUnit(int group) => _shared ? _groups[group].Shared : Volatile.Read(ref _groups[group].Next);

    /// <summary>Ends the unit of a group the caller has taken, gives the group back, and queues the single job after the last unit of the stage.</summary>
    /// <param name="group">The group.</param>
    /// <returns>Whether it was the last unit of the stage.</returns>
    public bool EndUnit(int group)
    {
        var cursor = _groups[group];
        if (!_shared)
        {
            Volatile.Write(ref cursor.Next, cursor.Next + 1);
        }

        Volatile.Write(ref cursor.Busy, 0);
        if (Interlocked.Decrement(ref _remaining) != 0)
        {
            return false;
        }

        Volatile.Write(ref _single, 1);
        return true;
    }

    /// <summary>
    /// Cuts the units of one level of tiles into the groups: each group has whole tiles (design §3.4 "密度タイル"). The caller
    /// is the one job that runs in the build, and no unit is left to take.
    /// </summary>
    /// <param name="levels">The tiles, after a level of them began.</param>
    public void LayLevel(TileLevels levels)
    {
        Span<long> starts = stackalloc long[Groups + 1];
        for (var group = 0; group <= Groups; group++)
        {
            starts[group] = levels.GroupStart(group);
        }

        LayGroups(levels.UnitCount, starts);
    }

    /// <summary>Frees what the build owns and no snapshot has taken. Called once.</summary>
    private protected abstract void FreeCore();

    /// <summary>Returns whether a group has a unit of the rows.</summary>
    /// <param name="group">The group.</param>
    /// <returns>Whether the group has a unit.</returns>
    private protected bool HasUnits(int group) => _groups[group].End > _groups[group].Begin;

    /// <summary>
    /// Cuts the units of a stage that are not units of the rows into the groups. The caller is the one job that runs in the
    /// build, and no unit is left to take.
    /// </summary>
    /// <param name="count">The number of units.</param>
    /// <param name="starts">The first unit of each group, and the number of units after the last group's.</param>
    private protected void LayGroups(long count, ReadOnlySpan<long> starts)
    {
        // Nothing is taken while the ends of the groups are written (see Group.Next).
        foreach (var cursor in _groups)
        {
            Volatile.Write(ref cursor.Next, long.MaxValue);
        }

        UnitCount = count;
        for (var group = 0; group < Groups; group++)
        {
            _groups[group].Begin = starts[group];
            _groups[group].End = starts[group + 1];
        }
    }

    private int TryTakeShared()
    {
        for (var group = 0; group < Groups; group++)
        {
            var cursor = _groups[group];
            if (Volatile.Read(ref cursor.Busy) != 0 || Interlocked.CompareExchange(ref cursor.Busy, 1, 0) != 0)
            {
                continue;
            }

            // The next unit is read before the count, which BeginSharedUnits writes while no unit is below it.
            var unit = Volatile.Read(ref _sharedNext);
            while (unit < Volatile.Read(ref _sharedCount))
            {
                var was = Interlocked.CompareExchange(ref _sharedNext, unit + 1, unit);
                if (was == unit)
                {
                    cursor.Shared = unit;
                    return group;
                }

                unit = was;
            }

            Volatile.Write(ref cursor.Busy, 0);
            return -1;
        }

        return -1;
    }

    private sealed class Group
    {
        public long Begin;
        public long End;

        // A group has a unit to take while Next is less than End. The build is visible to the workers before its rows
        // are cut into units, so Next starts above every End: a worker that looks at the group while Lay writes it
        // finds nothing to take.
        public long Next = long.MaxValue;
        public int Busy;

        // The unit of a shared stage that the worker of the group has.
        public long Shared;
    }
}
