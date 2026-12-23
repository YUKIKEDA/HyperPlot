using System.Numerics;
using System.Runtime.CompilerServices;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>What the commands with three-component positions record (design §13.2 "行 K1", row K1b).</summary>
public sealed class RenderListTransform3DTests
{
    private static readonly Color Black = new(0, 0, 0, 255);
    private static readonly LineStyle Solid = new(Black, 1);
    private static readonly MarkerStyle Disc = new(Black, 5);

    /// <summary>
    /// The points are projected to the panel's pixels and their depth, and a point that is not finite breaks the line and
    /// starts its length again (design §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A panel at (100, 50) of 200 × 80 pixels; a matrix whose w is 1 + z, so that x and y shrink with z.
    /// - Points (0, 0, 0), (1, 1, 0), (1, 1, 1), then one with a NaN z, then (−1, 0, 0) and (−1, 0, 0.6).
    ///
    /// Steps:
    /// - Record the polyline with TestWrite under a clip, dashed and solid.
    ///
    /// Expected:
    /// - Pixels: the center (200, 90) at depth 0; (300, 50) at 0; (250, 70) at 1/2; then (100, 90) at 0 and (137.5, 90) at 0.375. The lengths of
    ///   the dashed line are 0, √(100² + 40²), and 0 again after the break; a solid line's are 0, since no shader reads them. One command, with the box of the pixels, the clip, and the mode.
    /// </remarks>
    /// <param name="dashed">Whether the line has a dash.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DrawPolyline3D_ProjectsToPixelsAndDepth(bool dashed)
    {
        var list = new RenderList();
        list.SetClip(1, 2, 3, 4);
        list.SetTransform(Panel([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 1, 1], 100, 50, 200, 80));

        list.DrawPolyline3D(
            [new(0, 0, 0), new(1, 1, 0), new(1, 1, 1), new(0, 0, float.NaN), new(-1, 0, 0), new(-1, 0, 0.6f)],
            dashed ? new LineStyle(Black, 1, new LineDash(5, 3)) : Solid,
            DepthMode.TestWrite
        );

        Assert.Equal(
            [
                new Segment3DRecord(new(200, 90, 0), 0, new(300, 50, 0)),
                new Segment3DRecord(new(300, 50, 0), dashed ? Vector2.Distance(new(200, 90), new(300, 50)) : 0, new(250, 70, 0.5f)),
                new Segment3DRecord(new(100, 90, 0), 0, new(137.5f, 90, 0.375f)),
            ],
            list.Segments3D.ToArray()
        );
        var line = Assert.Single(list.Polylines3D.ToArray());
        Assert.Equal((DepthMode.TestWrite, 0, 3), (line.Depth, line.Line.SegmentStart, line.Line.SegmentCount));
        Assert.Equal((100f, 50f, 300f, 90f), (line.Line.MinX, line.Line.MinY, line.Line.MaxX, line.Line.MaxY));
        Assert.Equal(new ClipRect(1, 2, 4, 6), line.Line.Clip);
        Assert.Equal([new RenderCommand(RenderCommandKind.Polyline3D, 0)], list.Commands.ToArray());
    }

    /// <summary>
    /// A segment is cut where it crosses the near and the far face; the dash pattern goes on over a cut without the part
    /// that is not drawn, and each cut end has a cap (design §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Positions in pixels and depth on a 64 × 64 panel; a line of width 2 with miter joins and square caps.
    /// - A line along y 8 from (0, 8, −1) to (30, 8, 2), and on to (60, 8, 0.5): its first segment is inside from x 10 to 20,
    ///   its second from x 50 on.
    ///
    /// Steps:
    /// - Record it.
    ///
    /// Expected:
    /// - Segments from (10, 8, 0) to (20, 8, 1 − 2^-24) at length 0, and from (50, 8, 1 − 2^-24) to (60, 8, 0.5) at length 10. Four square
    ///   caps, pointing out of the two parts, with the depths of their points, and no piece among the two-dimensional ones.
    /// </remarks>
    [Fact]
    public void DrawPolyline3D_AcrossTheFaces_IsCutThere()
    {
        var list = new RenderList();
        list.SetTransform(Pixels());

        list.DrawPolyline3D(
            [new(0, 8, -1), new(30, 8, 2), new(60, 8, 0.5f)],
            new LineStyle(Black, 2) { Join = LineJoin.Miter, Cap = LineCap.Square },
            DepthMode.Test
        );

        var far = 1 - MathF.Pow(2, -24);
        Assert.Equal(
            [new Segment3DRecord(new(10, 8, 0), 0, new(20, 8, far)), new Segment3DRecord(new(50, 8, far), 10, new(60, 8, 0.5f))],
            list.Segments3D.ToArray()
        );
        Assert.Equal(
            [
                new Piece3DRecord(new(10, 8), new(-1, 0), new(-1, 0), PieceKind.SquareCap, 0),
                new Piece3DRecord(new(20, 8), new(1, 0), new(1, 0), PieceKind.SquareCap, far),
                new Piece3DRecord(new(50, 8), new(-1, 0), new(-1, 0), PieceKind.SquareCap, far),
                new Piece3DRecord(new(60, 8), new(1, 0), new(1, 0), PieceKind.SquareCap, 0.5f),
            ],
            list.Pieces3D.ToArray().Select(p => p with { In = p.In + Vector2.Zero, Out = p.Out + Vector2.Zero })
        );
        Assert.True(list.Pieces.IsEmpty);
        Assert.Equal(4, list.Polylines3D[0].Line.PieceCount);
    }

    /// <summary>
    /// A join or a cap has the least depth of the run's points at its pixel: a part of the line seen from its end has no
    /// segment that brings a piece (design §5.3 "端から見た線分").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Positions in pixels and depth on a 64 × 64 panel; a line of width 2 with miter joins and square caps.
    /// - A line from (10, 8) to (20, 8) and (20, 18), with three points at each of the three places, whose least depths are 0.1, 0.2, and 0.3
    ///   at the first, the middle, and the last of the three; then a break and the point (40, 8) alone, twice, at 0.6 and 0.5.
    ///
    /// Steps:
    /// - Record it.
    ///
    /// Expected:
    /// - A cap at 0.1, a miter at 0.2, a cap at 0.3, and a square at 0.5.
    /// </remarks>
    [Fact]
    public void DrawPolyline3D_SeenFromItsEnd_GivesThePiecesTheNearestDepth()
    {
        var list = new RenderList();
        list.SetTransform(Pixels());

        list.DrawPolyline3D(
            [
                new(10, 8, 0.1f),
                new(10, 8, 0.7f),
                new(10, 8, 0.8f),
                new(20, 8, 0.7f),
                new(20, 8, 0.2f),
                new(20, 8, 0.8f),
                new(20, 18, 0.8f),
                new(20, 18, 0.7f),
                new(20, 18, 0.3f),
                new(float.NaN, 0, 0),
                new(40, 8, 0.6f),
                new(40, 8, 0.5f),
            ],
            new LineStyle(Black, 2) { Join = LineJoin.Miter, Cap = LineCap.Square },
            DepthMode.TestWrite
        );

        Assert.Equal(
            [(PieceKind.SquareCap, 0.1f), (PieceKind.Miter, 0.2f), (PieceKind.SquareCap, 0.3f), (PieceKind.Square, 0.5f)],
            list.Pieces3D.ToArray().Select(p => (p.Kind, p.Depth))
        );
    }

    /// <summary>
    /// A line wholly outside a face, one that only touches a face from outside, and one behind the camera record nothing.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Positions in pixels and depth on a 64 × 64 panel; and a transform whose w is z, so that a negative z is behind the camera.
    ///
    /// Steps:
    /// - Record a line at depth −0.5; one from −1 to 0 and back; one from 1.5 to 2; one behind the camera.
    ///
    /// Expected:
    /// - No command.
    /// </remarks>
    [Fact]
    public void DrawPolyline3D_OutsideTheFaces_RecordsNothing()
    {
        var list = new RenderList();
        list.SetTransform(Pixels());
        list.DrawPolyline3D([new(1, 1, -0.5f), new(9, 9, -0.5f)], Solid, DepthMode.Test);
        list.DrawPolyline3D([new(1, 1, -1), new(9, 9, 0), new(20, 1, -1)], Solid, DepthMode.Test);
        list.DrawPolyline3D([new(1, 1, 1.5f), new(9, 9, 2)], Solid, DepthMode.Test);
        list.SetTransform(Panel([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, -0.1, 0, 0, 1, 0], 0, 0, 64, 64));
        list.DrawPolyline3D([new(1, 1, -0.5f), new(2, 2, -3)], Solid, DepthMode.Test);

        Assert.True(list.Commands.IsEmpty);
        Assert.False(list.NeedsDepth);
    }

    /// <summary>
    /// A point on a face stays on it when rounding puts it a little outside: a box drawn by the default camera has two
    /// corners there (design §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Positions in pixels on a 64 × 64 panel, and a z that is the depth + 1: the subtraction in the matrix leaves a rounding of
    ///   the size of z's own.
    ///
    /// Steps:
    /// - Record a line at a constant depth of −2^-22, one at 1 + 2^-22, and one at −2^-16.
    ///
    /// Expected:
    /// - The first two record whole segments at depths 0 and 1 − 2^-24; the third nothing.
    /// </remarks>
    [Fact]
    public void DrawPolyline3D_OnAFaceWithinRounding_IsWhole()
    {
        var list = new RenderList();
        list.SetTransform(Panel([2.0 / 64, 0, 0, -1, 0, -2.0 / 64, 0, 1, 0, 0, 1, -1, 0, 0, 0, 1], 0, 0, 64, 64));
        foreach (var depth in (float[])[1 - MathF.Pow(2, -22), 2 + MathF.Pow(2, -22), 1 - MathF.Pow(2, -16)])
        {
            list.DrawPolyline3D([new(1, 1, depth), new(9, 1, depth)], Solid, DepthMode.Test);
        }

        var far = 1 - MathF.Pow(2, -24);
        Assert.Equal(
            [new Segment3DRecord(new(1, 1, 0), 0, new(9, 1, 0)), new Segment3DRecord(new(1, 1, far), 0, new(9, 1, far))],
            list.Segments3D.ToArray()
        );
    }

    /// <summary>
    /// Under the camera of row K1a, every edge of the axis box is one whole segment at the pixels and the depths of the camera's
    /// own reference: the default camera has two corners exactly on the near and the far face (design §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The default camera, and one from the same side with the orthographic projection; a cube whose axes each show
    ///   [0.1, 0.4], in a panel at (30, 20) of 640 × 480.
    ///
    /// Steps:
    /// - Record the 12 edges; project their corners with <see cref="CameraReference"/>, in <see cref="decimal"/>.
    ///
    /// Expected:
    /// - 12 segments. Each end is within 0.001 pixel and 1e-6 of depth of its corner's.
    /// </remarks>
    [Fact]
    public void DrawPolyline3D_EdgesOfTheAxisBox_AreWhole()
    {
        const float Span = 0.4f - 0.1f;
        var axis = new BoxTransform3D.Axis(new ScaleRange(0, 0.1, 0.4), Descending: false);
        foreach (var camera in (Camera3D[])[Camera3D.Default, new(-Math.PI / 4, Math.Atan(1 / Math.Sqrt(2)), default)])
        {
            var list = new RenderList();
            list.SetTransform(BoxTransform3D.Create(camera, BoxExtent3D.Cube, axis, axis, axis, 30, 20, 640, 480));
            var expected = new List<Vector3>();
            for (var edge = 0; edge < 12; edge++)
            {
                var ends = new Vector3[2];
                for (var end = 0; end < 2; end++)
                {
                    int[] corner = [edge & 1, (edge >> 1) & 1, end];
                    var at = edge / 4;
                    var (x, y, z) = (corner[at], corner[(at + 1) % 3], corner[(at + 2) % 3]);
                    ends[end] = new Vector3(x, y, z) * Span;
                    var pixel = CameraReference.Project(camera, 640, 480, [(2 * x) - 1, (2 * y) - 1, (2 * z) - 1]);
                    expected.Add(new Vector3((float)pixel.X + 30, (float)pixel.Y + 20, (float)pixel.Depth));
                }

                list.DrawPolyline3D(ends, Solid, DepthMode.TestWrite);
            }

            var actual = list.Segments3D.ToArray().SelectMany(s => new[] { s.Start, s.End }).ToArray();
            Assert.Equal(24, actual.Length);
            Assert.All(expected.Zip(actual), pair =>
            {
                Assert.Equal(pair.First.X, pair.Second.X, 0.001f);
                Assert.Equal(pair.First.Y, pair.Second.Y, 0.001f);
                Assert.Equal(pair.First.Z, pair.Second.Z, 1e-6f);
            });
        }
    }

    /// <summary>
    /// Markers keep their positions and take the transform with the panel folded in, one call a command, and an empty span
    /// takes the style's value (design §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A panel at (100, 50) of 200 × 80 pixels.
    ///
    /// Steps:
    /// - Record three markers with their own colors, sizes, and shapes, one with a NaN z; then two of one look; then set another
    ///   transform and record one with None.
    ///
    /// Expected:
    /// - The records without the NaN one, their colors premultiplied; three calls of 2, 2, and 1 markers. The first
    ///   call's matrix takes (0.5, −0.5, 0.25) to the pixel (250, 110) at depth 0.25; the third's is the other one.
    /// </remarks>
    [Fact]
    public void DrawMarkers3D_RecordsPositionsAndTheTransform()
    {
        var list = new RenderList();
        list.SetTransform(Panel([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1], 100, 50, 200, 80));
        var style = new MarkerStyle(new Color(255, 0, 0, 128), 7, MarkerShape.Cross, 2);
        list.DrawMarkers3D(
            [new(0.5f, -0.5f, 0.25f), new(0, 0, float.NaN), new(1, 1, 5)],
            [Black, Black, new Color(0, 255, 0, 255)],
            [3, 4, 5],
            [MarkerShape.Square, MarkerShape.Circle, MarkerShape.X],
            style,
            DepthMode.TestWrite
        );
        list.DrawMarkers3D([Vector3.Zero, Vector3.One], style, DepthMode.TestWrite);
        list.SetTransform(Pixels());
        list.DrawMarkers3D([Vector3.UnitX], style, DepthMode.None);

        const uint Stroke = 32 << 8;
        Assert.Equal(
            [
                new Marker3DRecord(new(0.5f, -0.5f, 0.25f), 3, (uint)MarkerShape.Square | Stroke, 0xFF000000),
                new Marker3DRecord(new(1, 1, 5), 5, (uint)MarkerShape.X | Stroke, 0xFF00FF00),
                new Marker3DRecord(Vector3.Zero, 7, (uint)MarkerShape.Cross | Stroke, 0x80000080),
                new Marker3DRecord(Vector3.One, 7, (uint)MarkerShape.Cross | Stroke, 0x80000080),
                new Marker3DRecord(Vector3.UnitX, 7, (uint)MarkerShape.Cross | Stroke, 0x80000080),
            ],
            list.Markers3D.ToArray()
        );
        var calls = list.Marker3DCalls.ToArray();
        Assert.Equal(
            [(0, 2, DepthMode.TestWrite), (2, 2, DepthMode.TestWrite), (4, 1, DepthMode.None)],
            calls.Select(c => (c.Start, c.Count, c.Depth))
        );
        var m = calls[0].Transform;
        var clip = Vector4.Transform(new Vector4(0.5f, -0.5f, 0.25f, 1), Matrix4x4.Transpose(m));
        Assert.Equal(new Vector4(250, 110, 0.25f, 1), clip);
        Assert.Equal(m, calls[1].Transform);
        Assert.NotEqual(m, calls[2].Transform);
    }

    /// <summary>
    /// Without a transform, after <see cref="RenderList.Clear"/>, and with an empty panel, nothing is recorded; the arguments are
    /// checked all the same (design §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A new list.
    ///
    /// Steps:
    /// - Record a line and markers; with a transform, record them and clear; record them again; set a transform with a width
    ///   of 0 and record them again; then with an unnamed depth mode.
    ///
    /// Expected:
    /// - No command each time but with the transform, when there are two and the list needs depth, which clearing takes back. The unnamed mode throws.
    /// </remarks>
    [Fact]
    public void Commands_WithoutATransform_RecordNothing()
    {
        var list = new RenderList();
        Record();
        Assert.True(list.Commands.IsEmpty);

        list.SetTransform(Pixels());
        Record();
        Assert.Equal(2, list.Commands.Length);
        Assert.True(list.NeedsDepth);

        list.Clear();
        Assert.False(list.NeedsDepth);
        Record();
        Assert.True(list.Commands.IsEmpty);
        Assert.True(list.Segments3D.IsEmpty && list.Markers3D.IsEmpty);

        list.SetTransform(Panel([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1], 0, 0, 0, 64));
        Record();
        Assert.True(list.Commands.IsEmpty);
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => list.DrawPolyline3D([], Solid, (DepthMode)3));

        void Record()
        {
            list.DrawPolyline3D([new(1, 1, 0.5f), new(9, 9, 0.5f)], Solid, DepthMode.TestWrite);
            list.DrawMarkers3D([new(1, 1, 0.5f)], Disc, DepthMode.Test);
        }
    }

    /// <summary>
    /// The arguments are checked as those of the two-dimensional commands, and a depth mode is a named value; a call that
    /// throws records nothing (design §13.2 "行 K1").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A list with a transform.
    ///
    /// Steps:
    /// - Pass depth modes of −1 and 3; a negative width; a size of 0 and one that is NaN; a stroke of 0; an unnamed shape in the style and
    ///   in the span; colors, sizes, and shapes of the wrong length. Then each named mode, and a line of width 0.
    ///
    /// Expected:
    /// - ArgumentOutOfRangeException, and ArgumentException for the lengths; no command. The named modes record; the width of 0 does not.
    /// </remarks>
    [Fact]
    public void Arguments_OutOfRange_ThrowAndRecordNothing()
    {
        var list = new RenderList();
        list.SetTransform(Pixels());
        Vector3[] points = [new(1, 1, 0.5f), new(9, 9, 0.5f)];
        foreach (var mode in (DepthMode[])[(DepthMode)(-1), DepthMode.TestWrite + 1])
        {
            _ = Assert.Throws<ArgumentOutOfRangeException>("depth", () => list.DrawPolyline3D(points, Solid, mode));
            _ = Assert.Throws<ArgumentOutOfRangeException>("depth", () => list.DrawMarkers3D(points, Disc, mode));
        }

        _ = Assert.Throws<ArgumentOutOfRangeException>("style", () => list.DrawPolyline3D(points, new LineStyle(Black, -1), DepthMode.Test));
        MarkerStyle[] wrong =
        [
            Disc with
            {
                Size = 0,
            },
            Disc with
            {
                Size = float.NaN,
            },
            Disc with
            {
                Stroke = 0,
            },
            Disc with
            {
                Shape = (MarkerShape)99,
            },
        ];
        foreach (var style in wrong)
        {
            _ = Assert.Throws<ArgumentOutOfRangeException>("style", () => list.DrawMarkers3D(points, style, DepthMode.Test));
        }

        _ = Assert.Throws<ArgumentOutOfRangeException>("shapes", () =>
            list.DrawMarkers3D(points, default, default, [MarkerShape.Circle, (MarkerShape)99], Disc, DepthMode.Test)
        );
        _ = Assert.Throws<ArgumentException>("colors", () => list.DrawMarkers3D(points, [Black], default, default, Disc, DepthMode.Test));
        _ = Assert.Throws<ArgumentException>("sizes", () => list.DrawMarkers3D(points, default, [1], default, Disc, DepthMode.Test));
        _ = Assert.Throws<ArgumentException>("shapes", () => list.DrawMarkers3D(points, default, default, [MarkerShape.X], Disc, DepthMode.Test));
        list.DrawPolyline3D(points, new LineStyle(Black, 0), DepthMode.Test);
        Assert.True(list.Commands.IsEmpty);

        foreach (var mode in Enum.GetValues<DepthMode>())
        {
            list.DrawPolyline3D(points, Solid, mode);
            list.DrawMarkers3D(points, Disc, mode);
        }

        Assert.Equal(6, list.Commands.Length);
    }

    /// <summary>
    /// The two kinds of command become steps in the order they were recorded, a step a command; the two-dimensional records
    /// keep their sizes, and a list of them alone holds no record of the other kind (design §5.1 "3D への備え").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A list with a transform; a text engine with the fake backend.
    ///
    /// Steps:
    /// - Record 2D markers, 3D markers twice, a rectangle, a 3D line, and a 2D line; prepare the steps.
    ///
    /// Expected:
    /// - Markers, Markers3D, Markers3D, Rects, Polyline3D, Polyline. A segment is 20 bytes and a marker 32; the records of this row are
    ///   32, 32, and 24.
    /// </remarks>
    [Fact]
    public void Steps_OfBothKinds_KeepTheRecordedOrder()
    {
        var list = new RenderList();
        list.SetTransform(Pixels());
        Vector3[] points = [new(1, 1, 0.5f), new(9, 9, 0.5f)];
        list.DrawMarkers([Vector2.One], Disc);
        list.DrawMarkers3D(points, Disc, DepthMode.Test);
        list.DrawMarkers3D(points, Disc, DepthMode.Test);
        list.DrawRect(0, 0, 1, 1, Black);
        list.DrawPolyline3D(points, Solid, DepthMode.None);
        list.DrawPolyline([Vector2.Zero, Vector2.One], Solid);
        var engine = new TextEngine(new FakeTextBackend());

        engine.Prepare(list, 64, 64);

        Assert.Equal(
            [
                (DrawStepKind.Markers, 0),
                (DrawStepKind.Markers3D, 0),
                (DrawStepKind.Markers3D, 1),
                (DrawStepKind.Rects, 0),
                (DrawStepKind.Polyline3D, 0),
                (DrawStepKind.Polyline, 0),
            ],
            engine.Steps.ToArray().Select(s => (s.Kind, s.Index))
        );
        Assert.Equal((20, 32), (Unsafe.SizeOf<SegmentRecord>(), Unsafe.SizeOf<MarkerInstance>()));
        Assert.Equal((32, 32, 24), (Unsafe.SizeOf<Segment3DRecord>(), Unsafe.SizeOf<Piece3DRecord>(), Unsafe.SizeOf<Marker3DRecord>()));
    }

    /// <summary>Recording lines of both kinds and markers again allocates nothing once the buffers have grown (invariant 3).</summary>
    /// <remarks>
    /// Preconditions:
    /// - 1,000 points on a spiral that crosses the near face; one recording to grow the buffers.
    ///
    /// Steps:
    /// - After a warm-up and a collection, five times: clear, set the transform, record a dashed line, a mitered line, and markers.
    ///
    /// Expected:
    /// - 0 bytes on this thread.
    /// </remarks>
    [Fact]
    public void Record_SteadyState_AllocatesNothing()
    {
        var list = new RenderList();
        var points = Enumerable.Range(0, 1000).Select(i => new Vector3(i % 64, i / 20f, MathF.Sin(i / 9f))).ToArray();
        var transform = Pixels();
        var dashed = new LineStyle(Black, 1, new LineDash(5, 3));
        var mitered = new LineStyle(Black, 3) { Join = LineJoin.Miter, Cap = LineCap.Butt };
        Record();

        PerformanceAssert.DoesNotAllocate(() =>
        {
            for (var i = 0; i < 5; i++)
            {
                Record();
            }
        });

        void Record()
        {
            list.Clear();
            list.SetTransform(transform);
            list.DrawPolyline3D(points, dashed, DepthMode.TestWrite);
            list.DrawPolyline3D(points, mitered, DepthMode.TestWrite);
            list.DrawMarkers3D(points, Disc, DepthMode.TestWrite);
        }
    }

    /// <summary>A transform whose positions are pixels of a 64 × 64 panel in x and y and the depth in z.</summary>
    private static Transform3D Pixels() => Panel([2.0 / 64, 0, 0, -1, 0, -2.0 / 64, 0, 1, 0, 0, 1, 0, 0, 0, 0, 1], 0, 0, 64, 64);

    private static Transform3D Panel(double[] matrix, int left, int top, int width, int height) =>
        new(matrix, [0, 0, 0], [0, 0, 0], left, top, width, height);
}
