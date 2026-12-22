namespace HyperPlot;

/// <summary>
/// Which faces and edges of the axis box are drawn from a camera (design §13.2 "軸の箱", Issue #509 Decision 5), as
/// matplotlib v3.10.0 chooses them (<c>mplot3d/axis3d.py</c>): the far face of each axis, and one edge an axis for its line,
/// ticks, and labels.
/// </summary>
/// <remarks>
/// matplotlib compares the mean projected depths of the two faces of an axis. The box is centered at what the camera looks
/// at, so each corner of one face is farther than the corner opposite it on the other by the same rule: the face on the side
/// away from the camera is the far one, in both projections and for every ratio of the box. The camera's direction decides
/// alone, and no matrix is needed.
/// </remarks>
internal readonly record struct AxisBox3D
{
    /// <summary>
    /// The component of the camera's direction below which the two faces of an axis count as equally far. A turn that comes
    /// back to the front view after some revolutions misses it by a few 1e-15, and 1e-9 of the box is below 1e-5 of a pixel
    /// on a screen 7,680 pixels wide.
    /// </summary>
    private const double EdgeOn = 1e-9;

    private readonly bool _farX;
    private readonly bool _farY;
    private readonly bool _farZ;

    private AxisBox3D(bool farX, bool farY, bool farZ) => (_farX, _farY, _farZ) = (farX, farY, farZ);

    /// <summary>Gets the corner where the three far faces meet, its components −1 or 1: the face drawn for an axis is on that side.</summary>
    public Double3 Far => new(_farX ? 1 : -1, _farY ? 1 : -1, _farZ ? 1 : -1);

    /// <summary>Gets the corner nearest to the camera, opposite <see cref="Far"/>.</summary>
    public Double3 Near => new(_farX ? -1 : 1, _farY ? -1 : 1, _farZ ? -1 : 1);

    /// <summary>Returns the faces and edges drawn from a camera.</summary>
    /// <param name="camera">The camera.</param>
    /// <returns>The choice.</returns>
    public static AxisBox3D Of(in Camera3D camera)
    {
        var toward = CameraBasis3D.Of(camera).Toward;
        var (evenX, evenY, evenZ) = (Math.Abs(toward.X) <= EdgeOn, Math.Abs(toward.Y) <= EdgeOn, Math.Abs(toward.Z) <= EdgeOn);
        var (farX, farY, farZ) = (!evenX && toward.X < 0, !evenY && toward.Y < 0, !evenZ && toward.Z < 0);

        // Looking straight at a face, the other two axes have no far face; these are the sides matplotlib gives them.
        return (evenX, evenY, evenZ) switch
        {
            (true, true, _) => new AxisBox3D(true, true, farZ),
            (true, _, true) => new AxisBox3D(true, farY, false),
            (_, true, true) => new AxisBox3D(farX, false, false),
            _ => new AxisBox3D(farX, farY, farZ),
        };
    }

    /// <summary>
    /// Returns the edge that carries an axis: x and y on the far face of z, each on the near side of the other, and z at the
    /// near side of x and the far side of y.
    /// </summary>
    /// <param name="axis">The axis: 0 is x, 1 is y, and 2 is z.</param>
    /// <returns>The edge.</returns>
    public BoxEdge3D Edge(int axis)
    {
        // The axis the edge is moved along from the far corner is the one its ticks run along.
        var tickAxis = axis == 0 ? 1 : 0;
        var start = Far.With(tickAxis, Near[tickAxis]);
        return new BoxEdge3D(start, start.With(axis, Near[axis]), tickAxis, (int)Near[tickAxis]);
    }
}
