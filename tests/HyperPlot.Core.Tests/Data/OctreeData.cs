namespace HyperPlot.Tests;

/// <summary>
/// Points for the octree tests. The values are multiples of 2^-40 in [0, 1], and both ends are there on each axis, so that a
/// value is its own share of the range and every cube's bounds are exact.
/// </summary>
internal sealed class OctreeData
{
    private const double Step = 1.0 / (1L << 40);

    private OctreeData(double[] x, double[] y, double[] z) => (X, Y, Z) = (x, y, z);

    /// <summary>Gets the x of each row.</summary>
    public double[] X { get; }

    /// <summary>Gets the y of each row.</summary>
    public double[] Y { get; }

    /// <summary>Gets the z of each row.</summary>
    public double[] Z { get; }

    /// <summary>Gets the number of rows.</summary>
    public int Count => X.Length;

    /// <summary>Makes seeded points of a kind.</summary>
    /// <param name="kind">
    /// "uniform" over the range; "clusters" for a quarter of it and three clusters 2^-6, 2^-13, and 2^-20 wide, whose cubes
    /// are at every depth; "duplicates" for a third of it, a third at one position, and a third at 40 positions;
    /// "holes" for the uniform one with every seventh row NaN or infinite on one axis; "plane" with one z; or "one place"
    /// with every point at 0.
    /// </param>
    public static OctreeData Make(string kind, int count, int seed)
    {
        var random = new Random(seed);
        var data = new OctreeData(new double[count], new double[count], new double[count]);
        Span<double> widths = [1, 1.0 / (1 << 6), 1.0 / (1 << 13), 1.0 / (1 << 20)];
        for (var i = 0; i < count; i++)
        {
            var (x, y, z) = (random.NextDouble(), random.NextDouble(), random.NextDouble());
            switch (kind)
            {
                case "clusters":
                    var width = widths[i % 4];
                    var corner = i % 4 == 0 ? 0 : 0.15 + (0.2 * (i % 4));
                    (x, y, z) = (corner + (x * width), corner + (y * width), 0.9 - corner + (z * width * (i % 4 == 0 ? 0.1 : 1)));
                    break;
                case "duplicates" when i % 3 == 1:
                    (x, y, z) = (0.625, 0.3125, 0.71);
                    break;
                case "duplicates" when i % 3 == 2:
                    var place = random.Next(40);
                    (x, y, z) = (0.7 + (place * 1e-7), 0.2, 0.1 + (place * 1e-3));
                    break;
                case "holes" when i % 7 == 3:
                    (x, y, z) = (i % 3) switch
                    {
                        0 => (double.NaN, y, z),
                        1 => (x, double.PositiveInfinity, z),
                        _ => (x, y, double.NegativeInfinity),
                    };
                    break;
                case "plane":
                    z = 0;
                    break;
                case "one place":
                    (x, y, z) = (0, 0, 0);
                    break;
                default:
                    break;
            }

            (data.X[i], data.Y[i], data.Z[i]) = (Rounded(x), Rounded(y), Rounded(z));
        }

        // The last rows are the ends of the range. One point alone is at 0, as the only value of a range is.
        if (count == 1)
        {
            (data.X[0], data.Y[0], data.Z[0]) = (0, 0, 0);
        }
        else if (count > 1 && kind != "one place")
        {
            (data.X[^2], data.Y[^2], data.Z[^2]) = (0, 0, 0);
            (data.X[^1], data.Y[^1], data.Z[^1]) = (1, 1, kind == "plane" ? 0 : 1);
        }

        return data;
    }

    /// <summary>Makes the points of three arrays, whose values are in [0, 1] and have both ends on each axis. They may be finer than the multiples of 2^-40.</summary>
    public static OctreeData Of(double[] x, double[] y, double[] z) => new(x, y, z);

    /// <summary>Returns whether the three values of a row are finite.</summary>
    public bool IsFinite(int row) => double.IsFinite(X[row]) && double.IsFinite(Y[row]) && double.IsFinite(Z[row]);

    private static double Rounded(double value) => double.IsFinite(value) ? Math.Floor(value / Step) * Step : value;
}
