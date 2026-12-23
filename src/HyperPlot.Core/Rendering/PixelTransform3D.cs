using System.Numerics;
using System.Runtime.CompilerServices;

namespace HyperPlot.Rendering;

/// <summary>
/// A <see cref="Transform3D"/> with its panel folded into the matrix (design §5.3 "3 成分のコマンド"): takes a position to
/// (pixel x · w, pixel y · w, z, w), with z / w the depth. The renderer sends it to the shaders as floats for the markers; the
/// lines are projected with it here, in <see cref="double"/>, since their dashes run along the length on the screen.
/// </summary>
internal readonly struct PixelTransform3D
{
    /// <summary>
    /// The greatest depth drawn, the float below 1: a mark on the far face is still nearer than a cleared depth of 1. The
    /// marker shader holds its depth under the same value.
    /// </summary>
    internal const float MaxDepth = 1 - (1 / 16777216f);

    /// <summary>
    /// How far outside the near or the far face a point still counts as on it, as a share of the sum of the sizes of the terms its
    /// place is made of. The default camera looks along the box's diagonal, so two corners of the box lie exactly on the two
    /// faces, and the rounding of their positions to float would drop them. 2^-20 is 16 roundings of a float; Markers3D.hlsl has the same.
    /// </summary>
    private const double FaceTolerance = 1 / 1048576.0;

    private readonly Row _x;
    private readonly Row _y;
    private readonly Row _z;
    private readonly Row _w;

    /// <summary>Initializes a new instance of the <see cref="PixelTransform3D"/> struct.</summary>
    public PixelTransform3D(in Transform3D transform)
    {
        IsEmpty = transform.Width == 0 || transform.Height == 0;
        var (halfWidth, halfHeight) = (transform.Width / 2.0, transform.Height / 2.0);
        var (x, y) = (new Row(transform, 0), new Row(transform, 1));
        (_z, _w) = (new Row(transform, 2), new Row(transform, 3));
        _x = Row.Combine(x, halfWidth, _w, transform.Left + halfWidth);
        _y = Row.Combine(y, -halfHeight, _w, transform.Top + halfHeight);
    }

    /// <summary>Gets a value indicating whether the panel has no pixel: nothing is drawn.</summary>
    public bool IsEmpty { get; }

    /// <summary>Returns the matrix as the marker shader reads it: rounded to float once, for a column vector on the right.</summary>
    public Matrix4x4 ToSingle() =>
        new(
            (float)_x.X,
            (float)_x.Y,
            (float)_x.Z,
            (float)_x.One,
            (float)_y.X,
            (float)_y.Y,
            (float)_y.Z,
            (float)_y.One,
            (float)_z.X,
            (float)_z.Y,
            (float)_z.Z,
            (float)_z.One,
            (float)_w.X,
            (float)_w.Y,
            (float)_w.Z,
            (float)_w.One
        );

    /// <summary>
    /// Projects a position that lies between the two faces, as nearly every one does: the pixel in x and y and the depth in z.
    /// False for the others, for <see cref="IsFinite"/> and <see cref="TryCut"/> to look at.
    /// </summary>
    public bool TryProject(Vector3 position, out Vector3 pixel)
    {
        var (z, w) = (_z.At(position), _w.At(position));
        if (!(z > 0 && w > z))
        {
            pixel = default;
            return false;
        }

        pixel = ClipPoint3D.Divide(_x.At(position), _y.At(position), z, w);
        return ClipPoint3D.IsDrawable(pixel);
    }

    /// <summary>Returns whether a position and its product with the matrix are finite.</summary>
    public bool IsFinite(Vector3 position) => double.IsFinite(_x.At(position) + _y.At(position) + _z.At(position) + _w.At(position));

    /// <summary>
    /// Projects a segment and cuts it to the space between the near and the far face; false when an end is not finite or when
    /// nothing of the segment is inside. The ends are pixels in x and y and the depth in z, held in [0, <see cref="MaxDepth"/>].
    /// </summary>
    /// <param name="from">The segment's first end.</param>
    /// <param name="to">The segment's other end.</param>
    /// <param name="start">Where the part inside begins.</param>
    /// <param name="end">Where the part inside ends.</param>
    /// <param name="cut">Whether the part ends before <paramref name="to"/>.</param>
    public bool TryCut(Vector3 from, Vector3 to, out Vector3 start, out Vector3 end, out bool cut)
    {
        (start, end, cut) = (default, default, false);
        return IsFinite(from) && IsFinite(to) && ClipPoint3D.TryCut(Project(from), Project(to), out start, out end, out cut);
    }

    private ClipPoint3D Project(Vector3 position)
    {
        var (z, w) = (_z.At(position), _w.At(position));
        var (reachZ, reachW) = (_z.Reach(position), _w.Reach(position));
        return new ClipPoint3D(_x.At(position), _y.At(position), z, w, OnFace(z, reachZ), OnFace(w - z, reachZ + reachW));
    }

    /// <summary>0 for a distance past a face within the tolerance, else the distance.</summary>
    private static double OnFace(double distance, double reach) => distance < 0 && distance >= -reach * FaceTolerance ? 0 : distance;

    /// <summary>One row of the matrix: what each coordinate of a position is multiplied by, and the constant.</summary>
    private readonly record struct Row(double X, double Y, double Z, double One)
    {
        public Row(in Transform3D transform, int row)
            : this(transform[row, 0], transform[row, 1], transform[row, 2], transform[row, 3]) { }

        public static Row Combine(in Row a, double scaleA, in Row b, double scaleB) =>
            new(
                (a.X * scaleA) + (b.X * scaleB),
                (a.Y * scaleA) + (b.Y * scaleB),
                (a.Z * scaleA) + (b.Z * scaleB),
                (a.One * scaleA) + (b.One * scaleB)
            );

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double At(Vector3 p) => (X * p.X) + (Y * p.Y) + (Z * p.Z) + One;

        /// <summary>The sum of the sizes of the terms of <see cref="At"/>.</summary>
        public double Reach(Vector3 p) => Math.Abs(X * p.X) + Math.Abs(Y * p.Y) + Math.Abs(Z * p.Z) + Math.Abs(One);
    }
}

/// <summary>
/// A projected position before the division: (pixel x · w, pixel y · w, z, w), and how far inside the near and the far face
/// it is, both at least 0 for a point that is drawn.
/// </summary>
internal readonly record struct ClipPoint3D(double X, double Y, double Z, double W, double Near, double Far)
{
    /// <summary>Cuts the segment between two finite points (<see cref="PixelTransform3D.TryCut"/>).</summary>
    public static bool TryCut(in ClipPoint3D from, in ClipPoint3D to, out Vector3 start, out Vector3 end, out bool cut)
    {
        var (first, last) = (0.0, 1.0);
        Cut(from.Near, to.Near, ref first, ref last);
        Cut(from.Far, to.Far, ref first, ref last);
        cut = last < 1;

        // A segment that only touches a face from outside has no length inside. A segment of no length keeps first 0, last 1.
        if (!(first < last))
        {
            (start, end) = (default, default);
            return false;
        }

        start = Between(from, to, first);
        end = Between(from, to, last);
        return IsDrawable(start) && IsDrawable(end);
    }

    /// <summary>False for a w that is 0 and for a pixel past the range of a float.</summary>
    public static bool IsDrawable(Vector3 pixel) => float.IsFinite(pixel.X + pixel.Y);

    /// <summary>The pixel and the depth of a projected position; NaN for one at or behind the camera.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector3 Divide(double x, double y, double z, double w) =>
        w > 0 ? new Vector3((float)(x / w), (float)(y / w), Math.Clamp((float)(z / w), 0, PixelTransform3D.MaxDepth)) : new Vector3(float.NaN);

    private static void Cut(double from, double to, ref double first, ref double last)
    {
        if (from < 0 && to < 0)
        {
            last = -1;
        }
        else if (from < 0)
        {
            first = Math.Max(first, from / (from - to));
        }
        else if (to < 0)
        {
            last = Math.Min(last, from / (from - to));
        }
    }

    // The ends themselves at 0 and 1, so that a segment's end and the next one's start have the same bits.
    private static Vector3 Between(in ClipPoint3D from, in ClipPoint3D to, double t) =>
        t == 0 ? Divide(from.X, from.Y, from.Z, from.W)
        : t == 1 ? Divide(to.X, to.Y, to.Z, to.W)
        : Divide(from.X + ((to.X - from.X) * t), from.Y + ((to.Y - from.Y) * t), from.Z + ((to.Z - from.Z) * t), from.W + ((to.W - from.W) * t));
}
