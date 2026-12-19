using System.Numerics;

namespace HyperPlot.SegmentColors;

/// <summary>
/// The composites on the CPU, each into an 8-bit premultiplied RGBA image on white. Coverage is the R2 formula at the
/// pixel center (design §5.3): saturate(0.5 + r − D) − saturate(0.5 − r − D), D the distance to the part.
/// </summary>
internal static class Cpu
{
    public static readonly string[] Names = ["reference", "owner", "parts", "last", "maxcov", "mean"];

    public static byte[] Draw(string name, Scene scene) => name switch
    {
        "reference" => Reference(scene),
        "owner" => Quads(scene, owner: true),
        "parts" => Quads(scene, owner: false),
        "last" => Union(scene, UnionColor.Last),
        "maxcov" => Union(scene, UnionColor.MaxCoverage),
        "mean" => Union(scene, UnionColor.Mean),
        _ => throw new ArgumentException(name),
    };

    public static byte[] White(Scene scene)
    {
        var image = new byte[scene.Width * scene.Height * 4];
        image.AsSpan().Fill(255);
        return image;
    }

    public static float Distance(Vector2 p, Vector2 s, Vector2 t)
    {
        var direction = t - s;
        var length = MathF.Sqrt(Vector2.Dot(direction, direction));
        var tangent = length > 1e-6f ? direction / length : new Vector2(1, 0);
        var along = Math.Clamp(Vector2.Dot(p - s, tangent), 0, length);
        return Vector2.Distance(p, s + (tangent * along));
    }

    public static float Coverage(float d, float r) => Saturate(0.5f + r - d) - Saturate(0.5f - r - d);

    private static float Saturate(float v) => Math.Clamp(v, 0, 1);

    /// <summary>Premultiplied over, rounded to 8 bits as a UNORM target stores it.</summary>
    private static void Over(byte[] image, int index, uint color, float coverage)
    {
        var sa = ((color >> 24) & 0xFF) / 255f * coverage;
        for (var c = 0; c < 4; c++)
        {
            var s = ((color >> (8 * c)) & 0xFF) / 255f * coverage;
            var d = image[index + c] / 255f;
            image[index + c] = (byte)Math.Clamp(MathF.Round((s + (d * (1 - sa))) * 255), 0, 255);
        }
    }

    private static (int X0, int Y0, int X1, int Y1) Box(Scene scene, ReadOnlySpan<(Vector2 S, Vector2 T)> parts, float reach)
    {
        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        foreach (var (s, t) in parts)
        {
            min = Vector2.Min(min, Vector2.Min(s, t));
            max = Vector2.Max(max, Vector2.Max(s, t));
        }

        return (
            Math.Max(0, (int)MathF.Floor(min.X - reach)),
            Math.Max(0, (int)MathF.Floor(min.Y - reach)),
            Math.Min(scene.Width, (int)MathF.Ceiling(max.X + reach) + 1),
            Math.Min(scene.Height, (int)MathF.Ceiling(max.Y + reach) + 1));
    }

    /// <summary>
    /// The reference with another rounding or order, to tell the GPU's rounding from its order: "away" rounds halves away
    /// from zero at each step, "float" keeps every step in float and rounds once, "reversed" draws the elements backwards.
    /// Also the count of elements that cover each pixel.
    /// </summary>
    public static byte[] Variant(Scene scene, string variant, int[]? depth = null)
    {
        var r = scene.LineWidth / 2;
        var image = new float[scene.Width * scene.Height * 4];
        image.AsSpan().Fill(1);
        var bytes = White(scene);
        Span<(Vector2, Vector2)> parts = stackalloc (Vector2, Vector2)[3];
        for (var i = 0; i < scene.Elements.Length; i++)
        {
            var e = scene.Elements[variant == "reversed" ? scene.Elements.Length - 1 - i : i];
            var n = Scene.PartsOf(e, parts, scene.Parts);
            var (x0, y0, x1, y1) = Box(scene, parts[..n], r + 1);
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var p = new Vector2(x + 0.5f, y + 0.5f);
                    var d = float.MaxValue;
                    for (var k = 0; k < n; k++)
                    {
                        d = MathF.Min(d, Distance(p, parts[k].Item1, parts[k].Item2));
                    }

                    var c = Coverage(d, r);
                    if (c <= 0)
                    {
                        continue;
                    }

                    var at = ((y * scene.Width) + x) * 4;
                    if (depth is not null)
                    {
                        depth[at / 4]++;
                    }

                    var sa = ((e.Color >> 24) & 0xFF) / 255f * c;
                    for (var ch = 0; ch < 4; ch++)
                    {
                        var s = ((e.Color >> (8 * ch)) & 0xFF) / 255f * c;
                        if (variant == "float")
                        {
                            image[at + ch] = s + (image[at + ch] * (1 - sa));
                        }
                        else
                        {
                            var v = (s + (bytes[at + ch] / 255f * (1 - sa))) * 255;
                            var mode = variant == "away" ? MidpointRounding.AwayFromZero : MidpointRounding.ToEven;
                            bytes[at + ch] = (byte)Math.Clamp(MathF.Round(v, mode), 0, 255);
                        }
                    }
                }
            }
        }

        if (variant == "float")
        {
            for (var i = 0; i < image.Length; i++)
            {
                bytes[i] = (byte)Math.Clamp(MathF.Round(image[i] * 255), 0, 255);
            }
        }

        return bytes;
    }

    /// <summary>The exact composite of Issue #516: each element alone (its parts' union), over the image in record order.</summary>
    private static byte[] Reference(Scene scene)
    {
        var image = White(scene);
        var r = scene.LineWidth / 2;
        Span<(Vector2, Vector2)> parts = stackalloc (Vector2, Vector2)[3];
        foreach (var e in scene.Elements)
        {
            var n = Scene.PartsOf(e, parts, scene.Parts);
            var (x0, y0, x1, y1) = Box(scene, parts[..n], r + 1);
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var p = new Vector2(x + 0.5f, y + 0.5f);
                    var d = float.MaxValue;
                    for (var k = 0; k < n; k++)
                    {
                        d = MathF.Min(d, Distance(p, parts[k].Item1, parts[k].Item2));
                    }

                    var c = Coverage(d, r);
                    if (c > 0)
                    {
                        Over(image, ((y * scene.Width) + x) * 4, e.Color, c);
                    }
                }
            }
        }

        return image;
    }

    /// <summary>Whether the pixel center p is inside the quad the vertex shader makes for the part (r + 1 around it).</summary>
    private static bool InQuad(Vector2 p, Vector2 s, Vector2 t, float reach)
    {
        var direction = t - s;
        var length = MathF.Sqrt(Vector2.Dot(direction, direction));
        var tangent = length > 1e-6f ? direction / length : new Vector2(1, 0);
        var normal = new Vector2(-tangent.Y, tangent.X);
        var along = Vector2.Dot(p - s, tangent);
        var across = Vector2.Dot(p - s, normal);
        return along >= -reach && along <= length + reach && MathF.Abs(across) <= reach;
    }

    /// <summary>
    /// One pass, one quad a part in record order, over the image. With <paramref name="owner"/>, a part's pixel is drawn
    /// only when the part is the nearest of its element's (ties to the first), with the coverage of the element's union:
    /// each element reaches each pixel once. Without it, each part is drawn on its own (the seams of an element twice).
    /// </summary>
    private static byte[] Quads(Scene scene, bool owner)
    {
        var image = White(scene);
        var r = scene.LineWidth / 2;
        var reach = r + 1;
        Span<(Vector2, Vector2)> parts = stackalloc (Vector2, Vector2)[3];
        foreach (var e in scene.Elements)
        {
            var n = Scene.PartsOf(e, parts, scene.Parts);
            for (var k = 0; k < n; k++)
            {
                var (x0, y0, x1, y1) = Box(scene, parts.Slice(k, 1), reach);
                for (var y = y0; y < y1; y++)
                {
                    for (var x = x0; x < x1; x++)
                    {
                        var p = new Vector2(x + 0.5f, y + 0.5f);
                        if (!InQuad(p, parts[k].Item1, parts[k].Item2, reach))
                        {
                            continue;
                        }

                        float d;
                        if (owner)
                        {
                            d = float.MaxValue;
                            var nearest = 0;
                            for (var j = 0; j < n; j++)
                            {
                                var dj = Distance(p, parts[j].Item1, parts[j].Item2);
                                if (dj < d)
                                {
                                    (d, nearest) = (dj, j);
                                }
                            }

                            if (nearest != k)
                            {
                                continue;
                            }
                        }
                        else
                        {
                            d = Distance(p, parts[k].Item1, parts[k].Item2);
                        }

                        var c = Coverage(d, r);
                        if (c > 0)
                        {
                            Over(image, ((y * scene.Width) + x) * 4, e.Color, c);
                        }
                    }
                }
            }
        }

        return image;
    }

    private enum UnionColor
    {
        Last,
        MaxCoverage,
        Mean,
    }

    /// <summary>
    /// The layer as one shape, as the three passes draw it today (MAX of R8 coverage), with one color a pixel picked from
    /// the elements that cover it: the last in record order, the one of the greatest coverage (ties to the later), or
    /// the coverage-weighted mean of their premultiplied colors.
    /// </summary>
    private static byte[] Union(Scene scene, UnionColor pick)
    {
        var count = scene.Width * scene.Height;
        var cover = new byte[count];
        var last = new int[count];
        var best = new int[count];
        var sums = new float[count * 5];
        var r = scene.LineWidth / 2;
        Span<(Vector2, Vector2)> parts = stackalloc (Vector2, Vector2)[3];
        for (var i = 0; i < scene.Elements.Length; i++)
        {
            var e = scene.Elements[i];
            var n = Scene.PartsOf(e, parts, scene.Parts);
            var (x0, y0, x1, y1) = Box(scene, parts[..n], r + 1);
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var p = new Vector2(x + 0.5f, y + 0.5f);
                    var d = float.MaxValue;
                    for (var k = 0; k < n; k++)
                    {
                        d = MathF.Min(d, Distance(p, parts[k].Item1, parts[k].Item2));
                    }

                    var c8 = (byte)MathF.Round(Coverage(d, r) * 255);
                    if (c8 == 0)
                    {
                        continue;
                    }

                    var at = (y * scene.Width) + x;
                    if (c8 >= cover[at])
                    {
                        best[at] = i;
                    }

                    cover[at] = Math.Max(cover[at], c8);
                    last[at] = i;
                    var w = c8 / 255f;
                    for (var ch = 0; ch < 4; ch++)
                    {
                        sums[(at * 5) + ch] += w * ((e.Color >> (8 * ch)) & 0xFF) / 255f;
                    }

                    sums[(at * 5) + 4] += w;
                }
            }
        }

        var image = White(scene);
        for (var at = 0; at < count; at++)
        {
            if (cover[at] == 0)
            {
                continue;
            }

            var coverage = cover[at] / 255f;
            uint color;
            if (pick == UnionColor.Mean)
            {
                var total = sums[(at * 5) + 4];
                color = 0;
                for (var ch = 0; ch < 4; ch++)
                {
                    color |= (uint)MathF.Round(sums[(at * 5) + ch] / total * 255) << (8 * ch);
                }
            }
            else
            {
                color = scene.Elements[pick == UnionColor.Last ? last[at] : best[at]].Color;
            }

            Over(image, at * 4, color, coverage);
        }

        return image;
    }

    /// <summary>The largest difference of a channel, and the pixels that differ by more than 1 and by more than 16.</summary>
    public static (int Max, int Over1, int Over16, int Drawn) Compare(byte[] a, byte[] b)
    {
        int max = 0, over1 = 0, over16 = 0, drawn = 0;
        for (var i = 0; i < a.Length; i += 4)
        {
            var m = 0;
            for (var c = 0; c < 4; c++)
            {
                m = Math.Max(m, Math.Abs(a[i + c] - b[i + c]));
            }

            if (a[i] != 255 || a[i + 1] != 255 || a[i + 2] != 255)
            {
                drawn++;
            }

            max = Math.Max(max, m);
            over1 += m > 1 ? 1 : 0;
            over16 += m > 16 ? 1 : 0;
        }

        return (max, over1, over16, drawn);
    }

    /// <summary>Writes an RGBA image as a 24-bit BMP (on white the alpha is 255).</summary>
    public static void WriteBmp(string path, byte[] rgba, int width, int height)
    {
        var stride = ((width * 3) + 3) & ~3;
        using var file = File.Create(path);
        using var w = new BinaryWriter(file);
        w.Write((byte)'B');
        w.Write((byte)'M');
        w.Write(54 + (stride * height));
        w.Write(0);
        w.Write(54);
        w.Write(40);
        w.Write(width);
        w.Write(-height);
        w.Write((short)1);
        w.Write((short)24);
        w.Write(0);
        w.Write(stride * height);
        w.Write(2835);
        w.Write(2835);
        w.Write(0);
        w.Write(0);
        var row = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = ((y * width) + x) * 4;
                row[(x * 3) + 0] = rgba[i + 2];
                row[(x * 3) + 1] = rgba[i + 1];
                row[(x * 3) + 2] = rgba[i];
            }

            w.Write(row);
        }
    }
}
