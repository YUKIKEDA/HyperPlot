namespace HyperPlot.Tests;

/// <summary>
/// The 4 bytes of a point's code against the CPU's own color map: the place of the color, <c>Reverse</c>, and the size
/// (design §5.5.2 "行 R3d2 のエンコードの列", Issue #499 decision 33).
/// </summary>
public sealed class PointCodeTests
{
    /// <summary>The color of a code is the color the CPU's map gives for t, and for 1 − t when the scale is reversed.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A color map whose 256 colors all differ, so that a color tells its place.
    /// - The positions k / 256 for k from 0 to 256 and the 3 doubles to each side of each; 0.1, 1e-20, and 1e-17; −0.5, 1.5, −∞,
    ///   and +∞; and 100,000 seeded positions from −0.1 to 1.1.
    ///
    /// Steps:
    /// - Make the color bits of each position, and read the place from them, not reversed and reversed.
    ///
    /// Expected:
    /// - The two places are those of ColorMap.Map(t) and of ColorMap.Map(1 − t).
    /// - The bit of the boundary is set for each k / 256 with k from 1 to 255, and for no position halfway between two.
    /// </remarks>
    [Fact]
    public void ColorBits_AtEveryBoundaryAndItsNeighbors_GiveTheCpusColor()
    {
        var map = EncodingRig.Places;
        var places = Enumerable.Range(0, 256).ToDictionary(i => map[i]);
        var positions = new List<double> { 0.1, 1e-20, 1e-17, -0.5, 1.5, double.NegativeInfinity, double.PositiveInfinity };
        for (var k = 0; k <= 256; k++)
        {
            var (up, down) = (k / 256.0, k / 256.0);
            positions.Add(up);
            for (var step = 0; step < 3; step++)
            {
                (up, down) = (Math.BitIncrement(up), Math.BitDecrement(down));
                positions.AddRange([up, down]);
            }
        }

        var random = new Random(852);
        positions.AddRange(Enumerable.Range(0, 100_000).Select(_ => (random.NextDouble() * 1.2) - 0.1));

        foreach (var t in positions)
        {
            var code = PointCode.ColorBits(t);
            var (plain, reversed) = (PointCode.ColorOf(code, reverse: false), PointCode.ColorOf(code, reverse: true));
            var (expected, turned) = (places[map.Map(t)], places[map.Map(1 - t)]);
            if (plain != expected || reversed != turned)
            {
                Assert.Fail($"The position {t:R} gave {plain} and {reversed}; the CPU gives {expected} and {turned}.");
            }
        }

        for (var k = 0; k < 256; k++)
        {
            Assert.Equal(k > 0, (PointCode.ColorBits(k / 256.0) & 0x100) != 0);
            Assert.Equal(0U, PointCode.ColorBits((k + 0.5) / 256) & 0x100);
        }
    }

    /// <summary>A size is linear in the diameter, never 0, and gives the diameter back within half a step.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A scale from 2 to 512 DIPs, the widest range the size scale allows, and one from 5 to 5.
    ///
    /// Steps:
    /// - Make the size bits of 2, 257, 512, and 1,000 seeded diameters between, and read them back; then those of 5.
    ///
    /// Expected:
    /// - The sizes are 1, 32,768, and 65,535 at the ends and the middle, and each diameter comes back within 510 / 65,534 / 2.
    /// - The scale without a width gives the size 1 and the diameter 5. Every point is drawn, and the code 0 is not.
    /// </remarks>
    [Fact]
    public void SizeBits_AcrossTheRange_AreLinearInTheDiameter()
    {
        Assert.Equal(1U << 16, PointCode.SizeBits(2, 2, 512));
        Assert.Equal(32_768U << 16, PointCode.SizeBits(257, 2, 512));
        Assert.Equal(65_535U << 16, PointCode.SizeBits(512, 2, 512));
        var random = new Random(33);
        for (var i = 0; i < 1_000; i++)
        {
            var diameter = 2 + (510 * random.NextDouble());
            var code = PointCode.SizeBits(diameter, 2, 512);
            Assert.True(PointCode.IsDrawn(code));
            Assert.Equal(diameter, PointCode.DiameterOf(code, 2, 512), 510.0 / 65_534 / 2 * 1.000001);
        }

        Assert.Equal(1U << 16, PointCode.SizeBits(5, 5, 5));
        Assert.Equal(5, PointCode.DiameterOf(1U << 16, 5, 5));
        Assert.False(PointCode.IsDrawn(0));
    }
}
