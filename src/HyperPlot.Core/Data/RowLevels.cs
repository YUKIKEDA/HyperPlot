using System.Runtime.ExceptionServices;

namespace HyperPlot;

/// <summary>
/// The levels that a grid of a column's rows is reduced to, and how they follow the column (design §3.7, §13.5): the
/// workers write them, an update rewrites only what the changed chunks reach, a frame looks at the update without waiting,
/// and the memory is freed once nothing writes it. The mipmap of a raster (row G9) and the levels of a surface (row K4)
/// share it.
/// </summary>
internal abstract class RowLevels : IDisposable
{
    private readonly Column _column;
    private readonly long _rowElements;
    private readonly long[] _seenGenerations;
    private readonly long[] _readGenerations;
    private readonly Lock _gate = new();

    // The update running (row W1b3): a chain of passes on the workers, which the frames look at without waiting, and the
    // rows of the column it was started for.
    private Task? _running;
    private (int Low, int High) _rows;
    private object? _seenInput;
    private object? _readInput;
    private long _faultVersion;
    private bool _disposed;
    private bool _ended;
    private int _freeing;
    private bool _freed;

    /// <summary>Initializes a new instance of the <see cref="RowLevels"/> class.</summary>
    /// <param name="column">The column whose rows the levels are made of.</param>
    /// <param name="rowElements">The elements of one row.</param>
    private protected RowLevels(Column column, long rowElements)
    {
        _column = column;
        _rowElements = rowElements;
        _seenGenerations = new long[column.ChunkCount];
        _readGenerations = new long[column.ChunkCount];
        Array.Fill(_seenGenerations, -1);
    }

    /// <summary>Gets a value indicating whether the levels' memory has been freed. Tests only.</summary>
    public bool Freed => Volatile.Read(ref _freed);

    /// <summary>
    /// Gets or sets an action an update runs as it ends, after it has looked whether the levels were disposed and before its
    /// task completes. Tests only.
    /// </summary>
    public Action? OnEnding { get; set; }

    /// <summary>Gets the number of updates started. Tests only.</summary>
    public int UpdatesStarted { get; private set; }

    /// <summary>Gets a value indicating whether every level has been made once: the grid can be drawn (row W1b3).</summary>
    public bool Built { get; private set; }

    /// <summary>
    /// Gets a value indicating whether an update runs (row W1b3): its levels are being written over, so that none of their
    /// tiles is sent (design §5.5.3, Issue #314 Decisions 2 and 3).
    /// </summary>
    public bool Updating => _running is not null;

    /// <summary>
    /// Gets the exception of the last update that failed, or null (Issue #314 Decision 4): its chunks are made again when the
    /// column's version or the input moves.
    /// </summary>
    public Exception? Fault { get; private set; }

    /// <summary>
    /// Gets or sets what the levels are made with besides the column, compared by reference: an update starts when it is
    /// another object. Null when there is nothing.
    /// </summary>
    private protected object? Input { get; set; }

    /// <summary>Gets a value indicating whether the levels were disposed: an update that runs stops at its next look.</summary>
    private protected bool Stopping => Volatile.Read(ref _disposed);

    /// <summary>
    /// Brings the levels toward the column's current chunks, on the plan's thread (design §3.7, row W1b3): takes an update
    /// that ended, and starts one over the chunks whose generation moved, on the workers, unless the last one failed at the
    /// column's version. A render that waits waits for the update, and throws its failure.
    /// </summary>
    private protected void Follow(PlotWorkerPool pool, bool wait)
    {
        Take();
        if (_running is null && !(Fault is not null && _faultVersion == _column.Version && ReferenceEquals(_readInput, Input)))
        {
            Start(pool);
        }

        if (wait && _running is { } running)
        {
            try
            {
                running.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // Taken below, as the frames take it: a failure, or a cancellation if one is ever added, becomes the
                // levels' fault.
            }

            Take();
        }

        if (wait && Fault is { } fault)
        {
            ExceptionDispatchInfo.Throw(fault);
        }
    }

    /// <summary>
    /// Frees the levels; an update that runs keeps them until it ends, and nothing waits for it (Issue #314 Decision 5).
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // An update that has not ended frees the levels itself; one that has ended, its task complete or not, leaves them
            // here (PR #320 review: the task completes after its finally has looked).
            Volatile.Write(ref _disposed, true);
            if (_running is not null && !_ended)
            {
                return;
            }
        }

        Free();
    }

    /// <summary>Frees the levels' native memory, once.</summary>
    private protected abstract void FreeLevels();

    /// <summary>Returns the column's generation of a chunk, which moves with each Invalidate over it.</summary>
    private protected abstract long GenerationOf(int chunk);

    /// <summary>
    /// Writes what the column's changed rows reach, on the workers, and returns early when <see cref="Stopping"/>. The rows
    /// are empty, <paramref name="high"/> below <paramref name="low"/>, when only the input is another one.
    /// </summary>
    private protected abstract Task Write(PlotWorkerPool pool, int low, int high);

    /// <summary>Makes what <see cref="Write"/> wrote for the same rows visible, on the plan's thread.</summary>
    private protected abstract void Publish(int low, int high);

    /// <summary>
    /// Starts an update over the chunks whose generation moved: reads their generations now, and records them only once
    /// every level is written (Issue #314 Decision 4).
    /// </summary>
    private void Start(PlotWorkerPool pool)
    {
        var (low, high) = (int.MaxValue, -1);
        for (var chunk = 0; chunk < _seenGenerations.Length; chunk++)
        {
            var generation = GenerationOf(chunk);
            _readGenerations[chunk] = generation;
            if (generation == _seenGenerations[chunk])
            {
                continue;
            }

            var start = (long)chunk << Column.ChunkShift;
            var end = Math.Min(_column.Length, start + Column.ChunkLength);
            low = Math.Min(low, (int)(start / _rowElements));
            high = Math.Max(high, (int)((end - 1) / _rowElements));
        }

        if (high < 0 && ReferenceEquals(_seenInput, Input))
        {
            Built = true;
            return;
        }

        // A failed update may leave parts made with its own input, so that no input counts as seen until one succeeds.
        (_rows, _faultVersion, _readInput, _seenInput, Fault) = ((low, high), _column.Version, Input, null, null);
        lock (_gate)
        {
            _ended = false;
        }

        UpdatesStarted++;
        _running = Run(pool, low, high);
    }

    private async Task Run(PlotWorkerPool pool, int low, int high)
    {
        try
        {
            if (!Stopping)
            {
                await Write(pool, low, high).ConfigureAwait(false);
            }
        }
        finally
        {
            bool free;
            lock (_gate)
            {
                _ended = true;
                free = _disposed;
            }

            OnEnding?.Invoke();
            if (free)
            {
                Free();
            }
        }
    }

    /// <summary>
    /// Takes an update that ended (row W1b3): records the generations it read and publishes what it wrote, or keeps its
    /// failure for the column's version it started at.
    /// </summary>
    private void Take()
    {
        if (_running is not { IsCompleted: true } done)
        {
            return;
        }

        _running = null;
        if (done.Exception is { } failed)
        {
            Fault = failed.InnerException ?? failed;
            return;
        }

        Array.Copy(_readGenerations, _seenGenerations, _seenGenerations.Length);
        _seenInput = _readInput;
        Publish(_rows.Low, _rows.High);
        Built = true;
    }

    private void Free()
    {
        if (Interlocked.Exchange(ref _freeing, 1) == 0)
        {
            FreeLevels();
            Volatile.Write(ref _freed, true);
        }
    }
}
