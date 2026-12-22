using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// Makes the <see cref="Transform3D"/> of a three-dimensional panel from its camera, its axis box, and its axes' ranges
/// (design §13.2, row K1).
/// </summary>
internal static class BoxTransform3D
{
    /// <summary>An axis of the box: the range of the scale space the box shows, and which end stands at its low side.</summary>
    /// <param name="Range">The range, of a finite width greater than 0.</param>
    /// <param name="Descending">Whether the values fall along the box's axis, as on a reversed scale.</param>
    internal readonly record struct Axis(ScaleRange Range, bool Descending);

    /// <summary>
    /// Makes a panel's transform. Its start point is the low end of each range, so the positions it takes lie in
    /// [0, the range's width] inside the box.
    /// </summary>
    /// <param name="camera">The camera.</param>
    /// <param name="box">The axis box.</param>
    /// <param name="x">The x axis.</param>
    /// <param name="y">The y axis.</param>
    /// <param name="z">The z axis.</param>
    /// <param name="left">The panel's left edge, in physical pixels.</param>
    /// <param name="top">The panel's top edge, in physical pixels.</param>
    /// <param name="width">The panel's width, in physical pixels.</param>
    /// <param name="height">The panel's height, in physical pixels.</param>
    /// <returns>The transform.</returns>
    /// <exception cref="ArgumentException">A range's width is 0, too small to divide by, or not finite.</exception>
    public static Transform3D Create(
        in Camera3D camera,
        in BoxExtent3D box,
        in Axis x,
        in Axis y,
        in Axis z,
        int left,
        int top,
        int width,
        int height
    )
    {
        Span<double> matrix = stackalloc double[16];
        WriteBoxToClip(camera, width, height, matrix);
        for (var column = 0; column < 3; column++)
        {
            var axis = column switch
            {
                0 => x,
                1 => y,
                _ => z,
            };

            // A width that overflows to infinity would give a scale of 0, which is finite and passes the matrix's own check.
            if (!axis.Range.HasFiniteWidth)
            {
                throw new ArgumentException($"The width of the {"xyz"[column]} axis's range is not finite.");
            }

            // From a difference d in [0, width] to the box: −h + d · 2h/width, or h − d · 2h/width when descending.
            var half = box.Half[column];
            var low = axis.Descending ? half : -half;
            var scale = -2 * low / (axis.Range.Upper - axis.Range.Lower);
            for (var row = 0; row < 4; row++)
            {
                matrix[(row * 4) + 3] += matrix[(row * 4) + column] * low;
                matrix[(row * 4) + column] *= scale;
            }
        }

        return new Transform3D(
            matrix,
            [x.Range.Origin, y.Range.Origin, z.Range.Origin],
            [x.Range.Lower, y.Range.Lower, z.Range.Lower],
            left,
            top,
            width,
            height
        );
    }

    /// <summary>
    /// Writes the matrix from the box's coordinates (its center at 0, its bounding sphere of radius √3) to clip space. With a
    /// field of view θ, the camera stands at d = √3 / sin(θ/2), and the near and the far plane touch the sphere at d ± √3.
    /// </summary>
    /// <remarks>
    /// Every element of the homogeneous matrix is divided by d. The sphere then keeps w in [1 − sin(θ/2), 1 + sin(θ/2)],
    /// and d, which grows without end as θ goes to 0, is in no element: at θ = 0 the same formulas are the orthographic
    /// projection of half extent √3. With d itself in the matrix, near and far cancel, and the depth is off by 6.5e-8 at
    /// θ = 1e-9 and by 1.3e-2 at 1e-14 (Issue #839).
    /// </remarks>
    internal static void WriteBoxToClip(in Camera3D camera, int width, int height, Span<double> matrix)
    {
        var basis = CameraBasis3D.Of(camera);
        var (sin, cos) = Math.SinCos(camera.Projection.FieldOfView / 2);

        // The field of view spans the shorter side (Issue #509 Decision 35). An empty panel gets a matrix with no extent.
        double shorter = Math.Min(width, height);
        var across = cos / BoxExtent3D.Radius;
        WriteRow(matrix, 0, basis.Right, across * (shorter / Math.Max(width, 1)), 0);
        WriteRow(matrix, 1, basis.Up, across * (shorter / Math.Max(height, 1)), 0);

        // The depth is far · (w − near) / (far − near), written without the subtraction.
        var middle = (1 + sin) / 2;
        WriteRow(matrix, 2, basis.Toward, -middle / BoxExtent3D.Radius, middle);
        WriteRow(matrix, 3, basis.Toward, -sin / BoxExtent3D.Radius, 1);
    }

    private static void WriteRow(Span<double> matrix, int row, Double3 direction, double scale, double constant)
    {
        matrix = matrix.Slice(row * 4, 4);
        matrix[0] = direction.X * scale;
        matrix[1] = direction.Y * scale;
        matrix[2] = direction.Z * scale;
        matrix[3] = constant;
    }
}
