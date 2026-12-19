namespace HyperPlot;

/// <summary>
/// How a categories' worker pass splits its chunks (design §5.5.3 "なめ方", Issue #798 Decision 1): into a fixed number of
/// groups, runs of chunks, each a job that writes one part of a cell a category, the parts joined in their order at the end.
/// The work is O(N + groups × cells), not O(chunks × cells).
/// </summary>
internal static class CategoryGroups
{
    /// <summary>The bytes the parts of a pass take together at most, unless one part alone is larger.</summary>
    internal const long PartBytes = 256L << 20;

    /// <summary>The most groups a pass has.</summary>
    internal const int MaxGroups = 8;

    /// <summary>
    /// Returns the number of groups: as many parts as <see cref="PartBytes"/> holds, from 1 to <see cref="MaxGroups"/>, a
    /// number of the cells only, and no more than the chunks.
    /// </summary>
    /// <param name="cells">The cells of a part.</param>
    /// <param name="cellBytes">The bytes of a cell.</param>
    /// <param name="chunks">The chunks the pass reads: 1 or more.</param>
    internal static int Count(long cells, int cellBytes, int chunks) =>
        (int)Math.Min(Math.Clamp(PartBytes / Math.Max(cells * cellBytes, 1), 1, MaxGroups), Math.Max(chunks, 1));

    /// <summary>Returns group <paramref name="group"/>'s chunks of <paramref name="groups"/>, [First, End) of the pass's chunks.</summary>
    internal static (int First, int End) Chunks(int group, int groups, int firstChunk, int endChunk)
    {
        var chunks = (long)(endChunk - firstChunk);
        return (firstChunk + (int)(group * chunks / groups), firstChunk + (int)((group + 1) * chunks / groups));
    }
}
