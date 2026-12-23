using System.Runtime.Intrinsics;

namespace HyperPlot.Tests;

/// <summary>The test of four points at a time of the octree's hit test (design §13.3 "レイのヒットテストの探し方", row K2).</summary>
public sealed class OctreeFilterTests
{
    /// <summary>The filter lets every point through that lies within the radius, however the numbers round, and few others.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 20,000 seeded views of a node, of sizes from a thousandth of a pixel to 10^12 pixels, with parallel and with
    ///   perspective rays. The factors move so that the first point lies near the pixel.
    ///
    /// Steps:
    /// - Ask of four seeded points for the radius at which the first one lies exactly, and for a hundredth more and less.
    /// - Compute the distances in <see cref="double"/>.
    ///
    /// Expected:
    /// - The bit of each point within the radius is set.
    /// - Of the points past twice the radius and a hundred thousandth of the node's size, none has its bit set.
    /// </remarks>
    [Fact]
    public void Near_AnyView_LetsThroughWhatIsWithin()
    {
        var random = new Random(61);
        var (within, past) = (0, 0);
        var positions = new OctreePosition[OctreeFilter.Points];
        for (var i = 0; i < 20_000; i++)
        {
            for (var point = 0; point < positions.Length; point++)
            {
                positions[point] = new OctreePosition(random.Next(), random.Next(), random.Next());
            }

            var size = Math.Pow(10, (random.NextDouble() * 15) - 3);
            var w = i % 2 == 0 ? new OctreeFrame.Linear(0, 0, 0, 1) : Function(random, 0.3) with { Constant = 1 };
            var near = random.NextDouble() * Math.Min(size, 60);
            var across = Through(Function(random, size), positions[0], near * w.At(positions[0].X, positions[0].Y, positions[0].Z));
            var down = Through(Function(random, size), positions[0], 0);
            var filter = new OctreeFilter(across, down, w);
            foreach (var share in (double[])[1, 1.01, 0.99])
            {
                var radius = DistanceOf(across, down, w, positions[0]) * share;
                var bits = filter.Near(positions, Vector128.Create((float)radius), filter.SlackOf(radius));
                for (var point = 0; point < positions.Length; point++)
                {
                    var distance = DistanceOf(across, down, w, positions[point]);
                    if (distance <= radius)
                    {
                        within++;
                        Assert.True((bits & (1u << point)) != 0, $"View {i}: the point {point} at {distance} of {radius} pixels.");
                    }
                    else if (distance > (2 * radius) + (size * 1e-5))
                    {
                        past++;
                        Assert.Equal(0u, bits & (1u << point));
                    }
                }
            }
        }

        Assert.True(within > 20_000 && past > 20_000);
    }

    /// <summary>A view whose numbers pass those of a <see cref="float"/> lets every point through to the test in <see cref="double"/>.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Factors of 1e35 a unit, whose products with the units are infinite as a <see cref="float"/>.
    ///
    /// Steps:
    /// - Ask of four points at the pixel itself.
    ///
    /// Expected:
    /// - All four bits are set.
    /// </remarks>
    [Fact]
    public void Near_NumbersPastFloat_LetsAllThrough()
    {
        var place = new OctreePosition(1 << 30, 1 << 30, 7);
        var huge = new OctreeFrame.Linear(1e35, -1e35, 0, 0);
        var filter = new OctreeFilter(huge, huge, new OctreeFrame.Linear(0, 0, 0, 1));
        Assert.Equal(0b1111u, filter.Near([place, place, place, place], Vector128.Create(4f), filter.SlackOf(4)));
    }

    private static OctreeFrame.Linear Function(Random random, double size)
    {
        double Next() => ((random.NextDouble() * 2) - 1) * size / (1L << OctreePosition.UnitBits);
        return new OctreeFrame.Linear(Next(), Next(), Next(), 0);
    }

    // Moves a function so that it has a value at a position.
    private static OctreeFrame.Linear Through(OctreeFrame.Linear function, OctreePosition p, double value) =>
        function with
        {
            Constant = value - function.At(p.X, p.Y, p.Z),
        };

    private static double DistanceOf(OctreeFrame.Linear across, OctreeFrame.Linear down, OctreeFrame.Linear w, OctreePosition p) =>
        double.Hypot(across.At(p.X, p.Y, p.Z), down.At(p.X, p.Y, p.Z)) / w.At(p.X, p.Y, p.Z);
}
