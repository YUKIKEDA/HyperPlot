namespace HyperPlot;

/// <summary>Where a camera goes, and the cameras on the way (design §13.8, Issue #509 Decisions 29 and 36).</summary>
internal static class CameraMotion3D
{
    /// <summary>
    /// Returns the camera of a preset view, with the projection of <paramref name="current"/>. Its azimuth is the view's
    /// plus the whole turns that bring it nearest to the current one.
    /// </summary>
    /// <param name="view">The view.</param>
    /// <param name="current">The camera now.</param>
    /// <returns>The camera to go to.</returns>
    public static Camera3D Preset(PresetView3D view, in Camera3D current)
    {
        var (azimuth, elevation) = view switch
        {
            PresetView3D.Top => (-Math.PI / 2, Math.PI / 2),
            PresetView3D.Front => (-Math.PI / 2, 0.0),
            PresetView3D.Side => (0.0, 0.0),
            _ => (Camera3D.Default.Azimuth, Camera3D.Default.Elevation),
        };

        // Half a turn away, the turns are chosen so that the way there is +π, the way Interpolate takes.
        var turns = Math.Floor(((current.Azimuth - azimuth) / Math.Tau) + 0.5);
        return new Camera3D(azimuth + (turns * Math.Tau), elevation, current.Projection);
    }

    /// <summary>
    /// Returns a camera between two. The azimuth turns the short way, and the elevation and the field of view go straight. An
    /// orthographic end counts as a field of view of 0, which a perspective one reaches without a step
    /// (<see cref="BoxTransform3D.WriteBoxToClip"/>), so the projection changes at the end alone.
    /// </summary>
    /// <param name="from">The camera at the start.</param>
    /// <param name="to">The camera at the end.</param>
    /// <param name="share">How far along, 0 at the start and 1 at the end.</param>
    /// <returns>
    /// The camera: <paramref name="from"/> itself for 0 or less and <paramref name="to"/> itself for 1 or more, whole turns
    /// of the azimuth included.
    /// </returns>
    public static Camera3D Interpolate(in Camera3D from, in Camera3D to, double share)
    {
        if (share <= 0)
        {
            return from;
        }

        if (share >= 1)
        {
            return to;
        }

        // IEEERemainder is exact, so each remainder keeps what a difference of two far azimuths would lose.
        var turn = Math.IEEERemainder(Math.IEEERemainder(to.Azimuth, Math.Tau) - Math.IEEERemainder(from.Azimuth, Math.Tau), Math.Tau);
        if (turn == -Math.PI)
        {
            turn = Math.PI;
        }

        var elevation = from.Elevation + ((to.Elevation - from.Elevation) * share);
        var (start, end) = (from.Projection.FieldOfView, to.Projection.FieldOfView);
        var fieldOfView = start + ((end - start) * share);
        return new Camera3D(
            from.Azimuth + (turn * share),
            Math.Clamp(elevation, -Math.PI / 2, Math.PI / 2),
            fieldOfView > 0 ? Projection3D.Perspective(fieldOfView) : Projection3D.Orthographic
        );
    }
}
