namespace HyperPlot;

/// <summary>
/// How the values of a layer's points become their colors and sizes: the scales at one moment, which the workers read while
/// the plan may change its own (design §5.5.2 "行 R3d2 のエンコードの列").
/// </summary>
/// <param name="Color">The map of the color scale, or <see langword="null"/> without a color column.</param>
/// <param name="ColorTransform">The transform of the color scale's inner scale, or <see langword="null"/> for none.</param>
/// <param name="Size">The map of the size scale, or <see langword="null"/> without a size column.</param>
/// <param name="SizeTransform">The transform of the size scale's inner scale, or <see langword="null"/> for none.</param>
/// <remarks>
/// The color map, the palette, and <c>Reverse</c> are not in it: they change the table that a color number is looked up in,
/// and no point.
/// </remarks>
internal sealed record PointEncodingMap(ColorAxis? Color, IScale? ColorTransform, SizeAxis? Size, IScale? SizeTransform)
{
    /// <summary>Returns the map of the scales as they are now.</summary>
    /// <param name="color">The color scale of numbers, or <see langword="null"/>.</param>
    /// <param name="size">The size scale, or <see langword="null"/>.</param>
    /// <returns>The map.</returns>
    public static PointEncodingMap Of(ColorScale? color, SizeScale? size) => new(color?.Axis, color?.Transform, size?.Axis, size?.Transform);

    /// <summary>Writes the codes of points.</summary>
    /// <param name="colors">The color values in data units; empty without a color column.</param>
    /// <param name="mapped">A work area for the color values in the space of the scale, at least as long as <paramref name="codes"/>.</param>
    /// <param name="sizes">The size values in data units, which are overwritten; empty without a size column.</param>
    /// <param name="codes">Where the codes go.</param>
    /// <returns>The sum of the squares of the diameters of the drawn points, in DIPs squared: 0 without a size column.</returns>
    public double Encode(ReadOnlySpan<double> colors, Span<double> mapped, Span<double> sizes, Span<uint> codes)
    {
        // Every point has the least size until a column gives it another.
        codes.Fill(PointCode.SizeBits(0, 0, 0));
        if (Color is { } color)
        {
            colors = colors[..codes.Length];
            if (ColorTransform is { } transform)
            {
                mapped = mapped[..codes.Length];
                transform.Forward(colors, mapped);
                colors = mapped;
            }

            for (var i = 0; i < codes.Length; i++)
            {
                // As ColorScale.Of: a value that does not map, and the one value of a domain without a width, have no color.
                var t = double.IsFinite(colors[i]) ? color.Position(colors[i]) : double.NaN;
                codes[i] = double.IsNaN(t) ? 0 : codes[i] | PointCode.ColorBits(t);
            }
        }

        if (Size is not { } size)
        {
            return 0;
        }

        SizeTransform?.Forward(sizes, sizes);
        sizes = sizes[..codes.Length];
        var sum = 0.0;
        for (var i = 0; i < codes.Length; i++)
        {
            if (codes[i] == 0)
            {
                continue;
            }

            if (!double.IsFinite(sizes[i]))
            {
                codes[i] = 0;
                continue;
            }

            var square = size.SquareAt(sizes[i]);
            sum += square;
            codes[i] = (codes[i] & 0xFFFF) | PointCode.SizeBits(Math.Sqrt(square), size.Least, size.Greatest);
        }

        return sum;
    }
}
