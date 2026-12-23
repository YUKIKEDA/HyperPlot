namespace HyperPlot;

/// <summary>The finalizer of SplitMix64: seeded numbers that depend on their place alone, so that they do not depend on the workers.</summary>
internal static class SplitMix64
{
    /// <summary>Returns the number of a place: each bit of the place changes about half of the result's, and two places never have one number.</summary>
    /// <param name="value">The place.</param>
    /// <returns>The number.</returns>
    public static ulong Mix(ulong value)
    {
        value += 0x9E37_79B9_7F4A_7C15;
        value = (value ^ (value >> 30)) * 0xBF58_476D_1CE4_E5B9;
        value = (value ^ (value >> 27)) * 0x94D0_49BB_1331_11EB;
        return value ^ (value >> 31);
    }
}
