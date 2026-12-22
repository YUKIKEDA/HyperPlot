namespace HyperPlot;

/// <summary>
/// The screen's directions in the axis box's coordinates (design §13.2, Issue #509 Decision 22). The right direction comes
/// from the azimuth alone, so the basis stays defined, and continuous, at the elevations ±π/2, where a look-at with z up
/// does not. A pan maps the screen's directions back to the axes with it too (design §13.8).
/// </summary>
/// <param name="Right">The unit vector toward the right of the screen.</param>
/// <param name="Up">The unit vector toward the top of the screen.</param>
/// <param name="Toward">The unit vector from the box's center toward the camera.</param>
internal readonly record struct CameraBasis3D(Double3 Right, Double3 Up, Double3 Toward)
{
    /// <summary>Returns the basis of a camera.</summary>
    /// <param name="camera">The camera.</param>
    /// <returns>The basis.</returns>
    public static CameraBasis3D Of(in Camera3D camera)
    {
        var (sinA, cosA) = Math.SinCos(camera.Azimuth);
        var (sinE, cosE) = Math.SinCos(camera.Elevation);
        return new CameraBasis3D(
            new Double3(-sinA, cosA, 0),
            new Double3(-sinE * cosA, -sinE * sinA, cosE),
            new Double3(cosE * cosA, cosE * sinA, sinE)
        );
    }
}
