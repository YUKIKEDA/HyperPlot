using System.Numerics;
using System.Runtime.ExceptionServices;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>A column that a spatial tile index can be built over: a stored column, whose element type the build needs (row R3a).</summary>
internal interface ISpatialColumn
{
    /// <summary>Starts the index of this column as x and another stored column as y.</summary>
    /// <param name="pool">The pool that builds the index.</param>
    /// <param name="y">The y column: an <see cref="ISpatialColumn"/> too.</param>
    /// <param name="input">The rows and the transforms.</param>
    /// <returns>The index.</returns>
    SpatialIndex BuildSpatialIndex(PlotWorkerPool pool, Column y, in SpatialIndexInput input);

    /// <summary>Starts the index of a column as x and this column as y: the second half of the dispatch on both element types.</summary>
    /// <typeparam name="TX">The element type of the x column.</typeparam>
    /// <param name="pool">The pool that builds the index.</param>
    /// <param name="x">The x column.</param>
    /// <param name="input">The rows and the transforms.</param>
    /// <returns>The index.</returns>
    SpatialIndex BuildSpatialIndexAsY<TX>(PlotWorkerPool pool, Column<TX> x, in SpatialIndexInput input)
        where TX : unmanaged, INumber<TX>;
}

/// <summary>
/// What the point layers of one making of a plan's layers share (design §5.5.2 "索引の保管庫"): the index being built, so
/// that the parts' indexes are built one after another, the number of parts each layer has on the index path, and what the series of a layer of many elements share (row R3e3).
/// </summary>
/// <remarks>
/// It lives as long as the plans made with it: one making of the layers (the plan's, one off the frame, or one layer's
/// alone), whose plans are released together. A layer's number is its position in the spec of that making. A new spec
/// whose layer at a position names other columns (a reorder among them) makes every layer again with a new indexing, so
/// no remembered drawing passes to another layer's points. Layers over the same columns at both positions keep their
/// plans, each taking the new node as a change of looks: the drawing stays with the plan and its points, which are the
/// same, and a new <see cref="PointLayerSpec.Draw"/> or threshold forgets it (<see cref="DensitySwitch.Choose"/>).
/// </remarks>
internal sealed class SpatialIndexing
{
    /// <summary>The most parts of one layer on the index path: each index holds about 0.7 MB whatever its points.</summary>
    internal const int MaxParts = 64;

    private readonly Dictionary<int, int> _parts = [];
    private readonly Dictionary<int, long> _rows = [];
    private readonly Dictionary<int, DensitySwitch> _switches = [];
    private readonly Dictionary<(PlanBuild Build, int Layer), DensityPanel> _panels = [];

    private readonly Dictionary<int, ElementLayer> _elementLayers = [];
    private readonly Dictionary<(PlanBuild Build, int Layer), ElementPanel> _elementPanels = [];
    private readonly System.Collections.Concurrent.ConcurrentBag<AmountStrip> _strips = [];

    /// <summary>Gets or sets the index of elements started last (row R3e3): the next starts when its build has ended.</summary>
    public ElementIndex? BuildingElements { get; set; }

    /// <summary>Gets or sets the index started last: the next starts when its build has ended.</summary>
    public SpatialIndex? Building { get; set; }

    /// <summary>
    /// Gets the most resident cells of a layer's parts together (design §5.5.2 "セルの表"):
    /// <see cref="SpatialSnapshot.MaxResidentCells"/>, or fewer for a test.
    /// </summary>
    public int CellLimit { get; init; } = SpatialSnapshot.MaxResidentCells;

    /// <summary>Counts one more part of a layer on the index path, of the given number of rows.</summary>
    /// <exception cref="InvalidOperationException">The layer has more than <see cref="MaxParts"/> parts.</exception>
    public void Enter(int layer, long rows)
    {
        _ = _parts.TryGetValue(layer, out var count);
        if (count == MaxParts)
        {
            throw new InvalidOperationException(
                $"Layer {layer} is a point layer of more than {LayerPlan.MaxElements} rows split into more than {MaxParts} parts; each part has a spatial index of its own (design §5.5.2). Row R3d draws such a layer from one index."
            );
        }

        _parts[layer] = count + 1;
        _rows[layer] = _rows.GetValueOrDefault(layer) + rows;
    }

    /// <summary>
    /// Returns a part's share of its layer's resident cells (design §5.5.2 "セルの表", the owner's decision of 2026-11-22):
    /// 1 + ⌊(<see cref="CellLimit"/> − p) × the part's rows ÷ the rows of the layer's parts⌋, p being the layer's parts,
    /// fixed before the part's index is built. Every part keeps its root cell, and the shares together never pass the
    /// limit. Every part of a layer is counted before the first build starts, since the parts are made with the layer.
    /// </summary>
    public int CellShare(int layer, long rows)
    {
        // A column's length never changes (a new length is a new column, and a new plan), so the rows counted at Enter are
        // the rows each part asks its share for, and the shares together stay within the limit.
        var total = _rows.GetValueOrDefault(layer);
        if (total <= 0)
        {
            return CellLimit;
        }

        var spare = Math.Max(0, CellLimit - _parts.GetValueOrDefault(layer));
        return 1 + (int)((long)spare * rows / total);
    }

    /// <summary>
    /// Returns the switch the parts of a layer share (design §5.5.2 "`Auto` の切り替え"): one drawing a layer, chosen from
    /// all its parts, those of every facet panel too, since the makings of all panels pass one indexing.
    /// </summary>
    public DensitySwitch SwitchOf(int layer)
    {
        if (!_switches.TryGetValue(layer, out var shared))
        {
            shared = new DensitySwitch(layer);
            _switches[layer] = shared;
        }

        return shared;
    }

    /// <summary>
    /// Returns what the series of a layer of many elements share in a panel (row R3e3), for one more series, whose choice of
    /// drawing the layer's series of every panel share.
    /// </summary>
    /// <param name="build">The making of the panel's plans.</param>
    /// <param name="layer">The layer's number.</param>
    /// <param name="hasIndex">Whether the series has an index of its own, whose number in a panel is bounded.</param>
    /// <exception cref="InvalidOperationException">The layer has more than <see cref="MaxParts"/> series in the panel.</exception>
    public ElementPanel EnterElements(PlanBuild build, int layer, bool hasIndex)
    {
        var panel = ElementsOf(build, layer);
        if (hasIndex && panel.Count == MaxParts)
        {
            // Of one panel: the panels share the layer's elements out, and an index takes memory by its elements alone.
            throw new InvalidOperationException(
                $"Layer {layer} is a layer of more than {LayerPlan.MaxElements} elements split into more than {MaxParts} series; each series has an index of its own (design §5.5.3)."
            );
        }

        return panel;
    }

    private ElementPanel ElementsOf(PlanBuild build, int layer)
    {
        if (!_elementPanels.TryGetValue((build, layer), out var shared))
        {
            if (!_elementLayers.TryGetValue(layer, out var choice))
            {
                choice = new ElementLayer(layer, build.Pool);
                _elementLayers[layer] = choice;
            }

            shared = new ElementPanel(choice, build.Pool, _strips);
            _elementPanels[(build, layer)] = shared;
        }

        return shared;
    }

    /// <summary>
    /// Returns what the parts of a layer share in a panel (design §5.5.2 "ブロック", "濃さの上端 m"). A panel's build is made
    /// a panel, so the build and the layer name the panel's layer.
    /// </summary>
    public DensityPanel PanelOf(PlanBuild build, int layer)
    {
        if (!_panels.TryGetValue((build, layer), out var shared))
        {
            shared = new DensityPanel();
            _panels[(build, layer)] = shared;
        }

        return shared;
    }
}

/// <summary>
/// Points on the index path (design §5.5.2, row R3a): a part of a layer of more than 131,072 rows. Its points are put in
/// Morton order by a spatial tile index, stay on the GPU in pages, and are placed there from the cells' records of each
/// frame. Nothing is drawn until the index is built.
/// </summary>
internal sealed class IndexedPointPlan : LayerPlan
{
    private readonly PlotWorkerPool _pool;
    private readonly IScale? _xTransform;
    private readonly IScale? _yTransform;
    private readonly SpatialIndexing _indexing;
    private readonly int _layer;

    // The part's rows (design §5.5.2 "部分の行"): its share of the panel's rows sets its block, and its share of the layer's rows its cells.
    private readonly long _rowCount;

    // The switch the layer's parts share, in every panel, and what they share in this panel (design §5.5.2 "`Auto` の切り替え").
    private readonly DensitySwitch _switch;
    private readonly DensityPanel _panel;

    // Over categories (row R3e1): the index takes the numbers as its x, and the axis maps them to the bands' middles.
    private readonly bool _categorical;

    private SpatialIndex? _index;
    private SpatialSnapshot? _snapshot;

    // Ends with the index once Poll starts it, or with null once the part is released: a selection's rows asked before
    // wait for it (design §6.4 "索引ができる前の行の集合").
    private TaskCompletionSource<SpatialIndex?>? _started;

    // The coarse snapshot drawn as a density until the first full one is there (design §5.5.2 "索引ができるまで").
    private SpatialSnapshot? _coarse;
    private ResidencyCache? _cache;
    private bool _missing;

    // The colors and the sizes of the points of a layer that has them by numbers (design §5.5.2 "行 R3d2 のエンコードの列", row
    // R3d2): the encodings being made, the snapshot of theirs that is drawn, and the scales asked for last.
    private PointEncodings? _encodings;
    private PointEncodingSnapshot? _codes;
    private PointEncodingMap? _encodingMap;

    // The full snapshot of an x or a y that changed, which waits for its encodings while the one before is drawn with its own.
    private SpatialSnapshot? _next;
    private bool _waits;

    // The density's pieces this frame (design §5.5.2 "水準の選び方") and their top, planned by the scan before any part records.
    private DensityPiece[] _pieces = new DensityPiece[64];
    private SpatialCell[] _cells = new SpatialCell[256];
    private int _pieceCount;
    private int _tileLevel;
    private double _top;

    // The coarse snapshot whose blocks of 16 × 16 bins have their largest counts made, those counts, and the largest of them
    // (design §5.5.2 "最大のビン", Issue #572): made once a coarse snapshot, the array once a part.
    private SpatialSnapshot? _coarseBlocksOf;
    private ulong[]? _coarseBlocks;
    private ulong _coarseLargest;
    private bool _drawsDensity;

    // What the scan before the recording found (design §5.5.2 "`Auto` の切り替え", Issue #472's decision of 2026-11-22): the
    // frame it ran in, whether it read a full snapshot, the upper counts of the points drawn, of the view, and of the piles a
    // clamping axis puts at the view's corners and edges (Issue #712), the largest bin, and the positions of
    // the resident cells whose points the view draws.
    private long _scanFrame = -1;
    private bool _scanFull;

    // Whether the last scan was of a polar panel (row R3e2): the part draws raw points on the panel's circle, never a density.
    private bool _polar;
    private long _scanCount;
    private long _scanInView;
    private long _scanCorner;
    private long _scanEdge;
    private double _largestBin;
    private double _estimate;
    private int[] _visible = new int[64];
    private int _visibleCount;

    // The bytes of the pages that hold a block in view, whole (design §5.5.2 "予算"): what drawing the part as raw points needs.
    private long _needed;

    // The step the last recording drew raw points at (design §5.5.2 "`Points` と予算"): 0 for every point and for a density.
    private int _drawnStep;

    // The cells' records of this frame's view (design §5.5.2 "セルの表"), written by the same walk that finds the visible
    // cells, and copied into the list when the part records raw points.
    private ResidentCellRecord[] _records = new ResidentCellRecord[64];

    // A polar part's cells' turns on the angle axis, one a record (design §5.5.2 "基準の画素", Issue #806 Decision 9).
    private ResidentCellTurn[] _turns = new ResidentCellTurn[64];

    // The density's color table of the layer's own color, made again when the color changes.
    private ColorMap? _ramp;
    private Color _rampColor;

    // The markers' radius in physical pixels of the last recording, and the values and the position in the copy of the last
    // point a hit test answered, which a hover marks where it is drawn (row R3c). The values, not the row, tell the hit
    // again: a split's or a facet's gathered row is taken back to the table's after this part answered.
    private double _markerRadius;
    private double _leastRadius;
    private double _lastX = double.NaN;
    private double _lastY = double.NaN;
    private long _lastPosition = -1;

    public IndexedPointPlan(PointLayerSpec spec, PlanBuild build, RowRange rows)
        : base(spec, rows)
    {
        var columns = AndColors(spec.X.Column, spec.Y.Column);
        SetColumns(spec.SizeBy is { } sizes ? [.. columns, sizes.Column] : columns);
        _categorical = spec.X.Column is CategoricalColumn;
        (_pool, _xTransform, _yTransform, _indexing) = (build.Pool, build.XTransform, build.YTransform, build.Indexing);
        _layer = build.Layer;
        _rowCount = RowCount(spec, rows);
        _indexing.Enter(build.Layer, _rowCount);
        _switch = _indexing.SwitchOf(build.Layer);
        _switch.Add(this);
        _panel = _indexing.PanelOf(build, build.Layer);
        _panel.Add(this, _rowCount);
    }

    /// <summary>Gets a value indicating whether the last recording drew a density (row R3b1). Tests only.</summary>
    internal bool DrewDensity => _drawsDensity;

    /// <summary>Gets the switch the layer's parts share, in every panel (row R3b2). Tests only.</summary>
    internal DensitySwitch Switch => _switch;

    /// <summary>Gets what the layer's parts share in the part's panel (row R3b2). Tests only.</summary>
    internal DensityPanel Panel => _panel;

    /// <summary>
    /// Gets or sets a value indicating whether the plan is a part of a layer split by its color or its shape, whose densities
    /// are added and resolved once (design §5.5.2 "行 R3d1 のカテゴリの密度の合成"). The split plan sets it.
    /// </summary>
    internal bool Composited { get; set; }

    /// <summary>Gets the top of the part's pieces the last scan planned, in points a square physical pixel (row R3b2). Tests only.</summary>
    internal double PieceTop => _top;

    /// <summary>
    /// Gets the largest bin the last scan estimated from the resident cells in view (design §5.5.2 "密度タイルが付く前"),
    /// whether or not the tiles had come. Tests only.
    /// </summary>
    internal double Estimate => _estimate;

    /// <summary>Gets the positions of the resident cells the last scan found the view draws, in the copy's order. Tests only.</summary>
    internal ReadOnlySpan<int> VisibleCells => _visible.AsSpan(0, _visibleCount);

    /// <summary>
    /// Gets the upper count of the points the part draws the scan of this frame found, on a full snapshot; 0 otherwise: the
    /// view's, and on a clamping axis the view widened to the data's range on that axis, every point when both clamp (design
    /// §5.5.2 "クランプする軸" "数え方").
    /// </summary>
    internal long ScannedCount => _scanCount;

    /// <summary>
    /// Gets the upper count of the view itself the scan of this frame found (design §5.5.2 "クランプする軸" "数え方"): the
    /// points the overlap term takes, which on a clamping axis are fewer than <see cref="ScannedCount"/>; 0 off a full snapshot.
    /// </summary>
    internal long ScannedInView => _scanInView;

    /// <summary>
    /// Gets the points the scan of this frame found piled at the view's corners (design §5.5.2 "端の山"): when both axes
    /// clamp, the snapshot's points less the lower counts of the view and of its four bands; 0 otherwise.
    /// </summary>
    internal long ScannedCorner => _scanCorner;

    /// <summary>
    /// Gets the points the scan of this frame found piled along the view's edges (design §5.5.2 "端の山"): the upper counts
    /// of the bands beside the view on each clamping axis; 0 when no axis clamps.
    /// </summary>
    internal long ScannedEdge => _scanEdge;

    /// <summary>
    /// Gets the bytes the part needs to draw raw points in the view the scan of this frame found (design §5.5.2 "予算"): the
    /// whole contents of each page that holds a block in view, counted from the cells the recording draws, on a full
    /// snapshot; 0 otherwise, and for a <see cref="PointDraw.Density"/> layer.
    /// </summary>
    internal long NeededBytes => _needed;

    /// <summary>
    /// Gets the largest bin the scan of this frame found (design §5.5.2 "最大のビン"): the top of the part's pieces once the
    /// tiles have come, and before, the estimate from the resident cells in view.
    /// </summary>
    internal double ScannedLargestBin => _largestBin;

    /// <summary>
    /// Returns whether the part was scanned in a stage of the cache's frame (<see cref="ResidencyCache.Stage"/>) on a full
    /// snapshot: only such a part predicts a time.
    /// </summary>
    internal bool ScannedFull(long stage) => _scanFrame == stage && _scanFull;

    /// <inheritdoc />
    /// <remarks>
    /// Points with colors or sizes of numbers have a drawing once their encodings are there, though of the scales before, and
    /// the pages of their codes, or the faces of their means, were sent with the rest (row R3d2).
    /// </remarks>
    internal override bool HasDrawing => !_missing && (!Encoded || _codes is not null);

    /// <inheritdoc />
    internal override BudgetLayer? Choice => _switch;

    /// <inheritdoc />
    internal override bool Scans => true;

    /// <summary>Gets the level of the tiles the last recording chose (row R3b1). Tests only.</summary>
    internal int TileLevel => _tileLevel;

    /// <summary>Gets the pieces of the last recording's density (row R3b1). Tests only.</summary>
    internal ReadOnlySpan<DensityPiece> Pieces => _pieces.AsSpan(0, _pieceCount);

    /// <summary>Gets a value indicating whether the last recording asked for a page it did not get. Tests only.</summary>
    internal bool MissedPages => _missing;

    /// <summary>Gets the index, once its build was started. Tests only.</summary>
    internal SpatialIndex? SpatialIndex => _index;

    /// <inheritdoc />
    /// <remarks>
    /// A layer whose points have colors or sizes of numbers is provisional too until its encodings are there for its columns
    /// and scales: it is drawn in one color and one size before the first (Issue #499 Decision 30).
    /// </remarks>
    public override bool RecordedProvisional =>
        _missing || (_snapshot is null ? _coarse is not null : Encoded && (_next is not null || _codes is null || _codes.IsProvisional));

    // Whether the points have a color or a size of numbers.
    private bool Encoded => ElementColors is not null || ((PointLayerSpec)Spec).SizeBy is not null;

    /// <summary>Gets the snapshot of the encodings the part draws with, or null while it draws in one color and one size. Tests only.</summary>
    internal PointEncodingSnapshot? Codes => _codes;

    /// <summary>
    /// Gets the mean of the squares of the diameters of the points, in DIPs squared, for a part drawn with a size a point;
    /// null for one size (Issue #499 Decision 34).
    /// </summary>
    internal double? MeanSquaredDiameter => _codes?.MeanSquaredDiameter;

    // Whether the density is in the colors of the bins' means (Issue #499 Decision 8): a DensityMap takes the counts instead.
    private bool ByMean => _codes?.Means is { HasMeans: true } && ((PointLayerSpec)Spec).DensityMap is null;

    // The tiles the density is drawn from instead of the index's: with the colors of means, or of the drawn points alone.
    private MeanTiles? Painted => _codes?.Means is { } means && (ByMean || !means.CountsAll) ? means : null;

    /// <summary>
    /// Gets the share of each block's points the last recording drew (design §5.5.2 "`Points` と予算"): its step's, below 1
    /// for a <see cref="PointDraw.Points"/> layer over the budget, 0 when its step is past the least; 1 for a density.
    /// </summary>
    public override double DrawnFraction =>
        _drawnStep == 0 ? 1
        : _drawnStep > PointPages.LeastStep(StepsPerHalving) ? 0
        : PointPages.Fraction(_drawnStep, StepsPerHalving);

    /// <summary>Gets the step the last recording drew raw points at: 0 for every point. Tests only.</summary>
    internal int DrawnStep => _drawnStep;

    /// <summary>
    /// Gets the points the last recording's hit test takes as drawn in the part's full snapshot (design §6.3 "間引いている
    /// `Points` の層"): those of its blocks at its step. Tests only.
    /// </summary>
    internal DrawnPoints DrawnPoints => _snapshot is { } snapshot ? DrawnOf(snapshot) : default;

    /// <summary>
    /// Gets the points of a block of the part's pages (design §5.5.2 "ブロック"): by its share of the panel's rows, the same
    /// for the recording's runs, the pages' keys, the points a page holds, and the hit test's drawn points. Measurements
    /// read it to show the block each part draws with.
    /// </summary>
    internal int Block => PointPages.BlockPoints(_rowCount, _panel.Rows);

    // The steps a halving of the cache the part last recorded with.
    private int StepsPerHalving => _cache?.StepsPerHalving ?? 1;

    public override void AddRanges(RangeSink sink, bool ofX, DataTable data)
    {
        // A categorical x is the band's: its domain comes from the categories (design §4.2).
        var point = (PointLayerSpec)Spec;
        var channel = ofX ? point.X : point.Y;
        if (channel.Column is not CategoricalColumn)
        {
            AddColumn(sink, channel.Column, data.GetName(channel.Index));
        }
    }

    /// <summary>
    /// Returns whether the part draws (design §5.5.2 "索引ができるまでと、失敗"): not until its index's first build ends,
    /// then the last full snapshot while a new build runs. The parts' builds start one after another. A failed build's
    /// exception is thrown as it was.
    /// </summary>
    public override LayerReadiness Poll(LayerIndexes indexes)
    {
        if (_index is null)
        {
            // The index waited for is not disposed before it ends while this part waits: a plan disposes its index when
            // it is released, a plan on the index path is never stale and so never made again alone, and all the layers
            // made together, which share the indexing, are released together.
            if (_indexing.Building is { IsComplete: false, Fault: null } other)
            {
                if (!indexes.Waits)
                {
                    return LayerReadiness.Pending;
                }

                other.WhenComplete().GetAwaiter().GetResult();
            }

            var point = (PointLayerSpec)Spec;

            // Over categories (design §5.5.2 "行 R3e1 のカテゴリの x"), the numbers first, as a numeric column.
            var x = point.X.Column;
            if (x is CategoricalColumn categories)
            {
                var numbers = categories.Numbers(_pool);
                if (!indexes.Done(numbers.Completion))
                {
                    return LayerReadiness.Pending;
                }

                x = numbers.Column;
            }

            var input = new SpatialIndexInput
            {
                Rows = Rows,
                XTransform = _xTransform,
                YTransform = _yTransform,
                CellLimit = _indexing.CellShare(_layer, _rowCount),
            };
            _index = ((ISpatialColumn)x).BuildSpatialIndex(_pool, point.Y.Column, input);
            _indexing.Building = _index;
            _started?.TrySetResult(_index);
        }

        if (indexes.Waits)
        {
            _index.WhenComplete().GetAwaiter().GetResult();
        }
        else if (_index.Fault is { } fault)
        {
            ExceptionDispatchInfo.Throw(fault);
        }

        // A worker's read of a page failed (design §5.5.2 "読みの例外"): the layer fails as for its build, the headless
        // render too.
        if (_index.ReadFault is { } read)
        {
            ExceptionDispatchInfo.Throw(read);
        }

        _waits = indexes.Waits;
        if (_encodings?.Fault is { } unmade)
        {
            ExceptionDispatchInfo.Throw(unmade);
        }

        // The newest full snapshot is the one drawn; an older one stays until the next is full. Before the first full one,
        // the coarse one is drawn as a density (design §5.5.2 "索引ができるまで").
        var current = _index.Acquire();
        if (ReferenceEquals(current, _next ?? _snapshot) || ReferenceEquals(current, _coarse))
        {
            current.Release();
        }
        else if (current.Stage == SpatialStage.Full)
        {
            DropCoarse();
            if (_codes is not null && Encoded)
            {
                // The drawn points keep their colors and sizes until the new ones have theirs.
                _next?.Release();
                _next = current;
            }
            else
            {
                Drop();
                _snapshot = current;
            }
        }
        else if (_snapshot is null && current.Stage == SpatialStage.Coarse)
        {
            DropCoarse();
            _coarse = current;
        }
        else
        {
            current.Release();
        }

        return _snapshot is null ? (_coarse is null ? LayerReadiness.Pending : LayerReadiness.Previous)
            : _snapshot.IsProvisional || !_index.IsComplete ? LayerReadiness.Previous
            : LayerReadiness.Ready;
    }

    /// <summary>
    /// Has the encodings of the newest full snapshot made for the scales, and draws with them once they are there (design
    /// §5.5.2 "行 R3d2 のエンコードの列"): a new map or palette changes no point, and new values or a new domain make the codes
    /// again while the ones before are drawn. A render that waits waits for them. Allocates only when something changed.
    /// </summary>
    internal override bool PollEncodings(ColorScale? colors, SizeScale? sizes)
    {
        if (!Encoded)
        {
            return true;
        }

        if ((_next ?? _snapshot) is not { Tiles: not null } points)
        {
            return false;
        }

        var (color, size) = (ElementColors, ((PointLayerSpec)Spec).SizeBy?.Column);
        (colors, sizes) = (color is null ? null : colors!, size is null ? null : sizes!);
        if (_encodings is null || !ReferenceEquals(_encodings.Points, points))
        {
            _encodings?.Dispose();
            _encodingMap = PointEncodingMap.Of(colors, sizes);
            _encodings = _pool.BuildPointEncodings(points, new PointEncodingInput(color, size, _encodingMap));
        }
        else if (
            _encodingMap!.Color != colors?.Axis
            || _encodingMap.Size != sizes?.Axis
            || !Equals(_encodingMap.ColorTransform, colors?.Transform)
            || !Equals(_encodingMap.SizeTransform, sizes?.Transform)
        )
        {
            _encodingMap = PointEncodingMap.Of(colors, sizes);
            _encodings.SetMap(_encodingMap);
        }

        if (_waits)
        {
            _encodings.WhenComplete().GetAwaiter().GetResult();
        }

        var codes = _encodings.Acquire();
        if (ReferenceEquals(codes, _codes) || !codes.IsFull)
        {
            codes.Release();
        }
        else
        {
            if (_next is { } next)
            {
                Drop();
                (_snapshot, _next) = (next, null);
            }

            DropCodes();
            _codes = codes;
        }

        return _codes is { IsProvisional: false } && _next is null;
    }

    public override void Record(RecordContext context)
    {
        _missing = false;
        var point = (PointLayerSpec)Spec;
        _cache = context.Images;
        var (leastSize, greatestSize) = Diameters(context.Scale);
        _markerRadius = greatestSize / 2;
        _leastRadius = leastSize / 2;

        // The drawing and the cells' records come from the scan before the recording (design §5.5.2 "記録の前の走査"),
        // which every recording runs first, the plot's, the annotations', and a figure's alike.
        if (_scanFrame != context.Images.Stage)
        {
            throw new InvalidOperationException("A point layer on the index path was recorded without the scan of its frame (design §5.5.2).");
        }

        // The layer's drawing, chosen once a frame for all its parts from their scans; a part on its coarse snapshot draws a
        // density anyway.
        _panel.Prepare(context, _switch.Choose(context, point));
        _drawnStep = 0;
        if (_drawsDensity)
        {
            RecordDensity(context, point);
            return;
        }

        if (_snapshot is not { } snapshot)
        {
            return;
        }

        // A Points layer over the budget draws the same first share of every block in view (design §5.5.2 "`Points` と予
        // 算"), and none under the least step.
        var perHalving = context.Images.StepsPerHalving;
        var step = StepOf(point);
        _drawnStep = step;
        var cells = snapshot.ResidentCells;
        if (cells.IsEmpty || step > PointPages.LeastStep(perHalving))
        {
            return;
        }

        var x = AxisMap.Of(context, ofX: true, snapshot.XRange.Origin, _categorical);
        var y = AxisMap.Of(context, ofX: false, snapshot.YRange.Origin);
        var list = context.List;

        // The cells' records the scan before the recording wrote for this view (design §5.5.2 "記録の前の走査").
        var offset = list.AddResidentCells(cells.Length, out var records);
        _records.AsSpan(0, cells.Length).CopyTo(records);

        // A polar panel's runs carry its circle, which the vertex shader maps the stretched space's centers to, and where its
        // cells' turns begin (row R3e2).
        var polar = default(ResidentPolar);
        if (context.Polar)
        {
            polar = ResidentPolar.Of(context.PolarMap) with { Turns = list.AddResidentTurns(cells.Length, out var turns) };
            _turns.AsSpan(0, cells.Length).CopyTo(turns);
        }

        var color = point.Color ?? SeriesColor;
        var codes = _codes is null
            ? default
            : new ResidentCodes(
                Drawn: true,
                Slot: -1,
                First: 0,
                Table: ElementColors is null ? -1 : TableOf(context, Colors!.Map!),
                Reverse: Colors?.Inner is { Reverse: true },
                leastSize,
                greatestSize,
                (float)point.Opacity
            );
        var style = new ResidentMarkerRun(
            Slot: -1,
            First: 0,
            Count: 0,
            Cells: offset,
            Size: point.Size * context.Scale,
            Kind: (uint)(SeriesShape ?? point.Shape) | ((uint)MathF.Round(MathF.Max(1, MathF.Round(context.Scale)) * 16) << 8),
            Color: RenderList.Premultiply(point.Opacity >= 1 ? color : color with { A = (byte)Math.Round(color.A * point.Opacity) }),
            Swap: context.Flipped,
            ClampLow: new Vector2(x.ClampLow, y.ClampLow),
            ClampHigh: new Vector2(x.ClampHigh, y.ClampHigh),
            Clip: default,
            Highlight: context.Highlight,
            Polar: polar,
            Codes: codes
        );
        var pages = context.Images.Points;

        // The blocks of the part's pages, by its share of the panel's rows (design §5.5.2 "ブロック"): the view does not
        // change them. The run being made is blocks of one page that follow one another, recorded when the next range does
        // not touch it (design §5.5.2 "見えるブロックだけを描く").
        var block = Block;
        var whole = pages.DrawsWholePages;

        // The cells whose points the view draws, found by the scan before the recording, in the copy's order.
        var run = new PageRun(block, step, perHalving);
        foreach (var c in _visible.AsSpan(0, _visibleCount))
        {
            ref readonly var cell = ref cells[c];

            // The cell's points in each page they lie in, widened to the blocks' ends: a block's points are in steps, so
            // it is drawn whole. The cells come in the copy's order, so a range begins at or after the run's start.
            var end = cell.First + cell.Count;
            for (var page = cell.First / PointPages.PagePoints; page * PointPages.PagePoints < end; page++)
            {
                var pageStart = page * PointPages.PagePoints;
                var points = PointPages.PointsOf(snapshot, (int)page);
                var from = whole ? 0 : (int)(Math.Max(cell.First, pageStart) - pageStart) / block * block;
                var to = whole
                    ? points
                    : (int)Math.Min(points, (Math.Min(end, pageStart + PointPages.PagePoints) - pageStart + block - 1) / block * block);
                if (page == run.Page && from <= run.To)
                {
                    run.To = Math.Max(run.To, to);
                    continue;
                }

                run.Draw(list, style);
                if (page != run.Page)
                {
                    // A page held at a step of fewer points than the layer's draws what it holds, and the frame is
                    // provisional until it is put again (design §5.5.2 "暫定の印"); one of more draws the layer's step.
                    run.Slot = pages.Request(snapshot, (int)page, block, step);
                    run.Held = run.Slot >= 0 ? pages.StepOf(run.Slot) : step;
                    run.Points = points;
                    _missing |= run.Slot < 0 || run.Held > step;

                    // The page of their codes comes beside it: neither is drawn without the other (design §5.1).
                    run.CodeSlot = _codes is null ? -1 : pages.Request(snapshot, (int)page, block, step, _codes);
                    run.CodeHeld = run.CodeSlot >= 0 ? pages.StepOf(run.CodeSlot) : run.Held;
                    _missing |= _codes is not null && (run.CodeSlot < 0 || run.CodeHeld > step);
                }

                (run.Page, run.From, run.To) = (page, from, to);
            }
        }

        run.Draw(list, style);
    }

    // The diameters of the least and the greatest size, in physical pixels: one for a layer in one size.
    private (float Least, float Greatest) Diameters(float scale) =>
        _codes?.Map.Size is { } size
            ? ((float)size.Least * scale, (float)size.Greatest * scale)
            : (((PointLayerSpec)Spec).Size * scale, ((PointLayerSpec)Spec).Size * scale);

    /// <summary>
    /// Returns the step the layer draws at this frame (design §5.5.2 "`Points` と予算", "予算と時間の段"): its switch's for a
    /// <see cref="PointDraw.Points"/> layer and for a polar one, which the budget thins whatever its drawing (row R3e2);
    /// every point otherwise.
    /// </summary>
    private int StepOf(PointLayerSpec point) => point.Draw == PointDraw.Points || _polar ? _switch.DrawnStep : 0;

    /// <summary>Returns the points of a snapshot the part draws at the last recording's step, in the blocks of its pages (design §6.3).</summary>
    private DrawnPoints DrawnOf(SpatialSnapshot snapshot)
    {
        var drawn = new DrawnPoints(snapshot.PointCount, Block, _drawnStep, StepsPerHalving);
        return _codes is { } codes ? new DrawnPoints(drawn, codes, _leastRadius, _markerRadius) : drawn;
    }

    /// <summary>
    /// Answers a hit test with what the part draws (design §6.3 "散布の索引の道", row R3c, Issue #471): its raw points by the
    /// search over its index, measured where the vertex shader draws them and only those drawn inside the panel (Issue
    /// #569), or the density's bin under the cursor. The
    /// drawing is the one the last recording chose, the switch's band included (Decision 11). A part on its coarse snapshot
    /// answers with the coarse density's bin (Decision 5); a part that draws its last full snapshot while a new one is
    /// built answers from it, provisionally, as the readiness says (Decision 5). Allocates nothing once the plot's plan holds
    /// the search's buffers.
    /// </summary>
    internal override void Hit(ref HitScan scan)
    {
        if (scan.Summing)
        {
            return;
        }

        if (_drawsDensity)
        {
            HitDensity(ref scan);
            return;
        }

        if (_snapshot is not { } snapshot || snapshot.ResidentCells.IsEmpty)
        {
            return;
        }

        // A Points layer over the budget answers with the points it draws alone (design §6.3 "間引いている `Points` の層"):
        // the first of each block's order on the GPU at its step, none past the least step.
        var perHalving = StepsPerHalving;
        if (_drawnStep > PointPages.LeastStep(perHalving))
        {
            return;
        }

        var transform = CartesianTransform.Create(scan.X, scan.Y);
        var x = new AxisMap(scan.X, transform, ofX: true, snapshot.XRange.Origin, _categorical);
        var y = new AxisMap(scan.Y, transform, ofX: false, snapshot.YRange.Origin);
        var screen = new DrawnScreen(x, y);
        var scratch = scan.Scratch ??= new SpatialNearestScratch();
        var drawn = DrawnOf(snapshot);
        var found = snapshot.Nearest(ref screen, scan.PanelBox, scan.Along, scan.Across, scan.Radius, _markerRadius, scan.Mode, scratch, drawn);
        if (!found.Found)
        {
            return;
        }

        // The x and y are the point's values in the copy, as differences from the snapshot's origins, taken back to data
        // units (invariant 6); the distance is the drawn one in both directions, as the CPU path's. A page not yet on the GPU leaves the frame provisional, and the answer with it
        // (Decision 14); so does a queue that overflowed (Decision 20).
        var (valueX, valueY) = (x.ValueOf(found.X), y.ValueOf(found.Y));
        (_lastX, _lastY, _lastPosition) = (valueX, valueY, found.Position);
        scan.Add(
            0,
            found.Row,
            valueX,
            valueY,
            scan.Distance(found.Along, found.Across),
            derived: false,
            provisional: found.Overflowed || _missing || snapshot.IsProvisional || (Encoded && _codes is not { IsProvisional: false })
        );
    }

    /// <summary>
    /// Returns where the vertex shader draws the point of the last answer (design §6.3 "描いた位置で測る"): its unit of its
    /// resident cell, placed from the cell's record of this view. Another hit (an older selection's point) is marked at its
    /// value. The point is known by its values, which a gathered part's remap of the row leaves as they are.
    /// </summary>
    internal override (double Along, double Across) HitPlace(in GeomFrame.Axis x, in GeomFrame.Axis y, in Interaction.SeriesHit hit)
    {
        if (hit.Row < 0 || hit.X != _lastX || hit.Y != _lastY || _snapshot is not { } snapshot || _lastPosition >= snapshot.PointCount)
        {
            return base.HitPlace(x, y, hit);
        }

        Span<ResidentPoint> one = stackalloc ResidentPoint[1];
        snapshot.ReadBlock(_lastPosition, one);
        var screen = Screen(x, y, snapshot);
        screen.Enter(snapshot.ResidentCells[(int)one[0].Cell]);
        return screen.Place(one[0].X, one[0].Y);
    }

    /// <summary>Returns the box of the density's bin a hit of this part stands for, from the bin at its center (row R3c).</summary>
    internal override bool HitBin(in GeomFrame.Axis x, in GeomFrame.Axis y, in Interaction.SeriesHit hit, out PixelBox box)
    {
        box = default;
        if (!TryHitBin(x, y, hit, out var mapX, out var mapY, out var bin))
        {
            return false;
        }

        var (a0, a1) = (mapX.Pixel(bin.CornerX), mapX.Pixel(bin.CornerX + bin.ExtentX));
        var (c0, c1) = (mapY.Pixel(bin.CornerY), mapY.Pixel(bin.CornerY + bin.ExtentY));
        box = new PixelBox(Math.Min(a0, a1), Math.Max(a0, a1), Math.Min(c0, c1), Math.Max(c0, c1));
        return true;
    }

    /// <summary>
    /// Returns the range of the scale space of the density's bin a hit of this part stands for, from the bin at its center
    /// (design §6.4 "密度のクリック", Issue #471 Decisions 9 and 17): the bin drawn there, an ancestor's bin or a leaf's fill
    /// whole, as the snapshot's origin and differences from it.
    /// </summary>
    internal override bool HitBinRange(
        in GeomFrame.Axis x,
        in GeomFrame.Axis y,
        in Interaction.SeriesHit hit,
        out Interaction.ViewRange rangeX,
        out Interaction.ViewRange rangeY
    )
    {
        (rangeX, rangeY) = (default, default);
        if (!TryHitBin(x, y, hit, out _, out _, out var bin))
        {
            return false;
        }

        var snapshot = (_snapshot ?? _coarse)!;
        rangeX = new Interaction.ViewRange(snapshot.XRange.Origin, bin.CornerX, bin.CornerX + bin.ExtentX);
        rangeY = new Interaction.ViewRange(snapshot.YRange.Origin, bin.CornerY, bin.CornerY + bin.ExtentY);
        return true;
    }

    /// <summary>Finds the bin a density's hit of this part stands for, from its center, and the axes' maps of the snapshot it was drawn from.</summary>
    private bool TryHitBin(
        in GeomFrame.Axis x,
        in GeomFrame.Axis y,
        in Interaction.SeriesHit hit,
        out AxisMap mapX,
        out AxisMap mapY,
        out DensityBin bin
    )
    {
        (mapX, mapY, bin) = (default, default, default);
        var snapshot = _snapshot ?? _coarse;
        if (hit.Row >= 0 || !_drawsDensity || snapshot is null)
        {
            return false;
        }

        var transform = CartesianTransform.Create(x, y);
        mapX = new AxisMap(x, transform, ofX: true, snapshot.XRange.Origin, _categorical);
        mapY = new AxisMap(y, transform, ofX: false, snapshot.YRange.Origin);
        return TryBin(snapshot, mapX.DifferenceOfValue(hit.X), mapY.DifferenceOfValue(hit.Y), out bin);
    }

    /// <summary>
    /// Answers with the bin of the density drawn under the cursor (design §6.3 "密度で描いている層", Issue #471 Decisions 2
    /// and 10): a row of −1, the bin's center in data units, its points before their normalization, at a distance of 0,
    /// whatever the mode and the radius. A bin of no point, and a cursor outside the ranges, answer nothing.
    /// </summary>
    private void HitDensity(ref HitScan scan)
    {
        var snapshot = _snapshot ?? _coarse;
        if (snapshot is null)
        {
            return;
        }

        var transform = CartesianTransform.Create(scan.X, scan.Y);
        var x = new AxisMap(scan.X, transform, ofX: true, snapshot.XRange.Origin, _categorical);
        var y = new AxisMap(scan.Y, transform, ofX: false, snapshot.YRange.Origin);
        if (!TryBin(snapshot, x.DifferenceAt(scan.Along), y.DifferenceAt(scan.Across), out var bin))
        {
            return;
        }

        scan.Add(
            0,
            -1,
            x.ValueOf(bin.CornerX + (bin.ExtentX / 2)),
            y.ValueOf(bin.CornerY + (bin.ExtentY / 2)),
            0,
            derived: false,
            provisional: _missing || snapshot.IsProvisional || (Encoded && _codes is not { IsProvisional: false }),
            count: bin.Count,
            mean: bin.Mean
        );
    }

    /// <summary>
    /// Finds the bin the last recording drew at a point given as differences from the snapshot's origins (design §5.5.2
    /// "水準の選び方", row R3c): on a coarse snapshot, the level-8 cell of the coarse density; on a full one, the cell of the
    /// chosen level (or the leaf above it) that holds the point, read from its own tile or its deepest ancestor's as the
    /// recording reads it, or the cell as one fill. False outside the ranges and for a bin of no point.
    /// </summary>
    private bool TryBin(SpatialSnapshot snapshot, double dx, double dy, out DensityBin bin)
    {
        bin = default;
        if (!(dx >= snapshot.XRange.Lower && dx <= snapshot.XRange.Upper && dy >= snapshot.YRange.Lower && dy <= snapshot.YRange.Upper))
        {
            return false;
        }

        var (gx, gy) = snapshot.GridAt(dx, dy);
        const int Bins = DensityTiles.BinLevels;
        if (snapshot.Stage != SpatialStage.Full)
        {
            // The coarse grid: the cells of level 8, the grid's upper 8 bits on each axis.
            var (cx, cy) = (gx >> (32 - Bins), gy >> (32 - Bins));
            var count = snapshot.CoarseDensity[(int)((cy << Bins) + cx)];
            return count > 0 && Make(snapshot, SpatialCode.Interleave(cx, cy), Bins, count, out bin);
        }

        Span<SpatialCell> one = stackalloc SpatialCell[1];
        if (snapshot.GetCells(new SpatialRect(dx, dx, dy, dy), _tileLevel, one) == 0)
        {
            return false;
        }

        // The same walk as the recording's pieces (PlanPieces): the cell's own tile, or its deepest ancestor's.
        var cell = one[0];
        if (Painted is { } means)
        {
            return TryMean(snapshot, means, cell, gx, gy, out bin);
        }

        var tiles = snapshot.Tiles;
        for (var at = Math.Min(cell.Level, DensityMath.DeepestLevel); at >= 0 && tiles is not null; at--)
        {
            if (tiles.TryGetTile(cell.Code >> (2 * (cell.Level - at)), at, out var tile))
            {
                // A bin of a tile of level `at` is a cell of level at + 8: the grid's upper at + 8 bits.
                var shift = 32 - (at + Bins);
                var (bx, by) = (gx >> shift, gy >> shift);
                var count = tile[(int)(bx & (DensityTiles.Side - 1)), (int)(by & (DensityTiles.Side - 1))];
                return count > 0 && Make(snapshot, SpatialCode.Interleave(bx, by), at + Bins, (long)count, out bin);
            }
        }

        return Make(snapshot, cell.Code, cell.Level, cell.Count, out bin);
    }

    private static bool Make(SpatialSnapshot snapshot, ulong code, int level, long count, out DensityBin made, double? mean = null)
    {
        var (cornerX, cornerY, extentX, extentY) = snapshot.CellBox(code, level);
        made = new DensityBin(cornerX, cornerY, extentX, extentY, count, mean);
        return true;
    }

    /// <summary>
    /// Finds the bin of a density drawn from the encodings' tiles (row R3d2): the density tile's bin, with its points and the
    /// mean its color is of; or, where some point is not drawn, the bin of the means, whose drawn points are counted exactly,
    /// while those of a bin of the density are a share of them.
    /// </summary>
    private static bool TryMean(SpatialSnapshot snapshot, MeanTiles means, in SpatialCell cell, uint gx, uint gy, out DensityBin bin)
    {
        const int Bins = DensityTiles.BinLevels;
        for (var at = Math.Min(cell.Level, DensityMath.DeepestLevel); at >= 0; at--)
        {
            if (!means.TryGetPainted(cell.Code >> (2 * (cell.Level - at)), at, out var tile))
            {
                continue;
            }

            var shift = 32 - (at + Bins);
            var (x, y) = ((int)((gx >> shift) & (DensityTiles.Side - 1)), (int)((gy >> shift) & (DensityTiles.Side - 1)));
            var (mean, drawn) = tile.MeanAt(x, y);
            var level = at + (tile.CountsAll ? Bins : tile.MeanLevels);
            var count = tile.CountsAll ? (long)tile.CountAt(x, y) : (long)drawn;
            if (count <= 0)
            {
                break;
            }

            return Make(
                snapshot,
                SpatialCode.Interleave(gx >> (32 - level), gy >> (32 - level)),
                level,
                count,
                out bin,
                double.IsNaN(mean) ? null : mean
            );
        }

        bin = default;
        return false;
    }

    // The screen of a hit test: the record's map of each axis, as the recording makes it for the same frame.
    private DrawnScreen Screen(in GeomFrame.Axis x, in GeomFrame.Axis y, SpatialSnapshot snapshot)
    {
        var transform = CartesianTransform.Create(x, y);
        return new DrawnScreen(
            new AxisMap(x, transform, ofX: true, snapshot.XRange.Origin, _categorical),
            new AxisMap(y, transform, ofX: false, snapshot.YRange.Origin)
        );
    }

    internal override Color HitColor(int series) => (((PointLayerSpec)Spec).Color ?? SeriesColor) with { A = 255 };

    /// <summary>
    /// Gets a value indicating whether the part highlights a selection, which it does (design §6.4 "生の点の強調", "密度の強調",
    /// row R3c): its runs and its density's tiles name the region of the panel's selection, whose outside the shaders fade.
    /// </summary>
    internal override bool HighlightsSelection => true;

    /// <summary>Gives back the snapshot, lets its pages go, and disposes the index.</summary>
    public override void Release()
    {
        // The encodings before their columns, and before the index's snapshots they borrow go back.
        _encodings?.Dispose();
        _encodings = null;
        _next?.Release();
        _next = null;
        Drop();
        DropCoarse();
        _index?.Dispose();
        _index = null;
        _started?.TrySetResult(null);
    }

    /// <summary>
    /// Returns the rows of the part a selection holds, found through its index on the workers (design §6.4 "行の集合" and
    /// "索引ができる前の行の集合", Issue #471 Decisions 4 and 13): from the full snapshot drawn, at once while a new one is
    /// built; before the first is full, once it is, so that the rows are exact. Points answer by their values, whatever is
    /// drawn. A part released before its index ends answers no rows.
    /// </summary>
    internal override ValueTask<Interaction.RowSelection> SelectRows(SelectionQuery query)
    {
        var length = Rows.EndIn(((PointLayerSpec)Spec).X.Column.Length);
        if (_snapshot is { } drawn && drawn.TryAddReference())
        {
            return Select(drawn, query, length);
        }

        return SelectWhenFull(query, length);
    }

    private static async ValueTask<Interaction.RowSelection> Select(SpatialSnapshot snapshot, SelectionQuery query, long length)
    {
        try
        {
            return await SpatialSelection.Select(snapshot, query.Selection, length, query.Pool).ConfigureAwait(false);
        }
        finally
        {
            snapshot.Release();
        }
    }

    private async ValueTask<Interaction.RowSelection> SelectWhenFull(SelectionQuery query, long length)
    {
        var index = _index ?? await (_started ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.ConfigureAwait(false);
        if (index is null)
        {
            return Interaction.RowSelection.Empty;
        }

        SpatialSnapshot snapshot;
        try
        {
            // The first build's end: its snapshot is full. A build that fails throws its exception here.
            await index.Completion.ConfigureAwait(false);
            snapshot = index.Acquire();
        }
        catch (ObjectDisposedException)
        {
            // The part was released: its layer is drawn no more.
            return Interaction.RowSelection.Empty;
        }

        return await Select(snapshot, query, length).ConfigureAwait(false);
    }

    // The rows a part reads: its run of its columns.
    private static long RowCount(PointLayerSpec spec, RowRange rows) => Math.Max(0, rows.EndIn(spec.X.Column.Length) - rows.Start);

    private void DropCoarse()
    {
        if (_coarse is { } coarse)
        {
            _cache?.ForgetDensity(coarse);
            coarse.Release();
            _coarse = null;
        }

        // The blocks' largest counts stay for the next coarse snapshot; the reference to the released one does not.
        _coarseBlocksOf = null;
    }

    /// <summary>
    /// Scans the part before any layer of the frame records (design §5.5.2 "`Auto` の切り替え", Issue #472's decision of
    /// 2026-11-22), once a frame, in the panel's context: on a coarse snapshot, the coarse density's piece; on a full one,
    /// the upper counts of the view and of the bands beside it on a clamping axis (<see cref="CountView"/>) and the density's
    /// pieces and their top, for <see cref="PointDraw.Auto"/>, and one walk
    /// over the resident cells, which finds the cells whose points the view draws and the estimate of the largest bin from
    /// them. The largest bin is the pieces' top once the tiles have come, and the estimate before. A
    /// <see cref="PointDraw.Points"/> layer plans no piece and a <see cref="PointDraw.Density"/> one walks no cell.
    /// </summary>
    internal override void Scan(RecordContext context)
    {
        var point = (PointLayerSpec)Spec;
        (_scanFrame, _scanFull, _scanCount, _largestBin, _estimate, _needed) = (context.Images.Stage, false, 0, 0, 0, 0);
        (_scanInView, _scanCorner, _scanEdge) = (0, 0, 0);
        _polar = context.Polar;
        _ = PollEncodings(Colors, Sizes);
        var diameter = Diameters(context.Scale).Greatest;
        _switch.Enter(context, point);
        (_pieceCount, _top, _visibleCount) = (0, 0, 0);
        var snapshot = _snapshot ?? _coarse;
        if (snapshot is null)
        {
            return;
        }

        var x = AxisMap.Of(context, ofX: true, snapshot.XRange.Origin, _categorical);
        var y = AxisMap.Of(context, ofX: false, snapshot.YRange.Origin);
        if (_polar)
        {
            // A polar part has no density (design §5.5.2 "索引の道の polar", row R3e2): its coarse snapshot plans no piece,
            // and its full one only walks the cells, whatever its drawing.
            if (snapshot.Stage == SpatialStage.Full)
            {
                _scanFull = true;
                ScanPolarCells(snapshot.ResidentCells, x, y, diameter, context.PolarMap);
                _needed = NeededOf(snapshot, snapshot.ResidentCells, _visible.AsSpan(0, _visibleCount), PointBytes);
            }

            return;
        }

        var (_, _, rangeX, rangeY) = snapshot.CellBox(0, 0);
        _tileLevel = DensityMath.TileLevel(rangeX * x.PerUnit, rangeY * y.PerUnit);
        if (snapshot.Stage != SpatialStage.Full)
        {
            _top = PlanCoarse(snapshot, x, y, rangeX, rangeY);
            return;
        }

        _scanFull = true;
        var view = new SpatialRect(x.Low, x.High, y.Low, y.High);
        if (point.Draw != PointDraw.Points)
        {
            _top = PlanPieces(snapshot, view, x, y);
        }

        // A Points layer counts its view too: its predicted time is a term of the estimate of the clock's ratio (design
        // §5.5.2 "比を取るフレーム", Issue #806 Decision 6).
        if (point.Draw != PointDraw.Density)
        {
            CountView(snapshot, view, x, y, rangeX, rangeY);
            var binArea = DensityMath.BinArea(Math.ScaleB(rangeX, -_tileLevel), Math.ScaleB(rangeY, -_tileLevel), x.PerUnit, y.PerUnit);
            ScanCells(snapshot.ResidentCells, x, y, diameter, binArea);
            _needed = NeededOf(snapshot, snapshot.ResidentCells, _visible.AsSpan(0, _visibleCount), PointBytes);
        }

        // The largest bin: an Auto layer's is the pieces' top once the tiles have come; a Points layer plans no piece, so
        // its is the estimate from the resident cells (Issue #806 Decision 6).
        _largestBin =
            point.Draw == PointDraw.Density ? 0
            : point.Draw == PointDraw.Points || snapshot.Tiles is null ? _estimate
            : _top;
    }

    /// <summary>
    /// Counts the points the part draws as raw points (design §5.5.2 "クランプする軸" "数え方", Issue #712): the view at the
    /// level whose cells are about a physical pixel wide, and on each clamping axis the two bands from the view's ends to the
    /// data's, the view's span on the other axis, each at <see cref="DensityMath.BandLevel"/>, so that the work stays
    /// bounded by the view's pixels however deep the zoom.
    /// </summary>
    private void CountView(SpatialSnapshot snapshot, in SpatialRect view, in AxisMap x, in AxisMap y, double rangeX, double rangeY)
    {
        var level = DensityMath.PixelLevel(rangeX * x.PerUnit, rangeY * y.PerUnit);
        var count = snapshot.Count(view, level);
        _scanInView = count.Inside + count.Touching;
        long edge = 0;
        var inside = count.Inside;
        if (x.Clamps)
        {
            var pixels = x.PerUnit * (view.XMax - view.XMin);
            var (lower, upper) = (snapshot.XRange.Lower, snapshot.XRange.Upper);
            if (lower < view.XMin)
            {
                var band = snapshot.Count(
                    new SpatialRect(lower, Math.BitDecrement(view.XMin), view.YMin, view.YMax),
                    DensityMath.BandLevel(pixels, rangeX, view.XMin - lower, level)
                );
                (edge, inside) = (edge + band.Inside + band.Touching, inside + band.Inside);
            }

            if (upper > view.XMax)
            {
                var band = snapshot.Count(
                    new SpatialRect(Math.BitIncrement(view.XMax), upper, view.YMin, view.YMax),
                    DensityMath.BandLevel(pixels, rangeX, upper - view.XMax, level)
                );
                (edge, inside) = (edge + band.Inside + band.Touching, inside + band.Inside);
            }
        }

        if (y.Clamps)
        {
            var pixels = y.PerUnit * (view.YMax - view.YMin);
            var (lower, upper) = (snapshot.YRange.Lower, snapshot.YRange.Upper);
            if (lower < view.YMin)
            {
                var band = snapshot.Count(
                    new SpatialRect(view.XMin, view.XMax, lower, Math.BitDecrement(view.YMin)),
                    DensityMath.BandLevel(pixels, rangeY, view.YMin - lower, level)
                );
                (edge, inside) = (edge + band.Inside + band.Touching, inside + band.Inside);
            }

            if (upper > view.YMax)
            {
                var band = snapshot.Count(
                    new SpatialRect(view.XMin, view.XMax, Math.BitIncrement(view.YMax), upper),
                    DensityMath.BandLevel(pixels, rangeY, upper - view.YMax, level)
                );
                (edge, inside) = (edge + band.Inside + band.Touching, inside + band.Inside);
            }
        }

        // Both axes clamping draw every point: what is in neither the view nor a band lies outside on both axes, at a corner.
        var both = x.Clamps && y.Clamps;
        _scanEdge = edge;
        _scanCorner = both ? Math.Max(0, snapshot.PointCount - inside) : 0;
        _scanCount = both ? snapshot.PointCount : _scanInView + edge;
    }

    /// <summary>
    /// Takes the last scan as this frame's (design §5.5.2 "予算", Issue #636): its count, its largest bin, its needed bytes,
    /// its pieces, and the cells it found stand, and the layer enters the frame's budget with them.
    /// </summary>
    internal override void Carry(RecordContext context)
    {
        _scanFrame = context.Images.Stage;
        _switch.Enter(context, (PointLayerSpec)Spec);
    }

    /// <summary>
    /// Returns whether the drawing the frame chose differs from the one the last recording drew. A part with no full snapshot
    /// draws its coarse density when it has one and nothing when it has none, whatever the choice (<see cref="PlanDensity"/>).
    /// </summary>
    internal override bool DrawingChanged(RecordContext context)
    {
        if (_snapshot is null)
        {
            return (_coarse is not null && !_polar) != _drawsDensity;
        }

        // A Points layer over the budget draws again at a new step (design §5.5.2 "`Points` と予算").
        var point = (PointLayerSpec)Spec;
        var density = _switch.Choose(context, point);
        return density != _drawsDensity || (!density && StepOf(point) != _drawnStep);
    }

    /// <summary>
    /// Walks the resident cells once (design §5.5.2 "見えるブロックだけを描く", "密度タイルが付く前", "セルの表"): writes each
    /// cell's record of the view, keeps the positions of those that reach into the view widened by a marker's reach, whose
    /// points the recording draws, and takes the estimate of the largest bin, the greatest "points over the area on the
    /// screen" of the cells that touch the view itself, a cell smaller than a bin of the chosen level divided by the bin's
    /// area.
    /// </summary>
    private void ScanCells(ReadOnlySpan<ResidentCell> cells, in AxisMap x, in AxisMap y, float diameter, double binArea)
    {
        if (_visible.Length < cells.Length)
        {
            _visible = new int[Math.Max(cells.Length, _visible.Length * 2)];
            _records = new ResidentCellRecord[_visible.Length];
        }

        // A cell outside the view by less than a marker's reach has markers that cover pixels in it (design §5.5.2 "ページ"):
        // the reach of the vertex shader's box, half the diameter and half a pixel, in units of each axis.
        var reach = (diameter / 2) + 0.5;
        var (reachX, reachY) = (x.UnitsOf(reach), y.UnitsOf(reach));

        // A panel under a pixel wide or high is not scanned (PlotGuides.Empty: the plan records the background alone, and
        // a figure's cells under a pixel draw nothing), so PerUnit is positive here; the estimate is still 0 rather than NaN
        // or infinite for an area that is 0, NaN, or past a double (DensityMath.CellEstimate).
        var (estimate, count) = (0.0, 0);
        for (var c = 0; c < cells.Length; c++)
        {
            ref readonly var cell = ref cells[c];
            var (baseX, pixelX, scaleX) = x.Place(cell.CornerX, cell.ExtentX);
            var (baseY, pixelY, scaleY) = y.Place(cell.CornerY, cell.ExtentY);
            _records[c] = new ResidentCellRecord(baseX, baseY, pixelX, pixelY, scaleX, scaleY);
            if (x.Sees(cell.CornerX, cell.ExtentX, reachX) && y.Sees(cell.CornerY, cell.ExtentY, reachY))
            {
                _visible[count++] = c;
            }

            if (x.Touches(cell.CornerX, cell.ExtentX) && y.Touches(cell.CornerY, cell.ExtentY))
            {
                estimate = Math.Max(estimate, DensityMath.CellEstimate(cell.Count, cell.ExtentX, cell.ExtentY, x.PerUnit, y.PerUnit, binArea));
            }
        }

        (_visibleCount, _estimate) = (count, estimate);
    }

    /// <summary>
    /// Walks the resident cells of a polar panel once (design §5.5.2 "索引の道の polar" "セルを間引かない", "ρ", row R3e2):
    /// writes each cell's record of the view, its angle axis's base pixel wrapped into [0, L) unless the axis clamps
    /// (<see cref="AxisMap.Of"/>); keeps the cells whose points the recording draws, every cell whose box reaches the radius
    /// pixels drawn widened by a marker's reach, whatever its angle; and takes the load of the time step: n, the points of
    /// the cells drawn, and ρ, the greatest density in the ring (<see cref="DensityMath.SectorDensity"/>, Issue #806
    /// Decision 14) of the cells that touch [0, R − r0] without the reach (Decision 7).
    /// </summary>
    private void ScanPolarCells(ReadOnlySpan<ResidentCell> cells, in AxisMap x, in AxisMap y, float diameter, in PolarTransform polar)
    {
        if (_visible.Length < cells.Length)
        {
            _visible = new int[Math.Max(cells.Length, _visible.Length * 2)];
            _records = new ResidentCellRecord[_visible.Length];
        }

        if (_turns.Length < cells.Length)
        {
            _turns = new ResidentCellTurn[Math.Max(cells.Length, _turns.Length * 2)];
        }

        var reach = (diameter / 2) + 0.5;
        var (angle, radius) = polar.ThetaIsX ? (x, y) : (y, x);
        var reachRadius = radius.UnitsOf(reach);
        var (count, points, rho) = (0, 0L, 0.0);
        for (var c = 0; c < cells.Length; c++)
        {
            ref readonly var cell = ref cells[c];
            var (baseX, pixelX, scaleX) = x.Place(cell.CornerX, cell.ExtentX);
            var (baseY, pixelY, scaleY) = y.Place(cell.CornerY, cell.ExtentY);
            _records[c] = new ResidentCellRecord(baseX, baseY, pixelX, pixelY, scaleX, scaleY);
            var (angleCorner, angleExtent, radiusCorner, radiusExtent) = polar.ThetaIsX
                ? (cell.CornerX, cell.ExtentX, cell.CornerY, cell.ExtentY)
                : (cell.CornerY, cell.ExtentY, cell.CornerX, cell.ExtentX);

            // The turn by the scale in double: the record's float scale is off by up to 2^-24 of itself, which a turn of it
            // would carry over every turn it takes out.
            _turns[c] = ResidentCellTurn.Of(angle.PerUnit * angleExtent / SpatialSnapshot.CellUnits, angle.Turn);
            if (radius.Sees(radiusCorner, radiusExtent, reachRadius))
            {
                _visible[count++] = c;
                points += cell.Count;
            }

            if (radius.Touches(radiusCorner, radiusExtent))
            {
                var (c0, c1) = (radius.Pixel(radiusCorner), radius.Pixel(radiusCorner + radiusExtent));
                rho = Math.Max(
                    rho,
                    DensityMath.SectorDensity(cell.Count, Math.Abs(angleExtent * angle.PerUnit), Math.Min(c0, c1), Math.Max(c0, c1), polar)
                );
            }
        }

        (_visibleCount, _scanCount, _largestBin) = (count, points, rho);
    }

    /// <summary>
    /// Returns the bytes of the pages that hold a block of the cells the recording draws (design §5.5.2 "予算"): each page's
    /// whole contents, 12 bytes a point and 4 more for its code in a layer that has them (row R3d2), once, as the residency
    /// cache holds pages whole. The cells come in the copy's order, so their pages do too.
    /// </summary>
    internal static long NeededOf(SpatialSnapshot snapshot, ReadOnlySpan<ResidentCell> cells, ReadOnlySpan<int> visible, int pointBytes)
    {
        var (bytes, counted) = (0L, -1L);
        foreach (var c in visible)
        {
            ref readonly var cell = ref cells[c];
            if (cell.Count <= 0)
            {
                continue;
            }

            var last = (cell.First + cell.Count - 1) / PointPages.PagePoints;
            for (var page = Math.Max(counted + 1, cell.First / PointPages.PagePoints); page <= last; page++)
            {
                bytes += (long)PointPages.PointsOf(snapshot, (int)page) * pointBytes;
            }

            counted = Math.Max(counted, last);
        }

        return bytes;
    }

    // The bytes of a point's pages: counted whole from the first frame, before the encodings are there.
    private int PointBytes => PointPages.PointBytes + (Encoded ? PointPages.CodeBytes : 0);

    /// <summary>
    /// Sets whether the part draws a density this frame, and returns the top of its pieces, for the top of the scale: 0
    /// when it draws none. A part on its coarse snapshot draws the coarse density whatever the layer's drawing, unless it is
    /// polar: a polar part draws no density, and nothing before its first full snapshot (row R3e2).
    /// </summary>
    internal double PlanDensity(bool density)
    {
        _drawsDensity = !_polar && (_snapshot is null ? _coarse is not null : density);
        return _drawsDensity ? _top : 0;
    }

    /// <summary>
    /// Plans the coarse snapshot's one piece (design §5.5.2 "索引ができるまで"): the level-8 counts, drawn as the root's tile.
    /// Returns the largest normalized count of the blocks of 16 × 16 of its bins that the view touches (design §5.5.2 "最大の
    /// ビン", Issue #572), from the blocks' largest counts, made once a coarse snapshot.
    /// </summary>
    private double PlanCoarse(SpatialSnapshot snapshot, in AxisMap x, in AxisMap y, double rangeX, double rangeY)
    {
        Add(new DensityPiece(0, 0, 0, 0, 0));
        if (!ReferenceEquals(_coarseBlocksOf, snapshot))
        {
            // Row by row, a block's 16 bins of the row at a time, as DensityBuilder.Pack makes a tile's.
            _coarseBlocks ??= new ulong[DensityTiles.BlockCount];
            Array.Clear(_coarseBlocks);
            var counts = snapshot.CoarseDensity;
            for (var binY = 0; binY < DensityTiles.Side; binY++)
            {
                var row = counts.Slice(binY * DensityTiles.Side, DensityTiles.Side);
                var blockRow = _coarseBlocks.AsSpan(binY / DensityTiles.BlockSide * DensityTiles.BlocksPerSide, DensityTiles.BlocksPerSide);
                for (var bx = 0; bx < DensityTiles.BlocksPerSide; bx++)
                {
                    var most = blockRow[bx];
                    foreach (var count in row.Slice(bx * DensityTiles.BlockSide, DensityTiles.BlockSide))
                    {
                        most = Math.Max(most, (ulong)Math.Max(0, count));
                    }

                    blockRow[bx] = most;
                }
            }

            _coarseLargest = 0;
            foreach (var most in _coarseBlocks)
            {
                _coarseLargest = Math.Max(_coarseLargest, most);
            }

            _coarseBlocksOf = snapshot;
        }

        var (cornerX, cornerY, _, _) = snapshot.CellBox(0, 0);
        var largest = new DensityTile(default, sizeof(ulong), _coarseLargest, _coarseBlocks).LargestInBox(
            cornerX,
            cornerY,
            rangeX,
            rangeY,
            new SpatialRect(x.Low, x.High, y.Low, y.High)
        );
        return DensityMath.Normalized(largest, DensityMath.BinArea(rangeX, rangeY, x.PerUnit, y.PerUnit));
    }

    /// <summary>
    /// Plans the part's density for the frame on a full snapshot (design §5.5.2 "水準の選び方", "広さで正規化する"): a piece
    /// for each cell of the view at the chosen level, from the cell's tile, its deepest ancestor's, or one fill. Returns the
    /// largest normalized count of the pieces.
    /// </summary>
    private double PlanPieces(SpatialSnapshot snapshot, in SpatialRect rect, in AxisMap x, in AxisMap y)
    {
        var level = _tileLevel;
        var top = 0.0;
        var found = snapshot.GetCells(rect, level, _cells);
        if (found > _cells.Length)
        {
            _cells = new SpatialCell[Math.Max(found, _cells.Length * 2)];
            found = snapshot.GetCells(rect, level, _cells);
        }

        var tiles = snapshot.Tiles;
        var painted = Painted;
        foreach (ref readonly var cell in _cells.AsSpan(0, found))
        {
            // The cell's own tile, or its deepest ancestor's: the ancestor's bins hold the cell's points too.
            var drawn = false;
            for (var at = Math.Min(cell.Level, DensityMath.DeepestLevel); at >= 0 && tiles is not null; at--)
            {
                var code = cell.Code >> (2 * (cell.Level - at));
                var tile = default(DensityTile);
                var means = default(PaintedTile);
                if (painted is null ? tiles.TryGetTile(code, at, out tile) : painted.TryGetPainted(code, at, out means))
                {
                    // The largest bin of the part of the tile the piece draws in view: the cell's box (a part of an
                    // ancestor's tile) cut to the view, widened to blocks of 16 bins (design §5.5.2 "最大のビン", Issue #572).
                    // The view's ends are ordered whatever the axis's direction (AxisMap.Low and High).
                    Add(new DensityPiece(cell.Code, cell.Level, code, at, 0));
                    var (tileCornerX, tileCornerY, tileX, tileY) = snapshot.CellBox(code, at);
                    var (cellX, cellY, cellExtentX, cellExtentY) = snapshot.CellBox(cell.Code, cell.Level);
                    var part = new SpatialRect(
                        Math.Max(rect.XMin, cellX),
                        Math.Min(rect.XMax, cellX + cellExtentX),
                        Math.Max(rect.YMin, cellY),
                        Math.Min(rect.YMax, cellY + cellExtentY)
                    );
                    var largest = painted is null
                        ? tile.LargestInBox(tileCornerX, tileCornerY, tileX, tileY, part)
                        : means.LargestInBox(tileCornerX, tileCornerY, tileX, tileY, part);
                    top = Math.Max(top, DensityMath.Normalized(largest, DensityMath.BinArea(tileX, tileY, x.PerUnit, y.PerUnit)));
                    drawn = true;
                    break;
                }
            }

            if (!drawn)
            {
                // No tile above: the cell's points as one fill, normalized by the cell's area on the screen.
                var (_, _, cellX, cellY) = snapshot.CellBox(cell.Code, cell.Level);
                var count = DensityMath.Normalized(cell.Count, Math.Abs(cellX * x.PerUnit * cellY * y.PerUnit));
                Add(new DensityPiece(cell.Code, cell.Level, 0, -1, count));
                top = Math.Max(top, count);
            }
        }

        return top;
    }

    private void Add(in DensityPiece piece)
    {
        if (_pieceCount == _pieces.Length)
        {
            Array.Resize(ref _pieces, _pieces.Length * 2);
        }

        _pieces[_pieceCount++] = piece;
    }

    /// <summary>
    /// Records the part's density (design §5.5.2 "描き方"): each piece through the image command, its tile's face read over
    /// the cell's part with the count normalized to a bin of the chosen level; or one rectangle of a fill's color. A face not
    /// on the GPU yet leaves the frame provisional.
    /// </summary>
    private void RecordDensity(RecordContext context, PointLayerSpec point)
    {
        var top = _panel.Top;
        if (_pieceCount == 0 || !(top > 0))
        {
            return;
        }

        var snapshot = (_snapshot ?? _coarse)!;
        var x = new AxisMap(context.X, context.Transform, ofX: true, snapshot.XRange.Origin, _categorical);
        var y = new AxisMap(context.Y, context.Transform, ofX: false, snapshot.YRange.Origin);
        var color = point.Color ?? SeriesColor;
        if (Composited)
        {
            AddDensity(context, snapshot, x, y, color);
            return;
        }

        if (point.DensityMap is null && !ByMean && (_ramp is null || _rampColor != color))
        {
            (_ramp, _rampColor) = (DensityMath.Ramp(color), color);
        }

        // The colors of the means are the color scale's; else the counts go through the density's map or the layer's color.
        var byMean = ByMean;
        var map = byMean ? Colors!.Map! : point.DensityMap ?? _ramp!;
        var table = TableOf(context, map);
        foreach (ref readonly var piece in _pieces.AsSpan(0, _pieceCount))
        {
            if (piece.TileLevel < 0)
            {
                var (cornerX, cornerY, extentX, extentY) = snapshot.CellBox(piece.CellCode, piece.CellLevel);

                // A fill: its color from the normalized count on the CPU, the same position the shader would take.
                var t = DensityMath.Position(point.DensityNorm, piece.Count, top);
                var fill = map.Map(t);
                fill = fill with { A = (byte)Math.Round(fill.A * point.Opacity) };
                if (fill.A > 0)
                {
                    context.DrawHighlighted(x.Pixel(cornerX), x.Pixel(cornerX + extentX), y.Pixel(cornerY), y.Pixel(cornerY + extentY), fill);
                }

                continue;
            }

            var slot = SlotOf(context, snapshot, piece);
            if (slot < 0)
            {
                continue;
            }

            var tileRecord = TileRecord(context, snapshot, piece, slot, x, y, out var area);
            var (kind, constant, high) = DensityMath.Paint(point.DensityNorm, top, area);
            var record = tileRecord with
            {
                Flags = (kind << 2) | ImageInstance.ZeroTransparent | (byMean ? ReverseFlag : 0),
                Table = (uint)table,
                Constant = constant,
                Low = 0,
                High = high,
                Opacity = (float)point.Opacity,
                Highlight = (uint)context.Highlight,
            };
            context.List.DrawImage(record, byMean ? ImagePlan.MeanPageOf(slot) : ImagePlan.PageOf(rgba: false, slot));
        }
    }

    // The bit of a face of means that reads the color table turned round, as an image's reversed scale.
    private uint ReverseFlag => Colors!.Inner!.Reverse ? ImageInstance.Reversed : 0;

    /// <summary>
    /// Adds the part's density to the sums (design §5.5.2 "行 R3d1 のカテゴリの密度の合成"): each piece's points a square
    /// physical pixel in the part's color, a fill's too, by the pixels whose centers lie in the cell. A part of colors of numbers
    /// adds each bin in the color of its mean (row R3d2), and has no fill: its root always has a tile.
    /// </summary>
    private void AddDensity(RecordContext context, SpatialSnapshot snapshot, in AxisMap x, in AxisMap y, Color color)
    {
        var table = ByMean ? TableOf(context, Colors!.Map!) : -1;
        foreach (ref readonly var piece in _pieces.AsSpan(0, _pieceCount))
        {
            if (piece.TileLevel < 0)
            {
                if (!(piece.Count > 0))
                {
                    continue;
                }

                var (cornerX, cornerY, extentX, extentY) = snapshot.CellBox(piece.CellCode, piece.CellLevel);
                var fill = new ImageInstance
                {
                    Origin = DensityMath.Screen(x.Pixel(cornerX), y.Pixel(cornerY), context.Flipped),
                    AlongU = DensityMath.Screen(x.PerUnit * extentX, 0, context.Flipped),
                    AlongV = DensityMath.Screen(0, y.PerUnit * extentY, context.Flipped),
                    Range = new Vector4(0, 0, 1, 1),
                    Flags = ImageInstance.NoTile,
                };
                context.List.AddDensity(fill.OfDensity(color, (float)piece.Count), page: 0);
            }
            else
            {
                var slot = SlotOf(context, snapshot, piece);
                if (slot < 0)
                {
                    continue;
                }

                var tile = TileRecord(context, snapshot, piece, slot, x, y, out var area).OfDensity(color, (float)DensityMath.Normalized(1, area));
                if (table >= 0)
                {
                    context.List.AddDensity(tile with { Flags = tile.Flags | ReverseFlag, Table = (uint)table }, ImagePlan.MeanPageOf(slot));
                }
                else
                {
                    context.List.AddDensity(tile, ImagePlan.PageOf(rgba: false, slot));
                }
            }

            // The colors of a map are opaque here: their own alpha is in the sums.
            _panel.Added(table >= 0 ? color with { A = 255 } : color);
        }
    }

    /// <summary>
    /// Records the resolve of what the layer's parts added in the panel, or nothing when none did (design §5.5.2
    /// "行 R3d1 のカテゴリの密度の合成"). A layer split by its shapes alone may have a <see cref="PointLayerSpec.DensityMap"/>, which the
    /// sum is then read in.
    /// </summary>
    internal void ResolveDensity(RecordContext context)
    {
        if (_panel.Alpha < 0)
        {
            return;
        }

        var point = (PointLayerSpec)Spec;
        var table = point.DensityMap is { } map ? TableOf(context, map) : -1;
        var opacity = table < 0 ? point.Opacity * _panel.Alpha / 255 : point.Opacity;
        context.List.ResolveDensity(new DensityResolve(point.DensityNorm, (float)opacity, table, context.Highlight));
        _panel.Resolved();
    }

    /// <summary>Returns the row of the color table of a map, or throws when the frame has no row left.</summary>
    private int TableOf(RecordContext context, ColorMap map)
    {
        var table = context.Images.Table(map);
        return table >= 0
            ? table
            : throw new InvalidOperationException(
                $"Layer {Index} draws its points or their density with a color map past the {ResidencyCache.MaxColorTables} the backend holds in one frame (design §5.2)."
            );
    }

    /// <summary>
    /// Returns the slot of a piece's tile, or −1 for a tile the snapshot no longer has or one not on the GPU yet, which leaves
    /// the frame provisional.
    /// </summary>
    private int SlotOf(RecordContext context, SpatialSnapshot snapshot, in DensityPiece piece)
    {
        int slot;
        if (Painted is { } means)
        {
            if (!means.TryGetPainted(piece.TileCode, piece.TileLevel, out var painted))
            {
                return -1;
            }

            slot = context.Images.RequestPainted(_codes!, piece.TileLevel, piece.TileCode, painted, ByMean);
        }
        else if (snapshot.Stage == SpatialStage.Full)
        {
            if (snapshot.Tiles is not { } tiles || !tiles.TryGetTile(piece.TileCode, piece.TileLevel, out var tile))
            {
                return -1;
            }

            slot = context.Images.RequestDensity(snapshot, piece.TileLevel, piece.TileCode, tile);
        }
        else
        {
            slot = context.Images.RequestCoarseDensity(snapshot);
        }

        _missing |= slot < 0;
        return slot;
    }

    /// <summary>Returns the place of a piece's tile on the target and in its slot, and the area of the tile's bins on the screen.</summary>
    private ImageInstance TileRecord(
        RecordContext context,
        SpatialSnapshot snapshot,
        in DensityPiece piece,
        int slot,
        in AxisMap x,
        in AxisMap y,
        out double area
    )
    {
        // The cell drawn in bins of the chosen level: 256 · 2^(level − cell level) a side, read from the tile's face
        // at its own scale, an ancestor's 2^(level − tile level) of them a face texel.
        var level = _tileLevel;
        var bins = (double)(1 << DensityTiles.BinLevels);
        var (cornerX, cornerY, extentX, extentY) = snapshot.CellBox(piece.CellCode, piece.CellLevel);
        var side = bins * Math.Pow(2, level - piece.CellLevel);
        var (tileX, tileY, tileExtentX, tileExtentY) = snapshot.CellBox(piece.TileCode, piece.TileLevel);
        area = DensityMath.BinArea(tileExtentX, tileExtentY, x.PerUnit, y.PerUnit);
        return new ImageInstance
        {
            Origin = DensityMath.Screen(x.Pixel(cornerX), y.Pixel(cornerY), context.Flipped),
            AlongU = DensityMath.Screen(x.PerUnit * extentX / side, 0, context.Flipped),
            AlongV = DensityMath.Screen(0, y.PerUnit * extentY / side, context.Flipped),
            Range = new Vector4(0, 0, (float)side, (float)side),
            SampleOrigin = new Vector2((float)((cornerX - tileX) / tileExtentX * bins), (float)((cornerY - tileY) / tileExtentY * bins)),
            SampleScale = (float)Math.Pow(2, piece.TileLevel - level),
            Slice = (uint)(slot % ResidencyCache.PageSlots),
        };
    }

    private void DropCodes()
    {
        if (_codes is { } codes)
        {
            _cache?.Points.Forget(codes);
            _cache?.ForgetDensity(codes);
            codes.Release();
            _codes = null;
        }
    }

    // Lets go of the snapshot and of the encodings of its points.
    private void Drop()
    {
        DropCodes();
        if (_snapshot is { } snapshot)
        {
            _cache?.Points.Forget(snapshot);
            _cache?.ForgetDensity(snapshot);
            snapshot.Release();
            _snapshot = null;
            (_lastX, _lastY, _lastPosition) = (double.NaN, double.NaN, -1);
        }
    }

    /// <summary>
    /// A run of blocks that follow one another in a page, from and to points of the page's whole order, recorded when the
    /// next range does not touch it (design §5.5.2 "見えるブロックだけを描く", "`Points` と予算" "描く"). A page that is not on
    /// the GPU yet is recorded too, with no slot, and draws nothing: the list and the backend's steps grow to what the view
    /// asks for in its first frame, not later as its pages arrive.
    /// </summary>
    private struct PageRun(int block, int step, int perHalving)
    {
        public long Page = -1;
        public int Slot = -1;
        public int Held;

        // The slot of the page's codes and the step it holds them at; −1 and the points' step for a run without them.
        public int CodeSlot = -1;
        public int CodeHeld;
        public int Points;
        public int From;
        public int To;

        /// <summary>
        /// Records the run: in one call when the page holds the step it draws, the layer's or a shorter one, since the kept
        /// points of the blocks follow one another in its buffer; block by block when the page holds more points than the
        /// layer's step draws of each. A run with codes draws the points that both pages hold, and nothing without either.
        /// </summary>
        public readonly void Draw(RenderList list, in ResidentMarkerRun style)
        {
            if (To <= From)
            {
                return;
            }

            var (first, last) = (From / block, (To - 1) / block);
            var kept = PointPages.Kept(block, Held, perHalving);
            var codesKept = PointPages.Kept(block, CodeHeld, perHalving);
            var drawn = Math.Max(step, Math.Max(Held, CodeHeld));
            if (Held == drawn && CodeHeld == drawn)
            {
                var count = ((last - first) * kept) + PointPages.Kept(Math.Min(block, Points - (last * block)), drawn, perHalving);
                Draw(list, style, first * kept, first * codesKept, count);
                return;
            }

            for (var b = first; b <= last; b++)
            {
                Draw(list, style, b * kept, b * codesKept, PointPages.Kept(Math.Min(block, Points - (b * block)), drawn, perHalving));
            }
        }

        private readonly void Draw(RenderList list, in ResidentMarkerRun style, int first, int firstCode, int count)
        {
            if (count <= 0)
            {
                return;
            }

            if (!style.Codes.Drawn)
            {
                list.DrawResidentMarkers(style with { Slot = Slot, First = first, Count = count });
                return;
            }

            var there = Slot >= 0 && CodeSlot >= 0;
            list.DrawResidentMarkers(
                style with
                {
                    Slot = there ? Slot : -1,
                    First = first,
                    Count = count,
                    Codes = style.Codes with { Slot = there ? CodeSlot : -1, First = firstCode },
                }
            );
        }
    }

    /// <summary>A bin of a density a hit stands for: its box as differences from the snapshot's origins, its points, and the mean its color is of.</summary>
    private readonly record struct DensityBin(double CornerX, double CornerY, double ExtentX, double ExtentY, long Count, double? Mean = null);

    /// <summary>
    /// Where the frame draws the part's points (design §6.3 "描いた位置で測る"): each axis's map of the recording, and a
    /// resident point placed from its cell's record as the vertex shader places it, in floats, then held where the axis
    /// clamps (Markers.hlsl, ResidentMarkerVS).
    /// </summary>
    private struct DrawnScreen(AxisMap x, AxisMap y) : ISpatialScreen
    {
        private uint _baseX;
        private uint _baseY;
        private float _pixelX;
        private float _pixelY;
        private float _scaleX;
        private float _scaleY;

        public readonly double Along(double difference) => x.Held(x.Pixel(difference));

        public readonly double Across(double difference) => y.Held(y.Pixel(difference));

        public void Enter(in ResidentCell cell)
        {
            (_baseX, _pixelX, _scaleX) = x.Place(cell.CornerX, cell.ExtentX);
            (_baseY, _pixelY, _scaleY) = y.Place(cell.CornerY, cell.ExtentY);
        }

        public readonly (double Along, double Across) Place(uint unitX, uint unitY) =>
            (x.Held(_pixelX + (UnitsFrom(unitX, _baseX) * _scaleX)), y.Held(_pixelY + (UnitsFrom(unitY, _baseY) * _scaleY)));

        // The shader's UnitsFrom: the difference of two units taken in integers before it becomes a float.
        private static float UnitsFrom(uint position, uint origin) => position >= origin ? (float)(position - origin) : -(float)(origin - position);
    }

    /// <summary>
    /// One axis of a recording: from a difference from the snapshot's origin to the pixel along the axis, and the view's
    /// lower and upper ends as such differences.
    /// </summary>
    private readonly struct AxisMap
    {
        private readonly CartesianTransform _transform;
        private readonly bool _ofX;
        private readonly bool _clamps;
        private readonly double _shift;
        private readonly double _low;
        private readonly double _high;
        private readonly double _perUnit;
        private readonly double _atLow;
        private readonly long _origin;
        private readonly IScale? _scale;

        // Over categories (row R3e1): the pixel of a category's number c is _k · c + _m, the middle of its band.
        private readonly bool _band;
        private readonly double _k;
        private readonly double _m;

        // A polar panel's angle axis (row R3e2): it culls no cell, and unless it clamps, its records' base pixels are
        // wrapped into [0, L), the turn L given; 0 for an axis that wraps nothing.
        private readonly bool _angle;
        private readonly double _turn;

        /// <summary>Gets the view's lower end as a difference from the snapshot's origin.</summary>
        public double Low => _low;

        /// <summary>Gets the view's upper end as a difference from the snapshot's origin.</summary>
        public double High => _high;

        /// <summary>Gets the physical pixels of one unit of the scale space, signed.</summary>
        public double PerUnit => _perUnit;

        /// <summary>Gets a value indicating whether the axis clamps: the raw points outside the view are drawn at its ends.</summary>
        public bool Clamps => _clamps;

        /// <summary>Returns the pixel of a difference from the snapshot's origin along this axis.</summary>
        public double Pixel(double difference) => At(difference + _shift);

        /// <summary>
        /// Initializes a new instance of the <see cref="AxisMap"/> struct: the map of an axis. Over categories (design §5.5.2 "行 R3e1 のカテゴリの x", Issue #800 Decision 2), the copy's
        /// x is the category's number and the map is the line that takes a number to the middle of its band, made from the
        /// band's start, step, and width in place of the scale's map.
        /// </summary>
        public AxisMap(
            in GeomFrame.Axis axis,
            CartesianTransform transform,
            bool ofX,
            long snapshotOrigin,
            bool categories = false,
            bool angle = false,
            int turn = 0
        )
        {
            (_transform, _ofX, _clamps, _origin, _scale) = (transform, ofX, axis.Clamp, snapshotOrigin, axis.Transform);
            (_angle, _turn) = (angle, angle && !axis.Clamp ? turn : 0);

            // The copy's values are differences from the snapshot's origin; the transform takes differences from the domain's.
            _shift = ScaleSpace.Difference(snapshotOrigin, axis.Domain.Origin);
            var (lower, upper) = (Math.Min(axis.Domain.Lower, axis.Domain.Upper), Math.Max(axis.Domain.Lower, axis.Domain.Upper));
            (_low, _high) = (lower - _shift, upper - _shift);
            var (atLower, atUpper) = (Map(lower), Map(upper));
            _atLow = atLower;

            // The pixels of one unit of the scale space: the map is a line, taken over the whole view for its precision.
            _perUnit = upper > lower ? (atUpper - atLower) / (upper - lower) : 0;
            (ClampLow, ClampHigh) = axis.Clamp
                ? ((float)Math.Min(atLower, atUpper), (float)Math.Max(atLower, atUpper))
                : (float.MinValue, float.MaxValue);
            if (!categories || axis.Band is not { } band)
            {
                return;
            }

            // A band's pixel of position j is a · j + b; category c is at position c, or n − 1 − c reversed, and its middle
            // half a width further: a line in c either way. The view's ends, positions, become numbers the same way.
            var b = Map(0 - (double)axis.Domain.Origin);
            var a = Map(1 - (double)axis.Domain.Origin) - b;
            var (lowPosition, highPosition) = (axis.Domain.Origin + lower, axis.Domain.Origin + upper);
            var last = band.Count - 1 + (band.Width / 2);
            (_band, _shift) = (true, snapshotOrigin);
            (_k, _m) = band.Reverse ? (-a, b + (a * last)) : (a, b + (a * band.Width / 2));
            var (lowCode, highCode) = band.Reverse
                ? (last - highPosition, last - lowPosition)
                : (lowPosition - (band.Width / 2), highPosition - (band.Width / 2));
            (_low, _high) = (lowCode - snapshotOrigin, highCode - snapshotOrigin);
            _atLow = At(lowCode);
            _perUnit = _k;
        }

        public float ClampLow { get; }

        public float ClampHigh { get; }

        /// <summary>
        /// Returns the map of an axis of the panel a recording or a scan is in, over categories when asked (row R3e1): of the
        /// stretched space in a polar panel, where
        /// the angle's axis culls no cell and, unless it clamps, wraps its records' base pixels into [0, L) (design §5.5.2
        /// "索引の道の polar" "基準の画素", "値を定義域に留める角度の軸", "セルを間引かない", Issue #806 Decisions 1 and 4).
        /// </summary>
        public static AxisMap Of(RecordContext context, bool ofX, long snapshotOrigin, bool categories = false)
        {
            var axis = ofX ? context.X : context.Y;
            if (!context.Polar)
            {
                return new AxisMap(axis, context.Transform, ofX, snapshotOrigin, categories);
            }

            var polar = context.PolarMap;
            return new AxisMap(axis, context.Transform, ofX, snapshotOrigin, categories, angle: polar.ThetaIsX == ofX, turn: polar.Circumference);
        }

        /// <summary>Gets the pixels L of a turn of a polar panel's angle axis that does not clamp; 0 for any other axis.</summary>
        public int Turn => (int)_turn;

        /// <summary>Returns a pixel held where the axis clamps, as the vertex shader holds a center (row R3c).</summary>
        public double Held(double pixel) => Math.Clamp(pixel, ClampLow, ClampHigh);

        /// <summary>Returns the difference from the snapshot's origin at a pixel along this axis: the inverse of <see cref="Pixel"/> (row R3c).</summary>
        public double DifferenceAt(double pixel) => _low + ((pixel - _atLow) / _perUnit);

        /// <summary>Returns the difference from the snapshot's origin of a value in data units: through the scale's transform, if any.</summary>
        public double DifferenceOfValue(double value)
        {
            if (_scale is null)
            {
                return value - _origin;
            }

            Span<double> one = [value];
            _scale.Forward(one, one);
            return one[0] - _origin;
        }

        /// <summary>Returns the value in data units of a difference from the snapshot's origin: through the inverse of the scale's transform, if any.</summary>
        public double ValueOf(double difference)
        {
            if (_scale is null)
            {
                return _origin + difference;
            }

            Span<double> one = [_origin + difference];
            _scale.Inverse(one, one);
            return one[0];
        }

        /// <summary>Returns the units of this axis that span the given physical pixels: 0 when the view has no width.</summary>
        public double UnitsOf(double pixels) => _perUnit != 0 ? pixels / Math.Abs(_perUnit) : 0;

        /// <summary>
        /// Returns whether a cell's points are drawn on this axis: the cell reaches into the view widened by a marker's reach
        /// on each side, so that a marker whose center is outside the view and whose shape covers pixels in it is drawn, as
        /// the CPU path draws it; or the axis clamps, so that the points outside the view are drawn at its ends.
        /// </summary>
        /// <param name="corner">The cell's lower corner on this axis, as a difference from the snapshot's origin.</param>
        /// <param name="extent">The cell's extent on this axis.</param>
        /// <param name="reach">A marker's reach on this axis, in its units (<see cref="UnitsOf"/>).</param>
        public bool Sees(double corner, double extent, double reach) =>
            _clamps || _angle || (corner <= _high + reach && corner + extent >= _low - reach);

        /// <summary>
        /// Returns whether a cell touches the view on this axis, whether or not the axis clamps (design §5.5.2 "密度タイルが付く前"):
        /// the cells whose points the estimate of the largest bin reads, as the density reads only the points in the view.
        /// </summary>
        /// <param name="corner">The cell's lower corner on this axis, as a difference from the snapshot's origin.</param>
        /// <param name="extent">The cell's extent on this axis.</param>
        public bool Touches(double corner, double extent) => corner <= _high && corner + extent >= _low;

        /// <summary>
        /// Returns a cell's record on this axis (design §5.5.2 "セルの表"): the base, the view's lower end held in the cell,
        /// in units of 2^-32 of the extent; the base's pixel; and the pixels of one unit.
        /// </summary>
        public (uint Base, float Pixel, float Scale) Place(double corner, double extent)
        {
            if (!(extent > 0))
            {
                return (0, Wrapped(At(corner + _shift)), 0);
            }

            var unit = Math.Floor((_low - corner) / extent * SpatialSnapshot.CellUnits);
            var at =
                unit >= SpatialSnapshot.CellUnits - 1 ? uint.MaxValue
                : unit > 0 ? (uint)unit
                : 0;
            var value = corner + (at / SpatialSnapshot.CellUnits * extent);
            return (at, Wrapped(At(value + _shift)), (float)(_perUnit * extent / SpatialSnapshot.CellUnits));
        }

        /// <summary>
        /// Returns a base pixel wrapped into [0, L) in double before it becomes a float, on an angle axis that does not clamp
        /// (design §5.5.2 "基準の画素"): an angle pixel L on draws the same place, and a float far from 0 loses the fraction
        /// of a pixel the angle needs. A pixel just under L that rounds to L as a float becomes 0, the same angle. Any other
        /// axis keeps it.
        /// </summary>
        private float Wrapped(double pixel)
        {
            if (!(_turn > 0) || !double.IsFinite(pixel))
            {
                return (float)pixel;
            }

            var wrapped = (float)(pixel - (Math.Floor(pixel / _turn) * _turn));
            return wrapped < _turn ? wrapped : 0;
        }

        // The pixel of a value of the copy plus the shift: the scale's map, or over categories the band's line.
        private double At(double value) => _band ? (_k * value) + _m : Map(value);

        private double Map(double difference) => _ofX ? _transform.MapX(difference) : _transform.MapY(difference);
    }
}
