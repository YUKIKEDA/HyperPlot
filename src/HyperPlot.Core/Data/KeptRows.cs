namespace HyperPlot;

/// <summary>
/// How many rows a table that grows keeps, and which of its chunks its readers hold (design §3.5 "行を捨てる表"). The table's
/// writer frees a chunk only when no reader holds it; neither waits for the other.
/// </summary>
/// <remarks>
/// <para>
/// A chunk has one number: how many readers hold it, or <see cref="Freed"/>. A reader adds one before it reads and takes it
/// away after its last read; the writer changes 0 to <see cref="Freed"/> before it uses the memory again. Both are atomic on
/// the same number, so one of the two fails: a reader that is refused reads the table's count again, and a writer that is
/// refused leaves the chunk to a later append and takes other memory.
/// </para>
/// <para>The members under "the writer's" are the table's writer's alone; the others are any thread's.</para>
/// </remarks>
internal sealed class KeptRows(long capacity)
{
    private const int Freed = -1;

    // The chunks not freed, in ascending order. Replaced as a whole by the writer, before the count that covers a new one.
    private Group[] _groups = [];

    /// <summary>Gets the number of chunks not freed. Tests only.</summary>
    public int ChunkCount => Volatile.Read(ref _groups).Length;

    /// <summary>Returns the first row that is kept at a count of rows.</summary>
    public long FirstOf(long count) => Math.Max(0, count - capacity);

    /// <summary>Returns the chunks [Low, High) that the rows kept at a count lie in.</summary>
    public (int Low, int High) ChunksOf(long count) =>
        ((int)(FirstOf(count) >> Column.ChunkShift), (int)((count + Column.ChunkLength - 1) >> Column.ChunkShift));

    /// <summary>
    /// Holds each of the chunks [low, high) that is not in [heldLow, heldHigh), which the caller holds already. Returns false,
    /// holding none of them, when one was freed.
    /// </summary>
    public bool TryHold(int low, int high, int heldLow, int heldHigh)
    {
        var groups = Volatile.Read(ref _groups);
        for (var chunk = low; chunk < high; chunk++)
        {
            if (chunk >= heldLow && chunk < heldHigh)
            {
                continue;
            }

            var at = ChunkList.Find(groups, chunk);
            if (at < 0 || !groups[at].TryHold())
            {
                Drop(low, chunk, heldLow, heldHigh);
                return false;
            }
        }

        return true;
    }

    /// <summary>Lets each of the chunks [low, high) go that is not in [keptLow, keptHigh). The caller holds them.</summary>
    public void Drop(int low, int high, int keptLow, int keptHigh)
    {
        // A chunk that is held stays in the list.
        var groups = Volatile.Read(ref _groups);
        for (var chunk = low; chunk < high; chunk++)
        {
            if (chunk < keptLow || chunk >= keptHigh)
            {
                groups[ChunkList.Find(groups, chunk)].Drop();
            }
        }
    }

    /// <summary>
    /// The writer's: takes a chunk that lies whole below the rows kept at the committed count and that no reader holds, so that
    /// its memory may be used again; false when there is none.
    /// </summary>
    public bool TryFree(long committed, out int chunk)
    {
        var low = ChunksOf(committed).Low;
        for (var i = 0; i < _groups.Length && _groups[i].Index < low; i++)
        {
            if (_groups[i].TryFree())
            {
                chunk = _groups[i].Index;
                Volatile.Write(ref _groups, ChunkList.Without(_groups, i));
                return true;
            }
        }

        chunk = 0;
        return false;
    }

    /// <summary>The writer's: adds the chunks of the rows kept at a count that are not there yet, before the count is published.</summary>
    public void Reserve(long count)
    {
        var (low, high) = ChunksOf(count);
        var from = _groups.Length == 0 ? low : Math.Max(low, _groups[^1].Index + 1);
        if (from < high)
        {
            Volatile.Write(ref _groups, [.. _groups, .. Enumerable.Range(from, high - from).Select(chunk => new Group(chunk))]);
        }
    }

    /// <summary>The writer's: removes the chunks past the committed rows, which no reader's count covers.</summary>
    public void Rollback(long committed)
    {
        var high = ChunksOf(committed).High;
        if (_groups.Length > 0 && _groups[^1].Index >= high)
        {
            Volatile.Write(ref _groups, [.. _groups.Where(group => group.Index < high)]);
        }
    }

    /// <summary>The readers of one chunk of rows, in every column of the table.</summary>
    private sealed class Group(int index) : IChunkOfRows
    {
        private int _readers;

        public int Index => index;

        public bool TryHold()
        {
            var readers = Volatile.Read(ref _readers);
            while (readers != Freed)
            {
                var seen = Interlocked.CompareExchange(ref _readers, readers + 1, readers);
                if (seen == readers)
                {
                    return true;
                }

                readers = seen;
            }

            return false;
        }

        public void Drop() => _ = Interlocked.Decrement(ref _readers);

        public bool TryFree() => Interlocked.CompareExchange(ref _readers, Freed, 0) == 0;
    }
}
