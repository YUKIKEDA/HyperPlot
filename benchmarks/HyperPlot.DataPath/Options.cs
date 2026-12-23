using System.Globalization;

namespace HyperPlot.DataPath;

/// <summary>The command line of a scene.</summary>
internal sealed record Options(
    string Scene,
    string File,
    long Points,
    ulong Seed,
    int Workers,
    bool Cold,
    bool Zoom,
    bool ReadsOnly,
    string Distribution,
    int RowsPerUnit,
    long DensitySplit,
    int BucketTarget,
    string? Temp,
    int Builds,
    int Batch,
    bool StoredX
)
{
    internal static Options Parse(string[] args)
    {
        if (args.Length == 0)
        {
            throw new ArgumentException(
                "Name a scene: generate, hash, build, provisional, cold-frame, generate-points, generate-places, hash-points, spatial, elements, encodings, mean-pictures, octree, surface, allocate, or append."
            );
        }

        var options = new Options(
            args[0],
            string.Empty,
            1_000_000_000,
            SeriesFile.DefaultSeed,
            0,
            false,
            false,
            false,
            "uniform",
            0,
            0,
            0,
            null,
            3,
            1_000,
            false
        );
        for (var i = 1; i < args.Length; i++)
        {
            options = args[i] switch
            {
                "--file" => options with { File = args[++i] },
                "--points" => options with { Points = long.Parse(args[++i], CultureInfo.InvariantCulture) },
                "--seed" => options with { Seed = ulong.Parse(args[++i], CultureInfo.InvariantCulture) },
                "--workers" => options with { Workers = int.Parse(args[++i], CultureInfo.InvariantCulture) },
                "--cold" => options with { Cold = true },
                "--zoom" => options with { Zoom = true },
                "--reads-only" => options with { ReadsOnly = true },
                "--distribution" => options with { Distribution = args[++i] },
                "--rows-per-unit" => options with { RowsPerUnit = int.Parse(args[++i], CultureInfo.InvariantCulture) },
                "--density-split" => options with { DensitySplit = long.Parse(args[++i], CultureInfo.InvariantCulture) },
                "--batch" => options with { Batch = int.Parse(args[++i], CultureInfo.InvariantCulture) },
                "--stored-x" => options with { StoredX = true },
                "--bucket-target" => options with { BucketTarget = int.Parse(args[++i], CultureInfo.InvariantCulture) },
                "--builds" => options with { Builds = int.Parse(args[++i], CultureInfo.InvariantCulture) },
                "--temp" => options with { Temp = args[++i] },
                _ => throw new ArgumentException($"Unknown option '{args[i]}'."),
            };
        }

        return options.File.Length == 0 ? throw new ArgumentException("--file is required.") : options;
    }
}
