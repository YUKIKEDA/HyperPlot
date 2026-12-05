using System.Diagnostics;
using System.Globalization;
using HyperPlot.DataPath;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scene of the rounds of a headless render that waits (row R3b4, Issue #694, design §9 "待つヘッドレスの `Render` の
/// 回"): a layer of the density scene's seeded uniform <see cref="float"/> points mapped from files, drawn as points (Draw is
/// Points), the whole square in view, 1,920 × 1,080, the default budget, on the hardware. A first render of a view with no
/// point builds the index and sends no page; the measured render then draws the whole view once with
/// <see cref="HeadlessRenderer.Render(PlotSpec)"/>. It prints the render's rounds, whether it ended at the cap, the share of
/// the points drawn, the pages on the GPU, the wall time, and the cores used.
/// </summary>
internal static class RoundsScene
{
    /// <summary>Runs the scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">The folder of the data files and the count.</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("rounds <dir> <count>");
            return 2;
        }

        var directory = args[0];
        var count = (long)double.Parse(args[1], CultureInfo.InvariantCulture);
        _ = Directory.CreateDirectory(directory);
        var made = Stopwatch.StartNew();
        var (xPath, yPath, written) = DensityScene.Ensure(directory, count, "uniform");
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"files: {xPath} and {yPath}, seed {DensityScene.Seed}, {(written ? $"written now in {made.Elapsed.TotalSeconds:F1} s" : "kept")}"
            )
        );
        using var x = Column.MapFile<float>(xPath);
        using var y = Column.MapFile<float>(yPath);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        PlotSpec Spec(double lo, double hi) =>
            Plot.Create(table)
                .Point(table.Col<float>("x"), table.Col<float>("y"), p => p.Draw(PointDraw.Points))
                .ScaleX(Scale.Linear().WithDomain(lo, hi))
                .ScaleY(Scale.Linear().WithDomain(lo, hi))
                .Build();

        using var backend = D3D11Backend.Create();
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        try
        {
            _ = DensityScene.Warm(backend);
            using var renderer = new HeadlessRenderer(backend, 1920, 1080, pool);

            // A view beside the square holds no point: the render waits for the index and asks for no page.
            var built = Stopwatch.StartNew();
            renderer.Render(Spec(2 * PointFiles.Side, 3 * PointFiles.Side));
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"index: {built.Elapsed.TotalSeconds:F2} s, {renderer.Rounds} rounds, pages {backend.Images.Points.PagesInUse}"
                )
            );

            var load = MachineLoad.Now();
            var clock = Stopwatch.StartNew();
            renderer.Render(Spec(0, PointFiles.Side));
            var wall = clock.Elapsed;
            var (others, own) = MachineLoad.CoresSince(load);
            var points = backend.Images.Points;
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"render: {wall.TotalMilliseconds:F1} ms, {renderer.Rounds} rounds, capped {renderer.Capped}, cap {renderer.RoundCap(Spec(0, PointFiles.Side))}, fraction {renderer.PointFraction:G4}, pages {points.PagesInUse}, bytes {points.BytesInUse}, budget {backend.Images.Budget}, own cores {own:F2}, other cores {others:F2}"
                )
            );
            return renderer.Capped ? 1 : 0;
        }
        finally
        {
            pool.Dispose();
        }
    }
}
