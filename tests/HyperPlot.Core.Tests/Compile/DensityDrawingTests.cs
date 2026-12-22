using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>
/// What a density draws (design §5.5.2 "水準の選び方", "広さで正規化する", "描き方", "祖先のタイル", "濃さの上端 m", §10 R3b1 row):
/// the level of its tiles, its pieces from a cell's own tile, an ancestor's, or one fill, their colors, the top of the
/// scale, and the image records, all through a plan's render.
/// </summary>
/// <remarks>
/// The lattice of these tests (<see cref="Lattice"/>) is laid out so that every bin count is known without the code:
/// a dense part of 16 points a square unit over [0, 256]², whose quadrants at (0, 0) and (128, 128) hold one more point
/// each and so pass the density split (262,144), and two parts of the same 16 points a square unit with too few points
/// for any tile: a sparse part over [128, 192] × [64, 128] and a third over [112, 208]², whose ranges are 64 and 96 units
/// wide against the dense part's 256. Densities and tops are in points a square physical pixel.
/// </remarks>
[Collection("Large data")]
public sealed class DensityDrawingTests
{
    private const int Width = 512;
    private const int Height = 384;
    private const int DenseCount = (1024 * 1024) + 2;
    private const int SparseCount = (256 * 256) + 2;
    private const int ThirdCount = (384 * 384) + 2;

    /// <summary>
    /// The tile level is the deepest whose bins are at least a physical pixel, on the narrower of x and y, from 0 to 24
    /// (design §5.5.2 "水準の選び方"), at each zoom step and at exactly 1 pixel.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 140,000 seeded points over (0, 256)² and two at (0, 0) and (256, 256), so that the range is 256 on both axes;
    ///   Density; a plan of 512 × 384 physical pixels whose panel is the whole target.
    ///
    /// Steps:
    /// - For each level L from 0 to 24, render x domains [0, d] such that the range spans 2^(L + 8) pixels (bins of exactly
    ///   1 pixel) or 2^(L + 8) × (1 − 2^-30) pixels (bins just under 1 pixel), with y spanning 2^(L + 11) pixels; then the
    ///   same with x and y swapped.
    /// - Render 2^32 and 2^40 pixels on both axes.
    ///
    /// Expected:
    /// - Exactly 1 pixel on the narrower axis gives L; just under 1 pixel gives L − 1 (0 for L = 0), whichever axis is the
    ///   narrower. 2^32 pixels gives 24, and 2^40 pixels stays at 24.
    /// - No piece's cell is deeper than the chosen level.
    /// </remarks>
    [Fact]
    public void TileLevel_AtEachZoomStep_IsTheDeepestWithBinsOfAPixelOnTheNarrowerAxis()
    {
        const int Count = 140_000;
        const double Range = 256;
        var random = new Random(51);
        var x = new double[Count + 2];
        var y = new double[Count + 2];
        for (var i = 0; i < Count; i++)
        {
            (x[i], y[i]) = (random.NextDouble() * Range, random.NextDouble() * Range);
        }

        (x[Count], y[Count], x[Count + 1], y[Count + 1]) = (0, 0, Range, Range);
        using var xs = Column.Wrap(x);
        using var ys = Column.Wrap(y);
        var table = DataTable.Create().Add("x", xs).Add("y", ys).Build();
        using var pool = new PlotWorkerPool(2);
        using var plan = TestPlans.Create(pool, Width, Height);
        var point = new PointLayerSpec
        {
            X = table.Col<double>("x"),
            Y = table.Col<double>("y"),
            Draw = PointDraw.Density,
        };

        int Level(double pixelsX, double pixelsY)
        {
            // The range spans Range × Width / domain pixels: the domain is Range × Width / pixels, exact for a power of two.
            _ = plan.Render(
                GeomTesting.Spec(table, point) with
                {
                    ScaleX = Scale.Linear().WithDomain(0, Range * Width / pixelsX),
                    ScaleY = Scale.Linear().WithDomain(0, Range * Height / pixelsY),
                }
            );
            var guide = plan.Guides.PanelAt(0);
            Assert.Equal((0, 0, Width, Height), (guide.Left, guide.Top, guide.Width, guide.Height));
            var layer = (IndexedPointPlan)plan.Layers[0];
            Assert.All(layer.Pieces.ToArray(), piece => Assert.True(piece.CellLevel <= layer.TileLevel));
            return layer.TileLevel;
        }

        const double Under = 1 - (1.0 / (1L << 30));
        for (var level = 0; level <= 24; level++)
        {
            var exact = Math.Pow(2, level + 8);
            var deeper = Math.Pow(2, level + 11);
            var below = Math.Max(level - 1, 0);
            Assert.Equal(level, Level(exact, deeper));
            Assert.Equal(level, Level(deeper, exact));
            Assert.Equal(below, Level(exact * Under, deeper));
            Assert.Equal(below, Level(deeper, exact * Under));
        }

        Assert.Equal(24, Level(Math.Pow(2, 32), Math.Pow(2, 32)));
        Assert.Equal(24, Level(Math.Pow(2, 40), Math.Pow(2, 40)));
    }

    /// <summary>
    /// A cell of the view with no tile of its own reads its deepest ancestor's tile, and a cell with no ancestor's tile is
    /// one fill of its points over its area on the screen, a record of no tile over the cell (design §5.5.2 "水準の選び方", "祖先の
    /// タイル", "広さで正規化する").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The lattice: the dense part's root and its quadrants at (0, 0) and (128, 128) have tiles, its other two quadrants
    ///   and every deeper cell have none; the sparse and the third part have no tile. Density; a panel of 512 × 384 beside
    ///   the legend.
    ///
    /// Steps:
    /// - Render 3 pixels a unit around (128, 128): the dense part's range spans 768 pixels (level 1), the sparse part's 192
    ///   (level 0).
    /// - Render 24 pixels a unit around (128, 120): the dense part's 6,144 pixels (level 4), the sparse part's 1,536 (level
    ///   2), the third part's 2,304 (level 3).
    ///
    /// Expected:
    /// - Level 1: four pieces, one a quadrant; the quadrants at (0, 0) and (128, 128) read their own tiles, the other two
    ///   read the root's. The sparse part is one fill of its root cell: 65,538 points over 192 × 192 pixels, recorded as
    ///   one fill from (256, 192) to (448, 384). Four records of tiles.
    /// - Level 4: the dense pieces are cells of level 4; those in the quadrants with tiles read their quadrant's tile, the
    ///   others the root's, and both kinds are drawn. The sparse part's cell [128, 144) × [112, 128) is one fill of 4,096
    ///   points over 384 × 384 pixels, 1/36, recorded as one fill from (256, 0) to (640, 384). The third part's cells
    ///   are fills of level 3, its cell [124, 136) × [112, 124) of 2,304 points over 288 × 288 pixels, 1/36 too.
    /// </remarks>
    [Fact]
    public void Pieces_CellsWithoutATile_ReadTheirAncestorsTileOrAreOneFill()
    {
        using var data = Lattice();
        using var pool = new PlotWorkerPool(4);
        using var plan = LatticePlan(pool);
        var point = data.Point(DensityNorm.Log, opacity: 1);

        var coarse = plan.Render(View(data, point, perUnit: 3, centerX: 128, centerY: 128));
        var (dense, sparse, _) = Parts(plan);
        Assert.Equal((1, 0), (dense.TileLevel, sparse.TileLevel));
        Assert.Equal(
            [new DensityPiece(0, 1, 0, 1, 0), new DensityPiece(1, 1, 0, 0, 0), new DensityPiece(2, 1, 0, 0, 0), new DensityPiece(3, 1, 3, 1, 0)],
            dense.Pieces.ToArray().OrderBy(p => p.CellCode)
        );
        var root = Assert.Single(sparse.Pieces.ToArray());
        Assert.Equal((0UL, 0, 0UL, -1), (root.CellCode, root.CellLevel, root.TileCode, root.TileLevel));
        Near(65_538.0 / (192 * 192), root.Count);
        Assert.Equal(4, coarse.Images.ToArray().Count(image => !IsFill(image)));
        Assert.Contains(coarse.Images.ToArray(), image => IsFill(image) && Covers(image, 256, 192, 192));

        var fine = plan.Render(View(data, point, perUnit: 24, centerX: 128, centerY: 120));
        (dense, sparse, var third) = Parts(plan);
        Assert.Equal((4, 2, 3), (dense.TileLevel, sparse.TileLevel, third.TileLevel));
        var pieces = dense.Pieces.ToArray();
        var (ownQuadrant, rootTile) = (0, 0);
        foreach (var piece in pieces)
        {
            Assert.Equal(4, piece.CellLevel);
            var (cornerX, cornerY) = Corner(dense, piece.CellCode, piece.CellLevel);
            if ((cornerX < 128) == (cornerY < 128))
            {
                // The quadrant's own tile: the cell's code at level 1 is the upper two bits of its code at level 4.
                Assert.Equal((piece.CellCode >> 6, 1), (piece.TileCode, piece.TileLevel));
                ownQuadrant++;
            }
            else
            {
                Assert.Equal((0UL, 0), (piece.TileCode, piece.TileLevel));
                rootTile++;
            }
        }

        Assert.True(ownQuadrant > 0 && rootTile > 0);
        Assert.Contains(pieces, p => Corner(dense, p.CellCode, p.CellLevel) == (112, 112));
        Assert.Contains(pieces, p => Corner(dense, p.CellCode, p.CellLevel) == (128, 112));
        Assert.Equal(pieces.Length, fine.Images.ToArray().Count(image => !IsFill(image)));
        var fill = Assert.Single(sparse.Pieces.ToArray());
        Assert.Equal((2, -1), (fill.CellLevel, fill.TileLevel));
        Near(1.0 / 36, fill.Count);
        Assert.Equal((128.0, 112.0), Corner(sparse, fill.CellCode, fill.CellLevel));
        Assert.Contains(fine.Images.ToArray(), image => IsFill(image) && Covers(image, 256, 0, 384));
        var thirds = third.Pieces.ToArray();
        Assert.All(thirds, p => Assert.Equal((3, -1), (p.CellLevel, p.TileLevel)));
        var cell = Assert.Single(thirds, p => Corner(third, p.CellCode, p.CellLevel) == (124, 112));
        Near(1.0 / 36, cell.Count);
        Assert.Contains(fine.Images.ToArray(), image => IsFill(image) && Covers(image, 160, 96, 288));
    }

    /// <summary>
    /// The same density of points adds the same points a square physical pixel whether a bin of the chosen level's tile, of an
    /// ancestor's tile, or a fill draws it, and whatever the range of the part that draws it (design §5.5.2 "広さで正規化す
    /// る", "行 R3d1 のカテゴリの密度の合成").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The lattice, 16 points a square unit wherever it has points, in three parts whose ranges are 256, 64, and 96 units
    ///   wide (ratios of 4, 8/3, and 3/2), colored by the part.
    ///
    /// Steps:
    /// - Render 3 pixels a unit around (128, 128): 16/9 points a square pixel. The dense part draws its quadrants' own
    ///   tiles (bins of 4 points over 1.5 × 1.5 pixels) and the root's (bins of 16 over 3 × 3).
    /// - Render 24 pixels a unit around (128, 120): 1/36 points a square pixel, drawn from a quadrant's tile (bins of 4 over
    ///   12 × 12 pixels), from the root's (bins of 16 over 24 × 24), as the sparse part's fill (4,096 points over 384 × 384)
    ///   and as the third part's fills (2,304 points over 288 × 288; 2,305 in the one of its corner point (112, 112)).
    ///
    /// Expected:
    /// - Every record's points a square pixel, its count (4, 16, or a fill's 1) times its Opacity, are 16/9 and 1/36, to within
    ///   1e-6 of each, but the fills that hold a corner point: 65,538 / 36,864 and 147,458 / 82,944 (the whole sparse and third
    ///   part, 192 and 288 pixels a side) and 2,305 / 82,944. Both tiles are drawn each time.
    /// - Every record has the flag of an addition and no other but a fill's, and its part's color: Tab10's first three.
    /// </remarks>
    [Fact]
    public void SameDensity_FromAnyTileOrFillOfAnyPart_AddsTheSame()
    {
        using var data = Lattice();
        using var pool = new PlotWorkerPool(4);
        using var plan = LatticePlan(pool);
        var point = data.Point(DensityNorm.Log, opacity: 1);

        var coarse = plan.Render(View(data, point, perUnit: 3, centerX: 128, centerY: 128)).Images.ToArray();
        Check(coarse, 16.0 / 9, [65_538.0 / 36_864, 147_458.0 / 82_944], deepest: 0);
        Assert.Equal([0, 1], coarse.Where(image => !IsFill(image)).Select(ShallowerOf).Distinct().Order());

        var fine = plan.Render(View(data, point, perUnit: 24, centerX: 128, centerY: 120)).Images.ToArray();
        Check(fine, 1.0 / 36, [2_305.0 / 82_944], deepest: 3);
        Assert.Equal([3, 4], fine.Where(image => !IsFill(image)).Select(ShallowerOf).Distinct().Order());
        var colors = fine.Select(image => new Vector3(image.Low, image.High, image.Middle) * 255).Distinct().ToArray();
        Assert.Equal(3, colors.Length);
        foreach (var k in Enumerable.Range(0, 3))
        {
            var expected = new Vector3(Palettes.Tab10[k].R, Palettes.Tab10[k].G, Palettes.Tab10[k].B);
            Assert.Contains(colors, color => Vector3.Distance(color, expected) < 1e-3);
        }

        // An ancestor of the deepest tile holds 16 points a bin, and that tile 4.
        static void Check(ImageInstance[] images, double density, double[] withCorner, int deepest)
        {
            Assert.All(images, image =>
            {
                var fill = IsFill(image);
                Assert.Equal(ImageInstance.DensityAdd | (fill ? ImageInstance.NoTile : 0), image.Flags);
                var added =
                    image.Opacity
                    * (
                        fill ? 1.0
                        : ShallowerOf(image) == deepest ? 4
                        : 16
                    );
                Assert.True(
                    Math.Abs(added - density) <= 1e-6 * density || (fill && withCorner.Any(corner => Math.Abs(added - corner) <= 1e-6 * corner)),
                    $"The record adds {added}, not {density}."
                );
            });
            Assert.Contains(images, IsFill);
        }
    }

    /// <summary>
    /// The same density of points gives the same color in a layer without a split whether a bin of the chosen level's tile or
    /// of an ancestor's draws it, for each norm (design §5.5.2 "広さで正規化する").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The lattice's dense part alone, with 16 points more at (120.25, 120.25), a layer without a split. Density over the
    ///   Viridis map at opacity 1 with the norm of the case; a panel of 512 × 384.
    /// - The shader's t of a texel value v, as Image.hlsl writes it: s(v) of the transform (none, symlog log10(1 + v / C),
    ///   pow v^C), then (s − low) / (high − low), held to [0, 1].
    /// - The design's t of a density d under a top m: log(1 + d) / log(1 + m), d / m, or ∛d / ∛m, with both in points a
    ///   square physical pixel.
    ///
    /// Steps:
    /// - Render 3 pixels a unit around (128, 128): 16/9 points a square pixel, from the quadrants' own tiles (bins of 4) and
    ///   the root's (bins of 16). The top is 20 / 2.25, the quadrant's bin of the 16 points more.
    /// - Render 24 pixels a unit around (128, 120): 1/36 points a square pixel, from a quadrant's tile and the root's. The top
    ///   is 20 / 144.
    ///
    /// Expected:
    /// - Every image record's t of its tile's bin (4 for a quadrant's, 16 for the root's) is the design's t, to within 1e-6, and
    ///   both kinds are drawn each time. No density is added to the sums and none resolved.
    /// </remarks>
    /// <param name="norm">The norm.</param>
    [Theory]
    [InlineData(DensityNorm.Log)]
    [InlineData(DensityNorm.Linear)]
    [InlineData(DensityNorm.Cbrt)]
    public void SameDensity_FromAnyTileOfALayerWithoutASplit_HasTheSameColor(DensityNorm norm)
    {
        using var data = Lattice(split: false);
        using var pool = new PlotWorkerPool(4);
        using var plan = TestPlans.Create(pool, Width, Height);
        var point = data.Point(norm, opacity: 1) with { DensityMap = ColorMaps.Viridis };

        var coarse = plan.Render(View(data, point, perUnit: 3, centerX: 128, centerY: 128)).Images.ToArray();
        var expected = Design(norm, 16.0 / 9, 20 / 2.25);
        Assert.All(coarse, image => Assert.Equal(expected, ShaderT(image, ShallowerOf(image) == 0 ? 4 : 16), 6));
        Assert.Equal([0, 1], coarse.Select(ShallowerOf).Distinct().Order());

        var list = plan.Render(View(data, point, perUnit: 24, centerX: 128, centerY: 120));
        var fine = list.Images.ToArray();
        expected = Design(norm, 1.0 / 36, 20.0 / 144);
        Assert.All(fine, image => Assert.Equal(expected, ShaderT(image, ShallowerOf(image) == 3 ? 4 : 16), 6));
        Assert.Equal([3, 4], fine.Select(ShallowerOf).Distinct().Order());
        Assert.Equal(0, list.DensityResolves.Length);
        Assert.DoesNotContain(list.Commands.ToArray(), command => command.Kind == RenderCommandKind.DensityAdd);
    }

    /// <summary>
    /// The densities of a split layer are additions to the sums and one resolve after them all, and the parts' order leaves the
    /// resolve and the set of the additions the same (design §5.5.2 "行 R3d1 のカテゴリの密度の合成").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The lattice colored by its parts, numbered d, s, t, and the same rows numbered t, s, d with the palette reversed, so
    ///   that each part keeps its color; Cbrt at Opacity 0.75; 24 pixels a unit around (128, 120).
    ///
    /// Steps:
    /// - Render both, and both again with no density in view.
    ///
    /// Expected:
    /// - The commands of the density are all additions, then one resolve, of Cbrt, the opacity 0.75, no table, and no
    ///   highlight, under the panel's clip; the backend's steps hold one resolve, after its additions.
    /// - The two resolves are equal. The additions are equal as sets but for the slots of their tiles, in another order.
    /// - Out of the data's range: no addition and no resolve.
    /// </remarks>
    [Fact]
    public void SplitLayer_RecordsAdditionsAndOneResolve_WhateverThePartsOrder()
    {
        using var data = Lattice();
        using var reversed = Lattice(names: ["t", "s", "d"]);
        using var pool = new PlotWorkerPool(4);
        var (red, green, blue) = (new Color(200, 10, 10, 255), new Color(10, 200, 10, 255), new Color(10, 10, 200, 255));

        (ImageInstance[] Adds, DensityResolve Resolve) Record(LatticeData lattice, Palette palette)
        {
            using var plan = LatticePlan(pool);
            var spec = View(lattice, lattice.Point(DensityNorm.Cbrt, opacity: 0.75), perUnit: 24, centerX: 128, centerY: 120);
            var list = plan.Render(spec with { ScaleColor = Scale.Ordinal(palette) });
            var kinds = list.Commands.ToArray().Select(c => c.Kind).Where(k => k is RenderCommandKind.DensityAdd or RenderCommandKind.DensityResolve);
            Assert.Equal([.. Enumerable.Repeat(RenderCommandKind.DensityAdd, list.Images.Length), RenderCommandKind.DensityResolve], kinds);
            var text = new TextEngine(new FakeTextBackend());
            text.Prepare(list, 1024, Height);
            var steps = text.Steps.ToArray().Select(step => step.Kind).ToArray();
            var resolve = Assert.Single(steps, kind => kind == DrawStepKind.DensityResolve);
            Assert.Equal(DrawStepKind.DensityAdds, steps[Array.IndexOf(steps, resolve) - 1]);
            Assert.True(Array.LastIndexOf(steps, DrawStepKind.DensityAdds) < Array.IndexOf(steps, resolve));

            var recorded = (
                Adds: list.Images.ToArray().Select(image => image with { Slice = 0 }).ToArray(),
                Resolve: Assert.Single(list.DensityResolves.ToArray())
            );

            // The plan records into the same list again.
            var empty = plan.Render(View(lattice, lattice.Point(DensityNorm.Cbrt, opacity: 0.75), perUnit: 24, centerX: 900, centerY: 900));
            Assert.Equal((0, 0), (empty.Images.Length, empty.DensityResolves.Length));
            return recorded;
        }

        var first = Record(data, new Palette(red, green, blue));
        var second = Record(reversed, new Palette(blue, green, red));

        Assert.Equal(new DensityResolve(DensityNorm.Cbrt, 0, 0.75f, -1, 0, new ClipRect(0, 0, Width, Height)), first.Resolve);
        Assert.Equal(first.Resolve, second.Resolve);
        Assert.NotEqual(first.Adds, second.Adds);
        Assert.Equal(Sorted(first.Adds), Sorted(second.Adds));

        static ImageInstance[] Sorted(ImageInstance[] adds) =>
            [.. adds.OrderBy(a => a.Low).ThenBy(a => a.High).ThenBy(a => a.Origin.X).ThenBy(a => a.Origin.Y)];
    }

    /// <summary>
    /// The top of the scale is the largest bin or fill drawn this frame in points a square physical pixel, and the parts of
    /// a split layer share it (design §5.5.2 "濃さの上端 m").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The lattice: the root tile's largest bin holds 17 points (16 and a corner point), each quadrant tile's 5 (4 and a
    ///   corner point), but no view below holds a corner point of the dense part, so its bins in view hold 4 (a quadrant's)
    ///   and 16 (the root's) (design §5.5.2 "最大のビン", Issue #572); the sparse part's fills hold 4,096 points a 16 × 16
    ///   cell, and the third part's 2,304 a 12 × 12 cell, 2,305 the cell of its corner point (112, 112). Density with Linear.
    ///
    /// Steps:
    /// - Render 3 pixels a unit around (128, 128): quadrant bins of 1.5 × 1.5 pixels, root bins of 3 × 3.
    /// - Render 24 pixels a unit around (128, 120): quadrant bins of 12 × 12 pixels, root bins of 24 × 24, fills of
    ///   384 × 384.
    /// - Render 24 pixels a unit around (160, 100), where no quadrant tile is drawn: the root's, and fills.
    ///
    /// Expected:
    /// - Tops of 65,538 / 36,864 (the sparse part's one fill of 64 × 64 units, over the bins in view of 4 / 2.25 and 16 / 9);
    ///   2,305 / 82,944 (the third part's fill of its corner point, over 4 / 144, 16 / 576, and 1/36); and 1/36 (the
    ///   root's bins of 16 over 576 and the sparse part's fills), to within 1e-9 of each.
    /// - The three parts read the same switch and the same panel's top.
    /// </remarks>
    [Fact]
    public void Top_IsTheLargestNormalizedBinDrawn_AndTheParts_ShareIt()
    {
        using var data = Lattice();
        using var pool = new PlotWorkerPool(4);
        using var plan = LatticePlan(pool);
        var point = data.Point(DensityNorm.Linear, opacity: 1);

        _ = plan.Render(View(data, point, perUnit: 3, centerX: 128, centerY: 128));
        var (dense, sparse, third) = Parts(plan);
        Assert.Same(dense.Switch, sparse.Switch);
        Assert.Same(dense.Switch, third.Switch);
        Near(65_538.0 / 36_864, dense.Panel.Top);

        Assert.Same(dense.Panel, sparse.Panel);
        Assert.Same(dense.Panel, third.Panel);

        _ = plan.Render(View(data, point, perUnit: 24, centerX: 128, centerY: 120));
        Near(2_305.0 / 82_944, dense.Panel.Top);

        _ = plan.Render(View(data, point, perUnit: 24, centerX: 160, centerY: 100));
        Assert.All(dense.Pieces.ToArray(), p => Assert.Equal(0, p.TileLevel));
        Assert.NotEmpty(sparse.Pieces.ToArray());
        Near(1.0 / 36, dense.Panel.Top);
    }

    /// <summary>
    /// The largest bin an Auto layer's switch reads is the top a density would draw under, the largest normalized bin of
    /// the chosen level's tiles, their ancestors', and the fills in view, the greatest of the parts', and it is read on frames
    /// of raw points too (design §5.5.2 "最大のビン").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The lattice, drawn with Auto at 1 DIP (raw points: its predicted time is far under 14.1 ms), Linear.
    ///
    /// Steps:
    /// - Render 3 pixels a unit around (128, 128), 24 around (128, 120), and 24 around (160, 100).
    ///
    /// Expected:
    /// - Raw points each time; the largest bin is 65,538 / 36,864, 2,305 / 82,944, and 1/36, the tops of
    ///   <see cref="Top_IsTheLargestNormalizedBinDrawn_AndTheParts_ShareIt"/>, to within 1e-9 of each.
    /// </remarks>
    [Fact]
    public void LargestBin_IsTheDensitysTop_OnRawFramesToo()
    {
        using var data = Lattice();
        using var pool = new PlotWorkerPool(4);
        using var plan = LatticePlan(pool);
        var point = data.Point(DensityNorm.Linear, opacity: 1) with { Draw = PointDraw.Auto, Size = 1 };

        foreach (
            var (perUnit, x, y, top) in new[] { (3.0, 128.0, 128.0, 65_538.0 / 36_864), (24, 128, 120, 2_305.0 / 82_944), (24, 160, 100, 1.0 / 36) }
        )
        {
            _ = plan.Render(View(data, point, perUnit, x, y));
            var (dense, _, _) = Parts(plan);
            Assert.False(dense.DrewDensity);
            Near(top, dense.Switch.LastLargestBin);
        }
    }

    /// <summary>
    /// The top of a density and the largest bin of an Auto layer are the largest of the blocks of 16 × 16 bins that the
    /// view touches in each tile drawn, the view's first bin rounded down and its last up: at the view's edge in a cell's own
    /// tile, at a block's and at a cell's boundary, outside the data, in an empty band of a tile, on a log, a clamped, and a
    /// reversed axis (design §5.5.2 "最大のビン", "濃さの上端 m", "クランプする軸", Issue #572).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - <see cref="Blocks"/>: 16 points a square unit over [0, 256]² but the band y ∈ [64, 80), two corner points, and
    ///   spikes of 20,000 points at (40.25, 100.25) and 15,000 at (127.75, 4.25). With x along u (the case's axis: u itself,
    ///   or 10^(u / 64) under a log scale), the quadrants [0, 128)² and [128, 256]² pass the density split and have tiles of
    ///   their own (bins of 0.5 units), the other two read the root's (bins of 1 unit). A bin of a quadrant's tile holds 4
    ///   points, the spikes' 20,004 and 15,004, in the blocks (5, 12) and (15, 0) of [0, 128)²'s tile; the band's blocks
    ///   hold 0. A root's bin holds 16.
    /// - A panel of 512 × 384 at 3 pixels a unit of u and of y (bins of 1.5 × 1.5 and 3 × 3 pixels, level 1), Density and
    ///   Auto at 1 DIP, Linear over Viridis.
    ///
    /// Steps, x from u = left, y from bottom:
    /// - far: left 50, bottom 20 (the spike at x = 40.25 is a block and more left of the view).
    /// - widened left: left 47.9 (the spike's block [40, 48) touches the view at its first bin, 95.8 rounded down).
    /// - widened right: the view's right end at 40.1 (the spike's bin, 80.2 rounded up, is the view's last).
    /// - block boundary: left 48, the first bin 96 exactly, the spike's block left out (not on the log axis).
    /// - cell boundary: left 128, bottom 0: the quadrant [0, 128)² touches the view along x = 128 alone, its part is empty,
    ///   and the spike at (127.75, 4.25) is outside.
    /// - outside: left 300, past the data.
    /// - empty band: left 20, y over [68, 76] at 48 pixels a unit (still level 1, by the narrower axis): every block the view
    ///   touches lies in the band.
    ///
    /// Expected, the density's top and the Auto layer's largest bin each:
    /// - far 16/9 (4 points over 2.25 px², and 16 over 9); widened left and right 20,004 / 2.25, read from [0, 128)²'s own
    ///   tile; block and cell boundary 16/9; outside 0; empty band 0; to within 1e-9 of each, on every axis of the case.
    /// </remarks>
    [Theory]
    [InlineData("linear")]
    [InlineData("log")]
    [InlineData("clamp")]
    [InlineData("reverse")]
    public void Top_AtTheViewsEdge_IsTheLargestOfTheBlocksInView(string axis)
    {
        const double Lattice = 16.0 / 9;
        const double Spike = 20_004 / 2.25;
        using var data = Blocks(log: axis == "log");
        using var pool = new PlotWorkerPool(4);
        using var plan = TestPlans.Create(pool, Width, Height);
        IndexedPointPlan Draw(PointDraw draw, double left, double bottom, double perUnitY)
        {
            var (from, to) = (left, left + (Width / 3.0));
            var scaleX = axis switch
            {
                "log" => (ScaleSpec)Scale.Log().WithDomain(Math.Pow(10, from / 64), Math.Pow(10, to / 64)),
                "clamp" => Scale.Linear().WithDomain(from, to) with { Clamp = true },
                "reverse" => Scale.Linear().WithDomain(from, to) with { Reverse = true },
                _ => Scale.Linear().WithDomain(from, to),
            };
            var scaleY = Scale.Linear().WithDomain(bottom, bottom + (Height / perUnitY)) with { Clamp = axis == "clamp" };
            var point = new PointLayerSpec
            {
                X = data.Table.Col<double>("x"),
                Y = data.Table.Col<double>("y"),
                Draw = draw,
                Size = 1,
                DensityNorm = DensityNorm.Linear,
                DensityMap = ColorMaps.Viridis,
            };
            _ = plan.Render(GeomTesting.Spec(data.Table, point) with { ScaleX = scaleX, ScaleY = scaleY });
            var guide = plan.Guides.PanelAt(0);
            Assert.Equal((0, 0, Width, Height), (guide.Left, guide.Top, guide.Width, guide.Height));
            var layer = (IndexedPointPlan)plan.Layers[0];
            Assert.Equal(1, layer.TileLevel);
            return layer;
        }

        var cases = new List<(string Name, double Left, double Bottom, double PerUnitY, double Top)>
        {
            ("far", 50, 20, 3, Lattice),
            ("widened left", 47.9, 20, 3, Spike),
            ("widened right", 40.1 - (Width / 3.0), 20, 3, Spike),
            ("cell boundary", 128, 0, 3, Lattice),
            ("outside", 300, 20, 3, 0),
            ("empty band", 20, 68, 48, 0),
        };
        if (axis != "log")
        {
            cases.Add(("block boundary", 48, 20, 3, Lattice));
        }

        foreach (var (name, left, bottom, perUnitY, top) in cases)
        {
            var density = Draw(PointDraw.Density, left, bottom, perUnitY);
            Assert.True(Math.Abs(density.PieceTop - top) <= 1e-9 * top, $"{axis}, {name}: the density's top is {density.PieceTop}, not {top}.");
            if (top == Spike)
            {
                // The spike's quadrant is drawn from its own tile.
                Assert.Contains(new DensityPiece(0, 1, 0, 1, 0), density.Pieces.ToArray());
            }

            var auto = Draw(PointDraw.Auto, left, bottom, perUnitY);
            Assert.False(auto.DrewDensity, $"{axis}, {name}: the Auto layer drew a density.");
            var bin = auto.Switch.LastLargestBin;
            Assert.True(Math.Abs(bin - top) <= 1e-9 * top, $"{axis}, {name}: the Auto layer's largest bin is {bin}, not {top}.");
        }
    }

    /// <summary>
    /// A density's image record holds the cell's face, the part of its own or its ancestor's tile it reads, the paint of
    /// its norm under the top for the tile's bin area on the screen, the color table, the opacity, and the zero-is-
    /// transparent flag (design §5.5.2 "描き方", "祖先のタイル", "広さで正規化する").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The lattice's dense part alone, with 16 points more at (120.25, 120.25), a layer without a split; Density over Viridis
    ///   with the norm of the case at opacity 0.75; a panel of 512 × 384 (y up, so a texel row runs toward lower pixels).
    ///
    /// Steps:
    /// - Render 3 pixels a unit around (128, 128) (top 20 / 2.25, the bin of the 16 points more): read the record whose corner is the quadrant
    ///   [0, 128)² (its own tile, bins of 1.5 × 1.5 pixels).
    /// - Render 24 pixels a unit around (128, 120) (top 20 / 144): read the records of the cells [112, 128)² (the quadrant's
    ///   tile, bins of 12 × 12 pixels) and [128, 144) × [112, 128) (the root's tile, bins of 24 × 24 pixels).
    ///
    /// Expected, for each record:
    /// - Origin at the cell's lower-left corner in pixels: (−128, 576), (−128, 384), and (256, 384); a texel of 1.5 pixels
    ///   along x and −1.5 along y; Range (0, 0, 256, 256).
    /// - SampleOrigin (0, 0), (224, 224), and (128, 112) in face texels; SampleScale 1, 1/8, and 1/16.
    /// - Flags: the transform of the norm (Linear 0, Log 2 for symlog, Cbrt 3 for pow) in bits 2 and 3, and bit 6 for
    ///   zero is transparent, nothing else. Constant, Low, and High as the design gives them for a top m and a bin area a:
    ///   Linear 0, 0, m · a; Log a, 0, log10(1 + m); Cbrt 1/3, 0, ∛m · ∛a.
    /// - Table is Viridis's row; Opacity 0.75; Slice within a page of 64.
    /// </remarks>
    [Theory]
    [InlineData(DensityNorm.Log)]
    [InlineData(DensityNorm.Linear)]
    [InlineData(DensityNorm.Cbrt)]
    public void ImageRecord_HoldsTheFaceTheTilesPartAndThePaint(DensityNorm norm)
    {
        using var data = Lattice(split: false);
        using var pool = new PlotWorkerPool(4);
        using var plan = TestPlans.Create(pool, Width, Height);
        var point = data.Point(norm, opacity: 0.75) with { DensityMap = ColorMaps.Viridis };

        var coarse = plan.Render(View(data, point, perUnit: 3, centerX: 128, centerY: 128)).Images.ToArray();
        Check(At(coarse, -128, 576), shallower: 0, area: 2.25, top: 20 / 2.25, sampleOrigin: Vector2.Zero);

        var fine = plan.Render(View(data, point, perUnit: 24, centerX: 128, centerY: 120)).Images.ToArray();
        Check(At(fine, -128, 384), shallower: 3, area: 144, top: 20.0 / 144, sampleOrigin: new Vector2(224, 224));
        Check(At(fine, 256, 384), shallower: 4, area: 576, top: 20.0 / 144, sampleOrigin: new Vector2(128, 112));

        static ImageInstance At(ImageInstance[] images, float x, float y) =>
            Assert.Single(images, i => Math.Abs(i.Origin.X - x) < 1e-3 && Math.Abs(i.Origin.Y - y) < 1e-3);

        void Check(in ImageInstance image, int shallower, double area, double top, Vector2 sampleOrigin)
        {
            var (kind, constant, high) = norm switch
            {
                DensityNorm.Linear => (0u, 0.0, top * area),
                DensityNorm.Log => (2u, area, Math.Log10(1 + top)),
                _ => (3u, 1.0 / 3, Math.Cbrt(top) * Math.Cbrt(area)),
            };
            Assert.Equal((kind << 2) | ImageInstance.ZeroTransparent, image.Flags);
            Assert.Equal(constant, image.Constant, 1e-6 * Math.Max(1, constant));
            Assert.Equal(0f, image.Low);
            Assert.Equal(high, image.High, 1e-6 * high);
            Assert.Equal(new Vector4(0, 0, 256, 256), image.Range);
            Assert.Equal(sampleOrigin, image.SampleOrigin);
            Assert.Equal(Math.Pow(2, -shallower), image.SampleScale, 9);
            Assert.Equal(1.5, image.AlongU.X, 4);
            Assert.Equal(0, image.AlongU.Y, 6);
            Assert.Equal(0, image.AlongV.X, 6);
            Assert.Equal(-1.5, image.AlongV.Y, 4);
            Assert.Equal((uint)plan.Images.Table(ColorMaps.Viridis), image.Table);
            Assert.Equal(0.75f, image.Opacity);
            Assert.InRange(image.Slice, 0u, (uint)ResidencyCache.PageSlots - 1);
        }
    }

    /// <summary>Asserts a value to within 1e-9 of its size: the pixels a unit are a division of the panel by the domain.</summary>
    private static void Near(double expected, double actual) => Assert.Equal(expected, actual, 1e-9 * Math.Abs(expected));

    /// <summary>Returns the shader's t of a texel value v of an image record: s(v), then (s − low) / (high − low) in [0, 1].</summary>
    private static double ShaderT(in ImageInstance image, double value)
    {
        var s = ((image.Flags >> 2) & 3) switch
        {
            2 => Math.Log10(1 + (value / image.Constant)),
            3 => Math.Pow(value, image.Constant),
            _ => value,
        };
        return Math.Clamp((s - image.Low) / (image.High - image.Low), 0, 1);
    }

    /// <summary>Returns the design's t of a density under a top (design §5.5.2 "描き方").</summary>
    private static double Design(DensityNorm norm, double density, double top) =>
        norm switch
        {
            DensityNorm.Linear => density / top,
            DensityNorm.Cbrt => Math.Cbrt(density) / Math.Cbrt(top),
            _ => Math.Log(1 + density) / Math.Log(1 + top),
        };

    /// <summary>Returns k, the levels between the chosen level and the tile a record reads: its SampleScale is 2^-k.</summary>
    private static int ShallowerOf(ImageInstance image) => (int)Math.Round(-Math.Log2(image.SampleScale));

    /// <summary>Returns whether a record adds a fill to the density sums.</summary>
    private static bool IsFill(ImageInstance image) => (image.Flags & ImageInstance.NoTile) != 0;

    /// <summary>Returns whether a record covers a square of the target: its corners are the origin and the range's end along both vectors.</summary>
    private static bool Covers(ImageInstance image, float left, float top, float side)
    {
        var end = image.Origin + (image.Range.Z * image.AlongU) + (image.Range.W * image.AlongV);
        var (low, high) = (Vector2.Min(image.Origin, end), Vector2.Max(image.Origin, end));
        return Vector2.Distance(low, new Vector2(left, top)) < 1e-2 && Vector2.Distance(high, new Vector2(left + side, top + side)) < 1e-2;
    }

    /// <summary>Returns a cell's lower-left corner in data units, from its snapshot's box and origins.</summary>
    private static (double X, double Y) Corner(IndexedPointPlan part, ulong code, int level)
    {
        var snapshot = part.SpatialIndex!.Acquire();
        try
        {
            var (x, y, _, _) = snapshot.CellBox(code, level);
            return (x + snapshot.XRange.Origin, y + snapshot.YRange.Origin);
        }
        finally
        {
            snapshot.Release();
        }
    }

    private static long PointsOf(IndexedPointPlan part)
    {
        var snapshot = part.SpatialIndex!.Acquire();
        try
        {
            return snapshot.PointCount;
        }
        finally
        {
            snapshot.Release();
        }
    }

    /// <summary>Returns the lattice's three parts, told apart by their points.</summary>
    private static (IndexedPointPlan Dense, IndexedPointPlan Sparse, IndexedPointPlan Third) Parts(PlotPlan plan)
    {
        var guide = plan.Guides.PanelAt(0);
        Assert.Equal((0, 0, Width, Height), (guide.Left, guide.Top, guide.Width, guide.Height));
        var parts = ((SplitPlan)plan.Layers[0]).Parts.Cast<IndexedPointPlan>().ToArray();
        Assert.Equal(3, parts.Length);
        return (
            parts.Single(p => PointsOf(p) == DenseCount),
            parts.Single(p => PointsOf(p) == SparseCount),
            parts.Single(p => PointsOf(p) == ThirdCount)
        );
    }

    /// <summary>
    /// Returns a plan whose panel is <see cref="Width"/> × <see cref="Height"/> beside the legend of the lattice's three
    /// parts: the target is wider by the legend's width, measured on a plan of three rows of the same names.
    /// </summary>
    private static PlotPlan LatticePlan(PlotWorkerPool pool)
    {
        using var xs = Column.Wrap(new double[] { 0, 1, 2 });
        var table = DataTable.Create().Add("x", xs).Add("k", Column.Categorical(["d", "s", "t"])).Build();
        var point = new PointLayerSpec
        {
            X = table.Col<double>("x"),
            Y = table.Col<double>("x"),
            ColorBy = table.Cat("k").ToColumnRef(),
        };
        using var probe = TestPlans.Create(pool, Width, Height);
        _ = probe.Render(GeomTesting.Spec(table, point) with { ScaleColor = Scale.Ordinal() });
        return TestPlans.Create(pool, Width + Width - probe.Guides.PanelAt(0).Width, Height);
    }

    /// <summary>Returns a spec of the lattice drawn at some pixels a unit on both axes, around a point.</summary>
    private static PlotSpec View(LatticeData data, PointLayerSpec point, double perUnit, double centerX, double centerY)
    {
        var (halfX, halfY) = (Width / perUnit / 2, Height / perUnit / 2);
        return GeomTesting.Spec(data.Table, point) with
        {
            ScaleX = Scale.Linear().WithDomain(centerX - halfX, centerX + halfX),
            ScaleY = Scale.Linear().WithDomain(centerY - halfY, centerY + halfY),
            ScaleColor = Scale.Ordinal(),
        };
    }

    /// <summary>
    /// Makes the lattice, 16 points a square unit in each part: part "d", 1,024 × 1,024 points at ((i + 0.5) / 4,
    /// (j + 0.5) / 4) and two at (0, 0) and (256, 256); part "s", 256 × 256 points at (128 + (i + 0.5) / 4,
    /// 64 + (j + 0.5) / 4) and two at (128, 64) and (192, 128); part "t", 384 × 384 points at (112 + (i + 0.5) / 4,
    /// 112 + (j + 0.5) / 4) and two at (112, 112) and (208, 208). Without a split, part "d" alone and 16 points more at
    /// (120.25, 120.25), in a table without categories. <paramref name="names"/> sets the order the parts are numbered in.
    /// </summary>
    private static LatticeData Lattice(bool split = true, string[]? names = null)
    {
        const int More = 16;
        var length = split ? DenseCount + SparseCount + ThirdCount : DenseCount + More;
        var x = new double[length];
        var y = new double[length];
        var k = new string?[length];
        var n = 0;
        void Part(int side, double left, double bottom, string name)
        {
            for (var j = 0; j < side; j++)
            {
                for (var i = 0; i < side; i++)
                {
                    (x[n], y[n], k[n]) = (left + ((i + 0.5) / 4), bottom + ((j + 0.5) / 4), name);
                    n++;
                }
            }

            (x[n], y[n], k[n]) = (left, bottom, name);
            (x[n + 1], y[n + 1], k[n + 1]) = (left + (side / 4.0), bottom + (side / 4.0), name);
            n += 2;
        }

        Part(1024, 0, 0, "d");
        if (split)
        {
            Part(256, 128, 64, "s");
            Part(384, 112, 112, "t");
        }
        else
        {
            x.AsSpan(n, More).Fill(120.25);
            y.AsSpan(n, More).Fill(120.25);
            n += More;
        }

        Assert.Equal(length, n);

        // The quadrants of the dense part: two hold 262,145 points, past the density split, and two 262,144, at it.
        Assert.Equal(DensityTiles.BinCount * 4L, (long)SpatialIndexTuning.Default.DensitySplit);
        Assert.Equal(262_145, Enumerable.Range(0, DenseCount).Count(i => x[i] < 128 && y[i] < 128));
        Assert.Equal(262_144, Enumerable.Range(0, DenseCount).Count(i => x[i] >= 128 && y[i] < 128));
        return new LatticeData(x, y, split ? k : null, names);
    }

    /// <summary>
    /// Makes the data of <see cref="Top_AtTheViewsEdge_IsTheLargestOfTheBlocksInView"/>, along u and y: 1,024 × 1,024 points
    /// at ((i + 0.5) / 4, (j + 0.5) / 4) but the 64 rows of y ∈ [64, 80), two at (0, 0) and (256, 256), 20,000 at
    /// (40.25, 100.25), and 15,000 at (127.75, 4.25). x is u, or 10^(u / 64) for a log scale, whose space is then u / 64.
    /// </summary>
    private static LatticeData Blocks(bool log)
    {
        var (u, y) = (new List<double>(), new List<double>());
        for (var j = 0; j < 1024; j++)
        {
            for (var i = 0; i < 1024 && (j < 256 || j >= 320); i++)
            {
                u.Add((i + 0.5) / 4);
                y.Add((j + 0.5) / 4);
            }
        }

        u.AddRange([0, 256, .. Enumerable.Repeat(40.25, 20_000), .. Enumerable.Repeat(127.75, 15_000)]);
        y.AddRange([0, 256, .. Enumerable.Repeat(100.25, 20_000), .. Enumerable.Repeat(4.25, 15_000)]);

        // The quadrants [0, 128)² and [128, 256]² pass the density split; the other two do not, and the band holds none.
        var split = (long)SpatialIndexTuning.Default.DensitySplit;
        int In(double x0, double x1, double y0, double y1) =>
            Enumerable.Range(0, u.Count).Count(k => u[k] >= x0 && u[k] < x1 && y[k] >= y0 && y[k] < y1);
        Assert.True(In(0, 128, 0, 128) > split && In(128, 257, 128, 257) > split);
        Assert.True(In(128, 257, 0, 128) <= split && In(0, 128, 128, 257) <= split);
        Assert.Equal(0, In(0, 257, 64, 80));
        var x = log ? u.Select(v => Math.Pow(10, v / 64)).ToArray() : [.. u];
        return new LatticeData(x, [.. y], k: null);
    }

    /// <summary>The lattice's columns and table.</summary>
    private sealed class LatticeData : IDisposable
    {
        private readonly Column<double> _x;
        private readonly Column<double> _y;
        private readonly bool _split;

        public LatticeData(double[] x, double[] y, string?[]? k, string[]? names = null)
        {
            (_x, _y, _split) = (Column.Wrap(x), Column.Wrap(y), k is not null);
            var table = DataTable.Create().Add("x", _x).Add("y", _y);
            Table = (k is null ? table : table.Add("k", names is null ? Column.Categorical(k) : Column.Categorical(k, names))).Build();
        }

        public DataTable Table { get; }

        /// <summary>Returns the lattice's point layer: split by part when it has categories, drawn as a density.</summary>
        public PointLayerSpec Point(DensityNorm norm, double opacity) =>
            new()
            {
                X = Table.Col<double>("x"),
                Y = Table.Col<double>("y"),
                ColorBy = _split ? Table.Cat("k").ToColumnRef() : null,
                Draw = PointDraw.Density,
                DensityNorm = norm,
                Opacity = opacity,
            };

        public void Dispose()
        {
            _x.Dispose();
            _y.Dispose();
        }
    }
}
