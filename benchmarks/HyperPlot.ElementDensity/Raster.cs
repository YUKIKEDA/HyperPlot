// SPIKE (row R3e3, Issue #515). Not product code.
namespace HyperPlot.ElementDensity;

/// <summary>
/// The measure of one element in the bins of a square grid of side G over [0, 1]² (Issue #504 decision 6): a rect adds the
/// area it covers in each bin, a segment the length of it inside each bin, both in units of one bin's area or side, so that
/// a bin's value is the share of it the elements cover (rects) or the bin sides of line in it (segments).
/// </summary>
public static class Raster
{
    /// <summary>Calls add(ix, iy, measure) for every bin with a part of the element, exactly (double).</summary>
    public static void Visit<TAdd>(Kind kind, double x0, double y0, double x1, double y1, int g, ref TAdd add)
        where TAdd : struct, IAdd
    {
        if (kind == Kind.Rect)
        {
            Rect(x0 * g, y0 * g, x1 * g, y1 * g, g, ref add);
        }
        else
        {
            Segment(x0 * g, y0 * g, x1 * g, y1 * g, g, ref add);
        }
    }

    public static void Rect<TAdd>(double ax, double ay, double bx, double by, int g, ref TAdd add)
        where TAdd : struct, IAdd
    {
        ax = Math.Clamp(ax, 0, g);
        bx = Math.Clamp(bx, 0, g);
        ay = Math.Clamp(ay, 0, g);
        by = Math.Clamp(by, 0, g);
        var i0 = Math.Min((int)ax, g - 1);
        var i1 = Math.Min((int)Math.Ceiling(bx) - 1, g - 1);
        var j0 = Math.Min((int)ay, g - 1);
        var j1 = Math.Min((int)Math.Ceiling(by) - 1, g - 1);
        if (i1 < i0)
        {
            i1 = i0;
        }

        if (j1 < j0)
        {
            j1 = j0;
        }

        for (var j = j0; j <= j1; j++)
        {
            var oy = Math.Min(by, j + 1) - Math.Max(ay, j);
            for (var i = i0; i <= i1; i++)
            {
                var ox = Math.Min(bx, i + 1) - Math.Max(ax, i);
                var a = ox * oy;
                if (a > 0)
                {
                    add.Add(i, j, a);
                }
            }
        }
    }

    /// <summary>Walks the bins a segment crosses (Amanatides–Woo) and adds the length of each piece, in bin sides.</summary>
    public static void Segment<TAdd>(double ax, double ay, double bx, double by, int g, ref TAdd add)
        where TAdd : struct, IAdd
    {
        var dx = bx - ax;
        var dy = by - ay;
        var len = Math.Sqrt((dx * dx) + (dy * dy));
        var i = Math.Clamp((int)Math.Floor(ax), 0, g - 1);
        var j = Math.Clamp((int)Math.Floor(ay), 0, g - 1);
        if (len == 0)
        {
            return;
        }

        var stepX = dx > 0 ? 1 : dx < 0 ? -1 : 0;
        var stepY = dy > 0 ? 1 : dy < 0 ? -1 : 0;
        var tMaxX = stepX > 0 ? (i + 1 - ax) / dx : stepX < 0 ? (i - ax) / dx : double.PositiveInfinity;
        var tMaxY = stepY > 0 ? (j + 1 - ay) / dy : stepY < 0 ? (j - ay) / dy : double.PositiveInfinity;
        var tDeltaX = stepX != 0 ? stepX / dx : double.PositiveInfinity;
        var tDeltaY = stepY != 0 ? stepY / dy : double.PositiveInfinity;
        var t = 0.0;
        while (true)
        {
            var next = Math.Min(Math.Min(tMaxX, tMaxY), 1.0);
            if (next > t)
            {
                add.Add(i, j, (next - t) * len);
            }

            if (next >= 1.0)
            {
                return;
            }

            t = next;
            if (tMaxX <= tMaxY)
            {
                i += stepX;
                tMaxX += tDeltaX;
            }
            else
            {
                j += stepY;
                tMaxY += tDeltaY;
            }

            if ((uint)i >= (uint)g || (uint)j >= (uint)g)
            {
                return;
            }
        }
    }
}

public interface IAdd
{
    void Add(int i, int j, double m);
}

/// <summary>Adds the measure and the measure times the value into two double grids.</summary>
public struct AddWeighted : IAdd
{
    public double[] W;
    public double[] WV;
    public int G;
    public double Value;

    public void Add(int i, int j, double m)
    {
        var k = (j * G) + i;
        W[k] += m;
        WV[k] += m * Value;
    }
}

/// <summary>Adds the measure into a float grid (float accumulation, the cheap form).</summary>
public struct AddFloat : IAdd
{
    public float[] W;
    public float[] WV;
    public int G;
    public float Value;

    public void Add(int i, int j, double m)
    {
        var k = (j * G) + i;
        W[k] += (float)m;
        WV[k] += (float)m * Value;
    }
}

/// <summary>The pyramid of a float grid by 2 × 2 sums, from side G down to 1.</summary>
public static class Pyramid
{
    public static List<float[]> Build(float[] base0, int g)
    {
        var levels = new List<float[]> { base0 };
        var cur = base0;
        for (var s = g / 2; s >= 1; s /= 2)
        {
            var p = new float[s * s];
            var c = cur;
            var cs = s * 2;
            Parallel.For(0, s, j =>
            {
                for (var i = 0; i < s; i++)
                {
                    var k = (2 * j * cs) + (2 * i);
                    p[(j * s) + i] = (c[k] + c[k + 1]) + (c[k + cs] + c[k + cs + 1]);
                }
            });
            levels.Add(p);
            cur = p;
        }

        return levels;
    }
}
