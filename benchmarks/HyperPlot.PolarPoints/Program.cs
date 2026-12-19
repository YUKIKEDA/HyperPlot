using System.Diagnostics;
using HyperPlot.PolarPoints;

// SPIKE (row R3e2, Issue #514): how the vertex shader maps the angle of resident polar points, headless on D3D11. Not
// product code.
//   dotnet run --project tools/ShaderGen -- polar          (after a change to Shaders/Polar.hlsl)
//   dotnet publish benchmarks/HyperPlot.PolarPoints -c Release -r win-x64 -o <dir>
//   <dir>/HyperPlot.PolarPoints.exe accuracy <out folder> [--warp]
//     Hypotheses 1 and 4: for four circles (R 540 and 4,000, with and without an inner radius, Start, and the other
//     direction) and five point sets, runs each polar variant's vertex shader through a stream output and compares each
//     center with the CPU's double map (PolarTransform.Theta and RadiusOf) and with PolarTransform.Map; counts the points
//     whose drawing (inside the radii or not) differs from Map's. Writes each variant's centers to the folder.
//   <dir>/HyperPlot.PolarPoints.exe compare-centers <folder A> <folder B>
//     Hypothesis 2: the centers of the same runs on two devices (or two runs), bit for bit.
//   <dir>/HyperPlot.PolarPoints.exe image <out folder> [--warp] [--count 100000] [--diameter 6] [--cluster]
//     Hypothesis 2: draws the points at R 540 on 1,920 × 1,080 by the CPU path (MarkerVS at PolarTransform.Map's centers)
//     and by each variant, each twice with another image between, and compares the pixels. Writes each image to the folder.
//   <dir>/HyperPlot.PolarPoints.exe compare-images <folder A> <folder B>
//   <dir>/HyperPlot.PolarPoints.exe run [--count 1e7] [--cluster] [--diameter 2] [--alpha 0.6] [--methods a,b,...]
//     [--rounds 3] [--frames 1200] [--warmup 120] [--seed 1]
//     Hypothesis 3: draws the whole view of the points on 1,920 × 1,080 a frame every 16.7 ms, each method in turn for a
//     segment of warmup + frames, the order reversed every other round, and prints each segment's GPU time of the points.
if (args.Length < 1)
{
    Console.Error.WriteLine("accuracy|compare-centers|image|compare-images|run ...");
    return 2;
}

using var process = Process.GetCurrentProcess();
process.PriorityClass = ProcessPriorityClass.High;
return args[0] switch
{
    "accuracy" => Scenes.Accuracy(args.AsSpan(1)),
    "compare-centers" => Scenes.CompareFiles(args[1], args[2], images: false),
    "image" => Scenes.Image(args.AsSpan(1)),
    "compare-images" => Scenes.CompareFiles(args[1], args[2], images: true),
    "run" => Scenes.Run(args.AsSpan(1)),
    _ => 2,
};
