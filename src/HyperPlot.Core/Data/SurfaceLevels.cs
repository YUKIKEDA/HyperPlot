using System.Numerics;

namespace HyperPlot;

/// <summary>
/// The levels of a surface z = f(x, y) over a grid (design §13.5, row K4). Level 0 is the column itself and is not copied;
/// level ℓ keeps every 2^ℓ-th vertex and the last one of each axis, in native memory in the column's own type. For each tile
/// of each level it holds the bounds of z and the greatest deviation from the original grid. The workers build it, and a
/// change of the column's chunks rewrites the rows and the tiles they reach only.
/// </summary>
internal abstract class SurfaceLevels : RowLevels
{
    /// <summary>The rows of the grid that one worker's job copies.</summary>
    private const int Band = 64;

    private readonly long[][] _stamps;

    // What each row of blocks of 64 × 64 original cells adds to the tiles of each level: a change of some rows measures
    // their blocks again and keeps the others.
    private readonly SurfaceNode[] _parts;
    private readonly int[] _firstPart;
    private readonly int _blockRows;
    private SurfaceSpace? _partsSpace;
    private SurfaceNodes? _written;
    private SurfaceHeights? _heights;
    private long _nextStamp = 1;

    /// <summary>Initializes a new instance of the <see cref="SurfaceLevels"/> class.</summary>
    /// <param name="heights">The heights, row by row.</param>
    /// <param name="columns">The vertices of a row.</param>
    private protected SurfaceLevels(Column heights, int columns)
        : base(heights, columns)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 2);
        var (rows, rest) = Math.DivRem(heights.Length, columns);
        if (rest != 0)
        {
            throw new ArgumentException($"{heights.Length} heights do not fill rows of {columns}.", nameof(heights));
        }

        Layout = new SurfaceLayout(columns, checked((int)rows));
        _blockRows = Layout.TileRows(0);
        _firstPart = new int[Layout.LevelCount + 1];
        _stamps = new long[Layout.LevelCount][];
        for (var level = 0; level < Layout.LevelCount; level++)
        {
            _firstPart[level + 1] = checked(_firstPart[level] + (Layout.TileColumns(level) * _blockRows));
            _stamps[level] = new long[Layout.TileRows(level)];
        }

        _parts = new SurfaceNode[_firstPart[Layout.LevelCount]];
    }

    /// <summary>Gets the sizes of the levels and of their tiles.</summary>
    public SurfaceLayout Layout { get; }

    /// <summary>Gets the tiles of the last update that ended, with the scale space they were measured in; null before the first.</summary>
    public SurfaceNodes? Nodes { get; private set; }

    /// <summary>Gets the number of blocks the last update measured. Tests only.</summary>
    public int BlockRowsMeasured { get; private set; }

    /// <summary>Gets the bytes of the levels above level 0 and of what the tiles know.</summary>
    public long Bytes => LevelBytes + ((long)(_parts.Length + Layout.NodeCount) * System.Runtime.CompilerServices.Unsafe.SizeOf<SurfaceNode>());

    /// <summary>Gets the bytes of the levels above level 0.</summary>
    public abstract long LevelBytes { get; }

    /// <summary>Makes the levels of a column of heights; <see cref="Update"/> builds them.</summary>
    /// <typeparam name="T">The column's element type.</typeparam>
    /// <param name="heights">The heights, row by row.</param>
    /// <param name="columns">The vertices of a row, 2 or more.</param>
    /// <returns>The levels.</returns>
    public static SurfaceLevels Of<T>(Column<T> heights, int columns)
        where T : unmanaged, INumber<T> => new SurfaceLevels<T>(heights, columns);

    /// <summary>
    /// Brings the levels toward the column's current values and a scale space (see <see cref="RowLevels.Follow"/>). Until an
    /// update ends, <see cref="Nodes"/> keeps the tiles of the one before it.
    /// </summary>
    /// <param name="pool">The workers.</param>
    /// <param name="space">The scale space; another object measures every tile again.</param>
    /// <param name="wait">Whether to wait for the update and throw its failure.</param>
    /// <exception cref="ArgumentException">The space has not one position for each column and row.</exception>
    public void Update(PlotWorkerPool pool, SurfaceSpace space, bool wait)
    {
        if (space.X.Count != Layout.Columns || space.Y.Count != Layout.Rows)
        {
            throw new ArgumentException(
                $"The surface has {Layout.Columns} × {Layout.Rows} vertices, and the positions are {space.X.Count} and {space.Y.Count}.",
                nameof(space)
            );
        }

        Input = space;
        Follow(pool, wait);
    }

    /// <summary>Returns the stamp of a row of tiles: it moves when the heights that <see cref="CopyTile"/> gives may be others.</summary>
    /// <param name="level">The level.</param>
    /// <param name="tileRow">The row of tiles.</param>
    public long Stamp(int level, int tileRow) => _stamps[level][tileRow];

    /// <summary>
    /// Writes a tile's 65 × 65 heights at one of the 16 places of a slice (<see cref="SurfaceSlice"/>), in the scale space of
    /// <see cref="Nodes"/>. A vertex past the grid's end repeats the last one; a height that is not finite is NaN. Not while
    /// <see cref="RowLevels.Updating"/>.
    /// </summary>
    /// <param name="level">The level.</param>
    /// <param name="tileColumn">The tile's column.</param>
    /// <param name="tileRow">The tile's row.</param>
    /// <param name="origin">
    /// What is taken from every height, a difference from z's origin. Tiles that share an edge take the same one, so that the
    /// edge's vertices are the same floats on both sides.
    /// </param>
    /// <param name="slice">The slice of 260 × 260 floats.</param>
    /// <param name="place">The place, 0 to 15.</param>
    public void CopyTile(int level, int tileColumn, int tileRow, double origin, Span<float> slice, int place)
    {
        const int side = SurfaceLayout.TileSide;
        var (firstColumn, firstRow) = (tileColumn * SurfaceLayout.TileCells, tileRow * SurfaceLayout.TileCells);
        var columns = Math.Min(side, Layout.ColumnsOf(level) - firstColumn);
        var lastRow = Layout.RowsOf(level) - 1;
        Span<double> heights = stackalloc double[side];
        for (var row = 0; row < side; row++)
        {
            var target = slice.Slice(SurfaceSlice.OffsetOf(place) + (row * SurfaceSlice.Side), side);
            var from = Math.Min(firstRow + row, lastRow);
            if (level == 0)
            {
                _heights!.Read(from, firstColumn, heights[..columns]);
            }
            else
            {
                ReadLevel(level, from, firstColumn, heights[..columns], Nodes!.Space);
            }

            for (var column = 0; column < columns; column++)
            {
                target[column] = double.IsFinite(heights[column]) ? (float)(heights[column] - origin) : float.NaN;
            }

            target[columns..].Fill(target[columns - 1]);
        }
    }

    /// <summary>Reads neighboring vertices of a row of a level above 0 in a scale space.</summary>
    private protected abstract void ReadLevel(int level, int row, int column, Span<double> heights, SurfaceSpace space);

    /// <summary>Copies the vertices of a row of the grid that the levels above 0 keep, if they keep the row.</summary>
    private protected abstract void CopyRow(int row);

    /// <summary>Makes the reader of the original heights in a scale space.</summary>
    private protected abstract SurfaceHeights HeightsIn(SurfaceSpace space);

    /// <inheritdoc />
    private protected sealed override async Task Write(PlotWorkerPool pool, int low, int high)
    {
        var space = (SurfaceSpace)Input!;
        _written = null;
        var all = !ReferenceEquals(space, _partsSpace);
        if (high >= low)
        {
            await pool.RunChunks(((high - low) / Band) + 1, band => CopyBand(low + (band * Band), high)).ConfigureAwait(false);
        }

        var (first, last) = all ? (0, _blockRows - 1) : BlockRowsOver(low, high);
        if (all)
        {
            _partsSpace = null;
        }

        var heights = HeightsIn(space);
        await pool.RunChunks(last - first + 1, row => MeasureBlocks(first + row, space, heights)).ConfigureAwait(false);
        if (Stopping)
        {
            return;
        }

        var nodes = new SurfaceNode[Layout.NodeCount];
        await pool.RunChunks(Layout.LevelCount, level => Gather(level, space, heights, nodes)).ConfigureAwait(false);
        (_partsSpace, _written, BlockRowsMeasured) = (space, new SurfaceNodes(space, nodes), last - first + 1);
    }

    /// <inheritdoc />
    private protected sealed override void Publish(int low, int high)
    {
        if (_written is not { } written)
        {
            return;
        }

        // Another mapping of z changes every tile's heights; another x or y changes none.
        (low, high) = written.Space.HasSameZ(Nodes?.Space) ? (low, high) : (0, Layout.Rows - 1);
        (Nodes, _written, _heights) = (written, null, HeightsIn(written.Space));
        for (var level = 0; level < _stamps.Length && low <= high; level++)
        {
            // A row that two tiles share is in both.
            var firstRow = (int)((low + (1L << level) - 1) >> level);
            var lastRow = high == Layout.Rows - 1 ? Layout.RowsOf(level) - 1 : high >> level;
            var stamps = _stamps[level];
            var end = Math.Min(lastRow / SurfaceLayout.TileCells, stamps.Length - 1);
            for (var tileRow = Math.Max(firstRow - 1, 0) / SurfaceLayout.TileCells; firstRow <= lastRow && tileRow <= end; tileRow++)
            {
                stamps[tileRow] = _nextStamp++;
            }
        }
    }

    private void CopyBand(int first, int last)
    {
        for (var row = first; row <= Math.Min(last, first + Band - 1) && !Stopping; row++)
        {
            CopyRow(row);
        }
    }

    /// <summary>
    /// Returns the rows of blocks that changed rows of the grid reach: those of every cell of the top level that a changed
    /// row is a side of or lies in, since a cell's corners are compared with all the rows under it.
    /// </summary>
    private (int First, int Last) BlockRowsOver(int low, int high)
    {
        var shift = Layout.LevelCount - 1;
        var first = (Math.Max(low - 1, 0) >> shift) << shift;
        var end = Math.Min(((long)(high >> shift) + 1) << shift, Layout.Rows - 1);
        return (first / SurfaceLayout.TileCells, (int)((end - 1) / SurfaceLayout.TileCells));
    }

    private void MeasureBlocks(int blockRow, SurfaceSpace space, SurfaceHeights heights)
    {
        for (var level = 0; level < Layout.LevelCount; level++)
        {
            PartsOf(level, blockRow).Fill(SurfaceNode.Empty);
        }

        var block = new SurfaceBlock(Layout, space, heights);
        for (var column = 0; column < Layout.TileColumns(0) && !Stopping; column++)
        {
            block.Load(column, blockRow);
            for (var level = 0; level < Layout.LevelCount; level++)
            {
                block.Measure(level, ref PartsOf(level, blockRow)[column >> level]);
            }
        }
    }

    /// <summary>Puts together the tiles of a level from their rows of blocks, and finds the holes that no block alone tells.</summary>
    private void Gather(int level, SurfaceSpace space, SurfaceHeights heights, SurfaceNode[] nodes)
    {
        var tiles = nodes.AsSpan(Layout.Node(level, 0, 0), Layout.TileColumns(level) * Layout.TileRows(level));
        tiles.Fill(SurfaceNode.Empty);
        for (var blockRow = 0; blockRow < _blockRows; blockRow++)
        {
            var parts = PartsOf(level, blockRow);
            var row = tiles.Slice((blockRow >> level) * parts.Length, parts.Length);
            for (var column = 0; column < parts.Length; column++)
            {
                row[column].Add(parts[column]);
            }
        }

        // The first parts are those of level 0, whose tiles are the blocks.
        var holes = new SurfaceHoles(Layout, space, heights, _parts);
        for (var node = 0; level >= SurfaceHoles.FirstLevel && node < tiles.Length && !Stopping; node++)
        {
            var (tileRow, tileColumn) = Math.DivRem(node, Layout.TileColumns(level));
            holes.Measure(level, tileColumn, tileRow, ref tiles[node]);
        }
    }

    private Span<SurfaceNode> PartsOf(int level, int blockRow)
    {
        var columns = Layout.TileColumns(level);
        return _parts.AsSpan(_firstPart[level] + (blockRow * columns), columns);
    }
}
