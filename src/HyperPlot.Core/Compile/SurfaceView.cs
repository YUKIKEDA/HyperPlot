using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// What a view shows of a box of a surface (design §13.5, row K4): whether any of it can be seen, and a bound on how far a
/// point in it moves on the screen when it moves along x, y, or z.
/// </summary>
/// <remarks>
/// The bound holds under perspective. For clip rows X and W of the matrix, a point p at the panel's x = X(p) / W(p) that
/// moves by d to a point q moves the panel's x by exactly (X·d − x W·d) / W(q). Both points lie in the part of the box that
/// is drawn, so that W(q) is at least the least W there, and x lies between the box's bounds and in [−1, 1], since a move
/// between two points off the panel is not seen; |X·d − x W·d| is greatest at an end of that range of x.
/// </remarks>
internal readonly struct SurfaceView
{
    // Rounding must not leave out a box that touches the panel's edge.
    private const double Slack = 1e-9;

    private readonly Form _x;
    private readonly Form _y;
    private readonly Form _w;

    // W less and plus X and Y, of which only what a half of a box adds is asked.
    private readonly Form _left;
    private readonly Form _right;
    private readonly Form _bottom;
    private readonly Form _top;
    private readonly Double3 _shift;
    private readonly Double3 _low;
    private readonly Double3 _high;
    private readonly double _halfWidth;
    private readonly double _halfHeight;

    /// <summary>Initializes a new instance of the <see cref="SurfaceView"/> struct.</summary>
    /// <param name="transform">The panel's transform.</param>
    /// <param name="x">The x range the axis box shows.</param>
    /// <param name="y">The y range the axis box shows.</param>
    /// <param name="z">The z range the axis box shows.</param>
    /// <param name="space">The scale space the surface's boxes are given in.</param>
    public SurfaceView(in Transform3D transform, in ScaleRange x, in ScaleRange y, in ScaleRange z, SurfaceSpace space)
    {
        (_x, _y, _w) = (new Form(transform, 0), new Form(transform, 1), new Form(transform, 3));
        (_left, _right, _bottom, _top) = (_w + _x, _w - _x, _w + _y, _w - _y);
        _shift = new Double3(
            ScaleSpace.Difference(space.X.Origin, transform.OriginX) - transform.OffsetX,
            ScaleSpace.Difference(space.Y.Origin, transform.OriginY) - transform.OffsetY,
            ScaleSpace.Difference(space.ZOrigin, transform.OriginZ) - transform.OffsetZ
        );
        var ranges = (
            X: ScaleSpace.Difference(x.Origin, transform.OriginX) - transform.OffsetX,
            Y: ScaleSpace.Difference(y.Origin, transform.OriginY) - transform.OffsetY,
            Z: ScaleSpace.Difference(z.Origin, transform.OriginZ) - transform.OffsetZ
        );
        _low = new Double3(ranges.X + x.Lower, ranges.Y + y.Lower, ranges.Z + z.Lower);
        _high = new Double3(ranges.X + x.Upper, ranges.Y + y.Upper, ranges.Z + z.Upper);
        (_halfWidth, _halfHeight) = (transform.Width / 2.0, transform.Height / 2.0);
    }

    /// <summary>Gets a value indicating whether the panel has no pixels, so that nothing is seen.</summary>
    public bool IsEmpty => _halfWidth == 0 || _halfHeight == 0;

    /// <summary>Looks at a box of the surface's scale space.</summary>
    /// <param name="low">The box's low corner.</param>
    /// <param name="high">The box's high corner, not below <paramref name="low"/> unless the box is empty.</param>
    /// <param name="all">Whether moves along x and y are asked for too; otherwise theirs are 0.</param>
    /// <param name="pixels">
    /// The most pixels that a move of 1 along x, y, and z takes a point of the drawn part of the box; the moves along the axes
    /// add up. The greatest double where the box reaches the camera.
    /// </param>
    /// <returns>Whether a part of the box is in the axis box and may be on the panel.</returns>
    public bool TryLook(in Double3 low, in Double3 high, bool all, out Double3 pixels)
    {
        pixels = default;
        var (x0, x1) = (double.MaxNative(low.X + _shift.X, _low.X), double.MinNative(high.X + _shift.X, _high.X));
        var (y0, y1) = (double.MaxNative(low.Y + _shift.Y, _low.Y), double.MinNative(high.Y + _shift.Y, _high.Y));
        var (z0, z1) = (double.MaxNative(low.Z + _shift.Z, _low.Z), double.MinNative(high.Z + _shift.Z, _high.Z));
        if (!(x0 <= x1 && y0 <= y1 && z0 <= z1))
        {
            return false;
        }

        // A form's bounds over the box are its value at the middle, less and more what half the box adds.
        var middle = new Double3((x0 + x1) / 2, (y0 + y1) / 2, (z0 + z1) / 2);
        var half = new Double3((x1 - x0) / 2, (y1 - y0) / 2, (z1 - z0) / 2);
        var (x, y, w) = (_x.At(middle), _y.At(middle), _w.At(middle));

        // The greatest W − X over the box is below 0 only when the whole box is past the panel's right edge, and so on.
        if (
            w - x + _right.Reach(half) < -Slack
            || w + x + _left.Reach(half) < -Slack
            || w - y + _top.Reach(half) < -Slack
            || w + y + _bottom.Reach(half) < -Slack
        )
        {
            return false;
        }

        var (reachX, reachY, reachW) = (_x.Reach(half), _y.Reach(half), _w.Reach(half));
        if (!(w - reachW > 0))
        {
            pixels = new Double3(double.MaxValue, double.MaxValue, double.MaxValue);
            return true;
        }

        var (near, far) = (1 / (w - reachW), 1 / (w + reachW));
        var across = Panel(x - reachX, x + reachX, near, far);
        var up = Panel(y - reachY, y + reachY, near, far);

        // No move is taken for exactly 0 pixels: a deviation that overflowed to infinity would give NaN, above no limit.
        const double least = double.Epsilon;
        pixels = new Double3(
            all ? Math.Max(Move(0, across, up) * near, least) : 0,
            all ? Math.Max(Move(1, across, up) * near, least) : 0,
            Math.Max(Move(2, across, up) * near, least)
        );
        return true;
    }

    /// <summary>Returns bounds of X / W inside [−1, 1], from the bounds of X and of 1 / W &gt; 0.</summary>
    private static (double Low, double High) Panel(double lower, double upper, double near, double far) =>
        (
            double.MinNative(double.MaxNative(double.MinNative(lower * near, lower * far), -1), 1),
            double.MinNative(double.MaxNative(double.MaxNative(upper * near, upper * far), -1), 1)
        );

    /// <summary>Returns the greater of |across − x · along| at the ends of a range of x.</summary>
    private static double Most(double across, double along, (double Low, double High) range) =>
        double.MaxNative(Math.Abs(across - (range.Low * along)), Math.Abs(across - (range.High * along)));

    /// <summary>Returns the most pixels, times W, that a move of 1 along an axis goes, from the bounds of the panel's x and y.</summary>
    private double Move(int axis, (double Low, double High) x, (double Low, double High) y)
    {
        var (across, up) = (Most(_x[axis], _w[axis], x) * _halfWidth, Most(_y[axis], _w[axis], y) * _halfHeight);
        return Math.Sqrt((across * across) + (up * up));
    }

    /// <summary>A row of the matrix: a value linear in the position.</summary>
    private readonly struct Form(double x, double y, double z, double constant)
    {
        private readonly Double3 _factors = new(x, y, z);
        private readonly Double3 _sizes = new(Math.Abs(x), Math.Abs(y), Math.Abs(z));

        public Form(in Transform3D transform, int row)
            : this(transform[row, 0], transform[row, 1], transform[row, 2], transform[row, 3]) { }

        public double this[int axis] => _factors[axis];

        public static Form operator +(in Form a, in Form b) =>
            new(a._factors.X + b._factors.X, a._factors.Y + b._factors.Y, a._factors.Z + b._factors.Z, 0);

        public static Form operator -(in Form a, in Form b) =>
            new(a._factors.X - b._factors.X, a._factors.Y - b._factors.Y, a._factors.Z - b._factors.Z, 0);

        /// <summary>Returns the value at a point.</summary>
        public double At(in Double3 point) => (_factors.X * point.X) + (_factors.Y * point.Y) + (_factors.Z * point.Z) + constant;

        /// <summary>Returns the most that a move of up to <paramref name="half"/> along each axis adds.</summary>
        public double Reach(in Double3 half) => (_sizes.X * half.X) + (_sizes.Y * half.Y) + (_sizes.Z * half.Z);
    }
}
