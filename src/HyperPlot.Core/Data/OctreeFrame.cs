using System.Runtime.CompilerServices;

namespace HyperPlot;

/// <summary>
/// A view in the coordinates of an octree, where the cube of level 0 is [0, 1]³ (design §13.3 "節点の選び方"): the pixel of a
/// place relative to a reference pixel is (<see cref="Across"/>, <see cref="Down"/>) / <see cref="W"/>, each a
/// linear function of the place, and the axis box is <see cref="Low"/> to <see cref="High"/>.
/// </summary>
internal readonly struct OctreeFrame
{
    // The largest unit of a position in the copy, as a share of the range: that of the cube of level 0.
    private const double Unit = 1.0 / (1L << OctreePosition.UnitBits);

    /// <summary>Initializes a new instance of the <see cref="OctreeFrame"/> struct.</summary>
    /// <param name="snapshot">The snapshot, which is full.</param>
    /// <param name="view">The view.</param>
    /// <param name="x">The reference pixel's x, in physical pixels of the target.</param>
    /// <param name="y">The reference pixel's y.</param>
    public OctreeFrame(OctreeSnapshot snapshot, in OctreeView view, double x, double y)
    {
        var t = view.Transform;
        Span<double> rows = stackalloc double[3 * 4];
        for (var row = 0; row < 3; row++)
        {
            // Rows 0, 1, and 3 of the matrix: the depth decides nothing here.
            var from = row == 2 ? 3 : row;
            rows[(row * 4) + 3] = t[from, 3];
            Take(rows, row, 0, t[from, 0], snapshot.XRange, t.OriginX, t.OffsetX);
            Take(rows, row, 1, t[from, 1], snapshot.YRange, t.OriginY, t.OffsetY);
            Take(rows, row, 2, t[from, 2], snapshot.ZRange, t.OriginZ, t.OffsetZ);
        }

        W = new Linear(rows[8], rows[9], rows[10], rows[11]);
        Across = Pixel(rows[..4], t.Width / 2.0, t.Left + (t.Width / 2.0) - x);
        Down = Pixel(rows[4..8], t.Height / -2.0, t.Top + (t.Height / 2.0) - y);
        (Left, Top) = (t.Left - x, t.Top - y);
        (Right, Bottom) = (Left + t.Width, Top + t.Height);
        var (lowX, highX) = Ends(snapshot.XRange, view.X);
        var (lowY, highY) = Ends(snapshot.YRange, view.Y);
        var (lowZ, highZ) = Ends(snapshot.ZRange, view.Z);
        Low = new Double3(lowX, lowY, lowZ);
        High = new Double3(highX, highY, highZ);
    }

    /// <summary>Gets the pixels to the right of the reference pixel, times <see cref="W"/>.</summary>
    public Linear Across { get; }

    /// <summary>Gets the pixels below the reference pixel, times <see cref="W"/>.</summary>
    public Linear Down { get; }

    /// <summary>Gets the homogeneous coordinate w, which is greater than 0 in front of the camera.</summary>
    public Linear W { get; }

    /// <summary>Gets the panel's left edge from the reference pixel.</summary>
    public double Left { get; }

    /// <summary>Gets the panel's right edge from the reference pixel.</summary>
    public double Right { get; }

    /// <summary>Gets the panel's top edge from the reference pixel.</summary>
    public double Top { get; }

    /// <summary>Gets the panel's bottom edge from the reference pixel.</summary>
    public double Bottom { get; }

    /// <summary>Gets the low end of the axis box on each axis. It may lie outside [0, 1].</summary>
    public Double3 Low { get; }

    /// <summary>Gets the high end of the axis box on each axis.</summary>
    public Double3 High { get; }

    /// <summary>Returns the part of a cube that lies in the axis box.</summary>
    /// <param name="cube">The cube.</param>
    /// <param name="part">The part, as its center and half its length on each axis.</param>
    /// <returns>Whether there is one. A cube whose points may lie on a face of the box has one, whatever the rounding of their positions.</returns>
    public bool TryClip(in OctreeCube cube, out OctreePart part)
    {
        var x = Clip(cube.X, cube.Side, Low.X, High.X, out var halfX);
        var y = Clip(cube.Y, cube.Side, Low.Y, High.Y, out var halfY);
        var z = Clip(cube.Z, cube.Side, Low.Z, High.Z, out var halfZ);
        part = new OctreePart(x, y, z, halfX, halfY, halfZ);
        return halfX >= 0 && halfY >= 0 && halfZ >= 0;
    }

    /// <summary>Returns whether a part of a cube may show in the panel: not wholly past one of its edges, and not wholly behind the camera.</summary>
    /// <param name="part">The part.</param>
    /// <param name="margin">How far outside the panel a point still counts, in pixels.</param>
    /// <returns>Whether it may.</returns>
    public bool Meets(in OctreePart part, double margin) =>
        W.Greatest(part) > 0
        && Across.Less(W, Left - margin).Greatest(part) >= 0
        && Across.Less(W, Right + margin).Least(part) <= 0
        && Down.Less(W, Top - margin).Greatest(part) >= 0
        && Down.Less(W, Bottom + margin).Least(part) <= 0;

    /// <summary>
    /// Returns the size of a cube on the screen as the choice of nodes compares it: the root of the sum of the squared
    /// lengths, in pixels, that its three edges have at the center of its part in the axis box.
    /// </summary>
    /// <param name="cube">The cube.</param>
    /// <param name="part">Its part in the axis box.</param>
    /// <returns>The size.</returns>
    public double SizeOf(in OctreeCube cube, in OctreePart part)
    {
        var w = W.At(part);
        if (!(w > 0))
        {
            return double.PositiveInfinity;
        }

        // The derivative of a / w is (a' − (a / w) · w') / w.
        var across = Across.Less(W, Across.At(part) / w);
        var down = Down.Less(W, Down.At(part) / w);
        return Math.Sqrt(across.SquaredSlope + down.SquaredSlope) * cube.Side / w;
    }

    // The low end moves down by a unit, for a position in the copy is the low corner of the unit that holds the point.
    private static double Clip(double corner, double side, double low, double high, out double half)
    {
        var from = Math.Max(corner, low - Unit);
        var to = Math.Min(corner + side, high);
        half = (to - from) / 2;
        return from + half;
    }

    // The ends of a view on one axis. The coordinate of every point is 0 on an axis with one value.
    private static (double Low, double High) Ends(in ScaleRange range, in ScaleRange view)
    {
        var moved = ScaleSpace.Difference(view.Origin, range.Origin);
        var (low, high) = (moved + view.Lower, moved + view.Upper);
        if (range.Upper > range.Lower)
        {
            return (range.Share(low), range.Share(high));
        }

        return low <= range.Lower && range.Lower <= high ? (double.NegativeInfinity, double.PositiveInfinity) : (2, 2);
    }

    // Turns one element of the matrix, which multiplies a difference from the start point, to the coordinates of the octree.
    private static void Take(Span<double> rows, int row, int axis, double element, in ScaleRange range, long origin, double offset)
    {
        rows[(row * 4) + axis] = Scaled(element, range.Upper, range.Lower);
        rows[(row * 4) + 3] += (element * ScaleSpace.Difference(range.Origin, origin)) + Scaled(element, range.Lower, offset);
    }

    // Ends whose difference is not a double are halved first, as the grid's axis does.
    private static double Scaled(double element, double high, double low)
    {
        var difference = high - low;
        return double.IsFinite(difference) ? element * difference : element * ((high / 2) - (low / 2)) * 2;
    }

    private Linear Pixel(ReadOnlySpan<double> row, double scale, double center) =>
        new(
            (row[0] * scale) + (W.X * center),
            (row[1] * scale) + (W.Y * center),
            (row[2] * scale) + (W.Z * center),
            (row[3] * scale) + (W.Constant * center)
        );

    /// <summary>A linear function of a place in the octree's coordinates.</summary>
    /// <param name="X">The factor of x.</param>
    /// <param name="Y">The factor of y.</param>
    /// <param name="Z">The factor of z.</param>
    /// <param name="Constant">The value at the origin.</param>
    internal readonly record struct Linear(double X, double Y, double Z, double Constant)
    {
        /// <summary>Gets the sum of the squared factors.</summary>
        public double SquaredSlope => (X * X) + (Y * Y) + (Z * Z);

        /// <summary>Returns the value at the center of a part of a cube.</summary>
        /// <param name="part">The part.</param>
        /// <returns>The value.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double At(in OctreePart part) => At(part.X, part.Y, part.Z);

        /// <summary>Returns the value at a place.</summary>
        /// <param name="x">The place's x.</param>
        /// <param name="y">The place's y.</param>
        /// <param name="z">The place's z.</param>
        /// <returns>The value.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double At(double x, double y, double z) => (X * x) + (Y * y) + (Z * z) + Constant;

        /// <summary>Returns the most that a value in a part differs from the one at its center.</summary>
        /// <param name="part">The part.</param>
        /// <returns>The difference.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double Reach(in OctreePart part) => (Math.Abs(X) * part.HalfX) + (Math.Abs(Y) * part.HalfY) + (Math.Abs(Z) * part.HalfZ);

        /// <summary>Returns the greatest value in a part of a cube.</summary>
        /// <param name="part">The part.</param>
        /// <returns>The value.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double Greatest(in OctreePart part) => At(part) + Reach(part);

        /// <summary>Returns the least value in a part of a cube.</summary>
        /// <param name="part">The part.</param>
        /// <returns>The value.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double Least(in OctreePart part) => At(part) - Reach(part);

        /// <summary>Returns this function less another one times a number.</summary>
        /// <param name="other">The other function.</param>
        /// <param name="times">The number.</param>
        /// <returns>The function.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Linear Less(in Linear other, double times) =>
            new(X - (other.X * times), Y - (other.Y * times), Z - (other.Z * times), Constant - (other.Constant * times));

        /// <summary>Returns the function of the units of a cube that this function is of the places in it.</summary>
        /// <param name="cube">The cube.</param>
        /// <returns>The function.</returns>
        public Linear InUnits(in OctreeCube cube)
        {
            var unit = cube.Side * Unit;
            return new Linear(X * unit, Y * unit, Z * unit, At(cube.X, cube.Y, cube.Z));
        }
    }
}
