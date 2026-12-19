namespace HyperPlot;

/// <summary>
/// How a categories' worker pass splits its chunks (design §5.5.3 "なめ方", Issue #798 Decisions 1 and 4): into a number of
/// groups set by the cells and the pool's workers, runs of chunks, each a job that writes one part of a cell a category, the parts joined in their order at the end.
/// The work is O(N + groups × cells), not O(chunks × cells).
/// </summary>
internal static class CategoryGroups
{
    /// <summary>The bytes the parts of a pass take together at most, unless one part alone is larger.</summary>
    internal const long PartBytes = 256L << 20;

    /// <summary>
    /// Returns the number of groups: as many parts as <see cref="PartBytes"/> holds, from 1 to <paramref name="most"/>, and
    /// no more than the chunks. The passes of first, last, least, and greatest add no sums, so their result does not depend
    /// on the groups and their most is the pool's workers (Issue #798 Decision 4), not the 8 that fixes the order of sums.
    /// </summary>
    /// <param name="cells">The cells of a part.</param>
    /// <param name="cellBytes">The bytes of a cell.</param>
    /// <param name="chunks">The chunks the pass reads.</param>
    /// <param name="most">The most groups: the pool's workers, 1 or more.</param>
    internal static int Count(long cells, int cellBytes, int chunks, int most) =>
        (int)Math.Min(Math.Clamp(PartBytes / Math.Max(cells * cellBytes, 1), 1, Math.Max(most, 1)), Math.Max(chunks, 1));

    /// <summary>Returns group <paramref name="group"/>'s chunks of <paramref name="groups"/>, [First, End) of the pass's chunks.</summary>
    internal static (int First, int End) Chunks(int group, int groups, int firstChunk, int endChunk)
    {
        var chunks = (long)(endChunk - firstChunk);
        return (firstChunk + (int)(group * chunks / groups), firstChunk + (int)((group + 1) * chunks / groups));
    }
}
