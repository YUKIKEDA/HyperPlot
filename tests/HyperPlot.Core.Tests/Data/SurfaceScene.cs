namespace HyperPlot.Tests;

/// <summary>Seeded surfaces for the tests of row K4, with the positions of their columns and rows.</summary>
internal sealed class SurfaceScene : IDisposable
{
    private readonly List<IDisposable> _columns = [];

    /// <summary>Makes a surface of waves, noise, and a few spikes.</summary>
    /// <param name="columns">The vertices along x.</param>
    /// <param name="rows">The vertices along y.</param>
    /// <param name="even">Whether the vertices are one step apart; otherwise the steps differ up to 9 times.</param>
    /// <param name="seed">The seed.</param>
    /// <param name="xFalls">Whether x falls.</param>
    public SurfaceScene(int columns, int rows, bool even, int seed, bool xFalls = false)
    {
        var random = new Random(seed);
        (Columns, Rows) = (columns, rows);
        Values = new float[columns * rows];
        for (var j = 0; j < rows; j++)
        {
            for (var i = 0; i < columns; i++)
            {
                Values[(j * columns) + i] = (float)(Math.Sin(i * 0.021) + (0.7 * Math.Cos((j * 0.034) + (i * 0.01))) + (0.02 * random.NextDouble()));
            }
        }

        for (var spike = 0; spike < 5; spike++)
        {
            Values[random.Next(Values.Length)] += 1.5f;
        }

        Heights = Column.Wrap(Values);
        _columns.Add(Heights);
        X = Axis(columns, even, random, xFalls);
        Y = Axis(rows, even, random, falls: false);
        Space = new SurfaceSpace(X, Y, 0, null);
        Levels = SurfaceLevels.Of(Heights, columns);
    }

    public int Columns { get; }

    public int Rows { get; }

    public float[] Values { get; }

    public Column<float> Heights { get; }

    public SurfaceAxis X { get; }

    public SurfaceAxis Y { get; }

    public SurfaceSpace Space { get; }

    public SurfaceLevels Levels { get; }

    /// <summary>Returns the same surface worked out point by point.</summary>
    public SurfaceReference Reference()
    {
        var z = new double[Columns, Rows];
        for (var j = 0; j < Rows; j++)
        {
            for (var i = 0; i < Columns; i++)
            {
                z[i, j] = Values[(j * Columns) + i];
            }
        }

        return new SurfaceReference([.. Enumerable.Range(0, Columns).Select(i => X[i])], [.. Enumerable.Range(0, Rows).Select(j => Y[j])], z);
    }

    public void Dispose()
    {
        Levels.Dispose();
        _columns.ForEach(c => c.Dispose());
    }

    private SurfaceAxis Axis(int count, bool even, Random random, bool falls)
    {
        if (even)
        {
            return new SurfaceAxis(Column.Uniform(-3, 0.25, count), 0, null);
        }

        var positions = new double[count];
        for (var i = 1; i < count; i++)
        {
            positions[i] = positions[i - 1] + 0.1 + (0.8 * random.NextDouble());
        }

        var column = Column.Wrap(falls ? Array.ConvertAll(positions, p => -p) : positions);
        _columns.Add(column);
        return new SurfaceAxis(column, 0, null);
    }
}
