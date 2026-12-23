using HyperPlot.Testing;
using HyperPlot.Tests;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>Layers of elements within the frame's time as drawn (design §5.5.3 "塗る画素と記録の時間", §10 row R3e5).</summary>
[Collection(DensityRenderTests.Collection)]
public sealed class ElementBudgetRenderTests
{
    private const int Width = 320;
    private const int Height = 240;

    // As many rows as a layer has whose elements are not counted.
    private const int Half = LayerPlan.UncountedElements;

    /// <summary>
    /// A layer whose elements the budget counts draws, while they are in time, the pixels it drew before there was a budget: those of the
    /// same rows in layers too small to be counted.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 128 seeded elements up to 30 units long over [−10, 110]², some of them past the panel's edges and all over each other,
    ///   in a half-transparent color scale by their value; the lines 2 DIP wide; every 17th value NaN.
    ///
    /// Steps:
    /// - Render on WARP one layer of the 128 rows, and one plot of two layers of the first and the last 64.
    ///
    /// Expected:
    /// - The first is a counted layer that drew its elements, and the others are not counted. The images are equal in every byte.
    /// </remarks>
    [Theory]
    [InlineData("rect")]
    [InlineData("bar")]
    [InlineData("segment")]
    [InlineData("rule")]
    [InlineData("errorbar")]
    [InlineData("polar-rule")]
    [InlineData("polar-errorbar")]
    [InlineData("polar-segment")]
    public void InTime_DrawsAsBefore(string scene)
    {
        var random = new Random(5);
        var columns = Enumerable.Range(0, 5).Select(_ => new double[2 * Half]).ToArray();
        for (var i = 0; i < 2 * Half; i++)
        {
            var (x, y) = ((random.NextDouble() * 120) - 10, (random.NextDouble() * 120) - 10);
            (columns[0][i], columns[1][i]) = (x, y);
            (columns[2][i], columns[3][i]) = (x + (random.NextDouble() * 30), y + (random.NextDouble() * 30));
            columns[4][i] = i % 17 == 3 ? double.NaN : random.NextDouble();
        }

        // Bars, rules, and error bars take an increasing x.
        Array.Sort(columns[0]);
        var held = new List<Column<double>>();
        try
        {
            using var pool = new PlotWorkerPool(2);
            using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
            using var renderer = new HeadlessRenderer(backend, Width, Height, pool);
            var one = Image(Table(0, 2 * Half), t => [Layer(t, "a")]);
            var counted = Assert.IsType<FewElementPlan>(renderer.Plan!.Layers[0]);
            Assert.True(counted.Panel.ShowsElements && counted.Panel.Every == 1 && counted.Panel.Layer.LastTime > 0);
            var two = Image(Table(0, Half), t => [Layer(t, "a"), Layer(t, "b")]);
            Assert.DoesNotContain(renderer.Plan!.Layers.ToArray(), static l => l is FewElementPlan);
            Assert.Equal(one, two);

            // The columns a of the rows from the first on, and the columns b of as many after them.
            DataTable Table(int first, int count)
            {
                var table = DataTable.Create();
                for (var c = 0; c < columns.Length; c++)
                {
                    _ = table.Add($"a{c}", Own(columns[c][first..(first + count)]));
                    _ = count == Half ? table.Add($"b{c}", Own(columns[c][(first + count)..(first + (2 * count))])) : table;
                }

                return table.Build();
            }

            Column<double> Own(double[] values)
            {
                held.Add(Column.Wrap(values));
                return held[^1];
            }

            byte[] Image(DataTable table, Func<DataTable, LayerSpec[]> layers)
            {
                var spec = new PlotSpec
                {
                    Data = table,
                    Layers = layers(table),
                    ScaleX = Scale.Linear().WithDomain(0, 100),
                    ScaleY = Scale.Linear().WithDomain(0, 100),
                    ScaleColor = Scale.Sequential(
                        new ColorMap([new Color(255, 0, 0, 128), new Color(0, 0, 255, 128)]),
                        Scale.Linear().WithDomain(0, 1)
                    ),
                    Coord = scene.StartsWith("polar", StringComparison.Ordinal) ? Coord.Polar() : Coord.Cartesian(),
                };
                renderer.Render(spec);
                var pixels = new byte[4 * Width * Height];
                renderer.ReadPixels(pixels);
                return pixels;
            }
        }
        finally
        {
            held.ForEach(static c => c.Dispose());
        }

        LayerSpec Layer(DataTable table, string of)
        {
            ColumnRef Ref(int c) => table.Col<double>(of + c.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToColumnRef();
            var style = new StrokeSpec(null, 2);
            return scene[(scene.IndexOf('-', StringComparison.Ordinal) + 1)..] switch
            {
                "rect" => new RectLayerSpec
                {
                    XMin = Ref(0),
                    XMax = Ref(2),
                    YMin = Ref(1),
                    YMax = Ref(3),
                    ColorBy = Ref(4),
                },
                "bar" => new BarLayerSpec
                {
                    X = Ref(0),
                    Y = Ref(1),
                    Width = 3,
                    ColorBy = Ref(4),
                },
                "segment" => new SegmentLayerSpec
                {
                    X = Ref(0),
                    Y = Ref(1),
                    XEnd = Ref(2),
                    YEnd = Ref(3),
                    ColorBy = Ref(4),
                    Style = style,
                },
                "rule" => new RuleLayerSpec
                {
                    X = Ref(0),
                    ColorBy = Ref(4),
                    Style = style,
                },
                _ => new ErrorBarLayerSpec
                {
                    X = Ref(0),
                    YMin = Ref(1),
                    YMax = Ref(3),
                    ColorBy = Ref(4),
                    Style = style,
                },
            };
        }
    }
}
