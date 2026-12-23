using System.Diagnostics;
using System.Globalization;
using HyperPlot;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;
using HyperPlot.Samples;

// End-to-end frames of 1e9-point series (design §9, row S2): a script of view ranges for zoom and pan, each frame
// extracted across the pool, mapped to pixels, recorded, and drawn headless at 1,920 × 1,080. It prints the CPU time of
// each stage, the GPU time (IGpuBackend.LastFrameTime), the managed allocations a frame, and the memory.
//   dotnet publish benchmarks/HyperPlot.E2E -c Release -r win-x64 -o <dir>
//   <dir>/HyperPlot.E2E.exe --dir <folder for the data files> [--series 1] [--files 4] [--rounds 2] [--points 1000000000]
//     [--csv <file for one row a frame>] [--min-span <points: keep only the views at least this wide, for a profile>]
//     [--hover | --hover-whole: the hover's scene of row I2b instead, 300 frames of the mouse alone, or as many drawn whole]
//     [--hover-frames <frames of the hover's scene, 300 by default>]
//   <dir>/HyperPlot.E2E.exe points <count> <diameter DIPs> <opacity> <uniform|cluster> [frames] [categories] [whole|zoom]
//     [color|shape|both|size|shapesize] [shape] [blocks|pages] [draw|record] [csv] [none|rectangle|lasso]: the scene of the raw points of rows R3a, R3f,
//     and R3b2 instead, with no data file (PointsScene).
//   <dir>/HyperPlot.E2E.exe categorical <cells|numbers|index|frame|hit> <rows> ...: the scenes of row R3e1 (Issue #800)
//     instead, with no data file (CategoricalScene).
//   <dir>/HyperPlot.E2E.exe annotations <shapes> [frames]: the scene of 1,024 marker annotations of row R3f instead, with
//     no data file (AnnotationsScene).
//   <dir>/HyperPlot.E2E.exe density <folder for the data files> <count: 1e8 or 1e9> <uniform|cluster>
//     <zoom|switch|first|categories> [frames] [auto|points|density]: the scene of the density of row R3b1 instead, over
//     x and y files of HyperPlot.DataPath's generate-points (DensityScene).
//   <dir>/HyperPlot.E2E.exe category-density <count> <categories>: the scene of the
//     composited densities of a split layer of row R3d1 instead, with no data file (CategoryDensityScene).
//   <dir>/HyperPlot.E2E.exe depth-3d <time|passes|order> ...: the scene of the lines and markers in three dimensions of row K1b
//     instead, with no data file (Depth3DScene).
//   <dir>/HyperPlot.E2E.exe space-3d <line|point> <walk|face|half> ...: the engine's frames of a spec in three dimensions of row
//     K1c instead, with no data file (Space3DScene).
//   <dir>/HyperPlot.E2E.exe wheel-after-hover <labels> <hover frames> [cycles]: the wheel frame after hover frames of PR
//     #511 instead, with no data file (WheelAfterHoverScene).
//   <dir>/HyperPlot.E2E.exe hittest <folder for the data files> <count> <uniform|cluster> [reference seconds a line]
//     [places with 16-DIP markers forced to points]: the scene of the hit test of scatter of row R3c instead, over the
//     same x and y files as the density scene (HitTestScene).
//   <dir>/HyperPlot.E2E.exe hittest-lines <folder for the data files> <count> <lines> [reference seconds a line]: the scene
//     of the hit test over vertical lines of Issue #569 instead, over x and y files it writes (HitTestScene.RunLines).
//   <dir>/HyperPlot.E2E.exe selection <count> <points|density> [frames] [rounds]: the scene of the selection of scatter
//     of row R3c instead, with no data file (SelectionScene).
//   <dir>/HyperPlot.E2E.exe reads <fill|m4|cells> <folder for the data files> <count> <uniform|cluster>, or reads cap
//     <folder> <count> <capped|free>: the scenes of the workers' reads of the pages, the table of cells, and the limit of
//     cells of row R3b2 (Issue #603) instead, over the density scene's files or clusters with halos (ReadScene).
//   <dir>/HyperPlot.E2E.exe views <points|auto> [marked] [figure] <uniform|cluster:sigma|tiny> [<uniform|cluster:sigma|tiny>]:
//     the scene of two engines on one GPU, or a figure of two plots, of row R3b2 (Issue #680) instead, with no data file;
//     "marked" passes each tick's mark (Issue #758) (ViewsScene).
//   <dir>/HyperPlot.E2E.exe lead <engine|shared> <ticks> <uniform[@count]|cluster:sigma[@count]> [<layer>]: the scene of the
//     GPU's lead of row R3b2 (Issue #677, #686) instead, with no data file (LeadScene).
//   <dir>/HyperPlot.E2E.exe rounds <folder for the data files> <count>: the scene of the rounds of a headless render that
//     waits of row R3b4 (Issue #694) instead, over the density scene's uniform files (RoundsScene).
//   <dir>/HyperPlot.E2E.exe tick upload <folder for the data files> <count> <pan a tick>, or tick zoom <folder> <count>
//     <uniform|cluster>: the scenes of two engines that pass the tick's mark of row R3b4's closing measurements (Issue
//     #758) instead, over the density scene's files (TickScene).
//   <dir>/HyperPlot.E2E.exe estimate <folder for the data files> <count> <one|two> <frame file> [clamp|free]: the zoom of
//     row R3b4's "tick zoom" with one or two engines, then views held at low and risen clocks, one row a frame, of spike
//     Issue #761 instead, over the density scene's uniform files, both axes clamped with "clamp" (Issue #712)
//     (EstimateScene).
//   <dir>/HyperPlot.E2E.exe pile <folder for the data files> <count> <frame file> <forward|reverse> [rect] [clamp=x|y|both]
//     [shape=<marker>] [views=<names>] [diameters=<list>]: the piles that clamped axes put at a view's edges and corners,
//     over diameters of 1 to 12 DIP, one row a frame, of Issue #712's spike and of its implementation's measurement instead
//     (PileScene).
//   <dir>/HyperPlot.E2E.exe polar drift <count> <turns> <540|4000> <warp|hardware>, or polar frames <count> <diameter>
//     <uniform|cluster> <auto|points> [frames] [turns] [whole|zoom]: the scenes of the polar point layers on the index path
//     of row R3e2 instead, with no data file (PolarScene).
//   <dir>/HyperPlot.E2E.exe segment-colors <rule|errorbar|segment|polar-circle|polar-radial|polar-errorbar|polar-mixed|
//     polar-segment> <number|one> [count] [frames]: the lines colored one by one of row R3e4 instead, with no data file
//     (SegmentColorsScene).
//   <dir>/HyperPlot.E2E.exe elements <rect|segment|bar|rule|errorbar> <count> [frames] [auto|elements|density|steps] [rounds|stroke]: the
//     layer of many elements colored by a number of row R3e3 instead, with no data file (ElementsScene).
//   <dir>/HyperPlot.E2E.exe rect-fill <rect|bar|row|errorbar> <number|one> <opaque|half> <count> <percent each> [seconds|step]:
//     the large elements of row R3e5 instead, with no data file (RectFillScene).
//   <dir>/HyperPlot.E2E.exe encoded-points <count> <plain|color|size|both|missing> <auto|points> [csv]: the layer colored and sized by
//     numbers on the index path of row R3d2 instead, with no data file (EncodedPointsScene).
//   <dir>/HyperPlot.E2E.exe groups <series> <rows a series> <runs|mixed|one|color> [frames]: the grouped lines of row R3g
//     instead, with no data file (GroupScene).
//   <dir>/HyperPlot.E2E.exe append <uniform|stored|points> [seconds] [rows an append] [full|width|rows]: requirement P-7's scene of
//     16 lines of a table that grows by 625,000 rows a second, the full view following (row C4a) or the latest 10 s of x or
//     as many rows (row C4b), or of one growing point layer instead, with no data file (AppendScene).
// The data files (4 GB each at 1e9 points) are made from a seed when missing and kept; delete them after.
if (args.Length > 0 && args[0] == "points")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.PointsScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "categorical")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.CategoricalScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "append")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.AppendScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "annotations")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.AnnotationsScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "reads")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.ReadScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "views")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.ViewsScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "polar")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.PolarScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "lead")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.LeadScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "tick")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.TickScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "estimate")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.EstimateScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "pile")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.PileScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "rounds")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.RoundsScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "budget")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.BudgetScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "share")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.ShareScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "density")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.DensityScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "category-density")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.CategoryDensityScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "wheel-after-hover")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.WheelAfterHoverScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "hittest")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.HitTestScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "hittest-lines")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.HitTestScene.RunLines(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "segment-colors")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.SegmentColorsScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "encoded-points")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.EncodedPointsScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "elements")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.ElementsScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "rect-fill")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.RectFillScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "depth-3d")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.Depth3DScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "space-3d")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.Space3DScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "groups")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.GroupScene.Run(args.AsSpan(1));
}

if (args.Length > 0 && args[0] == "selection")
{
    using var own = Process.GetCurrentProcess();
    own.PriorityClass = ProcessPriorityClass.High;
    return HyperPlot.E2E.SelectionScene.Run(args.AsSpan(1));
}

string? directory = null;
string? csv = null;
var minSpan = 0.0;
long points = 1_000_000_000;
var seriesCount = 1;
var fileCount = 4;
var rounds = 2;
bool? hover = null;
var hoverFrames = 300;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--dir":
            directory = args[++i];
            break;
        case "--points":
            points = long.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--series":
            seriesCount = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--files":
            fileCount = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--min-span":
            minSpan = double.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--csv":
            csv = args[++i];
            break;
        case "--rounds":
            rounds = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--hover":
            hover = false;
            break;
        case "--hover-whole":
            hover = true;
            break;
        case "--hover-frames":
            hoverFrames = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        default:
            Console.Error.WriteLine($"Unknown option {args[i]}.");
            return 2;
    }
}

if (directory is null)
{
    Console.Error.WriteLine("Name the folder for the data files with --dir (each file holds 4 bytes a point).");
    return 2;
}

using var process = Process.GetCurrentProcess();
process.PriorityClass = ProcessPriorityClass.High;
Directory.CreateDirectory(directory);
if (hover is { } whole)
{
    return HyperPlot.E2E.HoverScene.Run(directory, points, seriesCount, fileCount, whole, csv, hoverFrames);
}

// Series beyond the number of files map the same files again, each with a pyramid of its own.
var files = Math.Min(fileCount, seriesCount);
var pool = PlotWorkerPool.Shared;
var columns = new Column<float>[seriesCount];
var pyramids = new MinMaxPyramid<float>[seriesCount];
for (var s = 0; s < seriesCount; s++)
{
    _ = WalkFile.Ensure(directory, s % files, points, out var path);
    columns[s] = Column.MapFile<float>(path);
    pyramids[s] = pool.BuildPyramid(columns[s]);
}

foreach (var pyramid in pyramids)
{
    pyramid.Completion.Wait();
}

var area = new PlotArea(left: 40, top: 30, width: 1840, height: 1020);
var x = Column.Uniform(0, 1, points);
var batch = new M4Batch();
var outputs = new M4Point[seriesCount][];
for (var s = 0; s < seriesCount; s++)
{
    outputs[s] = new M4Point[M4.MaxPointCount(area.Width)];
    _ = batch.Add(x, pyramids[s], outputs[s]);
}

using var backend = D3D11Backend.Create();
using var target = backend.CreateRenderTarget(new RenderTargetDescription(1920, 1080));
var list = new RenderList();
var boundaries = new double[area.Width + 1];
var ranges = new MinMax<float>[seriesCount];
var views = Array.FindAll(Script(points), v => v.To - v.From >= minSpan);
var frames = views.Length * rounds;
var extract = new double[frames];
var range = new double[frames];
var record = new double[frames];
var draw = new double[frames];
var total = new double[frames];
var allocated = new long[frames];
var gpu = new List<double>(frames);
long lastTimed = -1;
Color[] colors = [new(31, 119, 180, 255), new(255, 127, 14, 255), new(44, 160, 44, 255), new(214, 39, 40, 255)];

// The wall clock of the frames, to match the GPU clock log of nvidia-smi to them.
var framesFrom = DateTime.Now;
for (var f = 0; f < frames; f++)
{
    var (from, to) = views[f % views.Length];
    var bytes = GC.GetAllocatedBytesForCurrentThread();
    var start = Stopwatch.GetTimestamp();

    for (var k = 0; k <= area.Width; k++)
    {
        boundaries[k] = from + ((to - from) * k / area.Width);
    }

    pool.Extract(batch, default, boundaries);
    var t1 = Stopwatch.GetTimestamp();

    // Each series over its own Y range of the visible elements, as BillionSeries draws it (design §3.3).
    var first = (long)Math.Ceiling(from);
    var last = (long)Math.Floor(to);
    for (var s = 0; s < seriesCount; s++)
    {
        ranges[s] = pyramids[s].GetMinMax(first, last - first + 1);
    }

    var t2 = Stopwatch.GetTimestamp();
    list.Clear();
    area.DrawGrid(list, step: 60);
    for (var s = 0; s < seriesCount; s++)
    {
        var drawn = outputs[s].AsSpan(0, batch.GetResult(s).Count);
        area.DrawSeries(list, drawn, from, to, ranges[s].Min, ranges[s].Max, new LineStyle(colors[s % colors.Length], 1.5f));
    }

    var t3 = Stopwatch.GetTimestamp();
    using (var frame = backend.BeginFrame())
    {
        target.Clear(new Color(255, 255, 255, 255));
        backend.Draw(target, list);
    }

    var t4 = Stopwatch.GetTimestamp();
    extract[f] = Stopwatch.GetElapsedTime(start, t1).TotalMilliseconds;
    range[f] = Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;
    record[f] = Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds;
    draw[f] = Stopwatch.GetElapsedTime(t3, t4).TotalMilliseconds;
    total[f] = Stopwatch.GetElapsedTime(start, t4).TotalMilliseconds;
    allocated[f] = GC.GetAllocatedBytesForCurrentThread() - bytes;

    // One GPU time a frame at most; a time arrives some frames after its frame (design §5.2).
    if (backend.LastFrameTime is { } time && time.Frame > lastTimed)
    {
        lastTimed = time.Frame;
        gpu.Add(time.Duration.TotalMilliseconds);
    }
}

var framesTo = DateTime.Now;
if (csv is not null)
{
    using var writer = new StreamWriter(csv);
    writer.WriteLine("frame,span,extract_ms,range_ms,record_ms,draw_ms,total_ms,allocated");
    for (var f = 0; f < frames; f++)
    {
        var (from, to) = views[f % views.Length];
        writer.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{f},{to - from:R},{extract[f]:F4},{range[f]:F4},{record[f]:F4},{draw[f]:F4},{total[f]:F4},{allocated[f]}"
            )
        );
    }
}

const int Warmup = 30;
var measured = frames - Warmup;
Console.WriteLine(
    string.Create(
        CultureInfo.InvariantCulture,
        $"series={seriesCount} points={points} frames={measured} (after {Warmup}) views={views.Length} rounds={rounds}"
    )
);
Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"frames ran {framesFrom:HH:mm:ss.fff} to {framesTo:HH:mm:ss.fff}"));
Print("extract", extract);
Print("range", range);
Print("record", record);
Print("draw", draw);
Print("cpu_total", total);
var gpuMeasured = gpu.Skip(Math.Min(Warmup, gpu.Count / 2)).ToArray();
Console.WriteLine(
    string.Create(
        CultureInfo.InvariantCulture,
        $"gpu_total: frames={gpuMeasured.Length} p50={Percentile(gpuMeasured, 0.5):F3} p95={Percentile(gpuMeasured, 0.95):F3} max={gpuMeasured.Max():F3} ms"
    )
);
Console.WriteLine(
    string.Create(CultureInfo.InvariantCulture, $"allocated after warm-up: {allocated.Skip(Warmup).Sum()} bytes over {measured} frames")
);
for (var f = Warmup; f < frames; f++)
{
    if (allocated[f] != 0)
    {
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  frame {f}: {allocated[f]} bytes"));
    }
}

process.Refresh();
Console.WriteLine(
    string.Create(
        CultureInfo.InvariantCulture,
        $"memory: working set {process.WorkingSet64 / 1048576.0:F0} MB, private {process.PrivateMemorySize64 / 1048576.0:F0} MB"
    )
);

foreach (var pyramid in pyramids)
{
    pyramid.Dispose();
}

foreach (var column in columns)
{
    column.Dispose();
}

return 0;

void Print(string name, double[] values)
{
    var kept = values.Skip(Warmup).ToArray();
    Console.WriteLine(
        string.Create(CultureInfo.InvariantCulture, $"{name}: p50={Percentile(kept, 0.5):F3} p95={Percentile(kept, 0.95):F3} max={kept.Max():F3} ms")
    );
}

static double Percentile(double[] values, double share)
{
    var sorted = values.Order().ToArray();
    return sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * share))];
}

// Zoom from the whole series into its middle, 2^(1/8) a frame, to a millionth (1,000 points at 1e9); pan at each power
// of 2 by a tenth of the span, 10 frames right; then zoom back out the same way (design §9).
static (double From, double To)[] Script(long points)
{
    var views = new List<(double, double)>();
    var whole = points - 1.0;
    var center = whole / 2;
    const int Steps = 160;
    for (var step = 0; step <= Steps; step++)
    {
        var span = whole / Math.Pow(2, step / 8.0);
        views.Add((center - (span / 2), center + (span / 2)));
        if (step % 8 == 0)
        {
            for (var pan = 1; pan <= 10; pan++)
            {
                var shift = span * pan / 10 / 2;
                var from = Math.Min(Math.Max(0, center - (span / 2) + shift), whole - span);
                views.Add((from, from + span));
            }
        }
    }

    for (var step = Steps - 1; step >= 0; step--)
    {
        var span = whole / Math.Pow(2, step / 8.0);
        views.Add((center - (span / 2), center + (span / 2)));
    }

    return [.. views];
}
