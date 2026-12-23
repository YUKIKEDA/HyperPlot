using System.Diagnostics;
using HyperPlot.DataPath;

// The data-path scenes of design §9, run on a NativeAOT Release build (.cursor/rules/bench.mdc):
//   dotnet publish benchmarks/HyperPlot.DataPath -c Release -r win-x64
//   HyperPlot.DataPath generate --file D:\...\series.bin [--points 1000000000] [--seed N]
//   HyperPlot.DataPath hash --file ...
//   HyperPlot.DataPath build --file ... [--workers 8] [--cold]
//   HyperPlot.DataPath provisional --file ... [--zoom] [--cold]
//   HyperPlot.DataPath cold-frame --file ... [--reads-only]
//   HyperPlot.DataPath generate-points --file D:\...\points [--distribution uniform|clustered] [--points N] [--seed N]
//   HyperPlot.DataPath hash-points --file ...
//   HyperPlot.DataPath spatial --file ... [--distribution ...] [--workers 8] [--cold] [--rows-per-unit N] [--density-split N] [--temp D:\...]
//   HyperPlot.DataPath allocate --file - [--points N] [--temp /mnt/c/...]
//   HyperPlot.DataPath touch --file - [--points N] [--temp D:\...]
//   HyperPlot.DataPath elements --file - [--distribution rect|bar|segment|rule] [--points N] [--workers 8] [--rows-per-unit N] [--bucket-target N]
//   HyperPlot.DataPath surface --file - [--distribution smooth|noisy|spiky[-uneven]] [--workers 8]
//   HyperPlot.DataPath encodings --file - [--distribution uniform|clustered] [--points N] [--workers 8] [--temp D:\...]
//   HyperPlot.DataPath mean-pictures --file - [--distribution uniform|clustered] [--points N] --temp D:\...\pictures
//   HyperPlot.DataPath generate-places --file D:\...\places [--distribution uniform|clustered] [--points N] [--seed N]
//   HyperPlot.DataPath octree --file -|D:\...\places [--distribution uniform|clustered] [--points N] [--seed N] [--workers 8] [--builds 3] [--bucket-target N] [--temp D:\...]
//   HyperPlot.DataPath append --file - [--points 100000000] [--batch 1000] [--stored-x]
// The data files live outside the repository and are deleted after the run. The spatial scenes read <file>.x and <file>.y, and the
// octree scene <file>.z too; with "-" for the file, the element and octree scenes make the values in arrays.
var options = Options.Parse(args);
using var process = Process.GetCurrentProcess();
if (OperatingSystem.IsWindows())
{
    // Raising the priority on Linux needs a privilege the allocation scene runs without.
    process.PriorityClass = ProcessPriorityClass.High;
}

switch (options.Scene)
{
    case "generate":
        SeriesFile.Write(options.File, options.Points, options.Seed);
        Console.WriteLine($"generate points={options.Points} seed={options.Seed}");
        break;
    case "hash":
        Console.WriteLine($"hash sha256={SeriesFile.Hash(options.File)}");
        break;
    case "build":
        Scenes.Build(options);
        break;
    case "provisional":
        Scenes.Provisional(options);
        break;
    case "cold-frame":
        Scenes.ColdFrame(options with { Cold = true });
        break;
    case "generate-points":
        PointFiles.Write(options.File, options.Points, options.Seed, options.Distribution);
        Console.WriteLine($"generate-points distribution={options.Distribution} points={options.Points} seed={options.Seed}");
        break;
    case "hash-points":
        var (xHash, yHash) = PointFiles.Hash(options.File);
        Console.WriteLine($"hash-points x_sha256={xHash} y_sha256={yHash}");
        break;
    case "spatial":
        SpatialScenes.Build(options);
        break;
    case "elements":
        ElementScenes.Run(options);
        break;
    case "surface":
        SurfaceScenes.Run(options);
        break;
    case "encodings":
        EncodingScenes.Build(options);
        break;
    case "mean-pictures":
        EncodingScenes.Pictures(options);
        break;
    case "generate-places":
        OctreeScenes.Write(options);
        Console.WriteLine($"generate-places distribution={options.Distribution} points={options.Points} seed={options.Seed}");
        break;
    case "octree":
        OctreeScenes.Run(options);
        break;
    case "spatial-dispose":
        SpatialScenes.DisposeWhileWriting(options);
        break;
    case "allocate":
        SpatialScenes.Allocate(options);
        break;
    case "touch":
        SpatialScenes.Touch(options);
        break;
    case "append":
        AppendScene.Run(options);
        break;
    default:
        Console.Error.WriteLine($"Unknown scene '{options.Scene}'.");
        return 2;
}

return 0;
