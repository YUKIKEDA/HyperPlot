namespace HyperPlot;

/// <summary>
/// A line in three dimensions on the CPU path (design §13.2, row K1): every row mapped and cut at the axis box each
/// recording, a long line's on the workers. The rows are joined in their order, whatever the order of x.
/// </summary>
internal sealed class Line3DPlan : SpacePlan3D
{
    public Line3DPlan(LineLayerSpec spec, RowRange rows)
        : base(spec, rows) => SetColumns(spec.X.Column, spec.Y.Column, spec.Z!.Value.Column);

    protected override (ColumnRef X, ColumnRef Y, ColumnRef Z) Channels
    {
        get
        {
            var line = (LineLayerSpec)Spec;
            return (line.X, line.Y, line.Z!.Value);
        }
    }

    public override void Record(RecordContext context)
    {
        var (first, length) = Run();
        context.Space.RecordLine(context.List, Columns, first, length, context.Guides.Scaled(Stroke(((LineLayerSpec)Spec).Style)));
    }
}
