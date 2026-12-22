using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// A line in three dimensions on the CPU path (design §13.2, row K1): every row mapped and cut at the axis box each
/// recording. The rows are joined in their order, whatever the order of x.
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
        var points = context.Space.Polyline(Columns[0], Columns[1], Columns[2], first, length);
        context.List.DrawPolyline3D(points, context.Guides.Scaled(Stroke(((LineLayerSpec)Spec).Style)), DepthMode.TestWrite);
    }
}
