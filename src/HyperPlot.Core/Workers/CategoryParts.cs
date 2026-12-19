namespace HyperPlot;

/// <summary>
/// How many parts a categories' worker pass has (design §5.5.3 "なめ方", Issue #798 Decision 7): one part of a cell a
/// category for each job, as many jobs as the pool's workers unless the parts' bytes or the chunks are fewer. Each job takes
/// the next chunk of the pass while one is left and adds it into its own part, and the parts are joined at the end. The work
/// is O(N + parts × cells), not O(chunks × cells).
/// </summary>
internal static class CategoryParts
{
    /// <summary>The bytes the parts of a pass take together at most, unless one part alone is larger: 268,435,456 B (256 MiB).</summary>
    internal const long PartBytes = 256L << 20;

    /// <summary>
    /// Returns the number of parts: as many as <see cref="PartBytes"/> holds, from 1 to <paramref name="most"/>, and no more
    /// than the chunks. The passes of first, last, least, and greatest add no sums, so their result does not depend on which
    /// part a chunk went to, and their most is the pool's workers (Issue #798 Decisions 4 and 7).
    /// </summary>
    /// <param name="cells">The cells of a part.</param>
    /// <param name="cellBytes">The bytes of a cell.</param>
    /// <param name="chunks">The chunks the pass reads.</param>
    /// <param name="most">The most parts: the pool's workers, 1 or more.</param>
    internal static int Count(long cells, int cellBytes, int chunks, int most) =>
        (int)Math.Min(Math.Clamp(PartBytes / Math.Max(cells * cellBytes, 1), 1, Math.Max(most, 1)), Math.Max(chunks, 1));
}
