using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// Maps the rows of a panel's layers in three dimensions into its axis box (design §13.2 "箱の外の切り取り", row K1): each
/// column read into the scale space, then cut at the box. Its buffers grow to the longest layer's run and stay, so that a
/// frame of the same data allocates nothing.
/// </summary>
/// <remarks>The spans returned hold until the next call. One thread uses it at a time, the plan's.</remarks>
internal sealed class PanelSpace3D(PlotWorkerPool pool)
{
    private readonly LineJobs3D _lines = new();
    private SpaceAxis3D _x;
    private SpaceAxis3D _y;
    private SpaceAxis3D _z;
    private BoxClip3D _clip;
    private double[] _xs = [];
    private double[] _ys = [];
    private double[] _zs = [];
    private double[] _data = [];
    private Vector3[] _points = [];
    private int[] _rows = [];

    /// <summary>Takes a panel's axes, before its layers record.</summary>
    /// <param name="x">The x axis.</param>
    /// <param name="y">The y axis.</param>
    /// <param name="z">The z axis.</param>
    public void Begin(in SpaceAxis3D x, in SpaceAxis3D y, in SpaceAxis3D z)
    {
        (_x, _y, _z) = (x, y, z);
        _clip = new BoxClip3D(x.Domain, y.Domain, z.Domain);
    }

    /// <summary>Returns the points of a run of rows that lie in the box, in the order of the rows.</summary>
    /// <param name="x">The x column.</param>
    /// <param name="y">The y column.</param>
    /// <param name="z">The z column.</param>
    /// <param name="first">The run's first row.</param>
    /// <param name="length">The run's number of rows.</param>
    /// <param name="rows">Each point's row, from 0 at <paramref name="first"/>.</param>
    /// <returns>The points, as the 3-component commands take them. The caller may write over them.</returns>
    public Span<Vector3> Points(Column x, Column y, Column z, long first, int length, out ReadOnlySpan<int> rows)
    {
        Read(x, y, z, first, length, length);
        var count = _clip.Points(_xs.AsSpan(0, length), _ys.AsSpan(0, length), _zs.AsSpan(0, length), _points, _rows);
        rows = _rows.AsSpan(0, count);
        return _points.AsSpan(0, count);
    }

    /// <summary>Returns the parts of a line through a run of rows that lie in the box, NaN between two parts.</summary>
    /// <param name="x">The x column.</param>
    /// <param name="y">The y column.</param>
    /// <param name="z">The z column.</param>
    /// <param name="first">The run's first row.</param>
    /// <param name="length">The run's number of rows.</param>
    /// <returns>The vertices, as <c>DrawPolyline3D</c> takes them.</returns>
    private ReadOnlySpan<Vector3> Polyline(Column x, Column y, Column z, long first, int length)
    {
        Read(x, y, z, first, length, length * BoxClip3D.VerticesPerRow);
        var count = _clip.Polyline(_xs.AsSpan(0, length), _ys.AsSpan(0, length), _zs.AsSpan(0, length), _points, _rows);
        return _points.AsSpan(0, count);
    }

    /// <summary>
    /// Records a run of rows as one polyline: on the workers when it is long and solid (Issue #843 Decision 1), else on the
    /// calling thread.
    /// </summary>
    /// <param name="list">The list, whose transform is the panel's.</param>
    /// <param name="columns">The three columns, x first.</param>
    /// <param name="first">The run's first row.</param>
    /// <param name="length">The run's number of rows.</param>
    /// <param name="style">The stroke, in physical pixels.</param>
    public void RecordLine(RenderList list, ReadOnlySpan<Column> columns, long first, int length, in LineStyle style)
    {
        if (length >= LineJobs3D.LeastRows && RenderList.IsSolid(style))
        {
            _lines.Record(pool, list, (_x, _y, _z), columns, first, length, style);
            return;
        }

        list.DrawPolyline3D(Polyline(columns[0], columns[1], columns[2], first, length), style, DepthMode.TestWrite);
    }

    private void Read(Column x, Column y, Column z, long first, int length, int vertices)
    {
        // Grown to the length asked for, not doubled: a layer has at most 131,072 rows, and its rows change with its data only.
        if (_xs.Length < length)
        {
            (_xs, _ys, _zs) = (new double[length], new double[length], new double[length]);
        }

        // Only a transform reads through it.
        if (_data.Length < length && (_x.Transform is not null || _y.Transform is not null || _z.Transform is not null))
        {
            _data = new double[length];
        }

        if (_points.Length < vertices)
        {
            (_points, _rows) = (new Vector3[vertices], new int[vertices]);
        }

        var data = _data.AsSpan(0, Math.Min(length, _data.Length));
        _x.Read(x, first, _xs.AsSpan(0, length), data);
        _y.Read(y, first, _ys.AsSpan(0, length), data);
        _z.Read(z, first, _zs.AsSpan(0, length), data);
    }
}
