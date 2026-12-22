namespace HyperPlot;

/// <summary>
/// The 4 bytes that hold how one point of a large scatter layer is drawn (design §5.5.2 "行 R3d2 のエンコードの列"): bits 0
/// to 7 the place of its color in the color map's table, bit 8 whether <c>Reverse</c> finds one place more than the table
/// turned round, bits 9 to 15 its shape, which is 0 until row R3f2, and bits 16 to 31 its size, 0 for a point that is not drawn.
/// </summary>
internal static class PointCode
{
    /// <summary>The bytes of a code.</summary>
    public const int Bytes = sizeof(uint);

    /// <summary>The size of a point at the greatest diameter.</summary>
    public const int GreatestSize = ushort.MaxValue;

    private const int EdgeBit = 1 << 8;
    private const int SizeShift = 16;

    /// <summary>Returns the color bits of a position of the color scale.</summary>
    /// <param name="t">The position before <c>Reverse</c>: not NaN.</param>
    /// <returns>Bits 0 to 8.</returns>
    /// <remarks>
    /// The CPU takes the color of 1 − t for a reversed scale, which is the table turned round but at a boundary k / 256 of the
    /// table: there ⌊256 · (1 − t)⌋ is one more. The bit compares the two, so it also holds where 1 − t is rounded onto a
    /// boundary that t only comes near.
    /// </remarks>
    public static uint ColorBits(double t)
    {
        var index = ColorMap.IndexOf(t);
        return (uint)(ColorMap.IndexOf(1 - t) == 255 - index ? index : index | EdgeBit);
    }

    /// <summary>Returns the size bits of a diameter: linear from the least to the greatest.</summary>
    /// <param name="diameter">The diameter.</param>
    /// <param name="least">The least diameter of the scale.</param>
    /// <param name="greatest">The greatest diameter of the scale.</param>
    /// <returns>Bits 16 to 31: a size from 1 to <see cref="GreatestSize"/>.</returns>
    public static uint SizeBits(double diameter, double least, double greatest)
    {
        var share = greatest > least ? Math.Clamp((diameter - least) / (greatest - least), 0, 1) : 0;
        return (1 + (uint)Math.Round(share * (GreatestSize - 1))) << SizeShift;
    }

    /// <summary>Returns whether a point is drawn: its color and its size are there.</summary>
    /// <param name="code">The code.</param>
    /// <returns>Whether its size is not 0.</returns>
    public static bool IsDrawn(uint code) => code >> SizeShift != 0;

    /// <summary>Returns the place of a point's color in the table of the color map, as the CPU finds it.</summary>
    /// <param name="code">The code of a drawn point.</param>
    /// <param name="reverse">Whether the scale is reversed.</param>
    /// <returns>0 to 255.</returns>
    public static int ColorOf(uint code, bool reverse)
    {
        var index = (int)(code & 0xFF);
        return reverse ? 255 - index + ((code & EdgeBit) != 0 ? 1 : 0) : index;
    }

    /// <summary>Returns the diameter of a drawn point.</summary>
    /// <param name="code">The code.</param>
    /// <param name="least">The least diameter of the scale.</param>
    /// <param name="greatest">The greatest diameter of the scale.</param>
    /// <returns>The diameter, which is off by at most half of 1 / 65,534 of the scale's width.</returns>
    public static double DiameterOf(uint code, double least, double greatest) =>
        least + (((code >> SizeShift) - 1) / (double)(GreatestSize - 1) * (greatest - least));
}
