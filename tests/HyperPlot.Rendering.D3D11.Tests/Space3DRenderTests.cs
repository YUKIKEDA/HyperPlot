using HyperPlot.Testing;
using HyperPlot.Tests;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>Row K1c's plots in three dimensions drawn on WARP (design §10.1), with the fake text backend.</summary>
public sealed class Space3DRenderTests
{
    private const int Width = 640;
    private const int Height = 480;

    /// <summary>
    /// Points in the box from the default camera: colored by a category, with a legend, titles, and an axis on three edges.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 600 seeded points of three groups in turn, each about a center of its own; Theme.Light; the fake text backend.
    ///
    /// Steps:
    /// - Render at 640 × 480; compare with <c>Golden/space-point.png</c>.
    ///
    /// Expected:
    /// - The image matches the baseline.
    /// </remarks>
    [Fact]
    public void Points_MatchBaseline()
    {
        using var cloud = new Cloud(600);
        var table = cloud.Table;
        Check(
            Plot.Create(table)
                .Point(table.Col<double>("x"), table.Col<double>("y"), table.Col<double>("z"), p => p.Size(7).ColorBy(table.Cat("group")))
                .Coord(Coord.Cartesian3D())
                .ScaleX(Scale.Linear().WithTitle("Width"))
                .ScaleY(Scale.Linear().WithTitle("Depth"))
                .ScaleZ(Scale.Linear().WithTitle("Height"))
                .Title("Points in a box")
                .Build(),
            "space-point.png"
        );
    }

    /// <summary>
    /// A line in perspective from another side, in a box of another ratio, whose top and bottom are cut off by the given z
    /// domain; dashed and solid.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A helix of 8 turns over z in [0, 80], and the same helix half as wide; a z domain of [10, 60]; the box 1 : 1 : 1.5; the
    ///   camera at an azimuth of π / 3, an elevation of −π / 8, and a field of view of 0.8.
    ///
    /// Steps:
    /// - Render at 640 × 480; compare with <c>Golden/space-line.png</c>.
    ///
    /// Expected:
    /// - The image matches the baseline.
    /// </remarks>
    [Fact]
    public void Lines_Perspective_MatchBaseline()
    {
        var turns = Enumerable.Range(0, 1601).Select(i => i * 16 * Math.PI / 1600).ToArray();
        using var x = Column.Wrap(turns.Select(t => 10 * Math.Cos(t)).ToArray());
        using var y = Column.Wrap(turns.Select(t => 10 * Math.Sin(t)).ToArray());
        using var half = Column.Wrap(turns.Select(t => 5 * Math.Cos(t)).ToArray());
        using var other = Column.Wrap(turns.Select(t => 5 * Math.Sin(t)).ToArray());
        using var z = Column.Wrap(turns.Select(t => t * 80 / (16 * Math.PI)).ToArray());
        var table = DataTable.Create().Add("x", x).Add("y", y).Add("half", half).Add("other", other).Add("z", z).Build();
        Check(
            Plot.Create(table)
                .Line(table.Col<double>("x"), table.Col<double>("y"), table.Col<double>("z"), l => l.Width(2).Label("wide"))
                .Line(table.Col<double>("half"), table.Col<double>("other"), table.Col<double>("z"), l =>
                    l.Width(2).Dash(new LineDash(8, 4)).Label("narrow")
                )
                .Coord(Coord.Cartesian3D(new Camera3D(Math.PI / 3, -Math.PI / 8, Projection3D.Perspective(0.8))) with { BoxRatio = (1, 1, 1.5) })
                .ScaleZ(Scale.Linear().WithDomain(10, 60).WithTitle("z"))
                .Build(),
            "space-line.png"
        );
    }

    /// <summary>
    /// A facet in three dimensions (Issue #509 Decision 39): a box a panel under its strip, one camera, and scales of each
    /// panel's own, with the dark theme.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 600 seeded points of three groups in turn; a wrap by the group with every scale free; Theme.Dark.
    ///
    /// Steps:
    /// - Render at 640 × 480; compare with <c>Golden/space-facet.png</c>.
    ///
    /// Expected:
    /// - The image matches the baseline.
    /// </remarks>
    [Fact]
    public void Facet_MatchesBaseline()
    {
        using var cloud = new Cloud(600);
        var table = cloud.Table;
        Check(
            Plot.Create(table)
                .Point(table.Col<double>("x"), table.Col<double>("y"), table.Col<double>("z"), p => p.Size(4))
                .Coord(Coord.Cartesian3D())
                .FacetWrap(table.Cat("group"), scales: FacetScales.Free)
                .Theme(Theme.Dark)
                .Build(),
            "space-facet.png"
        );
    }

    /// <summary>
    /// What is nearer covers what is farther, whatever the order of the layers (requirement K-6): the depth buffer decides.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two square markers 40 wide on the camera's axis, seen from the front along y: a red one at y 0.25 and a blue one at
    ///   y 0.75 of the box; no axes.
    ///
    /// Steps:
    /// - Render the red layer before the blue one and after it; read the middle pixel. Look from the back and read again.
    ///
    /// Expected:
    /// - The red marker shows from the front (the camera stands at low y) in both orders, and the blue one from the back.
    /// </remarks>
    [Fact]
    public void Depth_NearerMarkShows_InEitherOrder()
    {
        var (red, blue) = (new Color(255, 0, 0, 255), new Color(0, 0, 255, 255));
        var middle = Column.Uniform(0.5, 1, 1);
        var near = Column.Uniform(0.25, 1, 1);
        var far = Column.Uniform(0.75, 1, 1);
        var table = DataTable.Create().Add("middle", middle).Add("near", near).Add("far", far).Build();
        foreach (var (azimuth, shown) in ((double, Color)[])[(-Math.PI / 2, red), (Math.PI / 2, blue)])
        {
            foreach (var swapped in (bool[])[false, true])
            {
                var builder = Plot.Create(table);
                foreach (var isRed in (bool[])[!swapped, swapped])
                {
                    _ = builder.Point(table.Col<double>("middle"), table.Col<double>(isRed ? "near" : "far"), table.Col<double>("middle"), p =>
                        p.Size(40).Shape(MarkerShape.Square).Color(isRed ? red : blue)
                    );
                }

                var spec = builder
                    .Coord(Coord.Cartesian3D(new Camera3D(azimuth, 0, default)))
                    .ScaleX(Scale.Linear().WithDomain(0, 1))
                    .ScaleY(Scale.Linear().WithDomain(0, 1))
                    .ScaleZ(Scale.Linear().WithDomain(0, 1))
                    .Theme(Theme.Light with { ShowAxes = false, ShowGrid = false, Padding = 0 })
                    .Build();
                using var pool = new PlotWorkerPool(1);
                using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
                using var renderer = new HeadlessRenderer(backend, 100, 100, pool);
                renderer.Render(spec);
                var pixels = new byte[100 * 100 * 4];
                renderer.ReadPixels(pixels);
                var at = ((50 * 100) + 50) * 4;
                Assert.Equal(shown, new Color(pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]));
            }
        }
    }

    private static void Check(PlotSpec spec, string baseline)
    {
        using var pool = new PlotWorkerPool(1);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var renderer = new HeadlessRenderer(backend, Width, Height, pool);
        renderer.Render(spec);
        GoldenImage.AssertMatches(renderer, GoldenImageTests.Baseline(baseline), GoldenImageTests.Tolerance, GoldenImageTests.Output);
    }

    /// <summary>Seeded points of three groups in turn, each about a center of its own.</summary>
    private sealed class Cloud : IDisposable
    {
        private readonly Column<double> _x;
        private readonly Column<double> _y;
        private readonly Column<double> _z;

        public Cloud(int count)
        {
            string[] groups = ["A", "B", "C"];
            var random = new Random(3);
            var (x, y, z) = (new double[count], new double[count], new double[count]);
            for (var i = 0; i < count; i++)
            {
                var k = i % 3;
                (x[i], y[i], z[i]) = ((k * 2) + Spread(random), (k == 1 ? 3 : 0) + Spread(random), (k * 20) + (10 * Spread(random)));
            }

            (_x, _y, _z) = (Column.Wrap(x), Column.Wrap(y), Column.Wrap(z));
            var group = Enumerable.Range(0, count).Select(i => (string?)groups[i % 3]).ToArray();
            Table = DataTable.Create().Add("x", _x).Add("y", _y).Add("z", _z).Add("group", Column.Categorical(group, groups)).Build();
        }

        public DataTable Table { get; }

        public void Dispose()
        {
            _x.Dispose();
            _y.Dispose();
            _z.Dispose();
        }

        // A sum of uniforms, near a normal.
        private static double Spread(Random random) => random.NextDouble() + random.NextDouble() + random.NextDouble() - 1.5;
    }
}
