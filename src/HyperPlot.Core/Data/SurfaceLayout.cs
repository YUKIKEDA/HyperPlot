namespace HyperPlot;

/// <summary>
/// The sizes of a surface's levels and of the quadtree of its tiles (design §13.5, row K4). Level 0 is the grid itself;
/// level ℓ keeps every 2^ℓ-th vertex along each axis and always the last one, so that every level spans the whole grid. A
/// level is cut into tiles of 64 × 64 cells; four tiles of a level lie under one of the next, and the top level is the first
/// that is one tile. A tile at the far end holds fewer cells, and its vertices past the end repeat the last one.
/// </summary>
internal sealed class SurfaceLayout
{
    /// <summary>The cells along a side of a tile.</summary>
    public const int TileCells = 64;

    /// <summary>The vertices along a side of a tile.</summary>
    public const int TileSide = TileCells + 1;

    private readonly int[] _firstNode;
    private readonly (int Columns, int Rows)[] _tiles;

    /// <summary>Initializes a new instance of the <see cref="SurfaceLayout"/> class.</summary>
    /// <param name="columns">The vertices along x, 2 or more.</param>
    /// <param name="rows">The vertices along y, 2 or more.</param>
    /// <exception cref="ArgumentOutOfRangeException">The grid has fewer than 2 vertices along an axis.</exception>
    public SurfaceLayout(int columns, int rows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 2);
        (Columns, Rows) = (columns, rows);
        LevelCount = 1;
        while (Cells(columns, LevelCount - 1) > TileCells || Cells(rows, LevelCount - 1) > TileCells)
        {
            LevelCount++;
        }

        _firstNode = new int[LevelCount + 1];
        _tiles = new (int, int)[LevelCount];
        for (var level = 0; level < LevelCount; level++)
        {
            _tiles[level] = (Tiles(Cells(columns, level)), Tiles(Cells(rows, level)));
            _firstNode[level + 1] = checked(_firstNode[level] + (TileColumns(level) * TileRows(level)));
        }
    }

    /// <summary>Gets the grid's vertices along x.</summary>
    public int Columns { get; }

    /// <summary>Gets the grid's vertices along y.</summary>
    public int Rows { get; }

    /// <summary>Gets the number of levels, level 0 included.</summary>
    public int LevelCount { get; }

    /// <summary>Gets the number of tiles of all levels.</summary>
    public int NodeCount => _firstNode[LevelCount];

    /// <summary>Returns the vertices of a level along x.</summary>
    public int ColumnsOf(int level) => Cells(Columns, level) + 1;

    /// <summary>Returns the vertices of a level along y.</summary>
    public int RowsOf(int level) => Cells(Rows, level) + 1;

    /// <summary>Returns the tiles of a level along x.</summary>
    public int TileColumns(int level) => _tiles[level].Columns;

    /// <summary>Returns the tiles of a level along y.</summary>
    public int TileRows(int level) => _tiles[level].Rows;

    /// <summary>Returns a tile's place among the tiles of all levels, level 0 first and row by row.</summary>
    public int Node(int level, int tileColumn, int tileRow) => _firstNode[level] + (tileRow * TileColumns(level)) + tileColumn;

    /// <summary>Returns the level and the place in it of a tile given by <see cref="Node"/>.</summary>
    public (int Level, int TileColumn, int TileRow) TileOf(int node)
    {
        var level = 0;
        while (node >= _firstNode[level + 1])
        {
            level++;
        }

        var (row, column) = Math.DivRem(node - _firstNode[level], TileColumns(level));
        return (level, column, row);
    }

    /// <summary>Returns the column of the grid that a level's column is.</summary>
    public int GridColumn(int level, int column) => Grid(level, column, Columns);

    /// <summary>Returns the row of the grid that a level's row is.</summary>
    public int GridRow(int level, int row) => Grid(level, row, Rows);

    /// <summary>Returns the vertex of the grid that a level's vertex is: 2^level apart, and the last one past the end.</summary>
    private static int Grid(int level, int index, int count) => (int)Math.Min((long)index << level, count - 1);

    private static int Cells(int vertices, int level) => (int)((vertices - 1 + (1L << level) - 1) >> level);

    private static int Tiles(int cells) => (cells + TileCells - 1) / TileCells;
}
