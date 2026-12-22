namespace HyperPlot;

/// <summary>What a query of an <see cref="ElementSnapshot"/> found (design §3.4 "要素の索引").</summary>
/// <param name="Elements">The elements counted: no fewer than those in view, or exactly those.</param>
/// <param name="IsOverLimit">
/// Whether the count passed the query's limit. The query stopped there, so <paramref name="Elements"/> is not the whole
/// count and the ranges do not hold every element in view.
/// </param>
/// <param name="Ranges">The number of ranges gathered, which may be greater than the room for them.</param>
/// <param name="Cells">The number of cells the query looked at.</param>
/// <param name="Tested">The number of elements the query tested one by one.</param>
internal readonly record struct ElementCount(long Elements, bool IsOverLimit, int Ranges, long Cells, long Tested);
