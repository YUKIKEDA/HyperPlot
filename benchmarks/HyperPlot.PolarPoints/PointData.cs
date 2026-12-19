using System.Runtime.InteropServices;

namespace HyperPlot.PolarPoints;

/// <summary>A resident point as the GPU reads it (Markers.hlsl, ResidentPoint): its place in its cell in units of 2^-32 of the cell's extent, and the cell.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Resident
{
    public uint X;
    public uint Y;
    public uint Cell;
}

/// <summary>A cell's record of a frame (Markers.hlsl, ResidentCell): the base in units, the base's pixel, the pixels of one unit.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CellRecord
{
    public uint BaseX;
    public uint BaseY;
    public float PixelX;
    public float PixelY;
    public float ScaleX;
    public float ScaleY;
}

/// <summary>
/// The points of a scene (SPIKE, row R3e2, Issue #514), placed as the index path places them: a grid of 32 × 32 cells over
/// the points' bounds, each point as its place in its cell in units of 2^-32 of the cell's extent; ordered by cell, then by a
/// Morton code inside the cell, and each page of 65,536 points taken in steps of 104,729 through the page (PointPages.Stride).
/// <see cref="X"/> and <see cref="Y"/> are the values the units stand for, in double: the values the CPU maps.
/// </summary>
internal sealed class PointData
{
    /// <summary>The points of a page (PointPages.PagePoints).</summary>
    public const int PagePoints = 65_536;

    /// <summary>The cells along each axis.</summary>
    public const int Grid = 32;

    private const double CellUnits = 4294967296.0;
    private const int Stride = 104_729;

    private PointData(Resident[] points, double[] x, double[] y, (double X0, double Y0, double ExtentX, double ExtentY) bounds)
    {
        (Points, X, Y) = (points, x, y);
        (MinX, MinY, ExtentX, ExtentY) = (bounds.X0, bounds.Y0, bounds.ExtentX / Grid, bounds.ExtentY / Grid);
    }

    public Resident[] Points { get; }

    public double[] X { get; }

    public double[] Y { get; }

    /// <summary>Gets the lower corner of the grid.</summary>
    public double MinX { get; }

    public double MinY { get; }

    /// <summary>Gets a cell's extent along x.</summary>
    public double ExtentX { get; }

    public double ExtentY { get; }

    /// <summary>Gets the number of pages: one draw each.</summary>
    public int Pages => (Points.Length + PagePoints - 1) / PagePoints;

    /// <summary>
    /// Makes count points from a seed, as row R3a's measurement does (docs/benchmarks/r3a-points.md): uniform in [0, 100]², or
    /// a normal blob of σ = 10 around (50, 50).
    /// </summary>
    public static PointData Make(int count, bool cluster, int seed)
    {
        var random = new Random(seed);
        var x = new double[count];
        var y = new double[count];
        for (var i = 0; i < count; i++)
        {
            (x[i], y[i]) = cluster ? (50 + (10 * Normal(random)), 50 + (10 * Normal(random))) : (random.NextDouble() * 100, random.NextDouble() * 100);
        }

        return Place(x, y, ordered: true);
    }

    /// <summary>Places the given values, in the order given when not ordered (the accuracy runs read the points back by index).</summary>
    public static PointData Place(double[] x, double[] y, bool ordered)
    {
        var (minX, maxX, minY, maxY) = (x.Min(), x.Max(), y.Min(), y.Max());

        // A hair wider than the points, so that the greatest falls inside the last cell.
        var (extentX, extentY) = ((maxX - minX) * (1 + 1e-9), (maxY - minY) * (1 + 1e-9));
        var cellX = extentX / Grid;
        var cellY = extentY / Grid;
        var points = new Resident[x.Length];
        var qx = new double[x.Length];
        var qy = new double[x.Length];
        var keys = new long[x.Length];
        for (var i = 0; i < x.Length; i++)
        {
            var (cx, ux) = Unit(x[i], minX, cellX);
            var (cy, uy) = Unit(y[i], minY, cellY);
            points[i] = new Resident
            {
                X = ux,
                Y = uy,
                Cell = (uint)((cy * Grid) + cx),
            };
            qx[i] = minX + (cx * cellX) + (ux / CellUnits * cellX);
            qy[i] = minY + (cy * cellY) + (uy / CellUnits * cellY);
            keys[i] = ((long)points[i].Cell << 32) | Morton(ux >> 16, uy >> 16);
        }

        if (ordered)
        {
            var order = Enumerable.Range(0, x.Length).ToArray();
            Array.Sort(keys, order);
            var staged = new int[x.Length];
            for (var page = 0; page * PagePoints < x.Length; page++)
            {
                var start = page * PagePoints;
                var length = Math.Min(PagePoints, x.Length - start);
                var from = 0;
                for (var k = 0; k < length; k++)
                {
                    staged[start + k] = order[start + from];
                    from = (int)((from + (long)Stride) % length);
                }
            }

            points = [.. staged.Select(i => points[i])];
            qx = [.. staged.Select(i => qx[i])];
            qy = [.. staged.Select(i => qy[i])];
        }

        return new PointData(points, qx, qy, (minX, minY, extentX, extentY));
    }

    private static (int Cell, uint Unit) Unit(double value, double min, double extent)
    {
        var at = (value - min) / extent;
        var cell = Math.Clamp((int)Math.Floor(at), 0, Grid - 1);
        var unit = Math.Floor((at - cell) * CellUnits);
        return (cell, unit >= CellUnits - 1 ? uint.MaxValue : unit > 0 ? (uint)unit : 0);
    }

    private static uint Morton(uint x, uint y)
    {
        var key = 0u;
        for (var bit = 0; bit < 16; bit++)
        {
            key |= (((x >> bit) & 1) << (2 * bit)) | (((y >> bit) & 1) << ((2 * bit) + 1));
        }

        return key;
    }

    private static double Normal(Random random) => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
}

/// <summary>
/// One axis of a frame: from a value to the pixel along the axis, linear, and the cells' records on it as the product's
/// AxisMap.Place writes them (IndexedPointPlan.cs).
/// </summary>
internal readonly struct Axis(double low, double high, double atLow, double atHigh)
{
    private const double CellUnits = 4294967296.0;

    /// <summary>Gets the pixels of one unit of the value, signed.</summary>
    public double PerUnit => (atHigh - atLow) / (high - low);

    public double Pixel(double value) => atLow + ((value - low) * PerUnit);

    /// <summary>
    /// Returns a cell's record on this axis; with a turn above 0, the base's pixel is taken into [0, turn) in double first
    /// (the angle's axis of a polar panel, where a pixel and the same pixel a turn on are one place).
    /// </summary>
    public (uint Base, float Pixel, float Scale) Place(double corner, double extent, int turn = 0)
    {
        var unit = Math.Floor((low - corner) / extent * CellUnits);
        var at =
            unit >= CellUnits - 1 ? uint.MaxValue
            : unit > 0 ? (uint)unit
            : 0;
        var value = corner + (at / CellUnits * extent);
        var pixel = Pixel(value);
        if (turn > 0)
        {
            pixel -= Math.Floor(pixel / turn) * turn;
        }

        return (at, (float)pixel, (float)(PerUnit * extent / CellUnits));
    }

    /// <summary>Writes the records of every cell of the data's grid; a turn above 0 wraps the angle's axis (<see cref="Place"/>).</summary>
    public static void Records(PointData data, in Axis x, in Axis y, Span<CellRecord> records, int turn = 0, bool angleIsY = false)
    {
        for (var cy = 0; cy < PointData.Grid; cy++)
        {
            for (var cx = 0; cx < PointData.Grid; cx++)
            {
                var (baseX, pixelX, scaleX) = x.Place(data.MinX + (cx * data.ExtentX), data.ExtentX, angleIsY ? 0 : turn);
                var (baseY, pixelY, scaleY) = y.Place(data.MinY + (cy * data.ExtentY), data.ExtentY, angleIsY ? turn : 0);
                records[(cy * PointData.Grid) + cx] = new CellRecord
                {
                    BaseX = baseX,
                    BaseY = baseY,
                    PixelX = pixelX,
                    PixelY = pixelY,
                    ScaleX = scaleX,
                    ScaleY = scaleY,
                };
            }
        }
    }
}
