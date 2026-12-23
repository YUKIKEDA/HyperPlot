using System.Numerics;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// A table that grows (design §3.5, §10 "追記（C4a）"): what a reader finds at each committed count, the rules of the writer, and
/// reads beside an append. The references are loops over the values the test gave.
/// </summary>
[Collection("Large data")]
public sealed class AppendableTableTests
{
    private const int Chunk = Column.ChunkLength;

    // The table's element types with the NaN patterns only a floating-point type takes, stated by the type's name.
    public static TheoryData<string, string> Cases =>
        new()
        {
            { "float", "None" },
            { "float", "Sparse" },
            { "float", "Buckets" },
            { "float", "Chunk" },
            { "float", "All" },
            { "double", "Sparse" },
            { "int", "None" },
            { "long", "None" },
            { "byte", "None" },
        };

    /// <summary>
    /// At every committed count, a column's statistics and its pyramid's answers equal a loop over the rows so far.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two chunks and 70,001 seeded values with ties and the named NaN pattern.
    ///
    /// Steps:
    /// - Append them in batches that end at, one before, and one past the edges of the buckets of 64, 512, 4,096, 32,768, and
    ///   262,144 rows and of the chunks, and in batches of random lengths between, with one of 0 rows.
    /// - After each of those commits, read the total, the last chunk's statistics, the order, and 20 random ranges and the two
    ///   rows at the first chunk's edge, from the pyramid and from the column.
    ///
    /// Expected:
    /// - The length is the rows committed; each value equals the loop's, a sum within 1e-9 of the sum of magnitudes; no
    ///   answer is provisional.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Cases))]
    public void Append_BatchesAcrossEveryEdge_ReadsEqualALoop(string type, string pattern)
    {
        switch (type)
        {
            case "float":
                CheckReads<float>(pattern);
                break;
            case "double":
                CheckReads<double>(pattern);
                break;
            case "int":
                CheckReads<int>(pattern);
                break;
            case "long":
                CheckReads<long>(pattern);
                break;
            default:
                CheckReads<byte>(pattern);
                break;
        }
    }

    /// <summary>
    /// The first row that breaks the order is seen from the count that covers it on, wherever it lies.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Non-decreasing doubles of one chunk and 200 rows, with one value changed at a row: a NaN or one below its neighbor, in
    ///   the first row, inside a batch, at a batch's first row, and at a chunk's first row.
    ///
    /// Steps:
    /// - Append in batches of 4,096; after each commit, read IsNonDecreasing and the last chunk's.
    ///
    /// Expected:
    /// - Both equal a loop over the rows so far: true before the row is committed, false after it, and true again for the
    ///   chunk after the one that holds it.
    /// </remarks>
    [Theory]
    [InlineData(0, true)]
    [InlineData(5_000, true)]
    [InlineData(5_000, false)]
    [InlineData(8_192, false)]
    [InlineData(Chunk, false)]
    [InlineData(Chunk, true)]
    [InlineData(Chunk - 1, true)]
    public void Append_OneRowOutOfOrder_IsNonDecreasingUntilItIsCommitted(int at, bool nan)
    {
        var values = Enumerable.Range(0, Chunk + 200).Select(i => (double)(i / 3)).ToArray();
        values[at] = nan ? double.NaN : values[at] - 10;
        using var table = AppendableTable.Create().Add<double>("x").Build();
        var x = table.Table.Col<double>("x");
        var column = (Column<double>)table.Table.GetColumn(0);
        for (var first = 0; first < values.Length; first += 4_096)
        {
            var rows = Math.Min(first + 4_096, values.Length);
            Append(table, x, values.AsSpan(first, rows - first));

            Assert.Equal(IsNonDecreasing(values.AsSpan(0, rows)), column.IsNonDecreasing());
            var chunk = (rows - 1) / Chunk;
            Assert.Equal(IsNonDecreasing(values.AsSpan(chunk * Chunk, rows - (chunk * Chunk))), column.GetStats(chunk).IsNonDecreasing);
        }
    }

    /// <summary>
    /// Readers on other threads find, at the count they read, exactly the rows below it, while the table grows past the end of a
    /// chunk and of the array of chunks.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of an evenly spaced x and an int y whose value at a row is the row; 5 chunks to append in batches of 1 to
    ///   9,999 rows on a thread of its own, which waits for a read to end every 20 batches.
    ///
    /// Steps:
    /// - Two threads pin the table at the count they read until the writer ends: they read the total statistics, a random
    ///   range from the pyramid's levels, and M4's points of the whole.
    ///
    /// Expected:
    /// - The least is 0, the greatest and the last the count less 1, the count and the sum those of the rows below it; the
    ///   range's least and greatest are its ends; M4's last point is the last row; nothing is provisional; no thread threw,
    ///   and each reader saw the table at 10 counts or more.
    /// </remarks>
    [Fact]
    public void Append_BesideReaders_TheyFindTheRowsOfTheCountTheyRead()
    {
        const long Total = 5L * Chunk;
        using var pool = new PlotWorkerPool(1);
        using var table = AppendableTable.Create().AddUniform("x", 0, 1).Add<int>("y").Build();
        var y = table.Table.Col<int>("y");
        using var errors = new System.Collections.Concurrent.BlockingCollection<Exception>();
        var reads = 0;
        var readers = Enumerable.Range(0, 2).Select(seed => Start(() => Read(new Random(seed)))).ToArray();
        var writer = Start(() =>
        {
            var random = new Random(7);
            var values = new int[10_000];
            for (var batch = 0; table.Length < Total; batch++)
            {
                if (batch % 20 == 19)
                {
                    // The readers start and end reads all along the growth, not only at its ends.
                    var before = Volatile.Read(ref reads);
                    Eventually.True(() => Volatile.Read(ref reads) > before || errors.Count > 0, "a read");
                }

                var rows = (int)Math.Min(random.Next(1, values.Length), Total - table.Length);
                for (var i = 0; i < rows; i++)
                {
                    values[i] = (int)table.Length + i;
                }

                Append(table, y, values.AsSpan(0, rows));
            }
        });

        Assert.True(writer.Join(TimeSpan.FromSeconds(60)), "the writer ended");
        Assert.All(readers, r => Assert.True(r.Join(TimeSpan.FromSeconds(60)), "a reader ended"));
        Assert.Empty(errors);
        Assert.Equal(Total, table.Length);

        void Read(Random random)
        {
            var counts = 0;
            var points = new M4Point[M4.MaxPointCount(8)];
            var boundaries = new double[9];
            for (long seen = -1; seen < Total; )
            {
                var rows = table.Length;
                if (rows == seen || rows == 0)
                {
                    continue;
                }

                (seen, counts) = (rows, counts + 1);
                var pin = table.Table.Pin(new RowCounter(rows));
                var column = (Column<int>)pin.GetColumn(1);
                var stats = column.GetTotalStats();
                Assert.Equal(
                    (0, (int)rows - 1, 0, (int)rows - 1, rows, true),
                    (stats.Min, stats.Max, stats.First, stats.Last, stats.Count, stats.IsNonDecreasing)
                );
                Assert.Equal(rows * (rows - 1) / 2.0, stats.Sum);
                using var pyramid = pool.BuildPyramid(column);
                var start = random.NextInt64(rows);
                var end = start + 1 + random.NextInt64(rows - start);
                var range = pyramid.GetMinMax(start, end - start);
                Assert.Equal(((int)start, (int)end - 1, end - start, false), (range.Min, range.Max, range.Count, range.IsProvisional));
                for (var i = 0; i < boundaries.Length; i++)
                {
                    boundaries[i] = rows * (double)i / 8;
                }

                var result = M4.Extract((UniformColumn)pin.GetColumn(0), pyramid, default(ScaleOrigin), boundaries, points);
                Assert.False(result.IsProvisional);
                Assert.Equal(rows - 1, points[result.Count - 1].Index);
                _ = Interlocked.Increment(ref reads);
            }

            Assert.True(counts >= 10, $"a reader saw {counts} counts");
        }

        Thread Start(Action work)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    work();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            })
            {
                IsBackground = true,
            };
            thread.Start();
            return thread;
        }
    }

    /// <summary>
    /// An append that is not committed leaves the table as it was, its order too, and the next one writes the same rows again.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of doubles with 100 rows in order.
    ///
    /// Steps:
    /// - Write 5,000 rows of NaN and dispose of the append; then append 5,000 rows in order.
    ///
    /// Expected:
    /// - After the first, 100 rows, in order, the greatest the old one. After the second, 5,100 rows, in order, with no NaN
    ///   and the new greatest: the buckets of the first are written over.
    /// </remarks>
    [Fact]
    public void Dispose_WithoutCommit_LeavesTheTableAndTheNextAppendWritesOver()
    {
        using var table = AppendableTable.Create().Add<double>("x").Build();
        var x = table.Table.Col<double>("x");
        var column = (Column<double>)table.Table.GetColumn(0);
        Append(table, x, Enumerable.Range(0, 100).Select(i => (double)i).ToArray());
        using (var batch = table.BeginAppend(5_000))
        {
            batch.Write(x, Enumerable.Repeat(double.NaN, 5_000).ToArray());
        }

        Assert.Equal(100, table.Length);
        Assert.True(column.IsNonDecreasing());
        Assert.Equal(99, column.GetTotalStats().Max);

        Append(table, x, Enumerable.Range(100, 5_000).Select(i => (double)i).ToArray());
        var stats = column.GetTotalStats();
        Assert.Equal((5_100L, 0L, 5_099.0, true), (stats.Count, stats.NaNCount, stats.Max, stats.IsNonDecreasing));
        Assert.True(column.IsNonDecreasing());
    }

    /// <summary>
    /// Every column gets the same rows: a write of another length, of another table's column, of an evenly spaced column, or of
    /// a column twice throws, and so does a commit with a column not written; the append stays open and can be finished.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of an evenly spaced x and two float columns, and another table; an append of 3 rows.
    ///
    /// Steps:
    /// - Write 2 and 4 values; the other table's column; x; column a twice; commit without b; write b and commit; use the
    ///   ended append and a default one.
    ///
    /// Expected:
    /// - ArgumentException for the first four, InvalidOperationException for the rest; then 3 rows with the values written.
    /// </remarks>
    [Fact]
    public void Write_NotTheSameRowsInEveryColumn_Throws()
    {
        using var table = AppendableTable.Create().AddUniform("x", 0, 1).Add<float>("a").Add<float>("b").Build();
        using var other = AppendableTable.Create().Add<float>("a").Build();
        var (x, a, b) = (table.Table.Col<double>("x"), table.Table.Col<float>("a"), table.Table.Col<float>("b"));
        var foreign = other.Table.Col<float>("a");
        float[] three = [1, 2, 3];
        var batch = table.BeginAppend(3);
        Assert.IsType<ArgumentException>(Thrown(batch, w => w.Write(a, new float[2])));
        Assert.IsType<ArgumentException>(Thrown(batch, w => w.Write(a, new float[4])));
        Assert.IsType<ArgumentException>(Thrown(batch, w => w.Write(foreign, three)));
        Assert.IsType<ArgumentException>(Thrown(batch, w => w.Write(x, new double[3])));
        batch.Write(a, three);
        Assert.IsType<InvalidOperationException>(Thrown(batch, w => w.Write(a, three)));
        Assert.IsType<InvalidOperationException>(Thrown(batch, w => w.Commit()));
        Assert.Equal(0, table.Length);
        batch.Write(b, three);
        batch.Commit();
        Assert.IsType<InvalidOperationException>(Thrown(batch, w => w.Commit()));
        Assert.IsType<InvalidOperationException>(Thrown(default, w => w.Commit()));

        Assert.Equal((3L, 3L), (table.Length, table.Table.Length));
        Assert.Equal(three, ((Column<float>)table.Table.GetColumn(1)).GetChunk(0).ToArray());
        Assert.Equal(2.0, ((UniformColumn)table.Table.GetColumn(0)).Last);
    }

    /// <summary>
    /// A table has one writer at a time, on any thread: a second append throws while the first is open, and goes on once the
    /// first ends; so does a dispose.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of one column, an append of one row open on the test's thread.
    ///
    /// Steps:
    /// - Begin another on this thread and on another, and dispose of the table. Commit the first; append on the other thread;
    ///   dispose of the old append again; dispose of the table, twice; append.
    ///
    /// Expected:
    /// - InvalidOperationException for the first three, and the first append still commits. The other thread's append and the
    ///   stale dispose leave 2 rows. After the dispose, ObjectDisposedException.
    /// </remarks>
    [Fact]
    public void BeginAppend_WhileAnotherIsOpen_Throws()
    {
        var table = AppendableTable.Create().Add<float>("y").Build();
        var y = table.Table.Col<float>("y");
        var first = table.BeginAppend(1);
        Assert.IsType<InvalidOperationException>(
            Record.Exception(() =>
            {
                _ = table.BeginAppend(1);
            })
        );
        Assert.IsType<InvalidOperationException>(
            OnAnotherThread(() =>
            {
                _ = table.BeginAppend(1);
            })
        );
        _ = Assert.Throws<InvalidOperationException>(table.Dispose);
        first.Write(y, [1]);
        first.Commit();

        Assert.Null(OnAnotherThread(() => Append(table, y, [2f])));
        first.Dispose();
        Assert.Equal(2, table.Length);
        Append(table, y, [3f]);
        Assert.Equal([1f, 2f, 3f], ((Column<float>)table.Table.GetColumn(0)).GetChunk(0).ToArray());

        table.Dispose();
        table.Dispose();
        _ = Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = table.BeginAppend(1);
        });
        _ = Assert.Throws<ObjectDisposedException>(() => ((Column<float>)table.Table.GetColumn(0)).GetChunk(0).Length);
    }

    /// <summary>
    /// An append that would take an evenly spaced integer past a long throws before it changes anything; a table with none has
    /// no such bound.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An integer x from long.MaxValue − 10 by 5, which has room for 3 values.
    ///
    /// Steps:
    /// - Append 4 rows, then 3, then 1, with x alone in the table.
    ///
    /// Expected:
    /// - The first and the last throw InvalidOperationException; the second commits, and its last value is long.MaxValue.
    /// </remarks>
    [Fact]
    public void BeginAppend_PastTheLastLongOfAUniformX_Throws()
    {
        using var table = AppendableTable.Create().AddUniformInteger("t", long.MaxValue - 10, 5).Build();
        _ = Assert.Throws<InvalidOperationException>(() =>
        {
            _ = table.BeginAppend(4);
        });
        table.BeginAppend(3).Commit();
        _ = Assert.Throws<InvalidOperationException>(() =>
        {
            _ = table.BeginAppend(1);
        });
        Assert.Equal(3, table.Length);
        Assert.Equal((double)long.MaxValue, ((UniformColumn)table.Table.GetColumn(0)).Last);
    }

    /// <summary>
    /// The builder refuses what makes no table: a name empty or given twice, an element type a column does not hold, no column,
    /// and use after Build.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Builders.
    ///
    /// Steps:
    /// - Add "", "y" twice, a decimal column; build with none; build twice; append a negative number of rows.
    ///
    /// Expected:
    /// - The exceptions the members' documentation names.
    /// </remarks>
    [Fact]
    public void Build_WhatMakesNoTable_Throws()
    {
        _ = Assert.Throws<ArgumentException>(() => AppendableTable.Create().Add<float>(string.Empty));
        _ = Assert.Throws<ArgumentException>(() => AppendableTable.Create().Add<float>("y").AddUniform("y", 0, 1));
        _ = Assert.Throws<NotSupportedException>(() => AppendableTable.Create().Add<decimal>("y"));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => AppendableTable.Create().AddUniform("x", 0, 0));
        _ = Assert.Throws<InvalidOperationException>(() => AppendableTable.Create().Build());
        var builder = AppendableTable.Create().Add<float>("y");
        using var table = builder.Build();
        _ = Assert.Throws<InvalidOperationException>(() => builder.Build());
        _ = Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = table.BeginAppend(-1);
        });
    }

    /// <summary>
    /// A table of a fixed length does not take a column of a table that grows: its length would stay while the column's went on.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An appendable table of an evenly spaced x and a float column, with 3 rows.
    ///
    /// Steps:
    /// - Add each of its columns to a <see cref="DataTableBuilder"/> that has a fixed column of 3 elements; build that table.
    ///
    /// Expected:
    /// - An <see cref="ArgumentException"/> for each of the two, and the built table has the fixed column alone.
    /// </remarks>
    [Fact]
    public void Add_AColumnOfATableThatGrows_ThrowsAndLeavesTheBuilder()
    {
        using var growing = AppendableTable.Create().AddUniform("x", 0, 1).Add<float>("y").Build();
        float[] three = [1, 2, 3];
        var batch = growing.BeginAppend(3);
        batch.Write(growing.Table.Col<float>("y"), three);
        batch.Commit();

        var builder = DataTable.Create().Add("fixed", Column.Wrap(three));
        for (var i = 0; i < 2; i++)
        {
            var column = growing.Table.GetColumn(i);
            var thrown = Assert.Throws<ArgumentException>(() => builder.Add("grows", column));
            Assert.Equal("column", thrown.ParamName);
        }

        var table = builder.Build();
        Assert.Equal(1, table.ColumnCount);
        Assert.Equal(3, table.Length);
    }

    /// <summary>An append inside a chunk allocates nothing.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of an evenly spaced x and two float columns with a first append.
    ///
    /// Steps:
    /// - Append 1,000 rows, measured after 10 appends.
    ///
    /// Expected:
    /// - 0 bytes on the appending thread, and the rows are there.
    /// </remarks>
    [Fact]
    public void Append_InsideAChunk_AllocatesNothing()
    {
        using var table = AppendableTable.Create().AddUniform("x", 0, 1).Add<float>("a").Add<float>("b").Build();
        var (a, b) = (table.Table.Col<float>("a"), table.Table.Col<float>("b"));
        var values = new float[1_000];
        PerformanceAssert.DoesNotAllocate(
            () =>
            {
                using var batch = table.BeginAppend(values.Length);
                batch.Write(a, values);
                batch.Write(b, values);
                batch.Commit();
            },
            warmUps: 10
        );
        Assert.Equal(11_000, table.Length);
    }

    internal static void Append<T>(AppendableTable table, ColumnRef<T> column, ReadOnlySpan<T> values)
        where T : unmanaged, INumber<T>
    {
        using var batch = table.BeginAppend(values.Length);
        batch.Write(column, values);
        batch.Commit();
    }

    /// <summary>Returns the counts a run of appends commits: every edge, one before, one after, and random ones between.</summary>
    internal static int[] Edges(int length, int seed)
    {
        var random = new Random(seed);
        int[] sizes = [64, 512, 4_096, 32_768, 262_144, Chunk];
        var edges = sizes
            .SelectMany(s => new[] { s - 1, s, s + 1, (2 * s) - 1, 2 * s, (2 * s) + 1 })
            .Concat(Enumerable.Range(0, 8).Select(_ => random.Next(1, length)));
        return [0, 1, .. edges.Where(e => e < length).Distinct().Order(), length];
    }

    private static void CheckReads<T>(string pattern)
        where T : unmanaged, INumber<T>
    {
        const int Length = (2 * Chunk) + 70_001;
        var integral = typeof(T) != typeof(float) && typeof(T) != typeof(double);
        var source = PyramidData.Values(Length, pattern, 11, integral);
        var values = source.Select(v => typeof(T) == typeof(byte) ? T.CreateTruncating((int)v & 255) : T.CreateChecked(v)).ToArray();
        using var pool = new PlotWorkerPool(1);
        using var table = AppendableTable.Create().Add<T>("y").Build();
        var y = table.Table.Col<T>("y");
        var column = (Column<T>)table.Table.GetColumn(0);
        using var pyramid = pool.BuildPyramid(column);
        var random = new Random(5);
        var (before, total) = (0, new Loop<T>());
        foreach (var rows in Edges(Length, 3))
        {
            Append(table, y, values.AsSpan(before, rows - before));
            total.Add(values.AsSpan(before, rows - before));
            before = rows;
            Assert.Equal(rows, column.Length);
            total.Check(column.GetTotalStats());
            Assert.True(pyramid.IsComplete);
            if (rows == 0)
            {
                continue;
            }

            var chunk = (rows - 1) / Chunk;
            var last = new Loop<T>();
            last.Add(values.AsSpan(chunk * Chunk, rows - (chunk * Chunk)));
            last.Check(column.GetStats(chunk));
            for (var i = 0; i < 21; i++)
            {
                // Half of the ranges end at the last row, where the open buckets are; one is the two rows at a chunk's edge.
                var edge = i == 20 && rows > Chunk;
                var start = edge ? Chunk - 1 : random.Next(rows);
                var end =
                    edge ? Chunk + 1
                    : i % 2 == 0 ? rows
                    : random.Next(start, rows) + 1;
                var range = new Loop<T>();
                range.Add(values.AsSpan(start, end - start));
                var answer = pyramid.GetMinMax(start, end - start);
                Assert.Equal((range.Count, range.NaNs > 0, false), (answer.Count, answer.HasNaN, answer.IsProvisional));
                if (range.Count > 0)
                {
                    Assert.Equal((range.Min, range.Max), (answer.Min, answer.Max));
                }

                Assert.Equal(range.Count > 0, column.TryGetRange(new RowRange(start, end), out var low, out var high));
                if (range.Count > 0)
                {
                    Assert.Equal((double.CreateChecked(range.Min), double.CreateChecked(range.Max)), (low.Value, high.Value));
                }
            }
        }
    }

    private static bool IsNonDecreasing(ReadOnlySpan<double> values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (double.IsNaN(values[i]) || (i > 0 && values[i] < values[i - 1]))
            {
                return false;
            }
        }

        return true;
    }

    private static Exception? Thrown(AppendBatch batch, Use use)
    {
        try
        {
            use(batch);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static Exception? OnAnotherThread(Action work)
    {
        Exception? thrown = null;
        var thread = new Thread(() => thrown = Record.Exception(work));
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "the other thread ended");
        return thrown;
    }

    private delegate void Use(AppendBatch batch);

    /// <summary>The statistics of values one at a time.</summary>
    private sealed class Loop<T>
        where T : unmanaged, INumber<T>
    {
        private T _first;
        private T _last;
        private double _sum;
        private double _magnitude;
        private long _rows;

        public T Min { get; private set; }

        public T Max { get; private set; }

        public long Count { get; private set; }

        public long NaNs { get; private set; }

        public void Add(ReadOnlySpan<T> values)
        {
            foreach (var value in values)
            {
                _first = _rows++ == 0 ? value : _first;
                _last = value;
                if (T.IsNaN(value))
                {
                    NaNs++;
                    continue;
                }

                Min = Count == 0 || value < Min ? value : Min;
                Max = Count == 0 || value > Max ? value : Max;
                _sum += double.CreateChecked(value);
                _magnitude += Math.Abs(double.CreateChecked(value));
                Count++;
            }
        }

        public void Check(ChunkStats<T> stats)
        {
            Assert.Equal((Count, NaNs), (stats.Count, stats.NaNCount));
            Assert.InRange(stats.Sum, _sum - (1e-9 * _magnitude), _sum + (1e-9 * _magnitude));
            if (Count > 0)
            {
                Assert.Equal((Min, Max), (stats.Min, stats.Max));
            }

            if (_rows > 0)
            {
                Assert.True(_first.Equals(stats.First) && _last.Equals(stats.Last), $"the first {stats.First} and the last {stats.Last}");
            }
        }
    }
}
