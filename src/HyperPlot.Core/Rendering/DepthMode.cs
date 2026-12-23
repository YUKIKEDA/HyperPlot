namespace HyperPlot.Rendering;

/// <summary>
/// How a command with three-component positions uses the depth texture of its render target (design §13.2 "行 K1"). The
/// two-component commands neither test nor write depth.
/// </summary>
public enum DepthMode
{
    /// <summary>Neither tests nor writes: draws over what is there, on a target with or without a depth texture.</summary>
    None = 0,

    /// <summary>Tests and does not write: what is nearer hides it, and it hides nothing drawn later.</summary>
    Test = 1,

    /// <summary>Tests and writes: what is nearer hides it, and it hides what is farther and drawn later.</summary>
    TestWrite = 2,
}
