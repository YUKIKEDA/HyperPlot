namespace HyperPlot;

/// <summary>
/// The base of the layers in three dimensions on the CPU path (design §13.2, row K1), of at most 131,072 rows: what they
/// learn from, and the rows they read.
/// </summary>
internal abstract class SpacePlan3D(LayerSpec spec, RowRange rows) : LayerPlan(spec, rows)
{
    /// <summary>Gets the layer's three position channels.</summary>
    protected abstract (ColumnRef X, ColumnRef Y, ColumnRef Z) Channels { get; }

    public sealed override void AddRanges(RangeSink sink, bool ofX, DataTable data) => AddValues(sink, ofX ? Channels.X : Channels.Y, data);

    public sealed override void AddRangesZ(RangeSink sink, DataTable data) => AddValues(sink, Channels.Z, data);

    /// <summary>Returns the layer's own rows: a part of a layer reads its run, not the whole (Issue #459).</summary>
    protected (int First, int Length) Run()
    {
        var first = (int)Rows.Start;
        return (first, Math.Max(0, (int)Rows.EndIn(Channels.X.Column.Length) - first));
    }

    private void AddValues(RangeSink sink, ColumnRef channel, DataTable data)
    {
        // The domain of a band scale comes from its categories (design §4.2).
        if (channel.Column is not CategoricalColumn)
        {
            AddColumn(sink, channel.Column, data.GetName(channel.Index));
        }
    }
}
