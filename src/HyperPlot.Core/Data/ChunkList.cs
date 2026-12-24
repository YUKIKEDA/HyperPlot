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
    public static int Find(ChunkOfRows[] chunks, int index)
    {
        var last = chunks.Length - 1;
        if (last >= 0)
        {
            var at = last - (chunks[last].Index - index);
            if ((uint)at <= (uint)last && chunks[at].Index == index)
            {
                return at;
            }
        }

        return Search(chunks, index);
    }

    /// <summary>Returns a list without the item at a position.</summary>
    public static T[] Without<T>(T[] chunks, int at) => [.. chunks[..at], .. chunks[(at + 1)..]];

    private static int Search(ChunkOfRows[] chunks, int index)
    {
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
