using System.Numerics;

namespace HyperPlot.Rendering;

/// <summary>
/// The commands of one frame, in buffers kept from frame to frame (design §5.1): polylines, texts, filled rectangles, and clips, in physical
/// pixels of the render target, with the origin at the top left and pixel centers at +0.5. A backend draws the commands in
/// the order they were recorded, so a later command lies over an earlier one.
/// </summary>
/// <remarks>One thread at a time uses a list. After the buffers have grown to a frame's size, recording allocates nothing.</remarks>
public sealed partial class RenderList
{
    private PolylineRecord[] _polylines = new PolylineRecord[4];
    private SegmentRecord[] _segments = new SegmentRecord[256];
    private PieceRecord[] _pieces = new PieceRecord[16];
    private TextRecord[] _texts = new TextRecord[4];
    private char[] _chars = new char[256];
    private int _charCount;
    private RenderCommand[] _commands = new RenderCommand[8];
    private RectInstance[] _rects = new RectInstance[4];
    private ClipRect[] _rectClips = new ClipRect[4];
    private ColumnInstance[] _columns = new ColumnInstance[16];
    private ClipRect[] _columnClips = new ClipRect[16];
    private SectorInstance[] _sectors = new SectorInstance[16];
    private SectorCall[] _sectorCalls = new SectorCall[4];
    private ImageInstance[] _images = new ImageInstance[4];
    private (int Page, ClipRect Clip)[] _imageCalls = new (int, ClipRect)[4];
    private DensityResolve[] _densityResolves = new DensityResolve[2];
    private MarkerInstance[] _markers = new MarkerInstance[16];
    private MarkerCall[] _markerCalls = new MarkerCall[4];
    private ResidentMarkerRun[] _residentRuns = new ResidentMarkerRun[4];
    private ResidentCellRecord[] _residentCells = new ResidentCellRecord[64];
    private ElementLineRecord[] _elementLines = new ElementLineRecord[16];
    private ElementLineCall[] _elementLineCalls = new ElementLineCall[4];
    private ResidentCellTurn[] _residentTurns = new ResidentCellTurn[64];
    private HighlightRegion[] _highlights = new HighlightRegion[2];
    private uint[] _highlightMasks = [];
    private int _highlightCount;
    private int _highlightMaskCount;
    private int _polylineCount;
    private int _segmentCount;
    private int _pieceCount;
    private int _textCount;
    private int _rectCount;
    private int _columnCount;
    private int _sectorCount;
    private int _sectorCallCount;
    private int _imageCount;
    private int _densityResolveCount;
    private int _markerCount;
    private int _markerCallCount;
    private int _residentRunCount;
    private int _residentCellCount;
    private int _elementLineCount;
    private int _elementLineCallCount;
    private int _residentTurnCount;
    private int _commandCount;
    private ClipRect _clip = ClipRect.All;

    /// <summary>Gets the recorded polylines, in order.</summary>
    internal ReadOnlySpan<PolylineRecord> Polylines => _polylines.AsSpan(0, _polylineCount);

    /// <summary>Gets the segments of every polyline; each polyline names its range.</summary>
    internal ReadOnlySpan<SegmentRecord> Segments => _segments.AsSpan(0, _segmentCount);

    /// <summary>Gets the joins and caps of every polyline that is not round; each polyline names its range (design §5.1, row R4).</summary>
    internal ReadOnlySpan<PieceRecord> Pieces => _pieces.AsSpan(0, _pieceCount);

    /// <summary>Gets the recorded texts, in order.</summary>
    internal ReadOnlySpan<TextRecord> Texts => _texts.AsSpan(0, _textCount);

    /// <summary>Gets the recorded rectangles, in order, as the GPU reads them.</summary>
    internal ReadOnlySpan<RectInstance> Rects => _rects.AsSpan(0, _rectCount);

    /// <summary>Gets the clip of each recorded rectangle.</summary>
    internal ReadOnlySpan<ClipRect> RectClips => _rectClips.AsSpan(0, _rectCount);

    /// <summary>Gets the recorded column trapezoids, in order, as the GPU reads them.</summary>
    internal ReadOnlySpan<ColumnInstance> Columns => _columns.AsSpan(0, _columnCount);

    /// <summary>Gets the clip of each recorded column trapezoid.</summary>
    internal ReadOnlySpan<ClipRect> ColumnClips => _columnClips.AsSpan(0, _columnCount);

    /// <summary>Gets the pieces of every recorded sector call, as the GPU reads them; each call names its range (row G11).</summary>
    internal ReadOnlySpan<SectorInstance> Sectors => _sectors.AsSpan(0, _sectorCount);

    /// <summary>Gets the recorded sector calls, in order: each is one shape (design §5.1, row G11).</summary>
    internal ReadOnlySpan<SectorCall> SectorCalls => _sectorCalls.AsSpan(0, _sectorCallCount);

    /// <summary>Gets the recorded image tiles, in order, as the GPU reads them (design §5.1, row G9).</summary>
    internal ReadOnlySpan<ImageInstance> Images => _images.AsSpan(0, _imageCount);

    /// <summary>Gets the page of the residency cache each recorded image tile reads, and its clip.</summary>
    internal ReadOnlySpan<(int Page, ClipRect Clip)> ImageCalls => _imageCalls.AsSpan(0, _imageCount);

    /// <summary>Gets the recorded resolves of category densities, in order: one for each layer and panel (design §5.3, row R3d1).</summary>
    internal ReadOnlySpan<DensityResolve> DensityResolves => _densityResolves.AsSpan(0, _densityResolveCount);

    /// <summary>Gets the recorded markers, in order (row R3a).</summary>
    internal ReadOnlySpan<MarkerInstance> Markers => _markers.AsSpan(0, _markerCount);

    /// <summary>Gets the calls of <see cref="DrawMarkers(ReadOnlySpan{Vector2}, in MarkerStyle)"/>, in order: each a range of <see cref="Markers"/> under one clip.</summary>
    internal ReadOnlySpan<MarkerCall> MarkerCalls => _markerCalls.AsSpan(0, _markerCallCount);

    /// <summary>Gets the recorded runs of resident markers, in order (row R3a).</summary>
    internal ReadOnlySpan<ResidentMarkerRun> ResidentRuns => _residentRuns.AsSpan(0, _residentRunCount);

    /// <summary>Gets the cells' records of the frame's resident markers: each run names where its cells begin.</summary>
    internal ReadOnlySpan<ResidentCellRecord> ResidentCells => _residentCells.AsSpan(0, _residentCellCount);

    /// <summary>Gets the elements of every recorded call of element lines, as the GPU reads them; each call names its range (row R3e4).</summary>
    internal ReadOnlySpan<ElementLineRecord> ElementLines => _elementLines.AsSpan(0, _elementLineCount);

    /// <summary>Gets the recorded calls of element lines, in order: each is one layer's elements, drawn in one call (row R3e4).</summary>
    internal ReadOnlySpan<ElementLineCall> ElementLineCalls => _elementLineCalls.AsSpan(0, _elementLineCallCount);

    /// <summary>Gets the turns of the cells of the frame's polar runs (row R3e2): each polar run names where its cells' begin.</summary>
    internal ReadOnlySpan<ResidentCellTurn> ResidentTurns => _residentTurns.AsSpan(0, _residentTurnCount);

    /// <summary>Gets every recorded command in order: each names a polyline, a text, a rectangle, a column trapezoid, a sector call, an image tile, or a call of markers.</summary>
    internal ReadOnlySpan<RenderCommand> Commands => _commands.AsSpan(0, _commandCount);

    /// <summary>Gets the regions of the selections the frame's highlights keep (row R3c): a run or a tile names one by its number, its index plus 1.</summary>
    internal ReadOnlySpan<HighlightRegion> Highlights => _highlights.AsSpan(0, _highlightCount);

    /// <summary>Gets the words of the lassos' masks of <see cref="Highlights"/>: bit i of a word is the pixel of its column i to the right.</summary>
    internal ReadOnlySpan<uint> HighlightMasks => _highlightMasks.AsSpan(0, _highlightMaskCount);

    /// <summary>
    /// Removes every command, and resets the clip to the whole target and the transform to none (<see cref="SetTransform"/>).
    /// Keeps the buffers.
    /// </summary>
    public void Clear()
    {
        _polylineCount = 0;
        _segmentCount = 0;
        _pieceCount = 0;
        _textCount = 0;
        _charCount = 0;
        _rectCount = 0;
        _columnCount = 0;
        _sectorCount = 0;
        _sectorCallCount = 0;
        _imageCount = 0;
        _densityResolveCount = 0;
        _markerCount = 0;
        _markerCallCount = 0;
        _residentRunCount = 0;
        _residentCellCount = 0;
        _elementLineCount = 0;
        _elementLineCallCount = 0;
        _residentTurnCount = 0;
        _highlightCount = 0;
        _highlightMaskCount = 0;
        _commandCount = 0;
        _clip = ClipRect.All;
        Clear3D();
    }

    /// <summary>
    /// Adds the region of a rectangle or an x range that a highlight keeps (design §6.4 "生の点の強調", row R3c): a box of the
    /// target's physical pixels, its ends included.
    /// </summary>
    /// <param name="left">The left end.</param>
    /// <param name="top">The top end.</param>
    /// <param name="right">The right end.</param>
    /// <param name="bottom">The bottom end.</param>
    /// <returns>The region's number: its index plus 1.</returns>
    internal int AddHighlight(float left, float top, float right, float bottom) =>
        AddHighlight(new HighlightRegion(new Vector4(left, top, right, bottom), 0, 0, 0, 0));

    /// <summary>
    /// Adds the region of a lasso that a highlight keeps (design §6.4 "生の点の強調", row R3c): a mask of a bit a pixel over a
    /// rectangle of whole pixels, every bit clear, for the caller to set the pixels whose centers the polygon holds. The mask
    /// has a column and a row more than the rectangle, clear, so that a point on its right or bottom end reads a clear bit.
    /// </summary>
    /// <param name="left">The rectangle's left pixel.</param>
    /// <param name="top">The rectangle's top pixel.</param>
    /// <param name="width">The rectangle's width, 0 or more.</param>
    /// <param name="height">The rectangle's height, 0 or more.</param>
    /// <param name="mask">The mask's words, a row of <c>width / 32 + 1</c> after another.</param>
    /// <returns>The region's number: its index plus 1.</returns>
    internal int AddHighlight(int left, int top, int width, int height, out Span<uint> mask)
    {
        var stride = (width / 32) + 1;
        var words = stride * (height + 1);
        if (_highlightMaskCount + words > _highlightMasks.Length)
        {
            Array.Resize(ref _highlightMasks, Math.Max(_highlightMaskCount + words, _highlightMasks.Length * 2));
        }

        var first = _highlightMaskCount;
        _highlightMaskCount += words;
        mask = _highlightMasks.AsSpan(first, words);
        mask.Clear();
        return AddHighlight(new HighlightRegion(new Vector4(left, top, left + width, top + height), left, top, (uint)first, (uint)stride));
    }

    /// <summary>
    /// Returns whether a point of the target lies in a region (row R3c), as the shaders judge it: in the box, its ends included,
    /// and for a mask, on a pixel whose bit is set.
    /// </summary>
    /// <param name="highlight">The region's number.</param>
    /// <param name="point">The point, in physical pixels.</param>
    internal bool Holds(int highlight, Vector2 point)
    {
        ref readonly var region = ref _highlights[highlight - 1];
        var box = region.Box;
        if (!(point.X >= box.X && point.X <= box.Z && point.Y >= box.Y && point.Y <= box.W))
        {
            return false;
        }

        if (region.MaskStride == 0)
        {
            return true;
        }

        var (column, row) = ((int)MathF.Floor(point.X) - region.MaskLeft, (int)MathF.Floor(point.Y) - region.MaskTop);
        var word = _highlightMasks[region.MaskFirst + ((uint)row * region.MaskStride) + ((uint)column >> 5)];
        return ((word >> (column & 31)) & 1) != 0;
    }

    /// <summary>
    /// Records a rectangle cut by a lasso's region (design §6.4 "密度の強調", row R3c, Issue #576): a rectangle for each run
    /// of a pixel row's pixels that <see cref="Holds"/> judges alike at their centers, in one color inside the region and in
    /// another outside it. The runs are read from the mask's words, so the work follows the mask's rows and words, not the
    /// rectangle's pixels. The rectangle's part outside the mask's box is not recorded: the mask covers the panel, and the
    /// panel's clip takes what a layer draws past it. So the clip lies inside the mask's box, or this throws.
    /// </summary>
    /// <param name="highlight">The number of a region with a mask.</param>
    /// <param name="left">The rectangle's left edge, in physical pixels.</param>
    /// <param name="top">The top edge.</param>
    /// <param name="right">The right edge.</param>
    /// <param name="bottom">The bottom edge.</param>
    /// <param name="inside">The color of the pixels in the region.</param>
    /// <param name="outside">The color of the others.</param>
    /// <exception cref="InvalidOperationException">The clip reaches past the mask's box.</exception>
    internal void DrawRectCutByMask(int highlight, float left, float top, float right, float bottom, Color inside, Color outside)
    {
        var region = _highlights[highlight - 1];
        var box = region.Box;
        if (_clip.Left < box.X || _clip.Top < box.Y || _clip.Right > box.Z || _clip.Bottom > box.W)
        {
            ThrowHelper.ThrowClipPastHighlightMask();
        }

        (left, top, right, bottom) = (MathF.Max(left, box.X), MathF.Max(top, box.Y), MathF.Min(right, box.Z), MathF.Min(bottom, box.W));
        if (!(left < right && top < bottom))
        {
            return;
        }

        // The row's first pixel and the end of its pixels left of the right edge, as bits of a row of the mask.
        var stride = (int)region.MaskStride;
        var (first, end) = ((int)MathF.Floor(left) - region.MaskLeft, (int)MathF.Ceiling(right) - region.MaskLeft);
        for (var row = MathF.Floor(top); row < bottom; row++)
        {
            var (from, to) = (MathF.Max(top, row), MathF.Min(bottom, row + 1));
            var words = _highlightMasks.AsSpan((int)region.MaskFirst + (((int)row - region.MaskTop) * stride), stride);
            var held = ((words[first >> 5] >> (first & 31)) & 1) != 0;
            var start = left;
            var bit = first + 1;
            while (bit < end)
            {
                // The lowest bit of this word, from this bit on, that is unlike the run's.
                var unlike = (held ? ~words[bit >> 5] : words[bit >> 5]) >> (bit & 31);
                if (unlike == 0)
                {
                    bit = (bit | 31) + 1;
                    continue;
                }

                bit += BitOperations.TrailingZeroCount(unlike);
                if (bit >= end)
                {
                    break;
                }

                var column = (float)(bit + region.MaskLeft);
                DrawRect(start, from, column - start, to - from, held ? inside : outside);
                (start, held) = (column, !held);
                bit++;
            }

            DrawRect(start, from, right - start, to - from, held ? inside : outside);
        }
    }

    private int AddHighlight(in HighlightRegion region)
    {
        if (_highlightCount == _highlights.Length)
        {
            Array.Resize(ref _highlights, _highlights.Length * 2);
        }

        _highlights[_highlightCount++] = region;
        return _highlightCount;
    }

    /// <summary>
    /// Makes room for the cells' records of one part's resident markers (design §5.5.2 "GPU での写し方と精度") and returns
    /// where they begin: the caller fills them before it records the part's runs.
    /// </summary>
    /// <param name="count">The number of cells.</param>
    /// <param name="cells">The records to fill.</param>
    /// <returns>The index of the first record among the frame's.</returns>
    internal int AddResidentCells(int count, out Span<ResidentCellRecord> cells)
    {
        if (_residentCellCount + count > _residentCells.Length)
        {
            Array.Resize(ref _residentCells, Math.Max(_residentCellCount + count, _residentCells.Length * 2));
        }

        var first = _residentCellCount;
        _residentCellCount += count;
        cells = _residentCells.AsSpan(first, count);
        return first;
    }

    /// <summary>
    /// Makes room for the turns of one polar part's cells (design §5.5.2 "基準の画素", Issue #806 Decision 9), a turn a cell in
    /// the order of its records, and returns where they begin: the caller fills them before it records the part's runs.
    /// </summary>
    /// <param name="count">The number of cells.</param>
    /// <param name="turns">The turns to fill.</param>
    /// <returns>The index of the first turn among the frame's.</returns>
    internal int AddResidentTurns(int count, out Span<ResidentCellTurn> turns)
    {
        if (_residentTurnCount + count > _residentTurns.Length)
        {
            Array.Resize(ref _residentTurns, Math.Max(_residentTurnCount + count, _residentTurns.Length * 2));
        }

        var first = _residentTurnCount;
        _residentTurnCount += count;
        turns = _residentTurns.AsSpan(first, count);
        return first;
    }

    /// <summary>
    /// Records markers of one look at points that stay on the GPU (design §5.1 "常駐の点", row R3a): a run of a page of the
    /// residency cache, placed by the cells' records. Internal: it names data that only Core puts on the GPU.
    /// </summary>
    /// <param name="run">
    /// The run. Its clip is the list's current clip. Its slot may be −1, for a page that is not on the GPU yet: the run is
    /// recorded and draws nothing (<see cref="ResidentMarkerRun.Slot"/>).
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The run's first point or its count is negative, or the run ends past the 65,536 points of a page: the backend would
    /// read past the page's buffer. A snapshot's last page is shorter; the recording stops its runs at that page's points.
    /// </exception>
    internal void DrawResidentMarkers(in ResidentMarkerRun run)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(run.First, nameof(run));
        ArgumentOutOfRangeException.ThrowIfNegative(run.Count, nameof(run));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(run.First + run.Count, PointPages.PagePoints, nameof(run));
        ArgumentOutOfRangeException.ThrowIfNegative(run.Codes.First, nameof(run));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(run.Codes.First + run.Count, PointPages.PagePoints, nameof(run));
        if (_residentRunCount == _residentRuns.Length)
        {
            Array.Resize(ref _residentRuns, _residentRuns.Length * 2);
        }

        AddCommand(new RenderCommand(RenderCommandKind.ResidentMarkers, _residentRunCount));
        _residentRuns[_residentRunCount++] = run with { Clip = _clip };
    }

    /// <summary>
    /// Records a tile of an image (design §5.1, row G9): its record and the residency cache's page it reads. Internal in row G9:
    /// a user's geom draws no image yet.
    /// </summary>
    internal void DrawImage(in ImageInstance image, int page) => AddImage(RenderCommandKind.Image, image, page);

    /// <summary>
    /// Records an addition to the density sums (design §5.3, §5.5.2 "行 R3d1 のカテゴリの密度の合成"): a tile's bins, or a fill
    /// of one count (<see cref="ImageInstance.NoTile"/>), which joins the step of the tiles recorded just before it.
    /// </summary>
    /// <param name="image">The record: <see cref="ImageInstance.OfDensity"/> sets the part's color and the area of a count.</param>
    /// <param name="page">The page of the residency cache the tile reads; not read for a fill.</param>
    internal void AddDensity(in ImageInstance image, int page)
    {
        if ((image.Flags & ImageInstance.NoTile) != 0)
        {
            page = _commandCount > 0 && _commands[_commandCount - 1].Kind == RenderCommandKind.DensityAdd ? _imageCalls[_imageCount - 1].Page : 0;

            // A page of means is read by a shader of its own (row R3d2), which draws no fill.
            page = page >= ImagePlan.MeanPages ? 0 : page;
        }

        AddImage(RenderCommandKind.DensityAdd, image, page);
    }

    /// <summary>
    /// Records the resolve of the density sums added since the last one, over the current clip (design §5.3): it draws them on
    /// the target and writes 0 back.
    /// </summary>
    internal void ResolveDensity(in DensityResolve resolve)
    {
        if (_densityResolveCount == _densityResolves.Length)
        {
            Array.Resize(ref _densityResolves, _densityResolves.Length * 2);
        }

        AddCommand(new RenderCommand(RenderCommandKind.DensityResolve, _densityResolveCount));
        _densityResolves[_densityResolveCount++] = resolve with { Clip = _clip };
    }

    private void AddImage(RenderCommandKind kind, in ImageInstance image, int page)
    {
        if (_imageCount == _images.Length)
        {
            Array.Resize(ref _images, _images.Length * 2);
            Array.Resize(ref _imageCalls, _imageCalls.Length * 2);
        }

        AddCommand(new RenderCommand(kind, _imageCount));
        _images[_imageCount] = image;
        _imageCalls[_imageCount++] = (page, _clip);
    }

    /// <summary>Clips the commands that follow to a rectangle of whole pixels; only its part inside the target is used.</summary>
    /// <param name="x">The left edge.</param>
    /// <param name="y">The top edge.</param>
    /// <param name="width">The width, at least 0; 0 draws nothing.</param>
    /// <param name="height">The height, at least 0; 0 draws nothing.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="width"/> or <paramref name="height"/> is below 0.</exception>
    public void SetClip(int x, int y, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        _clip = new ClipRect(x, y, (long)x + width, (long)y + height);
    }

    /// <summary>Clips the commands that follow to the whole target.</summary>
    public void ResetClip() => _clip = ClipRect.All;

    /// <summary>
    /// Records a polyline through <paramref name="points"/>, in physical pixels. A point with a coordinate that is not finite
    /// (NaN or ±∞) breaks the line there, and the dash pattern starts again after it. Fewer than two points in a run draw
    /// nothing; a run of equal points draws a dot: a circle with a round cap, a square along the x axis with a square cap,
    /// nothing with a butt cap. Joins and caps that are not round, and patterns of more than one dash and gap, add pieces
    /// that the backend draws as a union of 32 samples a pixel (design §5.1, §5.3, row R4).
    /// </summary>
    /// <param name="points">The points.</param>
    /// <param name="style">The stroke.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The width, the dash pattern, the join, the cap, or a miter join's limit is out of its range (design §5.1).
    /// </exception>
    public void DrawPolyline(ReadOnlySpan<Vector2> points, in LineStyle style)
    {
        ValidateStyle(style);
        if (style.Width == 0)
        {
            return;
        }

        var first = _segmentCount;
        var firstPiece = _pieceCount;
        var (min, max) = UsesPieces(style) ? RecordPieces(points, new Stroke(style)) : RecordSegments(points);

        if (_segmentCount == first)
        {
            return;
        }

        if (_polylineCount == _polylines.Length)
        {
            Array.Resize(ref _polylines, _polylines.Length * 2);
        }

        AddCommand(new RenderCommand(RenderCommandKind.Polyline, _polylineCount));
        _polylines[_polylineCount++] = new PolylineRecord(
            style,
            first,
            _segmentCount - first,
            _clip,
            min.X,
            min.Y,
            max.X,
            max.Y,
            firstPiece,
            _pieceCount - firstPiece
        );
    }

    /// <summary>Records the segments of a round polyline (row R2) and returns the box of its finite points.</summary>
    private (Vector2 Min, Vector2 Max) RecordSegments(ReadOnlySpan<Vector2> points)
    {
        var min = new Vector2(float.PositiveInfinity);
        var max = new Vector2(float.NegativeInfinity);
        var along = 0f;
        var previous = default(Vector2);
        var hasPrevious = false;
        foreach (var point in points)
        {
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y))
            {
                hasPrevious = false;
                continue;
            }

            if (hasPrevious)
            {
                if (_segmentCount == _segments.Length)
                {
                    Array.Resize(ref _segments, _segments.Length * 2);
                }

                _segments[_segmentCount++] = new SegmentRecord(previous, point, along);
                along += Vector2.Distance(previous, point);
            }
            else
            {
                // A run starts here: the dash pattern starts again (design §5.1).
                along = 0;
            }

            // The box of every finite point (design §5.3); a lone point between breaks only widens it.
            min = Vector2.Min(min, point);
            max = Vector2.Max(max, point);
            previous = point;
            hasPrevious = true;
        }

        return (min, max);
    }

    /// <summary>Records the segments of a polyline that is not round, with its joins and caps (design §5.1, row R4).</summary>
    private (Vector2 Min, Vector2 Max) RecordPieces(ReadOnlySpan<Vector2> points, in Stroke stroke)
    {
        var min = new Vector2(float.PositiveInfinity);
        var max = new Vector2(float.NegativeInfinity);
        var along = 0f;
        var previous = default(Vector2);
        var hasPrevious = false;
        var run = default(RunState);
        foreach (var point in points)
        {
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y))
            {
                if (hasPrevious)
                {
                    EndRun(ref run, previous, along, stroke);
                }

                hasPrevious = false;
                continue;
            }

            if (hasPrevious)
            {
                if (_segmentCount == _segments.Length)
                {
                    Array.Resize(ref _segments, _segments.Length * 2);
                }

                _segments[_segmentCount++] = new SegmentRecord(previous, point, along);
                var length = AddSegmentPieces(ref run, previous, point, along, stroke);
                along += length;
            }
            else
            {
                along = 0;
                run = default;
            }

            min = Vector2.Min(min, point);
            max = Vector2.Max(max, point);
            previous = point;
            hasPrevious = true;
        }

        if (hasPrevious)
        {
            EndRun(ref run, previous, along, stroke);
        }

        return (min, max);
    }

    /// <summary>
    /// Records a text at <paramref name="position"/>, in physical pixels (design §5.1, §5.6). The list copies the characters
    /// into a buffer of its own (row I1c) and shapes nothing: the backend shapes when it draws, through its
    /// <see cref="TextEngine"/>. An empty text draws nothing.
    /// </summary>
    /// <param name="text">The text; a line feed starts a new line.</param>
    /// <param name="position">The point that the style's alignment and rotation place the text's block at.</param>
    /// <param name="style">The color, font, alignment, and rotation.</param>
    /// <exception cref="ArgumentNullException"><paramref name="text"/>, the font family, or the locale is null.</exception>
    /// <exception cref="ArgumentException">The font family or the locale is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The position is not finite, the size is not finite or outside (0, 512], or the weight, an alignment, or the rotation
    /// is not a named value.
    /// </exception>
    public void DrawText(string text, Vector2 position, in TextStyle style)
    {
        ArgumentNullException.ThrowIfNull(text);
        DrawText(text.AsSpan(), position, style);
    }

    /// <summary>
    /// Records the characters of a text at <paramref name="position"/>, in physical pixels (design §5.1, row I1c): as
    /// <see cref="DrawText(string, Vector2, in TextStyle)"/>, with no string. The list copies the characters, so the caller
    /// may reuse its buffer at once. Once the list's buffer holds a frame's characters, recording allocates nothing.
    /// </summary>
    /// <param name="text">The characters; a line feed starts a new line. Empty draws nothing.</param>
    /// <param name="position">The point that the style's alignment and rotation place the text's block at.</param>
    /// <param name="style">The color, font, alignment, and rotation.</param>
    /// <exception cref="ArgumentNullException">The font family or the locale is null.</exception>
    /// <exception cref="ArgumentException">The font family or the locale is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The position is not finite, the size is not finite or outside (0, 512], or the weight, an alignment, or the rotation
    /// is not a named value.
    /// </exception>
    public void DrawText(ReadOnlySpan<char> text, Vector2 position, in TextStyle style) => AddText(text, position, style, null);

    /// <summary>
    /// Records a text already shaped outside the shaping cache (design §5.6, Issue #378), as
    /// <see cref="DrawText(ReadOnlySpan{char}, Vector2, in TextStyle)"/> records one: the backend draws
    /// <paramref name="shaped"/> and takes nothing from the cache for it. The list keeps a reference to the shaped text, so
    /// its owner shapes no other text into it until the list is drawn.
    /// </summary>
    /// <param name="text">The characters <paramref name="shaped"/> holds, copied for the tests and the equality of records.</param>
    /// <param name="position">The point that the style's alignment and rotation place the text's block at.</param>
    /// <param name="style">The color, font, alignment, and rotation; the font, size, weight, and locale are those of <paramref name="shaped"/>.</param>
    /// <param name="shaped">The shaped text, from <see cref="OwnedText.Shape"/>.</param>
    internal void DrawText(ReadOnlySpan<char> text, Vector2 position, in TextStyle style, ShapedText shaped) =>
        AddText(text, position, style, shaped);

    private void AddText(ReadOnlySpan<char> text, Vector2 position, in TextStyle style, ShapedText? shaped)
    {
        ValidateStyle(style);
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y))
        {
            throw new ArgumentOutOfRangeException(nameof(position), position, "The position is finite.");
        }

        if (text.IsEmpty)
        {
            return;
        }

        if (_textCount == _texts.Length)
        {
            Array.Resize(ref _texts, _texts.Length * 2);
        }

        if (_chars.Length - _charCount < text.Length)
        {
            // A new buffer: the records made so far keep the old one, whose characters stay as they are.
            var chars = new char[Math.Max(_charCount + text.Length, _chars.Length * 2)];
            _chars.AsSpan(0, _charCount).CopyTo(chars);
            _chars = chars;
        }

        text.CopyTo(_chars.AsSpan(_charCount));
        var copy = new ReadOnlyMemory<char>(_chars, _charCount, text.Length);
        _charCount += text.Length;
        AddCommand(new RenderCommand(RenderCommandKind.Text, _textCount));
        _texts[_textCount++] = new TextRecord(copy, position, style, _clip, shaped);
    }

    /// <summary>
    /// Records a filled rectangle, in physical pixels (design §5.1): each pixel is covered by the area it shares with the
    /// rectangle, so whole-pixel edges cover a pixel fully or not at all and a fractional edge covers it in part. Rectangles
    /// that overlap are each blended over what is below.
    /// </summary>
    /// <param name="x">The left edge.</param>
    /// <param name="y">The top edge.</param>
    /// <param name="width">The width: finite and at least 0; 0 draws nothing.</param>
    /// <param name="height">The height: finite and at least 0; 0 draws nothing.</param>
    /// <param name="color">The color.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="x"/> or <paramref name="y"/> is not finite, or <paramref name="width"/> or <paramref name="height"/> is
    /// not finite or below 0.
    /// </exception>
    public void DrawRect(float x, float y, float width, float height, Color color)
    {
        if (!float.IsFinite(x))
        {
            throw new ArgumentOutOfRangeException(nameof(x), x, "The left edge is finite.");
        }

        if (!float.IsFinite(y))
        {
            throw new ArgumentOutOfRangeException(nameof(y), y, "The top edge is finite.");
        }

        if (!float.IsFinite(width) || width < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "The width is finite and at least 0.");
        }

        if (!float.IsFinite(height) || height < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "The height is finite and at least 0.");
        }

        if (width == 0 || height == 0)
        {
            return;
        }

        if (_rectCount == _rects.Length)
        {
            Array.Resize(ref _rects, _rects.Length * 2);
            Array.Resize(ref _rectClips, _rectClips.Length * 2);
        }

        AddCommand(new RenderCommand(RenderCommandKind.Rect, _rectCount));
        _rects[_rectCount] = new RectInstance(
            x,
            y,
            width,
            height,
            new Vector4(
                Premultiplied.Multiply(color.R, color.A) / 255f,
                Premultiplied.Multiply(color.G, color.A) / 255f,
                Premultiplied.Multiply(color.B, color.A) / 255f,
                color.A / 255f
            )
        );
        _rectClips[_rectCount++] = _clip;
    }

    /// <summary>
    /// Records markers of one look at the given centers, in physical pixels (design §5.1, row R3a): a disc, a square, or a
    /// cross around each center. A pixel is covered by the share of it that the shape takes; markers that overlap are each
    /// blended over what is below, in the order of the centers. A center that is not finite draws nothing.
    /// </summary>
    /// <param name="centers">The centers.</param>
    /// <param name="style">The color, the size, and the shape.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The style's size or stroke is not finite or not above 0, the stroke is above 4,096, or the shape is not a named value.
    /// </exception>
    public void DrawMarkers(ReadOnlySpan<Vector2> centers, in MarkerStyle style) => AddMarkers(centers, default, default, default, style);

    /// <summary>
    /// Records markers of one size and shape, each with its own color (design §5.1, row R3a). The style's color is not used.
    /// A center that is not finite draws nothing.
    /// </summary>
    /// <param name="centers">The centers.</param>
    /// <param name="colors">The color of each marker, as many as the centers.</param>
    /// <param name="style">The size and the shape.</param>
    /// <exception cref="ArgumentException"><paramref name="colors"/> is not as long as <paramref name="centers"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The style's size or stroke is not finite or not above 0, the stroke is above 4,096, or the shape is not a named value.
    /// </exception>
    public void DrawMarkers(ReadOnlySpan<Vector2> centers, ReadOnlySpan<Color> colors, in MarkerStyle style)
    {
        if (colors.Length != centers.Length)
        {
            throw new ArgumentException("There is one color for each center.", nameof(colors));
        }

        AddMarkers(centers, colors, default, default, style);
    }

    /// <summary>
    /// Records markers, each with its own color, size, and shape (design §5.1 "マーカー", row R3f). An empty span takes the
    /// style's value for every marker. A center that is not finite, or a size that is not finite and above 0, draws
    /// nothing. When the call throws, it has recorded nothing.
    /// </summary>
    /// <param name="centers">The centers, in physical pixels.</param>
    /// <param name="colors">The color of each marker, or empty for the style's color.</param>
    /// <param name="sizes">The size of each marker in physical pixels, or empty for the style's size.</param>
    /// <param name="shapes">The shape of each marker, or empty for the style's shape.</param>
    /// <param name="style">The values of the empty spans, and the stroke of the crosses and the x's.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="colors"/>, <paramref name="sizes"/>, or <paramref name="shapes"/> is neither empty nor as long as
    /// <paramref name="centers"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The style's stroke is not finite or not above 0 or is above 4,096; <paramref name="sizes"/> is empty and the style's
    /// size is not finite or not above 0; a shape, or the style's shape when <paramref name="shapes"/> is empty, is not a
    /// named value.
    /// </exception>
    public void DrawMarkers(
        ReadOnlySpan<Vector2> centers,
        ReadOnlySpan<Color> colors,
        ReadOnlySpan<float> sizes,
        ReadOnlySpan<MarkerShape> shapes,
        in MarkerStyle style
    )
    {
        ValidateMarkerSpans(centers.Length, colors, sizes, shapes);
        AddMarkers(centers, colors, sizes, shapes, style);
    }

    /// <summary>
    /// Records column trapezoids filled with one color, in physical pixels (design §5.1): each covers x from Left to Right
    /// and y between its top and bottom edges, the straight lines through their values at the left and right sides. A
    /// pixel is covered by the area it shares with the region between the two edges, in either order, so edges that cross
    /// paint a bow tie. A trapezoid with a coordinate that is not finite, or with Left at or past Right, draws nothing.
    /// With <see cref="ColumnAxis.Horizontal"/>, x and y swap: Left and Right are rows, and the edges are x values (row G10).
    /// </summary>
    /// <param name="columns">The trapezoids; they are meant not to overlap (an area or a band gives one a pixel column).</param>
    /// <param name="color">The color.</param>
    /// <param name="axis">Which way the trapezoids' sides run: <see cref="ColumnAxis.Vertical"/> by default.</param>
    public void DrawColumns(ReadOnlySpan<ColumnTrapezoid> columns, Color color, ColumnAxis axis = ColumnAxis.Vertical)
    {
        var horizontal = axis switch
        {
            ColumnAxis.Vertical => 0f,
            ColumnAxis.Horizontal => 1f,
            _ => throw new ArgumentOutOfRangeException(nameof(axis), axis, "The axis is a named ColumnAxis value."),
        };
        var premultiplied = new Vector4(
            Premultiplied.Multiply(color.R, color.A) / 255f,
            Premultiplied.Multiply(color.G, color.A) / 255f,
            Premultiplied.Multiply(color.B, color.A) / 255f,
            color.A / 255f
        );
        foreach (var column in columns)
        {
            var finite =
                float.IsFinite(column.Left)
                && float.IsFinite(column.Right)
                && float.IsFinite(column.TopLeft)
                && float.IsFinite(column.TopRight)
                && float.IsFinite(column.BottomLeft)
                && float.IsFinite(column.BottomRight);
            if (!finite || !(column.Left < column.Right))
            {
                continue;
            }

            if (_columnCount == _columns.Length)
            {
                Array.Resize(ref _columns, _columns.Length * 2);
                Array.Resize(ref _columnClips, _columnClips.Length * 2);
            }

            AddCommand(new RenderCommand(RenderCommandKind.Columns, _columnCount));
            _columns[_columnCount] = new ColumnInstance(
                column.Left,
                column.Right,
                column.TopLeft,
                column.TopRight,
                column.BottomLeft,
                column.BottomRight,
                horizontal,
                0,
                premultiplied
            );
            _columnClips[_columnCount++] = _clip;
        }
    }

    /// <summary>
    /// Records polar trapezoids around a center, filled with one color as one shape, in physical pixels (design §5.1, row
    /// G11): each covers the angles from From to To and, at each angle, the radii between its inner and outer edges, the
    /// values at From and To joined linearly in the angle. Angles are radians from 12 o'clock, clockwise on the target (the
    /// point at angle θ and radius r is center + r · (sin θ, −cos θ)). A pixel is covered by the share of its 32 samples
    /// that lie in any of the trapezoids, so trapezoids that share an edge leave no seam, and one that overlaps another is
    /// painted once. A trapezoid with a value that is not finite, with From at or past To, or wider than a full turn draws
    /// nothing; so does a center that is not finite. Each call is its own shape: two calls that overlap are both painted.
    /// </summary>
    /// <param name="sectors">The trapezoids.</param>
    /// <param name="center">The center, in physical pixels.</param>
    /// <param name="color">The color.</param>
    public void DrawSectors(ReadOnlySpan<SectorTrapezoid> sectors, Vector2 center, Color color)
    {
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y))
        {
            return;
        }

        var first = _sectorCount;
        var min = new Vector2(float.PositiveInfinity);
        var max = new Vector2(float.NegativeInfinity);
        Span<Vector2> corners = stackalloc Vector2[4];
        foreach (var sector in sectors)
        {
            var finite =
                float.IsFinite(sector.From)
                && float.IsFinite(sector.To)
                && float.IsFinite(sector.OuterFrom)
                && float.IsFinite(sector.OuterTo)
                && float.IsFinite(sector.InnerFrom)
                && float.IsFinite(sector.InnerTo);
            var span = sector.To - sector.From;
            if (!finite || !(span > 0) || span > 2 * MathF.PI)
            {
                continue;
            }

            // Pieces of at most π / 16, so that each is drawn as a quad close to it (design §5.3); the union of the samples
            // makes the cuts invisible.
            var count = Math.Max(1, (int)MathF.Ceiling(span / MaxSectorAngle));
            for (var j = 0; j < count; j++)
            {
                var (s, e) = ((float)j / count, (float)(j + 1) / count);
                var (from, to) = (j == 0 ? sector.From : sector.From + (span * s), j == count - 1 ? sector.To : sector.From + (span * e));
                var piece = new SectorInstance(
                    from,
                    to,
                    Lerp(sector.OuterFrom, sector.OuterTo, s),
                    j == count - 1 ? sector.OuterTo : Lerp(sector.OuterFrom, sector.OuterTo, e),
                    Lerp(sector.InnerFrom, sector.InnerTo, s),
                    j == count - 1 ? sector.InnerTo : Lerp(sector.InnerFrom, sector.InnerTo, e),
                    Direction(from),
                    Direction(to),
                    0,
                    0
                );
                if (_sectorCount == _sectors.Length)
                {
                    Array.Resize(ref _sectors, _sectors.Length * 2);
                }

                _sectors[_sectorCount++] = piece;
                SectorQuad(piece, center, SectorMargin + 1, corners);
                foreach (var corner in corners)
                {
                    (min, max) = (Vector2.Min(min, corner), Vector2.Max(max, corner));
                }
            }
        }

        if (_sectorCount == first)
        {
            return;
        }

        if (_sectorCallCount == _sectorCalls.Length)
        {
            Array.Resize(ref _sectorCalls, _sectorCalls.Length * 2);
        }

        AddCommand(new RenderCommand(RenderCommandKind.Sectors, _sectorCallCount));
        _sectorCalls[_sectorCallCount++] = new SectorCall(
            first,
            _sectorCount - first,
            center,
            new Vector4(
                Premultiplied.Multiply(color.R, color.A) / 255f,
                Premultiplied.Multiply(color.G, color.A) / 255f,
                Premultiplied.Multiply(color.B, color.A) / 255f,
                color.A / 255f
            ),
            _clip,
            min,
            max
        );

        static float Lerp(float a, float b, float t) => a + ((b - a) * t);
    }

    /// <summary>
    /// Returns the direction of an angle, (sin θ, −cos θ), in double rounded to float: the GPU's sine and cosine err by more
    /// than a sample's distance from a side (WARP put a sample 0.006 pixels outside one inside it).
    /// </summary>
    internal static Vector2 Direction(float angle) => new((float)Math.Sin(angle), (float)-Math.Cos(angle));

    /// <summary>The widest piece a polar trapezoid is cut into: π / 16 (design §5.3).</summary>
    internal const float MaxSectorAngle = MathF.PI / 16;

    /// <summary>How far a piece's quad reaches past it, in pixels: past the √2 / 2 a sample lies from its pixel's center.</summary>
    internal const float SectorMargin = 1;

    /// <summary>
    /// Writes the quad Sectors.hlsl draws for a piece, in the order of its triangle strip (design §5.3): the piece's wedge
    /// between its sides' rays, cut by the line that touches its outer radius and the chord of its inner one, every side
    /// pushed out by <paramref name="margin"/>. A piece of at most π / 16 lies inside it.
    /// </summary>
    internal static void SectorQuad(in SectorInstance piece, Vector2 center, float margin, Span<Vector2> corners)
    {
        var low = MathF.Max(0, MathF.Min(MathF.Min(piece.OuterFrom, piece.OuterTo), MathF.Min(piece.InnerFrom, piece.InnerTo)));
        var high = MathF.Max(0, MathF.Max(MathF.Max(piece.OuterFrom, piece.OuterTo), MathF.Max(piece.InnerFrom, piece.InnerTo)));

        // The middle direction halves the piece; the sides' normals are the directions turned a quarter back.
        var axis = Vector2.Normalize(piece.Start + piece.End);
        var from = new Vector2(-piece.Start.Y, piece.Start.X);
        var to = new Vector2(-piece.End.Y, piece.End.X);
        var (near, far) = ((low * Vector2.Dot(axis, piece.Start)) - margin, high + margin);
        corners[0] = center + Meet(from, -margin, axis, near);
        corners[1] = center + Meet(from, -margin, axis, far);
        corners[2] = center + Meet(to, margin, axis, near);
        corners[3] = center + Meet(to, margin, axis, far);

        // The point p with dot(p, a) = s and dot(p, b) = q.
        static Vector2 Meet(Vector2 a, float s, Vector2 b, float q)
        {
            var determinant = (a.X * b.Y) - (a.Y * b.X);
            return new Vector2(((s * b.Y) - (a.Y * q)) / determinant, ((a.X * q) - (b.X * s)) / determinant);
        }
    }

    /// <summary>Checks a text's style as <see cref="DrawText(string, Vector2, in TextStyle)"/> does.</summary>
    internal static void ValidateStyle(in TextStyle style)
    {
        if (!float.IsFinite(style.Size) || style.Size <= 0 || style.Size > TextEngine.MaxSize)
        {
            throw new ArgumentOutOfRangeException(nameof(style), style.Size, "The size is finite, above 0, and at most 512.");
        }

        if ((uint)style.Weight > (uint)FontWeight.Bold)
        {
            throw new ArgumentOutOfRangeException(nameof(style), style.Weight, "The weight is a named value.");
        }

        if ((uint)style.Horizontal > (uint)TextAlign.Right || (uint)style.Vertical > (uint)TextBaseline.Bottom)
        {
            throw new ArgumentOutOfRangeException(nameof(style), (style.Horizontal, style.Vertical), "The alignments are named values.");
        }

        if ((uint)style.Rotation > (uint)TextRotation.CounterClockwise90)
        {
            throw new ArgumentOutOfRangeException(nameof(style), style.Rotation, "The rotation is a named value.");
        }

        ArgumentException.ThrowIfNullOrEmpty(style.FontFamily, nameof(style));
        ArgumentException.ThrowIfNullOrEmpty(style.Locale, nameof(style));
    }

    internal static Vector4 Premultiply(Color color) =>
        new(
            Premultiplied.Multiply(color.R, color.A) / 255f,
            Premultiplied.Multiply(color.G, color.A) / 255f,
            Premultiplied.Multiply(color.B, color.A) / 255f,
            color.A / 255f
        );

    /// <summary>Throws unless each span is empty or as long as the centers, and each shape is a named value.</summary>
    private static void ValidateMarkerSpans(int count, ReadOnlySpan<Color> colors, ReadOnlySpan<float> sizes, ReadOnlySpan<MarkerShape> shapes)
    {
        if (!colors.IsEmpty && colors.Length != count)
        {
            throw new ArgumentException("There is one color for each center, or none.", nameof(colors));
        }

        if (!sizes.IsEmpty && sizes.Length != count)
        {
            throw new ArgumentException("There is one size for each center, or none.", nameof(sizes));
        }

        if (!shapes.IsEmpty && shapes.Length != count)
        {
            throw new ArgumentException("There is one shape for each center, or none.", nameof(shapes));
        }

        foreach (var shape in shapes)
        {
            if (!MarkerStyle.IsShape(shape))
            {
                throw new ArgumentOutOfRangeException(nameof(shapes), shape, "A shape is a named MarkerShape value.");
            }
        }
    }

    /// <summary>Throws unless the values of a style that the markers use are in range: its size and its shape only when no span gives them.</summary>
    private static void ValidateStyle(in MarkerStyle style, bool usesSize, bool usesShape)
    {
        if (usesSize && (!float.IsFinite(style.Size) || style.Size <= 0))
        {
            throw new ArgumentOutOfRangeException(nameof(style), style.Size, "The size is finite and above 0.");
        }

        if (!float.IsFinite(style.Stroke) || style.Stroke <= 0 || style.Stroke > MarkerStyle.MaxStroke)
        {
            throw new ArgumentOutOfRangeException(nameof(style), style.Stroke, "The stroke is finite, above 0, and at most 4,096.");
        }

        if (usesShape && !MarkerStyle.IsShape(style.Shape))
        {
            throw new ArgumentOutOfRangeException(nameof(style), style.Shape, "The shape is a named MarkerShape value.");
        }
    }

    /// <summary>Records the markers: an empty span of colors, sizes, or shapes takes the style's value. The shapes are named values.</summary>
    private void AddMarkers(
        ReadOnlySpan<Vector2> centers,
        ReadOnlySpan<Color> colors,
        ReadOnlySpan<float> sizes,
        ReadOnlySpan<MarkerShape> shapes,
        in MarkerStyle style
    )
    {
        ValidateStyle(style, sizes.IsEmpty, shapes.IsEmpty);
        if (_markerCount + centers.Length > _markers.Length)
        {
            Array.Resize(ref _markers, Math.Max(_markerCount + centers.Length, _markers.Length * 2));
        }

        var stroke = MarkerInstance.StrokeBits(style.Stroke);
        var kind = (uint)style.Shape | stroke;
        var one = colors.IsEmpty ? Premultiply(style.Color) : default;
        var first = _markerCount;
        for (var i = 0; i < centers.Length; i++)
        {
            var center = centers[i];
            var size = sizes.IsEmpty ? style.Size : sizes[i];
            if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(size) || size <= 0)
            {
                continue;
            }

            _markers[_markerCount++] = new MarkerInstance(
                center,
                size,
                shapes.IsEmpty ? kind : (uint)shapes[i] | stroke,
                colors.IsEmpty ? one : Premultiply(colors[i])
            );
        }

        if (_markerCount == first)
        {
            return;
        }

        if (_markerCallCount == _markerCalls.Length)
        {
            Array.Resize(ref _markerCalls, _markerCalls.Length * 2);
        }

        AddCommand(new RenderCommand(RenderCommandKind.Markers, _markerCallCount));
        _markerCalls[_markerCallCount++] = new MarkerCall(first, _markerCount - first, _clip);
    }

    /// <summary>
    /// Returns room for the elements of one call of element lines after those recorded (design §5.3 "線分ごとの色", row
    /// R3e4): the caller writes the first elements of it in place, then records them with <see cref="DrawElementLines"/>.
    /// </summary>
    /// <param name="count">The most elements the caller writes.</param>
    /// <returns>The room, <paramref name="count"/> long.</returns>
    internal Span<ElementLineRecord> ElementLineSpace(int count)
    {
        if (_elementLineCount + count > _elementLines.Length)
        {
            Array.Resize(ref _elementLines, Math.Max(_elementLineCount + count, _elementLines.Length * 2));
        }

        return _elementLines.AsSpan(_elementLineCount, count);
    }

    /// <summary>
    /// Records the first elements written into the room of <see cref="ElementLineSpace"/> as one call (design §5.3 "線分ごとの色",
    /// row R3e4): each element in its own color, in order, under the current clip. An element is the line from
    /// <see cref="ElementLineRecord.A"/> to <see cref="ElementLineRecord.B"/>, with an error bar's caps across both ends when
    /// <paramref name="parts"/> is 3. The style's color is not used. Its width 0, or no element, records nothing.
    /// </summary>
    /// <param name="count">The number of elements written.</param>
    /// <param name="parts">1 for lines alone, 3 for error bars with caps.</param>
    /// <param name="style">The stroke: its width, cap, and dashes. A line has no join.</param>
    /// <param name="capsAlongY">Whether the caps run along the target's y (a flipped panel) rather than its x.</param>
    /// <exception cref="ArgumentOutOfRangeException">The style is out of range, or <paramref name="parts"/> is neither 1 nor 3.</exception>
    internal void DrawElementLines(int count, int parts, in LineStyle style, bool capsAlongY) =>
        RecordElementLines(count, parts, style, capsAlongY, default);

    /// <summary>
    /// Records the first elements written into the room of <see cref="ElementLineSpace"/> as one call of a polar panel's
    /// radial lines and arcs (design §5.3 "polar", Issue #810 Decision 8): each element's ends are (θ, ρ) from the center, θ
    /// in radians from 12 o'clock clockwise and ρ in physical pixels, and its part 0 is the radial line when the two θ are
    /// equal, else the arc at the first ρ from the first θ to the second. An error bar's caps are arcs of the caps' half
    /// angle when <see cref="ElementLinePolar.CapsArcs"/>, else radial lines of the caps' half length.
    /// </summary>
    /// <param name="count">The number of elements written.</param>
    /// <param name="parts">1 for lines alone, 3 for error bars with caps.</param>
    /// <param name="style">The stroke: its width, cap, and dashes. A line has no join.</param>
    /// <param name="polar">The center, the radii the parts are cut to, the sectors of the longest arc, and the caps' kind.</param>
    /// <exception cref="ArgumentOutOfRangeException">The style is out of range, or <paramref name="parts"/> is neither 1 nor 3.</exception>
    internal void DrawPolarElementLines(int count, int parts, in LineStyle style, in ElementLinePolar polar) =>
        RecordElementLines(count, parts, style, capsAlongY: false, polar with { Enabled = true });

    private void RecordElementLines(int count, int parts, in LineStyle style, bool capsAlongY, in ElementLinePolar polar)
    {
        ValidateStyle(style);
        if (parts is not (1 or 3))
        {
            throw new ArgumentOutOfRangeException(nameof(parts), parts, "An element has 1 part, or 3 for an error bar with caps.");
        }

        if (style.Width == 0 || count == 0)
        {
            return;
        }

        if (_elementLineCallCount == _elementLineCalls.Length)
        {
            Array.Resize(ref _elementLineCalls, _elementLineCalls.Length * 2);
        }

        AddCommand(new RenderCommand(RenderCommandKind.ElementLines, _elementLineCallCount));
        _elementLineCalls[_elementLineCallCount++] = new ElementLineCall(style, _elementLineCount, count, parts, capsAlongY, _clip, polar);
        _elementLineCount += count;
    }

    /// <summary>
    /// Records the first elements written into the room of <see cref="ElementLineSpace"/> as one call of a polar panel's
    /// segments of their own colors (design §5.3 "らせんの segment", Issue #810 Decisions 3, 10, 11, and 15): each element's
    /// ends are the (θ, ρ) of the segment cut to the panel's edges, and its <see cref="ElementLineRecord.Cap"/> holds the bits
    /// of its first chord's number among the call's (<see cref="ChordBits"/>), so that the shader makes chord k of segment j's
    /// n from its ends alone. The style's color and join are not used: the chords of a segment join round.
    /// </summary>
    /// <param name="count">The number of elements written.</param>
    /// <param name="style">The stroke: its width, cap, and dashes.</param>
    /// <param name="center">The panel's center.</param>
    /// <param name="chords">The elements' chords in all.</param>
    /// <exception cref="ArgumentOutOfRangeException">The style is out of range.</exception>
    internal void DrawPolarSegmentLines(int count, in LineStyle style, Vector2 center, int chords) =>
        RecordElementLines(count, 1, style, capsAlongY: false, new ElementLinePolar(true, center, 0, 0, 0, false, chords));

    /// <summary>Returns a chord's number held in a float's bits, as the shaders of a polar panel's segments read it with asuint.</summary>
    internal static float ChordBits(int first) => BitConverter.Int32BitsToSingle(first);

    /// <summary>
    /// Records a polar panel's segments of one color as one polyline of the shader's chords (design §5.3 "らせんの segment",
    /// Issue #810 Decision 15): each segment's ends as the (θ, ρ) of <paramref name="segments"/>, cut to the panel's edges,
    /// cut by the shader into its <see cref="PolarSegment.Chords"/> chords. The segments are one shape, as a polyline's runs
    /// are: a pixel that two of them cover is colored once. The chords of a segment join round; the style's join is not
    /// used. Its width 0, or no segment, records nothing.
    /// </summary>
    /// <param name="segments">The segments.</param>
    /// <param name="center">The panel's center.</param>
    /// <param name="style">The stroke.</param>
    /// <exception cref="ArgumentOutOfRangeException">The style is out of range.</exception>
    internal void DrawPolarSegments(ReadOnlySpan<PolarSegment> segments, Vector2 center, in LineStyle style)
    {
        ValidateStyle(style);
        if (style.Width == 0 || segments.IsEmpty)
        {
            return;
        }

        if (_segmentCount + segments.Length > _segments.Length)
        {
            Array.Resize(ref _segments, Math.Max(_segmentCount + segments.Length, _segments.Length * 2));
        }

        // The box of the circle of the farthest end: every chord lies inside it.
        var first = _segmentCount;
        var (chords, far) = (0, 0f);
        foreach (var segment in segments)
        {
            _segments[_segmentCount++] = new SegmentRecord(segment.Start, segment.End, ChordBits(chords));
            chords += segment.Chords;
            far = MathF.Max(far, MathF.Max(segment.Start.Y, segment.End.Y));
        }

        if (_polylineCount == _polylines.Length)
        {
            Array.Resize(ref _polylines, _polylines.Length * 2);
        }

        AddCommand(new RenderCommand(RenderCommandKind.Polyline, _polylineCount));
        _polylines[_polylineCount++] = new PolylineRecord(
            style,
            first,
            segments.Length,
            _clip,
            center.X - far,
            center.Y - far,
            center.X + far,
            center.Y + far,
            Center: center,
            Chords: chords
        );
    }

    /// <summary>
    /// Returns a color premultiplied into RGBA8 with R in the low byte (row R3e4): an element line's record, as
    /// ElementLines.hlsl reads it.
    /// </summary>
    internal static uint PackPremultiplied(Color color) =>
        Premultiplied.Multiply(color.R, color.A)
        | ((uint)Premultiplied.Multiply(color.G, color.A) << 8)
        | ((uint)Premultiplied.Multiply(color.B, color.A) << 16)
        | ((uint)color.A << 24);

    /// <summary>
    /// Returns whether the elements of a stroke are drawn with R4's 32 samples rather than R2's distance (design §5.3 "線分ごとの色",
    /// Issue #799 Decisions 5 and 7): a cap that is not round, or more than one dash and gap. A line of elements has no join.
    /// </summary>
    internal static bool SamplesElements(in LineStyle style) => style.Cap != LineCap.Round || style.Dash is { Count: > 2 };

    private void AddCommand(RenderCommand command)
    {
        if (_commandCount == _commands.Length)
        {
            Array.Resize(ref _commands, _commands.Length * 2);
        }

        _commands[_commandCount++] = command;
    }

    /// <summary>
    /// Returns whether a stroke is drawn as pieces and samples rather than as row R2's capsules (design §5.3, row R4): a join or
    /// a cap that is not round, or more than one dash and gap.
    /// </summary>
    internal static bool UsesPieces(in LineStyle style) => style.Join != LineJoin.Round || style.Cap != LineCap.Round || style.Dash is { Count: > 2 };

    /// <summary>Throws unless a stroke is in range (design §5.1): what <see cref="DrawPolyline"/> and the spec's line layers check.</summary>
    internal static void ValidateStyle(in LineStyle style)
    {
        if (!float.IsFinite(style.Width) || style.Width < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(style), style.Width, "The width is finite and at least 0.");
        }

        if (style.Dash is { } dash)
        {
            // default(LineDash) has no interval and a period of 0; a pattern made otherwise has 2 to 8.
            var valid = float.IsFinite(dash.Offset) && dash.Period > 0;
            for (var i = 0; valid && i < dash.Count; i++)
            {
                valid = float.IsFinite(dash[i]) && dash[i] >= 0;
            }

            // A sum of finite lengths can still overflow to infinity.
            if (!valid || !float.IsFinite(dash.Period))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(style),
                    dash,
                    "A dash pattern has 2 or more intervals, each finite and at least 0, with a finite positive sum, and a finite Offset."
                );
            }
        }

        if ((uint)style.Join > (uint)LineJoin.Bevel)
        {
            throw new ArgumentOutOfRangeException(nameof(style), style.Join, "The join is a named value.");
        }

        if ((uint)style.Cap > (uint)LineCap.Square)
        {
            throw new ArgumentOutOfRangeException(nameof(style), style.Cap, "The cap is a named value.");
        }

        // default(LineStyle) has a MiterLimit of 0, which a round or bevel join never reads.
        if (style.Join == LineJoin.Miter && !(float.IsFinite(style.MiterLimit) && style.MiterLimit >= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(style), style.MiterLimit, "The miter limit of a miter join is finite and at least 1.");
        }
    }

    /// <summary>
    /// Adds the pieces a segment brings to a run that is not round (design §5.1): the start cap before the run's first segment
    /// with a length, and the join with the segment before it otherwise. A segment of length 0 brings nothing.
    /// </summary>
    private float AddSegmentPieces(ref RunState run, Vector2 start, Vector2 end, float along, in Stroke style)
    {
        run.HasSegment = true;
        var delta = end - start;

        // The length RecordSegments adds, so that both kinds of line measure the dash pattern alike.
        var length = Vector2.Distance(start, end);
        if (length == 0)
        {
            return 0;
        }

        var direction = delta / length;
        if (!run.HasDirection)
        {
            Cap(start, -direction, along, startOfRun: true, style);
            run.HasDirection = true;
        }
        else
        {
            Join(start, run.Direction, direction, along, style);
        }

        run.Direction = direction;
        return length;
    }

    /// <summary>Adds the end cap of a run, or the dot of a run of segments of length 0 only (design §5.1).</summary>
    private void EndRun(ref RunState run, Vector2 point, float along, in Stroke style)
    {
        if (run.HasDirection)
        {
            Cap(point, run.Direction, along, startOfRun: false, style);
        }
        else if (run.HasSegment && DashAt(style, along) is (true, _, _) or (_, true, _) or (_, _, true))
        {
            // The direction of a path of length 0 is the positive x axis (SVG 2 §9.4): its square is axis-aligned.
            Dot(point, Vector2.UnitX, style);
        }

        run = default;
    }

    /// <summary>Adds the piece of a join, or the caps where a dash ends or starts exactly at the point (design §5.1).</summary>
    private void Join(Vector2 point, Vector2 incoming, Vector2 outgoing, float along, in Stroke style)
    {
        var (left, right, zero) = DashAt(style, along);
        if (left && right)
        {
            var dot = Vector2.Dot(incoming, outgoing);
            var cross = (incoming.X * outgoing.Y) - (incoming.Y * outgoing.X);

            // Nearly straight on: the piece would have no area, and the union of samples leaves no seam between the boxes (§5.3).
            if (MathF.Abs(cross) < 1e-4f && dot > 0)
            {
                return;
            }

            var kind = style.Join switch
            {
                LineJoin.Round => PieceKind.Disk,
                LineJoin.Bevel => PieceKind.Bevel,

                // 1 / cos(θ / 2) past the limit is a bevel, at it still a miter; a reversal, cos 0, always is a bevel.
                _ => MathF.Sqrt(MathF.Max(0, (1 + dot) / 2)) * style.MiterLimit >= 1 ? PieceKind.Miter : PieceKind.Bevel,
            };
            AddPiece(point, incoming, outgoing, kind);
            return;
        }

        if (left)
        {
            Cap(point, incoming, along, startOfRun: false, style);
        }
        else if (right)
        {
            Cap(point, -outgoing, along, startOfRun: true, style);
        }
        else if (zero)
        {
            Dot(point, outgoing, style);
        }
    }

    /// <summary>
    /// Adds a cap at a run's end or a dash's end at a joint (design §5.1): <paramref name="outward"/> points away from the line.
    /// At the start of a run the line must be on just after the point; at the end, just before it.
    /// </summary>
    private void Cap(Vector2 point, Vector2 outward, float along, bool startOfRun, in Stroke style)
    {
        var (left, right, zero) = DashAt(style, along);
        if (startOfRun ? right : left)
        {
            AddCap(point, outward, style.Cap);
        }
        else if (zero && !(startOfRun ? left : right))
        {
            Dot(point, -outward, style);
        }
    }

    private void Dot(Vector2 point, Vector2 direction, in Stroke style)
    {
        // Both caps of a dash of length 0 at one point (SVG 2 §13.5.7): a circle, or a square along the direction.
        if (style.Cap == LineCap.Round)
        {
            AddPiece(point, direction, direction, PieceKind.Disk);
        }
        else if (style.Cap == LineCap.Square)
        {
            AddPiece(point, direction, direction, PieceKind.Square);
        }
    }

    private void AddCap(Vector2 point, Vector2 outward, LineCap cap)
    {
        if (cap == LineCap.Round)
        {
            AddPiece(point, outward, outward, PieceKind.Disk);
        }
        else if (cap == LineCap.Square)
        {
            AddPiece(point, outward, outward, PieceKind.SquareCap);
        }
    }

    private void AddPiece(Vector2 point, Vector2 incoming, Vector2 outgoing, PieceKind kind)
    {
        if (_pieceCount == _pieces.Length)
        {
            Array.Resize(ref _pieces, _pieces.Length * 2);
        }

        // Made in its slot: a record built on the stack and copied in 16-byte halves that overlap stalled on the store
        // forwarding, half of a mitered line's recording (docs/benchmarks/r4-lines.md).
        _pieces[_pieceCount++] = new PieceRecord(point, incoming, outgoing, kind);
    }

    /// <summary>
    /// Returns whether a dash pattern is on just before and just after a length along the run, and whether a dash of length 0
    /// sits exactly there (design §5.1). A solid line is on everywhere.
    /// </summary>
    internal static (bool Left, bool Right, bool Zero) DashAt(in Stroke style, float along)
    {
        if (style.Count == 0)
        {
            return (true, true, false);
        }

        var period = style.Ends[style.Count - 1];

        // With a floor as the shader takes it (LineMask.hlsl), not % (fmodf, a quarter of a dashed line's recording).
        var position = along + style.Offset;
        var phase = position - (MathF.Floor(position / period) * period);
        phase =
            phase < 0 ? phase + period
            : phase >= period ? phase - period
            : phase;
        var (left, right, zero) = (false, false, false);
        var start = 0f;
        for (var i = 0; i < style.Count; i += 2)
        {
            var end = style.Ends[i];
            if (end == start)
            {
                zero |= start == phase || (phase == 0 && start == period);
            }
            else
            {
                // An interval [start, end] that ends at the period also reaches phase 0 from the left.
                left |= (start < phase && phase <= end) || (phase == 0 && end == period);
                right |= start <= phase && phase < end;
            }

            start = style.Ends[i + 1];
        }

        return (left, right, zero);
    }
}

/// <summary>
/// What recording a polyline that is not round reads of its style, read once (design §5.1): the join, the cap, the miter
/// limit, and the dash pattern as the ends of its intervals summed from its start (no pattern: a count of 0).
/// </summary>
internal readonly struct Stroke
{
    public readonly LineJoin Join;
    public readonly LineCap Cap;
    public readonly float MiterLimit;
    public readonly float Offset;
    public readonly int Count;
    public readonly Ends Ends;

    public Stroke(in LineStyle style)
    {
        (Join, Cap, MiterLimit) = (style.Join, style.Cap, style.MiterLimit);
        if (style.Dash is { } dash)
        {
            (Offset, Count) = (dash.Offset, dash.Count);
            var sum = 0f;
            for (var i = 0; i < dash.Count; i++)
            {
                sum += dash[i];
                Ends[i] = sum;
            }
        }
    }
}

/// <summary>The ends of up to 8 dash intervals.</summary>
[System.Runtime.CompilerServices.InlineArray(LineDash.MaxIntervals)]
internal struct Ends
{
    private float _element;
}

/// <summary>The state of a run while a polyline that is not round is recorded: its last direction and whether it has segments.</summary>
internal struct RunState
{
    public Vector2 Direction;
    public bool HasDirection;
    public bool HasSegment;
}

/// <summary>What a recorded command draws.</summary>
internal enum RenderCommandKind : byte
{
    /// <summary>A polyline: the index is into <see cref="RenderList.Polylines"/>.</summary>
    Polyline,

    /// <summary>A text: the index is into <see cref="RenderList.Texts"/>.</summary>
    Text,

    /// <summary>A filled rectangle: the index is into <see cref="RenderList.Rects"/>.</summary>
    Rect,

    /// <summary>A filled column trapezoid: the index is into <see cref="RenderList.Columns"/>.</summary>
    Columns,

    /// <summary>One shape of polar trapezoids: the index is into <see cref="RenderList.SectorCalls"/> (row G11).</summary>
    Sectors,

    /// <summary>A tile of an image: the index is into <see cref="RenderList.Images"/> (row G9).</summary>
    Image,

    /// <summary>One call of markers: the index is into <see cref="RenderList.MarkerCalls"/> (row R3a).</summary>
    Markers,

    /// <summary>One run of resident markers: the index is into <see cref="RenderList.ResidentRuns"/> (row R3a).</summary>
    ResidentMarkers,

    /// <summary>One call of element lines: the index is into <see cref="RenderList.ElementLineCalls"/> (row R3e4).</summary>
    ElementLines,

    /// <summary>An addition to the density sums: the index is into <see cref="RenderList.Images"/> (row R3d1).</summary>
    DensityAdd,

    /// <summary>A resolve of the density sums: the index is into <see cref="RenderList.DensityResolves"/> (row R3d1).</summary>
    DensityResolve,

    /// <summary>A polyline in three dimensions: the index is into <see cref="RenderList.Polylines3D"/> (row K1b).</summary>
    Polyline3D,

    /// <summary>One call of markers in three dimensions: the index is into <see cref="RenderList.Marker3DCalls"/> (row K1b).</summary>
    Markers3D,
}

/// <summary>
/// How the density sums of a layer's parts in a panel become colors (design §5.5.2 "行 R3d1 のカテゴリの密度の合成", row
/// R3d1): the color is the mean of the parts' colors by their counts, and the opacity the place of the sum
/// under the largest sum in the clip.
/// </summary>
/// <param name="Norm">How a sum maps to its place from 0 to 1.</param>
/// <param name="Opacity">What the place is multiplied by.</param>
/// <param name="Table">The row of the color table the place is read in, in place of the mean color; −1 for the mean.</param>
/// <param name="Highlight">The number of the region whose outside fades; 0 for none.</param>
/// <param name="Clip">The pixels resolved: the clip of the list.</param>
internal readonly record struct DensityResolve(DensityNorm Norm, float Opacity, int Table, int Highlight, ClipRect Clip = default);

/// <summary>
/// One tile of an image as the GPU reads it (design §5.1, §5.3, row G9): the target point of the tile's texel corner (0, 0)
/// and the target vectors of one texel along its columns and rows, which flip and a turned-over extent set; the range of
/// texels drawn; where they are read in the slot's face (an ancestor's part when the tile is not there yet); and how the
/// texel is painted. 96 bytes, laid out as the HLSL structure of Image.hlsl.
/// </summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal struct ImageInstance
{
    /// <summary>The bit of <see cref="Flags"/> that leaves a number read as exactly 0 transparent (row R3b1).</summary>
    internal const uint ZeroTransparent = 64;

    /// <summary>The bit of <see cref="Flags"/> of a reversed color scale.</summary>
    internal const uint Reversed = 32;

    /// <summary>The bit of <see cref="Flags"/> of an RGBA tile, which reads no color table.</summary>
    internal const uint Rgba = 2;

    /// <summary>
    /// The bit of <see cref="Flags"/> of an addition to the density sums, which reads no color table: <see cref="Low"/>,
    /// <see cref="High"/>, and <see cref="Middle"/> are the part's straight color, and <see cref="Opacity"/> what a count is
    /// multiplied by to be points a square physical pixel (row R3d1).
    /// </summary>
    internal const uint DensityAdd = 128;

    /// <summary>The bit of <see cref="Flags"/> of an addition that reads no tile: its count is 1 at every pixel (row R3d1).</summary>
    internal const uint NoTile = 256;

    /// <summary>The target point of the tile's texel corner (0, 0), in physical pixels.</summary>
    public Vector2 Origin;

    /// <summary>The target vector of one texel along the tile's columns.</summary>
    public Vector2 AlongU;

    /// <summary>The target vector of one texel along the tile's rows.</summary>
    public Vector2 AlongV;

    /// <summary>The texels drawn: u0, v0, u1, v1, in the tile's texels, the ends past the image's edge cut.</summary>
    public Vector4 Range;

    /// <summary>The face texel (border left out) that tile texel (0, 0) reads.</summary>
    public Vector2 SampleOrigin;

    /// <summary>The face texels a tile texel spans: 1, or 1 / 2^k for an ancestor k levels up.</summary>
    public float SampleScale;

    /// <summary>The slot's slice in its page.</summary>
    public uint Slice;

    /// <summary>
    /// Bit 0 bilinear; bit 1 RGBA; bits 2 and 3 the transform (linear, log, symlog, pow); bit 4 diverging; bit 5 reversed;
    /// bit 6 a number read as exactly 0 is transparent (the empty bins of a density tile, row R3b1); bit 7 an addition to the
    /// density sums, and bit 8 one of no tile (row R3d1).
    /// </summary>
    public uint Flags;

    /// <summary>The row of the color table.</summary>
    public uint Table;

    /// <summary>The symlog constant or the pow exponent.</summary>
    public float Constant;

    /// <summary>The low end of the color domain in the scale space, less the tile's origin.</summary>
    public float Low;

    /// <summary>The high end of the color domain.</summary>
    public float High;

    /// <summary>The diverging middle.</summary>
    public float Middle;

    /// <summary>The alpha the image is drawn with.</summary>
    public float Opacity;

    /// <summary>
    /// The number of the list's <see cref="HighlightRegion"/> whose outside the tile fades, judged at each pixel's center (a
    /// density's highlight, row R3c); 0 for none.
    /// </summary>
    public uint Highlight;

    /// <summary>Pads the record to 96 bytes.</summary>
    public Vector2 Padding;

    /// <summary>Returns the record as an addition to the density sums: of a part's color, each count worth <paramref name="perCount"/> points a square physical pixel.</summary>
    public readonly ImageInstance OfDensity(Color color, float perCount) =>
        this with
        {
            Flags = Flags | DensityAdd,
            Low = color.R / 255f,
            High = color.G / 255f,
            Middle = color.B / 255f,
            Opacity = perCount,
        };
}

/// <summary>The look of the markers of one <see cref="RenderList.DrawMarkers(ReadOnlySpan{Vector2}, in MarkerStyle)"/> call (design §5.1, row R3a).</summary>
/// <param name="Color">The color. Not used by the call that takes a color for each marker.</param>
/// <param name="Size">The diameter of a disc, and the side of the box any other shape fits in, in physical pixels: finite and above 0.</param>
/// <param name="Shape">The shape.</param>
/// <param name="Stroke">The width of the two lines of a cross or an x, in physical pixels: finite, above 0, and at most 4,096. Other shapes do not use it.</param>
public readonly record struct MarkerStyle(Color Color, float Size, MarkerShape Shape = MarkerShape.Circle, float Stroke = 1)
{
    /// <summary>The greatest stroke: the record holds it in sixteenths of a pixel in 24 bits.</summary>
    internal const float MaxStroke = 4096;

    /// <summary>
    /// Returns whether a shape is a named value. Not <see cref="Enum.IsDefined{TEnum}(TEnum)"/>: with it, the first
    /// <c>DrawMarkers</c> of a frame allocated 248 bytes in 1 to 3 of 5 frames when the D3D11 tests ran beside a build, and
    /// nothing with this comparison (PR #439). Why it allocates was not confirmed.
    /// </summary>
    internal static bool IsShape(MarkerShape shape) =>
        shape is MarkerShape.Circle or MarkerShape.Square or MarkerShape.Cross or MarkerShape.Triangle or MarkerShape.Diamond or MarkerShape.X;
}

/// <summary>
/// One marker as the GPU reads it (design §5.1, §5.3, row R3a): its center and size in physical pixels, its shape with a
/// stroke of a cross or an x, and its premultiplied color. 32 bytes, laid out as the HLSL structure of Markers.hlsl.
/// </summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal readonly record struct MarkerInstance(Vector2 Center, float Size, uint Kind, Vector4 Color)
{
    /// <summary>
    /// Returns the stroke of a cross or an x in the bits of <see cref="Kind"/>: in sixteenths of a pixel above the shape's 8
    /// bits, as Markers.hlsl reads it.
    /// </summary>
    internal static uint StrokeBits(float stroke) => (uint)MathF.Round(stroke * 16) << 8;
}

/// <summary>
/// A resident cell as the GPU reads it for one frame (design §5.5.2 "GPU での写し方と精度"): a base position in the cell,
/// the base's pixel, and the pixels of one unit, on each axis. A point of the cell is at the base's pixel plus its
/// distance from the base in units times the scale. 24 bytes, laid out as the HLSL structure of Markers.hlsl.
/// </summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal readonly record struct ResidentCellRecord(uint BaseX, uint BaseY, float PixelX, float PixelY, float ScaleX, float ScaleY);

/// <summary>
/// A run of resident markers: points that follow one another in one page of the residency cache, drawn with one look
/// (design §5.1 "常駐の点"). A run is whole blocks of the page (row R3b2, design §5.5.2 "見えるブロックだけを描く"): a block's
/// points are not in the copy's order (<see cref="PointPages.Stride"/>), so a run is not cut inside one.
/// </summary>
/// <param name="Slot">
/// The page's slot in <see cref="PointPages"/>, or −1 for a page that is not on the GPU yet: the run draws nothing, and
/// holds the place the page's run takes once the page is sent.
/// </param>
/// <param name="First">The run's first point in the page.</param>
/// <param name="Count">The number of points of the run.</param>
/// <param name="Cells">Where the part's cells begin in <see cref="RenderList.ResidentCells"/>: a point's cell number is added to it.</param>
/// <param name="Size">The size of each marker, in physical pixels.</param>
/// <param name="Kind">The shape and the stroke of a cross or an x, as <see cref="MarkerInstance.Kind"/>.</param>
/// <param name="Color">The premultiplied color.</param>
/// <param name="Swap">Whether x runs down the target and y across it: a flipped plot.</param>
/// <param name="ClampLow">The least pixel a center takes on each of the data's axes: an axis that holds values to its domain.</param>
/// <param name="ClampHigh">The greatest pixel a center takes on each of the data's axes.</param>
/// <param name="Clip">The clip when the run was recorded.</param>
/// <param name="Highlight">
/// The number of the list's <see cref="HighlightRegion"/> whose outside the run fades, judged at each marker's center (row
/// R3c); 0 for none.
/// </param>
/// <param name="Polar">
/// The circle of a run of a polar panel (row R3e2), whose centers the cells place in the stretched space; the default, of
/// <see cref="ResidentPolar.Length"/> 0, for a cartesian run.
/// </param>
/// <param name="Codes">
/// The colors and the sizes of a run whose points have their own (row R3d2); the default for a run in one color and one size.
/// </param>
internal readonly record struct ResidentMarkerRun(
    int Slot,
    int First,
    int Count,
    int Cells,
    float Size,
    uint Kind,
    Vector4 Color,
    bool Swap,
    Vector2 ClampLow,
    Vector2 ClampHigh,
    ClipRect Clip,
    int Highlight = 0,
    ResidentPolar Polar = default,
    ResidentCodes Codes = default
);

/// <summary>
/// Where a run of resident markers finds each point's color and size (design §5.1, §5.5.2 "行 R3d2 のエンコードの列", row
/// R3d2): the page of their codes (<see cref="PointCode"/>) and how a code is read.
/// </summary>
/// <param name="Drawn">Whether the run's points have codes.</param>
/// <param name="Slot">The slot of the page of codes, or −1 when it is not on the GPU yet: the run draws nothing.</param>
/// <param name="First">The code of the run's first point in the page.</param>
/// <param name="Table">The row of the color table, or −1 for points in the run's color.</param>
/// <param name="Reverse">Whether the color scale is reversed.</param>
/// <param name="Least">The least diameter, in physical pixels.</param>
/// <param name="Greatest">The greatest diameter, in physical pixels.</param>
/// <param name="Opacity">The layer's opacity, which a color of the table takes: the run's own color has it already.</param>
internal readonly record struct ResidentCodes(bool Drawn, int Slot, int First, int Table, bool Reverse, float Least, float Greatest, float Opacity);

/// <summary>
/// The circle a polar run of resident markers is mapped to (design §5.5.2 "索引の道の polar" "写し方", row R3e2): the vertex
/// shader takes a center's angle pixel a and radius pixel c in the stretched space to θ = σ · (Start + a / L · 2π) and r =
/// r0 + c, as <see cref="PolarTransform.Map"/> does. The backend's pipeline keeps a table of the directions for each (L,
/// Start, σ) (Issue #806 Decision 4): the run carries the three values, not the table.
/// </summary>
/// <param name="CenterX">The circle's center's x, in physical pixels of the target.</param>
/// <param name="CenterY">The circle's center's y.</param>
/// <param name="Inner">The inner radius r0, in physical pixels.</param>
/// <param name="Outer">The greatest radius pixel drawn: R − r0 and <see cref="PolarTransform.OuterTolerance"/> more.</param>
/// <param name="Length">The length L of the outer circle in whole pixels, ⌈2πR⌉: the angle pixels of a turn; 0 for no circle.</param>
/// <param name="Start">The angle of angle pixel 0 from 12 o'clock, in radians, before the direction: <see cref="PolarCoordSpec.Start"/>.</param>
/// <param name="Clockwise">Whether the angle runs clockwise on the target: σ is 1, otherwise −1.</param>
/// <param name="ThetaIsY">Whether y is the angle; otherwise x is.</param>
/// <param name="Turns">Where the part's cells' turns begin in <see cref="RenderList.ResidentTurns"/>: a point's cell number is added to it.</param>
internal readonly record struct ResidentPolar(
    double CenterX,
    double CenterY,
    int Inner,
    double Outer,
    int Length,
    double Start,
    bool Clockwise,
    bool ThetaIsY,
    int Turns = 0
)
{
    /// <summary>Returns the circle of a panel's polar transform.</summary>
    public static ResidentPolar Of(in PolarTransform polar) =>
        new(
            polar.CenterX,
            polar.CenterY,
            polar.Inner,
            polar.Radius - polar.Inner + PolarTransform.OuterTolerance,
            polar.Circumference,
            polar.Start,
            polar.Clockwise,
            !polar.ThetaIsX
        );

    /// <summary>
    /// Returns the table of the directions of a circle of (L, Start, σ) into a span of L entries (design §5.5.2 "表"): the
    /// (sin θ_k, cos θ_k) of θ_k = σ · (Start + 2πk / L) for k from 0 to L − 1, computed in double and rounded to float.
    /// </summary>
    public static void Table(int length, double start, bool clockwise, Span<Vector2> table)
    {
        var sigma = clockwise ? 1.0 : -1.0;
        for (var k = 0; k < length; k++)
        {
            var theta = sigma * (start + (2 * Math.PI * k / length));
            table[k] = new Vector2((float)Math.Sin(theta), (float)Math.Cos(theta));
        }
    }
}

/// <summary>
/// The units of a turn of a polar cell's angle axis, U = L ÷ |scale|, its scale the pixels of a unit in double, of which its
/// record holds the float (design §5.5.2 "基準の画素", Issue #806 Decision 9): the vertex shader takes ⌊d ÷ Whole⌋ turns out
/// of a point's units d from the cell's base before d becomes a float, so that a point many turns from the base keeps the
/// precision of a point inside a turn. U is of the scale in double, so that the turns taken out are turns of the true map,
/// not of the float scale, which is off by up to 2^-24 of itself. 8 bytes, laid out as the HLSL uint2 of Markers.hlsl, the
/// fraction as its bits.
/// </summary>
/// <param name="Whole">⌊U⌋; 0 for a cell no point of which lies a turn from its base (U of 2^32 or more), or an angle axis that clamps.</param>
/// <param name="Fraction">U − ⌊U⌋.</param>
internal readonly record struct ResidentCellTurn(uint Whole, float Fraction)
{
    /// <summary>Returns the turn of a cell of a scale, the pixels of a unit of its record on the angle axis, and a turn of L pixels.</summary>
    /// <param name="scale">The pixels of a unit in double, signed; 0 or not finite for a cell of no extent.</param>
    /// <param name="length">L, the pixels of a turn; 0 for an axis that wraps nothing.</param>
    public static ResidentCellTurn Of(double scale, int length)
    {
        var units = length > 0 && double.IsFinite(scale) && scale != 0 ? length / Math.Abs(scale) : double.PositiveInfinity;
        if (!(units < SpatialSnapshot.CellUnits))
        {
            return default;
        }

        var whole = Math.Floor(units);
        return new ResidentCellTurn((uint)whole, (float)(units - whole));
    }
}

/// <summary>
/// The region of a selection that a highlight keeps (design §6.4 "生の点の強調", "密度の強調", row R3c, Issue #471 Decisions 6, 7,
/// and 12): what a run of resident markers or a density's tile draws outside it is faded to <see cref="Faded"/> of its
/// opacity. A point lies in it when it lies in the box, of the target's physical pixels with its ends; and for a lasso, when
/// the mask's bit of the pixel under it is set, a bit a pixel whose center the polygon holds. 32 bytes, laid out as the HLSL
/// structures of Markers.hlsl and Image.hlsl.
/// </summary>
/// <param name="Box">The left, top, right, and bottom ends: a rectangle's or an x range's, or the mask's pixels.</param>
/// <param name="MaskLeft">The pixel of the mask's first column.</param>
/// <param name="MaskTop">The pixel of the mask's first row.</param>
/// <param name="MaskFirst">Where the mask's words begin in <see cref="RenderList.HighlightMasks"/>.</param>
/// <param name="MaskStride">The words of a row of the mask; 0 for a region of no mask.</param>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal readonly record struct HighlightRegion(Vector4 Box, int MaskLeft, int MaskTop, uint MaskFirst, uint MaskStride)
{
    /// <summary>The share of its opacity what lies outside the region keeps (Issue #471 Decision 12).</summary>
    internal const float Faded = 0.2f;
}

/// <summary>One call of markers: a range of <see cref="RenderList.Markers"/> and the clip when it was recorded.</summary>
internal readonly record struct MarkerCall(int Start, int Count, ClipRect Clip);

/// <summary>One recorded command: its kind and the index of its record.</summary>
internal readonly record struct RenderCommand(RenderCommandKind Kind, int Index);

/// <summary>
/// One recorded text: its characters in the list's buffer (row I1c), the position, the style, the clip when it was
/// recorded, and the shape its owner made outside the shaping cache, if any (Issue #378). Two records are equal when their
/// characters are, wherever they lie, whoever shaped them.
/// </summary>
internal readonly record struct TextRecord(ReadOnlyMemory<char> Chars, Vector2 Position, TextStyle Style, ClipRect Clip, ShapedText? Shaped = null)
{
    /// <summary>Gets the characters as a string. Allocates; tests only.</summary>
    public string Text => Chars.ToString();

    /// <inheritdoc />
    public bool Equals(TextRecord other) =>
        Chars.Span.SequenceEqual(other.Chars.Span) && Position == other.Position && Style == other.Style && Clip == other.Clip;

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(string.GetHashCode(Chars.Span), Position, Style, Clip);
}

/// <summary>
/// One filled rectangle as the GPU reads it (design §5.1, §5.3): its top left, width, and height in physical pixels, and its
/// premultiplied color. 32 bytes, laid out as the HLSL structure of Rect.hlsl.
/// </summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal readonly record struct RectInstance(float X, float Y, float Width, float Height, Vector4 Color);

/// <summary>
/// One trapezoid of a pixel column (design §5.1): its left and right sides, and its top and bottom edges by their values at
/// those sides, in physical pixels of the target, y down.
/// </summary>
/// <param name="Left">The left side.</param>
/// <param name="Right">The right side, past <paramref name="Left"/>.</param>
/// <param name="TopLeft">The top edge at the left side.</param>
/// <param name="TopRight">The top edge at the right side.</param>
/// <param name="BottomLeft">The bottom edge at the left side.</param>
/// <param name="BottomRight">The bottom edge at the right side.</param>
public readonly record struct ColumnTrapezoid(float Left, float Right, float TopLeft, float TopRight, float BottomLeft, float BottomRight);

/// <summary>Which way a column trapezoid's sides run (design §5.1, row G10).</summary>
public enum ColumnAxis
{
    /// <summary>Left and Right are x values; the top and bottom edges are y values.</summary>
    Vertical,

    /// <summary>
    /// x and y swapped: Left and Right are y values (top to bottom), TopLeft and BottomLeft are the x ends of the row at
    /// Left, and TopRight and BottomRight those of the row at Right. A flipped area or band draws these.
    /// </summary>
    Horizontal,
}

/// <summary>
/// One column trapezoid as the GPU reads it (design §5.3): its sides, its edges' values at them, 1 when x and y are swapped
/// (<see cref="ColumnAxis.Horizontal"/>) or 0, an unused float, and the premultiplied color. 48 bytes, laid out as the
/// HLSL structure of Columns.hlsl.
/// </summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal readonly record struct ColumnInstance(
    float Left,
    float Right,
    float TopLeft,
    float TopRight,
    float BottomLeft,
    float BottomRight,
    float Horizontal,
    float Unused,
    Vector4 Color
);

/// <summary>
/// One trapezoid of a polar coordinate system (design §5.1, row G11): the angles it covers, in radians from 12 o'clock and
/// clockwise on the target, and its outer and inner radii at those angles, in physical pixels. Between From and To each
/// edge's radius runs linearly in the angle; which edge is inner does not matter.
/// </summary>
/// <param name="From">The first angle.</param>
/// <param name="To">The last angle, past <paramref name="From"/> by at most a full turn.</param>
/// <param name="OuterFrom">The outer radius at <paramref name="From"/>.</param>
/// <param name="OuterTo">The outer radius at <paramref name="To"/>.</param>
/// <param name="InnerFrom">The inner radius at <paramref name="From"/>.</param>
/// <param name="InnerTo">The inner radius at <paramref name="To"/>.</param>
public readonly record struct SectorTrapezoid(float From, float To, float OuterFrom, float OuterTo, float InnerFrom, float InnerTo);

/// <summary>
/// One piece of a polar trapezoid as the GPU reads it (design §5.3): a trapezoid of at most π / 16, the directions of its
/// sides, (sin θ, −cos θ) made on the CPU in double, and two unused floats. 48 bytes, laid out as the HLSL structure of
/// Sectors.hlsl.
/// </summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal readonly record struct SectorInstance(
    float From,
    float To,
    float OuterFrom,
    float OuterTo,
    float InnerFrom,
    float InnerTo,
    Vector2 Start,
    Vector2 End,
    float Unused0,
    float Unused1
);

/// <summary>
/// One recorded call of <see cref="RenderList.DrawSectors"/>: its range of pieces, its center, its premultiplied color, its
/// clip, and the box of its pieces' quads, which the color pass covers (design §5.3).
/// </summary>
internal readonly record struct SectorCall(int Start, int Count, Vector2 Center, Vector4 Color, ClipRect Clip, Vector2 Min, Vector2 Max);

/// <summary>A rectangle of whole pixels, edges included on the left and top and excluded on the right and bottom.</summary>
internal readonly record struct ClipRect(long Left, long Top, long Right, long Bottom)
{
    internal static ClipRect All => new(long.MinValue / 4, long.MinValue / 4, long.MaxValue / 4, long.MaxValue / 4);
}

/// <summary>
/// One recorded polyline: its stroke, its run of segments, its clip, and the bounding box of its finite points. A polar
/// panel's segments of one color (<see cref="Chords"/> above 0) hold the (θ, ρ) of their ends from <see cref="Center"/> and
/// their first chord's bits in place of the length along (<see cref="RenderList.DrawPolarSegments"/>).
/// </summary>
internal readonly record struct PolylineRecord(
    LineStyle Style,
    int SegmentStart,
    int SegmentCount,
    ClipRect Clip,
    float MinX,
    float MinY,
    float MaxX,
    float MaxY,
    int PieceStart = 0,
    int PieceCount = 0,
    Vector2 Center = default,
    int Chords = 0
);

/// <summary>What a piece of a polyline that is not round is (design §5.1, §5.3, row R4).</summary>
internal enum PieceKind : uint
{
    /// <summary>A join cut straight across the two outer corners.</summary>
    Bevel,

    /// <summary>A join carried to where the outer edges meet.</summary>
    Miter,

    /// <summary>A circle the width of the line: a round join, a round cap, or a round dot.</summary>
    Disk,

    /// <summary>A half square past the point along <see cref="PieceRecord.In"/>: a square cap.</summary>
    SquareCap,

    /// <summary>A square the width of the line centered on the point, along <see cref="PieceRecord.In"/>: a square dot.</summary>
    Square,
}

/// <summary>
/// One join or cap of a polyline that is not round, as the GPU reads it (design §5.3): the point, the incoming and outgoing
/// directions of a join (for a cap, both point away from the line), and the kind. 32 bytes with 4 unused, laid out as the
/// HLSL structure: two aligned 16-byte halves, which the copies of a record of 28 bytes were not.
/// </summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = 32)]
internal readonly record struct PieceRecord(Vector2 Point, Vector2 In, Vector2 Out, PieceKind Kind);

/// <summary>
/// One segment as the GPU reads it: its ends and the length along the polyline from the start of its run to its first end
/// (design §5.1). 20 bytes, laid out as the HLSL structure of the line shaders.
/// </summary>
internal readonly record struct SegmentRecord(Vector2 Start, Vector2 End, float Along);

/// <summary>
/// One element of a line layer of its own colors, as the GPU reads it (design §5.3 "線分ごとの色", row R3e4): the ends of
/// its line (an error bar's YMin end and YMax end), its caps' half length (an error bar's, 0 otherwise), and its color
/// premultiplied into RGBA8 with R in the low byte. 24 bytes, laid out as the HLSL structure of ElementLines.hlsl.
/// </summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal readonly record struct ElementLineRecord(Vector2 A, Vector2 B, float Cap, uint Color);

/// <summary>
/// One recorded call of element lines: its stroke, its run of elements, their parts, the caps' direction, its clip, and
/// on a polar panel its arcs (row R3e4).
/// </summary>
internal readonly record struct ElementLineCall(
    LineStyle Style,
    int Start,
    int Count,
    int Parts,
    bool CapsAlongY,
    ClipRect Clip,
    ElementLinePolar Polar
);

/// <summary>
/// The polar side of a call of element lines (design §5.3 "polar", Issue #810 Decision 8): whether its ends are (θ, ρ),
/// the center, the radii between which its parts are drawn (a radial part cut to them, an arc outside them left out), the
/// most sectors an arc of the call is drawn in (S), and whether an error bar's caps are arcs; for a call of segments,
/// its chords in all (Issue #810 Decision 15), 0 for rules and error bars.
/// </summary>
internal readonly record struct ElementLinePolar(bool Enabled, Vector2 Center, float Inner, float Outer, int Sectors, bool CapsArcs, int Chords = 0)
{
    /// <summary>The largest deviation of a sector's chord from its arc that sets the sectors, in physical pixels: §4.4's ε.</summary>
    public const double Tolerance = 0.25;

    /// <summary>
    /// Returns the sectors an arc of a radius and an angle span is drawn in (design §5.3 "四角"): §4.4's count with Δr = 0,
    /// ⌈√(ρ Δθ² / (8ε))⌉, the span held to a turn, at least 1 (104 for a circle of radius 540).
    /// </summary>
    public static int SectorsOf(double rho, double span)
    {
        var turn = Math.Min(Math.Abs(span), 2 * Math.PI);
        return Math.Max(1, (int)Math.Ceiling(Math.Sqrt(Math.Abs(rho) * turn * turn / (8 * Tolerance))));
    }
}

/// <summary>
/// One polar segment of one color for <see cref="RenderList.DrawPolarSegments"/> (design §5.3 "らせんの segment", Issue #810
/// Decision 15): the (θ, ρ) of its ends cut to the panel's edges, θ in radians from 12 o'clock clockwise and ρ in physical
/// pixels, and the number of chords the shader cuts it into.
/// </summary>
internal readonly record struct PolarSegment(Vector2 Start, Vector2 End, int Chords);
