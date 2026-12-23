namespace HyperPlot;

/// <summary>
/// A panel's learned domains in the scale space (design §4.2, row G6b): x, y, and the secondary x and y (row G6a). A shared
/// direction gives every panel the same. As a view (rows I1a, I1b), an axis with no view holds <see cref="ScaleRange.None"/>;
/// as the domains a layout takes, <paramref name="Viewed"/> flags the axes whose domain is a view (1 x, 2 y, 4 x2, 8 y2), which take
/// no nice (design §6.2). A panel in three dimensions, which has no secondary scale, holds its z in the place of the secondary
/// x and its camera in that of the secondary y, so that a history's entry takes the same room (design §6.5 "HistoryDepth");
/// <see cref="OfSpace"/> makes one.
/// </summary>
/// <param name="X">The x scale's.</param>
/// <param name="Y">The y scale's.</param>
/// <param name="X2">The secondary x scale's.</param>
/// <param name="Y2">The secondary y scale's.</param>
/// <param name="Viewed">The axes over a view, as flags.</param>
internal readonly record struct PanelDomains(ScaleRange X, ScaleRange Y, ScaleRange X2, ScaleRange Y2, byte Viewed = 0)
{
    /// <summary>Gets domains with no view on any axis.</summary>
    public static PanelDomains None => new(ScaleRange.None, ScaleRange.None, ScaleRange.None, ScaleRange.None);

    /// <summary>Gets the z scale's domain of a panel in three dimensions (row K1).</summary>
    public ScaleRange Z => X2;

    /// <summary>Gets the camera of a panel in three dimensions, or null for the spec's, as an axis with no view.</summary>
    public Camera3D? Camera
    {
        get
        {
            // PackCamera's form. An elevation is never NaN, which marks a view of none.
            if (double.IsNaN(Y2.Lower))
            {
                return null;
            }

            var projection = Y2.Upper > 0 ? Projection3D.Perspective(Y2.Upper) : Projection3D.Orthographic;
            return new Camera3D(BitConverter.Int64BitsToDouble(Y2.Origin), Y2.Lower, projection);
        }
    }

    /// <summary>Returns the domains and the camera of a panel in three dimensions.</summary>
    /// <param name="x">The x scale's.</param>
    /// <param name="y">The y scale's.</param>
    /// <param name="z">The z scale's.</param>
    /// <param name="camera">The camera; null for none of the panel's own.</param>
    /// <param name="viewed">The axes over a view, as flags: 4 is z, and 8 the camera.</param>
    /// <returns>The domains.</returns>
    public static PanelDomains OfSpace(in ScaleRange x, in ScaleRange y, in ScaleRange z, Camera3D? camera, byte viewed = 0) =>
        new(x, y, z, camera is { } given ? PackCamera(given) : ScaleRange.None, viewed);

    // Adding 0 turns −0 into 0, so that two azimuths that are equal have the same bits.
    private static ScaleRange PackCamera(in Camera3D camera) =>
        new(BitConverter.DoubleToInt64Bits(camera.Azimuth + 0.0), camera.Elevation, camera.Projection.FieldOfView);
}
