namespace HyperPlot.Tests;

/// <summary>The point of an octree at a pixel (design §13.3 "レイのヒットテストの探し方", K-7, row K2).</summary>
[Collection("Large data")]
public sealed class OctreeSearchTests
{
    /// <summary>Gets the scenes, each with nodes too small for cells inside and with larger ones.</summary>
    public static TheoryData<string, bool> ScenesAndCells
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var name in OctreeScene.Names)
            {
                data.Add(name.Data, false);
                data.Add(name.Data, true);
            }

            return data;
        }
    }

    /// <summary>The answer is that of a search over all rows: within half a pixel of the least distance, the least row.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 4,000 seeded points of each kind in nodes of at most 64, or 20,000 in nodes of up to 4,096, which have cells
    ///   inside, and a scene.
    ///
    /// Steps:
    /// - For 150 pixels (of the 20,000 points, 45) at and around points that show, 50 (15) over the panel, and reaches of 4 and 60 pixels, ask the
    ///   octree.
    /// - Project every row from its values, and take the least distance and then the least row within half a pixel of it.
    ///
    /// Expected:
    /// - The same row and distance, or no answer in both. Both happen.
    /// - The distance is right to 1e-5 pixels, and to 0.001 in a search that took the many points of a cell of the deepest
    ///   level to be at one place.
    /// </remarks>
    [Theory]
    [MemberData(nameof(ScenesAndCells))]
    public void Find_AnyPixel_IsTheAnswerOfAllRows(string name, bool withCells)
    {
        var tuning = withCells ? OctreeBuilt.Small with { LeafCapacity = 2_000, ThinningBits = 4, BucketTarget = 16_000 } : OctreeBuilt.Small;
        var (answers, none) = (0, 0);
        foreach (var kind in (string[])["uniform", "clusters", "duplicates", "holes", "plane"])
        {
            var data = OctreeData.Make(kind, withCells ? 20_000 : 4_000, seed: 51);
            using var built = OctreeBuilt.Of(data, tuning);
            var scene = OctreeScene.Of(data, name);
            var shown = Enumerable
                .Range(0, data.Count)
                .Select(row => (Row: row, Pixel: scene.PixelOf(row)))
                .Where(point => point.Pixel is not null)
                .Select(point => (point.Row, point.Pixel!.Value.X, point.Pixel.Value.Y))
                .ToArray();
            var search = new OctreeSearch();
            foreach (var (x, y) in Pixels(scene, shown, seed: 52)[(withCells ? 105 : 0)..(withCells ? 165 : 200)])
            {
                foreach (var reach in (double[])[4, 60])
                {
                    var hit = search.Find(built.Snapshot, scene.View, x, y, reach);
                    var (row, least) = Nearest(shown, x, y, reach);
                    Assert.Equal(row, hit?.Row);
                    Assert.Equal(least, hit?.LeastDistance ?? 0, search.OnePlaceCount > 0 ? 1e-3 : 1e-5);
                    answers += hit is null ? 0 : 1;
                    none += hit is null ? 1 : 0;
                }
            }
        }

        Assert.True(answers > 0 && none > 0);
    }

    /// <summary>Of points that all lie at one pixel, the one with the least row answers, however many there are.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 100,000 points at one position, and one with a higher row at each end of the range; the constants of the library.
    /// - Then 100,000 seeded points of a cluster 2^-20 wide, which one pixel holds.
    ///
    /// Steps:
    /// - Ask at the pixel of the position, and a third of a pixel beside it.
    ///
    /// Expected:
    /// - Row 0. The search tests fewer than 5,000 points one by one: it takes the points of a cell to be at one place.
    /// - The distance is that of the nearest of all rows to 0.001 pixels, the width of such a cell.
    /// </remarks>
    [Theory]
    [InlineData(0)]
    [InlineData(1.0 / (1 << 20))]
    public void Find_ManyPointsAtOnePixel_AnswersTheLeastRow(double width)
    {
        const int Count = 100_002;
        var random = new Random(53);
        double[] Values(double place) => [.. Enumerable.Range(0, Count - 2).Select(_ => place + (random.NextDouble() * width)), 0, 1];
        Column[] columns = [Column.Wrap(Values(0.3)), Column.Wrap(Values(0.4)), Column.Wrap(Values(0.6))];
        using var built = OctreeBuilt.Over(columns, OctreeTuning.Default);
        var scene = OctreeScene.Of(OctreeData.Make("uniform", 2, seed: 53), "perspective");
        var (x, y) = scene.Project(0.3, 0.4, 0.6);
        var shown = new (int Row, double X, double Y)[Count];
        for (var row = 0; row < Count; row++)
        {
            var (atX, atY) = scene.Project(
                ((Column<double>)columns[0]).GetValue(row),
                ((Column<double>)columns[1]).GetValue(row),
                ((Column<double>)columns[2]).GetValue(row)
            );
            shown[row] = (row, atX, atY);
        }

        var search = new OctreeSearch();
        foreach (var beside in (double[])[0, 0.33])
        {
            var hit = search.Find(built.Snapshot, scene.View, x + beside, y, 4)!.Value;
            Assert.Equal(0, hit.Row);
            Assert.Equal(Nearest(shown, x + beside, y, 4).Least, hit.LeastDistance, 1e-3);
            Assert.True(search.OnePlaceCount > 0);
            Assert.InRange(search.TestedCounts.Nearest + search.TestedCounts.LeastRow, 1, 5_000);
        }
    }

    /// <summary>A search reads few of the points: those along the ray.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 500,000 seeded points over the range, and the constants of the library.
    ///
    /// Steps:
    /// - Ask at 50 pixels of points.
    ///
    /// Expected:
    /// - Each answer is that of all rows, and each search tests less than a twenty-fifth of the points.
    /// </remarks>
    [Fact]
    public void Find_ManyPoints_TestsFewOfThem()
    {
        var data = OctreeData.Make("uniform", 500_000, seed: 54);
        using var built = OctreeBuilt.Of(data, OctreeTuning.Default);
        var scene = OctreeScene.Of(data, "perspective");
        var shown = Enumerable.Range(0, data.Count).Select(row => (row, scene.PixelOf(row)!.Value.X, scene.PixelOf(row)!.Value.Y)).ToArray();
        var search = new OctreeSearch();
        for (var i = 0; i < 50; i++)
        {
            var (_, x, y) = shown[i * 9_999];
            var hit = search.Find(built.Snapshot, scene.View, x + 0.2, y - 0.1, 4);
            Assert.Equal(Nearest(shown, x + 0.2, y - 0.1, 4).Row, hit?.Row);
            Assert.InRange(search.TestedCounts.Nearest + search.TestedCounts.LeastRow, 1, data.Count / 25);
        }
    }

    /// <summary>A point answers at the reach itself and on the faces of the box and the edges of the panel, and nothing answers where nothing is shown.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Two points at the ends of the range, seen along y with parallel rays, so that the pixels are exact enough.
    ///
    /// Steps:
    /// - Ask at the pixel of the first point; with a reach a little below and a little above the distance to it; with a
    ///   shown range that ends at the point, and with one that ends before it.
    /// - Ask an octree of no point, with a reach that is NaN, and with a panel without a pixel.
    ///
    /// Expected:
    /// - The point answers in the first, the third, and the fourth case only.
    /// </remarks>
    [Fact]
    public void Find_AtTheLimits_IncludesThem()
    {
        var data = OctreeData.Make("uniform", 2, seed: 55);
        using var built = OctreeBuilt.Of(data);
        using var empty = OctreeBuilt.Of(OctreeData.Make("uniform", 0, seed: 55));
        var view = OctreeScene.Of(data, "orthographic").View;
        var scene = OctreeScene.Of(data, "orthographic");
        var (x, y) = scene.Project(1, 1, 1);
        var search = new OctreeSearch();
        Assert.Equal(1, search.Find(built.Snapshot, view, x, y, 0.001)?.Row);
        Assert.Null(search.Find(built.Snapshot, view, x + 3, y + 4, 4.999));
        Assert.Equal(1, search.Find(built.Snapshot, view, x + 3, y + 4, 5.001)?.Row);
        Assert.Equal(1, search.Find(built.Snapshot, view with { X = new ScaleRange(1, 0, 5) }, x, y, 1)?.Row);
        Assert.Null(search.Find(built.Snapshot, view with { X = new ScaleRange(0, 0, 0.9999) }, x, y, 1));
        Assert.Equal(
            0,
            search.Find(built.Snapshot, view with { X = new ScaleRange(-1, 0, 1) }, scene.Project(0, 0, 0).X, scene.Project(0, 0, 0).Y, 1)?.Row
        );
        Assert.Null(search.Find(empty.Snapshot, view, x, y, 100));
        Assert.Null(search.Find(built.Snapshot, view, x, y, double.NaN));
        Assert.Null(search.Find(built.Snapshot, view with { Transform = default }, x, y, 100));
    }

    /// <summary>A search that was made once allocates nothing when it is made again.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 4,000 seeded points, and one search at each of 200 pixels.
    ///
    /// Steps:
    /// - Search at each pixel again.
    ///
    /// Expected:
    /// - The thread allocates 0 bytes.
    /// </remarks>
    [Fact]
    public void Find_AgainAtAPixel_AllocatesNothing()
    {
        var data = OctreeData.Make("clusters", 4_000, seed: 56);
        using var built = OctreeBuilt.Of(data);
        var scene = OctreeScene.Of(data, "perspective");
        var pixels = Pixels(
            scene,
            [
                .. Enumerable
                    .Range(0, data.Count)
                    .Where(r => scene.PixelOf(r) != null)
                    .Select(r => (r, scene.PixelOf(r)!.Value.X, scene.PixelOf(r)!.Value.Y)),
            ],
            seed: 57
        );
        var search = new OctreeSearch();
        Search();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Search();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Search()
        {
            foreach (var (x, y) in pixels)
            {
                search.Find(built.Snapshot, scene.View, x, y, 60);
            }
        }
    }

    // 150 pixels up to 6 pixels from a point that shows, and 50 anywhere in the panel.
    private static (double X, double Y)[] Pixels(OctreeScene scene, (int Row, double X, double Y)[] shown, int seed)
    {
        var random = new Random(seed);
        var t = scene.View.Transform;
        var pixels = new (double X, double Y)[200];
        for (var i = 0; i < pixels.Length; i++)
        {
            var (_, x, y) = shown[random.Next(shown.Length)];
            pixels[i] =
                i < 150
                    ? (x + (random.NextDouble() * 12) - 6, y + (random.NextDouble() * 12) - 6)
                    : (t.Left + (random.NextDouble() * t.Width), t.Top + (random.NextDouble() * t.Height));
        }

        return pixels;
    }

    private static (long? Row, double Least) Nearest((int Row, double X, double Y)[] shown, double x, double y, double reach)
    {
        var least = double.PositiveInfinity;
        foreach (var point in shown)
        {
            least = Math.Min(least, double.Hypot(point.X - x, point.Y - y));
        }

        if (least > reach)
        {
            return (null, 0);
        }

        // The rows ascend, so the first one is the least.
        return (shown.First(point => double.Hypot(point.X - x, point.Y - y) <= Math.Min(least + 0.5, reach)).Row, least);
    }
}
