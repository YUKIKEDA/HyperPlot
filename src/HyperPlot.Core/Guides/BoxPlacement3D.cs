using System.Numerics;

namespace HyperPlot;

/// <summary>
/// Where the axis box of a panel in three dimensions stands on the target (design §13.2 "軸の箱", row K1): the camera, the
/// box, and the rectangle whose shorter side the box's bounding sphere spans. It projects the box's own coordinates, its
/// center at 0, in double: the faces, the grid, the axes, and the labels go through it, and the layers through the
/// <see cref="Rendering.Transform3D"/> of the same camera, box, and rectangle.
/// </summary>
internal readonly record struct BoxPlacement3D
{
    private readonly Double3 _across;
    private readonly Double3 _up;
    private readonly Double3 _toward;

    /// <summary>Initializes a new instance of the <see cref="BoxPlacement3D"/> struct.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="extent">The box.</param>
    /// <param name="left">The rectangle's left edge, in physical pixels.</param>
    /// <param name="top">The rectangle's top edge, in physical pixels.</param>
    /// <param name="width">The rectangle's width, in physical pixels.</param>
    /// <param name="height">The rectangle's height, in physical pixels.</param>
    public BoxPlacement3D(in Camera3D camera, in BoxExtent3D extent, int left, int top, int width, int height)
    {
        (Camera, Extent, Left, Top, Width, Height) = (camera, extent, left, top, width, height);
        Span<double> matrix = stackalloc double[16];
        BoxTransform3D.WriteBoxToClip(camera, width, height, matrix);

        // The rows of x, y, and w. The camera looks at the box's center, so x and y have no constant, and w's is 1.
        _across = new Double3(matrix[0], matrix[1], matrix[2]);
        _up = new Double3(matrix[4], matrix[5], matrix[6]);
        _toward = new Double3(matrix[12], matrix[13], matrix[14]);
    }

    /// <summary>Gets the camera.</summary>
    public Camera3D Camera { get; }

    /// <summary>Gets the box.</summary>
    public BoxExtent3D Extent { get; }

    /// <summary>Gets the rectangle's left edge, in physical pixels.</summary>
    public int Left { get; }

    /// <summary>Gets the rectangle's top edge, in physical pixels.</summary>
    public int Top { get; }

    /// <summary>Gets the rectangle's width, in physical pixels.</summary>
    public int Width { get; }

    /// <summary>Gets the rectangle's height, in physical pixels.</summary>
    public int Height { get; }

    /// <summary>Gets a value indicating whether the rectangle has no pixel.</summary>
    public bool IsEmpty => Width < 1 || Height < 1;

    /// <summary>Returns the pixel of a point given by its shares of the box: −1 at the low face of each axis and 1 at the high one.</summary>
    /// <param name="point">The point.</param>
    /// <returns>The pixel on the target, y down.</returns>
    public Vector2 Project(in Double3 point)
    {
        var half = Extent.Half;
        var p = new Double3(point.X * half.X, point.Y * half.Y, point.Z * half.Z);
        var w = 1 + Dot(_toward, p);
        return new Vector2((float)(Left + ((1 + (Dot(_across, p) / w)) / 2 * Width)), (float)(Top + ((1 - (Dot(_up, p) / w)) / 2 * Height)));
    }

    /// <summary>
    /// Returns the length the ticks of an axis are chosen for (Issue #509 Decision 37): its edge's in the orthographic
    /// projection, seen from the side, in physical pixels. It depends on the rectangle and the box's ratio, not on the
    /// camera, so that the ticks stay while the camera turns.
    /// </summary>
    /// <param name="axis">The axis: 0 is x, 1 is y, and 2 is z.</param>
    /// <returns>The length.</returns>
    public int TickLength(int axis) => (int)Math.Floor(Extent.Half[axis] / BoxExtent3D.Radius * Math.Min(Width, Height));

    private static double Dot(in Double3 a, in Double3 b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);
}
