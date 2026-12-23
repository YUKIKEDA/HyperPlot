using System.Numerics;
using System.Runtime.InteropServices;

namespace HyperPlot.Rendering;

/// <content>
/// The commands with three-component positions (design §5.1 "3D への備え", §13.2 "行 K1", row K1b), in records of their own:
/// the two-component records hold no depth.
/// </content>
public sealed partial class RenderList
{
    // Empty until the first command that needs them: a list of a two-dimensional plot holds none.
    private Polyline3DRecord[] _polylines3D = [];
    private Segment3DRecord[] _segments3D = [];
    private Piece3DRecord[] _pieces3D = [];
    private Marker3DRecord[] _markers3D = [];
    private Marker3DCall[] _marker3DCalls = [];
    private int _polyline3DCount;
    private int _segment3DCount;
    private int _piece3DCount;
    private int _marker3DCount;
    private int _marker3DCallCount;
    private PixelTransform3D _transform = new(default);

    internal ReadOnlySpan<Polyline3DRecord> Polylines3D => _polylines3D.AsSpan(0, _polyline3DCount);

    internal ReadOnlySpan<Segment3DRecord> Segments3D => _segments3D.AsSpan(0, _segment3DCount);

    internal ReadOnlySpan<Piece3DRecord> Pieces3D => _pieces3D.AsSpan(0, _piece3DCount);

    internal ReadOnlySpan<Marker3DRecord> Markers3D => _markers3D.AsSpan(0, _marker3DCount);

    internal ReadOnlySpan<Marker3DCall> Marker3DCalls => _marker3DCalls.AsSpan(0, _marker3DCallCount);

    /// <summary>Gets a value indicating whether a command tests depth: the list needs a target with a depth texture.</summary>
    internal bool NeedsDepth { get; private set; }

    /// <summary>
    /// Sets the transform of the commands with three-component positions recorded after it (design §13.2 "行 K1"), until the next
    /// call or <see cref="Clear"/>. The two-component commands do not use it. Before the first call, and with a transform
    /// whose panel is empty, those commands draw nothing. The panel does not clip: <see cref="SetClip"/> does.
    /// </summary>
    /// <param name="transform">The transform.</param>
    public void SetTransform(in Transform3D transform) => _transform = new PixelTransform3D(transform);

    /// <summary>
    /// Records a polyline through points in three dimensions (design §13.2 "行 K1"). The width, the dashes, the joins, and the
    /// caps are those of <see cref="DrawPolyline"/>, measured in physical pixels of the target after the projection; the
    /// distance from the camera does not change them. A point with a component that is not finite breaks the line there,
    /// and the dash pattern starts again after it. The line is cut at the near and the far face of the transform, and the
    /// dash pattern goes on over a cut without the part that is not drawn. The depth of a pixel is that of the line's point nearest it.
    /// </summary>
    /// <param name="points">The points, as differences from the transform's start point.</param>
    /// <param name="style">The stroke.</param>
    /// <param name="depth">
    /// How the line uses the depth texture. With <see cref="DepthMode.TestWrite"/>, it writes depth where it covers half of a
    /// pixel or more, so a line narrower than half a pixel hides nothing.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The width, the dash pattern, the join, the cap, or a miter join's limit is out of its range (design §5.1), or
    /// <paramref name="depth"/> is not a named value.
    /// </exception>
    public void DrawPolyline3D(ReadOnlySpan<Vector3> points, in LineStyle style, DepthMode depth)
    {
        ValidateStyle(style);
        ValidateDepth(depth);
        if (style.Width == 0 || _transform.IsEmpty)
        {
            return;
        }

        if (IsSolid(style))
        {
            var room = OpenSegments3D(points.Length);
            var count = ProjectSolid3D(_transform, points, room, out var low, out var high);
            CloseSolid3D(style, count, low, high, depth);
            return;
        }

        var first = _segment3DCount;
        var firstPiece = _piece3DCount;
        var (min, max) = RecordSegments3D(points, style);
        AddPolyline3D(style, first, firstPiece, min, max, depth);
    }

    /// <summary>Returns whether a stroke is one of round segments alone: no segment then depends on those before it.</summary>
    internal static bool IsSolid(in LineStyle style) => !UsesPieces(style) && style.Dash is null;

    /// <summary>Gets the panel's transform to pixels, for the lines the workers project.</summary>
    internal PixelTransform3D PixelTransform => _transform;

    /// <summary>
    /// Projects the points of a solid line and cuts its segments at the near and the far face; returns the number of segments
    /// written, at most one a pair of points, and the box of their ends in pixels, empty without any. Called by the workers too.
    /// </summary>
    internal static int ProjectSolid3D(
        in PixelTransform3D transform,
        ReadOnlySpan<Vector3> points,
        Span<Segment3DRecord> segments,
        out Vector2 min,
        out Vector2 max
    )
    {
        (min, max) = (new Vector2(float.PositiveInfinity), new Vector2(float.NegativeInfinity));
        var matrix = transform;
        var count = 0;
        var previous = default(Vector3);
        var previousInside = false;
        for (var i = 0; i < points.Length; i++)
        {
            var inside = matrix.TryProject(points[i], out var pixel);
            var (start, end) = (previous, pixel);
            if ((inside && previousInside) || (i > 0 && matrix.TryCut(points[i - 1], points[i], out start, out end, out _)))
            {
                segments[count++] = new Segment3DRecord(start, 0, end);

                // The ends are finite, so the forms that do not look for a NaN do.
                var (from, to) = (new Vector2(start.X, start.Y), new Vector2(end.X, end.Y));
                min = Vector2.MinNative(min, Vector2.MinNative(from, to));
                max = Vector2.MaxNative(max, Vector2.MaxNative(from, to));
            }

            (previous, previousInside) = (pixel, inside);
        }

        return count;
    }

    /// <summary>Returns room for a solid line's segments after those recorded, until <see cref="CloseSolid3D"/> takes the first of them.</summary>
    internal ArraySegment<Segment3DRecord> OpenSegments3D(int count)
    {
        MakeRoom(ref _segments3D, _segment3DCount, count);
        return new ArraySegment<Segment3DRecord>(_segments3D, _segment3DCount, count);
    }

    /// <summary>Records the polyline of the first segments of the room <see cref="OpenSegments3D"/> gave; nothing for none.</summary>
    internal void CloseSolid3D(in LineStyle style, int count, Vector2 min, Vector2 max, DepthMode depth)
    {
        var first = _segment3DCount;
        _segment3DCount += count;
        AddPolyline3D(style, first, _piece3DCount, min, max, depth);
    }

    /// <summary>Adds the command of the segments and the pieces recorded from the given ones on; nothing without a segment.</summary>
    private void AddPolyline3D(in LineStyle style, int first, int firstPiece, Vector2 min, Vector2 max, DepthMode depth)
    {
        if (_segment3DCount == first)
        {
            return;
        }

        MakeRoom(ref _polylines3D, _polyline3DCount, 1);
        AddCommand(new RenderCommand(RenderCommandKind.Polyline3D, _polyline3DCount));
        _polylines3D[_polyline3DCount++] = new Polyline3DRecord(
            new PolylineRecord(style, first, _segment3DCount - first, _clip, min.X, min.Y, max.X, max.Y, firstPiece, _piece3DCount - firstPiece),
            depth
        );
        NeedsDepth |= depth != DepthMode.None;
    }

    /// <summary>
    /// Records markers of one look at centers in three dimensions (design §13.2 "行 K1"): those of
    /// <see cref="DrawMarkers(ReadOnlySpan{Vector2}, in MarkerStyle)"/> at the projected centers. A marker faces the screen, its size is in
    /// physical pixels at any distance from the camera, and its whole shape has the depth of its center. A center that is not finite, or
    /// that lies outside the near or the far face of the transform, draws nothing.
    /// </summary>
    /// <param name="centers">The centers, as differences from the transform's start point.</param>
    /// <param name="style">The color, the size, and the shape.</param>
    /// <param name="depth">How the markers use the depth texture.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The style's size or stroke is not finite or not above 0, the stroke is above 4,096, or the shape or
    /// <paramref name="depth"/> is not a named value.
    /// </exception>
    public void DrawMarkers3D(ReadOnlySpan<Vector3> centers, in MarkerStyle style, DepthMode depth) =>
        DrawMarkers3D(centers, default, default, default, style, depth);

    /// <summary>
    /// Records markers at centers in three dimensions, each with its own color, size, and shape (design §13.2 "行 K1"). An empty
    /// span takes the style's value for every marker. A center that is not finite or that lies outside the near or the
    /// far face of the transform, or a size that is not finite and above 0, draws nothing. With
    /// <see cref="DepthMode.TestWrite"/>, the nearest of opaque markers of one call shows, whatever their order, unless their
    /// depths differ by a few steps of a <see cref="float"/> only; with the other modes, which write no depth, they lie
    /// over one another in the order of the centers. When the call throws, it has recorded nothing.
    /// </summary>
    /// <param name="centers">The centers, as differences from the transform's start point.</param>
    /// <param name="colors">The color of each marker, or empty for the style's color.</param>
    /// <param name="sizes">The size of each marker in physical pixels, or empty for the style's size.</param>
    /// <param name="shapes">The shape of each marker, or empty for the style's shape.</param>
    /// <param name="style">The values of the empty spans, and the stroke of the crosses and the x's.</param>
    /// <param name="depth">How the markers use the depth texture.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="colors"/>, <paramref name="sizes"/>, or <paramref name="shapes"/> is neither empty nor as long as
    /// <paramref name="centers"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The style's stroke is not finite or not above 0 or is above 4,096; <paramref name="sizes"/> is empty and the style's
    /// size is not finite or not above 0; a shape, or the style's shape when <paramref name="shapes"/> is empty, or
    /// <paramref name="depth"/> is not a named value.
    /// </exception>
    public void DrawMarkers3D(
        ReadOnlySpan<Vector3> centers,
        ReadOnlySpan<Color> colors,
        ReadOnlySpan<float> sizes,
        ReadOnlySpan<MarkerShape> shapes,
        in MarkerStyle style,
        DepthMode depth
    )
    {
        ValidateMarkerSpans(centers.Length, colors, sizes, shapes);
        ValidateStyle(style, sizes.IsEmpty, shapes.IsEmpty);
        ValidateDepth(depth);
        if (_transform.IsEmpty)
        {
            return;
        }

        MakeRoom(ref _markers3D, _marker3DCount, centers.Length);
        var stroke = MarkerInstance.StrokeBits(style.Stroke);
        var kind = (uint)style.Shape | stroke;
        var one = PackPremultiplied(style.Color);
        var first = _marker3DCount;
        for (var i = 0; i < centers.Length; i++)
        {
            var center = centers[i];
            var size = sizes.IsEmpty ? style.Size : sizes[i];
            if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z) || !float.IsFinite(size) || size <= 0)
            {
                continue;
            }

            _markers3D[_marker3DCount++] = new Marker3DRecord(
                center,
                size,
                shapes.IsEmpty ? kind : (uint)shapes[i] | stroke,
                colors.IsEmpty ? one : PackPremultiplied(colors[i])
            );
        }

        if (_marker3DCount == first)
        {
            return;
        }

        MakeRoom(ref _marker3DCalls, _marker3DCallCount, 1);
        AddCommand(new RenderCommand(RenderCommandKind.Markers3D, _marker3DCallCount));
        _marker3DCalls[_marker3DCallCount++] = new Marker3DCall(first, _marker3DCount - first, _clip, depth, _transform.ToSingle());
        NeedsDepth |= depth != DepthMode.None;
    }

    private static void ValidateDepth(DepthMode depth)
    {
        if ((uint)depth > (uint)DepthMode.TestWrite)
        {
            throw new ArgumentOutOfRangeException(nameof(depth), depth, "The depth mode is a named DepthMode value.");
        }
    }

    /// <summary>Grows an array to hold more records after those it has, at least to twice its size.</summary>
    private static void MakeRoom<T>(ref T[] records, int count, int more)
    {
        if (count + more > records.Length)
        {
            Array.Resize(ref records, Math.Max(count + more, Math.Max(records.Length * 2, 4)));
        }
    }

    private void Clear3D()
    {
        _polyline3DCount = 0;
        _segment3DCount = 0;
        _piece3DCount = 0;
        _marker3DCount = 0;
        _marker3DCallCount = 0;
        _transform = new PixelTransform3D(default);
        NeedsDepth = false;
    }

    /// <summary>
    /// Projects the points of a line that is not solid, cuts the segments at the near and the far face, and records what is
    /// left with its joins and caps; returns the box of what it recorded, in pixels. A cut ends a run, as a cap, but not the
    /// dash pattern.
    /// </summary>
    private (Vector2 Min, Vector2 Max) RecordSegments3D(ReadOnlySpan<Vector3> points, in LineStyle style)
    {
        var transform = _transform;
        var pieces = UsesPieces(style);
        var stroke = pieces ? new Stroke(style) : default;
        var min = new Vector2(float.PositiveInfinity);
        var max = new Vector2(float.NegativeInfinity);
        var along = 0f;
        var previous = default(Vector3);
        var previousInside = false;

        // The run being recorded: the end of its last segment, and the state of its joins.
        var run = default(RunState);
        var last = default(Vector3);
        var open = false;

        // The least depth of the run's points at the pixel it has reached: what a join or a cap there shows.
        var nearest = 0f;
        MakeRoom(ref _segments3D, _segment3DCount, points.Length);
        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];
            var inside = transform.TryProject(point, out var pixel);
            var (start, end, cut) = (previous, pixel, false);
            var drawn = (inside && previousInside) || (i > 0 && transform.TryCut(points[i - 1], point, out start, out end, out cut));
            if (drawn)
            {
                var (from, to) = (new Vector2(start.X, start.Y), new Vector2(end.X, end.Y));
                _segments3D[_segment3DCount++] = new Segment3DRecord(start, along, end);

                if (pieces)
                {
                    nearest = open ? nearest : start.Z;
                    along += AddPieces3D(ref run, ref nearest, start, end, along, stroke);
                }
                else
                {
                    along += Vector2.Distance(from, to);
                }

                // The ends are finite, so the forms that do not look for a NaN do.
                min = Vector2.MinNative(min, Vector2.MinNative(from, to));
                max = Vector2.MaxNative(max, Vector2.MaxNative(from, to));
                last = end;
                open = true;
            }

            if (open && (!drawn || cut))
            {
                EndRun3D(ref run, last, nearest, along, stroke, pieces);
                open = false;
            }

            if (!inside && !transform.IsFinite(point))
            {
                along = 0;
            }

            previous = pixel;
            previousInside = inside;
        }

        if (open)
        {
            EndRun3D(ref run, last, nearest, along, stroke, pieces);
        }

        return (min, max);
    }

    /// <summary>
    /// Adds the pieces a segment brings, at the depth <paramref name="nearest"/> of the run's nearest point at its start. A
    /// segment of no length on the target is seen from its end and brings none: its points share the next piece's place, so
    /// the nearest of them goes on to that piece (design §5.3 "端から見た線分").
    /// </summary>
    private float AddPieces3D(ref RunState run, ref float nearest, Vector3 start, Vector3 end, float along, in Stroke stroke)
    {
        var first = _pieceCount;
        var length = AddSegmentPieces(ref run, new Vector2(start.X, start.Y), new Vector2(end.X, end.Y), along, stroke);
        TakePieces(first, nearest);
        nearest = length == 0 ? MathF.Min(nearest, end.Z) : end.Z;
        return length;
    }

    private void EndRun3D(ref RunState run, Vector3 end, float nearest, float along, in Stroke stroke, bool pieces)
    {
        if (!pieces)
        {
            return;
        }

        var first = _pieceCount;
        EndRun(ref run, new Vector2(end.X, end.Y), along, stroke);
        TakePieces(first, nearest);
    }

    /// <summary>
    /// Moves the pieces recorded from <paramref name="first"/>, all at one point, out of the two-dimensional lines' array into
    /// this row's, with <paramref name="depth"/>: the two kinds of line choose their joins and caps by the same code.
    /// </summary>
    private void TakePieces(int first, float depth)
    {
        for (var i = first; i < _pieceCount; i++)
        {
            MakeRoom(ref _pieces3D, _piece3DCount, 1);
            _pieces3D[_piece3DCount++] = new Piece3DRecord(_pieces[i].Point, _pieces[i].In, _pieces[i].Out, _pieces[i].Kind, depth);
        }

        _pieceCount = first;
    }
}

/// <summary>
/// One polyline in three dimensions: the stroke, the clip, the box in pixels, and the runs of its records as a
/// <see cref="PolylineRecord"/>, whose segments are in <see cref="RenderList.Segments3D"/> and whose pieces are in
/// <see cref="RenderList.Pieces3D"/>; and its depth mode.
/// </summary>
internal readonly record struct Polyline3DRecord(PolylineRecord Line, DepthMode Depth);

/// <summary>
/// One projected segment as the GPU reads it: its ends, pixels in x and y and the depth in z, and the length along the drawn
/// line from the start of its dash pattern to its first end, 0 for a solid line without
/// pieces. 32 bytes with 4 unused, laid out as the HLSL structure of Lines3D.hlsl.
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
internal readonly record struct Segment3DRecord(Vector3 Start, float Along, Vector3 End);

/// <summary>
/// One join or cap of a projected polyline that is not round: a <see cref="PieceRecord"/> with the depth of its point. 32 bytes, laid out
/// as the HLSL structure of LineMask.hlsl, with the depth in the bytes that one leaves unused.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Piece3DRecord(Vector2 Point, Vector2 In, Vector2 Out, PieceKind Kind, float Depth);

/// <summary>
/// One marker in three dimensions as the GPU reads it: its center from the transform's start point, its size in pixels,
/// its shape and stroke as <see cref="MarkerInstance"/>'s, and its color premultiplied into RGBA8 with R in the low byte. 24
/// bytes, laid out as the HLSL structure of Markers3D.hlsl.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Marker3DRecord(Vector3 Center, float Size, uint Kind, uint Color);

/// <summary>
/// One call of markers in three dimensions: its records in <see cref="RenderList.Markers3D"/>, its clip, its depth mode, and
/// the matrix to pixels and depth (<see cref="PixelTransform3D.ToSingle"/>).
/// </summary>
internal readonly record struct Marker3DCall(int Start, int Count, ClipRect Clip, DepthMode Depth, Matrix4x4 Transform);
