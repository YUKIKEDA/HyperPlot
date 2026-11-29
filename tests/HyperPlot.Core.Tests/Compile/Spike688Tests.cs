using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>Scratch scenes of Issue #688: does a waiting headless Render end on unmutated rules. Not for merge.</summary>
[Collection(nameof(Spike688Tests))]
[CollectionDefinition(nameof(Spike688Tests), DisableParallelization = true)]
public sealed class Spike688Tests : IDisposable
{
    private const long Page = (long)PointPages.PagePoints * PointPages.PointBytes;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    private readonly PlotWorkerPool _pool = new(3);
    private readonly List<IDisposable> _columns = [];
    private DataTable? _table;

    public void Dispose()
    {
        _pool.Dispose();
        foreach (var column in _columns)
        {
            column.Dispose();
        }
    }

    /// <summary>S1: two Auto layers at the budget's edge with a raster's tiles and the densities' own tiles counted.</summary>
    [Fact]
    public void S1_BudgetEdge_WithTiles()
    {
        var budget = (22 * Page) + ResidencyCache.FaceBytes;
        var table = Table(12, 9);
        using var pixels = Column.Wrap(new float[1024 * 1024]);
        var image = (ImageLayerSpec)Plot.Create(table).Image(Raster.Of(pixels, 1024), i => i.Extent(0, 100, 0, 100)).Build().Layers[0];
        var backend = new NullBackend { Images = new ResidencyCache(budget) };
        using var renderer = new HeadlessRenderer(backend, 640, 360, _pool);
        for (var render = 0; render < 5; render++)
        {
            var (frames, recordings) = Timed(backend, renderer, () => renderer.Render(Spec(table, image, Auto(0), Auto(1))));
            Log(
                $"S1 render {render}: frames {frames}, recordings {recordings}, A {Layer(renderer, 1).DrewDensity}, B {Layer(renderer, 2).DrewDensity}, tiles {backend.Images.TileBytesLastFrame / ResidencyCache.FaceBytes} faces, sum {renderer.Plan!.Budget.LastSum / (double)Page:F2} pages"
            );
        }
    }

    /// <summary>
    /// S2: another plan's U makes three Auto layers densities in the first two rounds; from the third each goes back, one a
    /// round, and each return asks for its page.
    /// </summary>
    [Fact]
    public void S2_OtherPlansTime_ThenReturnsOneARound()
    {
        var table = Table(1, 1, 1, 1, 22);
        var backend = new NullBackend();
        using var p = new HeadlessRenderer(backend, 640, 360, _pool);
        using var q = new HeadlessRenderer(backend, 640, 360, _pool);
        p.Render(Spec(table, Auto(0)));
        var sizeP = Diameter(12.56, Layer(p, 0).Switch.LastCount, Layer(p, 0).Switch.LastLargestBin);
        q.Render(Spec(table, Auto(1)));
        var sizeQ = Diameter(3.56, Layer(q, 0).Switch.LastCount, Layer(q, 0).Switch.LastLargestBin);
        p.Render(Spec(table, Auto(0) with { Size = sizeP }));
        Log($"S2 P: density {Layer(p, 0).DrewDensity}, time {Layer(p, 0).Switch.LastTime:F2}");

        var spec = Spec(table, Auto(1) with { Size = sizeQ }, Auto(2) with { Size = sizeQ }, Auto(3) with { Size = sizeQ }, Points(4));
        var (frames, recordings) = Timed(backend, q, () => q.Render(spec));
        Log(
            $"S2 Q: frames {frames}, recordings {recordings}, densities {Layer(q, 0).DrewDensity} {Layer(q, 1).DrewDensity} {Layer(q, 2).DrewDensity}, others {q.Plan!.Budget.LastOthersTime:F2}, tick {q.Plan.Budget.LastTickTime:F2}"
        );
        for (var render = 0; render < 3; render++)
        {
            (frames, recordings) = Timed(backend, q, () => q.Render(spec));
            Log($"S2 Q again: frames {frames}, recordings {recordings}, densities {Layer(q, 0).DrewDensity} {Layer(q, 1).DrewDensity} {Layer(q, 2).DrewDensity}");
        }
    }

    /// <summary>
    /// S3: a Points layer thinned by another plan's raw bytes in the first two rounds, with two Auto layers the budget made
    /// densities; from the third round the share and the Points step move, and one Auto layer goes back.
    /// </summary>
    [Fact]
    public void S3_PointsStep_WithAutoSwitching()
    {
        var table = Table(5, 8, 3, 2);
        var backend = new NullBackend { Images = new ResidencyCache(13 * Page) };
        using var r = new HeadlessRenderer(backend, 640, 360, _pool);
        using var q = new HeadlessRenderer(backend, 640, 360, _pool);
        r.Render(Spec(table, Auto(0)));
        Log($"S3 R: density {Layer(r, 0).DrewDensity}, needed {Layer(r, 0).Switch.Needed / (double)Page:F2} pages");
        var spec = Spec(table, Points(1), Auto(2), Auto(3));
        var (frames, recordings) = Timed(backend, q, () => q.Render(spec));
        Log(
            $"S3 Q: frames {frames}, recordings {recordings}, step {Layer(q, 0).Switch.Step}, drawn {Layer(q, 0).DrawnStep}, A {Layer(q, 1).DrewDensity}, B {Layer(q, 2).DrewDensity}, share {q.Plan!.Budget.LastShare:F3}, fraction {q.PointFraction:F3}"
        );
        for (var render = 0; render < 3; render++)
        {
            (frames, recordings) = Timed(backend, q, () => q.Render(spec));
            Log(
                $"S3 Q again: frames {frames}, recordings {recordings}, step {Layer(q, 0).Switch.Step}, A {Layer(q, 1).DrewDensity}, B {Layer(q, 2).DrewDensity}, share {q.Plan!.Budget.LastShare:F3}"
            );
        }
    }

    /// <summary>Runs a Render with a deadline: a Render that does not end fails the test instead of holding the run.</summary>
    private static void Log(string line) =>
        File.AppendAllText(@"C:\Users\yuuuu\AppData\Local\Temp\claude\34fa766b379e89b2\dea6c625-efbf-4acd-97c8-0f72ca9e1cd3\scratchpad\s688\scenes.txt", line + Environment.NewLine);

    private static (long Frames, int Recordings) Timed(NullBackend backend, HeadlessRenderer renderer, Action render)
    {
        var (frame, recordings) = (backend.Images.Frame, renderer.Plan?.Recordings ?? 0);
        var task = Task.Run(render);
        Assert.True(task.Wait(Deadline), $"The waiting Render did not end in {Deadline} (frames so far {backend.Images.Frame - frame}).");
        return (backend.Images.Frame - frame, renderer.Plan!.Recordings - recordings);
    }

    private static float Diameter(double time, long count, double largestBin)
    {
        var n = count / PredictedTime.PointsUnit;
        var term = time - PredictedTime.Fixed - (PredictedTime.PerPoints * n);
        var area = term / (PredictedTime.Overlap * n * Math.Pow(largestBin, PredictedTime.Exponent));
        return (float)Math.Sqrt(area * 4 / Math.PI);
    }

    private static IndexedPointPlan Layer(HeadlessRenderer renderer, int layer) => (IndexedPointPlan)renderer.Plan!.Panels[0].Layers[layer];

    private PointLayerSpec Auto(int layer) => Points(layer) with { Draw = PointDraw.Auto };

    private PointLayerSpec Points(int layer) =>
        new()
        {
            X = _table!.Col<double>($"x{layer}"),
            Y = _table.Col<double>($"y{layer}"),
            Size = 1,
            Draw = PointDraw.Points,
        };

    private static PlotSpec Spec(DataTable table, params LayerSpec[] layers) => GeomTesting.Spec(table, layers);

    private DataTable Table(params int[] pages)
    {
        var builder = DataTable.Create();
        var rows = pages.Max() * PointPages.PagePoints;
        for (var layer = 0; layer < pages.Length; layer++)
        {
            var random = new Random(700 + layer);
            var count = pages[layer] * PointPages.PagePoints;
            var (xs, ys) = (new double[rows], new double[rows]);
            for (var i = 0; i < rows; i++)
            {
                (xs[i], ys[i]) = i < count ? (random.NextDouble() * 100, random.NextDouble() * 100) : (double.NaN, double.NaN);
            }

            var (x, y) = (Column.Wrap(xs), Column.Wrap(ys));
            _columns.Add(x);
            _columns.Add(y);
            builder = builder.Add($"x{layer}", x).Add($"y{layer}", y);
        }

        _table = builder.Build();
        return _table;
    }
}
