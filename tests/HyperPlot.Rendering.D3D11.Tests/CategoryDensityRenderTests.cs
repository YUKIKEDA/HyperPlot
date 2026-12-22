using HyperPlot.Interaction;
using HyperPlot.Tests;
using TerraFX.Interop.DirectX;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>
/// The densities of a layer split by its color or its shape, composited whatever the parts' order, drawn through the whole
/// engine on WARP (design §5.5.2 "行 R3d1 のカテゴリの密度の合成", §10's R3d1 row).
/// </summary>
/// <remarks>
/// The expected pixels are counted here from the design's formula and the points' own bins, not from the records or the
/// tiles: a pixel's sum of c_k is over the parts whose bin holds the pixel's center, in points a square pixel. Each image is
/// drawn over black and over white, so that the two give the premultiplied color and the opacity without a division.
/// </remarks>
[Collection(DensityRenderTests.Collection)]
public sealed class CategoryDensityRenderTests
{
    /// <summary>The bins a side of a root's tile, a unit of data wide in the grids of these tests.</summary>
    private const int Bins = 256;
    private const int Width = 420;
    private const int Height = 330;

    private static readonly Color Orange = new(230, 120, 20, 255);
    private static readonly Color Blue = new(20, 90, 200, 255);
    private static readonly Color Green = new(40, 180, 90, 255);

    /// <summary>
    /// The color of overlapping bins of two categories is Σ c_k · color_k / Σ c_k in sRGB values, and the opacity the place of
    /// Σ c_k under the panel's largest sum times Opacity, for each norm; a pixel where Σ c_k is 0 is transparent (design
    /// §5.5.2 "式", "合計の上端 m").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two categories, each with 0 to 12 points at the center of every bin of a 256 × 256 grid of units, by two different
    ///   patterns, and a point at (0, 0) and at (256, 256), so that both have the range [0, 256]² and bins of a unit; both have
    ///   none in the bins whose x is 100 to 109, and no bin has more than 18 of both. Orange and blue; Opacity 0.8.
    /// - Bin (3, 3) of the first category holds 4,000 points, outside the view, which starts at 40.1.
    /// - A view of 2.25 pixels a unit of x and 1.5 of y, whose bins are of level 0; no guides but the legend.
    ///
    /// Steps:
    /// - For the norm, draw the plot over black and over white and compare every pixel of the panel with the count.
    ///
    /// Expected:
    /// - Each channel is within 1 of 255 of the expected value, over both; the empty band is the background exactly.
    /// - The largest sum in view is less than the sum of the two parts' largest and more than either, so that a top taken from
    ///   the parts' tops would fail.
    /// </remarks>
    [Theory]
    [InlineData(DensityNorm.Log)]
    [InlineData(DensityNorm.Linear)]
    [InlineData(DensityNorm.Cbrt)]
    public void TwoCategories_AreTheMeanColorAtTheSumsOpacity(DensityNorm norm)
    {
        using var pool = new PlotWorkerPool(4);
        int[][] grids = [Pattern(1), Pattern(2)];
        for (var i = 0; i < Bins * Bins; i++)
        {
            grids[1][i] = Math.Min(grids[1][i], 18 - grids[0][i]);
        }

        grids[0][(3 * Bins) + 3] = 4000;
        foreach (var grid in grids)
        {
            for (var i = 0; i < grid.Length; i++)
            {
                grid[i] = i % Bins is >= 100 and < 110 ? 0 : grid[i];
            }
        }

        using var data = new GridData(grids);
        var view = new View(40.1, 40.1 + (280 / 1.5), 30.1, 30.1 + (330 / 1.5));
        var spec = data.Spec(p => p with { ColorBy = data.Kind, DensityNorm = norm, Opacity = 0.8 }, view, [Orange, Blue]);

        var drawn = Draw(spec, pool);

        var part = Sums(grids, [Orange, Blue], view);
        var top = part.Max(p => p.Sum);
        Assert.InRange(top, part.Max(p => Math.Max(p.First, p.Second)) * 1.01, (part.Max(p => p.First) + part.Max(p => p.Second)) * 0.99);
        AssertPixels(drawn, part, norm, top, opacity: 0.8);
        Assert.Contains(part, p => p.Sum == 0);
    }

    /// <summary>
    /// Bins of the chosen level's tiles, bins of an ancestor's tile, and fills add the same for the same density of points,
    /// whatever the part's range (design §5.5.2 "式", "広さで正規化する").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Three categories of 16 points a square unit: "d" over [0, 256]² (1,048,576 points and one more at two corners, whose
    ///   quadrants at (0, 0) and (128, 128) alone pass the density split), "s" over [128, 192] × [64, 128], and "t" over
    ///   [112, 208]², the last two of too few points for a tile. Orange, blue, and green; Log.
    /// - The case's view, of 24 pixels a unit around (128, 120) or 3 around (128, 128), which no corner point of "d" lies in.
    ///
    /// Steps:
    /// - Draw over black and over white, and compare every pixel of the panel with the parts that cover it, each of 16 points
    ///   over the square pixels of a unit (a corner point adds a two-thousandth at most to a fill).
    ///
    /// Expected:
    /// - "d" is drawn from tiles of the levels 1 and 0, both ancestors of the chosen level 4 at 24 pixels a unit, and the chosen
    ///   level 1 and its ancestor at 3; "s" and "t" are fills.
    /// - Each channel is within 1 of 255 of the expected value, over both.
    /// </remarks>
    /// <param name="perUnit">The pixels a unit of both axes.</param>
    /// <param name="centerY">The y of the view's middle, whose x is 128.</param>
    /// <param name="level">The chosen level of "d".</param>
    [Theory]
    [InlineData(24, 120, 4)]
    [InlineData(3, 128, 1)]
    public void TilesAncestorsAndFills_OfTheSameDensity_AddTheSame(double perUnit, double centerY, int level)
    {
        using var pool = new PlotWorkerPool(4);
        (string Name, double Left, double Bottom, int Side)[] squares = [("d", 0, 0, 1024), ("s", 128, 64, 256), ("t", 112, 112, 384)];
        var (x, y, k) = (new List<double>(), new List<double>(), new List<string?>());
        foreach (var (name, left, bottom, side) in squares)
        {
            for (var i = 0; i < side * side; i++)
            {
                x.Add(left + (((i % side) + 0.5) / 4));
                y.Add(bottom + (((i / side) + 0.5) / 4));
            }

            x.AddRange([left, left + (side / 4.0)]);
            y.AddRange([bottom, bottom + (side / 4.0)]);
            k.AddRange(Enumerable.Repeat<string?>(name, (side * side) + 2));
        }

        using var data = new GridData([.. x], [.. y], [.. k]);
        var (halfX, halfY) = (Width / perUnit / 2, Height / perUnit / 2);
        var view = new View(128 - halfX, 128 + halfX, centerY - halfY, centerY + halfY);
        var spec = data.Spec(p => p with { ColorBy = data.Kind }, view, [Orange, Blue, Green]);

        var drawn = Draw(spec, pool, Drew);

        Color[] colors = [Orange, Blue, Green];
        var area = view.PerUnitX * view.PerUnitY;
        var sums = Each(view, (px, py) =>
        {
            var counts = squares
                .Select(s => px > s.Left && px < s.Left + (s.Side / 4) && py > s.Bottom && py < s.Bottom + (s.Side / 4) ? 16 / area : 0)
                .ToArray();
            return Mean(counts, colors);
        });
        AssertPixels(drawn, sums, DensityNorm.Log, sums.Max(s => s.Sum), opacity: 1);

        void Drew(PlotPlan plan)
        {
            var parts = ((SplitPlan)plan.Layers[0]).Parts.Cast<IndexedPointPlan>().ToArray();
            Assert.Equal(level, parts[0].TileLevel);
            Assert.Contains(parts[0].Pieces.ToArray(), p => p.TileLevel == 1);
            Assert.Contains(parts[0].Pieces.ToArray(), p => p.TileLevel == 0);
            Assert.All(parts[1..], part => Assert.All(part.Pieces.ToArray(), p => Assert.Equal(-1, p.TileLevel)));
        }
    }

    /// <summary>
    /// The order of the parts changes a channel by 1 of 255 at most (the rounding of float32 sums), and the same spec drawn
    /// on two devices gives the same pixels (design §5.5.2 "積み方").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Three categories of the random grids, whole view; the same points with the categories numbered in the reverse order
    ///   and the palette reversed with them, so that each keeps its color.
    ///
    /// Steps:
    /// - Draw the first twice, each on a new device, and the reversed once.
    ///
    /// Expected:
    /// - The two of the first are equal byte for byte. The reversed differs by 1 at most in each channel, and its parts are
    ///   in the reverse order.
    /// </remarks>
    [Fact]
    public void ReversedParts_DifferByOneAtMost_AndTheSameSpecNotAtAll()
    {
        using var pool = new PlotWorkerPool(4);
        int[][] grids = [Pattern(1), Pattern(2), Pattern(3)];
        using var data = new GridData(grids);
        using var reversed = new GridData([grids[2], grids[1], grids[0]]);
        var view = new View(-3.1, 259.7, -2.3, 258.9);
        var first = Draw(data.Spec(p => p with { ColorBy = data.Kind }, view, [Orange, Blue, Green]), pool);
        var again = Draw(data.Spec(p => p with { ColorBy = data.Kind }, view, [Orange, Blue, Green]), pool);
        var swapped = Draw(reversed.Spec(p => p with { ColorBy = reversed.Kind }, view, [Green, Blue, Orange]), pool);

        Assert.Equal(first.Black, again.Black);
        Assert.Equal(first.White, again.White);
        AssertNear(first, swapped, 1);
    }

    /// <summary>
    /// Parts of one color, a layer split by its shapes, look as one density of the same points: within 2 of 255 in the layer's
    /// color, whose table has 256 steps, and within 1 through a map, read at the place of the sum (design §5.5.2 "同じ色の部
    /// 分").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Three categories of the random grids, each with the range [0, 256]², so that their bins lie over one another; the
    ///   layer's Color blue at an alpha of 200, or no color and the map viridis; Opacity 0.9.
    ///
    /// Steps:
    /// - Draw the layer split by ShapeBy, and the same points without it.
    ///
    /// Expected:
    /// - Three parts against one plan; every channel within the bound, over black and over white.
    /// </remarks>
    /// <param name="mapped">Whether the layer has a map.</param>
    /// <param name="bound">The most a channel differs by.</param>
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public void PartsOfOneColor_LookAsOneDensity(bool mapped, int bound)
    {
        using var pool = new PlotWorkerPool(4);
        using var data = new GridData([Pattern(1), Pattern(2), Pattern(3)]);
        var view = new View(-3.1, 259.7, -2.3, 258.9);
        PlotSpec Make(bool split) =>
            data.Spec(
                p =>
                    p with
                    {
                        Color = Blue with { A = 200 },
                        DensityMap = mapped ? ColorMaps.Viridis : null,
                        ShapeBy = split ? data.Kind : null,
                        Opacity = 0.9,
                    },
                view,
                []
            );

        var split = Draw(Make(true), pool, plan => Assert.Equal(3, ((SplitPlan)plan.Layers[0]).Parts.Count()));
        var one = Draw(Make(false), pool, plan => Assert.IsType<IndexedPointPlan>(plan.Layers[0]));

        AssertNear(split, one, bound);
    }

    /// <summary>
    /// Each layer adds from 0: the second of two split layers in one panel is drawn over the first as if alone (design §5.3
    /// "カテゴリの密度の合成").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A layer of two categories, and the same layer twice in one spec.
    ///
    /// Steps:
    /// - Draw both specs; over the one layer's pixels, composite the same layer again by hand.
    ///
    /// Expected:
    /// - Two resolves, one a layer; each channel of the two layers within 2 of 255 of the composite: three values rounded to
    ///   8 bits.
    /// </remarks>
    [Fact]
    public void TwoLayers_EachAddFromZero()
    {
        using var pool = new PlotWorkerPool(4);
        using var data = new GridData([Pattern(1), Pattern(2)]);
        var view = new View(-3.1, 259.7, -2.3, 258.9);
        var one = data.Spec(p => p with { ColorBy = data.Kind }, view, [Orange, Blue]);
        var single = Draw(one, pool);
        var both = Draw(one with { Layers = [one.Layers[0], one.Layers[0]] }, pool, plan => Assert.Equal(2, plan.List.DensityResolves.Length));

        for (var at = 0; at < single.Black.Length; at++)
        {
            if (at % 4 == 3)
            {
                continue;
            }

            var cleared = (single.White[at] - single.Black[at]) / 255.0;
            var over = single.Black[at] + (cleared * single.Black[at]);
            Assert.True(Math.Abs(both.Black[at] - over) <= 2, $"byte {at}: {both.Black[at]}, expected {over}.");
        }
    }

    /// <summary>
    /// A selection fades the composited density once: outside its region the opacity is a fifth, inside it is as without a
    /// selection, and the mean color and the top of the scale do not change (design §5.5.2 "行 R3d1 のカテゴリの密度の合成",
    /// §6.4 "密度の強調").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The two categories of the random grids, whole view; Linear; Opacity 0.8. A transparent foreground, so that the
    ///   selection's own fill adds nothing.
    ///
    /// Steps:
    /// - Draw, select the case's rectangle or triangle, whose edges pass no pixel's center within a hundredth of a pixel but
    ///   for the triangle's slope, draw again, and compare every pixel of the panel with the count.
    ///
    /// Expected:
    /// - Each channel is within 1 of 255 of the expected value, over black and over white, with a fifth of the opacity where the
    ///   pixel's center is outside. Pixels within a pixel of the slope are left out, where the mask decides.
    /// </remarks>
    /// <param name="lasso">Whether the region is the triangle, whose mask the resolve reads, or the rectangle.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Selection_FadesTheResolveOutsideTheRegionOnce(bool lasso)
    {
        using var pool = new PlotWorkerPool(4);
        int[][] grids = [Pattern(1), Pattern(2)];
        using var data = new GridData(grids);
        var view = new View(-3.1, 259.7, -2.3, 258.9);
        var spec = data.Spec(p => p with { ColorBy = data.Kind, DensityNorm = DensityNorm.Linear, Opacity = 0.8 }, view, [Orange, Blue]);
        spec = spec with { Theme = spec.Theme with { Foreground = default } };

        // The region's box in pixels, and its ranges of data.
        var (left, right, top, bottom) = (90.25, 300.25, 60.25, 240.25);
        var x = ViewRange.FromValues(view.X0 + (left / view.PerUnitX), view.X0 + (right / view.PerUnitX));
        var y = ViewRange.FromValues(view.Y1 - (bottom / view.PerUnitY), view.Y1 - (top / view.PerUnitY));
        var panel = new PanelId(0, 0);
        var selection = lasso ? Selection2D.Lasso(panel, x, y, [new(0, 0), new(1, 0), new(0, 1)]) : Selection2D.Rectangle(panel, x, y);

        var drawn = Draw(spec, pool, plan => Assert.Equal(1, Assert.Single(plan.List.DensityResolves.ToArray()).Highlight), selection);

        var sums = Sums(grids, [Orange, Blue], view);
        var largest = sums.Max(s => s.Sum);
        var (inside, outside) = (0, 0);
        for (var i = 0; lasso && i < sums.Length; i++)
        {
            sums[i] = Math.Abs(Slope(i)) * 180 < 2 ? default(Pixel) with { Sum = double.NaN } : sums[i];
        }

        AssertPixels(drawn, sums, DensityNorm.Linear, largest, opacity: 0.8, Outside);
        Assert.True(inside > 1000 && outside > 1000);

        // 0 on the triangle's slope, from its lower left corner's side negative; the shares of the box's sides at the center.
        double Slope(int i) => ShareX(i) + ShareY(i) - 1;
        double ShareX(int i) => ((i % Width) + 0.5 - left) / (right - left);
        double ShareY(int i) => (bottom - ((i / Width) + 0.5)) / (bottom - top);

        bool Outside(int i)
        {
            var holds = ShareX(i) is >= 0 and <= 1 && ShareY(i) is >= 0 and <= 1 && (!lasso || Slope(i) < 0);
            _ = holds ? inside++ : outside++;
            return !holds;
        }
    }

    /// <summary>
    /// The float32 sums are made only by a category density, and a device made again after a loss makes them again and draws
    /// the same pixels (design §5.5.2 "積み方", invariant 10).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The random grids, whole view: without a split, and split by the color.
    ///
    /// Steps:
    /// - Draw the density without a split, then the split one; make a readback see the device lost; draw the split one again.
    ///
    /// Expected:
    /// - The target has no sums after the first, and has them after the second; the third's pixels are the second's.
    /// </remarks>
    [Fact]
    public void Lost_SumsAreMadeAgain_AndTheSamePixelsDrawn()
    {
        using var pool = new PlotWorkerPool(4);
        using var data = new GridData([Pattern(1), Pattern(2)]);
        var view = new View(-3.1, 259.7, -2.3, 258.9);
        var spec = data.Spec(p => p with { ColorBy = data.Kind }, view, [Orange, Blue]);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var renderer = new HeadlessRenderer(backend, Width, Height, pool);
        var target = (D3D11RenderTarget)renderer.Target;
        renderer.Render(data.Spec(p => p, view, []));
        Assert.False(target.HasSums);
        renderer.Render(spec);
        Assert.True(target.HasSums);
        var before = new byte[Width * Height * 4];
        target.ReadPixels(before);

        backend.CheckResult = (call, result) => call == "Map" ? DXGI.DXGI_ERROR_DEVICE_REMOVED : result;
        _ = Assert.Throws<GpuDeviceLostException>(() => target.ReadPixels(new byte[before.Length]));
        backend.CheckResult = null;
        renderer.Render(spec);
        var after = new byte[before.Length];
        ((D3D11RenderTarget)renderer.Target).ReadPixels(after);

        Assert.Equal(before, after);
    }

    /// <summary>
    /// A category density allocates nothing over the whole view and while the view zooms, once every view has been drawn
    /// (design §11 invariant 3).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Three categories of the random grids; an engine on WARP; 30 views from the whole range to a hundredth of it.
    ///
    /// Steps:
    /// - Draw the views until none is provisional, and once more. Collect, then draw them all again and count the thread's
    ///   allocations over the views' changes and the frames.
    ///
    /// Expected:
    /// - Every counted frame resolves one density and is not provisional; 0 bytes.
    /// </remarks>
    [Fact]
    public void WholeViewAndZoom_AllocateNothing()
    {
        using var pool = new PlotWorkerPool(4);
        using var data = new GridData([Pattern(1), Pattern(2), Pattern(3)]);
        var view = new View(0, 256, 0, 256);
        var spec = data.Spec(p => p with { ColorBy = data.Kind }, view, [Orange, Blue, Green]);
        using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
        using var engine = new PlotEngine(backend, Width, Height, 1, pool);
        var panel = new PanelId(0, 0);
        var views = Enumerable
            .Range(0, 30)
            .Select(i => 256 * Math.Pow(10, -2 * i / 29.0) / 2)
            .Select(half => new PanelView2D(ViewRange.FromValues(128 - half, 128 + half), ViewRange.FromValues(128 - half, 128 + half)))
            .ToArray();
        engine.SetPlot(spec);
        engine.RenderFrame();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var each in views)
            {
                engine.Views.SetView(panel, each);
                engine.RenderFrame();
                while (engine.IsProvisional)
                {
                    Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "The frames stayed provisional for 60 s.");
                    engine.RenderFrame();
                }
            }
        }

        // An allocation that follows a collection is counted in every run (.cursor/rules/bench.mdc).
        GC.Collect();
        var (resolved, provisional) = (0, 0);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < views.Length; i++)
        {
            engine.Views.SetView(panel, views[i]);
            engine.RenderFrame();
            resolved += engine.Plan!.List.DensityResolves.Length;
            provisional += engine.IsProvisional ? 1 : 0;
        }

        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal((views.Length, 0), (resolved, provisional));
        Assert.Equal(0, bytes);
    }

    /// <summary>Returns a grid of 0 to 12 points a bin, about 6 on average, so that a part passes the density split and has a tile.</summary>
    private static int[] Pattern(int seed)
    {
        var random = new Random(seed);
        var grid = new int[Bins * Bins];
        for (var i = 0; i < grid.Length; i++)
        {
            grid[i] = random.Next(13);
        }

        return grid;
    }

    /// <summary>Returns the sum of counts and the mean color, in 0 to 255.</summary>
    private static Pixel Mean(double[] counts, Color[] colors)
    {
        var sum = counts.Sum();
        double Channel(Func<Color, byte> of) => sum > 0 ? counts.Zip(colors, (c, color) => c * of(color)).Sum() / sum : 0;
        return new Pixel(sum, counts[0], counts[1], Channel(c => c.R), Channel(c => c.G), Channel(c => c.B));
    }

    /// <summary>Returns the panel's sums, row by row, from the grids' bins of a unit: the corner points are of the first and the last bin.</summary>
    private static Pixel[] Sums(int[][] grids, Color[] colors, View view)
    {
        var area = view.PerUnitX * view.PerUnitY;
        return Each(view, (x, y) =>
        {
            var (i, j) = ((int)Math.Floor(x), (int)Math.Floor(y));
            var inside = i is >= 0 and < Bins && j is >= 0 and < Bins;
            var corner = (i, j) is (0, 0) or (Bins - 1, Bins - 1) ? 1 : 0;
            return Mean([.. grids.Select(grid => inside ? (grid[(j * Bins) + i] + corner) / area : 0)], colors);
        });
    }

    /// <summary>
    /// Returns a value for each pixel of the panel, row by row, from the data at its center; a sum of NaN where the center is
    /// within a thousandth of a unit of a whole one, where a bin ends.
    /// </summary>
    private static Pixel[] Each(View view, Func<double, double, Pixel> of)
    {
        var pixels = new Pixel[Width * Height];
        for (var i = 0; i < pixels.Length; i++)
        {
            var x = view.X0 + (((i % Width) + 0.5) / view.PerUnitX);
            var y = view.Y1 - (((i / Width) + 0.5) / view.PerUnitY);
            pixels[i] = OnEdge(x) || OnEdge(y) ? default(Pixel) with { Sum = double.NaN } : of(x, y);
        }

        return pixels;

        static bool OnEdge(double value) => Math.Abs(Math.Round(value) - value) < 1e-3;
    }

    private static void AssertPixels(Drawn drawn, Pixel[] sums, DensityNorm norm, double top, double opacity, Func<int, bool>? faded = null)
    {
        var compared = 0;
        for (var i = 0; i < sums.Length; i++)
        {
            var sum = sums[i];
            if (double.IsNaN(sum.Sum))
            {
                continue;
            }

            compared++;
            var t = norm switch
            {
                DensityNorm.Linear => sum.Sum / top,
                DensityNorm.Cbrt => Math.Cbrt(sum.Sum / top),
                _ => Math.Log(1 + sum.Sum) / Math.Log(1 + top),
            };
            var alpha = t * opacity * (faded?.Invoke(i) == true ? 0.2 : 1);
            var at = i * 4;
            foreach (var (pixels, back) in new[] { (drawn.Black, 0), (drawn.White, 255) })
            {
                Near(sum.R, pixels[at], 0);
                Near(sum.G, pixels[at + 1], 1);
                Near(sum.B, pixels[at + 2], 2);

                void Near(double color, byte actual, int channel)
                {
                    var expected = (color * alpha) + (back * (1 - alpha));
                    var bound = sum.Sum == 0 ? 0 : 1;
                    Assert.True(
                        Math.Abs(expected - actual) <= bound,
                        $"pixel ({i % Width}, {i / Width}) over {back}, channel {channel}: {actual}, expected {expected:F3}."
                    );
                }
            }
        }

        // The pixels left out are those whose center is on a bin's edge to within a thousandth of a unit.
        Assert.True(compared > sums.Length * 0.95, $"{compared} of {sums.Length} pixels were compared.");
    }

    private static void AssertNear(Drawn first, Drawn second, int bound)
    {
        foreach (var (a, b) in new[] { (first.Black, second.Black), (first.White, second.White) })
        {
            for (var at = 0; at < a.Length; at++)
            {
                Assert.True(Math.Abs(a[at] - b[at]) <= bound, $"pixel {(at / 4) % Width}, {at / 4 / Width}, channel {at % 4}: {a[at]} and {b[at]}.");
            }
        }
    }

    /// <summary>
    /// Draws a spec over black and over white, each on a device of its own, and returns the panel's pixels: the target is
    /// wider than the panel by the legend, so that every spec's panel is <see cref="Width"/> × <see cref="Height"/>.
    /// A check reads the plan before it is disposed. With a selection, an engine draws the spec and then the selection.
    /// </summary>
    private static Drawn Draw(PlotSpec spec, PlotWorkerPool pool, Action<PlotPlan>? check = null, Selection2D? selection = null)
    {
        return new Drawn(Over(new Color(0, 0, 0, 255)), Over(new Color(255, 255, 255, 255)));

        byte[] Over(Color back)
        {
            using var backend = D3D11Backend.CreateForTest(useWarp: true, createDevice: null, new TextEngine(new FakeTextBackend()));
            var over = spec with { Theme = spec.Theme with { Background = back, PanelBackground = back } };
            using var probe = new HeadlessRenderer(backend, Width, Height, pool);
            probe.Render(over);
            var wide = Width + Width - probe.Plan!.Guides.PanelAt(0).Width;
            var target = new byte[wide * Height * 4];
            if (selection is null)
            {
                using var renderer = new HeadlessRenderer(backend, wide, Height, pool);
                renderer.Render(over);
                Assert.False(renderer.IsProvisional);
                Check(renderer.Plan!);
                renderer.Target.ReadPixels(target);
            }
            else
            {
                using var engine = new PlotEngine(backend, wide, Height, 1, pool) { WaitsForIndexes = true };
                engine.SetPlot(over);
                engine.RenderFrame();
                engine.Select(selection);
                for (var i = 0; i < 200 && (i == 0 || engine.IsProvisional); i++)
                {
                    engine.RenderFrame();
                }

                Assert.False(engine.IsProvisional);
                Check(engine.Plan!);
                engine.ReadPixels(target);
            }

            var pixels = new byte[Width * Height * 4];
            for (var y = 0; y < Height; y++)
            {
                target.AsSpan(y * wide * 4, Width * 4).CopyTo(pixels.AsSpan(y * Width * 4));
            }

            return pixels;
        }

        void Check(PlotPlan plan)
        {
            check?.Invoke(plan);
            var guide = plan.Guides.PanelAt(0);
            Assert.Equal((0, 0, Width, Height), (guide.Left, guide.Top, guide.Width, guide.Height));
        }
    }

    /// <summary>The domains of both axes, and the pixels a unit of each.</summary>
    private readonly record struct View(double X0, double X1, double Y0, double Y1)
    {
        public double PerUnitX => Width / (X1 - X0);

        public double PerUnitY => Height / (Y1 - Y0);
    }

    /// <summary>What a pixel holds: Σ c_k, the first two parts' c_k, and the mean color.</summary>
    private readonly record struct Pixel(double Sum, double First, double Second, double R, double G, double B);

    /// <summary>The panel's pixels over black and over white.</summary>
    private sealed record Drawn(byte[] Black, byte[] White);

    /// <summary>The columns of a grid's points, a category a grid, and their specs.</summary>
    private sealed class GridData : IDisposable
    {
        private readonly Column<double> _x;
        private readonly Column<double> _y;
        private readonly DataTable _table;

        public GridData(int[][] grids)
            : this(Points(grids)) { }

        public GridData(double[] x, double[] y, string?[] kinds)
            : this((x, y, kinds)) { }

        private GridData((double[] X, double[] Y, string?[] Kinds) points)
        {
            (_x, _y) = (Column.Wrap(points.X), Column.Wrap(points.Y));
            _table = DataTable.Create().Add("x", _x).Add("y", _y).Add("kind", Column.Categorical(points.Kinds)).Build();
        }

        public ColumnRef Kind => _table.Cat("kind").ToColumnRef();

        /// <summary>Returns a spec of one density layer without guides but the legend.</summary>
        public PlotSpec Spec(Func<PointLayerSpec, PointLayerSpec> change, View view, Color[] palette) =>
            new()
            {
                Theme = Theme.Light with { ShowAxes = false, ShowGrid = false, Padding = 0 },
                Data = _table,
                Layers =
                [
                    change(
                        new PointLayerSpec
                        {
                            X = _table.Col<double>("x"),
                            Y = _table.Col<double>("y"),
                            Draw = PointDraw.Density,
                        }
                    ),
                ],
                ScaleX = Scale.Linear().WithDomain(view.X0, view.X1),
                ScaleY = Scale.Linear().WithDomain(view.Y0, view.Y1),
                ScaleColor = palette.Length > 0 ? Scale.Ordinal(new Palette(palette)) : null,
            };

        public void Dispose()
        {
            _x.Dispose();
            _y.Dispose();
        }

        private static (double[] X, double[] Y, string?[] Kinds) Points(int[][] grids)
        {
            var (x, y, kinds) = (new List<double>(), new List<double>(), new List<string?>());
            for (var k = 0; k < grids.Length; k++)
            {
                for (var i = 0; i < grids[k].Length; i++)
                {
                    for (var n = 0; n < grids[k][i]; n++)
                    {
                        x.Add((i % Bins) + 0.5);
                        y.Add((i / Bins) + 0.5);
                    }
                }

                x.AddRange([0, Bins]);
                y.AddRange([0, Bins]);
                kinds.AddRange(Enumerable.Repeat<string?>($"k{k}", x.Count - kinds.Count));
            }

            return ([.. x], [.. y], [.. kinds]);
        }
    }
}
