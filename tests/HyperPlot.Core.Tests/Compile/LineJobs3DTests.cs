using System.Numerics;
using System.Runtime.InteropServices;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>The lines in three dimensions that the workers record (design §13.2 "行 K1", Issue #843 Decision 1), against one thread.</summary>
public sealed class LineJobs3DTests
{
    private const int Pairs = LineJobs3D.PairsPerJob;

    /// <summary>The workers write the same bytes in the same order as one thread that cuts and projects the whole line.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Rows inside the box; half outside with 1 in 50 not finite; and all outside. 2 rows, a job's pairs and one row
    ///   fewer and more, several jobs, and 131,072 rows, in a run that starts at row 3. A list that has a line already. A
    ///   pool of 3 threads.
    ///
    /// Steps:
    /// - Record with the workers and the caller, with the workers alone, and with the caller alone; clip the rows at once
    ///   and draw them with <c>DrawPolyline3D</c>.
    ///
    /// Expected:
    /// - The segments' bytes, the polylines (their boxes included), and the commands are the same.
    /// </remarks>
    [Theory]
    [InlineData("inside")]
    [InlineData("half")]
    [InlineData("outside")]
    public void Record_AnyLength_WritesWhatOneThreadWrites(string rows)
    {
        const int First = 3;
        double[][] values = [.. Enumerable.Range(0, 3).Select(axis => Values(rows, 131_072 + First, axis))];
        Column<double>[] columns = [.. values.Select(v => Column.Wrap(v))];
        var domain = ScaleRange.FromDouble(-1, 1);
        var axis = new SpaceAxis3D(null, domain, false, null);
        using var pool = new PlotWorkerPool(3);
        var jobs = new LineJobs3D();
        var style = new LineStyle(new Color(1, 2, 3, 255), 2);
        foreach (var length in (int[])[2, Pairs, Pairs + 1, Pairs + 2, (5 * Pairs) + 7, 131_072])
        {
            var expected = Started();
            var (points, from) = (new Vector3[length * BoxClip3D.VerticesPerRow], new int[length * BoxClip3D.VerticesPerRow]);
            double[][] run = [.. values.Select(v => v.Skip(First).Take(length).Select(d => d - domain.Origin).ToArray())];
            var count = new BoxClip3D(domain, domain, domain).Polyline(run[0], run[1], run[2], points, from);
            expected.DrawPolyline3D(points.AsSpan(0, count), style, DepthMode.TestWrite);
            foreach (var (workers, caller) in ((bool, bool)[])[(true, true), (true, false), (false, true)])
            {
                (pool.WorkersTakeJobs, pool.CallerTakesJobs) = (workers, caller);
                var actual = Started();
                jobs.Record(pool, actual, (axis, axis, axis), columns, First, length, style);
                Assert.True(
                    MemoryMarshal.AsBytes(expected.Segments3D).SequenceEqual(MemoryMarshal.AsBytes(actual.Segments3D)),
                    $"{rows}, {length} rows: other segments"
                );
                Assert.Equal(expected.Polylines3D.ToArray(), actual.Polylines3D.ToArray());
                Assert.Equal(expected.Commands.ToArray(), actual.Commands.ToArray());
            }

            if (length > Pairs)
            {
                Assert.Equal(rows == "outside" ? 1 : 2, expected.Polylines3D.Length);
            }
        }

        foreach (var column in columns)
        {
            column.Dispose();
        }
    }

    /// <summary>What a scale's transform throws on a worker comes out of the render, and the plan draws the next spec.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A line long enough for the workers, over a scale whose transform throws once it is told to, on a pool whose caller takes no job.
    ///
    /// Steps:
    /// - Render; turn the camera with the throw on; turn it again with the throw off.
    ///
    /// Expected:
    /// - The exception itself from the second render, and the whole line from the first and the third.
    /// </remarks>
    [Fact]
    public void Render_TransformThrowsOnAWorker_ThrowsItOnTheCaller()
    {
        const int Length = LineJobs3D.LeastRows;
        var x = Column.Uniform(0, 1.0 / Length, Length);
        var t = DataTable.Create().Add("x", x).Build();
        var transform = new Throwing();
        var column = t.Col<double>("x");
        PlotSpec Spec(double azimuth) =>
            Plot.Create(t)
                .Line(column, column, column)
                .ScaleX(Scale.Transform(transform).WithDomain(0, 1))
                .Coord(Coord.Cartesian3D(new Camera3D(azimuth, 0.5, default)))
                .Build();
        using var pool = new PlotWorkerPool(2);
        using var plan = new PlotPlan(pool, 640, 480, new TextEngine(new FakeTextBackend()), 1);
        Assert.Equal(Length - 1, plan.Render(Spec(0)).Segments3D.Length);
        pool.CallerTakesJobs = false;
        transform.Throws = true;
        Assert.Same(transform.Error, Assert.Throws<InvalidOperationException>(() => plan.Render(Spec(1))));
        transform.Throws = false;
        Assert.Equal(Length - 1, plan.Render(Spec(2)).Segments3D.Length);
    }

    private static double[] Values(string rows, int count, int axis)
    {
        var random = new Random(axis + 1);
        var values = new double[count];
        var at = 0.0;
        for (var i = 0; i < count; i++)
        {
            at = Math.Clamp(at + ((random.NextDouble() - 0.5) * 0.02), -1, 1);
            values[i] = rows switch
            {
                "inside" => at,
                "outside" => 2 + random.NextDouble(),
                _ when random.Next(150) == 0 => random.Next(2) == 0 ? double.NaN : double.NegativeInfinity,
                _ => ((random.NextDouble() * 2) - 1) * 1.26,
            };
        }

        return values;
    }

    // A list with the panel's transform, and a record before the line's.
    private static RenderList Started()
    {
        var list = new RenderList();
        var axis = new BoxTransform3D.Axis(ScaleRange.FromDouble(-1, 1), false);
        list.SetTransform(
            BoxTransform3D.Create(
                new Camera3D(0.7, 0.5, Projection3D.Perspective(1)),
                BoxExtent3D.FromRatio(1, 1, 1),
                axis,
                axis,
                axis,
                0,
                0,
                800,
                600
            )
        );
        list.DrawPolyline3D([new Vector3(1, 1, 1), new Vector3(1.5f, 1, 1)], new LineStyle(new Color(0, 0, 0, 255), 1), DepthMode.Test);
        return list;
    }

    private sealed class Throwing : IScale
    {
        public InvalidOperationException Error { get; } = new("The transform throws.");

        public bool Throws { get; set; }

        public void Forward(ReadOnlySpan<double> values, Span<double> destination)
        {
            // The ends of the domain and the ticks come a few at a time on the caller; the rows come in runs.
            if (Throws && values.Length > 1000)
            {
                throw Error;
            }

            values.CopyTo(destination);
        }

        public void Inverse(ReadOnlySpan<double> values, Span<double> destination) => values.CopyTo(destination);
    }
}
