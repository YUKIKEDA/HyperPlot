namespace HyperPlot.Tests;

/// <summary>
/// The amounts of rectangles and segments in pixels (design §5.5.3 "行 R3e3 の大きなデータの道", Issue #504 Decision 6), against
/// sums that clip every element to every pixel.
/// </summary>
public sealed class AmountStripTests
{
    private const int Width = 12;
    private const int Height = 20;

    /// <summary>
    /// A strip holds, for each pixel, the area that the rectangles cover or the length of the segments in it, and the sums of
    /// those times the elements' values; a pixel of twice the size holds the sum of its four.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A strip of 12 × 20 pixels. 600 seeded elements around it, many partly outside: a third under a pixel in size, a
    ///   third some pixels long, a third longer than the strip; every tenth upright, every eleventh level, corners in either
    ///   order; a weight of 1.5 and a value each.
    ///
    /// Steps:
    /// - Add them to one strip; add the two halves of them to two strips and add those; do the same at half the scale.
    ///
    /// Expected:
    /// - Each pixel holds the sum of the clipped elements, to 1e-9, and so does the sum of the two halves. No pixel under a
    ///   sub-pixel element is 0. Each pixel of half the scale holds the sum of its four: an area over 4, a length over 2.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Amounts_MatchClippedElements(bool rects)
    {
        const double Weight = 1.5;
        var random = new Random(rects ? 1 : 2);
        var elements = new (double U0, double V0, double U1, double V1, double Value)[600];
        for (var i = 0; i < elements.Length; i++)
        {
            var size = (i % 3) switch
            {
                0 => 0.4,
                1 => 6.0,
                _ => 60.0,
            };
            var (u, v) = ((random.NextDouble() * 20) - 4, (random.NextDouble() * 30) - 5);
            var (du, dv) = ((random.NextDouble() - 0.5) * size, (random.NextDouble() - 0.5) * size);
            elements[i] = (u, v, i % 10 == 0 && !rects ? u : u + du, i % 11 == 0 && !rects ? v : v + dv, random.NextDouble() - 0.3);
        }

        var whole = Strip(elements, Width, Height, 1);
        var (half, other) = (Strip(elements[..300], Width, Height, 1, finish: false), Strip(elements[300..], Width, Height, 1, finish: false));
        half.Add(other);
        half.Finish();
        var small = Strip(elements, Width / 2, Height / 2, 0.5);
        for (var u = 0; u < Width; u++)
        {
            for (var v = 0; v < Height; v++)
            {
                var (amount, weighted) = (0.0, 0.0);
                foreach (var e in elements)
                {
                    var part = Weight * (rects ? Area(e, u, v) : Length(e, u, v));
                    (amount, weighted) = (amount + part, weighted + (part * e.Value));
                }

                Assert.Equal(amount, whole.Amounts(u)[v], 1e-9);
                Assert.Equal(weighted, whole.Weighted(u)[v], 1e-9);
                Assert.Equal(amount, half.Amounts(u)[v], 1e-9);
                Assert.Equal(weighted, half.Weighted(u)[v], 1e-9);
            }
        }

        for (var u = 0; u < Width / 2; u++)
        {
            for (var v = 0; v < Height / 2; v++)
            {
                var four =
                    whole.Amounts(2 * u)[2 * v]
                    + whole.Amounts(2 * u)[(2 * v) + 1]
                    + whole.Amounts((2 * u) + 1)[2 * v]
                    + whole.Amounts((2 * u) + 1)[(2 * v) + 1];
                Assert.Equal(four / (rects ? 4 : 2), small.Amounts(u)[v], 1e-9);
            }
        }

        // One element far under a pixel still has its amount.
        var tiny = Strip([(3.2, 4.2, 3.21, 4.21, 1)], Width, Height, 1);
        Assert.Equal(Weight * (rects ? 1e-4 : 0.01 * Math.Sqrt(2)), tiny.Amounts(3)[4], 1e-12);

        AmountStrip Strip((double U0, double V0, double U1, double V1, double Value)[] of, int width, int height, double scale, bool finish = true)
        {
            var strip = new AmountStrip();
            strip.Start(width, height, hasValues: true);
            foreach (var (u0, v0, u1, v1, value) in of)
            {
                if (rects)
                {
                    strip.AddRect(u0 * scale, v0 * scale, u1 * scale, v1 * scale, Weight, value);
                }
                else
                {
                    strip.AddLine(u0 * scale, v0 * scale, u1 * scale, v1 * scale, Weight, value);
                }
            }

            if (finish)
            {
                strip.Finish();
            }

            return strip;
        }
    }

    // The area of a rectangle inside a pixel.
    internal static double Area((double U0, double V0, double U1, double V1, double Value) e, int u, int v) =>
        Math.Max(0, Math.Min(Math.Max(e.U0, e.U1), u + 1) - Math.Max(Math.Min(e.U0, e.U1), u))
        * Math.Max(0, Math.Min(Math.Max(e.V0, e.V1), v + 1) - Math.Max(Math.Min(e.V0, e.V1), v));

    // The length of a segment inside a pixel: its share between the later of the entries and the earlier of the exits.
    internal static double Length((double U0, double V0, double U1, double V1, double Value) e, int u, int v)
    {
        var (enter, leave) = (0.0, 1.0);
        foreach (var (start, end, low) in ((double, double, int)[])[(e.U0, e.U1, u), (e.V0, e.V1, v)])
        {
            if (start == end)
            {
                if (start < low || start >= low + 1)
                {
                    return 0;
                }

                continue;
            }

            var (a, b) = ((low - start) / (end - start), (low + 1 - start) / (end - start));
            (enter, leave) = (Math.Max(enter, Math.Min(a, b)), Math.Min(leave, Math.Max(a, b)));
        }

        return Math.Max(0, leave - enter) * Math.Sqrt(((e.U1 - e.U0) * (e.U1 - e.U0)) + ((e.V1 - e.V0) * (e.V1 - e.V0)));
    }
}
