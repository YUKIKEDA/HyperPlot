namespace HyperPlot.Tests;

/// <summary>What a view shows of a box of a surface, and how far a move in it goes on the screen (design §13.5, row K4).</summary>
public sealed class SurfaceViewTests
{
    /// <summary>
    /// No two points of a box that are in the axis box, one of them on the panel, are farther apart on the screen than the
    /// bound says, whatever the camera; and the bound is not far above for a small box.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300 seeded cameras: every direction, orthographic and fields of view up to 3 radians; ranges whose origins differ
    ///   from the surface's; a zoom that leaves a part of the surface outside; panels of 900 × 500 and 300 × 800 pixels.
    /// - Boxes from a hundredth of the axis box to all of it.
    ///
    /// Steps:
    /// - In each box, take 200 pairs of points: moved along z alone, and along all three axes. Project both with
    ///   <see cref="Rendering.Transform3D.Project"/>.
    ///
    /// Expected:
    /// - A box that is not seen has no point both in the axis box and on the panel.
    /// - A pair is at most Σ |move| · pixels apart, within 1e-9 of it. Over the boxes a hundredth wide seen by a field of view
    ///   up to 1, the bound for z is at most 1.1 times the farthest pair's distance for its move, but for moves almost
    ///   toward the camera, less than a tenth of the greatest pixels of a move.
    /// </remarks>
    [Fact]
    public void TryLook_BoundsEveryMove()
    {
        var random = new Random(12);
        var (seen, unseen, tight) = (0, 0, 0);
        for (var round = 0; round < 300; round++)
        {
            var projection = round % 3 == 0 ? Projection3D.Orthographic : Projection3D.Perspective(0.05 + (random.NextDouble() * 2.95));
            var camera = new Camera3D(random.NextDouble() * 7, (random.NextDouble() - 0.5) * Math.PI, projection);
            var (x, y, z) = (new ScaleRange(1000, 2, 4), new ScaleRange(-5, 0.5, 10.5), new ScaleRange(7, -1, 1));
            var (width, height) = round % 2 == 0 ? (900, 500) : (300, 800);
            var transform = BoxTransform3D.Create(
                camera,
                BoxExtent3D.FromRatio(1, 2, 0.7),
                new(x, false),
                new(y, round % 5 == 0),
                new(z, false),
                40,
                -7,
                width,
                height
            );
            using var two = Column.Wrap([0.0, 1.0]);
            var view = new SurfaceView(
                transform,
                x,
                y,
                z,
                new SurfaceSpace(new SurfaceAxis(two, 1001, null), new SurfaceAxis(two, 0, null), 5, null)
            );

            // The axis box in the surface's own coordinates.
            var (boxLow, boxHigh) = (new Double3(1, -4.5, 1), new Double3(3, 5.5, 3));
            for (var n = 0; n < 40; n++)
            {
                var size = Math.Pow(100, -random.NextDouble());
                var small = n % 4 == 0;
                size = small ? 0.01 : size;
                double Place(int axis) => boxLow[axis] + ((boxHigh[axis] - boxLow[axis]) * ((random.NextDouble() * 1.2) - 0.1 - (size / 2)));
                var low = new Double3(Place(0), Place(1), Place(2));
                var high = new Double3(low.X + (2 * size), low.Y + (10 * size), low.Z + (2 * size));
                var isSeen = view.TryLook(low, high, all: true, out var pixels);
                _ = isSeen ? seen++ : unseen++;
                var farthest = 0.0;
                for (var pair = 0; pair < 200; pair++)
                {
                    double Within(int axis) => low[axis] + (random.NextDouble() * (high[axis] - low[axis]));
                    var p = new Double3(Within(0), Within(1), Within(2));
                    var q = pair % 2 == 0 ? p.With(2, Within(2)) : new Double3(Within(0), Within(1), Within(2));
                    if (!InBox(p) || !InBox(q))
                    {
                        continue;
                    }

                    var (a, b) = (transform.Project(Move(p)), transform.Project(Move(q)));
                    if (!(OnPanel(a) || OnPanel(b)))
                    {
                        continue;
                    }

                    Assert.True(isSeen, $"round {round}, box {n}: a visible point in a box left out");
                    var apart = Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));
                    var bound = (Math.Abs(p.X - q.X) * pixels.X) + (Math.Abs(p.Y - q.Y) * pixels.Y) + (Math.Abs(p.Z - q.Z) * pixels.Z);
                    Assert.True(apart <= (bound * (1 + 1e-9)) + 1e-9, $"round {round}, box {n}: {apart} pixels, above {bound}");
                    farthest = pair % 2 == 0 && p.Z != q.Z ? Math.Max(farthest, apart / Math.Abs(p.Z - q.Z)) : farthest;
                }

                if (small && farthest > Math.Min(width, height) / 40.0 && projection.FieldOfView <= 1)
                {
                    Assert.True(pixels.Z <= 1.1 * farthest, $"round {round}, box {n}: {pixels.Z} for {farthest}");
                    tight++;
                }
            }

            // The transform's start point is the low end of each range.
            Double3 Move(Double3 p) => new(p.X + 1001 - 1002, p.Y + 4.5, p.Z + 5 - 6);
            bool InBox(Double3 p) => Enumerable.Range(0, 3).All(axis => p[axis] >= boxLow[axis] && p[axis] <= boxHigh[axis]);
            bool OnPanel(Double3 pixel) => pixel.X >= 40 && pixel.X <= 40 + width && pixel.Y >= -7 && pixel.Y <= -7 + height;
        }

        Assert.True(seen > 3000 && unseen > 100 && tight > 100, $"{seen} seen, {unseen} unseen, {tight} compared for tightness");
    }
}
