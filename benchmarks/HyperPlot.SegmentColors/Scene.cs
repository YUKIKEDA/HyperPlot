using System.Numerics;
using System.Runtime.InteropServices;

namespace HyperPlot.SegmentColors;

/// <summary>
/// One element of a layer, as the GPU reads it (24 bytes): a rule or a segment is the line A–B; an errorbar is the line
/// A–B with a cap of half width <see cref="Cap"/> across each end, along the layer's cap axis. The color is premultiplied
/// RGBA8, R in the low byte.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Element
{
    public Vector2 A;
    public Vector2 B;
    public float Cap;
    public uint Color;

    public Element(Vector2 a, Vector2 b, float cap, uint color) => (A, B, Cap, Color) = (a, b, cap, color);
}

/// <summary>A layer of elements of one kind, drawn at one width on a white target.</summary>
internal sealed record Scene(string Name, int Width, int Height, float LineWidth, int Parts, Element[] Elements)
{
    /// <summary>The parts of an element, in record order: the line, then the low cap and the high cap (errorbar).</summary>
    public static int PartsOf(in Element e, Span<(Vector2 S, Vector2 T)> parts, int count)
    {
        parts[0] = (e.A, e.B);
        if (count == 1)
        {
            return 1;
        }

        // The caps run along x (a vertical errorbar, the design's unflipped one).
        var across = new Vector2(e.Cap, 0);
        parts[1] = (e.A - across, e.A + across);
        parts[2] = (e.B - across, e.B + across);
        return 3;
    }

    /// <summary>Premultiplies a straight RGBA color and packs it, R in the low byte.</summary>
    public static uint Pack(byte r, byte g, byte b, float alpha)
    {
        var a = (int)MathF.Round(alpha * 255);
        static uint M(int c, int a) => (uint)(((c * a) + 127) / 255);
        return M(r, a) | (M(g, a) << 8) | (M(b, a) << 16) | ((uint)a << 24);
    }

    // Eight distinct colors (matplotlib's tab10, less gray and olive), cycled by element.
    private static readonly (byte R, byte G, byte B)[] Palette =
    [
        (31, 119, 180), (255, 127, 14), (44, 160, 44), (214, 39, 40), (148, 103, 189), (140, 86, 75), (227, 119, 194), (23, 190, 207),
    ];

    private static uint Pick(int i, float alpha)
    {
        var c = Palette[i % Palette.Length];
        return Pack(c.R, c.G, c.B, alpha);
    }

    private static uint Random(ref ulong state, float alpha)
    {
        state ^= state >> 12;
        state ^= state << 25;
        state ^= state >> 27;
        var v = state * 0x2545F4914F6CDD1DUL;
        return Pack((byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24), alpha);
    }

    private static float Uniform(ref ulong state)
    {
        state ^= state >> 12;
        state ^= state << 25;
        state ^= state >> 27;
        return ((state * 0x2545F4914F6CDD1DUL) >> 40) / (float)(1 << 24);
    }

    /// <summary>The scenes the composites are compared on: each at two widths and two opacities.</summary>
    public static IEnumerable<Scene> Small()
    {
        foreach (var width in new[] { 1f, 3f })
        {
            foreach (var alpha in new[] { 1f, 0.5f })
            {
                var tag = $"w{width}-a{alpha}";
                yield return RuleOverlap(tag, width, alpha);
                yield return RuleTouch(tag, width, alpha);
                yield return RuleDense(tag, width, alpha);
                yield return SegmentCross(tag, width, alpha);
                yield return SegmentChain(tag, width, alpha);
                yield return SegmentDense(tag, width, alpha);
                yield return ErrorBarSingle(tag, width, alpha);
                yield return ErrorBarOverlap(tag, width, alpha);
                yield return ErrorBarTouch(tag, width, alpha);
                yield return ErrorBarDense(tag, width, alpha);
            }
        }
    }

    // Rules closer than their width, two of them at the same x.
    private static Scene RuleOverlap(string tag, float width, float alpha)
    {
        var list = new List<Element>();
        float[] xs = [30.0f, 30.4f, 30.8f, 31.2f, 31.6f, 32.0f, 80.25f, 80.25f, 80.25f, 81.0f];
        for (var i = 0; i < xs.Length; i++)
        {
            list.Add(new Element(new(xs[i], 0), new(xs[i], 96), 0, Pick(i, alpha)));
        }

        return new Scene($"rule-overlap-{tag}", 128, 96, width, 1, [.. list]);
    }

    // Rules one width apart at a fractional offset: the bodies touch, the anti-aliased edges share pixels.
    private static Scene RuleTouch(string tag, float width, float alpha)
    {
        var list = new List<Element>();
        for (var i = 0; i < 12; i++)
        {
            var x = 20.3f + (i * width);
            list.Add(new Element(new(x, 0), new(x, 96), 0, Pick(i, alpha)));
        }

        return new Scene($"rule-touch-{tag}", 128, 96, width, 1, [.. list]);
    }

    // 8 rules a pixel column, x ascending, random colors.
    private static Scene RuleDense(string tag, float width, float alpha)
    {
        var state = 0x52336534UL;
        var xs = new float[2048];
        for (var i = 0; i < xs.Length; i++)
        {
            xs[i] = 4 + (Uniform(ref state) * 248);
        }

        Array.Sort(xs);
        var list = new Element[xs.Length];
        for (var i = 0; i < xs.Length; i++)
        {
            list[i] = new Element(new(xs[i], 0), new(xs[i], 128), 0, Random(ref state, alpha));
        }

        return new Scene($"rule-dense-{tag}", 256, 128, width, 1, list);
    }

    // Segments crossing through one point and each other.
    private static Scene SegmentCross(string tag, float width, float alpha)
    {
        var list = new List<Element>();
        var c = new Vector2(64.3f, 48.6f);
        for (var i = 0; i < 8; i++)
        {
            var angle = i * MathF.PI / 8;
            var d = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * 40;
            list.Add(new Element(c - d, c + d, 0, Pick(i, alpha)));
        }

        list.Add(new Element(new(10.2f, 10.7f), new(118.1f, 30.3f), 0, Pick(8, alpha)));
        list.Add(new Element(new(10.2f, 30.3f), new(118.1f, 10.7f), 0, Pick(9, alpha)));
        return new Scene($"segment-cross-{tag}", 128, 96, width, 1, [.. list]);
    }

    // A zigzag cut into segments that share their ends: elements that only touch.
    private static Scene SegmentChain(string tag, float width, float alpha)
    {
        var list = new List<Element>();
        var previous = new Vector2(8.4f, 60.2f);
        for (var i = 0; i < 14; i++)
        {
            var next = new Vector2(8.4f + ((i + 1) * 8.1f), i % 2 == 0 ? 20.7f : 70.1f);
            list.Add(new Element(previous, next, 0, Pick(i, alpha)));
            previous = next;
        }

        // A run of short collinear segments, each a pixel long.
        for (var i = 0; i < 20; i++)
        {
            list.Add(new Element(new(20.5f + i, 85.3f), new(21.5f + i, 85.3f), 0, Pick(i, alpha)));
        }

        return new Scene($"segment-chain-{tag}", 128, 96, width, 1, [.. list]);
    }

    private static Scene SegmentDense(string tag, float width, float alpha)
    {
        var state = 0x53656735UL;
        var list = new Element[2000];
        for (var i = 0; i < list.Length; i++)
        {
            var a = new Vector2(4 + (Uniform(ref state) * 248), 4 + (Uniform(ref state) * 120));
            var d = new Vector2((Uniform(ref state) - 0.5f) * 30, (Uniform(ref state) - 0.5f) * 30);
            list[i] = new Element(a, a + d, 0, Random(ref state, alpha));
        }

        return new Scene($"segment-dense-{tag}", 256, 128, width, 1, list);
    }

    // Errorbars far apart: only the seams inside an element (the line and its caps).
    private static Scene ErrorBarSingle(string tag, float width, float alpha)
    {
        var list = new List<Element>
        {
            new(new(20.5f, 70.5f), new(20.5f, 20.5f), 3, Pick(0, alpha)),
            new(new(60.3f, 80.2f), new(60.3f, 10.7f), 3, Pick(1, alpha)),
            new(new(100.5f, 50.4f), new(100.5f, 49.9f), 3, Pick(2, alpha)),
        };
        return new Scene($"errorbar-single-{tag}", 128, 96, width, 3, [.. list]);
    }

    // Errorbars 2 pixels apart with caps 6 wide: neighbors' caps and lines overlap.
    private static Scene ErrorBarOverlap(string tag, float width, float alpha)
    {
        var list = new List<Element>();
        for (var i = 0; i < 20; i++)
        {
            var x = 20.3f + (i * 2);
            var low = 70f + (5 * MathF.Sin(i * 0.7f));
            var high = 25f - (5 * MathF.Cos(i * 0.9f));
            list.Add(new Element(new(x, low), new(x, high), 3, Pick(i, alpha)));
        }

        return new Scene($"errorbar-overlap-{tag}", 128, 96, width, 3, [.. list]);
    }

    // Errorbars one cap width apart, all ends at the same y: the caps' ends touch.
    private static Scene ErrorBarTouch(string tag, float width, float alpha)
    {
        var list = new List<Element>();
        for (var i = 0; i < 14; i++)
        {
            var x = 15.5f + (i * 6);
            list.Add(new Element(new(x, 70.5f), new(x, 25.5f), 3, Pick(i, alpha)));
        }

        return new Scene($"errorbar-touch-{tag}", 128, 96, width, 3, [.. list]);
    }

    // 4 errorbars a pixel column, x ascending, random colors.
    private static Scene ErrorBarDense(string tag, float width, float alpha)
    {
        var state = 0x45727242UL;
        var list = new Element[1024];
        for (var i = 0; i < list.Length; i++)
        {
            var x = 4 + (i * 248f / list.Length);
            var center = 64 + (30 * MathF.Sin(x / 20));
            var half = 5 + (Uniform(ref state) * 25);
            list[i] = new Element(new(x, center + half), new(x, center - half), 3, Random(ref state, alpha));
        }

        return new Scene($"errorbar-dense-{tag}", 256, 128, width, 3, list);
    }

    /// <summary>
    /// The timed scenes of Issue #516 at 1,920 × 1,080 and width 1: 131,072 opaque rules over the panel's height, x
    /// ascending and uniform; or 131,072 errorbars, x ascending and even, around a sine with random half lengths.
    /// </summary>
    public static Scene Timed(string kind, int count)
    {
        var state = 0x54696D65UL;
        var list = new Element[count];
        if (kind == "rule")
        {
            var xs = new float[count];
            for (var i = 0; i < count; i++)
            {
                xs[i] = Uniform(ref state) * 1920;
            }

            Array.Sort(xs);
            for (var i = 0; i < count; i++)
            {
                list[i] = new Element(new(xs[i], 0), new(xs[i], 1080), 0, Random(ref state, 1));
            }

            return new Scene($"rule-{count}", 1920, 1080, 1, 1, list);
        }

        for (var i = 0; i < count; i++)
        {
            var x = (i + 0.5f) * 1920f / count;
            var center = 540 + (300 * MathF.Sin(x * 3 * 2 * MathF.PI / 1920)) + ((Uniform(ref state) - 0.5f) * 40);
            var half = 20 + (Uniform(ref state) * 150);
            list[i] = new Element(new(x, center + half), new(x, center - half), 3, Random(ref state, 1));
        }

        return new Scene($"errorbar-{count}", 1920, 1080, 1, 3, list);
    }
}
