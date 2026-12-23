using System.Numerics;
using System.Runtime.ExceptionServices;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// Records one solid line in three dimensions on the workers (design §13.2 "行 K1", Issue #843 Decision 1): a job reads a run
/// of the rows, cuts it at the box, and projects it into its own place of the list's segments. A pair of rows leaves at most one segment,
/// and a solid line's segments do not depend on each other, so the jobs together write what one thread writes.
/// </summary>
/// <remarks>The thread that renders records one line at a time. The numbers of the jobs grow with the longest line and stay.</remarks>
internal sealed class LineJobs3D : IFrameJobs
{
    /// <summary>The number of pairs of rows of a job.</summary>
    public const int PairsPerJob = 4096;

    /// <summary>The fewest rows that go to the workers; a shorter line is recorded before they would wake.</summary>
    public const int LeastRows = 4 * PairsPerJob;

    // A plain object, not a Lock: the wait for the last job uses Monitor.Wait and PulseAll on it.
    private readonly object _sync = new();
    private Result[] _results = [];
    private int _count;
    private int _next;
    private int _remaining;
    private Column? _x;
    private Column? _y;
    private Column? _z;
    private SpaceAxis3D _axisX;
    private SpaceAxis3D _axisY;
    private SpaceAxis3D _axisZ;
    private BoxClip3D _clip;
    private PixelTransform3D _transform;
    private int _first;
    private int _length;
    private ArraySegment<Segment3DRecord> _segments;

    [ThreadStatic]
    private static Buffers? _buffers;

    /// <inheritdoc />
    IFrameJobs? IFrameJobs.Next { get; set; }

    /// <inheritdoc />
    bool IFrameJobs.HasWork => Volatile.Read(ref _next) < _count;

    /// <summary>Records a run of rows as one polyline that tests and writes the depth.</summary>
    /// <param name="pool">The workers.</param>
    /// <param name="list">The list, whose transform is the panel's.</param>
    /// <param name="axes">The panel's three axes.</param>
    /// <param name="columns">The three columns, x first.</param>
    /// <param name="first">The run's first row.</param>
    /// <param name="length">The run's number of rows, at least 2.</param>
    /// <param name="style">The stroke, solid (<see cref="RenderList.IsSolid"/>).</param>
    public void Record(
        PlotWorkerPool pool,
        RenderList list,
        in (SpaceAxis3D X, SpaceAxis3D Y, SpaceAxis3D Z) axes,
        ReadOnlySpan<Column> columns,
        int first,
        int length,
        in LineStyle style
    )
    {
        RenderList.ValidateStyle(style);
        if (style.Width == 0 || list.PixelTransform.IsEmpty)
        {
            return;
        }

        (_axisX, _axisY, _axisZ) = axes;
        (_x, _y, _z) = (columns[0], columns[1], columns[2]);
        _clip = new BoxClip3D(_axisX.Domain, _axisY.Domain, _axisZ.Domain);
        (_transform, _first, _length) = (list.PixelTransform, first, length);
        _segments = list.OpenSegments3D(length - 1);
        var count = (length - 1 + PairsPerJob - 1) / PairsPerJob;
        if (_results.Length < count)
        {
            _results = new Result[count];
        }

        Volatile.Write(ref _remaining, count);
        _count = count;
        Volatile.Write(ref _next, 0);
        try
        {
            pool.Run(this);
            Close(list, style);
        }
        finally
        {
            (_x, _y, _z, _segments) = (null, null, null, default);
        }
    }

    /// <inheritdoc />
    bool IFrameJobs.TryRunOne()
    {
        var index = Interlocked.Increment(ref _next) - 1;
        if (index >= _count)
        {
            return false;
        }

        try
        {
            _results[index] = Run(index);
        }
        catch (Exception exception)
        {
            // Thrown again on the thread that renders, as the layer's (design §8.1): a scale's Forward may throw.
            _results[index] = new Result(0, default, default, exception);
        }

        if (Interlocked.Decrement(ref _remaining) == 0)
        {
            lock (_sync)
            {
                Monitor.PulseAll(_sync);
            }
        }

        return true;
    }

    /// <inheritdoc />
    void IFrameJobs.Wait()
    {
        lock (_sync)
        {
            while (Volatile.Read(ref _remaining) > 0)
            {
                Monitor.Wait(_sync);
            }
        }
    }

    private Result Run(int index)
    {
        // The row at the end is the next job's first too: the pair across the two is this job's.
        var from = index * PairsPerJob;
        var rows = Math.Min(PairsPerJob, _length - 1 - from) + 1;
        var buffers = _buffers ??= new Buffers();
        var xs = buffers.X.AsSpan(0, rows);
        var ys = buffers.Y.AsSpan(0, rows);
        var zs = buffers.Z.AsSpan(0, rows);
        var data = buffers.Data.AsSpan(0, rows);
        _axisX.Read(_x!, _first + from, xs, data);
        _axisY.Read(_y!, _first + from, ys, data);
        _axisZ.Read(_z!, _first + from, zs, data);
        var vertices = _clip.Polyline(xs, ys, zs, buffers.Points, buffers.Rows);
        var into = _segments.AsSpan(from, rows - 1);
        var count = RenderList.ProjectSolid3D(_transform, buffers.Points.AsSpan(0, vertices), into, out var min, out var max);
        return new Result(count, min, max, null);
    }

    /// <summary>Moves the jobs' segments together, in the order of the rows, and records the polyline.</summary>
    private void Close(RenderList list, in LineStyle style)
    {
        var results = _results.AsSpan(0, _count);
        foreach (ref readonly var result in results)
        {
            if (result.Error is { } error)
            {
                ExceptionDispatchInfo.Throw(error);
            }
        }

        var (count, min, max) = (0, new Vector2(float.PositiveInfinity), new Vector2(float.NegativeInfinity));
        for (var i = 0; i < results.Length; i++)
        {
            var from = i * PairsPerJob;
            if (count != from)
            {
                _segments.AsSpan(from, results[i].Count).CopyTo(_segments.AsSpan(count));
            }

            count += results[i].Count;
            (min, max) = (Vector2.Min(min, results[i].Min), Vector2.Max(max, results[i].Max));
        }

        list.CloseSolid3D(style, count, min, max, DepthMode.TestWrite);
    }

    /// <summary>What a job wrote: the number of its segments, the box of their ends in pixels, and what it threw.</summary>
    private readonly record struct Result(int Count, Vector2 Min, Vector2 Max, Exception? Error);

    /// <summary>A thread's room for one job, made at the thread's first job: about 330 KB.</summary>
    private sealed class Buffers
    {
        private const int Room = PairsPerJob + 1;

        public double[] X { get; } = new double[Room];

        public double[] Y { get; } = new double[Room];

        public double[] Z { get; } = new double[Room];

        public double[] Data { get; } = new double[Room];

        public Vector3[] Points { get; } = new Vector3[Room * BoxClip3D.VerticesPerRow];

        public int[] Rows { get; } = new int[Room * BoxClip3D.VerticesPerRow];
    }
}
