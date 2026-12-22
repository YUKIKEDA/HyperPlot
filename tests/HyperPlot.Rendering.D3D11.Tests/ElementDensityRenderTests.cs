using HyperPlot.Testing;
using HyperPlot.Tests;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>The densities of layers of many elements as drawn (design §5.5.3 "行 R3e3 の大きなデータの道", §10 row R3e3).</summary>
[Collection(DensityRenderTests.Collection)]
public sealed class ElementDensityRenderTests
{
    private const int Count = 1_000_000;

    /// <summary>
    /// A density of 1e6 rects in the colors of their values: the mean of the values in each pixel, and the panel seen through
    /// where the rects cover a part of it.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 1e6 seeded rects up to 0.2 on a side, their lower left corners in a normal cluster at (50, 50) of deviations (16, 12)
    ///   and the value of each the sine and cosine of its place, over [−1, 1]; domains [0, 100]; the fake text backend;
    ///   Theme.Light.
    ///
    /// Steps:
    /// - Render at 640 × 360 with a renderer that waits; compare with <c>Golden/elements-density-rects.png</c>.
    ///
    /// Expected:
    /// - The layer drew a density, and the image matches the baseline: dense in the middle, and fading to the panel around it.
    /// </remarks>
    [Fact]
    public void Rects_MatchBaseline() =>
        Check(
            "elements-density-rects.png",
            "1e6 rects colored by a number",
            (random, x, y) => (x + (0.2 * random.NextDouble()), y + (0.2 * random.NextDouble())),
            (plot, table) =>
                plot.Rect(table.Col<float>("x0"), table.Col<float>("x1"), table.Col<float>("y0"), table.Col<float>("y1"), r =>
                    r.ColorBy(table.Col<float>("v")).Draw(ElementDraw.Density)
                )
        );

    /// <summary>
    /// A density of 1e6 segments in one color of alpha 40, whose opacity rises with the length in each pixel.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - As the rects, with segments up to 1.5 long along a field that turns around the middle.
    ///
    /// Steps:
    /// - Render at 640 × 360 with a renderer that waits; compare with <c>Golden/elements-density-segments.png</c>.
    ///
    /// Expected:
    /// - The layer drew a density, and the image matches the baseline.
    /// </remarks>
    [Fact]
    public void Segments_MatchBaseline() =>
        Check(
            "elements-density-segments.png",
            "1e6 segments in one color",
            (random, x, y) =>
            {
                var (dx, dy) = (x - 50, y - 50);
                var length = 1.5 * random.NextDouble() / Math.Max(1, Math.Sqrt((dx * dx) + (dy * dy)));
                return (x - (dy * length), y + (dx * length));
            },
            (plot, table) =>
                plot.Segment(table.Col<float>("x0"), table.Col<float>("y0"), table.Col<float>("x1"), table.Col<float>("y1"), s =>
                    s.Color(new Color(31, 119, 180, 40)).Draw(ElementDraw.Density)
                )
        );

    private static void Check(
        string baseline,
        string title,
        Func<Random, double, double, (double X, double Y)> end,
        Func<PlotBuilder, DataTable, PlotBuilder> layer
    )
    {
        var random = new Random(11);
        var (x0, y0, x1, y1, v) = (new float[Count], new float[Count], new float[Count], new float[Count], new float[Count]);
        for (var i = 0; i < Count; i++)
        {
            var (radius, angle) = (Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())), 2 * Math.PI * random.NextDouble());
            var (x, y) = (50 + (16 * radius * Math.Cos(angle)), 50 + (12 * radius * Math.Sin(angle)));
            var (ex, ey) = end(random, x, y);
            (x0[i], y0[i], x1[i], y1[i]) = ((float)x, (float)y, (float)ex, (float)ey);
            v[i] = (float)(Math.Sin(x / 8) * Math.Cos(y / 8));
        }

        using var pool = new PlotWorkerPool(4);
        using var c0 = Column.Wrap(x0);
        using var c1 = Column.Wrap(y0);
        using var c2 = Column.Wrap(x1);
        using var c3 = Column.Wrap(y1);
        using var c4 = Column.Wrap(v);
        var table = DataTable.Create().Add("x0", c0).Add("y0", c1).Add("x1", c2).Add("y1", c3).Add("v", c4).Build();
        var spec = layer(Plot.Create(table), table)
            .ScaleX(Scale.Linear().WithDomain(0, 100).WithTitle("x"))
            .ScaleY(Scale.Linear().WithDomain(0, 100).WithTitle("y"))
            .Title(title)
            .Build();
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var renderer = new HeadlessRenderer(backend, 640, 360, pool);
        renderer.Render(spec);
        Assert.False(((IndexedElementPlan)renderer.Plan!.Layers[0]).Panel.ShowsElements);
        GoldenImage.AssertMatches(renderer, GoldenImageTests.Baseline(baseline), GoldenImageTests.Tolerance, GoldenImageTests.Output);
    }
}
