namespace HyperPlot;

/// <summary>A run of elements in the copy of an <see cref="ElementSnapshot"/> that a query gathered (design §3.4 "要素の索引").</summary>
/// <param name="First">The position of the first element.</param>
/// <param name="Count">The number of elements.</param>
/// <param name="Inside">
/// Whether every element of the run has a point in the view. When <see langword="false"/>, the reader tests each element
/// (<see cref="ElementHit"/>).
/// </param>
internal readonly record struct ElementRange(long First, long Count, bool Inside);
