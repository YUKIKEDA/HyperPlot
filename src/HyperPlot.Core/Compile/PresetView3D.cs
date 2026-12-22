namespace HyperPlot;

/// <summary>The fixed directions a three-dimensional panel can be looked at from (design §13.8, Issue #509 Decision 14).</summary>
internal enum PresetView3D
{
    /// <summary>From above: x to the right, y up.</summary>
    Top,

    /// <summary>From the front, along +y: x to the right, z up.</summary>
    Front,

    /// <summary>From the side, along −x: y to the right, z up.</summary>
    Side,

    /// <summary>The direction of <see cref="Camera3D.Default"/>.</summary>
    Isometric,
}
