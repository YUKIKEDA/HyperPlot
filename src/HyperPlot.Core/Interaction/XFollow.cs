namespace HyperPlot.Interaction;

/// <summary>
/// What an x axis with no view of its own shows while its plot's data grow (design §6.2 "追従", requirement P-7, row C4b): all
/// the data, a width of x at their end, or the latest rows. <see cref="ViewOperations.SetFollow"/> takes it. The default value is
/// <see cref="Full"/>.
/// </summary>
public readonly record struct XFollow
{
    private XFollow(double width, long rows) => (Width, Rows) = (width, rows);

    /// <summary>Gets the following of the full range: the axis widens to the data, and to round ticks when its scale asks for nice.</summary>
    public static XFollow Full => default;

    /// <summary>Gets the width of x shown, in the units of the x column; 0 when no width was given.</summary>
    public double Width { get; }

    /// <summary>Gets the number of rows shown; 0 when no number was given.</summary>
    public long Rows { get; }

    /// <summary>
    /// Returns the following of the latest width of x: from the greatest x drawn less <paramref name="width"/> to the greatest x.
    /// The range is that wide from the second row on, wider than the data while they are short, and takes no nice.
    /// </summary>
    /// <param name="width">
    /// The width in the units of the x column (a time scale's ticks or nanoseconds, a log scale's values): finite and above 0.
    /// </param>
    /// <returns>The following.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="width"/> is not finite or not above 0.</exception>
    public static XFollow LatestWidth(double width) =>
        double.IsFinite(width) && width > 0
            ? new(width, 0)
            : throw new ArgumentOutOfRangeException(nameof(width), width, "The width is finite and above 0.");

    /// <summary>
    /// Returns the following of the latest rows: from the least x of the last <paramref name="rows"/> rows of the plot's table to
    /// the greatest; all the rows while there are fewer. The range takes no nice. In a facet, the rows are counted on the
    /// table, not on each panel: a panel with a free x shows from the least x of the table's last rows to the greatest x of its own,
    /// or its own last rows when that ends before them.
    /// </summary>
    /// <param name="rows">The number of rows: 2 or more.</param>
    /// <returns>The following.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="rows"/> is under 2.</exception>
    public static XFollow LatestRows(long rows) =>
        rows >= 2 ? new(0, rows) : throw new ArgumentOutOfRangeException(nameof(rows), rows, "The number of rows is 2 or more.");
}
