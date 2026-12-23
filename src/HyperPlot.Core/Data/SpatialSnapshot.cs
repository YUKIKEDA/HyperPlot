using System.Runtime.InteropServices;
using HyperPlot.Interaction;

namespace HyperPlot;

/// <summary>
/// What a <see cref="SpatialIndex"/> knows at one moment (design §3.4 "スナップショット"): nothing, the counts of levels
/// 0 to 8, or the counts, the table, and the copy. A snapshot is not written after the index publishes it, so a query
/// reads it without a lock, without allocating, and in a time that does not grow with the number of points.
/// </summary>
internal abstract unsafe class SpatialSnapshot : IndexSnapshot
{
    /// <summary>The deepest level whose counts a coarse snapshot holds.</summary>
    internal const int CoarseLevel = 8;

    /// <summary>The number of cells of levels 0 to <see cref="CoarseLevel"/>: (4^9 − 1) / 3.</summary>
    internal const int CoarseLength = 87_381;

    /// <summary>
    /// The most points of a resident cell that is not a leaf (design §5.5.2 "常駐のセルとページ"): a cell of the table with
    /// no more points whose parent has more.
    /// </summary>
    internal const int CellCapacity = 32_768;

    /// <summary>
    /// The most resident cells of a layer, over all its parts (design §5.5.2 "セルの表", row R3b2): a layer's table of cells
    /// is at most 131,072 × 24 B = 3,145,728 B a frame. An index of one part takes all of it.
    /// </summary>
    internal const int MaxResidentCells = 131_072;

    /// <summary>The units a resident cell's extent is cut into on each axis: a resident point's position is one of them.</summary>
    internal const double CellUnits = 4294967296.0;

    /// <summary>The deepest level of the grid: its cells are the grid cells of the quantization.</summary>
    internal const int DeepestLevel = 32;

    // How much nearer than the best point found a cell must be able to come to be taken, in pixels (design §6.3 "同じ距離").
    private const double NearestTolerance = 0.5;

    // A walk pops one cell and pushes its four children, so the stack grows by three a level: 1 + 3 × 32 cells.
    private const int StackLength = 1 + (3 * DeepestLevel);
    private const int CoarseStackLength = 1 + (3 * CoarseLevel);

    // The calls of ReadBlock on each thread: the tests count the frame's thread's (design §10 R3b2 row "読み出し").
    [ThreadStatic]
    private static int _readsOnThread;

    private readonly SpatialIndex _owner;
    private readonly SpatialAxis _xAxis;
    private readonly SpatialAxis _yAxis;
    private readonly long[]? _coarse;
    private readonly SpatialCopy? _copy;
    private readonly long _rowsRead;
    private readonly long _xVersion;
    private readonly long _yVersion;
    private readonly bool _disagreed;

    // Whether a query's rectangle is clipped to the range on each axis: on an axis whose range the index found itself
    // (design §3.4 "範囲で切る", row R3c, Issue #471 Decision 3).
    private readonly bool _clipsX;
    private readonly bool _clipsY;

    // The table, which this snapshot owns from the end of its constructor to Free. Every read goes through Rows.
    private SpatialRow* _rows;
    private int _rowCount;
    private DensityTiles? _tiles;
    private ResidentCell[] _cells = [];

    /// <summary>Initializes a new instance of the <see cref="SpatialSnapshot"/> class that holds nothing.</summary>
    /// <param name="owner">The index.</param>
    /// <param name="rowsRead">The number of rows the index reads, which <see cref="Count"/> answers as touching.</param>
    private protected SpatialSnapshot(SpatialIndex owner, long rowsRead)
        : base(owner.Pool)
    {
        _owner = owner;
        _rowsRead = rowsRead;
        _xVersion = owner.X.Version;
        _yVersion = owner.Y.Version;
        Stage = SpatialStage.None;
        XRange = ScaleRange.None;
        YRange = ScaleRange.None;
    }

    /// <summary>Initializes a new instance of the <see cref="SpatialSnapshot"/> class that holds the counts of levels 0 to 8.</summary>
    /// <param name="owner">The index.</param>
    /// <param name="contents">What the build counted.</param>
    private protected SpatialSnapshot(SpatialIndex owner, in Contents contents)
        : base(owner.Pool)
    {
        _owner = owner;
        _coarse = contents.Coarse;
        _xVersion = contents.XVersion;
        _yVersion = contents.YVersion;
        _disagreed = contents.Disagreed;
        _clipsX = owner.Input.XRange is null;
        _clipsY = owner.Input.YRange is null;
        _xAxis = new SpatialAxis(contents.XRange, DeepestLevel);
        _yAxis = new SpatialAxis(contents.YRange, DeepestLevel);
        Stage = SpatialStage.Coarse;
        XRange = contents.XRange;
        YRange = contents.YRange;
        PointCount = contents.PointCount;
        ExcludedCount = contents.ExcludedCount;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SpatialSnapshot"/> class that holds the counts, the table, and the copy.
    /// </summary>
    /// <param name="owner">The index.</param>
    /// <param name="contents">What the build counted.</param>
    /// <param name="builder">The builder of the table, after the writing ended. The snapshot takes the table from it.</param>
    /// <param name="copy">The copy, which the snapshot owns from here on, or <see langword="null"/> when the index reads no rows.</param>
    private protected SpatialSnapshot(SpatialIndex owner, in Contents contents, SpatialTableBuilder builder, SpatialCopy? copy)
        : this(owner, contents)
    {
        Stage = SpatialStage.Full;
        _copy = copy;

        // Taking the table is the last statement: when it throws, the builder still owns the rows and the build still
        // owns the copy, and each is freed once.
        _rows = builder.TakeTable(out _rowCount);
        try
        {
            _cells = MakeResidentCells(owner.Input.CellLimit ?? MaxResidentCells);
        }
        catch
        {
            // The rows are this snapshot's now, and nothing else will free them.
            _rowCount = 0;
            NativeMemory.AlignedFree(_rows);
            _rows = null;
            throw;
        }
    }

    /// <summary>Gets how far the build had come when the snapshot was made.</summary>
    public SpatialStage Stage { get; }

    /// <summary>
    /// Gets a value indicating whether the snapshot may differ from the columns (design §3.4 "暫定", invariant 4): it is
    /// not <see cref="SpatialStage.Full"/>, its build saw the columns change between two passes, or a column's version
    /// has moved since its build began. Each read compares the versions again.
    /// </summary>
    public bool IsProvisional => Stage != SpatialStage.Full || _disagreed || !MatchesColumns;

    /// <summary>
    /// Gets the number of points the snapshot holds: the points of the copy of a full snapshot, the points the first
    /// count saw of a coarse one, and 0 of a snapshot that holds nothing.
    /// </summary>
    public long PointCount { get; }

    /// <summary>Gets the number of rows that were skipped because a stored value of theirs is not finite.</summary>
    public long ExcludedCount { get; }

    /// <summary>Gets the range of x in the scale space. A snapshot that holds nothing has <see cref="ScaleRange.None"/>.</summary>
    public ScaleRange XRange { get; }

    /// <summary>Gets the range of y in the scale space. A snapshot that holds nothing has <see cref="ScaleRange.None"/>.</summary>
    public ScaleRange YRange { get; }

    /// <summary>
    /// Gets the number of points of each cell of level 8: 256 rows of 256 cells, the row of the least y first. A snapshot
    /// that holds nothing has no cells.
    /// </summary>
    public ReadOnlySpan<long> CoarseDensity => _coarse == null ? default : _coarse.AsSpan(LevelOffset(CoarseLevel));

    /// <summary>
    /// Gets the density tiles, or <see langword="null"/> while the build has not made them (design §3.4 "密度タイル").
    /// Only a full snapshot gets them, once, after every tile is made.
    /// </summary>
    public DensityTiles? Tiles => Volatile.Read(ref _tiles);

    /// <summary>
    /// Gets the resident cells in the order of their codes, which is the order of their points in the copy (design §5.5.2
    /// "常駐のセルとページ"): they do not overlap and cover every point. A snapshot that is not
    /// <see cref="SpatialStage.Full"/> has none.
    /// </summary>
    public ReadOnlySpan<ResidentCell> ResidentCells => _cells;

    /// <summary>Gets the number of times this thread called <see cref="ReadBlock"/>. Tests only: the frame's thread reads no copy (row R3b2).</summary>
    internal static int ReadsOnThisThread => _readsOnThread;

    /// <summary>Gets a value indicating whether the copy is a view of a temporary file.</summary>
    internal bool IsCopyMapped => _copy is { IsMapped: true };

    /// <summary>Gets the index that made the snapshot: its pool reads the snapshot's pages (design §5.5.2 "プール").</summary>
    internal SpatialIndex Index => _owner;

    /// <summary>Gets a value indicating whether the index found the range of x itself: no point of the copy lies outside it (design §3.4 "範囲で切る").</summary>
    internal bool FoundXRange => _clipsX;

    /// <summary>Gets a value indicating whether the index found the range of y itself: no point of the copy lies outside it.</summary>
    internal bool FoundYRange => _clipsY;

    /// <inheritdoc />
    internal override bool IsFull => Stage == SpatialStage.Full;

    /// <inheritdoc />
    internal override bool MatchesColumns => _xVersion == _owner.X.Version && _yVersion == _owner.Y.Version;

    /// <inheritdoc />
    private protected override bool OwnsMemory => _rows != null || _copy != null;

    /// <summary>Gets the first row the index reads: the row of the point whose original position is 0.</summary>
    private protected long FirstRow => _owner.Input.Rows.Start;

    /// <summary>Gets the rows of the table, the root first. A snapshot that is not <see cref="SpatialStage.Full"/> has none.</summary>
    /// <remarks>The block holds the rows from the constructor to the free, which empties the view first. The tests compare the bytes of two tables with it.</remarks>
    internal ReadOnlySpan<SpatialRow> Rows => new(_rows, _rowCount);

    /// <summary>
    /// Counts the points in a rectangle without reading the copy (design §3.4 "問い合わせ"). The points in the rectangle
    /// are no fewer than <see cref="SpatialCount.Inside"/> and no more than that plus <see cref="SpatialCount.Touching"/>.
    /// On an axis whose range the index found itself, the rectangle is first clipped to the range (design §3.4 "範囲で切る"):
    /// a rectangle that misses the range counts nothing.
    /// </summary>
    /// <param name="rect">The rectangle, as differences from the origins of <see cref="XRange"/> and <see cref="YRange"/>.</param>
    /// <param name="maxLevel">
    /// The deepest level to open, from 0 to 32. A coarse snapshot opens no level deeper than 8.
    /// </param>
    /// <returns>
    /// The counts. A snapshot that holds nothing answers 0 inside and every row the index reads touching.
    /// </returns>
    /// <exception cref="ArgumentException">An end of <paramref name="rect"/> is NaN, or a lower end is greater than its upper end.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxLevel"/> is less than 0 or greater than 32.</exception>
    public SpatialCount Count(in SpatialRect rect, int maxLevel)
    {
        CheckQuery(rect, maxLevel);
        if (Stage == SpatialStage.None)
        {
            return new SpatialCount(0, _rowsRead);
        }

        var clipped = rect;
        if (!ClipToRanges(ref clipped))
        {
            return default;
        }

        var grid = new GridRect(clipped, _xAxis, _yAxis);
        return Stage == SpatialStage.Full ? CountRows(grid, maxLevel) : CountCoarse(grid, Math.Min(maxLevel, CoarseLevel));
    }

    /// <summary>
    /// Writes the cells that hold a point and touch a rectangle and that are leaves or lie at a level, in the order of
    /// their codes (design §3.4 "問い合わせ"). On an axis whose range the index found itself, the rectangle is first clipped
    /// to the range (design §3.4 "範囲で切る"): a rectangle that misses the range touches no cell.
    /// </summary>
    /// <param name="rect">The rectangle, as differences from the origins of <see cref="XRange"/> and <see cref="YRange"/>.</param>
    /// <param name="maxLevel">The deepest level to open, from 0 to 32.</param>
    /// <param name="destination">Where the cells go. The cells that do not fit are not written.</param>
    /// <returns>
    /// The number of cells that match, which may be greater than the length of <paramref name="destination"/>. A snapshot
    /// that is not <see cref="SpatialStage.Full"/> answers 0.
    /// </returns>
    /// <exception cref="ArgumentException">An end of <paramref name="rect"/> is NaN, or a lower end is greater than its upper end.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxLevel"/> is less than 0 or greater than 32.</exception>
    public int GetCells(in SpatialRect rect, int maxLevel, Span<SpatialCell> destination)
    {
        CheckQuery(rect, maxLevel);
        var clipped = rect;
        if (Stage != SpatialStage.Full || !ClipToRanges(ref clipped))
        {
            return 0;
        }

        var grid = new GridRect(clipped, _xAxis, _yAxis);
        var rows = Rows;
        Span<int> stack = stackalloc int[StackLength];
        var top = 0;
        stack[top++] = 0;
        var count = 0;
        while (top > 0)
        {
            ref readonly var row = ref rows[stack[--top]];
            if (row.Count == 0 || grid.Cover(row.Code, row.Level) == Covering.None)
            {
                continue;
            }

            if (row.FirstChild >= 0 && row.Level < maxLevel)
            {
                // The children are pushed last first, so that they are popped in the order of their codes.
                for (var child = 3; child >= 0; child--)
                {
                    stack[top++] = row.FirstChild + child;
                }

                continue;
            }

            if (count < destination.Length)
            {
                destination[count] = new SpatialCell(row.Code, row.Level, row.First, row.Count, (SpatialCellKind)row.Kind);
            }

            count++;
        }

        return count;
    }

    /// <summary>Reads points of the copy and the rows they came from (design §3.4 "問い合わせ").</summary>
    /// <param name="first">The position in the copy of the first point to read.</param>
    /// <param name="x">Where the x values go, as differences from the origin of <see cref="XRange"/>.</param>
    /// <param name="y">Where the y values go, as differences from the origin of <see cref="YRange"/>.</param>
    /// <param name="rows">Where the row numbers in the columns go.</param>
    /// <exception cref="ArgumentException">The three spans are not of one length.</exception>
    /// <exception cref="InvalidOperationException">The snapshot is not <see cref="SpatialStage.Full"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The points to read are not all among the <see cref="PointCount"/> points.</exception>
    public void ReadPoints(long first, Span<double> x, Span<double> y, Span<long> rows)
    {
        if (x.Length != y.Length || x.Length != rows.Length)
        {
            ThrowHelper.ThrowSpatialSpansDiffer(x.Length, y.Length, rows.Length);
        }

        if (Stage != SpatialStage.Full)
        {
            ThrowHelper.ThrowSpatialSnapshotNotFull();
        }

        if (first < 0 || x.Length > PointCount - first)
        {
            ThrowHelper.ThrowSpatialPointsOutOfRange(first, x.Length, PointCount);
        }

        // A full snapshot with a point has a copy, so the copy is read only when there is something to read.
        if (x.Length > 0 && _copy != null)
        {
            ReadCore(_copy, first, x, y, rows);
        }
    }

    /// <summary>
    /// Reads the rows points of the copy came from, without their values (design §6.4 "行の集合", row R3c): the rows of a
    /// cell that lies inside a selection whole.
    /// </summary>
    /// <param name="first">The position in the copy of the first point to read.</param>
    /// <param name="rows">Where the row numbers in the columns go.</param>
    /// <exception cref="InvalidOperationException">The snapshot is not <see cref="SpatialStage.Full"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The points to read are not all among the <see cref="PointCount"/> points.</exception>
    internal void ReadRows(long first, Span<long> rows)
    {
        if (Stage != SpatialStage.Full)
        {
            ThrowHelper.ThrowSpatialSnapshotNotFull();
        }

        if (first < 0 || rows.Length > PointCount - first)
        {
            ThrowHelper.ThrowSpatialPointsOutOfRange(first, rows.Length, PointCount);
        }

        if (rows.Length > 0 && _copy != null)
        {
            ReadRowsCore(_copy, first, rows);
        }
    }

    /// <summary>Reads the rows points of the copy came from: the last region, each an offset from the first row the index reads, 4 or 8 bytes wide.</summary>
    /// <param name="copy">The copy.</param>
    /// <param name="first">The position of the first point: the points to read are in the copy.</param>
    /// <param name="rows">Where the row numbers go.</param>
    private protected void ReadRowsCore(SpatialCopy copy, long first, Span<long> rows)
    {
        var region = copy.RegionCount - 1;
        var firstRow = FirstRow;
        if (copy.Width(region) == sizeof(uint))
        {
            var positions = copy.GetRegion<uint>(region).Read(first, rows.Length);
            for (var i = 0; i < positions.Length; i++)
            {
                rows[i] = firstRow + positions[i];
            }
        }
        else
        {
            var positions = copy.GetRegion<long>(region).Read(first, rows.Length);
            for (var i = 0; i < positions.Length; i++)
            {
                rows[i] = firstRow + positions[i];
            }
        }
    }

    /// <summary>
    /// Reads points of the copy as the GPU holds them (design §5.5.2 "常駐のセルとページ"): each point's position in its
    /// resident cell, in units of 2^-32 of the cell's extent on each axis, and the cell's number. Neither allocates nor
    /// grows with the number of points of the index.
    /// </summary>
    /// <param name="first">The position in the copy of the first point to read.</param>
    /// <param name="points">Where the points go.</param>
    /// <exception cref="InvalidOperationException">The snapshot is not <see cref="SpatialStage.Full"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The points to read are not all among the <see cref="PointCount"/> points.</exception>
    public void ReadBlock(long first, Span<ResidentPoint> points)
    {
        _readsOnThread++;
        if (Stage != SpatialStage.Full)
        {
            ThrowHelper.ThrowSpatialSnapshotNotFull();
        }

        if (first < 0 || points.Length > PointCount - first)
        {
            ThrowHelper.ThrowSpatialPointsOutOfRange(first, points.Length, PointCount);
        }

        if (points.IsEmpty || _copy == null)
        {
            return;
        }

        var cells = ResidentCells;
        const int Chunk = 256;
        Span<double> xs = stackalloc double[Chunk];
        Span<double> ys = stackalloc double[Chunk];
        var cell = ResidentCellAt(first);
        for (var done = 0; done < points.Length; done += Chunk)
        {
            var count = Math.Min(Chunk, points.Length - done);
            ReadValues(_copy, first + done, xs[..count], ys[..count]);
            for (var i = 0; i < count; i++)
            {
                var position = first + done + i;
                while (position >= cells[cell].First + cells[cell].Count)
                {
                    cell++;
                }

                ref readonly var c = ref cells[cell];
                points[done + i] = new ResidentPoint(UnitOf(xs[i] - c.CornerX, c.ExtentX), UnitOf(ys[i] - c.CornerY, c.ExtentY), (uint)cell);
            }
        }
    }

    /// <summary>
    /// Finds the point drawn nearest a cursor within a reach, to half a pixel (design §6.3 "探し方", row R3c, Issue #471
    /// Decisions 1, 19, 20, and 21). The cells are taken best first, in the order of the distance in pixels from the cursor
    /// to the box their points are drawn in; a cell no nearer than the best point found less half a pixel is not taken. A
    /// cell whose box is at most half a pixel across (along x alone in <see cref="HitMode.X"/>) answers by its first point,
    /// and a leaf reads at most its first points, as many as the index's leaf capacity and the scratch hold. Only the row of
    /// the point that wins is read. Allocates nothing. At the reach's edge the tolerance is the same half pixel: a cell
    /// answered by its first point may answer, or not, when its points lie within half a pixel of the reach.
    /// </summary>
    /// <remarks>
    /// The answer is a point within half a pixel of the nearest distance, decided by the snapshot and the cursor alone: the
    /// same snapshot and cursor give the same point, which need not be the one of the least row (Issue #471 Decision 21).
    /// Distances are measured where <paramref name="screen"/> draws the points: on a unit of their resident cell, which may
    /// be a pixel or more from their value past the limit of design §5.5.2.
    /// <para>
    /// Only a point drawn inside the panel answers, its edges included (design §6.3 "散布の点が答える範囲", Issue #569): a
    /// cell whose box misses the panel is not taken, and a point read whose drawn pixel lies outside it is passed over. A
    /// cell answers by its first point only when its box lies inside the panel, so that the point stands for points that
    /// may answer. On an axis that clamps, the screen holds every pixel inside the view, so every cell meets the panel there.
    /// </para>
    /// </remarks>
    /// <typeparam name="TScreen">Where the frame draws the points.</typeparam>
    /// <param name="screen">Where the frame draws the points, in the pixels of the cursor.</param>
    /// <param name="panel">The panel's rectangle in the same pixels, along and across.</param>
    /// <param name="along">The cursor's pixel along x.</param>
    /// <param name="across">The cursor's pixel across, along y.</param>
    /// <param name="radius">The radius in pixels: a point answers only when it is drawn nearer than this, plus the marker's radius in XY.</param>
    /// <param name="markerRadius">The largest radius of a point's marker in pixels, added to the reach in <see cref="HitMode.XY"/>.</param>
    /// <param name="mode">How the distance is measured: in both directions, or along x alone.</param>
    /// <param name="scratch">The buffers of the query.</param>
    /// <param name="drawn">
    /// The points the layer draws (design §6.3 "間引いている `Points` の層"): a point it does not draw answers nothing, a cell
    /// at most half a pixel across answers by its first point drawn, and a leaf past what is read answers by the first point
    /// drawn after what was read when none read is drawn. The default draws every point.
    /// </param>
    /// <returns>The point and what was read. A snapshot that is not <see cref="SpatialStage.Full"/>, or holds no point, finds nothing.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="radius"/> or <paramref name="markerRadius"/> is negative or NaN.</exception>
    public SpatialNearest Nearest<TScreen>(
        ref TScreen screen,
        in PixelBox panel,
        double along,
        double across,
        double radius,
        double markerRadius,
        HitMode mode,
        SpatialNearestScratch scratch,
        in DrawnPoints drawn = default
    )
        where TScreen : struct, ISpatialScreen
    {
        if (!(radius >= 0))
        {
            ThrowHelper.ThrowNearestRadiusOutOfRange(nameof(radius), radius);
        }

        if (!(markerRadius >= 0))
        {
            ThrowHelper.ThrowNearestRadiusOutOfRange(nameof(markerRadius), markerRadius);
        }

        var rows = Rows;
        if (Stage != SpatialStage.Full || _copy is not { } copy || rows.IsEmpty || rows[0].Count == 0)
        {
            return default;
        }

        // The markers' own radii shorten the reach of the greatest (row R3d2): along one axis no radius counts.
        var sized = drawn.Sized && mode == HitMode.XY;
        var search = new NearestSearch(along, across, mode == HitMode.X, mode == HitMode.XY ? radius + markerRadius : radius, panel);
        var (keys, cells, xs, ys) = (scratch.Keys, scratch.Cells, scratch.Xs, scratch.Ys);
        var size = 0;
        var overflowed = false;
        var visited = 0;
        long read = 0;

        var rootKey = BoxDistance(ref screen, rows[0], search, out _, out _);
        if (rootKey < search.Limit)
        {
            Push(keys, cells, ref size, rootKey, 0);
        }

        while (size > 0 && keys[0] < search.Limit)
        {
            var index = Pop(keys, cells, ref size);
            ref readonly var row = ref rows[index];
            visited++;
            _ = BoxDistance(ref screen, row, search, out var boxAcross, out var inside);
            if (boxAcross <= NearestTolerance && inside)
            {
                // Every point of the cell is drawn within half a pixel of its first point drawn, which answers for them; of
                // points with a size each, the first whose marker reaches the cursor.
                read += AnswerFirst(ref screen, ref search, copy, row.First, row.First + row.Count, sized, drawn, xs, ys);
                continue;
            }

            if (row.FirstChild >= 0)
            {
                for (var c = 0; c < 4; c++)
                {
                    var childIndex = row.FirstChild + c;
                    ref readonly var child = ref rows[childIndex];
                    if (child.Count == 0)
                    {
                        continue;
                    }

                    var key = BoxDistance(ref screen, child, search, out _, out _);
                    if (key >= search.Limit)
                    {
                        continue;
                    }

                    if (size == keys.Length)
                    {
                        // The queue is full: the cell is left out, and the answer is provisional (Issue #471 Decision 20).
                        overflowed = true;
                        continue;
                    }

                    Push(keys, cells, ref size, key, childIndex);
                }

                continue;
            }

            // A leaf: its first points, as design §3.4 "点の多い葉" reads a coincident or a capped leaf. A leaf lies in one
            // resident cell, whose record places all its points.
            var count = (int)Math.Min(row.Count, Math.Min(scratch.LeafCapacity, _owner.LeafCapacity));
            var resident = ResidentCells[ResidentCellAt(row.First)];
            screen.Enter(resident);
            ReadValues(copy, row.First, xs.AsSpan(0, count), ys.AsSpan(0, count));
            read += count;
            var considered = false;
            for (var i = 0; i < count; i++)
            {
                if (!drawn.Thins || drawn.Draws(row.First + i))
                {
                    search.Consider(ref screen, resident, xs[i], ys[i], row.First + i, sized ? drawn.Shortfall(row.First + i) : 0);
                    considered = true;
                }
            }

            // A leaf of more points than are read, none of them drawn: the first drawn after them answers for the rest.
            if (!considered && count < row.Count)
            {
                read += AnswerFirst(ref screen, ref search, copy, row.First + count, row.First + row.Count, sized, drawn, xs, ys);
            }
        }

        if (search.Position < 0)
        {
            return new SpatialNearest(false, -1, -1, 0, 0, 0, 0, 0, overflowed, visited, read);
        }

        // Only the winner's row is read (Issue #471 Decision 21).
        Span<double> oneX = stackalloc double[1];
        Span<double> oneY = stackalloc double[1];
        Span<long> oneRow = stackalloc long[1];
        ReadCore(copy, search.Position, oneX, oneY, oneRow);
        return new SpatialNearest(
            true,
            oneRow[0],
            search.Position,
            search.X,
            search.Y,
            search.Along,
            search.Across,
            search.Best,
            overflowed,
            visited,
            read
        );
    }

    // Takes the first drawn point from a position up to an end into the search, and returns how many points it read. Points with
    // a size each are taken until one's marker reaches the cursor: the sizes alone are read of those that are too small to from
    // the place of the last point read, which stands for the others' as the cell's first point does.
    private int AnswerFirst<TScreen>(
        ref TScreen screen,
        ref NearestSearch search,
        SpatialCopy copy,
        long from,
        long end,
        bool sized,
        in DrawnPoints drawn,
        double[] xs,
        double[] ys
    )
        where TScreen : struct, ISpatialScreen
    {
        var (read, most) = (0, double.PositiveInfinity);
        while (from < end)
        {
            from = drawn.Thins ? drawn.First(from, end, most) : from;
            if (from < 0)
            {
                break;
            }

            var shortfall = sized ? drawn.Shortfall(from) : 0;
            var room = Answer(ref screen, ref search, copy, from, shortfall, xs, ys);
            read++;
            if (!sized || shortfall < room)
            {
                break;
            }

            (from, most) = (from + 1, room);
        }

        return read;
    }

    // Takes one point of the copy into the search, placed from its resident cell's record. Returns the greatest shortfall of the
    // radius that a point there reaches the cursor with.
    private double Answer<TScreen>(
        ref TScreen screen,
        ref NearestSearch search,
        SpatialCopy copy,
        long position,
        double shortfall,
        double[] xs,
        double[] ys
    )
        where TScreen : struct, ISpatialScreen
    {
        var cell = ResidentCells[ResidentCellAt(position)];
        screen.Enter(cell);
        ReadValues(copy, position, xs.AsSpan(0, 1), ys.AsSpan(0, 1));
        return search.Consider(ref screen, cell, xs[0], ys[0], position, shortfall);
    }

    /// <summary>Gives the snapshot its density tiles, which it owns from here on. The build calls it once, while it borrows the snapshot.</summary>
    /// <param name="tiles">The tiles.</param>
    internal void AttachTiles(DensityTiles tiles) => Volatile.Write(ref _tiles, tiles);

    /// <summary>
    /// Returns a cell's corner and extent as differences from the ranges' origins (design §3.4): the cell of a code at a
    /// level, as the resident cells and the density's pieces place it (row R3b1).
    /// </summary>
    /// <param name="code">The cell's code at its level.</param>
    /// <param name="level">The level, from 0 to 32.</param>
    internal (double CornerX, double CornerY, double ExtentX, double ExtentY) CellBox(ulong code, int level)
    {
        var shift = DeepestLevel - level;
        return (
            _xAxis.DifferenceOf((ulong)SpatialCode.Axis2(code, 0) << shift),
            _yAxis.DifferenceOf((ulong)SpatialCode.Axis2(code, 1) << shift),
            _xAxis.ExtentAt(level),
            _yAxis.ExtentAt(level)
        );
    }

    /// <summary>
    /// Returns the grid cells of a point given as differences from the ranges' origins (design §3.4 "量子化"): the cells
    /// of level 32 that the index put such a point in. A density's bin under a cursor is taken from them (row R3c).
    /// </summary>
    /// <param name="x">The x, as a difference from the origin of <see cref="XRange"/>: not NaN.</param>
    /// <param name="y">The y, as a difference from the origin of <see cref="YRange"/>: not NaN.</param>
    internal (uint X, uint Y) GridAt(double x, double y) => (_xAxis.CellOfDifference(x), _yAxis.CellOfDifference(y));

    /// <summary>Makes the codes of points of the copy again from their stored values (design §3.4 "ビンの値").</summary>
    /// <param name="first">The position of the first point: the points to read are in the copy.</param>
    /// <param name="codes">Where the codes go: one for each point to read.</param>
    internal void ReadCodes(long first, Span<ulong> codes) => EncodeCore(_copy!, first, in _xAxis, in _yAxis, codes);

    /// <summary>Returns where a level's counts begin in the counts of levels 0 to 8: (4^level − 1) / 3.</summary>
    /// <param name="level">The level, from 0 to <see cref="CoarseLevel"/>.</param>
    /// <returns>The index of the level's first cell.</returns>
    internal static int LevelOffset(int level) => ((1 << (2 * level)) - 1) / 3;

    /// <summary>Frees the table, the copy, and the density tiles.</summary>
    private protected override void FreeCore()
    {
        _rowCount = 0;
        NativeMemory.AlignedFree(_rows);
        _rows = null;
        _copy?.Dispose();
        _tiles?.Dispose();
    }

    /// <summary>Reads points of the copy as the stored types.</summary>
    /// <param name="copy">The copy.</param>
    /// <param name="first">The position of the first point: the points to read are in the copy.</param>
    /// <param name="x">Where the x values go.</param>
    /// <param name="y">Where the y values go: as long as <paramref name="x"/>.</param>
    /// <param name="rows">Where the row numbers go: as long as <paramref name="x"/>.</param>
    private protected abstract void ReadCore(SpatialCopy copy, long first, Span<double> x, Span<double> y, Span<long> rows);

    /// <summary>Reads the x and y of points of the copy as differences from the ranges' origins.</summary>
    /// <param name="copy">The copy.</param>
    /// <param name="first">The position of the first point: the points to read are in the copy.</param>
    /// <param name="x">Where the x values go.</param>
    /// <param name="y">Where the y values go: as long as <paramref name="x"/>.</param>
    private protected abstract void ReadValues(SpatialCopy copy, long first, Span<double> x, Span<double> y);

    /// <summary>Makes the codes of points of the copy from their values of the stored types.</summary>
    /// <param name="copy">The copy.</param>
    /// <param name="first">The position of the first point: the points to read are in the copy.</param>
    /// <param name="xAxis">The quantization of x.</param>
    /// <param name="yAxis">The quantization of y.</param>
    /// <param name="codes">Where the codes go: one for each point to read.</param>
    private protected abstract void EncodeCore(SpatialCopy copy, long first, in SpatialAxis xAxis, in SpatialAxis yAxis, Span<ulong> codes);

    private static void CheckQuery(in SpatialRect rect, int maxLevel)
    {
        // The negated comparisons are true for NaN.
        if (!(rect.XMin <= rect.XMax) || !(rect.YMin <= rect.YMax))
        {
            ThrowHelper.ThrowSpatialRectInvalid();
        }

        if ((uint)maxLevel > DeepestLevel)
        {
            ThrowHelper.ThrowSpatialLevelOutOfRange(maxLevel);
        }
    }

    /// <summary>Returns the resident cell that holds a point of the copy: the last cell that begins at or before it.</summary>
    /// <param name="position">The point's position in the copy: one of the snapshot's points.</param>
    private int ResidentCellAt(long position)
    {
        var cells = ResidentCells;
        var (low, high) = (0, cells.Length - 1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (cells[middle].First <= position)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return low;
    }

    // The position in a cell: the difference from its corner over its extent, in 2^32 units, kept in the cell. A point at
    // the upper edge, or one a rounding put outside, takes the nearest unit. An extent of 0 gives NaN, which is 0.
    private static uint UnitOf(double difference, double extent)
    {
        var unit = Math.Floor(difference / extent * CellUnits);
        return unit >= CellUnits - 1 ? uint.MaxValue
            : unit > 0 ? (uint)unit
            : 0;
    }

    private static void Push(double[] keys, int[] cells, ref int size, double key, int cell)
    {
        var i = size++;
        while (i > 0)
        {
            var parent = (i - 1) >> 1;
            if (keys[parent] <= key)
            {
                break;
            }

            keys[i] = keys[parent];
            cells[i] = cells[parent];
            i = parent;
        }

        keys[i] = key;
        cells[i] = cell;
    }

    private static int Pop(double[] keys, int[] cells, ref int size)
    {
        var top = cells[0];
        var last = --size;
        if (last == 0)
        {
            return top;
        }

        var key = keys[last];
        var cell = cells[last];
        var i = 0;
        while (true)
        {
            var child = (2 * i) + 1;
            if (child >= last)
            {
                break;
            }

            if (child + 1 < last && keys[child + 1] < keys[child])
            {
                child++;
            }

            if (keys[child] >= key)
            {
                break;
            }

            keys[i] = keys[child];
            cells[i] = cells[child];
            i = child;
        }

        keys[i] = key;
        cells[i] = cell;
        return top;
    }

    /// <summary>
    /// Returns the distance in pixels from the cursor to the box a cell's points are drawn in, and the box's diagonal (its
    /// width alone along x). A point is drawn on a unit of its resident cell at or below its value, by less than a unit,
    /// so the box reaches a unit below the cell on each axis: the unit of the resident cell that holds the cell, or the
    /// cell's own when the cell holds resident cells, which are no wider. A box that misses the panel is at an infinite
    /// distance (Issue #569): no point of it is drawn inside.
    /// </summary>
    private double BoxDistance<TScreen>(ref TScreen screen, in SpatialRow row, in NearestSearch search, out double across, out bool inside)
        where TScreen : struct, ISpatialScreen
    {
        var shift = DeepestLevel - row.Level;
        var x0 = _xAxis.DifferenceOf((ulong)SpatialCode.Axis2(row.Code, 0) << shift);
        var y0 = _yAxis.DifferenceOf((ulong)SpatialCode.Axis2(row.Code, 1) << shift);
        var (extentX, extentY) = (_xAxis.ExtentAt(row.Level), _yAxis.ExtentAt(row.Level));
        var resident = ResidentCells[ResidentCellAt(row.First)];
        var (unitX, unitY) =
            resident.First + resident.Count >= row.First + row.Count
                ? (resident.ExtentX / CellUnits, resident.ExtentY / CellUnits)
                : (extentX / CellUnits, extentY / CellUnits);
        var (a0, a1) = (screen.Along(x0 - unitX), screen.Along(x0 + extentX));
        var (c0, c1) = (screen.Across(y0 - unitY), screen.Across(y0 + extentY));
        return search.BoxDistance(Math.Min(a0, a1), Math.Max(a0, a1), Math.Min(c0, c1), Math.Max(c0, c1), out across, out inside);
    }

    /// <summary>
    /// Clips a rectangle to the range of each axis whose range the index found itself (design §3.4 "範囲で切る"): no
    /// finite point lies outside such a range, so the points counted stay the same. On an axis whose range was passed,
    /// the points outside it lie in the end grid cells, and the rectangle stays as it is.
    /// </summary>
    /// <param name="rect">The rectangle, clipped in place.</param>
    /// <returns><see langword="false"/> when the rectangle misses a clipped range: it then holds no point.</returns>
    private bool ClipToRanges(ref SpatialRect rect)
    {
        var (xMin, xMax, yMin, yMax) = (rect.XMin, rect.XMax, rect.YMin, rect.YMax);
        if (_clipsX)
        {
            var (lower, upper) = (XRange.Lower, XRange.Upper);
            if (xMax < lower || xMin > upper)
            {
                return false;
            }

            (xMin, xMax) = (Math.Max(xMin, lower), Math.Min(xMax, upper));
        }

        if (_clipsY)
        {
            var (lower, upper) = (YRange.Lower, YRange.Upper);
            if (yMax < lower || yMin > upper)
            {
                return false;
            }

            (yMin, yMax) = (Math.Max(yMin, lower), Math.Min(yMax, upper));
        }

        rect = new SpatialRect(xMin, xMax, yMin, yMax);
        return true;
    }

    // Walks the table from the root and stops at each cell with at most CellCapacity points, or at a leaf with more: the
    // cells come in the order of their codes, as GetCells gives them. More cells than the limit stop at an upper level
    // (design §5.5.2 "セルの表"): the deepest level at which the cells, every deeper one taken at its ancestor of that
    // level, are no more than the limit. The root alone is one cell, so a limit below 1 still gives it.
    private ResidentCell[] MakeResidentCells(int limit)
    {
        var rows = Rows;
        if (rows.IsEmpty)
        {
            return [];
        }

        var cut = CutLevel(rows, limit);
        var cells = new List<ResidentCell>();
        Span<int> stack = stackalloc int[StackLength];
        var top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            ref readonly var row = ref rows[stack[--top]];
            if (row.Count == 0)
            {
                continue;
            }

            if (row.Count > CellCapacity && row.FirstChild >= 0 && row.Level < cut)
            {
                for (var child = 3; child >= 0; child--)
                {
                    stack[top++] = row.FirstChild + child;
                }

                continue;
            }

            var shift = DeepestLevel - row.Level;
            cells.Add(
                new ResidentCell(
                    row.First,
                    row.Count,
                    _xAxis.DifferenceOf((ulong)SpatialCode.Axis2(row.Code, 0) << shift),
                    _yAxis.DifferenceOf((ulong)SpatialCode.Axis2(row.Code, 1) << shift),
                    _xAxis.ExtentAt(row.Level),
                    _yAxis.ExtentAt(row.Level)
                )
            );
        }

        return [.. cells];
    }

    // The level the resident cells stop at, at the deepest: 32 when the cells are within the limit. With the cells taken at
    // their ancestors of a level L, they are the cells that end at L or above and the rows of L that would split, a number
    // that does not fall as L grows: a row that splits has a child with points.
    private static int CutLevel(ReadOnlySpan<SpatialRow> rows, int limit)
    {
        Span<long> ends = stackalloc long[DeepestLevel + 1];
        Span<long> splits = stackalloc long[DeepestLevel + 1];
        Span<int> stack = stackalloc int[StackLength];
        var top = 0;
        stack[top++] = 0;
        long total = 0;
        while (top > 0)
        {
            ref readonly var row = ref rows[stack[--top]];
            if (row.Count == 0)
            {
                continue;
            }

            if (row.Count > CellCapacity && row.FirstChild >= 0)
            {
                splits[row.Level]++;
                for (var child = 3; child >= 0; child--)
                {
                    stack[top++] = row.FirstChild + child;
                }

                continue;
            }

            ends[row.Level]++;
            total++;
        }

        if (total <= limit)
        {
            return DeepestLevel;
        }

        var (cut, above) = (0, 0L);
        for (var level = 0; level <= DeepestLevel; level++)
        {
            above += ends[level];
            if (above + splits[level] > limit)
            {
                break;
            }

            cut = level;
        }

        return cut;
    }

    private SpatialCount CountRows(in GridRect grid, int maxLevel)
    {
        var rows = Rows;
        Span<int> stack = stackalloc int[StackLength];
        var top = 0;
        stack[top++] = 0;
        long inside = 0;
        long touching = 0;
        while (top > 0)
        {
            ref readonly var row = ref rows[stack[--top]];
            if (row.Count == 0)
            {
                continue;
            }

            var covering = grid.Cover(row.Code, row.Level);
            if (covering == Covering.Whole)
            {
                inside += row.Count;
            }
            else if (covering == Covering.Part)
            {
                if (row.FirstChild < 0 || row.Level >= maxLevel)
                {
                    touching += row.Count;
                }
                else
                {
                    for (var child = 0; child < 4; child++)
                    {
                        stack[top++] = row.FirstChild + child;
                    }
                }
            }
        }

        return new SpatialCount(inside, touching);
    }

    private SpatialCount CountCoarse(in GridRect grid, int maxLevel)
    {
        ReadOnlySpan<long> counts = _coarse;
        Span<ulong> stack = stackalloc ulong[CoarseStackLength];
        Span<byte> levels = stackalloc byte[CoarseStackLength];
        var top = 0;
        stack[top] = 0;
        levels[top++] = 0;
        long inside = 0;
        long touching = 0;
        while (top > 0)
        {
            var code = stack[--top];
            int level = levels[top];
            var x = SpatialCode.Axis2(code, 0);
            var y = SpatialCode.Axis2(code, 1);
            var count = counts[LevelOffset(level) + (int)((y << level) + x)];
            if (count == 0)
            {
                continue;
            }

            var covering = grid.Cover(code, level);
            if (covering == Covering.Whole)
            {
                inside += count;
            }
            else if (covering == Covering.Part)
            {
                if (level >= maxLevel)
                {
                    touching += count;
                }
                else
                {
                    for (var child = 0UL; child < 4; child++)
                    {
                        stack[top] = (code << 2) | child;
                        levels[top++] = (byte)(level + 1);
                    }
                }
            }
        }

        return new SpatialCount(inside, touching);
    }

    /// <summary>What a build hands to the snapshots it makes.</summary>
    /// <param name="XRange">The range of x.</param>
    /// <param name="YRange">The range of y.</param>
    /// <param name="Coarse">The counts of levels 0 to 8, level after level, each level row-major. The snapshots of one build share them.</param>
    /// <param name="PointCount">The number of points.</param>
    /// <param name="ExcludedCount">The number of rows skipped.</param>
    /// <param name="XVersion">The version of the x column when the build began.</param>
    /// <param name="YVersion">The version of the y column when the build began.</param>
    /// <param name="Disagreed">Whether the copy and the counts did not agree.</param>
    internal readonly record struct Contents(
        ScaleRange XRange,
        ScaleRange YRange,
        long[] Coarse,
        long PointCount,
        long ExcludedCount,
        long XVersion,
        long YVersion,
        bool Disagreed
    );

    private enum Covering
    {
        None,
        Part,
        Whole,
    }

    /// <summary>
    /// The state of one query of <see cref="Nearest{TScreen}"/>: the cursor, the best point drawn so far, and the limit
    /// under which a cell is still taken, half a pixel below the best (design §6.3 "同じ距離"). In
    /// <see cref="HitMode.X"/> a distance is along x alone. Only what is drawn inside the panel answers (Issue #569).
    /// </summary>
    private struct NearestSearch
    {
        private readonly double _along;
        private readonly double _across;
        private readonly bool _alongOnly;
        private readonly PixelBox _panel;
        private readonly double _reach;

        public NearestSearch(double along, double across, bool alongOnly, double reach, in PixelBox panel)
        {
            (_along, _across, _alongOnly, _panel) = (along, across, alongOnly, panel);
            (Best, Limit, Position, _reach) = (reach, reach, -1, reach);
        }

        /// <summary>Gets the distance of the best point, or the reach before one is found.</summary>
        public double Best { get; private set; }

        /// <summary>Gets the distance under which a cell is taken.</summary>
        public double Limit { get; private set; }

        /// <summary>Gets the position in the copy of the best point, or −1.</summary>
        public long Position { get; private set; }

        public double X { get; private set; }

        public double Y { get; private set; }

        public double Along { get; private set; }

        public double Across { get; private set; }

        public readonly double DistanceTo(double along, double across)
        {
            var da = along - _along;
            if (_alongOnly)
            {
                return Math.Abs(da);
            }

            var dc = across - _across;
            return Math.Sqrt((da * da) + (dc * dc));
        }

        public readonly double BoxDistance(double alongLow, double alongHigh, double acrossLow, double acrossHigh, out double across, out bool inside)
        {
            // A box that misses the panel on either axis holds no point drawn inside it; one inside it on both holds only such points.
            inside = _panel.Holds(alongLow, alongHigh, acrossLow, acrossHigh);
            if (!_panel.Meets(alongLow, alongHigh, acrossLow, acrossHigh))
            {
                across = 0;
                return double.PositiveInfinity;
            }

            var da =
                _along < alongLow ? alongLow - _along
                : _along > alongHigh ? _along - alongHigh
                : 0;
            if (_alongOnly)
            {
                across = alongHigh - alongLow;
                return da;
            }

            var dc =
                _across < acrossLow ? acrossLow - _across
                : _across > acrossHigh ? _across - acrossHigh
                : 0;
            var (width, height) = (alongHigh - alongLow, acrossHigh - acrossLow);
            across = Math.Sqrt((width * width) + (height * height));
            return Math.Sqrt((da * da) + (dc * dc));
        }

        /// <summary>
        /// Takes a point of a resident cell the screen has entered: kept when it is drawn inside the panel, its edges included,
        /// and nearer than the best and than the reach less a shortfall. Returns the reach less its distance, or a negative
        /// number outside the panel.
        /// </summary>
        public double Consider<TScreen>(ref TScreen screen, in ResidentCell cell, double x, double y, long position, double shortfall)
            where TScreen : struct, ISpatialScreen
        {
            var (along, across) = screen.Place(UnitOf(x - cell.CornerX, cell.ExtentX), UnitOf(y - cell.CornerY, cell.ExtentY));
            if (!_panel.Holds(along, across))
            {
                return -1;
            }

            var distance = DistanceTo(along, across);
            if (distance < Best && (shortfall <= 0 || distance < _reach - shortfall))
            {
                (Best, Position, X, Y, Along, Across) = (distance, position, x, y, along, across);
                Limit = distance - NearestTolerance;
            }

            return _reach - distance;
        }
    }

    // A rectangle of the grid, both ends in it. The quantization is non-decreasing, so the grid cells of the rectangle's
    // ends bound the grid cells of every value in it.
    private readonly struct GridRect
    {
        private readonly ulong _xMin;
        private readonly ulong _xMax;
        private readonly ulong _yMin;
        private readonly ulong _yMax;

        public GridRect(in SpatialRect rect, in SpatialAxis xAxis, in SpatialAxis yAxis)
        {
            _xMin = xAxis.CellOfDifference(rect.XMin);
            _xMax = xAxis.CellOfDifference(rect.XMax);
            _yMin = yAxis.CellOfDifference(rect.YMin);
            _yMax = yAxis.CellOfDifference(rect.YMax);
        }

        public Covering Cover(ulong code, int level)
        {
            // A cell of a level is 2^(32 − level) grid cells wide. The shift is at most 32, so it stays inside a ulong.
            var shift = DeepestLevel - level;
            var x0 = (ulong)SpatialCode.Axis2(code, 0) << shift;
            var y0 = (ulong)SpatialCode.Axis2(code, 1) << shift;
            var last = (1UL << shift) - 1;
            var x1 = x0 + last;
            var y1 = y0 + last;
            if (x1 < _xMin || x0 > _xMax || y1 < _yMin || y0 > _yMax)
            {
                return Covering.None;
            }

            return x0 >= _xMin && x1 <= _xMax && y0 >= _yMin && y1 <= _yMax ? Covering.Whole : Covering.Part;
        }
    }
}
