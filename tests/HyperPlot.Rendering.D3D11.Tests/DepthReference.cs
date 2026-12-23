using System.Numerics;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>
/// The CPU reference of the marks in three dimensions (design §10 row K1): a z-buffer of 16 × 16 samples a pixel. It shares
/// no decision with the product: it projects each point by itself from the matrix, finds where a segment crosses a face by
/// halving, and covers a sample when its distance to the stroke or the disc is within the radius, at the depth of the
/// segment's point nearest the sample. Opaque colors only; nothing blends.
/// </summary>
internal sealed class DepthReference(int width, int height, Color background)
{
    private const int Side = 16;
    private const int PerPixel = Side * Side;

    private readonly double[] _depth = NewDepth(width * height * PerPixel);
    private readonly Color[] _color = NewColor(width * height * PerPixel, background);
    private readonly bool[] _hit = new bool[width * height * PerPixel];

    /// <summary>Adds a polyline of a width in pixels, cut where its depth leaves [0, 1].</summary>
    public void Line(ReadOnlySpan<Vector3> points, float lineWidth, Color color, double[] matrix)
    {
        for (var i = 1; i < points.Length; i++)
        {
            var (a, b) = (points[i - 1], points[i]);
            if (Inside(a, b, matrix) is not var (from, to))
            {
                continue;
            }

            var p = Project(At(a, b, from), matrix);
            var q = Project(At(a, b, to), matrix);
            Stroke(p, q, lineWidth / 2, color);
        }
    }

    /// <summary>Adds a disc of a diameter in pixels at each center whose depth is in [0, 1].</summary>
    public void Discs(ReadOnlySpan<Vector3> centers, Func<int, Color> color, float size, double[] matrix)
    {
        for (var i = 0; i < centers.Length; i++)
        {
            var p = Project(At(centers[i], centers[i], 0), matrix);
            if (p.Z is >= 0 and <= 1)
            {
                Stroke(p, p, size / 2, color(i));
            }
        }
    }

    /// <summary>Returns the mean color of each pixel's samples, 0 to 1, R, G, and B.</summary>
    public float[] Image()
    {
        var image = new float[width * height * 3];
        for (var pixel = 0; pixel < width * height; pixel++)
        {
            var (r, g, b) = (0, 0, 0);
            foreach (var c in _color.AsSpan(pixel * PerPixel, PerPixel))
            {
                r += c.R;
                g += c.G;
                b += c.B;
            }

            image[pixel * 3] = r / 255f / PerPixel;
            image[(pixel * 3) + 1] = g / 255f / PerPixel;
            image[(pixel * 3) + 2] = b / 255f / PerPixel;
        }

        return image;
    }

    /// <summary>Returns, for each pixel, whether the 3 × 3 pixels around it have a sample of a shape: where the errors count.</summary>
    public bool[] Touched() => Around(pixel => _hit.AsSpan(pixel * PerPixel, PerPixel).Contains(true), any: true);

    /// <summary>Returns, for each pixel, whether every sample of the 3 × 3 pixels around it has one color: far from every edge.</summary>
    public bool[] Pure()
    {
        var one = Around(pixel => !_color.AsSpan(pixel * PerPixel, PerPixel).ContainsAnyExcept(_color[pixel * PerPixel]), any: false);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var color = _color[((y * width) + x) * PerPixel];
                foreach (var pixel in Near(x, y))
                {
                    one[(y * width) + x] &= _color[pixel * PerPixel] == color;
                }
            }
        }

        return one;
    }

    private static double[] NewDepth(int count)
    {
        var depth = new double[count];
        Array.Fill(depth, double.PositiveInfinity);
        return depth;
    }

    private static Color[] NewColor(int count, Color color)
    {
        var colors = new Color[count];
        Array.Fill(colors, color);
        return colors;
    }

    private static (double X, double Y, double Z) At(Vector3 a, Vector3 b, double t) =>
        (a.X + ((b.X - (double)a.X) * t), a.Y + ((b.Y - (double)a.Y) * t), a.Z + ((b.Z - (double)a.Z) * t));

    /// <summary>
    /// The part of a segment whose depth is in [0, 1], as its two parameters; null when there is none. A segment crosses each
    /// face at most once, so the part is one interval: a point of it is looked for at 4,096 steps, then each end by halving.
    /// </summary>
    private (double From, double To)? Inside(Vector3 a, Vector3 b, double[] matrix)
    {
        bool In(double t) => Project(At(a, b, t), matrix).Z is >= 0 and <= 1;
        double? some = null;
        for (var i = 0; i <= 4096 && some is null; i++)
        {
            some = In(i / 4096.0) ? i / 4096.0 : null;
        }

        return some is not { } inside ? null : (Edge(0, inside), Edge(1, inside));

        double Edge(double outside, double inner)
        {
            if (In(outside))
            {
                return outside;
            }

            for (var i = 0; i < 60; i++)
            {
                var middle = (outside + inner) / 2;
                if (In(middle))
                {
                    inner = middle;
                }
                else
                {
                    outside = middle;
                }
            }

            return inner;
        }
    }

    /// <summary>The pixel and the depth of a position on a panel of the whole image; a NaN depth behind the camera.</summary>
    private (double X, double Y, double Z) Project((double X, double Y, double Z) p, double[] m)
    {
        double Row(int r) => (m[r * 4] * p.X) + (m[(r * 4) + 1] * p.Y) + (m[(r * 4) + 2] * p.Z) + m[(r * 4) + 3];
        var w = Row(3);
        return w > 0
            ? ((Row(0) / w * 0.5 * width) + (0.5 * width), (0.5 * height) - (Row(1) / w * 0.5 * height), Row(2) / w)
            : (double.NaN, double.NaN, double.NaN);
    }

    private void Stroke((double X, double Y, double Z) p, (double X, double Y, double Z) q, double radius, Color color)
    {
        var (dx, dy) = (q.X - p.X, q.Y - p.Y);
        var lengthSquared = (dx * dx) + (dy * dy);
        var x0 = (int)Math.Clamp(Math.Floor(Math.Min(p.X, q.X) - radius), 0, width);
        var x1 = (int)Math.Clamp(Math.Ceiling(Math.Max(p.X, q.X) + radius), 0, width);
        var y0 = (int)Math.Clamp(Math.Floor(Math.Min(p.Y, q.Y) - radius), 0, height);
        var y1 = (int)Math.Clamp(Math.Ceiling(Math.Max(p.Y, q.Y) + radius), 0, height);
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                for (var k = 0; k < PerPixel; k++)
                {
                    var sx = x + (((k % Side) + 0.5) / Side) - p.X;
                    var sy = y + (((k / Side) + 0.5) / Side) - p.Y;
                    var t = lengthSquared > 0 ? Math.Clamp(((sx * dx) + (sy * dy)) / lengthSquared, 0, 1) : 0;
                    var (ex, ey) = (sx - (dx * t), sy - (dy * t));
                    var depth = p.Z + ((q.Z - p.Z) * t);
                    var at = (((y * width) + x) * PerPixel) + k;
                    if ((ex * ex) + (ey * ey) > radius * radius)
                    {
                        continue;
                    }

                    _hit[at] = true;
                    if (depth < _depth[at])
                    {
                        _depth[at] = depth;
                        _color[at] = color;
                    }
                }
            }
        }
    }

    private bool[] Around(Func<int, bool> holds, bool any)
    {
        var each = Enumerable.Range(0, width * height).Select(holds).ToArray();
        var around = new bool[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                around[(y * width) + x] = any ? Near(x, y).Any(p => each[p]) : Near(x, y).All(p => each[p]);
            }
        }

        return around;
    }

    private IEnumerable<int> Near(int x, int y)
    {
        for (var ny = Math.Max(y - 1, 0); ny <= Math.Min(y + 1, height - 1); ny++)
        {
            for (var nx = Math.Max(x - 1, 0); nx <= Math.Min(x + 1, width - 1); nx++)
            {
                yield return (ny * width) + nx;
            }
        }
    }
}
