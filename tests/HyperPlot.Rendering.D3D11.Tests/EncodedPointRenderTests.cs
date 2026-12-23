using HyperPlot.Testing;
using HyperPlot.Tests;
using TerraFX.Interop.DirectX;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>
/// The colors and the sizes of numbers of point layers on the index path drawn through the whole engine on WARP (design §5.1,
/// §5.5.2 "行 R3d2 のエンコードの列", "数の色の層の密度", §10's R3d2 row).
/// </summary>
[Collection(DensityRenderTests.Collection)]
public sealed class EncodedPointRenderTests
{
    private const int Width = 320;
    private const int Height = 240;

    // 140,000 points that no view shows, so that a layer of a few points in view takes the index path.
    private const int Outside = 140_000;

    /// <summary>
    /// A large layer draws each point in the color and the size a small layer of the same points draws it, and leaves out the
    /// points it leaves out (Issue #865's first acceptance).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 24 × 18 points on a lattice of 12 × 10 pixels about, jittered by a tenth of a step, whose discs of 2 to 5 DIPs or of
    ///   4 do not touch; the large layer has 140,000 points more, outside the view and its radius.
    /// - Color values in [−0.2, 1.2] over a domain [0, 1], every eighth a boundary k / 256 of the table, one in 11 NaN; sizes
    ///   in [0, 1.1] over [0, 1], one in 13 NaN. Opacity 0.7.
    /// - The scales: sequential, reversed, diverging with its middle off the center and reversed, logarithmic; and the layers:
    ///   color alone, size alone, both, both split by a category's shapes, and a size split by a category's colors.
    ///
    /// Steps:
    /// - Render both layers with renderers that wait; read the pixels.
    ///
    /// Expected:
    /// - The large layer is on the index path and drew codes; the small one is on the CPU path.
    /// - No channel of a pixel differs by more than 2, the bound of the golden images: the GPU places a center within 1/1,000
    ///   of a pixel of the CPU's, and a size within half of 1 / 65,534 of the range.
    /// </remarks>
    [Theory]
    [InlineData("sequential", "color")]
    [InlineData("reversed", "color")]
    [InlineData("diverging", "color")]
    [InlineData("log", "color")]
    [InlineData("sequential", "size")]
    [InlineData("diverging", "both")]
    [InlineData("reversed", "shapes")]
    [InlineData("sequential", "categories")]
    public void Points_MatchTheSmallLayersPixels(string scale, string channels)
    {
        var (small, large) = (new byte[Width * Height * 4], new byte[Width * Height * 4]);
        using var pool = new PlotWorkerPool(2);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using (var renderer = new HeadlessRenderer(backend, Width, Height, pool))
        {
            renderer.Render(LatticeSpec(Lattice(0), scale, channels));
            Assert.False(renderer.Plan!.Layers[0].Scans);
            renderer.ReadPixels(small);
        }

        using (var renderer = new HeadlessRenderer(backend, Width, Height, pool))
        {
            renderer.Render(LatticeSpec(Lattice(Outside), scale, channels));
            var layer = renderer.Plan!.Layers[0];
            var parts = layer is SplitPlan split ? split.Parts.Cast<IndexedPointPlan>().ToArray() : [(IndexedPointPlan)layer];
            Assert.All(parts, part => Assert.False(part.DrewDensity));
            Assert.Contains(renderer.Plan.List.ResidentRuns.ToArray(), run => run.Codes.Drawn && run.Codes.Slot >= 0);
            Assert.False(renderer.IsProvisional);
            renderer.ReadPixels(large);
        }

        Assert.Contains(small.Chunk(4), p => !p.AsSpan().SequenceEqual(small.AsSpan(0, 4)));
        AssertClose(small, large, 2);
    }

    /// <summary>A polar panel draws the colors and the sizes of a large layer as those of a small one, and a flipped one too.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 24 × 6 points on a lattice of angles and radii whose discs do not touch, colored and sized as above; the large layer
    ///   has 140,000 points more, past the outer radius. Or the lattice of the test above in flipped coordinates.
    ///
    /// Steps:
    /// - Render both layers and read the pixels.
    ///
    /// Expected:
    /// - No channel differs by more than 6 in the polar panel, whose centers the GPU computes through a table of directions
    ///   (PolarIndexedPointTests), and by more than 2 in the flipped one.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Points_InOtherCoordinates_MatchTheSmallLayersPixels(bool polar)
    {
        var (small, large) = (new byte[Width * Height * 4], new byte[Width * Height * 4]);
        using var pool = new PlotWorkerPool(2);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        foreach (var (outside, pixels) in new[] { (0, small), (Outside, large) })
        {
            using var renderer = new HeadlessRenderer(backend, Width, Height, pool);
            var table = polar ? Rings(outside) : Lattice(outside);
            var spec = LatticeSpec(table, "reversed", "both");
            renderer.Render(
                polar
                    ? spec with
                    {
                        Coord = Coord.Polar(),
                        ScaleX = Scale.Linear().WithDomain(0, 1),
                        ScaleY = Scale.Linear().WithDomain(0, 1),
                    }
                    : spec with
                    {
                        Coord = Coord.Cartesian(flip: true),
                    }
            );
            Assert.Equal(outside > 0, renderer.Plan!.Layers[0].Scans);
            renderer.ReadPixels(pixels);
        }

        AssertClose(small, large, polar ? 6 : 2);
    }

    /// <summary>
    /// A density of a layer colored by a number is in the color of the mean of each bin of 2 × 2 of its bins, at the opacity of
    /// the count of its drawn points (Issue #865's second acceptance, Issue #499 decision 8).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points over [0, 100]² with the corners among them, whose value is a wave over x and y with noise, over a
    ///   domain [0, 1]; "missing" has no value in one of 5 of the left half; "reversed" a reversed scale; "sizes" is a layer in
    ///   one color whose sizes are missing in one of 5 of the left half. The norm is linear, and the opacity 0.8.
    /// - A 420 × 340 WARP target: the plot area is under 512 pixels, so that every bin is the root's.
    ///
    /// Steps:
    /// - Render, and render the same plot with an opacity of 0 for the pixels behind it.
    /// - Count the points and the drawn points of each of 256 × 256 bins by a loop, and their sums over 128 × 128.
    /// - For each pixel of the plot area whose center is 0.02 bins or more from a bin's edge, compute the color.
    ///
    /// Expected:
    /// - The pixel is the color of the table at the mean, or the layer's color, over the pixel behind, at the count's 256-step
    ///   place under the largest count, within 2. A bin with no drawn point is the pixel behind.
    /// </remarks>
    [Theory]
    [InlineData("whole")]
    [InlineData("missing")]
    [InlineData("reversed")]
    [InlineData("sizes")]
    public void Density_IsInTheColorOfTheMeans(string kind)
    {
        const int Count = 300_000;
        const int W = 420;
        const int H = 340;
        const int Side = 256;
        var random = new Random(865);
        var (xs, ys, vs) = (new double[Count], new double[Count], new double[Count]);
        var drawn = new bool[Count];
        for (var i = 0; i < Count; i++)
        {
            (xs[i], ys[i]) = i switch
            {
                0 => (0, 0),
                1 => (100, 100),
                _ => (random.NextDouble() * 100, 100 * Math.Pow(random.NextDouble(), 1.5)),
            };
            vs[i] = 0.5 + (0.35 * Math.Sin(xs[i] / 9) * Math.Cos(ys[i] / 7)) + (0.3 * (random.NextDouble() - 0.5));
            drawn[i] = kind is not ("missing" or "sizes") || xs[i] > 50 || i % 5 != 0;
        }

        using var x = Column.Wrap(xs);
        using var y = Column.Wrap(ys);
        using var v = Column.Wrap(vs.Select((value, i) => drawn[i] ? value : double.NaN).ToArray());
        var table = DataTable.Create().Add("x", x).Add("y", y).Add("v", v).Build();
        var spec = new PlotSpec
        {
            Data = table,
            Layers =
            [
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    ColorBy = kind == "sizes" ? null : table.Col<double>("v").ToColumnRef(),
                    SizeBy = kind == "sizes" ? table.Col<double>("v").ToColumnRef() : null,
                    Draw = PointDraw.Density,
                    DensityNorm = DensityNorm.Linear,
                    Opacity = 0.8,
                },
            ],
            ScaleX = Scale.Linear().WithDomain(0, 100),
            ScaleY = Scale.Linear().WithDomain(0, 100),
            ScaleColor =
                kind == "sizes" ? null : Scale.Sequential(ColorMaps.Viridis, Scale.Linear().WithDomain(0, 1) with { Reverse = kind == "reversed" }),
        };
        using var pool = new PlotWorkerPool(2);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var renderer = new HeadlessRenderer(backend, W, H, pool);
        var (pixels, behind) = (new byte[W * H * 4], new byte[W * H * 4]);
        renderer.Render(spec);
        renderer.ReadPixels(pixels);
        var plan = (IndexedPointPlan)renderer.Plan!.Layers[0];
        Assert.Equal((true, 0), (plan.DrewDensity, plan.TileLevel));
        var guide = renderer.Plan.Guides.PanelAt(0);
        var (left, top, width, height) = (guide.Left, guide.Top, guide.Width, guide.Height);
        renderer.Render(spec with { Layers = [((PointLayerSpec)spec.Layers[0]) with { Opacity = 0 }] });
        renderer.ReadPixels(behind);

        var (points, shown, sums) = (new int[Side * Side], new int[128 * 128], new double[128 * 128]);
        var all = new int[128 * 128];
        for (var i = 0; i < Count; i++)
        {
            var (bx, by) = ((int)Math.Min(255, xs[i] * 2.56), (int)Math.Min(255, ys[i] * 2.56));
            points[(by * Side) + bx]++;
            var bin = (by / 2 * 128) + (bx / 2);
            all[bin]++;
            if (drawn[i])
            {
                (shown[bin], sums[bin]) = (shown[bin] + 1, sums[bin] + vs[i]);
            }
        }

        double CountOf(int bx, int by) =>
            points[(by * Side) + bx] * (shown[(by / 2 * 128) + (bx / 2)] / (double)Math.Max(1, all[(by / 2 * 128) + (bx / 2)]));
        var most = 0.0;
        for (var bin = 0; bin < points.Length; bin++)
        {
            most = Math.Max(most, CountOf(bin % Side, bin / Side));
        }

        var (tested, off) = (0, 0);
        for (var py = top; py < top + height - 1; py++)
        {
            for (var px = left; px < left + width - 1; px++)
            {
                var (u, w) = ((px + 0.5 - left) / width * Side, (1 - ((py + 0.5 - top) / height)) * Side);
                var (fu, fw) = (u - Math.Floor(u), w - Math.Floor(w));
                if (fu is < 0.02 or > 0.98 || fw is < 0.02 or > 0.98)
                {
                    continue;
                }

                var (bx, by) = ((int)u, (int)w);
                var mean = (by / 2 * 128) + (bx / 2);
                var count = CountOf(bx, by);
                var t = Math.Min(255, Math.Floor(count / most * 256)) / 255;
                var color =
                    kind == "sizes" ? Palettes.Tab10[0]
                    : shown[mean] == 0 ? default
                    : ColorMaps.Viridis.Map(kind == "reversed" ? 1 - (sums[mean] / shown[mean]) : sums[mean] / shown[mean]);
                var alpha = count > 0 ? t * 0.8 : 0;
                var at = ((py * W) + px) * 4;
                tested++;
                for (var channel = 0; channel < 3; channel++)
                {
                    // The bytes are in the order R, G, B; 2 for the rounding of the opacity's place at a step and of the target.
                    var value = channel switch
                    {
                        0 => color.R,
                        1 => color.G,
                        _ => color.B,
                    };
                    var expected = (value * alpha) + (behind[at + channel] * (1 - alpha));
                    if (Math.Abs(expected - pixels[at + channel]) > 2)
                    {
                        off++;
                        Assert.True(
                            off < 1,
                            $"Channel {channel} of pixel ({px}, {py}), bin ({bx}, {by}) of {count} points, is {pixels[at + channel]}; the loop finds {expected}."
                        );
                    }
                }
            }
        }

        Assert.True(tested > 20_000, $"{tested} pixels were tested.");
    }

    /// <summary>
    /// A value on a boundary of the table under a reversed scale takes the CPU's color: 256 − k of the table, and not the
    /// 255 − k of the values around it, for points and for a density (design §5.5.2 "境の印").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 140,000 points of the one value 0.5 over a domain [0, 1], reversed; a map of 256 colors, black but red at 128, which
    ///   the CPU's ⌊(1 − 0.5) · 256⌋ takes; drawn as raw points and as a density.
    ///
    /// Steps:
    /// - Render, and render with an opacity of 0 for the pixels behind the points.
    ///
    /// Expected:
    /// - No pixel is less red than behind, which a black point would make it, and more than 1,000 are less green.
    /// </remarks>
    [Theory]
    [InlineData(PointDraw.Points)]
    [InlineData(PointDraw.Density)]
    public void Reversed_ValueOnABoundary_TakesTheCpusColor(PointDraw draw)
    {
        var random = new Random(868);
        var colors = Enumerable.Range(0, 256).Select(i => new Color((byte)(i == 128 ? 255 : 0), 0, 0, 255)).ToArray();
        var table = DataTable
            .Create()
            .Add("x", Column.Wrap(Enumerable.Range(0, Outside).Select(_ => random.NextDouble()).ToArray()))
            .Add("y", Column.Wrap(Enumerable.Range(0, Outside).Select(_ => random.NextDouble()).ToArray()))
            .Add("v", Column.Wrap(Enumerable.Repeat(0.5, Outside).ToArray()))
            .Build();
        var layer = new PointLayerSpec
        {
            X = table.Col<double>("x"),
            Y = table.Col<double>("y"),
            ColorBy = table.Col<double>("v"),
            Draw = draw,
            Size = 1,
        };
        var spec = new PlotSpec
        {
            Data = table,
            Layers = [layer],
            ScaleColor = Scale.Sequential(new ColorMap(colors), Scale.Linear().WithDomain(0, 1) with { Reverse = true }),
        };
        using var pool = new PlotWorkerPool(2);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var renderer = new HeadlessRenderer(backend, Width, Height, pool);
        var (pixels, behind) = (new byte[Width * Height * 4], new byte[Width * Height * 4]);
        renderer.Render(spec);
        renderer.ReadPixels(pixels);
        renderer.Render(spec with { Layers = [layer with { Opacity = 0 }] });
        renderer.ReadPixels(behind);

        var guide = renderer.Plan!.Guides.PanelAt(0);
        var (dark, less) = (0, 0);
        for (var py = guide.Top; py < guide.Top + guide.Height; py++)
        {
            for (var px = guide.Left; px < guide.Left + guide.Width; px++)
            {
                var at = ((py * Width) + px) * 4;
                dark += pixels[at] < behind[at] ? 1 : 0;
                less += pixels[at + 1] < behind[at + 1] ? 1 : 0;
            }
        }

        Assert.Equal(0, dark);
        Assert.True(less > 1_000, $"{less} pixels are colored.");
    }

    /// <summary>
    /// The density of a layer colored by a number and split by its shapes adds each part's bins in the colors of their means
    /// (design §5.5.2 "行 R3d1 のカテゴリの密度の合成", row R3d2).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 300,000 seeded points spread evenly over [0, 100]², a value of 0 left of 50 and of 1 right of it, and a category of two
    ///   names in turns for the shapes; a map from pure green to pure red.
    ///
    /// Steps:
    /// - Render as a density; look at each pixel that differs from the plot without the points.
    ///
    /// Expected:
    /// - More than 10,000 pixels are toward green in the left half and toward red in the right one, and none the other way.
    /// </remarks>
    [Fact]
    public void Density_SplitByShapes_AddsTheColorsOfTheMeans()
    {
        const int Count = 300_000;
        var random = new Random(866);
        var xs = Enumerable.Range(0, Count).Select(_ => random.NextDouble() * 100).ToArray();
        using var x = Column.Wrap(xs);
        using var y = Column.Wrap(Enumerable.Range(0, Count).Select(_ => random.NextDouble() * 100).ToArray());
        using var v = Column.Wrap(xs.Select(value => value < 50 ? 0.0 : 1.0).ToArray());
        var table = DataTable
            .Create()
            .Add("x", x)
            .Add("y", y)
            .Add("v", v)
            .Add("c", Column.Categorical(Enumerable.Range(0, Count).Select(i => (string?)(i % 2 == 0 ? "a" : "b")).ToArray()))
            .Build();
        var layer = new PointLayerSpec
        {
            X = table.Col<double>("x"),
            Y = table.Col<double>("y"),
            ColorBy = table.Col<double>("v"),
            ShapeBy = table.Cat("c").ToColumnRef(),
            Draw = PointDraw.Density,
        };
        var spec = new PlotSpec
        {
            Data = table,
            Layers = [layer],
            ScaleX = Scale.Linear().WithDomain(0, 100),
            ScaleY = Scale.Linear().WithDomain(0, 100),
            ScaleColor = Scale.Sequential(new ColorMap(new Color(0, 255, 0, 255), new Color(255, 0, 0, 255))),
        };
        using var pool = new PlotWorkerPool(2);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var renderer = new HeadlessRenderer(backend, Width, Height, pool);
        var (pixels, behind) = (new byte[Width * Height * 4], new byte[Width * Height * 4]);
        renderer.Render(spec);
        renderer.ReadPixels(pixels);
        Assert.Equal(2, renderer.Plan!.List.ImageCalls.ToArray().Count(call => call.Page >= ImagePlan.MeanPages));
        var guide = renderer.Plan.Guides.PanelAt(0);
        renderer.Render(spec with { Layers = [layer with { Opacity = 0 }] });
        renderer.ReadPixels(behind);

        var middle = guide.Left + (guide.Width / 2);
        var (right, wrong) = (0, 0);
        for (var py = (int)guide.Top + 1; py < guide.Top + guide.Height - 1; py++)
        {
            for (var px = (int)guide.Left + 1; px < guide.Left + guide.Width - 1; px++)
            {
                var at = ((py * Width) + px) * 4;
                var (red, green) = (pixels[at] - behind[at], pixels[at + 1] - behind[at + 1]);
                if (Math.Abs(px - middle) < 3 || Math.Abs(red - green) < 8)
                {
                    continue;
                }

                (right, wrong) = red > green == px > middle ? (right + 1, wrong) : (right, wrong + 1);
            }
        }

        Assert.Equal(0, wrong);
        Assert.True(right > 10_000, $"{right} pixels are colored.");
    }

    /// <summary>After a device loss the pages of the codes and the faces of the means are made again, and the pixels are the same.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The large lattice layer of both channels, drawn as raw points and as a density.
    ///
    /// Steps:
    /// - Render, lose the device through Map, and render again.
    ///
    /// Expected:
    /// - The loss leaves no page; the second picture is the first one, byte for byte.
    /// </remarks>
    [Theory]
    [InlineData(PointDraw.Points)]
    [InlineData(PointDraw.Density)]
    public void DeviceLost_DrawsTheSamePixelsAgain(PointDraw draw)
    {
        using var pool = new PlotWorkerPool(2);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var renderer = new HeadlessRenderer(backend, Width, Height, pool);
        var spec = LatticeSpec(Lattice(Outside), "sequential", "both", draw);
        var (first, second) = (new byte[Width * Height * 4], new byte[Width * Height * 4]);
        renderer.Render(spec);
        renderer.ReadPixels(first);

        backend.CheckResult = (call, result) => call == "Map" ? DXGI.DXGI_ERROR_DEVICE_REMOVED : result;
        _ = Assert.Throws<GpuDeviceLostException>(() => renderer.ReadPixels(second));
        backend.CheckResult = null;
        Assert.Equal((0, 0), (backend.Images.Points.PagesInUse, backend.ResidentMarkers.PageCount));

        renderer.Render(spec);
        renderer.ReadPixels(second);
        Assert.Contains(first.Chunk(4), p => !p.AsSpan().SequenceEqual(first.AsSpan(0, 4)));
        Assert.Equal(first, second);
    }

    /// <summary>The raw points of a layer of 200,000 rows colored and sized by numbers.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 200,000 seeded points over [0, 100]²; the color is the distance from the middle, the size a wave over x, from 1 to 9
    ///   DIPs; one color in 50 is NaN; the view is [40, 60] × [40, 60]; the opacity 0.8.
    ///
    /// Steps:
    /// - Render at 640 × 360 and compare with <c>Golden/points-encoded.png</c>.
    ///
    /// Expected:
    /// - The layer drew raw points with codes, and the image matches the baseline.
    /// </remarks>
    [Fact]
    public void Points_MatchBaseline() =>
        Golden("points-encoded.png", 200_000, PointDraw.Points, (40, 60), plan => Assert.True(!plan.DrewDensity && plan.Codes is not null));

    /// <summary>The density of 2e6 points in the colors of the means.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 2e6 points made as in the test above, the whole view, as a density.
    ///
    /// Steps:
    /// - Render at 640 × 360 and compare with <c>Golden/density-means.png</c>.
    ///
    /// Expected:
    /// - The layer drew a density, and the image matches the baseline.
    /// </remarks>
    [Fact]
    public void Density_MatchesBaseline() =>
        Golden("density-means.png", 2_000_000, PointDraw.Density, (0, 100), plan => Assert.True(plan.DrewDensity));

    private static void Golden(string baseline, int count, PointDraw draw, (double Low, double High) view, Action<IndexedPointPlan> drew)
    {
        var random = new Random(867);
        var (xs, ys, vs, ss) = (new float[count], new float[count], new float[count], new float[count]);
        for (var i = 0; i < count; i++)
        {
            (xs[i], ys[i]) = ((float)(random.NextDouble() * 100), (float)(random.NextDouble() * 100));
            var (dx, dy) = (xs[i] - 50, ys[i] - 50);
            vs[i] = random.Next(50) == 0 ? float.NaN : MathF.Sqrt((dx * dx) + (dy * dy));
            ss[i] = MathF.Sin(xs[i] / 2) + 1;
        }

        using var x = Column.Wrap(xs);
        using var y = Column.Wrap(ys);
        using var v = Column.Wrap(vs);
        using var s = Column.Wrap(ss);
        var table = DataTable.Create().Add("x", x).Add("y", y).Add("distance", v).Add("size", s).Build();
        var spec = Plot.Create(table)
            .Point(table.Col<float>("x"), table.Col<float>("y"), p =>
                p.ColorBy(table.Col<float>("distance")).SizeBy(table.Col<float>("size")).Draw(draw).Opacity(0.8)
            )
            .ScaleX(Scale.Linear().WithDomain(view.Low, view.High).WithTitle("x"))
            .ScaleY(Scale.Linear().WithDomain(view.Low, view.High).WithTitle("y"))
            .ScaleSize(Scale.Size() with { RangeMin = 1, RangeMax = 9 })
            .Build();
        using var pool = new PlotWorkerPool(4);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var renderer = new HeadlessRenderer(backend, 640, 360, pool);
        renderer.Render(spec);
        drew((IndexedPointPlan)renderer.Plan!.Layers[0]);
        GoldenImage.AssertMatches(renderer, GoldenImageTests.Baseline(baseline), GoldenImageTests.Tolerance, GoldenImageTests.Output);
    }

    // The lattice over [0, 24] × [0, 18], and points outside at x in [40, 100].
    private static DataTable Lattice(int outside) =>
        Table(
            24 * 18,
            outside,
            (i, random) => ((i % 24) + 0.5 + Jitter(random), (i / 24) + 0.5 + Jitter(random)),
            random => (40 + (60 * random.NextDouble()), 18 * random.NextDouble())
        );

    // 24 angles × 6 radii over [0, 1]², and points outside at radii in [2, 3].
    private static DataTable Rings(int outside) =>
        Table(
            24 * 6,
            outside,
            (i, random) => (((i % 24) + 0.5 + Jitter(random)) / 24, 0.4 + (0.1 * ((i / 24) + Jitter(random)))),
            random => (random.NextDouble(), 2 + random.NextDouble())
        );

    private static double Jitter(Random random) => 0.2 * (random.NextDouble() - 0.5);

    private static DataTable Table(int inside, int outside, Func<int, Random, (double X, double Y)> point, Func<Random, (double X, double Y)> other)
    {
        var random = new Random(864);
        var count = inside + outside;
        var (xs, ys, vs, ss) = (new double[count], new double[count], new double[count], new double[count]);
        for (var i = 0; i < count; i++)
        {
            (xs[i], ys[i]) = i < inside ? point(i, random) : other(random);
            var value = i % 8 == 0 ? ((i / 8) % 257) / 256.0 : (random.NextDouble() * 1.4) - 0.2;
            vs[i] = i % 11 == 10 ? double.NaN : value;
            ss[i] = i % 13 == 12 ? double.NaN : random.NextDouble() * 1.1;
        }

        return DataTable
            .Create()
            .Add("x", Column.Wrap(xs))
            .Add("y", Column.Wrap(ys))
            .Add("v", Column.Wrap(vs))
            .Add("s", Column.Wrap(ss))
            .Add("c", Column.Categorical(Enumerable.Range(0, count).Select(i => (string?)(i % 3 == 0 ? "a" : "b")).ToArray()))
            .Build();
    }

    private static PlotSpec LatticeSpec(DataTable table, string scale, string channels, PointDraw draw = PointDraw.Points)
    {
        var (v, s, c) = (table.Col<double>("v").ToColumnRef(), table.Col<double>("s").ToColumnRef(), table.Cat("c").ToColumnRef());
        var unit = Scale.Linear().WithDomain(0, 1);
        return new PlotSpec
        {
            Data = table,
            Layers =
            [
                new PointLayerSpec
                {
                    X = table.Col<double>("x"),
                    Y = table.Col<double>("y"),
                    ColorBy = channels switch
                    {
                        "size" => null,
                        "categories" => c,
                        _ => v,
                    },
                    SizeBy = channels == "color" ? null : s,
                    ShapeBy = channels == "shapes" ? c : null,
                    Size = 4,
                    Opacity = 0.7,
                    Draw = draw,
                },
            ],
            ScaleX = Scale.Linear().WithDomain(0, 24),
            ScaleY = Scale.Linear().WithDomain(0, 18),
            ScaleColor =
                channels == "size" ? null
                : channels == "categories" ? Scale.Ordinal()
                : scale switch
                {
                    "reversed" => Scale.Sequential(ColorMaps.Viridis, unit with { Reverse = true }),
                    "diverging" => Scale.Diverging(ColorMaps.RdBu, 0.3, unit with { Reverse = true }),
                    "log" => Scale.Sequential(ColorMaps.Viridis, Scale.Log().WithDomain(0.01, 1)),
                    _ => Scale.Sequential(ColorMaps.Viridis, unit),
                },
            ScaleSize = channels == "color" ? null : Scale.Size(unit) with { RangeMin = 2, RangeMax = 5 },
        };
    }

    private static void AssertClose(byte[] expected, byte[] actual, int tolerance)
    {
        var (worst, at) = (0, -1);
        for (var i = 0; i < expected.Length; i++)
        {
            var difference = Math.Abs(expected[i] - actual[i]);
            (worst, at) = difference > worst ? (difference, i) : (worst, at);
        }

        Assert.True(worst <= tolerance, $"Channel {at % 4} of pixel ({(at / 4) % Width}, {at / 4 / Width}) differs by {worst}.");
    }
}
