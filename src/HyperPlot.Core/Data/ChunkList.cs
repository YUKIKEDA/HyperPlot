using System.Runtime.CompilerServices;

namespace HyperPlot;

/// <summary>What has the number of a chunk of a table's rows (design §3.5), counted from the table's first row ever.</summary>
/// <remarks>A class, not an interface: a frame reads the number with each value it looks up, which must not be a dispatched call.</remarks>
internal abstract class ChunkOfRows(int index)
{
    /// <summary>Gets the chunk's number.</summary>
    public int Index { get; } = index;
}

/// <summary>
/// Lists of chunks in ascending order (design §3.5). A table that keeps every row has them all, each at its number; one that
/// drops rows has the newest ones, side by side at the end, and before them those a reader still holds.
/// </summary>
internal static class ChunkList
{
    /// <summary>Returns the position of a chunk in a list, or -1. Reads two items when the chunk is one of a table's newest rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Find(ChunkOfRows[] chunks, int index) =>
        (uint)index < (uint)chunks.Length && chunks[index].Index == index ? index : FindMoved(chunks, index);

    /// <summary>Returns a list without the item at a position.</summary>
    public static T[] Without<T>(T[] chunks, int at) => [.. chunks[..at], .. chunks[(at + 1)..]];

    private static int FindMoved(ChunkOfRows[] chunks, int index)
    {
        if (chunks.Length == 0)
        {
            return -1;
        }

        var at = chunks.Length - 1 - ((long)chunks[^1].Index - index);
        if ((ulong)at < (ulong)chunks.Length && chunks[at].Index == index)
        {
            return (int)at;
        }

        var (low, high) = (0, chunks.Length);
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (chunks[middle].Index < index)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low < chunks.Length && chunks[low].Index == index ? low : -1;
    }
}
