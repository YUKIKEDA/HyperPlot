namespace HyperPlot;

/// <summary>
/// The tiles that a build makes over the cells of a full snapshot, one level at a time from the deepest (design §3.4
/// "密度タイル"): which cells have a tile, down to the level that fits a budget, and the units of work of a level. A unit is
/// one quadrant of one tile, or one run of the points of a quadrant; the units of one tile belong to one group.
/// </summary>
/// <remarks>
/// The tiles are numbered in the order of the level and then of the code. A group is run by one worker at a time, and the
/// levels come one after the other, so a unit reads only tiles that are made.
/// </remarks>
internal sealed class TileLevels
{
    private const int Groups = SpatialIndexTuning.GroupCount;

    private readonly SpatialSnapshot _snapshot;
    private readonly int _rowsPerUnit;
    private readonly bool _readsEveryPoint;

    // The row of each tile's cell in the table, and where each level begins.
    private readonly int[] _tileRows;
    private readonly int[] _levelStarts;

    // The tile of each row of the table, or −1.
    private readonly int[] _tileOfRow;
    private readonly long[] _groupStarts = new long[Groups + 1];
    private Unit[] _units = [];
    private int _level;

    /// <summary>Initializes a new instance of the <see cref="TileLevels"/> class and chooses the cells that get a tile.</summary>
    /// <param name="snapshot">The full snapshot, which stays borrowed while the tiles are made.</param>
    /// <param name="hasTile">Returns whether the cell of a row of the table may have a tile: a parent when its child may.</param>
    /// <param name="bytesOf">Returns the bytes that the tile of a row's cell takes at the most.</param>
    /// <param name="budget">The bytes that the tiles may take together.</param>
    /// <param name="rowsPerUnit">The most points of the copy that one unit reads.</param>
    /// <param name="readsEveryPoint">
    /// Whether the points of a coincident leaf are read one by one: otherwise the leaf is one unit, whatever it holds.
    /// </param>
    /// <param name="keepsRoot">Whether the root's tile is made whatever the budget: also when the root is a leaf.</param>
    public TileLevels(
        SpatialSnapshot snapshot,
        Func<int, bool> hasTile,
        Func<int, long> bytesOf,
        long budget,
        int rowsPerUnit,
        bool readsEveryPoint,
        bool keepsRoot = false
    )
    {
        _snapshot = snapshot;
        _rowsPerUnit = rowsPerUnit;
        _readsEveryPoint = readsEveryPoint;
        var rows = snapshot.Rows;
        _tileOfRow = new int[rows.Length];
        _tileOfRow.AsSpan().Fill(-1);

        // The cells with a tile are closed upwards: a parent holds no fewer points than its child. Each level is listed
        // in the order of the codes, since the children of the level above are listed in that order.
        var tiles = new List<int>();
        var starts = new List<int> { 0 };
        long estimated = 0;
        var from = 0;
        if (keepsRoot || hasTile(0))
        {
            tiles.Add(0);
        }

        while (from < tiles.Count)
        {
            // The level is kept when the tiles down to it fit the budget at their estimated widths (decision 12).
            var to = tiles.Count;
            long level = 0;
            for (var tile = from; tile < to; tile++)
            {
                level += bytesOf(tiles[tile]);
            }

            if (estimated + level > budget && !(keepsRoot && from == 0))
            {
                StoppedLevel = rows[tiles[from]].Level;
                tiles.RemoveRange(from, to - from);
                break;
            }

            estimated += level;
            starts.Add(to);
            for (var tile = from; tile < to; tile++)
            {
                var first = rows[tiles[tile]].FirstChild;
                for (var child = first; first >= 0 && child < first + 4; child++)
                {
                    if (hasTile(child))
                    {
                        tiles.Add(child);
                    }
                }
            }

            from = to;
        }

        EstimatedBytes = estimated;
        _tileRows = [.. tiles];
        _levelStarts = [.. starts];
        for (var tile = 0; tile < _tileRows.Length; tile++)
        {
            _tileOfRow[_tileRows[tile]] = tile;
        }

        _level = LevelCount;
    }

    /// <summary>Gets the number of tiles.</summary>
    public int TileCount => _tileRows.Length;

    /// <summary>Gets the number of levels that have a tile: the levels 0 to this number − 1.</summary>
    public int LevelCount => _levelStarts.Length - 1;

    /// <summary>Gets the bytes of the tiles at the sizes estimated before they are made, which the real sizes do not exceed.</summary>
    public long EstimatedBytes { get; }

    /// <summary>Gets the first level whose tiles the budget left out, or −1 when every cell that may have a tile has one.</summary>
    public int StoppedLevel { get; } = -1;

    /// <summary>Gets the number of units of the level that <see cref="NextLevel"/> began.</summary>
    public long UnitCount => _units.Length;

    /// <summary>Returns the row in the table of a tile's cell.</summary>
    /// <param name="tile">The tile.</param>
    /// <returns>The row.</returns>
    public int RowOf(int tile) => _tileRows[tile];

    /// <summary>Returns the tile of a row of the table.</summary>
    /// <param name="row">The row.</param>
    /// <returns>The tile, or −1.</returns>
    public int TileOf(int row) => _tileOfRow[row];

    /// <summary>Returns a unit of the level that <see cref="NextLevel"/> began.</summary>
    /// <param name="unit">The unit.</param>
    /// <returns>What the unit does.</returns>
    public Unit UnitAt(long unit) => _units[unit];

    /// <summary>Returns the first unit of a group in the level that <see cref="NextLevel"/> began.</summary>
    /// <param name="group">The group, or the number of groups for the end of the last one.</param>
    /// <returns>The unit.</returns>
    public long GroupStart(int group) => _groupStarts[group];

    /// <summary>Begins the next level, from the deepest to level 0.</summary>
    /// <returns><see langword="false"/> when every level is done.</returns>
    public bool NextLevel()
    {
        if (_level == 0)
        {
            _units = [];
            return false;
        }

        _level--;
        var rows = _snapshot.Rows;
        var first = _levelStarts[_level];
        var count = _levelStarts[_level + 1] - first;
        var units = new List<Unit>(4 * count);
        var next = 0;
        for (var group = 0; group < Groups; group++)
        {
            // A group has whole tiles: tile ⌊group × count / 8⌋ of the level to the tile before the next group's first.
            _groupStarts[group] = units.Count;
            var end = first + (int)((long)(group + 1) * count / Groups);
            for (; first + next < end; next++)
            {
                AddUnits(units, rows, first + next);
            }
        }

        _groupStarts[Groups] = units.Count;
        _units = [.. units];
        return true;
    }

    private void AddUnits(List<Unit> units, ReadOnlySpan<SpatialRow> rows, int tile)
    {
        ref readonly var cell = ref rows[_tileRows[tile]];
        var before = units.Count;

        // The root may be a leaf: its points are read as those of one quadrant.
        var (from, quadrants) = cell.FirstChild >= 0 ? (cell.FirstChild, 4) : (_tileRows[tile], 1);
        for (var quadrant = 0; quadrant < quadrants; quadrant++)
        {
            ref readonly var child = ref rows[from + quadrant];
            if (child.Count == 0)
            {
                continue;
            }

            // A quadrant with a tile of its own is summed, and a coincident leaf may be one read: neither grows with its points.
            var whole =
                (quadrants == 4 && _tileOfRow[from + quadrant] >= 0) || (!_readsEveryPoint && child.Kind == (byte)SpatialCellKind.CoincidentLeaf);
            var step = whole || child.Count <= _rowsPerUnit ? child.Count : _rowsPerUnit;
            for (var first = child.First; first < child.First + child.Count; first += step)
            {
                units.Add(new Unit(tile, (byte)quadrant, first, Math.Min(step, child.First + child.Count - first), Last: false));
            }
        }

        if (units.Count == before)
        {
            // A cell with a tile holds points, so this does not happen; a unit of no point still ends the tile.
            units.Add(new Unit(tile, 0, 0, 0, Last: false));
        }

        units[^1] = units[^1] with { Last = true };
    }

    /// <summary>One unit: a quadrant of a tile, or a run of the copy in a quadrant.</summary>
    /// <param name="Tile">The tile.</param>
    /// <param name="Quadrant">The quadrant: x in bit 0 and y in bit 1.</param>
    /// <param name="First">The position in the copy of the first point.</param>
    /// <param name="Count">The number of points.</param>
    /// <param name="Last">Whether the unit is the tile's last.</param>
    internal readonly record struct Unit(int Tile, byte Quadrant, long First, long Count, bool Last);
}
