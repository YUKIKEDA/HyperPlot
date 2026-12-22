using System.Numerics;
using System.Runtime.Intrinsics;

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

    private readonly Vector256<double> _x;
    private readonly Vector256<double> _y;
    private readonly Vector256<double> _z;
    private readonly Vector256<double> _one;

    /// <summary>Initializes a new instance of the <see cref="PixelTransform3D"/> struct.</summary>
    public PixelTransform3D(in Transform3D transform)
    {
        IsEmpty = transform.Width == 0 || transform.Height == 0;
        _x = Column(transform, 0);
        _y = Column(transform, 1);
        _z = Column(transform, 2);
        _one = Column(transform, 3);
    }

    /// <summary>Gets a value indicating whether the panel has no pixel: nothing is drawn.</summary>
    public bool IsEmpty { get; }

    /// <summary>Returns the matrix as the marker shader reads it: rounded to float once, for a column vector on the right.</summary>
    public Matrix4x4 ToSingle() =>
        new(
            (float)_x[0],
            (float)_y[0],
            (float)_z[0],
            (float)_one[0],
            (float)_x[1],
            (float)_y[1],
            (float)_z[1],
            (float)_one[1],
            (float)_x[2],
            (float)_y[2],
            (float)_z[2],
            (float)_one[2],
            (float)_x[3],
            (float)_y[3],
            (float)_z[3],
            (float)_one[3]
        );

    /// <summary>Projects a position; false when it, or its product with the matrix, is not finite.</summary>
    public bool TryProject(Vector3 position, out ClipPoint3D point)
    {
        var x = _x * Vector256.Create((double)position.X);
        var y = _y * Vector256.Create((double)position.Y);
        var z = _z * Vector256.Create((double)position.Z);
        var clip = x + y + z + _one;
        var near = clip[2];
        var far = clip[3] - clip[2];
        if (!(near > 0 && far > 0))
        {
            // Rare: the point is on a face, past one, or not finite.
            var reach = Vector256.Abs(x) + Vector256.Abs(y) + Vector256.Abs(z) + Vector256.Abs(_one);
            near = OnFace(near, reach[2]);
            far = OnFace(far, reach[2] + reach[3]);
        }

        point = new ClipPoint3D(clip, near, far);
        return Vector256.EqualsAll(clip - clip, Vector256<double>.Zero);
    }

    /// <summary>0 for a distance past a face within the tolerance, else the distance.</summary>
    private static double OnFace(double distance, double reach) => distance < 0 && distance >= -reach * FaceTolerance ? 0 : distance;

    private static Vector256<double> Column(in Transform3D transform, int column)
    {
        var (x, y, w) = (transform[0, column], transform[1, column], transform[3, column]);
        return Vector256.Create(
            (transform.Left * w) + (transform.Width / 2.0 * (w + x)),
            (transform.Top * w) + (transform.Height / 2.0 * (w - y)),
            transform[2, column],
            w
        );
    }
}

/// <summary>
/// A projected position before the division: (pixel x · w, pixel y · w, z, w), and how far inside the near and the far face
/// it is, both at least 0 for a point that is drawn.
/// </summary>
internal readonly struct ClipPoint3D(Vector256<double> clip, double near, double far)
{
    private readonly Vector256<double> _clip = clip;
    private readonly double _near = near;
    private readonly double _far = far;

    // Divided once for a point between the faces, which is the end of one segment and the start of the next.
    private readonly Vector3 _pixel = near >= 0 && far >= 0 ? Divide(clip) : new Vector3(float.NaN);

    /// <summary>
    /// Cuts the segment between two points to the space between the near and the far face; false when nothing of it is
    /// inside. The ends are pixels in x and y and the depth in z, held in [0, <see cref="PixelTransform3D.MaxDepth"/>].
    /// </summary>
    /// <param name="from">The segment's first end.</param>
    /// <param name="to">The segment's other end.</param>
    /// <param name="start">Where the part inside begins.</param>
    /// <param name="end">Where the part inside ends.</param>
    /// <param name="cut">Whether the part ends before <paramref name="to"/>.</param>
    public static bool TryCut(in ClipPoint3D from, in ClipPoint3D to, out Vector3 start, out Vector3 end, out bool cut)
    {
        if (from._near >= 0 && from._far >= 0 && to._near >= 0 && to._far >= 0)
        {
            // Nearly every segment: nothing to cut.
            (start, end, cut) = (from._pixel, to._pixel, false);
            return IsDrawable(start) && IsDrawable(end);
        }

        var (first, last) = (0.0, 1.0);
        Cut(from._near, to._near, ref first, ref last);
        Cut(from._far, to._far, ref first, ref last);
        cut = last < 1;

        // A segment that only touches a face from outside has no length inside. A segment of no length keeps first 0, last 1.
        if (!(first < last))
        {
            (start, end) = (default, default);
            return false;
        }

        start = first == 0 ? from._pixel : Divide(from._clip + ((to._clip - from._clip) * first));
        end = last == 1 ? to._pixel : Divide(from._clip + ((to._clip - from._clip) * last));
        return IsDrawable(start) && IsDrawable(end);
    }

    /// <summary>False for a w that is 0 and for a pixel past the range of a float.</summary>
    private static bool IsDrawable(Vector3 pixel) => float.IsFinite(pixel.X + pixel.Y);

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

    private static Vector3 Divide(Vector256<double> clip)
    {
        var w = Vector256.Shuffle(clip, Vector256.Create(3L, 3, 3, 3));
        if (!(w.ToScalar() > 0))
        {
            return new Vector3(float.NaN);
        }

        var divided = clip / w;
        var pixel = Vector256.Narrow(divided, divided).GetLower();
        return new Vector3(pixel[0], pixel[1], Math.Clamp(pixel[2], 0, PixelTransform3D.MaxDepth));
    }
}
