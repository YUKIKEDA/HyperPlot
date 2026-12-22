using System.Numerics;
using BenchmarkDotNet.Attributes;

namespace HyperPlot.Benchmarks;

/// <summary>
/// Clipping a layer's rows to the axis box (design §13.2 "箱の外の切り取り", row K1a): 131,072 rows, the most a layer of the
/// small path has.
/// </summary>
[MemoryDiagnoser]
public class BoxClipBenchmarks
{
    private const int Rows = 131_072;

    private readonly Vector3[] _points = new Vector3[Rows * BoxClip3D.VerticesPerRow];
    private readonly int[] _rows = new int[Rows * BoxClip3D.VerticesPerRow];
    private readonly double[][] _columns = [new double[Rows], new double[Rows], new double[Rows]];
    private BoxClip3D _clip;

    /// <summary>What the rows are and how the box lies on them.</summary>
    public enum Data
    {
        /// <summary>A random walk, all of it in the box.</summary>
        WalkInside,

        /// <summary>The random walk, the box at the middle half of each axis's range.</summary>
        WalkCut,

        /// <summary>Random points, half of them in the box, so that most segments cross a face.</summary>
        Scattered,
    }

    /// <summary>Gets or sets the rows and the box.</summary>
    [Params(Data.WalkInside, Data.WalkCut, Data.Scattered)]
    public Data Scene { get; set; }

    /// <summary>Makes the seeded columns and the box.</summary>
    [GlobalSetup]
    public void Setup()
    {
        var state = KernelData.Seed;
        var ranges = new ScaleRange[3];
        for (var axis = 0; axis < 3; axis++)
        {
            var column = _columns[axis];
            var at = 0.0;
            for (var i = 0; i < Rows; i++)
            {
                var value = (KernelData.Next(ref state) >> 11) * (1.0 / (1UL << 53));
                at = Scene == Data.Scattered ? value : at + value - 0.5;
                column[i] = at;
            }

            var (low, high) = (column.Min(), column.Max());

            // The cube root of a half is the side that holds half of the scattered points.
            var kept = Scene switch
            {
                Data.WalkInside => 1,
                Data.WalkCut => 0.5,
                _ => Math.Cbrt(0.5),
            };
            var cut = (high - low) * (1 - kept) / 2;
            ranges[axis] = new ScaleRange(0, low + cut, high - cut);
        }

        _clip = new BoxClip3D(ranges[0], ranges[1], ranges[2]);
    }

    /// <summary>Clips the rows as points.</summary>
    [Benchmark]
    public int Points() => _clip.Points(_columns[0], _columns[1], _columns[2], _points, _rows);

    /// <summary>Clips the rows as a line.</summary>
    [Benchmark]
    public int Polyline() => _clip.Polyline(_columns[0], _columns[1], _columns[2], _points, _rows);
}
