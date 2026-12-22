using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>The layers of many elements of row R3e3 that the tests draw (design §5.5.3).</summary>
public enum ElementGeom
{
    /// <summary>Rects of a corner and a far corner.</summary>
    Rect,

    /// <summary>Segments between the same corners.</summary>
    Segment,

    /// <summary>Bars 0.3 wide at x, from 10 to y.</summary>
    Bar,

    /// <summary>Bars over five categories, from 10 to y.</summary>
    CategoryBar,

    /// <summary>Vertical rules at x.</summary>
    Rule,

    /// <summary>Horizontal rules at x's values on the y axis.</summary>
    RuleY,

    /// <summary>Vertical rules at the middle of five categories.</summary>
    CategoryRule,

    /// <summary>Error bars at x.</summary>
    ErrorBar,

    /// <summary>Error bars at the middle of five categories.</summary>
    CategoryErrorBar,
}

/// <summary>
/// Seeded rows for every geom of <see cref="ElementGeom"/> over [0, 100]², where a value is a pixel of a 100 × 100 target:
/// x sorted and in steps of a double, the far corner at most 0.3 away on x and 0.5 on y, v in [0, 1), the category c i mod 5, and the category f
/// the fifth of the rows that i lies in.
/// With gaps, rows whose number ends in 77 have a NaN in v, and those that end in 78 one in y.
/// </summary>
internal sealed class ElementScene : IDisposable
{
    /// <summary>
    /// The width of a target whose panel is 100 × 100 beside the color bar of a layer colored by v: 50 pixels with the fake
    /// text of the tests.
    /// </summary>
    public const int ColoredWidth = GeomTesting.Size + 50;

    private const double BarWidth = 0.3;
    private const double Baseline = 10;

    private readonly double[] _x;
    private readonly double[] _y;
    private readonly double[] _x1;
    private readonly double[] _y1;
    private readonly List<IDisposable> _columns = [];

    public ElementScene(int rows, bool gaps = false, int seed = 5)
    {
        var random = new Random(seed);
        Rows = rows;
        _x = [.. Enumerable.Range(0, rows).Select(_ => random.NextDouble() * 100).Order()];
        _y = [.. Enumerable.Range(0, rows).Select(i => gaps && i % 100 == 78 ? double.NaN : random.NextDouble() * 100)];
        _x1 = [.. _x.Select(x => x + ((random.NextDouble() - 0.5) * 0.6))];
        _y1 = [.. _y.Select(y => y + ((random.NextDouble() - 0.5) * 1.0))];
        Values = [.. Enumerable.Range(0, rows).Select(i => gaps && i % 100 == 77 ? double.NaN : random.NextDouble())];
        Table = Build(Enumerable.Range(0, rows).ToArray(), rows);
    }

    private ElementScene(ElementScene from, int[] rows)
    {
        Rows = rows.Length;
        (_x, _y, _x1, _y1, Values) = (Of(from._x), Of(from._y), Of(from._x1), Of(from._y1), Of(from.Values));
        Table = Build(rows, from.Rows);
        double[] Of(double[] all) => [.. rows.Select(r => all[r])];
    }

    public int Rows { get; }

    public double[] Values { get; }

    public DataTable Table { get; }

    /// <summary>Returns a scene of some of the rows alone, their categories kept.</summary>
    public ElementScene Only(int[] rows) => new(this, rows);

    public void Dispose()
    {
        foreach (var column in _columns)
        {
            column.Dispose();
        }
    }

    /// <summary>Returns the layer of a geom, colored by v or in one color.</summary>
    public LayerSpec Layer(ElementGeom geom, bool colored, ElementDraw draw = ElementDraw.Auto, Color? color = null, double baseline = Baseline)
    {
        ColumnRef Ref(string name) => Table.Col<double>(name).ToColumnRef();
        var category = Table.Cat("c").ToColumnRef();
        var (x, y, x1, y1) = (Ref("x"), Ref("y"), Ref("x1"), Ref("y1"));
        ColumnRef? by = colored ? Ref("v") : null;
        var style = new StrokeSpec(color, 0.8f);
        return geom switch
        {
            ElementGeom.Rect => new RectLayerSpec
            {
                XMin = x,
                XMax = x1,
                YMin = y,
                YMax = y1,
                ColorBy = by,
                Fill = color,
                Draw = draw,
            },
            ElementGeom.Segment => new SegmentLayerSpec
            {
                X = x,
                Y = y,
                XEnd = x1,
                YEnd = y1,
                ColorBy = by,
                Style = style,
                Draw = draw,
            },
            ElementGeom.Bar => new BarLayerSpec
            {
                X = x,
                Y = y,
                Baseline = baseline,
                Width = BarWidth,
                ColorBy = by,
                Draw = draw,
            },
            ElementGeom.CategoryBar => new BarLayerSpec
            {
                X = category,
                Y = y,
                Baseline = baseline,
                ColorBy = by,
                Draw = draw,
            },
            ElementGeom.Rule => new RuleLayerSpec
            {
                X = x,
                ColorBy = by,
                Style = style,
                Draw = draw,
            },
            ElementGeom.RuleY => new RuleLayerSpec
            {
                Y = x,
                ColorBy = by,
                Style = style,
                Draw = draw,
            },
            ElementGeom.CategoryRule => new RuleLayerSpec
            {
                X = category,
                ColorBy = by,
                Style = style,
                Draw = draw,
            },
            ElementGeom.ErrorBar => new ErrorBarLayerSpec
            {
                X = x,
                YMin = y,
                YMax = y1,
                ColorBy = by,
                Style = style,
                Draw = draw,
            },
            _ => new ErrorBarLayerSpec
            {
                X = category,
                YMin = y,
                YMax = y1,
                ColorBy = by,
                Style = style,
                Draw = draw,
            },
        };
    }

    /// <summary>Returns whether a geom is over the categories.</summary>
    public static bool OverCategories(ElementGeom geom) =>
        geom is ElementGeom.CategoryBar or ElementGeom.CategoryRule or ElementGeom.CategoryErrorBar;

    /// <summary>Returns whether a geom's elements are areas, not lines.</summary>
    public static bool IsArea(ElementGeom geom) => geom is ElementGeom.Rect or ElementGeom.Bar or ElementGeom.CategoryBar;

    /// <summary>Returns the spec of a layer with domains of [0, 100], or a band of five on x, colored by v over [0, 1].</summary>
    public PlotSpec Spec(ElementGeom geom, LayerSpec layer) =>
        GeomTesting.Spec(Table, layer) with
        {
            ScaleX = OverCategories(geom)
                ? new BandScaleSpec
                {
                    PaddingInner = 0.2,
                    PaddingOuter = 0.1,
                    Align = 0.2,
                }
                : Scale.Linear().WithDomain(0, 100),
            ScaleColor = layer.ColorBy is null ? null : Scale.Sequential(scale: Scale.Linear().WithDomain(0, 1)),
        };

    /// <summary>
    /// Returns the ends of an element in the 100 × 100 pixels, y down; NaN in one of them for an element that is not drawn.
    /// </summary>
    public (double X0, double Y0, double X1, double Y1) Pixels(ElementGeom geom, int row)
    {
        var (x0, y0, x1, y1) = Places(geom, row, static x => x, static y => y);
        return (x0, 100 - y0, x1, 100 - y1);
    }

    /// <summary>
    /// Returns the ends of an element on the two axes, each as the 0 to 100 that a function takes a value to, or the category's
    /// band on the first: five bands of 16 stand every 20, the first at 0.8: 5 − 0.2 + 2 · 0.1 = 5 steps of 20, and 0.2 of the
    /// 0.2 steps left over before the first. A baseline without a place is far below the axis.
    /// </summary>
    public (double X0, double Y0, double X1, double Y1) Places(
        ElementGeom geom,
        int row,
        Func<double, double> alongOf,
        Func<double, double> acrossOf,
        double baseline = Baseline
    )
    {
        var band = 0.8 + (20 * (row % 5));
        var start = acrossOf(baseline);
        start = double.IsFinite(start) ? start : -1000;
        var (x, y, x1, y1) = (alongOf(_x[row]), acrossOf(_y[row]), alongOf(_x1[row]), acrossOf(_y1[row]));
        return geom switch
        {
            ElementGeom.Rect or ElementGeom.Segment => (x, y, x1, y1),
            ElementGeom.Bar => (alongOf(_x[row] - (BarWidth / 2)), start, alongOf(_x[row] + (BarWidth / 2)), y),
            ElementGeom.CategoryBar => (band, start, band + 16, y),
            ElementGeom.Rule => (x, 0, x, 100),
            ElementGeom.RuleY => (0, acrossOf(_x[row]), 100, acrossOf(_x[row])),
            ElementGeom.CategoryRule => (band + 8, 0, band + 8, 100),
            ElementGeom.ErrorBar => (x, y, x, y1),
            _ => (band + 8, y, band + 8, y1),
        };
    }

    private DataTable Build(int[] rows, int all)
    {
        string[] names = ["a", "b", "c", "d", "e"];
        return DataTable
            .Create()
            .Add("x", Wrapped(_x))
            .Add("y", Wrapped(_y))
            .Add("x1", Wrapped(_x1))
            .Add("y1", Wrapped(_y1))
            .Add("v", Wrapped(Values))
            .Add("c", Column.Categorical([.. rows.Select(r => names[r % 5])], names))
            .Add("f", Column.Categorical([.. rows.Select(r => names[(int)((long)r * 5 / all)])], names))
            .Build();

        Column<double> Wrapped(double[] values)
        {
            var column = Column.Wrap(values);
            _columns.Add(column);
            return column;
        }
    }
}
