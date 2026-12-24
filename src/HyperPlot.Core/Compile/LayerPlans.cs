using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// One compiled layer (design §4.8, §5.5.3): the columns it reads and their versions, its M4 series over the plan's
/// pyramids, the ranges it adds to the domains, and how it records itself. One kind a geom of rows G1 and G4, and one for a
/// user's <see cref="IGeom"/>; the plan treats them all one way.
/// </summary>
internal abstract class LayerPlan
{
    /// <summary>The most elements a segment or a rect layer draws (design §5.5.3): 2^17, 4 MB of rectangle records.</summary>
    public const int MaxElements = 131_072;

    /// <summary>The most categories a color channel splits a layer into (design §4.1, row G7c).</summary>
    public const int MaxCategories = 256;

    /// <summary>
    /// The most cells of the extremes of bars over categories split by color (design §5.5.3, row G7c): 2^24, two arrays of
    /// 128 MB.
    /// </summary>
    public const long MaxCategoryCells = 1L << 24;

    /// <summary>
    /// The most categories of a point layer's x on the index path (design §5.5.2 "番号の列", Issue #800 Decision 5): the
    /// numbers a float holds exactly, 2^24.
    /// </summary>
    public const int MaxIndexedCategories = 1 << 24;

    /// <summary>
    /// The most rows the text layers of a plot draw together (design §5.5.3, row G8): 4,096 labels of 8 characters are about
    /// 1.6 MB of glyph records a frame, and they fit the shaping cache beside the guides' texts.
    /// </summary>
    public const int MaxTextRows = 4_096;

    /// <summary>The most bins a stat makes (design §4.1, row G5b).</summary>
    public const int MaxBins = 10_000;

    /// <summary>The most points a density is drawn at (design §4.1, row G5c): a grid of 4,096 is about 1.7e7 products a group.</summary>
    public const int MaxDensityPoints = 4_096;

    private readonly RowRange _rows;

    // The counter of the layer's table when that drops rows, or null.
    private readonly RowCounter? _dropping;

    private RowPin? _held;
    private Column[] _columns = [];
    private LayerSpec _spec;

    // The ranges of the layer's columns over its run of rows (row G6b), kept with the version they were read at.
    private RunRange[] _runRanges = [];

    protected LayerPlan(LayerSpec spec)
        : this(spec, RowRange.All) { }

    /// <summary>
    /// Initializes a new instance of the <see cref="LayerPlan"/> class over a run of its columns' rows (row G7c): the series
    /// of one category.
    /// </summary>
    protected LayerPlan(LayerSpec spec, RowRange rows) => (_spec, _rows, _dropping) = (spec, rows, DroppingRows(spec));

    /// <summary>
    /// Gets the rows the layer draws: all of them, or the run of one category (design §5.5.3, row G7c). Of a table that drops
    /// rows (design §3.5), those it keeps at the pin the layer reads, which move with it.
    /// </summary>
    public RowRange Rows => _dropping is { First: > 0 and var first } ? new RowRange(Math.Max(_rows.Start, first), _rows.End) : _rows;

    /// <summary>Gets the number of times a column's range over the layer's run was read, not taken from the kept ones. Tests only.</summary>
    public int RunRangeReads { get; private set; }

    /// <summary>Gets the layer's node: a new node of the same columns is taken without building again.</summary>
    public LayerSpec Spec => _spec;

    /// <summary>Takes a new node of the same columns: its looks, baselines, and widths (design §4.8).</summary>
    public void Take(LayerSpec spec)
    {
        var before = _spec;
        _spec = spec;
        OnSpecChanged(before, spec);
    }

    /// <summary>Gets the columns the layer reads; their versions decide whether it is extracted again.</summary>
    public ReadOnlySpan<Column> Columns => _columns;

    /// <summary>
    /// Gets or sets the layer's series color: the theme's palette at the layer's position (design §4.1), set before each
    /// recording. A stroke or a fill the spec leaves without a color takes it.
    /// </summary>
    public Color SeriesColor { get; set; }

    /// <summary>
    /// Gets or sets the shape of a part that a split by a shape column made (design §5.5.2 "大きさと形のチャネル", row
    /// R3f), set before each recording; null for a layer's own shape.
    /// </summary>
    public MarkerShape? SeriesShape { get; set; }

    /// <summary>Gets or sets the layer's position in the spec, set before each recording: messages name it (row G8).</summary>
    public int Index { get; set; }

    /// <summary>Gets or sets the plot's color scale, set before each recording; null when no layer has a color channel (row G7c).</summary>
    public ColorScale? Colors { get; set; }

    /// <summary>Gets or sets the plot's size scale, set before each recording; null when no layer has a SizeBy (row R3f).</summary>
    public SizeScale? Sizes { get; set; }

    /// <summary>Gets or sets the plot's shape scale, set before each recording; null when no layer has a ShapeBy (row R3f).</summary>
    public ShapeScale? Shapes { get; set; }

    /// <summary>
    /// Gets or sets the place of a dodged part (design §4.1, row G5a): its category and the number of categories, set by its
    /// split layer before each recording; null draws the elements where they are.
    /// </summary>
    public (int Index, int Count)? DodgeSlot { get; set; }

    /// <summary>
    /// Gets a value indicating whether the layer's workers' results are older than its columns, so that it is made again before the wait (row
    /// G5a): a stack over a numeric x, whose union of x values may change its length.
    /// </summary>
    public virtual bool Stale => false;

    /// <summary>
    /// Gets or sets what the layer drew in the last frame (row W1b1): its plan sets it from <see cref="Poll"/>. A frame
    /// that waits always finds it ready.
    /// </summary>
    public LayerReadiness Readiness { get; set; }

    /// <summary>
    /// Gets or sets the M4 batch the layer's series are in (row W1b2): one a layer, so that a layer is replaced alone. Its
    /// plan sets it when it makes the layer, and extracts every layer's batch together.
    /// </summary>
    public M4Batch Batch { get; set; } = new();

    /// <summary>
    /// Gets or sets the columns whose pyramids the layer reads (row W1b2): its plan holds them while a drawn or a standing
    /// layer reads them, and releases the rest when a layer is replaced.
    /// </summary>
    public List<Column> PyramidColumns { get; set; } = [];

    /// <summary>Gets or sets the rasters whose mipmaps the layer reads (row W1b2), as <see cref="PyramidColumns"/>.</summary>
    public List<Raster> Rasters { get; set; } = [];

    /// <summary>Gets the versions of <see cref="Columns"/> this Render read before it reached the indexes.</summary>
    public long[] Seen { get; private set; } = [];

    /// <summary>Gets the versions of <see cref="Columns"/> at the last extraction.</summary>
    public long[] Extracted { get; private set; } = [];

    /// <summary>Makes the plan of a layer: its pyramids and series join the plan's.</summary>
    public static LayerPlan Create(LayerSpec spec, PlanBuild build) => Create(spec, build, RowRange.All, null);

    /// <summary>
    /// Makes the plan of a layer over a run of its columns' rows (row G6b): a facet panel's. A stat, a stack, and a split read
    /// only the run; a stat's edges and ranges come from <paramref name="source"/>, or from the run when it is null.
    /// </summary>
    public static LayerPlan Create(LayerSpec spec, PlanBuild build, RowRange rows, StatSource? source) =>
        CreateMarked(Marked(spec, build.IsPolar), build, rows, source);

    /// <summary>
    /// Returns a layer's spec with the index path marked on a point layer of more than 131,072 rows (design §5.5.2), and on a
    /// layer that draws an element a row of as many (<see cref="IndexesElements"/>) but in polar coordinates. The rows are
    /// counted before any split, so that every part takes the layer's path: a part cannot tell from its own rows. A facet
    /// marks the layer before it maps the layer's columns onto a panel's gathered ones, which are shorter.
    /// </summary>
    public static LayerSpec Marked(LayerSpec spec, bool isPolar) =>
        !spec.Indexed && (spec is PointLayerSpec point ? point.X.Column.RowCount > MaxElements : !isPolar && IndexesElements(spec))
            ? spec with
            {
                Indexed = true,
            }
            : spec;

    /// <summary>
    /// Returns whether a layer draws an element a row and has more than 131,072 rows (design §5.5.3 "行 R3e3 の大きなデータの道"):
    /// rects and segments, and bars, rules, and error bars colored one by one by a number. Allocates nothing.
    /// </summary>
    public static bool IndexesElements(LayerSpec spec) => ElementRows(spec) > MaxElements;

    /// <summary>
    /// Returns whether a layer is drawn from an index once it has more than 131,072 rows, whatever its rows now: points, and
    /// the layers of <see cref="IndexesElements"/>. Over a table that grows, such a layer keeps its rows while its index is
    /// built (design §4.8 "伸びる表").
    /// </summary>
    public static bool TakesAnIndex(LayerSpec spec) => spec is PointLayerSpec || ElementColumn(spec) is not null;

    /// <summary>
    /// Throws for a layer in polar coordinates of more rects or segments than it draws, or of more bars, rules, or error bars
    /// over categories colored by a number, whose rows are counted here (design §5.5.3, Issue #504 Decision 7). Those over
    /// numbers are counted in view.
    /// </summary>
    private static void CheckPolarElements(LayerSpec layer, int index)
    {
        if (IndexesElements(layer) && (layer is RectLayerSpec or SegmentLayerSpec || CategoricalX(layer) is not null))
        {
            throw new InvalidOperationException(
                $"Layer {index} has {ElementRows(layer)} elements in polar coordinates; at most {MaxElements} are drawn there one by one (design §5.5.3). Cartesian coordinates draw more, as a density."
            );
        }
    }

    // The rows of a layer that draws an element a row, or 0 for any other.
    private static long ElementRows(LayerSpec spec) => ElementColumn(spec)?.RowCount ?? 0;

    // A column of a layer that draws an element a row, or null for any other.
    private static Column? ElementColumn(LayerSpec spec) =>
        spec.Stat is not null ? null
        : spec is RectLayerSpec rect ? rect.XMin.Column
        : spec is SegmentLayerSpec segment ? segment.X.Column
        : spec is BarLayerSpec or RuleLayerSpec or ErrorBarLayerSpec
        && (spec.FillBy ?? spec.ColorBy) is { Column: { } colors and not CategoricalColumn }
        && !SplitPlan.Splits(spec)
        && !Stacks(PositionOf(spec))
            ? colors
        : null;

    private static LayerPlan CreateMarked(LayerSpec spec, PlanBuild build, RowRange rows, StatSource? source) =>
        spec.Stat is not null ? new StatPlan(spec, build, KeptNow(spec, rows), source)
        : Stacks(PositionOf(spec))
            ? spec is BarLayerSpec { X.Column: CategoricalColumn } bar ? new StackedCategoryBarPlan(bar, rows)
                : new StackedSeriesPlan(spec, build, KeptNow(spec, rows))
        : GroupPlan.GroupOf(spec) is not null ? new GroupPlan(spec, build, rows)
        : SplitPlan.Splits(spec) ? new SplitPlan(spec, build, rows)
        : CreateGeom(spec, build, rows);

    /// <summary>Makes the plan of a geom over a run of its columns' rows (row G7c): the series of one category, without a stat, a stack, or a split.</summary>
    public static LayerPlan CreateGeom(LayerSpec spec, PlanBuild build, RowRange rows) =>
        spec switch
        {
            LineLayerSpec { Z: not null } line => new Line3DPlan(line, rows),
            PointLayerSpec { Z: not null } point => new Point3DPlan(point, rows),
            { Indexed: true } and not PointLayerSpec => new IndexedElementPlan(spec, build, KeptNow(spec, rows)),
            LineLayerSpec { X.Column: CategoricalColumn } line => new CategoryLinePlan(line, rows),
            LineLayerSpec line => new LinePlan(line, build, rows),
            StepLayerSpec { X.Column: CategoricalColumn } step => new CategoryLinePlan(step, rows),
            StepLayerSpec step => new StepPlan(step, build, rows),
            AreaLayerSpec area => new AreaPlan(area, build, rows),
            BandLayerSpec band => new BandPlan(band, build, rows),
            BarLayerSpec { X.Column: CategoricalColumn } bar => new CategoryBarPlan(bar, rows),
            BarLayerSpec bar => new BarPlan(bar, build, rows),
            ErrorBarLayerSpec { X.Column: CategoricalColumn } errorBar => new CategoryErrorBarPlan(errorBar, rows),
            ErrorBarLayerSpec errorBar => new ErrorBarPlan(errorBar, build, rows),
            RuleLayerSpec { X.IsDefault: false, X.Column: CategoricalColumn } rule => new CategoryRulePlan(rule, rows),
            RuleLayerSpec rule => new RulePlan(rule, rows),
            RectLayerSpec rect => new RectPlan(rect, rows),
            SegmentLayerSpec segment => new SegmentPlan(segment, rows),
            PointLayerSpec { Indexed: true } point => new IndexedPointPlan(point, build, KeptNow(spec, rows)),
            PointLayerSpec point => new PointPlan(point, rows),
            TextLayerSpec text => new TextPlan(text, rows),
            ImageLayerSpec image => new ImagePlan(image, build),
            _ => new CustomPlan((CustomLayerSpec)spec),
        };

    /// <summary>
    /// Writes the channels a layer puts on one axis into <paramref name="into"/> and returns their count (design §4.2):
    /// what the axis learns from and what a time scale checks. Allocates nothing.
    /// </summary>
    public static int AxisChannels(LayerSpec layer, bool ofX, Span<ColumnRef> into)
    {
        switch (layer)
        {
            // A layer binned, counted, or estimated by its stat has no Y (rows G5b and G5c).
            case LineLayerSpec l:
                into[0] = ofX ? l.X : l.Y;
                return ofX || !NoY(l) ? 1 : 0;
            case StepLayerSpec s:
                into[0] = ofX ? s.X : s.Y;
                return ofX || !NoY(s) ? 1 : 0;
            case AreaLayerSpec a:
                into[0] = ofX ? a.X : a.Y;
                return ofX || !NoY(a) ? 1 : 0;
            case BarLayerSpec b:
                into[0] = ofX ? b.X : b.Y;
                return ofX || !NoY(b) ? 1 : 0;
            case BandLayerSpec b:
                return Two(ofX, b.X, b.YMin, b.YMax, into);
            case ErrorBarLayerSpec e:
                // A summary's YMax may be the default: it summarizes YMin (row G5b).
                if (!ofX && e.Stat is SummaryStatSpec && e.YMax.IsDefault)
                {
                    into[0] = e.YMin;
                    return 1;
                }

                return Two(ofX, e.X, e.YMin, e.YMax, into);
            case RectLayerSpec r:
                // 2D bins hold their x in XMin and their y in YMin (row G5c).
                if (r.Stat is Bin2DStatSpec)
                {
                    into[0] = ofX ? r.XMin : r.YMin;
                    return 1;
                }

                (into[0], into[1]) = ofX ? (r.XMin, r.XMax) : (r.YMin, r.YMax);
                return 2;
            case SegmentLayerSpec s:
                (into[0], into[1]) = ofX ? (s.X, s.XEnd) : (s.Y, s.YEnd);
                return 2;
            case TextLayerSpec t:
                into[0] = ofX ? t.X : t.Y;
                return 1;
            case PointLayerSpec p:
                into[0] = ofX ? p.X : p.Y;
                return 1;
            case RuleLayerSpec r:
                var channel = ofX ? r.X : r.Y;
                into[0] = channel;
                return channel.IsDefault ? 0 : 1;
            default:
                return 0;
        }

        static int Two(bool ofX, ColumnRef x, ColumnRef low, ColumnRef high, Span<ColumnRef> into)
        {
            if (ofX)
            {
                into[0] = x;
                return 1;
            }

            (into[0], into[1]) = (low, high);
            return 2;
        }
    }

    /// <summary>Returns whether a layer takes no Y: binned, counted, or estimated by its stat, with no Y given (rows G5b and G5c).</summary>
    public static bool NoY(LayerSpec layer) =>
        layer.Stat is BinStatSpec or CountStatSpec or DensityStatSpec
        && layer switch
        {
            LineLayerSpec l => l.Y.IsDefault,
            StepLayerSpec s => s.Y.IsDefault,
            AreaLayerSpec a => a.Y.IsDefault,
            BarLayerSpec b => b.Y.IsDefault,
            _ => false,
        };

    /// <summary>
    /// Throws unless a layer is one the plan compiles and its members are in range (design §4.8). Reads no data but the
    /// lengths of a segment's and a rect's columns.
    /// </summary>
    public static void Validate(DataTable data, LayerSpec layer, int index, Span<ColumnRef> buffer)
    {
        switch (layer)
        {
            case LineLayerSpec:
            case StepLayerSpec:
            case AreaLayerSpec:
            case BandLayerSpec:
            case BarLayerSpec:
            case ErrorBarLayerSpec:
            case RectLayerSpec:
            case SegmentLayerSpec:
            case PointLayerSpec:
            case TextLayerSpec:
            case ImageLayerSpec:
            case CustomLayerSpec:
                break;
            case RuleLayerSpec rule:
                if (rule.X.IsDefault == rule.Y.IsDefault)
                {
                    throw new ArgumentException(
                        $"Layer {index} is a rule with {(rule.X.IsDefault ? "neither" : "both")} X and Y; a rule has exactly one."
                    );
                }

                break;
            default:
                throw new ArgumentException(
                    $"Layer {index} is a {layer.GetType().Name}; the plot compiles the layers of rows G1 and G4 and a CustomLayerSpec.",
                    nameof(layer)
                );
        }

        foreach (var ofX in (ReadOnlySpan<bool>)[true, false])
        {
            var count = AxisChannels(layer, ofX, buffer);
            for (var c = 0; c < count; c++)
            {
                CheckReference(data, buffer[c], index, ofX ? "x channel" : "y channel");

                // Categories go on x of bars, text, error bars, vertical rules, lines, steps, and points only (design §4.2, rows
                // G7b, G8, G5a, R3e1); never on y, which a flip draws (Issue #504 Decision 3). In three dimensions a flip draws
                // nothing, and every axis takes them (requirement K-1).
                if (buffer[c].Column is CategoricalColumn && !(ofX && TakesCategories(layer)) && ZOf(layer) is null)
                {
                    throw new ArgumentException(
                        $"The {(ofX ? "x" : "y")} column \"{data.GetName(buffer[c].Index)}\" of layer {index} is a CategoricalColumn; categories go on x of bars, text, error bars, vertical rules, lines, steps, and points only, and a flip puts them up the side (a {layer.GetType().Name} here)."
                    );
                }
            }
        }

        CheckZ(data, layer, index);
        switch (layer)
        {
            case LineLayerSpec l:
                if (!NoY(l) && l.Z is null)
                {
                    CheckStored(data, l.Y, index, "a line's Y");
                }

                break;
            case StepLayerSpec s:
                if (!NoY(s))
                {
                    CheckStored(data, s.Y, index, "a step's Y");
                }

                if ((uint)s.Mode > (uint)StepMode.Middle)
                {
                    throw new ArgumentException($"The Mode of layer {index} is {s.Mode}, not a named value.");
                }

                break;
            case AreaLayerSpec a:
                if (!NoY(a))
                {
                    CheckStored(data, a.Y, index, "an area's Y");
                }

                CheckFinite(a.Baseline, index, "Baseline");
                break;
            case BandLayerSpec b:
                CheckStored(data, b.YMin, index, "a band's YMin");
                CheckStored(data, b.YMax, index, "a band's YMax");
                break;
            case BarLayerSpec b:
                if (!NoY(b))
                {
                    CheckStored(data, b.Y, index, "a bar's Y");
                }

                CheckFinite(b.Baseline, index, "Baseline");
                if (b.X.Column is CategoricalColumn && b.Width is not null)
                {
                    throw new ArgumentException(
                        $"The Width of layer {index} is {b.Width}; bars over categories are as wide as their band, so it is null."
                    );
                }

                if (b.Width is { } w && (!double.IsFinite(w) || w <= 0))
                {
                    throw new ArgumentException($"The Width of layer {index} is {w}; a bar's width is finite and above 0.");
                }

                break;
            case ErrorBarLayerSpec e:
                CheckStored(data, e.YMin, index, "an error bar's YMin");
                if (!(e.Stat is SummaryStatSpec && e.YMax.IsDefault))
                {
                    CheckStored(data, e.YMax, index, "an error bar's YMax");
                }

                if (!float.IsFinite(e.CapWidth) || e.CapWidth < 0)
                {
                    throw new ArgumentException($"The CapWidth of layer {index} is {e.CapWidth}; a cap is finite and at least 0 wide.");
                }

                break;
            case TextLayerSpec t:
                ValidateText(data, t, index);
                break;
            case PointLayerSpec p:
                ValidatePoint(data, p, index);
                break;
            case ImageLayerSpec image:
                ValidateImage(image, index);
                break;
            case CustomLayerSpec c when c.Geom is null:
                throw new ArgumentNullException(nameof(layer), $"The Geom of layer {index} is null.");
            default:
                break;
        }

        if ((uint)IndexedElementPlan.DrawOf(layer) > (uint)ElementDraw.Density)
        {
            throw new ArgumentOutOfRangeException(
                $"Layers[{index}].Draw",
                IndexedElementPlan.DrawOf(layer),
                $"The Draw of layer {index} is not a named ElementDraw value."
            );
        }

        ValidateColor(data, layer, index, buffer);
        ValidateGroup(data, layer, index);
        ValidatePosition(layer, index);
        ValidateStat(layer, index);
    }

    /// <summary>Returns the Z of a layer (design §13.2, row K1), or null for a layer without one.</summary>
    public static ColumnRef? ZOf(LayerSpec layer) =>
        layer switch
        {
            PointLayerSpec p => p.Z,
            LineLayerSpec l => l.Z,
            _ => null,
        };

    /// <summary>Throws unless a layer's Z, if it has one, is a column of the table, and its rows are at most 131,072 (Issue #509 Decision 1).</summary>
    private static void CheckZ(DataTable data, LayerSpec layer, int index)
    {
        if (ZOf(layer) is not { } z)
        {
            return;
        }

        CheckReference(data, z, index, "z channel");
        if (z.Column.RowCount > MaxElements)
        {
            throw new ArgumentException(
                $"Layer {index} has {z.Column.RowCount} rows and a Z; a layer in three dimensions has at most {MaxElements} (design §13.2). Row {(layer is PointLayerSpec ? "K2 draws larger point layers" : "K3 draws larger line layers")}."
            );
        }
    }

    /// <summary>Returns whether a geom takes categories on x (design §4.2, rows G7b, G8, G5a, R3e1).</summary>
    private static bool TakesCategories(LayerSpec layer) =>
        layer is BarLayerSpec or TextLayerSpec or ErrorBarLayerSpec or RuleLayerSpec or LineLayerSpec or StepLayerSpec or PointLayerSpec;

    /// <summary>
    /// Returns how a layer places its elements (design §4.1, row G5a): its position's kind, or the geom's default, a stack for
    /// a bar or an area split by categories. Allocates nothing.
    /// </summary>
    public static PositionKind PositionOf(LayerSpec layer) =>
        layer.Position switch
        {
            null => layer is BarLayerSpec or AreaLayerSpec && SplitPlan.Splits(layer) ? PositionKind.Stack : PositionKind.Identity,
            StackPositionSpec => PositionKind.Stack,
            FillPositionSpec => PositionKind.Fill,
            DodgePositionSpec => PositionKind.Dodge,
            _ => PositionKind.Identity,
        };

    /// <summary>
    /// Returns the categorical x of a geom that keeps a cell a category (rows G7b, G5a, R3e1): a bar, an error bar, a vertical
    /// rule, a line, or a step; or null.
    /// </summary>
    public static CategoricalColumn? CategoricalX(LayerSpec layer) =>
        layer switch
        {
            BarLayerSpec { X.Column: CategoricalColumn x } => x,
            ErrorBarLayerSpec { X.Column: CategoricalColumn x } => x,
            RuleLayerSpec { X.IsDefault: false, X.Column: CategoricalColumn x } => x,
            LineLayerSpec { X.Column: CategoricalColumn x } => x,
            StepLayerSpec { X.Column: CategoricalColumn x } => x,
            _ => null,
        };

    /// <summary>
    /// Returns whether two stats make different tables (row G5b): another kind or other values. A stat's node identity is not
    /// its value, so a new node of the same values is the same stat.
    /// </summary>
    public static bool StatsDiffer(StatSpec? before, StatSpec? after) =>
        (before, after) switch
        {
            (null, null) => false,
            (BinStatSpec b, BinStatSpec a) => b.MaxBins != a.MaxBins || b.Step != a.Step || b.Anchor != a.Anchor || b.Output != a.Output,
            (CountStatSpec, CountStatSpec) => false,
            (SummaryStatSpec b, SummaryStatSpec a) => b.Value != a.Value || b.Low != a.Low || b.High != a.High,
            (DensityStatSpec b, DensityStatSpec a) => b.Bandwidth != a.Bandwidth
                || !b.Adjust.Equals(a.Adjust)
                || b.Points != a.Points
                || b.Output != a.Output,
            (SmoothStatSpec b, SmoothStatSpec a) => !b.Window.Equals(a.Window) || b.Points != a.Points,
            (Bin2DStatSpec b, Bin2DStatSpec a) => StatsDiffer(b.X, a.X) || StatsDiffer(b.Y, a.Y) || b.Output != a.Output,
            _ => true,
        };

    /// <summary>Returns whether a position stacks: a stack or a fill (row G5a).</summary>
    public static bool Stacks(PositionKind kind) => kind is PositionKind.Stack or PositionKind.Fill;

    /// <summary>Returns the padding of a layer's dodge, or 0 (row G5a).</summary>
    public static double DodgePadding(LayerSpec layer) => layer.Position is DodgePositionSpec dodge ? dodge.Padding : 0;

    /// <summary>
    /// Throws unless a layer's stat is one its geom takes, with the channels it needs (design §4.1, §4.8, row G5b): bins on
    /// bars, areas, and steps over a numeric x with no Y; counts on bars over categories with no Y; summaries on bars and
    /// error bars over categories with their values; categories only in a stat layer's color channels. Allocates nothing
    /// unless it throws.
    /// </summary>
    private static void ValidateStat(LayerSpec layer, int index)
    {
        if (layer.Stat is null)
        {
            return;
        }

        if (layer.Stat is not (BinStatSpec or CountStatSpec or SummaryStatSpec or DensityStatSpec or SmoothStatSpec or Bin2DStatSpec))
        {
            throw new ArgumentException(
                $"The Stat of layer {index} is a {layer.Stat.GetType().Name}; the plot compiles the stats of rows G5b and G5c (Bin, Count, Summary, Density, Smooth, Bin2D)."
            );
        }

        // A line's and a step's stats read a numeric x: over categories they draw the rows as they are (row R3e1).
        if (layer is LineLayerSpec { X.Column: CategoricalColumn } or StepLayerSpec { X.Column: CategoricalColumn })
        {
            throw new ArgumentException(
                $"Layer {index} is a {layer.GetType().Name} over a categorical x with a {layer.Stat.GetType().Name}; a line's and a step's stats read a numeric x (design §4.1)."
            );
        }

        var categories = layer switch
        {
            BarLayerSpec b => b.X.Column is CategoricalColumn,
            ErrorBarLayerSpec e => e.X.Column is CategoricalColumn,
            _ => false,
        };
        var takes = layer.Stat switch
        {
            BinStatSpec => layer is StepLayerSpec or AreaLayerSpec or (BarLayerSpec and not { X.Column: CategoricalColumn }),
            CountStatSpec => layer is BarLayerSpec && categories,
            DensityStatSpec => layer is LineLayerSpec or AreaLayerSpec,
            SmoothStatSpec => layer is LineLayerSpec,
            Bin2DStatSpec => layer is RectLayerSpec,
            _ => layer is BarLayerSpec or ErrorBarLayerSpec && categories,
        };
        if (!takes)
        {
            throw new ArgumentException(
                $"Layer {index} is a {layer.GetType().Name} with a {layer.Stat.GetType().Name}; bins go on bars, areas, and steps over a numeric x, counts and summaries on bars over categories, summaries on error bars over categories too, densities on lines and areas, moving averages on lines, and 2D bins on rects (design §4.1)."
            );
        }

        if (layer.Stat is BinStatSpec or CountStatSpec or DensityStatSpec && !NoY(layer))
        {
            throw new ArgumentException(
                $"Layer {index} has a Y with a {layer.Stat.GetType().Name}; its y is the stat's output, so its Y is the default (design §4.1)."
            );
        }

        if (layer is ErrorBarLayerSpec bars && !bars.YMax.IsDefault && bars.YMax != bars.YMin)
        {
            throw new ArgumentException(
                $"Layer {index} is an error bar with a summary and a YMax other than its YMin; a summary's values are its YMin (design §4.1)."
            );
        }

        if (layer.Stat is Bin2DStatSpec)
        {
            ValidateBin2D((RectLayerSpec)layer, index);
        }

        if ((layer.FillBy ?? layer.ColorBy) is { Column: not CategoricalColumn })
        {
            throw new ArgumentException(
                $"Layer {index} has a stat and a color column of numbers; a stat's output has no row to color one by one, so its color column is categorical (design §4.1)."
            );
        }

        switch (layer.Stat)
        {
            case BinStatSpec bin:
                if (
                    bin.MaxBins is < 1 or > MaxBins
                    || (bin.Step is { } step && (!double.IsFinite(step) || step <= 0))
                    || (bin.Anchor is { } anchor && !double.IsFinite(anchor))
                    || (uint)bin.Output > (uint)StatOutput.Density
                )
                {
                    throw new ArgumentException(
                        $"The bins of layer {index} are out of range (MaxBins {bin.MaxBins}, Step {bin.Step}, Anchor {bin.Anchor}, Output {bin.Output}): MaxBins from 1 to {MaxBins}, a finite Step above 0, a finite Anchor, a named Output."
                    );
                }

                if (layer is BarLayerSpec { Width: not null } or BarLayerSpec { Baseline: not 0 } or AreaLayerSpec { Baseline: not 0 })
                {
                    throw new ArgumentException(
                        $"Layer {index} is a binned bar with a Width, or a binned bar or area with a Baseline other than 0; its counts start at 0 (design §5.5.3)."
                    );
                }

                break;
            case DensityStatSpec density:
                if (
                    (density.Bandwidth is { } bandwidth && (!double.IsFinite(bandwidth) || bandwidth <= 0))
                    || !double.IsFinite(density.Adjust)
                    || density.Adjust <= 0
                    || density.Points is < 2 or > MaxDensityPoints
                    || (uint)density.Output > (uint)StatOutput.Density
                )
                {
                    throw new ArgumentException(
                        $"The density of layer {index} is out of range (Bandwidth {density.Bandwidth}, Adjust {density.Adjust}, Points {density.Points}, Output {density.Output}): a finite Bandwidth and Adjust above 0, Points from 2 to {MaxDensityPoints}, a named Output."
                    );
                }

                if (layer is AreaLayerSpec { Baseline: not 0 })
                {
                    throw new ArgumentException(
                        $"Layer {index} is a density's area with a Baseline other than 0; a density starts at 0 (design §5.5.3)."
                    );
                }

                break;
            case SmoothStatSpec smooth:
                if (!double.IsFinite(smooth.Window) || smooth.Window <= 0 || smooth.Points is < 2 or > MaxElements)
                {
                    throw new ArgumentException(
                        $"The moving average of layer {index} is out of range (Window {smooth.Window}, Points {smooth.Points}): a finite Window above 0, Points from 2 to {MaxElements}."
                    );
                }

                break;
            case SummaryStatSpec summary:
                foreach (var op in (ReadOnlySpan<SummaryOp?>)[summary.Value, summary.Low, summary.High])
                {
                    if (op is { Kind: SummaryKind.Custom, Stat: { } stat } && stat.StateLength is < 1 or > 64)
                    {
                        throw new ArgumentException(
                            $"A custom summary of layer {index} has a StateLength of {stat.StateLength}; a state is from 1 to 64 doubles."
                        );
                    }
                }

                break;
        }
    }

    /// <summary>
    /// Throws unless a rect's 2D bins are ones row G5c draws (design §4.1): x in XMin and y in YMin, XMax and YMax the
    /// default or the same columns, no fill or color channel of its own, no position but the identity, and each axis's bins
    /// in range and counting.
    /// </summary>
    private static void ValidateBin2D(RectLayerSpec rect, int index)
    {
        if ((!rect.XMax.IsDefault && rect.XMax != rect.XMin) || (!rect.YMax.IsDefault && rect.YMax != rect.YMin))
        {
            throw new ArgumentException(
                $"Layer {index} is a rect with 2D bins and an XMax or a YMax other than its XMin or YMin; 2D bins hold x in XMin and y in YMin (design §4.1)."
            );
        }

        if (rect.Fill is not null || rect.ColorBy is not null || rect.FillBy is not null)
        {
            throw new ArgumentException(
                $"Layer {index} is a rect with 2D bins and a Fill, a ColorBy, or a FillBy; its cells are filled by their values through the color scale (design §4.1)."
            );
        }

        if (rect.Position is not (null or IdentityPositionSpec))
        {
            throw new ArgumentException(
                $"Layer {index} is a rect with 2D bins and a {rect.Position.GetType().Name}; its cells are not placed again (design §4.1)."
            );
        }

        var bins = (Bin2DStatSpec)rect.Stat!;
        foreach (var bin in (ReadOnlySpan<BinStatSpec?>)[bins.X, bins.Y])
        {
            if (
                bin is null
                || bin.MaxBins is < 1 or > MaxBins
                || (bin.Step is { } step && (!double.IsFinite(step) || step <= 0))
                || (bin.Anchor is { } anchor && !double.IsFinite(anchor))
                || bin.Output != StatOutput.Count
                || (uint)bins.Output > (uint)StatOutput.Density
            )
            {
                throw new ArgumentException(
                    $"The 2D bins of layer {index} are out of range: each axis's bins are given, with MaxBins from 1 to {MaxBins}, a finite Step above 0, a finite Anchor, and the output Count; the cells' Output is a named value (design §4.1)."
                );
            }
        }
    }

    /// <summary>
    /// Throws unless a layer's position is one its geom takes (design §4.1, row G5a): a stack or a fill on bars and areas
    /// from a baseline of 0, not over colors a bar; a dodge on bars, and on error bars and vertical rules over categories.
    /// </summary>
    private static void ValidatePosition(LayerSpec layer, int index)
    {
        if (layer.Position is not (null or IdentityPositionSpec or StackPositionSpec or FillPositionSpec or DodgePositionSpec))
        {
            throw new ArgumentException(
                $"The Position of layer {index} is a {layer.Position.GetType().Name}; the plot compiles the positions of row G5a (Identity, Stack, Fill, Dodge)."
            );
        }

        if (layer.Position is DodgePositionSpec { Padding: var padding } && !(padding is >= 0 and < 1))
        {
            throw new ArgumentException($"The dodge Padding of layer {index} is {padding}; it is at least 0 and below 1.");
        }

        var kind = PositionOf(layer);
        if (kind == PositionKind.Identity)
        {
            return;
        }

        var takes = kind switch
        {
            PositionKind.Stack or PositionKind.Fill => layer is BarLayerSpec or AreaLayerSpec,
            _ => layer is BarLayerSpec or ErrorBarLayerSpec or RuleLayerSpec { X.IsDefault: false },
        };
        if (!takes)
        {
            throw new ArgumentException(
                $"Layer {index} is a {layer.GetType().Name} with a {kind} position; a stack and a fill go on bars and areas, a dodge on bars, error bars, and vertical rules (design §4.1)."
            );
        }

        if (kind == PositionKind.Dodge && layer is ErrorBarLayerSpec or RuleLayerSpec && AxisX(layer) is not CategoricalColumn)
        {
            throw new ArgumentException(
                $"Layer {index} is a {layer.GetType().Name} over a numeric x with a dodge; error bars and vertical rules are dodged over a categorical x only, which gives the places their width (design §4.1)."
            );
        }

        if (kind is PositionKind.Stack or PositionKind.Fill)
        {
            if (layer is BarLayerSpec && (layer.FillBy ?? layer.ColorBy) is { Column: not CategoricalColumn })
            {
                throw new ArgumentException(
                    $"Layer {index} is a bar colored one by one by a number with a {kind} position; a stacked group has one color (design §4.1)."
                );
            }

            var baseline = layer switch
            {
                BarLayerSpec b => b.Baseline,
                AreaLayerSpec a => a.Baseline,
                _ => 0,
            };
            if (baseline != 0)
            {
                throw new ArgumentException(
                    $"The Baseline of layer {index} is {baseline} with a {kind} position; a stack starts at 0 (design §4.1)."
                );
            }
        }

        static Column AxisX(LayerSpec layer) =>
            layer switch
            {
                ErrorBarLayerSpec e => e.X.Column,
                RuleLayerSpec r => r.X.Column,
                _ => throw new InvalidOperationException("Only error bars and rules are asked."),
            };
    }

    /// <summary>
    /// Throws unless a layer's color channels are ones rows G7c and R3e4 draw (design §4.1): a column of the table as long as
    /// the layer's elements; categories on any geom but a user's, at most 256 of them; numbers on bars, rects, points, rules,
    /// segments, and error bars; and no constant color beside the channel that colors the same thing.
    /// </summary>
    private static void ValidateColor(DataTable data, LayerSpec layer, int index, Span<ColumnRef> buffer)
    {
        if (layer.ColorBy is null && layer.FillBy is null)
        {
            return;
        }

        if (layer is CustomLayerSpec or ImageLayerSpec)
        {
            throw new ArgumentException(
                $"Layer {index} is a {layer.GetType().Name} with a color channel; a user's geom reads its own columns, and an image is colored by its raster (design §4.1)."
            );
        }

        var fill = layer is AreaLayerSpec or BandLayerSpec or BarLayerSpec or RectLayerSpec;
        if (layer.FillBy is not null && !fill)
        {
            throw new ArgumentException(
                $"Layer {index} is a {layer.GetType().Name} with a FillBy; only the fill geoms (area, band, bar, rect) have a fill."
            );
        }

        var count = AxisChannels(layer, ofX: true, buffer);
        var elements = (count > 0 ? buffer[0] : buffer[AxisChannels(layer, ofX: false, buffer) - 1]).Column.Length;
        foreach (var (channel, name) in (ReadOnlySpan<(ColumnRef?, string)>)[(layer.ColorBy, "ColorBy"), (layer.FillBy, "FillBy")])
        {
            if (channel is not { } reference)
            {
                continue;
            }

            CheckReference(data, reference, index, name);
            var column = reference.Column;
            if (column.Length != elements)
            {
                throw new ArgumentException(
                    $"The {name} column \"{data.GetName(reference.Index)}\" of layer {index} has {column.Length} elements and the layer {elements}; a color column is as long as the layer's."
                );
            }

            if (column is CategoricalColumn categories)
            {
                if (categories.CategoryCount > MaxCategories)
                {
                    throw new ArgumentException(
                        $"The {name} column \"{data.GetName(reference.Index)}\" of layer {index} has {categories.CategoryCount} categories; a color channel splits a layer into at most {MaxCategories} (design §4.1).{(layer is LineLayerSpec or StepLayerSpec ? " A line or a step of more series takes them in its Group, in one look." : string.Empty)}"
                    );
                }

                if (CategoricalX(layer) is { } x && (long)categories.CategoryCount * x.CategoryCount > MaxCategoryCells)
                {
                    throw new ArgumentException(
                        $"Layer {index} splits {x.CategoryCount} categories of x by {categories.CategoryCount} of {name}; the cells of bars, error bars, rules, lines, and steps over categories split by color hold at most {MaxCategoryCells} (2^24) of them (design §5.5.3)."
                    );
                }
            }
            else if (layer is not (BarLayerSpec or RectLayerSpec or PointLayerSpec or RuleLayerSpec or SegmentLayerSpec or ErrorBarLayerSpec))
            {
                throw new ArgumentException(
                    $"The {name} column \"{data.GetName(reference.Index)}\" of layer {index} is a {column.KindName}; a {layer.GetType().Name} is colored by categories only (design §4.1). Numbers color the elements of bars, rects, points, rules, segments, and error bars."
                );
            }
        }

        // A constant beside the channel that colors the same thing (design §4.1).
        var conflict = layer switch
        {
            LineLayerSpec l => l.ColorBy is not null && l.Style.Color is not null ? "Style.Color and ColorBy" : null,
            StepLayerSpec s => s.ColorBy is not null && s.Style.Color is not null ? "Style.Color and ColorBy" : null,
            RuleLayerSpec r => r.ColorBy is not null && r.Style.Color is not null ? "Style.Color and ColorBy" : null,
            SegmentLayerSpec s => s.ColorBy is not null && s.Style.Color is not null ? "Style.Color and ColorBy" : null,
            TextLayerSpec t => t.ColorBy is not null && t.Color is not null ? "Color and ColorBy" : null,
            PointLayerSpec p => p.ColorBy is not null && p.Color is not null ? "Color and ColorBy" : null,
            ErrorBarLayerSpec e => e.ColorBy is not null && e.Style.Color is not null ? "Style.Color and ColorBy" : null,
            AreaLayerSpec a => Fill(a.Fill, a.FillBy, a.ColorBy) ?? Outline(a.Outline, a.ColorBy),
            BandLayerSpec b => Fill(b.Fill, b.FillBy, b.ColorBy) ?? Outline(b.Outline, b.ColorBy),
            BarLayerSpec b => Fill(b.Fill, b.FillBy, b.ColorBy),
            RectLayerSpec r => Fill(r.Fill, r.FillBy, r.ColorBy),
            _ => null,
        };
        if (conflict is not null)
        {
            throw new ArgumentException(
                $"Layer {index} has both {conflict}; a constant color and a channel do not color the same thing (design §4.1)."
            );
        }

        static string? Fill(Color? fill, ColumnRef? fillBy, ColumnRef? colorBy) =>
            fill is null ? null
            : fillBy is not null ? "Fill and FillBy"
            : colorBy is not null ? "Fill and ColorBy"
            : null;

        static string? Outline(StrokeSpec? outline, ColumnRef? colorBy) =>
            outline is { Color: not null } && colorBy is not null ? "Outline's color and ColorBy" : null;
    }

    /// <summary>
    /// Throws unless a line's or a step's group is one row R3g draws (design §4.1): a categorical column of the table, whose
    /// columns have one length, of any number of categories, on a layer without a stat.
    /// </summary>
    private static void ValidateGroup(DataTable data, LayerSpec layer, int index)
    {
        if (GroupPlan.GroupOf(layer) is not { } reference)
        {
            return;
        }

        CheckReference(data, reference, index, "Group");
        if (reference.Column is not CategoricalColumn groups)
        {
            throw new ArgumentException(
                $"The Group column \"{data.GetName(reference.Index)}\" of layer {index} is a {reference.Column.KindName}; a layer is split into series by a CategoricalColumn (design §4.1)."
            );
        }

        if (layer.Stat is not null)
        {
            throw new ArgumentException(
                $"Layer {index} has a Group and a {layer.Stat.GetType().Name}; a stat's groups are the categories of its ColorBy (design §4.1)."
            );
        }

        // A hit numbers a pair of a color and a group in an int (design §6.3).
        if (layer.ColorBy is { Column: CategoricalColumn colors } && (long)colors.CategoryCount * groups.CategoryCount > int.MaxValue)
        {
            throw new ArgumentException(
                $"Layer {index} splits {colors.CategoryCount} categories of ColorBy by {groups.CategoryCount} of Group; their pairs are numbered up to {int.MaxValue} (design §6.3)."
            );
        }
    }

    /// <summary>
    /// Returns whether a layer's node, over the same kind, names other columns or another geom (design §4.8): the
    /// "data" stage.
    /// </summary>
    public static bool ChannelsDiffer(LayerSpec before, LayerSpec after, Span<ColumnRef> a, Span<ColumnRef> b)
    {
        if (before.GetType() != after.GetType())
        {
            return true;
        }

        if (before is CustomLayerSpec custom)
        {
            return !ReferenceEquals(custom.Geom, ((CustomLayerSpec)after).Geom);
        }

        // An image reads its raster (row G9).
        if (before is ImageLayerSpec image && !ReferenceEquals(image.Raster, ((ImageLayerSpec)after).Raster))
        {
            return true;
        }

        // A text layer reads its labels' column too (row G8).
        if (before is TextLayerSpec text && text.Text != ((TextLayerSpec)after).Text)
        {
            return true;
        }

        // A color column splits the layer or colors its elements (design §4.8, row G7c): another one, or a split layer's
        // outline coming or going, makes its parts again.
        if (before.ColorBy != after.ColorBy || before.FillBy != after.FillBy)
        {
            return true;
        }

        // A group column splits the layer (row R3g).
        if (GroupPlan.GroupOf(before) != GroupPlan.GroupOf(after))
        {
            return true;
        }

        // A size or a shape column is read with the layer's rows, and a shape column splits a layer on the index path
        // (design §4.2 "行 R3f の大きさと形のスケール", "差分").
        if (before is PointLayerSpec point && (point.SizeBy != ((PointLayerSpec)after).SizeBy || point.ShapeBy != ((PointLayerSpec)after).ShapeBy))
        {
            return true;
        }

        // A Z is read as X and Y are, and one that comes or goes changes the layer's plan (row K1).
        if (ZOf(before) != ZOf(after))
        {
            return true;
        }

        // A layer put on the other scale is mapped and extracted by it (design §4.8, row G6a).
        if (before.SecondaryX != after.SecondaryX || before.SecondaryY != after.SecondaryY)
        {
            return true;
        }

        // A stat is made by the workers (design §4.8, row G5b): another one, or another position of a stat layer (its bars'
        // pieces are placed in the stat), makes the layer again.
        if (
            StatsDiffer(before.Stat, after.Stat)
            || (after.Stat is not null && (PositionOf(before) != PositionOf(after) || !DodgePadding(before).Equals(DodgePadding(after))))
        )
        {
            return true;
        }

        // A stack or a fill is made by the workers (design §4.8, row G5a): one coming, going, or turning into the other makes
        // the layer again. A dodge only places the elements: it records again.
        var (was, now) = (PositionOf(before), PositionOf(after));
        if (was != now && (Stacks(was) || Stacks(now)))
        {
            return true;
        }

        if (SplitPlan.Splits(after) || Stacks(now))
        {
            var outlineChanged = (before, after) switch
            {
                (AreaLayerSpec old, AreaLayerSpec next) => (old.Outline is null) != (next.Outline is null),
                (BandLayerSpec old, BandLayerSpec next) => (old.Outline is null) != (next.Outline is null),
                _ => false,
            };
            if (outlineChanged)
            {
                return true;
            }
        }

        foreach (var ofX in (ReadOnlySpan<bool>)[true, false])
        {
            var count = AxisChannels(before, ofX, a);
            if (count != AxisChannels(after, ofX, b))
            {
                return true;
            }

            for (var i = 0; i < count; i++)
            {
                if (a[i] != b[i])
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns whether a change of node changes what the layer adds to the domains (design §4.8): a bar's or an area's
    /// Baseline, a bar's Width, or any new node of a user's geom.
    /// </summary>
    public static bool RangesDiffer(LayerSpec before, LayerSpec after) =>
        (before, after) switch
        {
            (AreaLayerSpec b, AreaLayerSpec a) => !b.Baseline.Equals(a.Baseline),
            (BarLayerSpec b, BarLayerSpec a) => !b.Baseline.Equals(a.Baseline) || b.Width != a.Width,
            (ImageLayerSpec b, ImageLayerSpec a) => b.Extent != a.Extent,

            // A new node of the same geom is how a user says its content changed: it learns again.
            (CustomLayerSpec, CustomLayerSpec) => true,
            _ => false,
        };

    /// <summary>Remembers the columns' versions before the wait.</summary>
    public void ReadVersions()
    {
        for (var i = 0; i < _columns.Length; i++)
        {
            Seen[i] = _columns[i].Version;
        }
    }

    /// <summary>Records that the layer was extracted at the versions read.</summary>
    public void MarkExtracted() => Seen.CopyTo(Extracted, 0);

    /// <summary>Returns whether a column changed between the last extraction and this Render's read.</summary>
    public bool ValuesChanged()
    {
        for (var i = 0; i < _columns.Length; i++)
        {
            if (Seen[i] != Extracted[i])
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Takes a new node of the same columns (row G7c): a split layer passes it on to its parts.</summary>
    protected virtual void OnSpecChanged(LayerSpec before, LayerSpec after) { }

    /// <summary>
    /// Returns what the layer can draw (design §4.8, row W1b1): the statistics its searches need, its workers' results, and its
    /// sorted columns' order, waited for when the indexes wait. A failure, of a worker's pass or of the data, is thrown as it
    /// was. Does not allocate once its results are there.
    /// </summary>
    public virtual LayerReadiness Poll(LayerIndexes indexes) => LayerReadiness.Ready;

    /// <summary>
    /// Answers a hit test for the layer's series or elements (design §6.3, row I2a): adds each series' hit to the scan. A layer
    /// that does not answer (rule, segment, text, a user's geom, Issue #337 Decision 4) adds nothing. Allocates nothing.
    /// </summary>
    internal virtual void Hit(ref HitScan scan) { }

    /// <summary>Gets the number of series the layer answers a hit test with: 2 for a band's two edges, else 1.</summary>
    internal virtual int HitWidth => 1;

    // The line the layer drew last, on the screen, for a selection's highlight (row I3a): a line, a step, an area's outline.
    private KeptLines? _kept;

    /// <summary>
    /// Gets or sets where the layer keeps its line when it is a series of a grouped layer (row R3g): the series share one, so
    /// that thousands of them hold no buffer each. Null for a layer that keeps its own.
    /// </summary>
    internal KeptLines? SharedLines { get; set; }

    /// <summary>
    /// Records the layer's line again over the plot, twice as wide, for a selection's highlight (design §6.4, row I3a, Issue
    /// #364 Decision 5): the caller clips it to the selected x range. A layer that keeps no line draws nothing.
    /// </summary>
    internal virtual void Highlight(RenderList list) => _kept?.Draw(list);

    /// <summary>Keeps the line the layer drew, given along and across, as the screen has it (row I3a).</summary>
    protected void KeepLine(ReadOnlySpan<Vector2> line, in LineStyle style, bool flipped)
    {
        var lines = Lines();
        var kept = lines.Space(line.Length);
        for (var i = 0; i < line.Length; i++)
        {
            kept[i] = flipped ? new Vector2(line[i].Y, line[i].X) : line[i];
        }

        lines.Add(line.Length, style);
    }

    /// <summary>Keeps a series' line from its M4 points mapped to pixels, a break where the points break (row I3a).</summary>
    protected void KeepLine(ReadOnlySpan<M4Point> points, ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, in LineStyle style, bool flipped)
    {
        var lines = Lines();
        var kept = lines.Space((2 * points.Length) + 1);
        var count = 0;
        for (var i = 0; i < points.Length; i++)
        {
            if (points[i].BreakBefore)
            {
                kept[count++] = new Vector2(float.NaN);
            }

            kept[count++] = flipped ? new Vector2((float)ys[i], (float)xs[i]) : new Vector2((float)xs[i], (float)ys[i]);
        }

        lines.Add(count, style);
    }

    /// <summary>Returns where the line goes: after the other series', or in place of the layer's last one.</summary>
    private KeptLines Lines()
    {
        if (SharedLines is { } shared)
        {
            return shared;
        }

        _kept ??= new KeptLines();
        _kept.Clear();
        return _kept;
    }

    /// <summary>
    /// Gets a value indicating whether the layer highlights a selection where it draws (design §6.4 "散布の選択", row R3c): a
    /// point layer fades its points outside the selection's region in the data layer, which a new selection then draws again.
    /// </summary>
    internal virtual bool HighlightsSelection => false;

    /// <summary>Gets the layer's elements as a selection reads them (row I3a), or null for a layer that answers none.</summary>
    internal virtual SelectionShape? Shape => null;

    /// <summary>
    /// Returns the rows of the layer a selection holds (design §6.4 "行の集合", row I3a): from <see cref="Shape"/>, or empty.
    /// A layer of parts joins its parts' rows.
    /// </summary>
    internal virtual ValueTask<Interaction.RowSelection> SelectRows(SelectionQuery query) =>
        Shape is { } shape ? query.Select(shape) : ValueTask.FromResult(Interaction.RowSelection.Empty);

    /// <summary>Returns the color a series of the layer's hits is drawn in (row I2b): where a hover marks it. The series color by default.</summary>
    internal virtual Color HitColor(int series) => SeriesColor;

    /// <summary>
    /// Returns the names of the categories a series of the layer's hits was split by, for the hover's tooltip (design §6.5,
    /// Issue #840 Decisions 15 and 18): its color's and its Group's, each null when it has none. Allocates nothing.
    /// </summary>
    internal virtual (string? Color, string? Group) HitNames(int series) => default;

    /// <summary>
    /// Returns the pixel along a hit's x is drawn at (row I2c): where a hover marks it. The x's pixel by default; a dodged bar
    /// adds its place, and a layer over categories takes its category's band (Issue #355 Decision 5).
    /// </summary>
    internal virtual double HitAlong(in GeomFrame.Axis x, in Interaction.SeriesHit hit) => HitScan.PixelOfValue(x, hit.X);

    /// <summary>
    /// Returns the pixels along and across a hit is drawn at (row R3c): where a hover marks it. <see cref="HitAlong"/> and
    /// the y's pixel by default; a point on the index path where the vertex shader put it (design §6.3 "描いた位置で測る").
    /// </summary>
    internal virtual (double Along, double Across) HitPlace(in GeomFrame.Axis x, in GeomFrame.Axis y, in Interaction.SeriesHit hit) =>
        (HitAlong(x, hit), HitScan.PixelOfValue(y, hit.Y));

    /// <summary>
    /// Returns the pixels of the box of a density's bin a hit stands for (row R3c, Issue #471 Decision 10), where a hover
    /// draws its frame; <see langword="false"/> for a hit of a row, which a hover marks with a disc.
    /// </summary>
    internal virtual bool HitBin(in GeomFrame.Axis x, in GeomFrame.Axis y, in Interaction.SeriesHit hit, out PixelBox box)
    {
        box = default;
        return false;
    }

    /// <summary>
    /// Returns the range of the scale space of the density's bin a hit stands for (row R3c, Issue #471 Decisions 9 and 17):
    /// what a click of the selection of points selects as a rectangle; <see langword="false"/> for a hit of a row.
    /// </summary>
    internal virtual bool HitBinRange(
        in GeomFrame.Axis x,
        in GeomFrame.Axis y,
        in Interaction.SeriesHit hit,
        out Interaction.ViewRange rangeX,
        out Interaction.ViewRange rangeY
    )
    {
        (rangeX, rangeY) = (default, default);
        return false;
    }

    /// <summary>Returns the middle of a category's band along, in its dodged place (row I2c): the hit's x is the category's number.</summary>
    protected double BandAlong(in GeomFrame.Axis x, int category)
    {
        if (x.Band is not { } band)
        {
            return double.NaN;
        }

        var b = HitScan.PixelOf(x, 0 - x.Domain.Origin);
        var a = HitScan.PixelOf(x, 1 - x.Domain.Origin) - b;
        var j = band.Position(category);
        var (from, to) = Place((a * j) + b, (a * (j + band.Width)) + b);
        return (from + to) / 2;
    }

    /// <summary>
    /// Gets a value indicating whether the last recording drew a stand-in for what a frame's budget left out (Issue #319): an
    /// image's tile from an ancestor, or nothing for a page of points (row R3a). The frame is then provisional, and so is a
    /// render that waits when its last round's recording did (design §5.5.2 "待つ `Render` の印"). A virtual member, so that
    /// a plot without the layer keeps none of its code.
    /// </summary>
    public virtual bool RecordedProvisional => false;

    /// <summary>
    /// Gets a value indicating whether the last recording drew the layer, a stand-in for its view included, with no part of it
    /// left out: new plans that stand by take the place of the drawn ones only then (design §4.8 "伸びる表").
    /// </summary>
    internal virtual bool HasDrawing => !RecordedProvisional;

    /// <summary>Gets the choice between raw points and a density of a point layer on the index path, which its parts share; null for others.</summary>
    internal virtual DensitySwitch? Choice => null;

    /// <summary>
    /// Gets the least share of the points of a block the last recording drew (design §5.5.2 "`Points` と予算"): below 1 for a
    /// <see cref="PointDraw.Points"/> layer over the budget, 0 when it drew none for a share under the least step, and 1 for
    /// every other layer.
    /// </summary>
    public virtual double DrawnFraction => 1;

    /// <summary>Starts a learning of both domains, before the layer adds its ranges on each axis.</summary>
    public virtual void BeginLearning() { }

    /// <summary>Adds the layer's ranges on one axis (design §4.2).</summary>
    public abstract void AddRanges(RangeSink sink, bool ofX, DataTable data);

    /// <summary>
    /// Gets a value indicating whether the layer's panel has pixel columns, over which M4 extracts its batch (design §4.8):
    /// false in three dimensions (row K1).
    /// </summary>
    public bool HasPixelColumns => ZOf(Spec) is null;

    /// <summary>Adds the layer's ranges on z (design §13.2, row K1). Nothing for a layer without a Z.</summary>
    public virtual void AddRangesZ(RangeSink sink, DataTable data) { }

    /// <summary>
    /// Adds a column's range over the layer's rows (design §5.5.3, row G6b): the whole column's statistics, or the range of its
    /// run, read once a version of the column and kept, so that learning again reads nothing. Allocates only the first time a
    /// column is read.
    /// </summary>
    protected void AddColumn(RangeSink sink, Column column, string name)
    {
        if (Rows == RowRange.All)
        {
            sink.AddColumn(column, name);
            return;
        }

        if (TryGetRange(sink, column, out var low, out var high))
        {
            sink.AddEnds(low, high, name);
        }
    }

    /// <summary>
    /// Returns a column's range over the layer's rows while a domain learns (row W1b1): through the sink's indexes, which in a
    /// frame that does not wait read only the statistics the workers computed.
    /// </summary>
    protected bool TryGetRange(RangeSink sink, Column column, out ScaleEnd low, out ScaleEnd high) =>
        sink.Indexes is { Waits: false } indexes ? TryGetRunRange(indexes, column, out low, out high) : TryGetRange(column, out low, out high);

    /// <summary>
    /// Returns a column's range over the layer's rows (row G6b): the whole column's statistics, or its run's range, kept for
    /// the version it was read at.
    /// </summary>
    protected bool TryGetRange(Column column, out ScaleEnd low, out ScaleEnd high)
    {
        if (Rows == RowRange.All)
        {
            return column.TryGetRange(out low, out high);
        }

        var version = column.Version;
        var at = -1;
        for (var i = 0; i < _runRanges.Length; i++)
        {
            if (ReferenceEquals(_runRanges[i].Column, column))
            {
                at = i;
                break;
            }
        }

        if (at < 0 || _runRanges[at].Version != version)
        {
            var found = column.TryGetRange(Rows, out var min, out var max);
            RunRangeReads++;
            if (at < 0)
            {
                at = _runRanges.Length;
                Array.Resize(ref _runRanges, at + 1);
            }

            _runRanges[at] = new RunRange(column, version, found, min, max);
        }

        (low, high) = (_runRanges[at].Min, _runRanges[at].Max);
        return _runRanges[at].Found;
    }

    /// <summary>
    /// Returns a column's range over the layer's rows from the statistics already computed (row W1b1): a run's range is kept
    /// only once every chunk it covers has them.
    /// </summary>
    private bool TryGetRunRange(LayerIndexes indexes, Column column, out ScaleEnd low, out ScaleEnd high)
    {
        if (Rows == RowRange.All)
        {
            return indexes.TryGetRange(column, Rows, out low, out high);
        }

        var version = column.Version;
        foreach (var kept in _runRanges)
        {
            if (ReferenceEquals(kept.Column, column) && kept.Version == version)
            {
                (low, high) = (kept.Min, kept.Max);
                return kept.Found;
            }
        }

        var incomplete = indexes.Incomplete;
        indexes.Incomplete = false;
        var found = indexes.TryGetRange(column, Rows, out low, out high);
        RunRangeReads++;
        if (indexes.Incomplete)
        {
            return found;
        }

        indexes.Incomplete = incomplete;
        Keep(new RunRange(column, version, found, low, high));
        return found;
    }

    /// <summary>Keeps a run's range in place of the column's older one.</summary>
    private void Keep(RunRange range)
    {
        var at = -1;
        for (var i = 0; i < _runRanges.Length; i++)
        {
            if (ReferenceEquals(_runRanges[i].Column, range.Column))
            {
                at = i;
                break;
            }
        }

        if (at < 0)
        {
            at = _runRanges.Length;
            Array.Resize(ref _runRanges, at + 1);
        }

        _runRanges[at] = range;
    }

    /// <summary>Returns the number of the layer's rows in a column of a length: all of them, or its run's.</summary>
    protected long RowCount(long length) => Rows.EndIn(length) - Math.Min(Rows.Start, length);

    /// <summary>Records the layer into the panel (design §5.5.3).</summary>
    public abstract void Record(RecordContext context);

    /// <summary>
    /// Scans the layer in its panel before any layer of the frame records (design §5.5.2 "`Auto` の切り替え"): what a point
    /// layer on the index path chooses its drawing by, for all its parts, those of every facet panel too. Nothing for others.
    /// </summary>
    internal virtual void Scan(RecordContext context) { }

    /// <summary>
    /// Has the encodings of the layer's points made for the scales (design §5.5.2 "行 R3d2 のエンコードの列"), and returns
    /// whether they are there: at once for a layer that has none.
    /// </summary>
    internal virtual bool PollEncodings(ColorScale? colors, SizeScale? sizes) => true;

    /// <summary>
    /// Takes the last frame's scan as this frame's, for a plot that does not change and keeps its list (design §5.5.2 "予算",
    /// Issue #636): the view, the spec, and the snapshot are the last scan's, so its findings stand, and the layer enters the
    /// frame's budget with them. Nothing for a layer that does not scan.
    /// </summary>
    internal virtual void Carry(RecordContext context) { }

    /// <summary>
    /// Returns whether the frame's budget chose another drawing than the one the layer's last recording drew (design §5.5.2
    /// "予算"): a kept list is then recorded again. Valid after the budget chose; false for a layer that does not scan.
    /// </summary>
    internal virtual bool DrawingChanged(RecordContext context) => false;

    /// <summary>Gets a value indicating whether the layer has a scan before the recording (<see cref="Scan"/>): a point layer on the index path, or a split of one.</summary>
    internal virtual bool Scans => false;

    /// <summary>Frees what the layer made for itself (a pyramid over its categories' extremes); the plan's pyramids stay with the plan.</summary>
    public virtual void Release() { }

    /// <summary>
    /// Keeps the rows the layer reads until <see cref="End"/>, whatever pin its plan takes next (design §3.5): the plan calls
    /// it once for a layer it made.
    /// </summary>
    internal void Hold()
    {
        _held = _dropping as RowPin;
        _held?.Retain();
    }

    /// <summary>
    /// Ends a layer its plan made: frees it (<see cref="Release"/>), which waits for the work that reads its columns, and only
    /// then lets their rows go.
    /// </summary>
    internal void End()
    {
        Release();
        _held?.Release();
        _held = null;
    }

    /// <summary>Returns the counter of the rows a layer reads when its table drops rows, or null.</summary>
    internal static RowCounter? DroppingRows(LayerSpec spec) => GrowingRows(spec) is { Kept: not null } rows ? rows : null;

    /// <summary>Returns the counter of the rows a layer reads when its table grows, or null.</summary>
    internal static RowCounter? GrowingRows(LayerSpec spec)
    {
        var channels = new ColumnRef[2];
        if (AxisChannels(spec, ofX: true, channels) == 0 && AxisChannels(spec, ofX: false, channels) == 0)
        {
            return null;
        }

        return channels[0].Column.Rows;
    }

    /// <summary>
    /// Returns a run of a layer's rows without those its table dropped, as fixed rows: for a layer that computes over all its
    /// rows at once, and so reads a pin that does not move.
    /// </summary>
    private static RowRange KeptNow(LayerSpec spec, RowRange rows) =>
        DroppingRows(spec) is { First: > 0 and var first } counter ? new RowRange(Math.Max(rows.Start, first), rows.EndIn(counter.Count)) : rows;

    /// <summary>
    /// Returns the part of an element's span of pixels its dodged place draws (design §4.1, row G5a): the span split into
    /// <see cref="DodgeSlot"/>'s count of places, this one's, less its padding, half on each side. Without a place, the span.
    /// </summary>
    protected (double From, double To) Place(double from, double to)
    {
        if (DodgeSlot is not { } slot)
        {
            return (from, to);
        }

        var place = (to - from) / slot.Count;
        var start = from + (place * slot.Index) + (place * DodgePadding(Spec) / 2);
        return (start, start + (place * (1 - DodgePadding(Spec))));
    }

    /// <summary>Returns a spec's stroke with its color, or the series color when it has none (design §4.1).</summary>
    protected LineStyle Stroke(in StrokeSpec stroke) => stroke.Resolve(SeriesColor);

    /// <summary>Gets the numeric column that colors each element of a bar or a rect layer, or null (design §4.1, row G7c).</summary>
    protected Column? ElementColors => (Spec.FillBy ?? Spec.ColorBy) is { Column: { } column and not CategoricalColumn } ? column : null;

    /// <summary>
    /// Returns a layer's columns and, after them, its column of element colors (row G7c, PR #173's review): its versions
    /// decide too whether the layer learns and records again.
    /// </summary>
    protected Column[] AndColors(params Column[] columns) => ElementColors is { } colors ? [.. columns, colors] : columns;

    /// <summary>Returns an element's color through the plot's color scale, or null when its value is NaN (design §4.1).</summary>
    protected Color? ElementColor(Column column, long index)
    {
        var value = column.DifferenceAt(index, 0);
        return double.IsNaN(value) ? null : Colors!.Of(value);
    }

    /// <summary>
    /// Returns a spec's fill, or the series color when it has none (design §4.1): at alpha 128 for an area or a band, which
    /// lie over other layers, opaque for bars and rects.
    /// </summary>
    protected Color FillOf(Color? fill, bool translucent) => fill ?? (translucent ? SeriesColor with { A = 128 } : SeriesColor);

    protected void SetColumns(params Column[] columns)
    {
        _columns = columns;
        Seen = new long[columns.Length];
        Extracted = new long[columns.Length];
        Array.Fill(Extracted, -1);
    }

    private static void CheckReference(DataTable data, ColumnRef reference, int layer, string channel)
    {
        if (reference.IsDefault)
        {
            throw new ArgumentException($"A {channel} of layer {layer} is the default reference, which names no column.");
        }

        // A layer over a table that grows may have a pin of its own (design §4.8 "伸びる表").
        if (!ReferenceEquals(reference.TableOrNull?.Origin, data.Origin))
        {
            throw new ArgumentException($"A {channel} column of layer {layer} belongs to another table than the spec's Data.");
        }
    }

    private static void CheckStored(DataTable data, ColumnRef reference, int layer, string what)
    {
        if (reference.Column is not IPyramidColumn)
        {
            throw new ArgumentException(
                $"The column \"{data.GetName(reference.Index)}\" of layer {layer} is a {reference.Column.KindName}; {what} is a stored column."
            );
        }
    }

    private static void CheckFinite(double value, int layer, string name)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentException($"The {name} of layer {layer} is {value}; it is finite.");
        }
    }

    /// <summary>
    /// Throws unless a text layer's labels and looks are ones row G8 draws (design §4.1): a label column of the table (whose
    /// columns are of one length), a format only for numbers, and a size, offsets, alignments, and a rotation in range. The
    /// names in the messages are made only to throw: the check runs on every Render.
    /// </summary>
    private static void ValidateText(DataTable data, TextLayerSpec text, int index)
    {
        CheckReference(data, text.Text, index, "text channel");
        if (text.Text.Column is CategoricalColumn && text.Format is not null)
        {
            throw new ArgumentException(
                $"The labels of layer {index} are categories, whose names are drawn as they are, and it has a Format; a format writes numbers."
            );
        }

        if (!TextBuilder.IsSize(text.Size))
        {
            TextBuilder.CheckSize(text.Size, $"Layers[{index}].Size");
        }

        if (!float.IsFinite(text.OffsetX) || !float.IsFinite(text.OffsetY))
        {
            TextBuilder.CheckOffset(text.OffsetX, $"Layers[{index}].OffsetX");
            TextBuilder.CheckOffset(text.OffsetY, $"Layers[{index}].OffsetY");
        }

        if (!TextBuilder.IsAlign(text.Horizontal, text.Vertical))
        {
            TextBuilder.CheckAlign(text.Horizontal, text.Vertical, $"Layers[{index}].Horizontal");
        }

        if (!TextBuilder.IsRotation(text.Rotation))
        {
            TextBuilder.CheckRotation(text.Rotation, $"Layers[{index}].Rotation");
        }
    }

    /// <summary>
    /// Throws unless an image layer's raster and looks are ones row G9 draws (design §4.1): a raster, and an extent, an
    /// origin, a reading, and an opacity in range. The names in the messages are made only to throw.
    /// </summary>
    private static void ValidateImage(ImageLayerSpec image, int index)
    {
        if (image.Raster is null)
        {
            throw new ArgumentNullException(nameof(image), $"The Raster of layer {index} is null.");
        }

        if (image.Extent is { } extent && !ImageBuilder.IsExtent(extent))
        {
            ImageBuilder.CheckExtent(extent, $"Layers[{index}].Extent");
        }

        if ((uint)image.Origin > (uint)RasterOrigin.Lower)
        {
            ImageBuilder.CheckOrigin(image.Origin, $"Layers[{index}].Origin");
        }

        if ((uint)image.Interpolation > (uint)RasterInterpolation.Bilinear)
        {
            ImageBuilder.CheckInterpolation(image.Interpolation, $"Layers[{index}].Interpolation");
        }

        if (!ImageBuilder.IsOpacity(image.Opacity))
        {
            ImageBuilder.CheckOpacity(image.Opacity, $"Layers[{index}].Opacity");
        }
    }

    /// <summary>Checks a point layer's members and its rows (design §5.5.2, row R3a).</summary>
    private static void ValidatePoint(DataTable data, PointLayerSpec point, int index)
    {
        if (!PointBuilder.IsSize(point.Size))
        {
            throw new ArgumentException($"The Size of layer {index} is {point.Size}; a point's size is finite, above 0, and at most 512 DIPs.");
        }

        if (!(point.Opacity is >= 0 and <= 1))
        {
            throw new ArgumentException($"The Opacity of layer {index} is {point.Opacity}; an opacity is from 0 to 1.");
        }

        if (!MarkerStyle.IsShape(point.Shape))
        {
            throw new ArgumentException($"The Shape of layer {index} is {(int)point.Shape}; a shape is a named MarkerShape value.");
        }

        // The density's members are checked on every layer, the CPU path's too: a spec keeps them when its rows grow (design
        // §4.8 "検査（行 R3b1）"). The names are made only when they throw.
        if (!PointBuilder.IsDraw(point.Draw))
        {
            throw new ArgumentOutOfRangeException($"Layers[{index}].Draw", point.Draw, $"The Draw of layer {index} is not a named PointDraw value.");
        }

        if (point.DensityThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(
                $"Layers[{index}].DensityThreshold",
                point.DensityThreshold,
                $"The DensityThreshold of layer {index} is less than 1 point."
            );
        }

        if (!PointBuilder.IsDensityNorm(point.DensityNorm))
        {
            throw new ArgumentOutOfRangeException(
                $"Layers[{index}].DensityNorm",
                point.DensityNorm,
                $"The DensityNorm of layer {index} is not a named DensityNorm value."
            );
        }

        // A map would paint every category in the same colors (design §4.8 "検査（行 R3d1）").
        if (point.DensityMap is not null && point.ColorBy is { Column: CategoricalColumn })
        {
            throw new ArgumentException(
                $"Layer {index} has a DensityMap and a ColorBy of categories, whose densities are drawn in the categories' colors; a DensityMap is for a layer without them."
            );
        }

        ValidateMarkerChannels(data, point, index, point.X.Column.Length);
    }

    /// <summary>
    /// Checks the categories of a point layer's x on the index path (design §5.5.2 "番号の列", Issue #800 Decision 5): their
    /// numbers go into the index as floats, which hold every number up to 2^24 exactly, in one array of a float a row, which
    /// holds at most <see cref="Array.MaxLength"/> rows.
    /// </summary>
    /// <exception cref="ArgumentException">More than 2^24 categories, or more rows than <see cref="Array.MaxLength"/>.</exception>
    internal static void CheckIndexedCategories(int categories, long rows, int layer)
    {
        if (rows > Array.MaxLength)
        {
            throw new ArgumentException(
                $"The x of layer {layer} has {rows} rows over categories; a point layer of more than 131,072 rows over categories holds their numbers in one array of at most {Array.MaxLength} rows (design §5.5.2)."
            );
        }

        if (categories > MaxIndexedCategories)
        {
            throw new ArgumentException(
                $"The x of layer {layer} has {categories} categories; a point layer of more than 131,072 rows over categories holds their numbers as floats, exact to {MaxIndexedCategories} (2^24) of them (design §5.5.2)."
            );
        }
    }

    /// <summary>Checks a point layer's size and shape columns (design §4.8 "検査（行 R3f）").</summary>
    private static void ValidateMarkerChannels(DataTable data, PointLayerSpec point, int index, long rows)
    {
        foreach (var (channel, name) in (ReadOnlySpan<(ColumnRef?, string)>)[(point.SizeBy, "SizeBy"), (point.ShapeBy, "ShapeBy")])
        {
            if (channel is not { } reference)
            {
                continue;
            }

            CheckReference(data, reference, index, name);
            if (reference.Column.Length != rows)
            {
                throw new ArgumentException(
                    $"The {name} column \"{data.GetName(reference.Index)}\" of layer {index} has {reference.Column.Length} elements and the layer {rows}; a size or a shape column is as long as the layer's."
                );
            }
        }

        if (point.SizeBy is { Column: CategoricalColumn } sized)
        {
            throw new ArgumentException(
                $"The SizeBy column \"{data.GetName(sized.Index)}\" of layer {index} holds categories; points are sized by numbers (design §4.8)."
            );
        }

        if (point.ShapeBy is { Column: not CategoricalColumn } shaped)
        {
            throw new ArgumentException(
                $"The ShapeBy column \"{data.GetName(shaped.Index)}\" of layer {index} is a {shaped.Column.KindName}; points are shaped by categories (design §4.8)."
            );
        }
    }

    /// <summary>
    /// Throws when a layer has more rows than its geom draws (design §5.5.2, §5.5.3): what a table that grows can pass after
    /// its spec was checked. Reads one column's length; the text layers' limit is the plot's.
    /// </summary>
    /// <exception cref="InvalidOperationException">More rows than the geom draws.</exception>
    /// <exception cref="ArgumentException">More points than 131,072 over a column that no index is built over.</exception>
    public static void CheckRows(DataTable data, LayerSpec layer, int index, CoordSpec? coord)
    {
        if (layer is PointLayerSpec point)
        {
            CheckPointRows(data, point, index, coord);
        }
        else if (coord is PolarCoordSpec)
        {
            CheckPolarElements(layer, index);
        }
    }

    private static void CheckPointRows(DataTable data, PointLayerSpec point, int index, CoordSpec? coord)
    {
        // The rows before a split: a layer split into many small parts would map every row each frame (design §5.5.2). A
        // layer of any number of rows past 131,072 is drawn from its indexes (row R3b1).
        var rows = point.X.Column.RowCount;
        if (coord is PolarCoordSpec && rows > PlotPlan.MaxPolarPoints)
        {
            throw new InvalidOperationException(
                $"Layer {index} has {rows} points in polar coordinates; a polar point layer has at most {PlotPlan.MaxPolarPoints} (requirement G-7, design §5.5.2)."
            );
        }

        if (rows <= MaxElements)
        {
            return;
        }

        // The index is built over the stored values of both columns, or over the numbers of a categorical x (row R3e1).
        if (point.X.Column is CategoricalColumn categories)
        {
            CheckIndexedCategories(categories.CategoryCount, rows, index);
        }
        else
        {
            CheckStored(data, point.X, index, "the x of a point layer of more than 131,072 rows");
        }

        CheckStored(data, point.Y, index, "the y of a point layer of more than 131,072 rows");
    }
}

/// <summary>
/// The lines a layer drew last, on the screen, for a selection's highlight (design §6.4, rows I3a and R3g): one after the
/// other in one buffer, which grows to the most points a frame drew and is then kept.
/// </summary>
internal sealed class KeptLines
{
    private Vector2[] _points = [];
    private Line[] _lines = [];
    private int _used;
    private int _count;

    /// <summary>Forgets the lines, before a recording keeps its own.</summary>
    public void Clear() => (_used, _count) = (0, 0);

    /// <summary>Returns room for the points of the next line, which <see cref="Add"/> then keeps.</summary>
    public Span<Vector2> Space(int length)
    {
        var needed = checked(_used + length);
        if (_points.Length < needed)
        {
            Array.Resize(ref _points, (int)Math.Min(Math.Max(needed, 2L * _points.Length), Array.MaxLength));
        }

        return _points.AsSpan(_used, length);
    }

    /// <summary>Keeps the first <paramref name="count"/> points of the room last given as a line.</summary>
    public void Add(int count, in LineStyle style)
    {
        if (_count == _lines.Length)
        {
            Array.Resize(ref _lines, Math.Max(1, 2 * _lines.Length));
        }

        _lines[_count++] = new Line(_used, count, style);
        _used += count;
    }

    /// <summary>Records the lines again, twice as wide.</summary>
    public void Draw(RenderList list)
    {
        foreach (ref readonly var line in _lines.AsSpan(0, _count))
        {
            if (line.Count > 1)
            {
                list.DrawPolyline(_points.AsSpan(line.Start, line.Count), line.Style with { Width = line.Style.Width * 2 });
            }
        }
    }

    private readonly record struct Line(int Start, int Count, LineStyle Style);
}

/// <summary>A column's range over a layer's run of rows, and the version it was read at (row G6b).</summary>
internal readonly record struct RunRange(Column Column, long Version, bool Found, ScaleEnd Min, ScaleEnd Max);

/// <summary>What a layer's plan needs from the plan while it is made: the shared pyramids and the M4 batch.</summary>
internal sealed class PlanBuild(
    Func<Column, PlotPyramid> pyramid,
    Func<Column, PlotPyramid?> held,
    M4Batch batch,
    int capacity,
    PlotWorkerPool pool,
    Func<Raster, RasterPyramid>? mipmap = null,
    ScaleSpec? xScale = null,
    IScale? xTransform = null,
    ScaleSpec? yScale = null,
    IScale? yTransform = null
)
{
    /// <summary>Gets or sets the position in the spec of the layer being made: messages name it (row G5b).</summary>
    public int Layer { get; set; }

    /// <summary>Gets the x scale of the layer being made, which bins are chosen in (row G5b): the primary or the secondary (row G6a).</summary>
    public ScaleSpec? XScale => xScale;

    /// <summary>Gets the x scale's transform to its space, or null for linear and time (row G5b).</summary>
    public IScale? XTransform => xTransform;

    /// <summary>Gets the y scale of the layer being made, which 2D bins choose their y bins in (row G5c).</summary>
    public ScaleSpec? YScale => yScale;

    /// <summary>Gets the y scale's transform to its space, or null for linear and time (row G5c).</summary>
    public IScale? YTransform => yTransform;

    /// <summary>
    /// Sets the scales and the M4 batch of the layer being made (row G6a): its x and its y on the primary or the secondary
    /// scale, and the batch of that pair, which M4 runs over with that pair's origins and its x scale's boundaries.
    /// </summary>
    public void Use(M4Batch layerBatch, ScaleSpec? layerX, IScale? layerXTransform, ScaleSpec? layerY, IScale? layerYTransform) =>
        (batch, xScale, xTransform, yScale, yTransform) = (layerBatch, layerX, layerXTransform, layerY, layerYTransform);

    /// <summary>Returns the mipmap the plan holds over a raster, made the first time (row G9).</summary>
    public RasterPyramid Mipmap(Raster raster) => mipmap is null ? raster.MakePyramid() : mipmap(raster);

    /// <summary>Gets or initializes what the point layers of one making share (row R3a): the makings of all panels pass one.</summary>
    public SpatialIndexing Indexing { get; init; } = new();

    /// <summary>Gets a value indicating whether the plot is in polar coordinates, which draw no density of elements (row R3e3).</summary>
    public bool IsPolar { get; init; }

    /// <summary>Gets the workers that split layers find their categories' runs and gather their rows on (row G7c).</summary>
    public PlotWorkerPool Pool => pool;

    /// <summary>Returns the pyramid the plan holds over a column, or null (row G7c).</summary>
    public PlotPyramid? Held(Column column) => held(column);

    /// <summary>Adds a series of an X column over a Y column's pyramid, and returns its number and its output.</summary>
    public (int Series, M4Point[] Output) AddSeries(Column x, Column y) => AddSeries(x, y, RowRange.All);

    /// <summary>Adds a series of a run of rows (row G7c): the series of a category whose rows lie in one run.</summary>
    public (int Series, M4Point[] Output) AddSeries(Column x, Column y, RowRange rows)
    {
        // A run of few rows writes at most a point a row (design §5.5.1): a layer of thousands of short series keeps no 4W + 2
        // points for each (row R3g).
        var output = new M4Point[rows == RowRange.All ? capacity : (int)Math.Min(capacity, rows.EndIn(y.Length) - rows.Start)];
        var series = pyramid(y).AddTo(batch, x, output, rows);

        // A series that fails fails the layer it belongs to (row W1b1).
        batch.SetTag(series, Layer);
        return (series, output);
    }
}

/// <summary>
/// The union of the ranges an axis learns (design §4.2): the columns' statistics and extra ranges (a baseline, a bar's
/// half width, a user's geom), kept as long while every end is an integer, with the names of the columns at its ends.
/// </summary>
internal sealed class RangeSink
{
    public long IntegerMin { get; private set; } = long.MaxValue;

    public long IntegerMax { get; private set; } = long.MinValue;

    public double Min { get; private set; } = double.PositiveInfinity;

    public double Max { get; private set; } = double.NegativeInfinity;

    public string MinName { get; private set; } = string.Empty;

    public string MaxName { get; private set; } = string.Empty;

    public bool Found { get; private set; }

    public bool Integer { get; private set; } = true;

    /// <summary>Gets the least baseline added, or +∞ for none.</summary>
    public double BaselineMin { get; private set; } = double.PositiveInfinity;

    /// <summary>Gets the greatest baseline added, or −∞ for none.</summary>
    public double BaselineMax { get; private set; } = double.NegativeInfinity;

    public void Reset()
    {
        (IntegerMin, IntegerMax, Min, Max) = (long.MaxValue, long.MinValue, double.PositiveInfinity, double.NegativeInfinity);
        (MinName, MaxName, Found, Integer) = (string.Empty, string.Empty, false, true);
        (BaselineMin, BaselineMax) = (double.PositiveInfinity, double.NegativeInfinity);
    }

    /// <summary>Returns what the sink holds, so that a layer that fails can be taken out again with <see cref="Restore"/>.</summary>
    public State Save() => new(IntegerMin, IntegerMax, Min, Max, MinName, MaxName, Found, Integer, BaselineMin, BaselineMax);

    /// <summary>Puts back what <see cref="Save"/> returned.</summary>
    public void Restore(in State state)
    {
        (IntegerMin, IntegerMax, Min, Max, MinName) = (state.IntegerMin, state.IntegerMax, state.Min, state.Max, state.MinName);
        (MaxName, Found, Integer, BaselineMin, BaselineMax) = (state.MaxName, state.Found, state.Integer, state.BaselineMin, state.BaselineMax);
    }

    /// <summary>
    /// Adds an area's or a bar's baseline, held apart until the plan knows the transform: a baseline the scale does not map
    /// to a finite value (0 on log) is the panel's edge, not a domain's end (design §4.2, §5.5.3).
    /// </summary>
    public void AddBaseline(double value) => (BaselineMin, BaselineMax) = (Math.Min(BaselineMin, value), Math.Max(BaselineMax, value));

    /// <summary>
    /// Gets or sets how the ranges are read (row W1b1): null computes every chunk's statistics on the caller; indexes that do
    /// not wait read only those the workers computed.
    /// </summary>
    public LayerIndexes? Indexes { get; set; }

    /// <summary>Adds a column's range of values that are not NaN, or nothing when it has none; throws for an infinite end.</summary>
    public void AddColumn(Column column, string name)
    {
        var found = Indexes is { } indexes
            ? indexes.TryGetRange(column, RowRange.All, out var low, out var high)
            : column.TryGetRange(out low, out high);
        if (found)
        {
            AddEnds(low, high, name);
        }
    }

    /// <summary>Adds a column's range of values that are not NaN; throws for an infinite end.</summary>
    public void AddEnds(ScaleEnd low, ScaleEnd high, string name)
    {
        if (!double.IsFinite(low.Value) || !double.IsFinite(high.Value))
        {
            throw new InvalidOperationException(
                $"The column \"{name}\" holds {(double.IsFinite(low.Value) ? high.Value : low.Value)}, so a learned domain would have an infinite end; give the scale a domain with WithDomain."
            );
        }

        Add(low, high, name);
    }

    /// <summary>
    /// Adds a range of ends; throws, adding nothing, when the union's width would not be a finite double (design §4.8 "範囲の幅"),
    /// so that the layer that brings the far end fails and the others still learn.
    /// </summary>
    public void Add(ScaleEnd low, ScaleEnd high, string name)
    {
        var (min, max) = (Math.Min(Min, low.Value), Math.Max(Max, high.Value));
        if (!ScaleRange.IsFiniteWidth(min, max))
        {
            throw new InvalidOperationException(
                $"The column \"{name}\" holds values from {low.Value} to {high.Value}, so a learned domain from {min} to {max} would have a width that is not a finite double; give the scale a domain with WithDomain."
            );
        }

        Integer &= low.IsInteger && high.IsInteger;
        if (low.IsInteger && high.IsInteger)
        {
            (IntegerMin, IntegerMax) = (Math.Min(IntegerMin, low.Integer), Math.Max(IntegerMax, high.Integer));
        }

        (MinName, MaxName) = (low.Value < Min ? name : MinName, high.Value > Max ? name : MaxName);
        (Min, Max, Found) = (min, max, true);
    }

    /// <summary>
    /// Adds a range of doubles: a baseline, a bar's widened ends. A whole value inside the range of long counts as an
    /// integer, which it converts to exactly, so that a whole baseline keeps a long column's domain exact.
    /// </summary>
    public void Add(double low, double high, string name) => Add(End(low), End(high), name);

    // -2^63 is a long; 2^63 is not.
    private static ScaleEnd End(double value) =>
        value >= long.MinValue && value < -(double)long.MinValue && value == Math.Floor(value) ? ScaleEnd.Of((long)value) : ScaleEnd.Of(value);

    /// <summary>What a <see cref="RangeSink"/> holds.</summary>
    internal readonly record struct State(
        long IntegerMin,
        long IntegerMax,
        double Min,
        double Max,
        string MinName,
        string MaxName,
        bool Found,
        bool Integer,
        double BaselineMin,
        double BaselineMax
    );
}

/// <summary>
/// What every layer records with (design §4.4, §5.5.3): the list, the batch's results, the cartesian mapping of each axis,
/// the boundaries of the pixel columns, and work buffers kept from frame to frame. A layer computes along × across: x
/// pixels along the x axis and y pixels along the y axis, whichever side each runs on; the drawing methods here swap
/// them into the target's (horizontal, vertical) when the coordinate system is flipped (row G10), and map them from the
/// stretched space to the circle when it is polar (row G11): a line cut into pieces that follow the curve, and the fills
/// of a layer as polar trapezoids of one shape.
/// </summary>
internal sealed class RecordContext(PlotGuides guides, M4Batch batch, RenderList list, GeomFrame frame)
{
    private readonly double[] _one = new double[1];
    private readonly double[] _oneMapped = new double[1];
    private readonly double[][] _elements =
    [
        [],
        [],
        [],
        [],
    ];

    private double[] _values = new double[64];
    private double[] _mapped = new double[64];
    private Vector2[] _points = new Vector2[64];
    private Vector2[] _stepPoints = [];
    private Color[] _markerColors = [];
    private float[] _markerSizes = [];
    private MarkerShape[] _markerShapes = [];
    private ColumnTrapezoid[] _trapezoids = new ColumnTrapezoid[64];
    private Vector2[] _polarPoints = new Vector2[256];
    private PolarSegment[] _polarSegments = new PolarSegment[64];
    private SectorTrapezoid[] _sectors = new SectorTrapezoid[64];
    private int _pendingSectors;
    private Color _pendingFill;
    private double[] _yBoundaries = [];
    private int _yBoundaryHeight = -1;
    private ScaleRange _yBoundaryDomain = ScaleRange.None;
    private IScale? _yBoundaryTransform;

    /// <summary>Gets or sets the list the layers record into: the plan's, or one aside that no frame draws (design §4.8 "伸びる表").</summary>
    public RenderList List
    {
        get => list;
        set => list = value;
    }

    /// <summary>Gets the M4 batch the layer being recorded reads its series' results from: its pair of scales' (row G6a).</summary>
    public M4Batch Batch { get; private set; } = batch;

    public PlotGuides Guides => guides;

    public GeomFrame Frame => frame;

    /// <summary>Gets the text engine the guides measure with (row G8): a text layer measures its labels with it.</summary>
    public TextEngine Text => guides.Text;

    /// <summary>Gets the residency cache the image layers ask for their tiles (row G9): the backend's, or the plan's own.</summary>
    public ResidencyCache Images { get; init; } = new();

    /// <summary>
    /// Gets the budget of the point layers on the index path (design §5.5.2 "予算", "キャッシュを分け合う計画"): the residency
    /// cache's one, which the plan alone or the figure that draws begins, so that one choice reads every layer of the
    /// drawing plan and the other plans' last raw bytes.
    /// </summary>
    public PointBudget Budget => Images.PointBudget;

    /// <summary>Gets the panel's box in three dimensions, which the layers with a Z record with (design §13.2, row K1).</summary>
    public required PanelSpace3D Space { get; init; }

    /// <summary>Gets or sets the number of the plot in its figure, 0 for a plot alone (design §5.5.2 "替える順").</summary>
    public int Plot { get; set; }

    /// <summary>
    /// Gets or sets the number of the plot's panel being scanned before the recording, whose <see cref="PointDraw.Auto"/>
    /// layers' counts and times are summed (design §5.5.2 "重なる層の和").
    /// </summary>
    public int PanelNumber { get; set; }

    /// <summary>
    /// Gets or sets the machine's scale of the predicted GPU time (design §5.5.2 "ほかの機械"): 1 for the reference machine,
    /// finite and above 0. An <see cref="PointDraw.Auto"/> layer compares its predicted times, and a panel its sums, times
    /// this scale. The plan sets it each Render to the user's <see cref="FrameTick.GpuTimeScale"/> times the clock's ratio
    /// (<see cref="FrameTick.UserRatio"/>, design §5.5.2 "クロックを追う比").
    /// </summary>
    public double GpuTimeScale { get; set; } = 1;

    /// <summary>Gets or sets the spec's theme, set before each recording (row G8): a text layer's font and locale.</summary>
    public Theme Theme { get; set; } = Theme.Light;

    public GeomFrame.Axis X { get; private set; }

    public GeomFrame.Axis Y { get; private set; }

    /// <summary>Gets the origin the X columns are read in: the x domain's without a transform, 0 with one (design §4.2).</summary>
    public long XOrigin { get; private set; }

    /// <summary>Gets the origin the Y columns are read in.</summary>
    public long YOrigin { get; private set; }

    /// <summary>Gets the W + 1 boundaries of the pixel columns, as differences from <see cref="XOrigin"/>.</summary>
    public ArraySegment<double> Boundaries { get; private set; } = ArraySegment<double>.Empty;

    public float Scale { get; private set; }

    /// <summary>Gets a value indicating whether x runs on the vertical side and y on the horizontal one (row G10).</summary>
    public bool Flipped { get; private set; }

    /// <summary>Gets the panel's cartesian transform (design §4.4): of the stretched space when polar.</summary>
    public CartesianTransform Transform { get; private set; }

    /// <summary>Gets the panel's rectangle, in whole pixels, whatever the coordinate system.</summary>
    public (int Left, int Top, int Width, int Height) Panel { get; private set; }

    /// <summary>Gets a value indicating whether the coordinate system is polar (row G11): then <see cref="X"/> and <see cref="Y"/> are of the stretched space.</summary>
    public bool Polar { get; private set; }

    /// <summary>Gets the polar transform, when <see cref="Polar"/>.</summary>
    public PolarTransform PolarMap { get; private set; }

    /// <summary>
    /// Gets or sets the number of the list's region of the plot's selection on the panel, which the point layers highlight
    /// (design §6.4 "散布の選択", row R3c); 0 when no selection stands there.
    /// </summary>
    public int Highlight { get; set; }

    /// <summary>
    /// Returns whether a point along × across lies in the region of the panel's selection, as the shaders judge a resident
    /// marker's center (design §6.4 "見た目", row R3c): true when no selection stands there.
    /// </summary>
    public bool Holds(float along, float across) =>
        Highlight == 0 || list.Holds(Highlight, Flipped ? new Vector2(across, along) : new Vector2(along, across));

    /// <summary>
    /// Records a rectangle between two x pixels and two y pixels as <see cref="DrawRect"/> does, its part outside the region of
    /// the panel's selection faded to <see cref="HighlightRegion.Faded"/> of its alpha (design §6.4 "密度の強調", row R3c): a
    /// rectangle's or an x range's region cuts it in five at most, a lasso's mask in runs of a pixel row, a pixel by its center
    /// (<see cref="RenderList.DrawRectCutByMask"/>, which leaves out the rectangle's part past the panel).
    /// </summary>
    public void DrawHighlighted(double x0, double x1, double y0, double y1, Color fill)
    {
        if (Highlight == 0)
        {
            DrawRect(x0, x1, y0, y1, fill);
            return;
        }

        if (!double.IsFinite(x0) || !double.IsFinite(x1) || !double.IsFinite(y0) || !double.IsFinite(y1))
        {
            return;
        }

        var faded = fill with { A = (byte)Math.Round(fill.A * HighlightRegion.Faded) };
        var (a0, a1, c0, c1) = ((float)Math.Min(x0, x1), (float)Math.Max(x0, x1), (float)Math.Min(y0, y1), (float)Math.Max(y0, y1));
        var (left, top, right, bottom) = Flipped ? (c0, a0, c1, a1) : (a0, c0, a1, c1);
        var region = list.Highlights[Highlight - 1];
        if (region.MaskStride == 0)
        {
            var box = region.Box;
            var (inLeft, inTop, inRight, inBottom) = (
                MathF.Max(left, box.X),
                MathF.Max(top, box.Y),
                MathF.Min(right, box.Z),
                MathF.Min(bottom, box.W)
            );
            if (!(inLeft < inRight && inTop < inBottom))
            {
                Fill(left, top, right, bottom, faded);
                return;
            }

            Fill(left, top, right, inTop, faded);
            Fill(left, inBottom, right, bottom, faded);
            Fill(left, inTop, inLeft, inBottom, faded);
            Fill(inRight, inTop, right, inBottom, faded);
            Fill(inLeft, inTop, inRight, inBottom, fill);
            return;
        }

        list.DrawRectCutByMask(Highlight, left, top, right, bottom, fill, faded);

        void Fill(float x, float y, float xEnd, float yEnd, Color color)
        {
            if (xEnd > x && yEnd > y)
            {
                list.DrawRect(x, y, xEnd - x, yEnd - y, color);
            }
        }
    }

    public void Begin(
        in GeomFrame.Axis x,
        in GeomFrame.Axis y,
        ArraySegment<double> boundaries,
        float scale,
        bool flipped,
        (int Left, int Top, int Width, int Height) panel,
        PolarTransform? polar
    )
    {
        (X, Y, Boundaries, Scale, Flipped, Transform) = (x, y, boundaries, scale, flipped, CartesianTransform.Create(x, y));
        (Panel, Polar, PolarMap, _pendingSectors) = (panel, polar.HasValue, polar.GetValueOrDefault(), 0);
        XOrigin = x.Transform is null ? x.Domain.Origin : 0;
        YOrigin = y.Transform is null ? y.Domain.Origin : 0;
    }

    /// <summary>
    /// Begins a panel in three dimensions (design §13.2, row K1): its layers map their values through <see cref="Space"/>, and
    /// the axes of two dimensions stay those of the last panel, which such a layer does not read.
    /// </summary>
    public void BeginSpace(float scale, (int Left, int Top, int Width, int Height) panel) =>
        (Scale, Flipped, Panel, Polar, _pendingSectors) = (scale, false, panel, false, 0);

    /// <summary>Sets the M4 batch of the layer about to be recorded (row G6a): the batch of its pair of scales.</summary>
    public void Use(M4Batch layerBatch) => Batch = layerBatch;

    /// <summary>Sets the panel's clip back, after a layer that may have changed it.</summary>
    public void ClipToPanel() => list.SetClip(Panel.Left, Panel.Top, Panel.Width, Panel.Height);

    /// <summary>
    /// Records the polar trapezoids of the rectangles drawn since the last flush as one shape (design §5.1): a layer's fills
    /// are one call, so that bars that touch leave no seam. Called after each layer, and by a rectangle of another fill than
    /// the pending ones (rows G7c and G5a); a layer that draws rectangles draws no line.
    /// </summary>
    public void Flush()
    {
        if (_pendingSectors > 0)
        {
            list.DrawSectors(_sectors.AsSpan(0, _pendingSectors), Center, _pendingFill);
            _pendingSectors = 0;
        }
    }

    /// <summary>
    /// Records a polyline of along × across points, swapped in place when flipped, with its style's DIPs scaled. The caller
    /// does not use the points afterwards: flipped, they hold the target's coordinates.
    /// </summary>
    public void DrawPolyline(Span<Vector2> points, in LineStyle style)
    {
        if (Polar)
        {
            var count = PolarMap.Polyline(points, ref _polarPoints);
            list.DrawPolyline(_polarPoints.AsSpan(0, count), guides.Scaled(style));
            return;
        }

        if (Flipped)
        {
            foreach (ref var point in points)
            {
                point = new Vector2(point.Y, point.X);
            }
        }

        list.DrawPolyline(points, guides.Scaled(style));
    }

    /// <summary>
    /// Returns room for the elements of one layer of its own colors (design §5.3 "線分ごとの色", row R3e4), for the caller to
    /// write along × across in place and record with <see cref="DrawElementLines"/>.
    /// </summary>
    public Span<ElementLineRecord> ElementLineSpace(int count) => list.ElementLineSpace(count);

    /// <summary>
    /// Records the elements written into the room of <see cref="ElementLineSpace"/> as one call, swapped in place when
    /// flipped, with the style's DIPs scaled: an error bar's caps run along the target's x, or its y when flipped (Issue #799
    /// Decision 6).
    /// </summary>
    public void DrawElementLines(Span<ElementLineRecord> written, int parts, in LineStyle style)
    {
        if (Polar)
        {
            DrawPolarElementLines(written, parts, style);
            return;
        }

        if (Flipped)
        {
            foreach (ref var element in written)
            {
                element = new ElementLineRecord(
                    new Vector2(element.A.Y, element.A.X),
                    new Vector2(element.B.Y, element.B.X),
                    element.Cap,
                    element.Color
                );
            }
        }

        list.DrawElementLines(written.Length, parts, guides.Scaled(style), capsAlongY: Flipped);
    }

    /// <summary>
    /// Records segments of their own colors written into the room of <see cref="ElementLineSpace"/> along × across (design §5.3
    /// "線分ごとの色", row R3e4): as <see cref="DrawElementLines"/> with one part, or on a polar panel each segment moved in
    /// place to the (θ, ρ) of its part between the edges and the number of its first chord, for the shader to cut into the
    /// chords of §4.4 (design §5.3 "らせんの segment", Issue #810 Decisions 11 and 15). A segment outside the edges is left out.
    /// </summary>
    public void DrawElementSegments(Span<ElementLineRecord> written, in LineStyle style)
    {
        if (!Polar)
        {
            DrawElementLines(written, 1, style);
            return;
        }

        var map = PolarMap;
        var (kept, chords) = (0, 0);
        foreach (ref readonly var element in written)
        {
            if (map.Chords(element.A, element.B, out var start, out var end, out var n))
            {
                written[kept++] = new ElementLineRecord(start, end, RenderList.ChordBits(chords), element.Color);
                chords += n;
            }
        }

        list.DrawPolarSegmentLines(kept, guides.Scaled(style), Center, chords);
    }

    /// <summary>
    /// Records segments of one color, a polyline of (a, b, NaN) triples along × across (design §5.5.3 "線のまとめ方"): as
    /// <see cref="DrawPolyline"/>, or on a polar panel each segment's part between the edges as the (θ, ρ) of its ends, for the
    /// shader to cut into the chords of §4.4, one shape as the polyline is (design §5.3 "らせんの segment", Issue #810
    /// Decision 15).
    /// </summary>
    public void DrawSegments(Span<Vector2> triples, in LineStyle style)
    {
        if (!Polar)
        {
            DrawPolyline(triples, style);
            return;
        }

        var map = PolarMap;
        var count = 0;
        for (var i = 0; i + 1 < triples.Length; i += 3)
        {
            if (map.Chords(triples[i], triples[i + 1], out var start, out var end, out var n))
            {
                if (count == _polarSegments.Length)
                {
                    Array.Resize(ref _polarSegments, _polarSegments.Length * 2);
                }

                _polarSegments[count++] = new PolarSegment(start, end, n);
            }
        }

        list.DrawPolarSegments(_polarSegments.AsSpan(0, count), Center, guides.Scaled(style));
    }

    /// <summary>
    /// Records rules and error bars written along × across in the stretched space as a polar panel's radial lines and arcs
    /// (design §5.3 "polar", Issue #810 Decision 8): each end moved in place to (θ, ρ), the caps' half length to an angle when
    /// they lie along the angle (theta = x), and S counted as the most sectors of an arc that is drawn, ⌈√(ρ Δθ² / (8ε))⌉.
    /// </summary>
    private void DrawPolarElementLines(Span<ElementLineRecord> written, int parts, in LineStyle style)
    {
        var map = PolarMap;
        var (inner, outer) = (map.RadiusOf(0), map.RadiusOf(map.Radius - map.Inner + PolarTransform.OuterTolerance));
        var turn = 2 * Math.PI / map.Circumference;
        var capsArcs = map.ThetaIsX;
        var sectors = 1;
        foreach (ref var element in written)
        {
            var (a0, c0) = map.ThetaIsX ? (element.A.X, element.A.Y) : (element.A.Y, element.A.X);
            var (a1, c1) = map.ThetaIsX ? (element.B.X, element.B.Y) : (element.B.Y, element.B.X);
            var (theta0, rho0) = ((float)map.Theta(a0), (float)map.RadiusOf(c0));
            var (theta1, rho1) = ((float)map.Theta(a1), (float)map.RadiusOf(c1));

            // Equal angle pixels give equal angles: a radial line keeps θ1 == θ0, an arc ρ1 == ρ0 (design §5.3 "記録").
            if (a1 == a0)
            {
                theta1 = theta0;
            }

            if (c1 == c0)
            {
                rho1 = rho0;
            }

            var cap = capsArcs ? (float)(element.Cap * turn) : element.Cap;
            element = new ElementLineRecord(new Vector2(theta0, rho0), new Vector2(theta1, rho1), cap, element.Color);
            if (theta1 != theta0 && rho0 >= inner && rho0 <= outer)
            {
                sectors = Math.Max(sectors, ElementLinePolar.SectorsOf(rho0, Math.Abs(theta1 - theta0)));
            }

            if (parts == 3 && capsArcs)
            {
                foreach (var rho in (ReadOnlySpan<float>)[rho0, rho1])
                {
                    if (rho >= inner && rho <= outer)
                    {
                        sectors = Math.Max(sectors, ElementLinePolar.SectorsOf(rho, 2 * cap));
                    }
                }
            }
        }

        list.DrawPolarElementLines(
            written.Length,
            parts,
            guides.Scaled(style),
            new ElementLinePolar(true, Center, (float)inner, (float)outer, sectors, capsArcs)
        );
    }

    /// <summary>
    /// Records markers at along × across points, moved in place to the target's points (swapped when flipped, on the circle
    /// when polar), with the style's DIPs scaled. A point that does not map, or that falls in a polar hole, is NaN and draws
    /// nothing. The caller does not use the points afterwards.
    /// </summary>
    public void DrawMarkers(Span<Vector2> points, ReadOnlySpan<Color> colors, in MarkerStyle style) =>
        DrawMarkers(points, colors, default, default, style);

    /// <summary>
    /// Records markers as <see cref="DrawMarkers(Span{Vector2}, ReadOnlySpan{Color}, in MarkerStyle)"/> does, each with its
    /// own size and shape where the span is not empty (design §5.5.2 "大きさと形のチャネル"). The sizes are physical
    /// pixels already; the style's size is DIPs, scaled here.
    /// </summary>
    public void DrawMarkers(
        Span<Vector2> points,
        ReadOnlySpan<Color> colors,
        ReadOnlySpan<float> sizes,
        ReadOnlySpan<MarkerShape> shapes,
        in MarkerStyle style
    )
    {
        if (Polar)
        {
            foreach (ref var point in points)
            {
                var mapped = PolarMap.Map(point.X, point.Y);
                point = new Vector2((float)mapped.X, (float)mapped.Y);
            }
        }
        else if (Flipped)
        {
            foreach (ref var point in points)
            {
                point = new Vector2(point.Y, point.X);
            }
        }

        // A cross's lines are as wide as an annotation's: a DIP, in whole pixels (design §5.1).
        var scaled = style with { Size = style.Size * Scale, Stroke = MathF.Max(1, MathF.Round(Scale)) };
        if (!sizes.IsEmpty || !shapes.IsEmpty)
        {
            list.DrawMarkers(points, colors, sizes, shapes, scaled);
        }
        else if (colors.IsEmpty)
        {
            list.DrawMarkers(points, scaled);
        }
        else
        {
            list.DrawMarkers(points, colors, scaled);
        }
    }

    /// <summary>Returns a buffer of colors kept from frame to frame, for the markers of one layer.</summary>
    public Span<Color> MarkerColors(int length)
    {
        Ensure(ref _markerColors, length);
        return _markerColors.AsSpan(0, length);
    }

    /// <summary>Returns a buffer of sizes kept from frame to frame, for the markers of one layer.</summary>
    public Span<float> MarkerSizes(int length)
    {
        Ensure(ref _markerSizes, length);
        return _markerSizes.AsSpan(0, length);
    }

    /// <summary>Returns a buffer of shapes kept from frame to frame, for the markers of one layer.</summary>
    public Span<MarkerShape> MarkerShapes(int length)
    {
        Ensure(ref _markerShapes, length);
        return _markerShapes.AsSpan(0, length);
    }

    /// <summary>Records a rectangle between two x pixels and two y pixels, in either order; nothing when one is not finite.</summary>
    public void DrawRect(double x0, double x1, double y0, double y1, Color fill)
    {
        if (Polar)
        {
            if (PolarMap.Rect(x0, x1, y0, y1, out var sector))
            {
                // A shape is one fill: rectangles of another fill (a stacked group, a bar colored by its value) start one of their own.
                if (_pendingSectors > 0 && _pendingFill != fill)
                {
                    Flush();
                }

                Ensure(ref _sectors, _pendingSectors + 1);
                _sectors[_pendingSectors++] = sector;
                _pendingFill = fill;
            }

            return;
        }

        if (!double.IsFinite(x0) || !double.IsFinite(x1) || !double.IsFinite(y0) || !double.IsFinite(y1))
        {
            return;
        }

        var (left, top, width, height) = ((float)Math.Min(x0, x1), (float)Math.Min(y0, y1), (float)Math.Abs(x1 - x0), (float)Math.Abs(y1 - y0));
        if (Flipped)
        {
            list.DrawRect(top, left, height, width, fill);
        }
        else
        {
            list.DrawRect(left, top, width, height, fill);
        }
    }

    /// <summary>
    /// Records trapezoids whose sides are x pixels and whose edges are y pixels: horizontal ones when flipped, and one shape of
    /// polar trapezoids when polar.
    /// </summary>
    public void DrawColumns(ReadOnlySpan<ColumnTrapezoid> columns, Color fill)
    {
        if (!Polar)
        {
            list.DrawColumns(columns, fill, Flipped ? ColumnAxis.Horizontal : ColumnAxis.Vertical);
            return;
        }

        // The buffer of the rectangles is free: an area or a band draws no rectangle. A column is at most 6 pieces, each cut in
        // up to 3 at the outer edge (row I1b).
        Ensure(ref _sectors, 18 * columns.Length);
        var count = 0;
        foreach (ref readonly var column in columns)
        {
            count += PolarMap.Columns(column, _sectors.AsSpan(count));
        }

        list.DrawSectors(_sectors.AsSpan(0, count), Center, fill);
    }

    private Vector2 Center => new((float)PolarMap.CenterX, (float)PolarMap.CenterY);

    /// <summary>Returns the x pixel of a difference from <see cref="XOrigin"/>, through the transform; NaN when it does not map.</summary>
    public double PixelX(double d) => Pixel(X, d, ofX: true);

    /// <summary>Returns the y pixel of a difference from <see cref="YOrigin"/>, through the transform; NaN when it does not map.</summary>
    public double PixelY(double d) => Pixel(Y, d, ofX: false);

    /// <summary>
    /// Returns the y pixel of a baseline in data units, at the panel's edge where y is least when it does not map, or the
    /// nearest edge when it lies outside (design §5.5.3).
    /// </summary>
    public double BaselinePixel(double value)
    {
        var pixel = PixelY(value - YOrigin);
        var bottom = Y.Offset + (Y.Descending ? Y.Size : 0);
        return double.IsFinite(pixel) ? Math.Clamp(pixel, Y.Offset, Y.Offset + Y.Size) : bottom;
    }

    /// <summary>Returns the pixel of a column's element on the x axis.</summary>
    public double ElementX(Column column, long index) => PixelX(column.DifferenceAt(index, XOrigin));

    /// <summary>Returns the pixel of a column's element on the y axis.</summary>
    public double ElementY(Column column, long index) => PixelY(column.DifferenceAt(index, YOrigin));

    /// <summary>
    /// Maps a run of a column's elements, <paramref name="length"/> from <paramref name="first"/>, to pixels on one axis into
    /// a buffer kept from frame to frame (row I2c): element <paramref name="first"/> + i at i, which the layer's hit test reads
    /// after. A part of a split layer over a run of the layer's rows maps only its run (Issue #459).
    /// </summary>
    public ReadOnlySpan<double> ElementPixelsInto(Column column, bool ofX, ref double[] pixels, long first, int length)
    {
        Ensure(ref pixels, length);
        Ensure(ref _values, length);
        var values = _values.AsSpan(0, length);
        var mapped = pixels.AsSpan(0, length);
        column.ReadDifferences(values, ofX ? XOrigin : YOrigin, first);
        MapAxis(Transform, ofX ? X : Y, values, mapped, ofX);
        return mapped;
    }

    /// <summary>
    /// Writes the pixels along of the middles of the bands of a run of a categorical column's rows, <paramref name="length"/>
    /// from <paramref name="first"/>, into a buffer kept from frame to frame (row R3e1, Issue #504 Decision 10): row
    /// <paramref name="first"/> + i at i, NaN for a missing category or an x that is not a band.
    /// </summary>
    public ReadOnlySpan<double> BandMiddlesInto(CategoricalColumn column, ref double[] pixels, long first, int length)
    {
        Ensure(ref pixels, length);
        var mapped = pixels.AsSpan(0, length);
        if (X.Band is not { } band)
        {
            mapped.Fill(double.NaN);
            return mapped;
        }

        // A band's pixels are linear in its position: pixel(j) = a · j + b, its middle at j + Width / 2.
        var b = PixelX(0 - XOrigin);
        var a = PixelX(1 - XOrigin) - b;
        b += a * band.Width / 2;
        for (var i = 0; i < length; i++)
        {
            var code = column.GetCode(first + i);
            mapped[i] = code < 0 ? double.NaN : (a * band.Position(code)) + b;
        }

        return mapped;
    }

    /// <summary>
    /// Maps a run of a column's elements, <paramref name="length"/> from <paramref name="first"/>, to pixels on one axis into
    /// one of four buffers kept from frame to frame (a segment's and a text's columns, design §5.5.3): element
    /// <paramref name="first"/> + i at i. A part of a split layer maps only its run (Issue #459).
    /// </summary>
    public ReadOnlySpan<double> ElementPixels(Column column, bool ofX, int slot, long first, int length) =>
        ElementPixelsInto(column, ofX, ref _elements[slot], first, length);

    /// <summary>
    /// Maps a series' M4 points to pixels, both coordinates at once through the transforms' spans (design §4.2), and returns
    /// them; a point whose coordinate does not map is NaN.
    /// </summary>
    public int MapSeries(ReadOnlySpan<M4Point> points, out ReadOnlySpan<double> xs, out ReadOnlySpan<double> ys)
    {
        var n = points.Length;
        Ensure(ref _values, 2 * n);
        Ensure(ref _mapped, 2 * n);
        var x = _values.AsSpan(0, n);
        var y = _values.AsSpan(n, n);
        for (var i = 0; i < n; i++)
        {
            (x[i], y[i]) = (points[i].X, points[i].Y);
        }

        MapAxis(Transform, X, x, _mapped.AsSpan(0, n), ofX: true);
        MapAxis(Transform, Y, y, _mapped.AsSpan(n, n), ofX: false);
        xs = _mapped.AsSpan(0, n);
        ys = _mapped.AsSpan(n, n);
        return n;
    }

    /// <summary>Gets a point buffer of at least a length, kept from frame to frame.</summary>
    public Span<Vector2> Points(int length)
    {
        Ensure(ref _points, length);
        return _points;
    }

    /// <summary>
    /// Gets a second point buffer of at least a length, kept from frame to frame: a step over categories turns the points of
    /// <see cref="Points"/> into it (row R3e1).
    /// </summary>
    public Span<Vector2> StepPoints(int length)
    {
        Ensure(ref _stepPoints, length);
        return _stepPoints;
    }

    /// <summary>Gets a trapezoid buffer of at least a length.</summary>
    public Span<ColumnTrapezoid> Trapezoids(int length)
    {
        Ensure(ref _trapezoids, length);
        return _trapezoids;
    }

    /// <summary>Records a series as a polyline, broken where M4 broke it and where a point does not map (design §5.1).</summary>
    public void Polyline(ReadOnlySpan<M4Point> points, ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, in LineStyle style)
    {
        var buffer = Points((2 * points.Length) + 1);
        var count = 0;
        for (var i = 0; i < points.Length; i++)
        {
            if (points[i].BreakBefore)
            {
                buffer[count++] = new Vector2(float.NaN);
            }

            buffer[count++] = new Vector2((float)xs[i], (float)ys[i]);
        }

        DrawPolyline(buffer[..count], style);
    }

    /// <summary>
    /// Returns the H + 1 boundaries of the pixel rows over the y domain, as differences from <see cref="YOrigin"/> in data
    /// units, from the bottom (design §5.5.3, a horizontal rule). Made again when the domain, the transform, or the height
    /// changes, in a buffer that grows to the tallest panel's and never shrinks: a height up to the tallest seen allocates nothing (Issue #474).
    /// </summary>
    public ReadOnlySpan<double> YBoundaries()
    {
        var domain = Y.Domain;
        var height = Y.Size;
        if (_yBoundaryDomain == domain && ReferenceEquals(_yBoundaryTransform, Y.Transform) && _yBoundaryHeight == height)
        {
            return _yBoundaries.AsSpan(0, height + 1);
        }

        if (_yBoundaries.Length < height + 1)
        {
            _yBoundaries = new double[Math.Max(height + 1, 2 * _yBoundaries.Length)];
        }

        // Until the buffer holds this domain's boundaries, it holds no height's: a transform that throws leaves none.
        _yBoundaryHeight = -1;

        // The width over the pixels first, and the upper difference itself last, as the x boundaries (design §4.8 "描く").
        var step = (domain.Upper - domain.Lower) / height;
        for (var k = 0; k <= height; k++)
        {
            var s = k == height ? domain.Upper : domain.Lower + (step * k);
            _yBoundaries[k] = Y.Transform is null ? s : Inverse(Y.Transform, s + domain.Origin);
        }

        (_yBoundaryDomain, _yBoundaryTransform, _yBoundaryHeight) = (domain, Y.Transform, height);
        return _yBoundaries.AsSpan(0, height + 1);
    }

    /// <summary>
    /// Fills per pixel column of the panel the envelope of a series (design §5.5.3): the curve's x span inside the column,
    /// its values at the column's sides where it crosses them, and the least and greatest pixel of the points inside.
    /// </summary>
    public void Envelope(ReadOnlySpan<M4Point> points, ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, ColumnEnvelope envelope)
    {
        PointEnvelope(points, xs, ys, envelope);
        for (var i = 0; i < points.Length; i++)
        {
            if (
                i > 0
                && !points[i].BreakBefore
                && double.IsFinite(xs[i - 1])
                && double.IsFinite(ys[i - 1])
                && double.IsFinite(xs[i])
                && double.IsFinite(ys[i])
            )
            {
                envelope.Segment(xs[i - 1], ys[i - 1], xs[i], ys[i]);
            }
        }
    }

    /// <summary>
    /// Fills per pixel column the least and greatest pixel y of the points inside (design §5.5.3). A point's column is the
    /// one M4 put it in, found from its X against the boundaries, not from its pixel, which rounding can put across a side.
    /// The columns are along the x axis: pixel rows when flipped.
    /// </summary>
    public void PointEnvelope(ReadOnlySpan<M4Point> points, ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, ColumnEnvelope envelope)
    {
        envelope.Reset(X.Offset, X.Size);
        ReadOnlySpan<double> boundaries = Boundaries;
        var width = X.Size;
        var k = 0;
        for (var i = 0; i < points.Length; i++)
        {
            // The points run in X order, so the column only moves forward.
            var x = points[i].X;
            while (k < width && x >= boundaries[k + 1])
            {
                k++;
            }

            if (x < boundaries[0] || k == width || !double.IsFinite(xs[i]) || !double.IsFinite(ys[i]))
            {
                continue;
            }

            // The boundaries run with the data; a descending x (reversed, or flipped and not) runs the pixels the other way.
            envelope.Point(X.Descending ? width - 1 - k : k, xs[i], ys[i]);
        }
    }

    private static void Ensure<T>(ref T[] buffer, int length)
    {
        if (buffer.Length < length)
        {
            Array.Resize(ref buffer, Math.Max(length, buffer.Length * 2));
        }
    }

    private double Inverse(IScale transform, double s)
    {
        _one[0] = s;
        transform.Inverse(_one, _oneMapped);
        return _oneMapped[0];
    }

    private double Pixel(in GeomFrame.Axis axis, double d, bool ofX)
    {
        if (axis.Transform is null)
        {
            return GeomFrame.Pixel(Transform, axis, d, ofX);
        }

        _one[0] = d;
        axis.Transform.Forward(_one, _oneMapped);
        return GeomFrame.Pixel(Transform, axis, _oneMapped[0] - axis.Domain.Origin, ofX);
    }

    private static void MapAxis(in CartesianTransform transform, in GeomFrame.Axis axis, Span<double> values, Span<double> pixels, bool ofX)
    {
        if (axis.Transform is not null)
        {
            axis.Transform.Forward(values, pixels);
            transform.Map(axis, ofX, pixels, pixels, axis.Domain.Origin);
            return;
        }

        transform.Map(axis, ofX, values, pixels, 0);
    }
}

/// <summary>
/// The envelope of a curve over the pixel columns of a panel (design §5.5.3): for each column, the x span the curve
/// covers in it, its values at the column's left and right sides when it crosses them, and the least and greatest y of
/// the points inside. Reused from frame to frame.
/// </summary>
internal sealed class ColumnEnvelope
{
    private double[] _from = [];
    private double[] _to = [];
    private double[] _left = [];
    private double[] _right = [];
    private double[] _low = [];
    private double[] _high = [];

    public int Offset { get; private set; }

    public int Width { get; private set; }

    /// <summary>Gets the x where the curve starts in the column, or NaN when it is not there.</summary>
    public ReadOnlySpan<double> From => _from.AsSpan(0, Width);

    /// <summary>Gets the x where the curve ends in the column.</summary>
    public ReadOnlySpan<double> To => _to.AsSpan(0, Width);

    /// <summary>Gets the curve's y at the column's left side, or NaN when it does not reach it.</summary>
    public ReadOnlySpan<double> Left => _left.AsSpan(0, Width);

    /// <summary>Gets the curve's y at the column's right side, or NaN.</summary>
    public ReadOnlySpan<double> Right => _right.AsSpan(0, Width);

    /// <summary>Gets the least y of the points inside the column, or NaN when none is.</summary>
    public ReadOnlySpan<double> Low => _low.AsSpan(0, Width);

    /// <summary>Gets the greatest y of the points inside the column, or NaN.</summary>
    public ReadOnlySpan<double> High => _high.AsSpan(0, Width);

    public void Reset(int offset, int width)
    {
        if (_from.Length < width)
        {
            (_from, _to, _left, _right, _low, _high) = (
                new double[width],
                new double[width],
                new double[width],
                new double[width],
                new double[width],
                new double[width]
            );
        }

        (Offset, Width) = (offset, width);
        foreach (var array in (ReadOnlySpan<double[]>)[_from, _to, _left, _right, _low, _high])
        {
            array.AsSpan(0, width).Fill(double.NaN);
        }
    }

    /// <summary>Adds a point inside a column, counted from the panel's left.</summary>
    public void Point(int c, double x, double y)
    {
        _low[c] = double.IsNaN(_low[c]) ? y : Math.Min(_low[c], y);
        _high[c] = double.IsNaN(_high[c]) ? y : Math.Max(_high[c], y);
        Span(c, x, x);
    }

    /// <summary>Adds the straight segment between two points, in whichever order of x.</summary>
    public void Segment(double x0, double y0, double x1, double y1)
    {
        if (x1 < x0)
        {
            (x0, y0, x1, y1) = (x1, y1, x0, y0);
        }

        var first = Math.Max((int)Math.Floor(x0), Offset);
        var last = Math.Min((int)Math.Floor(x1), Offset + Width - 1);
        for (var column = first; column <= last; column++)
        {
            var c = column - Offset;
            var from = Math.Max(column, x0);
            var to = Math.Min(column + 1, x1);
            Span(c, from, to);
            if (x0 <= column && x1 >= column && x1 > x0)
            {
                _left[c] = y0 + ((y1 - y0) * (column - x0) / (x1 - x0));
            }

            if (x0 <= column + 1 && x1 >= column + 1 && x1 > x0)
            {
                _right[c] = y0 + ((y1 - y0) * (column + 1 - x0) / (x1 - x0));
            }
        }
    }

    private void Span(int c, double from, double to)
    {
        _from[c] = double.IsNaN(_from[c]) ? from : Math.Min(_from[c], from);
        _to[c] = double.IsNaN(_to[c]) ? to : Math.Max(_to[c], to);
    }
}

/// <summary>How a layer places its elements against each other (design §4.1, row G5a).</summary>
internal enum PositionKind
{
    /// <summary>As they are.</summary>
    Identity,

    /// <summary>The groups stacked from 0.</summary>
    Stack,

    /// <summary>The stack divided by its sum at each x.</summary>
    Fill,

    /// <summary>The groups side by side.</summary>
    Dodge,
}

/// <summary>A box in the target's physical pixels, by its ends along a layer's x and across it (row R3c).</summary>
/// <param name="AlongLow">The lesser pixel along.</param>
/// <param name="AlongHigh">The greater pixel along.</param>
/// <param name="AcrossLow">The lesser pixel across.</param>
/// <param name="AcrossHigh">The greater pixel across.</param>
internal readonly record struct PixelBox(double AlongLow, double AlongHigh, double AcrossLow, double AcrossHigh)
{
    /// <summary>Returns whether a pixel lies in the box, its edges included: false for NaN.</summary>
    public bool Holds(double along, double across) => along >= AlongLow && along <= AlongHigh && across >= AcrossLow && across <= AcrossHigh;

    /// <summary>Returns whether a box given by its ends lies in this one, its edges included.</summary>
    public bool Holds(double alongLow, double alongHigh, double acrossLow, double acrossHigh) =>
        alongLow >= AlongLow && alongHigh <= AlongHigh && acrossLow >= AcrossLow && acrossHigh <= AcrossHigh;

    /// <summary>Returns whether a box given by its ends shares a pixel with this one, an edge included.</summary>
    public bool Meets(double alongLow, double alongHigh, double acrossLow, double acrossHigh) =>
        alongHigh >= AlongLow && alongLow <= AlongHigh && acrossHigh >= AcrossLow && acrossLow <= AcrossHigh;
}
