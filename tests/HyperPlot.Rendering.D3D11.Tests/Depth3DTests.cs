using System.Numerics;
using System.Security.Cryptography;
using HyperPlot.Testing;
using TerraFX.Interop.DirectX;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>
/// The polylines and markers in three dimensions with depth, on WARP (design §5.3 "深度", §10 row K1, ADR 0004, row K1b).
/// Windows only.
/// </summary>
public sealed class Depth3DTests
{
    private const int Size = 64;
    private const int Width = 480;
    private const int Height = 360;
    private static readonly Color White = new(255, 255, 255, 255);
    private static readonly Color Red = new(220, 40, 30, 255);
    private static readonly Color Blue = new(30, 70, 200, 255);

    private static readonly Color[] Palette =
    [
        new(31, 119, 180, 255),
        new(255, 127, 14, 255),
        new(44, 160, 44, 255),
        new(214, 39, 40, 255),
        new(148, 103, 189, 255),
        new(140, 86, 75, 255),
        new(227, 119, 194, 255),
        new(127, 127, 127, 255),
    ];

    /// <summary>Every kind of stroke: round, dashed, and those drawn with 32 samples.</summary>
    public static TheoryData<LineStyle> Strokes =>
        [
            new LineStyle(Blue, 1),
            new LineStyle(new Color(30, 70, 200, 140), 3),
            new LineStyle(Blue, 2.5f, new LineDash(7, 4, 2)),
            new LineStyle(Blue, 4) { Join = LineJoin.Miter, Cap = LineCap.Butt },
            new LineStyle(new Color(30, 70, 200, 140), 5) { Join = LineJoin.Bevel, Cap = LineCap.Square },
            new LineStyle(Blue, 3, LineDash.Of(6, 3, 1, 3)) { Join = LineJoin.Round, Cap = LineCap.Butt },
            new LineStyle(Blue, 3, new LineDash(9, 5)) { Join = LineJoin.Miter, Cap = LineCap.Square },
        ];

    /// <summary>
    /// Lines that cross and pass behind each other and themselves are within the design's tolerances of the reference, and
    /// two draws give the same bytes (design §10 row K1).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 480 × 360 WARP target; a perspective camera around the box [−1, 1]³; width 2. Two seeded scenes: 4 closed knots of
    ///   1,500 segments, and 8 random walks of 1,000 segments.
    ///
    /// Steps:
    /// - Draw each scene with TestWrite; draw it again on another backend; compare the first with the reference.
    ///
    /// Expected:
    /// - Over the pixels a line touches, an error of at most 0.05 in the mean and 0.35 at p99, and more than 0.5 at no more than
    ///   0.05 % of them; at most 0.07 elsewhere. The two draws' SHA-256 are equal.
    /// </remarks>
    [Theory]
    [InlineData("knot")]
    [InlineData("walk")]
    public void Lines_CrossingEachOther_AreWithinTheTolerances(string scene)
    {
        var matrix = Camera(Width, Height, 0.7);
        var lines = scene == "knot" ? Knots(4, 1500) : Walks(8, 1000);
        var list = new RenderList();
        list.SetTransform(Panel(matrix, Width, Height));
        var reference = new DepthReference(Width, Height, White);
        for (var i = 0; i < lines.Length; i++)
        {
            list.DrawPolyline3D(lines[i], new LineStyle(Palette[i], 2), DepthMode.TestWrite);
            reference.Line(lines[i], 2, Palette[i], matrix);
        }

        CheckStatistics(reference, list, mean: 0.05, p99: 0.35, over: 0.0005, outside: 0.07);
    }

    /// <summary>
    /// Markers that hide each other are within the design's tolerances of the reference, and two draws give the same bytes
    /// (design §10 row K1).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 480 × 360 WARP target; a perspective camera around the box [−1, 1]³; opaque discs of 8 colors, seeded: 6,000
    ///   uniform ones of 4 pixels, 3,000 uniform ones of 10 pixels, and 3,000 of 10 pixels along the knots.
    ///
    /// Steps:
    /// - Draw each scene in one call with TestWrite; draw it again on another backend; compare the first with the reference.
    ///
    /// Expected:
    /// - Over the pixels a disc touches, an error of at most 0.08 in the mean and 0.35 at p99, and more than 0.5 at no more than
    ///   0.01 % of them; at most 0.16 elsewhere. The two draws' SHA-256 are equal.
    /// </remarks>
    [Theory]
    [InlineData("uniform", 6000, 4f)]
    [InlineData("uniform", 3000, 10f)]
    [InlineData("knot", 3000, 10f)]
    public void Markers_HidingEachOther_AreWithinTheTolerances(string scene, int count, float size)
    {
        var matrix = Camera(Width, Height, 0.7);
        var centers = scene == "knot" ? Knots(4, count / 4).SelectMany(k => k).ToArray() : Uniform(count);
        var colors = Colors(centers.Length);
        var list = new RenderList();
        list.SetTransform(Panel(matrix, Width, Height));
        list.DrawMarkers3D(centers, colors, default, default, new MarkerStyle(White, size), DepthMode.TestWrite);
        var reference = new DepthReference(Width, Height, White);
        reference.Discs(centers, i => colors[i], size, matrix);

        CheckStatistics(reference, list, mean: 0.08, p99: 0.35, over: 0.0001, outside: 0.16);
    }

    /// <summary>
    /// The order opaque marks are recorded in does not change which one shows: with TestWrite the nearest does (design §5.3 "深度").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 400 uniform discs of 12 pixels in one call, each of a color of its own, and 4 thick lines (width 7) across the box, on a 480 × 360 WARP target.
    ///
    /// Steps:
    /// - Draw the lines, then the discs; then the discs in reverse, then the lines in reverse; read both.
    ///
    /// Expected:
    /// - At every pixel whose 3 × 3 neighborhood shows one mark alone in the reference (over 10,000 of them), both images have
    ///   exactly that mark's color. (On an edge the two orders blend differently.)
    /// </remarks>
    [Fact]
    public void OpaqueMarks_RecordedInEitherOrder_ShowTheNearest()
    {
        var matrix = Camera(Width, Height, 0.4);
        var centers = Uniform(400);

        // A color of its own for each disc: between two of one color, the pixels of an edge would count as far from every edge.
        var colors = Enumerable.Range(0, centers.Length).Select(i => new Color((byte)(i * 37), (byte)(i * 101), (byte)(i >> 1), 255)).ToArray();
        Vector3[][] lines =
        [
            [new(-1, -1, -1), new(1, 1, 1)],
            [new(1, -1, -1), new(-1, 1, 1)],
            [new(-1, 0, 0), new(1, 0.1f, 0)],
            [new(0, -1, 0.5f), new(0, 1, -0.5f)],
        ];
        var reference = new DepthReference(Width, Height, White);
        reference.Discs(centers, i => colors[i], 12, matrix);
        for (var i = 0; i < lines.Length; i++)
        {
            reference.Line(lines[i], 7, Palette[i], matrix);
        }

        var forward = new RenderList();
        forward.SetTransform(Panel(matrix, Width, Height));
        for (var i = 0; i < lines.Length; i++)
        {
            forward.DrawPolyline3D(lines[i], new LineStyle(Palette[i], 7), DepthMode.TestWrite);
        }

        forward.DrawMarkers3D(centers, colors, default, default, new MarkerStyle(White, 12), DepthMode.TestWrite);
        var backward = new RenderList();
        backward.SetTransform(Panel(matrix, Width, Height));
        backward.DrawMarkers3D(
            centers.Reverse().ToArray(),
            colors.Reverse().ToArray(),
            default,
            default,
            new MarkerStyle(White, 12),
            DepthMode.TestWrite
        );
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            backward.DrawPolyline3D(lines[i], new LineStyle(Palette[i], 7), DepthMode.TestWrite);
        }

        var expected = reference.Image();
        var pure = reference.Pure();
        var touched = reference.Touched();
        var marks = Enumerable.Range(0, pure.Length).Count(p => pure[p] && touched[p]);
        Assert.True(marks > 10_000, $"{marks} pixels show one mark alone.");
        foreach (var image in new[] { Draw(forward, Width, Height), Draw(backward, Width, Height) })
        {
            for (var p = 0; p < pure.Length; p++)
            {
                if (pure[p])
                {
                    Assert.True(
                        image[p * 4] == MathF.Round(expected[p * 3] * 255)
                            && image[(p * 4) + 1] == MathF.Round(expected[(p * 3) + 1] * 255)
                            && image[(p * 4) + 2] == MathF.Round(expected[(p * 3) + 2] * 255),
                        $"({p % Width}, {p / Width}): {image[p * 4]}, {image[(p * 4) + 1]}, {image[(p * 4) + 2]}."
                    );
                }
            }
        }
    }

    /// <summary>
    /// Each depth mode tests and writes as it says, for lines of both kinds and for markers, in every pair of them (design
    /// §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 64 × 64 WARP target, positions in pixels and depth. The first mark is red and the second blue; each is a
    ///   round line, a line with butt caps, or a disc, 12 pixels thick, over the center. The first draws at depth 0.5
    ///   with TestWrite, Test, or None; the second at 0.2 or 0.8 with each mode.
    ///
    /// Steps:
    /// - Clear, draw the pair, and read the center pixel, for the 162 combinations.
    ///
    /// Expected:
    /// - Red exactly when the first mark wrote (TestWrite), the second lies behind it (0.8), and tests (Test or TestWrite); blue
    ///   otherwise.
    /// </remarks>
    [Fact]
    public void Modes_EveryPairOfMarks_TestAndWriteAsNamed()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(Size, Size, DepthFormat.Float32));
        var list = new RenderList();
        var pixels = new byte[Size * Size * 4];
        DepthMode[] modes = [DepthMode.None, DepthMode.Test, DepthMode.TestWrite];
        for (var kinds = 0; kinds < 9; kinds++)
        {
            foreach (var first in modes)
            {
                foreach (var second in modes)
                {
                    foreach (var depth in (float[])[0.2f, 0.8f])
                    {
                        list.Clear();
                        list.SetTransform(Pixels());
                        Mark(list, kinds / 3, Red, 0.5f, first);
                        Mark(list, kinds % 3, Blue, depth, second);
                        target.Clear(White);
                        backend.Draw(target, list);
                        target.ReadPixels(pixels);
                        var expected = first == DepthMode.TestWrite && depth > 0.5f && second != DepthMode.None ? Red : Blue;
                        var at = ((32 * Size) + 32) * 4;
                        Assert.True(
                            (pixels[at], pixels[at + 1], pixels[at + 2]) == (expected.R, expected.G, expected.B),
                            $"Kinds {kinds / 3} then {kinds % 3}, {first} then {second} at {depth}: {pixels[at]}, {pixels[at + 1]}, {pixels[at + 2]}."
                        );
                    }
                }
            }
        }

        static void Mark(RenderList list, int kind, Color color, float depth, DepthMode mode)
        {
            if (kind == 2)
            {
                list.DrawMarkers3D([new(32.5f, 32.5f, depth)], new MarkerStyle(color, 12), mode);
                return;
            }

            var cap = kind == 0 ? LineCap.Round : LineCap.Butt;
            list.DrawPolyline3D([new(10, 32.5f, depth), new(54, 32.5f, depth)], new LineStyle(color, 12) { Join = LineJoin.Round, Cap = cap }, mode);
        }
    }

    /// <summary>
    /// A line on a plane that faces the screen is the two-dimensional line, pixel for pixel, for every kind of stroke and
    /// each depth mode (design §13.2 "行 K1": the styles are those of the plane).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two 64 × 64 WARP targets; a zigzag with a sharp turn, a break, and a run of two equal points; a clip.
    ///
    /// Steps:
    /// - Draw it with DrawPolyline, and with DrawPolyline3D at depth 0.5 with each mode.
    ///
    /// Expected:
    /// - The bytes are equal.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Strokes))]
    public void Strokes_AtOneDepth_AreTheTwoDimensionalLines(LineStyle style)
    {
        Vector2[] points =
        [
            new(6, 8),
            new(50.5f, 14.25f),
            new(9, 24),
            new(40, 50),
            new(float.NaN, 0),
            new(20, 56),
            new(20, 56),
            new(float.NaN, 0),
            new(52, 30),
            new(52, 58),
        ];
        var flat = new RenderList();
        flat.SetClip(4, 4, 54, 50);
        flat.DrawPolyline(points, style);
        var expected = Draw(flat, Size, Size);

        foreach (var mode in Enum.GetValues<DepthMode>())
        {
            var list = new RenderList();
            list.SetClip(4, 4, 54, 50);
            list.SetTransform(Pixels());
            list.DrawPolyline3D([.. points.Select(p => new Vector3(p, 0.5f))], style, mode);
            Assert.Equal(expected, Draw(list, Size, Size));
        }
    }

    /// <summary>
    /// Markers on a plane that faces the screen are the two-dimensional markers, for every shape and each depth mode
    /// (design §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two 64 × 64 WARP targets; one translucent marker of each of the six shapes, apart from one another, of sizes 9 to 14
    ///   at centers with other fractions of a pixel; a NaN center and a size of 0 among them.
    ///
    /// Steps:
    /// - Draw them with DrawMarkers, and with DrawMarkers3D at depth 0.5 with each mode.
    ///
    /// Expected:
    /// - Every byte is the same where each premultiplied channel c is one for which c · (1 / 255) and c / 255 are the same
    ///   float. For the others no byte differs by more than 1: the shader multiplies the packed channel by the float nearest 1 / 255,
    ///   the CPU divides it by 255 for the two-dimensional marker, and a sum near half a byte then rounds the other way. The two
    ///   passes of TestWrite cover each pixel once.
    /// </remarks>
    /// <param name="red">The red of the first marker; each next one has 6 more.</param>
    /// <param name="green">The green of every marker.</param>
    /// <param name="blue">The blue of every marker.</param>
    /// <param name="most">The greatest difference of a byte.</param>
    [Theory]
    [InlineData(110, 120, 140, 0)] // premultiplied by 150 / 255: 65 to 89, 71, 82, all the same float both ways
    [InlineData(90, 90, 200, 1)] // 53 to 78, 53, 118: 53 and 118 are not
    public void Markers_AtOneDepth_AreTheTwoDimensionalMarkers(byte red, byte green, byte blue, int most)
    {
        Vector2[] centers =
        [
            new(10.25f, 12.5f),
            new(30, 12),
            new(50.75f, 11.3f),
            new(12, 45),
            new(31.5f, 44.5f),
            new(52, 46),
            new(float.NaN, 3),
            new(30, 28),
        ];
        float[] sizes = [9, 10, 11, 12, 13, 14, 9, 0];
        var shapes = Enum.GetValues<MarkerShape>().Append(MarkerShape.Circle).Append(MarkerShape.Circle).ToArray();
        var colors = centers.Select((_, i) => new Color((byte)(red + (i * 6)), green, blue, 150)).ToArray();
        var style = new MarkerStyle(White, 5, MarkerShape.Circle, 2.5f);
        var flat = new RenderList();
        flat.DrawMarkers(centers, colors, sizes, shapes, style);
        var expected = Draw(flat, Size, Size);

        foreach (var mode in Enum.GetValues<DepthMode>())
        {
            var list = new RenderList();
            list.SetTransform(Pixels());
            list.DrawMarkers3D([.. centers.Select(p => new Vector3(p, 0.5f))], colors, sizes, shapes, style, mode);
            var actual = Draw(list, Size, Size).Zip(expected, (a, b) => Math.Abs(a - b)).Max();
            Assert.True(actual <= most, $"{mode}: a byte differs by {actual}.");
        }
    }

    /// <summary>
    /// A segment that crosses the near face, the far face, or both is cut there, not dropped (design §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 480 × 360 WARP target; a perspective camera around the box [−1, 1]³. Lines of width 3 from the box's middle past the
    ///   camera, from the middle to far behind the box, through both faces, and wholly behind the camera; and a polyline that
    ///   leaves the near face and comes back.
    ///
    /// Steps:
    /// - Draw them with TestWrite; compare with the reference, which finds the crossings by halving.
    ///
    /// Expected:
    /// - Over 800 pixels are touched, and the statistics are within the lines' tolerances.
    /// </remarks>
    [Fact]
    public void Lines_CrossingTheFaces_AreCutThere()
    {
        var matrix = Camera(Width, Height, 0.7);
        var eye = Eye(0.7);
        var side = Vector3.Normalize(Vector3.Cross(eye, Vector3.UnitZ));
        Vector3[][] lines =
        [
            [new(0, 0, 0), (eye * 1.5f) + (side * 0.8f)],
            [new(0.1f, 0, 0.4f), (eye * -3) - (side * 2)],
            [(eye * 1.4f) - side, (eye * -2) + (side * 3)],
            [eye * 1.2f, (eye * 2) + side],
            [new(0, 0, -0.6f), (eye * 1.3f) - (side * 0.5f), side * 0.9f],
        ];
        var list = new RenderList();
        list.SetTransform(Panel(matrix, Width, Height));
        var reference = new DepthReference(Width, Height, White);
        for (var i = 0; i < lines.Length; i++)
        {
            list.DrawPolyline3D(lines[i], new LineStyle(Palette[i], 3), DepthMode.TestWrite);
            reference.Line(lines[i], 3, Palette[i], matrix);
        }

        var touched = reference.Touched().Count(t => t);
        Assert.True(touched > 800, $"{touched} pixels are touched.");
        CheckStatistics(reference, list, mean: 0.05, p99: 0.35, over: 0.0005, outside: 0.07);
    }

    /// <summary>
    /// A marker or a line exactly on the near or the far face is drawn, and one past it is not (design §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 64 × 64 WARP target, cleared to depth 1. Positions in pixels, and a z that is the depth + 1: the subtraction in the
    ///   matrix leaves a rounding of the size of z's own.
    ///
    /// Steps:
    /// - Draw discs at depths 0, 1, 0 − 2^-22, and 1 + 2^-22, and at −0.01 and 1.01; a line at depth 1, and one at 1.01.
    ///
    /// Expected:
    /// - The first four discs, which the rounding of a float could put there, and the line at 1 show at their centers; the others do not.
    /// </remarks>
    [Fact]
    public void Marks_OnTheFaces_AreDrawnAndPastThemAreNot()
    {
        var list = new RenderList();
        list.SetTransform(Panel([2.0 / Size, 0, 0, -1, 0, -2.0 / Size, 0, 1, 0, 0, 1, -1, 0, 0, 0, 1], Size, Size));
        var step = MathF.Pow(2, -22);
        float[] depths = [1, 2, 1 - step, 2 + step, 0.99f, 2.01f];
        list.DrawMarkers3D([.. depths.Select((d, i) => new Vector3(8.5f + (i * 9), 10.5f, d))], new MarkerStyle(Red, 6), DepthMode.TestWrite);
        var line = new LineStyle(Red, 4);
        list.DrawPolyline3D([new(5, 30.5f, 2), new(60, 30.5f, 2)], line, DepthMode.TestWrite);
        list.DrawPolyline3D([new(5, 50.5f, 2.01f), new(60, 50.5f, 2.01f)], line, DepthMode.TestWrite);

        var pixels = Draw(list, Size, Size);

        bool Shows(int x, int y) => pixels[((y * Size) + x) * 4] == Red.R && pixels[(((y * Size) + x) * 4) + 1] == Red.G;
        Assert.Equal([true, true, true, true, false, false], Enumerable.Range(0, 6).Select(i => Shows(8 + (i * 9), 10)));
        Assert.Equal((true, false), (Shows(30, 30), Shows(30, 50)));
    }

    /// <summary>
    /// A line seen from its end shows its nearer end's depth (design §5.3 "深度").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 64 × 64 WARP target, positions in pixels and depth; a disc at depth 0.5 that wrote its depth.
    ///
    /// Steps:
    /// - Draw a line of width 6 over the disc's center whose ends are the same pixel at depths 0.9 and 0.1; read.
    ///
    /// Expected:
    /// - The center shows the line's color.
    /// </remarks>
    [Fact]
    public void Line_SeenFromItsEnd_HasTheDepthOfItsNearerEnd()
    {
        var list = new RenderList();
        list.SetTransform(Pixels());
        list.DrawMarkers3D([new(32.5f, 32.5f, 0.5f)], new MarkerStyle(Red, 20), DepthMode.TestWrite);
        list.DrawPolyline3D([new(32.5f, 32.5f, 0.9f), new(32.5f, 32.5f, 0.1f)], new LineStyle(Blue, 6), DepthMode.TestWrite);

        var pixels = Draw(list, Size, Size);

        Assert.Equal([Blue.R, Blue.G, Blue.B, 255], pixels.AsSpan(((32 * Size) + 32) * 4, 4).ToArray());
    }

    /// <summary>
    /// The two-dimensional commands draw the same pixels whatever the depth texture holds, and change no depth (design §5.3 "深度").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Three 64 × 64 WARP targets: one without depth, one with, and one with whose whole depth is first written at 0 by a marker
    ///   of the background's color.
    ///
    /// Steps:
    /// - Draw a rectangle, a line, a line with butt caps, columns, and markers on each; on the last, then draw a blue marker at
    ///   depth 0.5 with Test.
    ///
    /// Expected:
    /// - The three images are equal, and the marker at 0.5 changes nothing: the depth is still 0.
    /// </remarks>
    [Fact]
    public void TwoDimensionalCommands_OnADepthTarget_NeitherTestNorWrite()
    {
        var expected = Read(DepthFormat.None, cover: false);
        Assert.Contains(expected, b => b != 255);
        Assert.Equal(expected, Read(DepthFormat.Float32, cover: false));
        Assert.Equal(expected, Read(DepthFormat.Float32, cover: true));

        static byte[] Read(DepthFormat depth, bool cover)
        {
            using var backend = D3D11Backend.Create(useWarp: true);
            using var target = backend.CreateRenderTarget(new RenderTargetDescription(Size, Size, depth));
            target.Clear(White);
            var list = new RenderList();
            list.SetTransform(Pixels());
            if (cover)
            {
                list.DrawMarkers3D([new(32, 32, 0)], new MarkerStyle(White, 200), DepthMode.TestWrite);
            }

            list.DrawRect(3, 3, 20.5f, 9, Red);
            list.DrawPolyline([new(4, 60), new(60, 20)], new LineStyle(Blue, 2));
            list.DrawPolyline([new(4, 20), new(60, 58)], new LineStyle(Blue, 3) { Join = LineJoin.Miter, Cap = LineCap.Butt });
            list.DrawColumns([new ColumnTrapezoid(30, 40, 30, 34, 50, 50)], new Color(20, 160, 60, 128));
            list.DrawMarkers([new(50, 10), new(12, 40)], new MarkerStyle(Red, 9));
            if (cover)
            {
                list.DrawMarkers3D([new(32, 32, 0.5f)], new MarkerStyle(Blue, 200), DepthMode.Test);
            }

            backend.Draw(target, list);
            var pixels = new byte[Size * Size * 4];
            target.ReadPixels(pixels);
            return pixels;
        }
    }

    /// <summary>
    /// The depth texture is made at the first command that tests depth, not before; a target without depth refuses such a
    /// command and draws the ones that do not test (design §5.3 "深度", §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend, a 64 × 64 target with depth, and one without, both cleared.
    ///
    /// Steps:
    /// - On the first, draw a 2D line and a line and a marker with None; then a marker with Test. On the second, draw a list
    ///   of a 2D rectangle and a line with Test; then a line and a marker with None. Make a target with an unnamed depth.
    ///
    /// Expected:
    /// - The first target has a depth texture after the Test alone. The second throws ArgumentException and stays as it was, then draws.
    ///   The unnamed depth throws ArgumentOutOfRangeException.
    /// </remarks>
    [Fact]
    public void DepthTexture_IsMadeWhenACommandTests_AndATargetWithoutItRefuses()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var with = (D3D11RenderTarget)backend.CreateRenderTarget(new RenderTargetDescription(Size, Size, DepthFormat.Float32));
        using var without = (D3D11RenderTarget)backend.CreateRenderTarget(new RenderTargetDescription(Size, Size));
        with.Clear(White);
        without.Clear(White);
        var untested = new RenderList();
        untested.DrawPolyline([new(1, 1), new(60, 60)], new LineStyle(Blue, 1));
        untested.SetTransform(Pixels());
        untested.DrawPolyline3D([new(1, 30, 0.5f), new(60, 30, 0.5f)], new LineStyle(Blue, 3), DepthMode.None);
        untested.DrawMarkers3D([new(20, 20, 0.5f)], new MarkerStyle(Blue, 9), DepthMode.None);
        backend.Draw(with, untested);
        Assert.False(with.HasDepth);

        var tested = new RenderList();
        tested.DrawRect(0, 0, 64, 64, Red);
        tested.SetTransform(Pixels());
        tested.DrawPolyline3D([new(1, 30, 0.5f), new(60, 30, 0.5f)], new LineStyle(Blue, 3), DepthMode.Test);
        backend.Draw(with, tested);
        Assert.True(with.HasDepth);

        _ = Assert.Throws<ArgumentException>(() => backend.Draw(without, tested));
        var pixels = new byte[Size * Size * 4];
        without.ReadPixels(pixels);
        Assert.All(pixels, p => Assert.Equal(255, p));
        backend.Draw(without, untested);
        without.ReadPixels(pixels);
        Assert.Contains(pixels, p => p != 255);
        Assert.False(without.HasDepth);
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => backend.CreateRenderTarget(new RenderTargetDescription(1, 1, (DepthFormat)2)));
    }

    /// <summary>
    /// <see cref="IRenderTarget.Clear"/> puts the depth back to the farthest, and without it the depth stays from one list to the next
    /// (design §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 64 × 64 WARP target; a red marker at depth 0.2 over the center, and a blue one at 0.8, in lists of their own.
    ///
    /// Steps:
    /// - Draw the red one, then the blue one; read the center. Clear; draw the blue one; read.
    ///
    /// Expected:
    /// - Red, then blue.
    /// </remarks>
    [Fact]
    public void Clear_PutsTheDepthBack()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(Size, Size, DepthFormat.Float32));
        var pixels = new byte[Size * Size * 4];
        target.Clear(White);
        Mark(Red, 0.2f);
        Mark(Blue, 0.8f);
        Assert.Equal(Red.R, Center());
        target.Clear(White);
        Mark(Blue, 0.8f);
        Assert.Equal(Blue.R, Center());

        void Mark(Color color, float depth)
        {
            var list = new RenderList();
            list.SetTransform(Pixels());
            list.DrawMarkers3D([new(32.5f, 32.5f, depth)], new MarkerStyle(color, 12), DepthMode.TestWrite);
            backend.Draw(target, list);
        }

        byte Center()
        {
            target.ReadPixels(pixels);
            return pixels[((32 * Size) + 32) * 4];
        }
    }

    /// <summary>
    /// After a device loss, the next frame makes the pipelines and the depth texture again and draws the same pixels
    /// (design §5.3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 480 × 360 WARP target; the scene of the golden image, which has round, dashed, and mitered lines and markers.
    ///
    /// Steps:
    /// - Clear, draw, and read. Lose the device through Map; clear, draw, and read again.
    ///
    /// Expected:
    /// - The loss throws GpuDeviceLostException; the two reads are equal.
    /// </remarks>
    [Fact]
    public void DeviceLost_NextFrame_DrawsTheSamePixels()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(Width, Height, DepthFormat.Float32));
        var list = Scene();
        var expected = DrawAndRead();
        backend.CheckResult = (call, result) => call == "Map" ? DXGI.DXGI_ERROR_DEVICE_REMOVED : result;
        _ = Assert.Throws<GpuDeviceLostException>(() => target.ReadPixels(new byte[Width * Height * 4]));
        backend.CheckResult = null;

        Assert.Equal(expected, DrawAndRead());

        byte[] DrawAndRead()
        {
            target.Clear(White);
            backend.Draw(target, list);
            var pixels = new byte[Width * Height * 4];
            target.ReadPixels(pixels);
            return pixels;
        }
    }

    /// <summary>
    /// Recording and drawing the marks in three dimensions again allocates nothing once the buffers have grown (invariant 3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 480 × 360 WARP target; the scene of the golden image; one frame to grow the buffers.
    ///
    /// Steps:
    /// - Five times as a warm-up, then, after a collection, five times counting the bytes: clear the list and the target,
    ///   record, draw.
    ///
    /// Expected:
    /// - 0 bytes on this thread.
    /// </remarks>
    [Fact]
    public void RecordAndDraw_SteadyState_AllocatesNothing()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(Width, Height, DepthFormat.Float32));
        var transform = Panel(Camera(Width, Height, 0.7), Width, Height);
        var line = Knots(1, 400)[0];
        var centers = Uniform(500);
        var colors = Colors(centers.Length);
        var round = new LineStyle(Blue, 2, new LineDash(8, 4));
        var miter = new LineStyle(Red, 3) { Join = LineJoin.Miter, Cap = LineCap.Square };
        var list = new RenderList();
        Frame();

        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var i = 0; i < 5; i++)
            {
                Frame();
            }
        });

        void Frame()
        {
            list.Clear();
            target.Clear(White);
            list.SetTransform(transform);
            list.DrawPolyline3D(line, round, DepthMode.TestWrite);
            list.DrawPolyline3D(line, miter, DepthMode.Test);
            list.DrawMarkers3D(centers, colors, default, default, new MarkerStyle(White, 6), DepthMode.TestWrite);
            backend.Draw(target, list);
        }
    }

    /// <summary>
    /// One image of the marks in three dimensions matches its baseline (design §10.1): knotted, dashed, mitered, and
    /// translucent lines, and markers of every shape, in front of and behind each other, through the renderer that hosts draw with.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A WARP backend and a <see cref="HeadlessRenderer"/> of 480 × 360.
    ///
    /// Steps:
    /// - Clear to white, render the scene, and compare with <c>Golden/depth-3d.png</c>.
    ///
    /// Expected:
    /// - The image matches the baseline within the tolerance.
    /// </remarks>
    [Fact]
    public void Marks3D_Warp_MatchBaseline()
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var renderer = new HeadlessRenderer(backend, Width, Height);
        renderer.Clear(White);
        renderer.Render(Scene());

        GoldenImage.AssertMatches(renderer, GoldenImageTests.Baseline("depth-3d.png"), GoldenImageTests.Tolerance, GoldenImageTests.Output);
    }

    /// <summary>The scene of the golden image: the box's edges, a helix, a dashed ring, a mitered zigzag, and markers.</summary>
    private static RenderList Scene()
    {
        var list = new RenderList();
        list.SetTransform(Panel(Camera(Width, Height, 0.7), Width, Height));
        var gray = new LineStyle(new Color(120, 120, 120, 255), 1);
        for (var axis = 0; axis < 3; axis++)
        {
            for (var corner = 0; corner < 4; corner++)
            {
                var (u, v) = ((corner & 1) == 0 ? -1 : 1, (corner & 2) == 0 ? -1 : 1);
                Vector3 At(float t) =>
                    axis switch
                    {
                        0 => new(t, u, v),
                        1 => new(u, t, v),
                        _ => new(u, v, t),
                    };
                list.DrawPolyline3D([At(-1), At(1)], gray, DepthMode.TestWrite);
            }
        }

        var helix = Enumerable.Range(0, 601).Select(i => i * MathF.Tau * 4 / 600).ToArray();
        list.DrawPolyline3D(
            [.. helix.Select(t => new Vector3(0.7f * MathF.Cos(t), 0.7f * MathF.Sin(t), (t / 12.6f) - 1))],
            new LineStyle(Blue, 3),
            DepthMode.TestWrite
        );
        list.DrawPolyline3D(
            [.. Enumerable.Range(0, 97).Select(i => i * MathF.Tau / 96).Select(t => new Vector3(0.95f * MathF.Cos(t), 0, 0.95f * MathF.Sin(t)))],
            new LineStyle(Red, 2, new LineDash(10, 5)),
            DepthMode.TestWrite
        );
        list.DrawPolyline3D(
            [.. Enumerable.Range(0, 7).Select(i => new Vector3((i / 3f) - 1, (i % 2) - 0.5f, 0.2f))],
            new LineStyle(new Color(30, 140, 60, 255), 6) { Join = LineJoin.Miter, Cap = LineCap.Butt },
            DepthMode.TestWrite
        );
        list.DrawPolyline3D([new(-1, 0.8f, -0.8f), new(1, -0.8f, 0.8f)], new LineStyle(new Color(120, 40, 160, 110), 14), DepthMode.Test);
        var centers = Uniform(120);
        var shapes = Enumerable.Range(0, centers.Length).Select(i => (MarkerShape)(i % 6)).ToArray();
        list.DrawMarkers3D(centers, Colors(centers.Length), default, shapes, new MarkerStyle(White, 13, MarkerShape.Circle, 4), DepthMode.TestWrite);
        return list;
    }

    private static void CheckStatistics(DepthReference reference, RenderList list, double mean, double p99, double over, double outside)
    {
        var image = Draw(list, Width, Height);
        Assert.Equal(SHA256.HashData(image), SHA256.HashData(Draw(list, Width, Height)));
        var expected = reference.Image();
        var touched = reference.Touched();
        var inside = new List<double>();
        var far = 0.0;
        for (var p = 0; p < touched.Length; p++)
        {
            var error = 0.0;
            for (var c = 0; c < 3; c++)
            {
                error = Math.Max(error, Math.Abs((image[(p * 4) + c] / 255.0) - expected[(p * 3) + c]));
            }

            if (touched[p])
            {
                inside.Add(error);
            }
            else
            {
                far = Math.Max(far, error);
            }
        }

        inside.Sort();
        var (m, q, n) = (inside.Average(), inside[(int)(inside.Count * 0.99)], inside.Count(e => e > 0.5));
        var text = $"touched {inside.Count}, mean {m:F4}, p99 {q:F4}, over 0.5: {n}, elsewhere {far:F4}";
        TestContext.Current.TestOutputHelper?.WriteLine(text);
        Assert.True(m <= mean && q <= p99 && n <= over * inside.Count && far <= outside, text);
    }

    private static byte[] Draw(RenderList list, int width, int height)
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(width, height, DepthFormat.Float32));
        target.Clear(White);
        backend.Draw(target, list);
        var pixels = new byte[width * height * 4];
        target.ReadPixels(pixels);
        return pixels;
    }

    /// <summary>A transform whose positions are pixels of a 64 × 64 target in x and y and the depth in z.</summary>
    private static Transform3D Pixels() => Panel([2.0 / Size, 0, 0, -1, 0, -2.0 / Size, 0, 1, 0, 0, 1, 0, 0, 0, 0, 1], Size, Size);

    private static Transform3D Panel(double[] matrix, int width, int height) => new(matrix, [0, 0, 0], [0, 0, 0], 0, 0, width, height);

    /// <summary>The camera's place: 30° above the horizon, where the box's sphere fits a field of view of 45°.</summary>
    private static Vector3 Eye(double azimuth)
    {
        var distance = MathF.Sqrt(3) / MathF.Sin(MathF.PI / 8);
        var (sin, cos) = MathF.SinCos((float)azimuth);
        return new Vector3(MathF.Cos(MathF.PI / 6) * cos, MathF.Cos(MathF.PI / 6) * sin, 0.5f) * distance;
    }

    /// <summary>The matrix of that camera, for column vectors, row by row; its faces are 0.1 outside the box's sphere.</summary>
    private static double[] Camera(int width, int height, double azimuth)
    {
        var eye = Eye(azimuth);
        var distance = eye.Length();
        var m = Matrix4x4.Transpose(
            Matrix4x4.CreateLookAt(eye, Vector3.Zero, Vector3.UnitZ)
                * Matrix4x4.CreatePerspectiveFieldOfView(
                    MathF.PI / 4,
                    width / (float)height,
                    distance - MathF.Sqrt(3) - 0.1f,
                    distance + MathF.Sqrt(3) + 0.1f
                )
        );
        return [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];
    }

    private static Vector3[] Uniform(int count)
    {
        var random = new Random(5);
        return
        [
            .. Enumerable.Range(0, count).Select(_ => (new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) * 2) - Vector3.One),
        ];
    }

    private static Color[] Colors(int count) => [.. Enumerable.Range(0, count).Select(i => Palette[(int)(((uint)i * 2654435761u) >> 29)])];

    private static Vector3[][] Knots(int count, int segments)
    {
        var random = new Random(1);
        return
        [
            .. Enumerable
                .Range(0, count)
                .Select(_ =>
                {
                    var (a, b, c) = (random.NextSingle() * 6, random.NextSingle() * 6, random.NextSingle() * 6);
                    return Enumerable
                        .Range(0, segments + 1)
                        .Select(i => i * MathF.Tau / segments)
                        .Select(t => new Vector3(MathF.Sin((7 * t) + a), MathF.Sin((9 * t) + b), MathF.Sin((11 * t) + c)) * 0.9f)
                        .ToArray();
                }),
        ];
    }

    private static Vector3[][] Walks(int count, int segments)
    {
        var random = new Random(2);
        var walks = new Vector3[count][];
        for (var w = 0; w < count; w++)
        {
            var points = new Vector3[segments + 1];
            points[0] = (new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) - new Vector3(0.5f)) * 1.2f;
            for (var i = 1; i < points.Length; i++)
            {
                var step = (new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) - new Vector3(0.5f)) * 0.06f;
                points[i] = Vector3.Clamp(points[i - 1] + step, -Vector3.One, Vector3.One);
            }

            walks[w] = points;
        }

        return walks;
    }
}
