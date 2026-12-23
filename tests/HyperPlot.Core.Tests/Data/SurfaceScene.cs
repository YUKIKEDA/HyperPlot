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

    /// <summary>
    /// Takes heights out of the surface, before the levels are built. Places are given along the longer axis first, so that a
    /// surface and its transpose have the same holes.
    /// </summary>
    /// <param name="holes">
    /// "mask": everything from the 67th line on, and the line before it alternates between 100 and 0: at every level that line
    /// is the common edge of a drawn cell and a hole. "corner": the one vertex (128, 0), a corner of the cells of level 6 and
    /// above on both sides of it, and one 64 past the middle, where two tiles of level 6 meet: a corner of the triangles that stitch
    /// them. "random": seeded single vertices, vertices that the levels 5 to 8 keep, and rectangles that
    /// start and end at such vertices or one beside, some with a few finite vertices left inside.
    /// </param>
    /// <param name="seed">The seed of "random".</param>
    public void Punch(string holes, int seed = 0)
    {
        var random = new Random(seed);
        var (length, width) = (Math.Max(Columns, Rows), Math.Min(Columns, Rows));
        ref float At(int along, int across) => ref Columns >= Rows ? ref Values[(across * Columns) + along] : ref Values[(along * Columns) + across];
        switch (holes)
        {
            case "mask":
                for (var across = 0; across < width; across++)
                {
                    At(66, across) = across % 2 == 0 ? 0 : 100;
                    for (var along = 67; along < length; along++)
                    {
                        At(along, across) = float.NaN;
                    }
                }

                break;
            case "corner":
                At(128, 0) = float.NaN;
                At((length / 2) + 64, 0) = float.NaN;
                break;
            case "random":
                for (var rectangle = 0; rectangle < 4; rectangle++)
                {
                    var step = 32 << random.Next(4);
                    int Near(int count) => Math.Clamp((random.Next((count / step) + 1) * step) + random.Next(-1, 2), 0, count - 1);
                    var (from, first) = (Near(length), Near(width));
                    var (to, last) = (Math.Min(from + step + random.Next(-1, 2), length - 1), Math.Min(first + random.Next(1, width), width - 1));
                    for (var along = from; along <= to; along++)
                    {
                        for (var across = first; across <= last; across++)
                        {
                            // What is left inside is a cell of a coarse level over nothing but holes.
                            var left = rectangle % 2 == 0 && along % 32 == 0 && across % 32 == 0;
                            At(along, across) = left ? At(along, across) : float.NaN;
                        }
                    }
                }

                for (var single = 0; single < 6; single++)
                {
                    var step = 32 << random.Next(4);
                    var (along, across) = (random.Next(((length - 1) / step) + 1) * step, random.Next(((width - 1) / step) + 1) * step);
                    At(along, across) = float.PositiveInfinity;
                    At(random.Next(length), random.Next(width)) = float.NaN;
                }

                break;
            default:
                throw new ArgumentException(holes, nameof(holes));
        }
    }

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
