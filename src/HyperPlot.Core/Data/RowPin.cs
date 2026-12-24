namespace HyperPlot;

/// <summary>
/// A counter of rows of a reader's own, which holds the chunks of the rows it covers (design §3.5 "行を捨てる表"): the writer
/// does not free them until the pin moves past them or is released, nor does the table's Dispose. Over a table that keeps every
/// row it holds the memory as a whole.
/// </summary>
/// <remarks>
/// One thread moves a pin, and only while nothing else reads through it. Those that read beside its owner, a layer's plan or
/// a making, retain it, and the last release lets the chunks go. Moving and releasing wait for nothing and allocate nothing.
/// </remarks>
internal sealed class RowPin : RowCounter, IDisposable
{
    // The chunks held: [_low, _high).
    private int _low;
    private int _high;
    private int _owners = 1;

    /// <summary>Initializes a new instance of the <see cref="RowPin"/> class at the newest rows of a table's counter.</summary>
    public RowPin(RowCounter table)
        : base(0, table.Kept, table.Memory)
    {
        Memory?.Use();
        _ = MoveToNewest(table);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RowPin"/> class at a count of rows of a table's counter or pin, whose chunks
    /// another pin holds now.
    /// </summary>
    public RowPin(RowCounter table, long rows)
        : base(0, table.Kept, table.Memory)
    {
        Memory?.Use();
        try
        {
            MoveTo(rows);
        }
        catch
        {
            Memory?.Leave();
            throw;
        }
    }

    /// <summary>Moves the pin to the newest rows of its table, and returns their count.</summary>
    public long MoveToNewest(RowCounter table)
    {
        while (true)
        {
            // A chunk of the count is refused only when the writer freed it, which it does for a newer count: the one read
            // again covers it, so each turn follows a chunk's worth of appended rows.
            var rows = table.Count;
            if (TryMove(rows))
            {
                return rows;
            }
        }
    }

    /// <summary>Moves the pin to a count of rows whose chunks this pin or another holds now.</summary>
    public void MoveTo(long rows)
    {
        if (!TryMove(rows))
        {
            throw new InvalidOperationException($"The chunks of the newest rows of {rows} are not all there: no pin held them.");
        }
    }

    /// <summary>Adds an owner, while the pin has one that does not leave meanwhile.</summary>
    /// <exception cref="InvalidOperationException">The last owner left: the chunks are not held, and would be let go twice.</exception>
    public void Retain()
    {
        if (Interlocked.Increment(ref _owners) <= 1)
        {
            _ = Interlocked.Decrement(ref _owners);
            throw new InvalidOperationException("The pin was released: its rows may be gone.");
        }
    }

    /// <summary>Takes an owner away; with the last one the chunks go.</summary>
    public void Release()
    {
        if (Interlocked.Decrement(ref _owners) == 0)
        {
            Kept?.Drop(_low, _high, 0, 0);
            Memory?.Leave();
        }
    }

    /// <summary>Takes the maker's ownership away, as <see cref="Release"/> does: for a pin of one block of code.</summary>
    public void Dispose() => Release();

    private bool TryMove(long rows)
    {
        if (Kept is { } kept)
        {
            var (low, high) = kept.ChunksOf(rows);
            if ((low, high) != (_low, _high))
            {
                if (!kept.TryHold(low, high, _low, _high))
                {
                    return false;
                }

                kept.Drop(_low, _high, low, high);
                (_low, _high) = (low, high);
            }
        }

        Count = rows;
        return true;
    }
}
