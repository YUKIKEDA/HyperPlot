namespace HyperPlot;

/// <summary>
/// Who still uses the memory of a table that grows (design §3.5): the table until it is disposed, and each
/// <see cref="RowPin"/> until its last release. The last one frees it, on whatever thread that is.
/// </summary>
/// <remarks>
/// A plan is disposed without waiting for what it is making (Issue #297 Decision 8), so that a worker may read the columns
/// after the renderer, and then the table, were disposed.
/// </remarks>
/// <param name="free">Frees the memory: called once, when nothing uses it.</param>
internal sealed class TableMemory(Action free)
{
    private int _users = 1;

    /// <summary>Adds a user.</summary>
    /// <exception cref="ObjectDisposedException">The table was disposed and its memory freed.</exception>
    public void Use()
    {
        var users = Volatile.Read(ref _users);
        while (users > 0)
        {
            var seen = Interlocked.CompareExchange(ref _users, users + 1, users);
            if (seen == users)
            {
                return;
            }

            users = seen;
        }

        throw new ObjectDisposedException(nameof(AppendableTable));
    }

    /// <summary>Takes a user away, and frees the memory with the last one.</summary>
    public void Leave()
    {
        if (Interlocked.Decrement(ref _users) == 0)
        {
            free();
        }
    }
}
