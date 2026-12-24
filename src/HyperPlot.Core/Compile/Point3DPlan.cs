using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// Points in three dimensions on the CPU path (design §13.2, row K1): every row mapped each recording, and a marker for
/// each one whose center lies in the axis box.
/// </summary>
internal sealed class Point3DPlan : SpacePlan3D
{
    private double[] _diameters = [];

    public Point3DPlan(PointLayerSpec spec, RowRange rows)
        : base(spec, rows) => SetColumns(PointPlan.Read(spec, AndColors(spec.X.Column, spec.Y.Column, spec.Z!.Value.Column)));

    protected override (ColumnRef X, ColumnRef Y, ColumnRef Z) Channels
    {
        get
        {
            var point = (PointLayerSpec)Spec;
            return (point.X, point.Y, point.Z!.Value);
        }
    }

    public override void Record(RecordContext context)
    {
        var point = (PointLayerSpec)Spec;
        var (first, length) = Run();
        var points = context.Space.Points(Columns[0], Columns[1], Columns[2], first, length, out var rows);

        // A cross's lines are a DIP wide, in whole pixels, as the markers of two dimensions (design §5.1).
        var style = new MarkerStyle(PointPlan.Faded(point.Color ?? SeriesColor, point.Opacity), point.Size * context.Scale, point.Shape)
        {
            Stroke = MathF.Max(1, MathF.Round(context.Scale)),
        };
        if (ElementColors is null && point.SizeBy is null && point.ShapeBy is null)
        {
            context.List.DrawMarkers3D(points, style, DepthMode.TestWrite);
            return;
        }

        RecordLooks(context, point, points, rows, first, length, style);
    }

    /// <summary>
    /// Records the points with their own colors, sizes, and shapes (design §5.5.2 "大きさと形のチャネル"). A point whose color
    /// or size value is NaN, or whose shape category is missing, draws nothing.
    /// </summary>
    private void RecordLooks(
        RecordContext context,
        PointLayerSpec point,
        Span<Vector3> points,
        ReadOnlySpan<int> rows,
        long first,
        int length,
        in MarkerStyle style
    )
    {
        var values = ElementColors;
        var shapeBy = point.ShapeBy?.Column as CategoricalColumn;
        var colors = values is null ? default : context.MarkerColors(points.Length);
        var sizes = point.SizeBy is null ? default : context.MarkerSizes(points.Length);
        var shapes = shapeBy is null ? default : context.MarkerShapes(points.Length);
        var diameters = default(ReadOnlySpan<double>);
        if (point.SizeBy is { } sizeBy)
        {
            // The run's sizes read and mapped at once, as the points of two dimensions (Issue #456).
            if (_diameters.Length < length)
            {
                _diameters = new double[length];
            }

            var run = _diameters.AsSpan(0, length);
            sizeBy.Column.ReadDifferences(run, 0, first);
            Sizes!.Diameters(run, context.Scale);
            diameters = run;
        }

        var count = 0;
        for (var i = 0; i < points.Length; i++)
        {
            var row = rows[i];
            var color = values is null ? default(Color?) : ElementColor(values, first + row);
            var size = diameters.IsEmpty ? 0 : (float)diameters[row];
            var code = shapeBy is null ? 0 : shapeBy.GetCode(first + row);
            if ((values is not null && color is null) || float.IsNaN(size) || code < 0)
            {
                continue;
            }

            points[count] = points[i];
            if (color is { } own)
            {
                colors[count] = PointPlan.Faded(own, point.Opacity);
            }

            if (!diameters.IsEmpty)
            {
                sizes[count] = size;
            }

            if (shapeBy is not null)
            {
                shapes[count] = Shapes!.Of(code);
            }

            count++;
        }

        context.List.DrawMarkers3D(
            points[..count],
            values is null ? default : colors[..count],
            point.SizeBy is null ? default : sizes[..count],
            shapeBy is null ? default : shapes[..count],
            style,
            DepthMode.TestWrite
        );
    }
}
