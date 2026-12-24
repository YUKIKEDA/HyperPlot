using System.Collections.Concurrent;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// A table that keeps its latest rows only (design §3.5 "行を捨てる表", §10 "追記（C4c）"): what a reader finds of the rows kept,
/// who may use a chunk's memory again and when, and the rules of the public members. The references are loops over the values
/// the test gave, from the first row kept on.
/// </summary>
[Collection("Large data")]
public sealed class KeepLatestTests
{
    private const int Chunk = Column.ChunkLength;

    /// <summary>
    /// At every committed count, the rows kept are the newest ones, and every read of a column through a pin equals a loop over
    /// them alone.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A capacity of 1, of rows inside a chunk, of a chunk, and of chunks and a part; values with NaN, whose least and
    ///   greatest lie early, so that they are dropped.
    ///
    /// Steps:
    /// - Append batches of random sizes, of 0 and 1 rows, and of up to twice the capacity, until 4 capacities and 2 chunks
    ///   were appended. After each, pin the table and read the total statistics, the range, a random run's range, the
    ///   pyramid's least and greatest of a random run, 40 values, and the differences of a run over a chunk's edge.
    ///
    /// Expected:
    /// - The first row is the count less the capacity, or 0. Each answer equals the loop's, a sum within 1e-9 of the sum of
    ///   magnitudes.
    /// - The memory is that of the capacity's chunks and at most two more.
    /// </remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(1_000)]
    [InlineData(Chunk)]
    [InlineData(Chunk + 12_345)]
    [InlineData((2 * Chunk) - 1)]
    public void Append_PastTheCapacity_ReadsEqualALoopOfTheNewestRows(int capacity)
    {
        var random = new Random(capacity);
        var values = Values((4 * capacity) + (2 * Chunk), random);
        using var pool = new PlotWorkerPool(1);
        using var table = AppendableTable.Create().Add<float>("y").KeepLatest(capacity).Build();
        var y = table.Table.Col<float>("y");
        var storage = ((Column<float>)table.Table.GetColumn(0)).Appended!;
        for (var (rows, batch) = (0, 0); rows < values.Length; batch++)
        {
            var most = batch % 5 == 4 ? 2 * capacity : Math.Max(capacity / 3, 200_000);
            var next = batch % 7 == 3 ? rows + (batch % 2) : Math.Min(rows + random.Next(1, most + 1), values.Length);
            AppendableTableTests.Append(table, y, values.AsSpan(rows, next - rows));
            rows = next;
            var first = Math.Max(0, rows - capacity);
            Assert.Equal((first, rows), (table.FirstRow, table.Length));
            Assert.InRange(storage.ChunksAllocated, 0, (capacity / Chunk) + 3);
            if (rows == 0)
            {
                continue;
            }

            using var pin = new RowPin(table.Table.Rows!);
            var column = (Column<float>)table.Table.Pin(pin).GetColumn(0);
            Assert.Equal((first, rows), (column.FirstRow, column.Length));
            Check(values.AsSpan(first, rows - first), column.GetTotalStats());
            CheckRange(values.AsSpan(first, rows - first), column.TryGetRange(out var low, out var high), low, high);
            var start = random.Next(first, rows);
            var end = random.Next(start, rows) + 1;
            CheckRange(values.AsSpan(start, end - start), column.TryGetRange(new RowRange(start, end), out low, out high), low, high);

            using var pyramid = pool.BuildPyramid(column);
            var answer = pyramid.GetMinMax(start, end - start);
            var numbers = values[start..end].Where(v => !float.IsNaN(v)).ToArray();
            Assert.Equal((numbers.Length, false), (answer.Count, answer.IsProvisional));
            if (numbers.Length > 0)
            {
                Assert.Equal((numbers.Min(), numbers.Max()), (answer.Min, answer.Max));
            }

            for (var i = 0; i < 40; i++)
            {
                var row = i == 0 ? first : random.Next(first, rows);
                Assert.Equal(values[row], column.GetValue(row));
            }

            var from = Math.Clamp((rows / Chunk * Chunk) - 50, first, rows);
            var differences = new double[Math.Min(100, rows - from)];
            column.ReadDifferences(differences, 0, from);
            Assert.Equal(values.AsSpan(from, differences.Length).ToArray().Select(v => (double)v), differences);
        }
    }

    /// <summary>
    /// The order is that of the rows kept: a row that breaks it makes them disordered until it is the first one kept or
    /// dropped, and a search finds the row a loop finds.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Non-decreasing doubles with a value below its neighbor, or NaN, at one or two rows: inside a chunk, at its first and
    ///   its last row. A capacity of 10,000 rows, or of a chunk and 5,000.
    ///
    /// Steps:
    /// - Append in batches of 3,777, one of them cut to end where the row at the break is the first kept; after each, read the order through a pin, that of the rows less the first 100, and, when
    ///   they are in order, search 5 values.
    ///
    /// Expected:
    /// - Each equals the loop's; the table was in order, out of it, and in order again. A NaN at the first row kept counts.
    /// - A pin taken before the break is committed still reads its own rows as in order after it.
    /// </remarks>
    [Theory]
    [InlineData(10_000, 20_000, -1, false)]
    [InlineData(10_000, 20_000, 24_000, true)]
    [InlineData(10_000, Chunk, -1, false)]
    [InlineData(10_000, Chunk - 1, Chunk, true)]
    [InlineData(Chunk + 5_000, 100_000, Chunk, false)]
    public void IsNonDecreasing_RowsOutOfOrder_CountOnlyWhileTheyAreKept(int capacity, int at, int second, bool nan)
    {
        var values = Enumerable.Range(0, Math.Max(at, second) + capacity + 20_000).Select(i => (double)(i / 3)).ToArray();
        foreach (var row in (int[])[at, second])
        {
            if (row >= 0)
            {
                values[row] = nan ? double.NaN : values[row] - 10;
            }
        }

        var random = new Random(3);
        using var table = AppendableTable.Create().Add<double>("x").KeepLatest(capacity).Build();
        var x = table.Table.Col<double>("x");
        List<bool> seen = [];
        for (var rows = 0; rows < values.Length; )
        {
            using var before = new RowPin(table.Table.Rows!);
            var older = (Column<double>)table.Table.Pin(before).GetColumn(0);
            var next = Math.Min(rows + 3_777, values.Length);

            // One count at which the row that broke the order is the first one kept.
            next = rows < at + capacity && next > at + capacity ? at + capacity : next;
            AppendableTableTests.Append(table, x, values.AsSpan(rows, next - rows));
            Assert.Equal(InOrder(values.AsSpan((int)older.FirstRow, (int)(rows - older.FirstRow))), older.IsNonDecreasing());
            rows = next;

            using var pin = new RowPin(table.Table.Rows!);
            var column = (Column<double>)table.Table.Pin(pin).GetColumn(0);
            var first = (int)column.FirstRow;
            var ordered = InOrder(values.AsSpan(first, rows - first));
            Assert.Equal((ordered, ordered), (column.IsNonDecreasing(), column.GetTotalStats().IsNonDecreasing));
            Assert.Equal(ordered, table.Table.GetColumn(0) is Column<double> live && live.IsNonDecreasing());
            var part = new RowRange(Math.Min(first + 100, rows), rows);
            Assert.True(column.TryIsNonDecreasing(part, out var partOrdered));
            Assert.Equal(InOrder(values.AsSpan((int)part.Start, rows - (int)part.Start)), partOrdered);
            if (seen.Count == 0 || seen[^1] != ordered)
            {
                seen.Add(ordered);
            }

            for (var i = 0; ordered && i < 5; i++)
            {
                var boundary = i == 0 ? values[first] : random.Next((int)values[first] - 5, (int)values[rows - 1] + 5) + 0.5;
                var expected = first;
                while (expected < rows && values[expected] < boundary)
                {
                    expected++;
                }

                Assert.Equal(expected, column.LowerBound(boundary, 0));
            }
        }

        Assert.Equal([true, false, true], seen);

        static bool InOrder(ReadOnlySpan<double> values)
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
    }

    /// <summary>
    /// An evenly spaced column's value belongs to the row's number: after rows are dropped, the range, the values, and the
    /// search are those of the rows kept, of doubles and of integers.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - x from 5 by 0.25 and t from 2^60 by 7, in a table that keeps 1,000 rows, of 5,000.
    ///
    /// Steps:
    /// - Read the range, the first and the last value, the value before the first, and the search of a value below the first,
    ///   of one inside, and of one past the last.
    ///
    /// Expected:
    /// - The range is that of rows 4,000 to 4,999. The dropped row throws. The searches answer 4,000, the row, and 5,000.
    /// </remarks>
    [Fact]
    public void Uniform_AfterRowsAreDropped_KeepsEachRowsValue()
    {
        const long Start = 1L << 60;
        using var table = AppendableTable.Create().AddUniform("x", 5, 0.25).AddUniformInteger("t", Start, 7).KeepLatest(1_000).Build();
        table.BeginAppend(5_000).Commit();
        var (x, t) = ((UniformColumn)table.Table.GetColumn(0), (UniformColumn)table.Table.GetColumn(1));
        Assert.True(x.TryGetRange(out var low, out var high));
        Assert.Equal((5 + (4_000 * 0.25), 5 + (4_999 * 0.25)), (low.Value, high.Value));
        Assert.True(t.TryGetRange(out low, out high));
        Assert.Equal((Start + (4_000 * 7), Start + (4_999 * 7)), (low.Integer, high.Integer));
        Assert.Equal((1_005.0, 5 + (4_999 * 0.25)), (x.GetValue(4_000), x.Last));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => x.GetValue(3_999));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => t.GetValue(0));
        Assert.Equal((4_000, 4_100, 5_000), (x.LowerBound(0, 0), x.LowerBound(1_030, 0), x.LowerBound(9_999, 0)));
        Assert.Equal((4_000, 4_001), (t.LowerBound(-1, Start), t.LowerBound(4_000.5 * 7, Start)));
    }

    /// <summary>
    /// A pin keeps the rows of its count, while the table goes on past them many times and waits for nothing; once it lets
    /// them go, their memory is used again.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps a chunk and 1,000 rows of ints, each the row's number; 2 chunks appended.
    ///
    /// Steps:
    /// - Pin the table; append 6 chunks more; read every value of the pin. Retain it and release it once; append a chunk; read
    ///   again. Release it for good, and append a row.
    ///
    /// Expected:
    /// - The pin's values are its rows' numbers both times. The memory is then the pin's 2 chunks and the table's 3 or fewer,
    ///   not the 9 appended; after the release, the table's, and a spare one.
    /// - A read of the dropped rows through a pin that no longer holds them throws.
    /// </remarks>
    [Fact]
    public void Pin_HeldAcrossDrops_KeepsItsRowsAndBoundsTheMemory()
    {
        using var table = AppendableTable.Create().Add<int>("y").KeepLatest(Chunk + 1_000).Build();
        var y = table.Table.Col<int>("y");
        var storage = ((Column<int>)table.Table.GetColumn(0)).Appended!;
        AppendNumbers(table, y, 2 * Chunk);
        var pin = new RowPin(table.Table.Rows!);
        var column = (Column<int>)table.Table.Pin(pin).GetColumn(0);
        AppendNumbers(table, y, 6 * Chunk);
        AssertNumbers(column);
        pin.Retain();
        pin.Release();
        AppendNumbers(table, y, Chunk);
        AssertNumbers(column);
        Assert.InRange(storage.ChunksAllocated, 4, 5);
        Assert.InRange(table.Table.Rows!.Kept!.ChunkCount, 4, 5);

        pin.Release();
        AppendNumbers(table, y, 1);
        Assert.InRange(storage.ChunksAllocated, 2, 4);
        Assert.InRange(table.Table.Rows.Kept.ChunkCount, 2, 3);
        _ = Assert.Throws<InvalidOperationException>(() => column.GetValue(2_000));
    }

    /// <summary>
    /// A table disposed while a pin still reads frees its memory with the pin's last release, not before; nothing can pin it
    /// after that.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps every row, or 1,000, of ints, each the row's number; 2 chunks appended; a pin.
    ///
    /// Steps:
    /// - Dispose the table; read every value of the pin; pin it again beside the first and release that one. Release the first.
    ///
    /// Expected:
    /// - The pin's values are its rows' numbers. After its release a new pin throws ObjectDisposedException, and the memory is
    ///   freed: the chunks have none.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dispose_BesideAPin_FreesWithItsRelease(bool drops)
    {
        var builder = AppendableTable.Create().Add<int>("y");
        var table = (drops ? builder.KeepLatest(1_000) : builder).Build();
        AppendNumbers(table, table.Table.Col<int>("y"), 2 * Chunk);
        var pin = new RowPin(table.Table.Rows!);
        var column = (Column<int>)table.Table.Pin(pin).GetColumn(0);
        table.Dispose();
        AssertNumbers(column);
        new RowPin(table.Table.Rows!).Release();
        AssertNumbers(column);

        pin.Release();
        _ = Assert.Throws<ObjectDisposedException>(() => new RowPin(table.Table.Rows!));
        _ = Assert.ThrowsAny<InvalidOperationException>(() => column.GetChunk(1).Length);
    }

    /// <summary>
    /// The memory of a chunk is used for the next one: a table that only wraps allocates no more.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps 100,000 rows, filled past 2 chunks.
    ///
    /// Steps:
    /// - Append 8 chunks more in batches of 100,000 rows, noting the address of the newest chunk's values.
    ///
    /// Expected:
    /// - At most 2 chunks are allocated at any time, and the addresses are of 2 places.
    /// </remarks>
    [Fact]
    public unsafe void Append_Wrapping_UsesTheSameMemory()
    {
        using var table = AppendableTable.Create().Add<int>("y").KeepLatest(100_000).Build();
        var y = table.Table.Col<int>("y");
        var storage = ((Column<int>)table.Table.GetColumn(0)).Appended!;
        AppendNumbers(table, y, 2 * Chunk, 100_000);
        HashSet<nint> places = [];
        while (table.Length < 10L * Chunk)
        {
            AppendNumbers(table, y, 100_000, 100_000);
            Assert.InRange(storage.ChunksAllocated, 1, 2);
            using var pin = new RowPin(table.Table.Rows!);
            var values = ((Column<int>)table.Table.Pin(pin).GetColumn(0)).GetChunk((int)((table.Length - 1) >> Column.ChunkShift));

            // The pin holds the chunk while its address is taken; only the address is kept.
            fixed (int* first = values)
            {
                _ = places.Add((nint)first);
            }
        }

        Assert.Equal(2, places.Count);
    }

    /// <summary>
    /// A reader and the writer never have the same chunk: a chunk the writer took is refused to every reader after, and one a
    /// reader holds is not taken.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The holds of a table alone, without columns, that keeps one chunk of rows: the writer takes a chunk at every count,
    ///   which is as often as it can meet the readers.
    ///
    /// Steps:
    /// - For 400,000 chunks the writer adds the next, publishes the count, and takes every chunk it may, marking it. Two readers
    ///   hold the chunks of the newest count, and look at the marks twice before they let them go.
    ///
    /// Expected:
    /// - No reader sees a mark on a chunk it holds. Both held chunks, and at the end the writer has taken all but the newest.
    /// </remarks>
    [Fact]
    public async Task TryHold_BesideTheWriter_NeverHoldsAChunkItTook()
    {
        const int Chunks = 400_000;
        var kept = new KeptRows(Chunk);
        var taken = new bool[Chunks];
        var count = 0L;
        var wrong = 0;
        Task[] readers = [Reader(), Reader()];
        for (var chunk = 0; chunk < Chunks; chunk++)
        {
            kept.Reserve((chunk + 1L) * Chunk);
            Volatile.Write(ref count, (chunk + 1L) * Chunk);
            Free();
        }

        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Free();
        Assert.Equal(0, wrong);
        Assert.Equal(Chunks - 1, taken.Count(t => t));

        Task Reader() => Task.Factory.StartNew(Read, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        void Free()
        {
            while (kept.TryFree(count, out var chunk))
            {
                Volatile.Write(ref taken[chunk], true);
            }
        }

        void Read()
        {
            var holds = 0;
            for (var seen = 0L; seen < (long)Chunks * Chunk; )
            {
                seen = Volatile.Read(ref count);
                var (low, high) = kept.ChunksOf(seen);
                if (low == high || !kept.TryHold(low, high, 0, 0))
                {
                    continue;
                }

                holds++;
                for (var look = 0; look < 2; look++)
                {
                    for (var chunk = low; chunk < high; chunk++)
                    {
                        if (Volatile.Read(ref taken[chunk]))
                        {
                            _ = Interlocked.Increment(ref wrong);
                        }
                    }

                    Thread.SpinWait(20);
                }

                kept.Drop(low, high, 0, 0);
            }

            Assert.True(holds > 100, "the reader held chunks");
        }
    }

    /// <summary>
    /// Readers on other threads find, through a pin at the newest rows, exactly the rows kept at its count, however fast the
    /// writer drops chunks and uses their memory again.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps 1,500,000 ints, each the row's number; 24 chunks to append in batches of up to 99,999 rows on a
    ///   thread of its own, which waits for a read to end every 8 batches. Two readers move one pin each; a third takes a new
    ///   pin each time and holds it while others go on.
    ///
    /// Steps:
    /// - Until the writer ends, each reader checks the statistics of its rows, and every value of them, and the third also
    ///   reads live values and statistics.
    ///
    /// Expected:
    /// - The least and the first are the first row kept, the greatest and the last the count less 1, and each value is its
    ///   row's number. A live read of a row dropped meanwhile throws ArgumentOutOfRangeException and nothing else.
    /// - No thread threw; each reader saw 10 counts or more. After all, the memory is the table's own.
    /// </remarks>
    [Fact]
    public void Append_BesideReaders_TheyFindTheRowsKept()
    {
        const long Total = 24L * Chunk;
        const int Capacity = 1_500_000;
        using var table = AppendableTable.Create().AddUniform("x", 0, 1).Add<int>("y").KeepLatest(Capacity).Build();
        var y = table.Table.Col<int>("y");
        var live = (Column<int>)table.Table.GetColumn(1);
        ConcurrentQueue<Exception> errors = [];
        var reads = 0;
        Thread[] readers = [Start(() => Read(moves: true)), Start(() => Read(moves: true)), Start(() => Read(moves: false))];
        var writer = Start(() =>
        {
            var random = new Random(5);
            for (var batch = 0; table.Length < Total && errors.IsEmpty; batch++)
            {
                if (batch % 8 == 7)
                {
                    var before = Volatile.Read(ref reads);
                    Eventually.True(() => Volatile.Read(ref reads) > before || !errors.IsEmpty, "a read");
                }

                AppendNumbers(table, y, (int)Math.Min(random.Next(1, 100_000), Total - table.Length));
            }
        });
        Assert.True(writer.Join(TimeSpan.FromSeconds(120)), "the writer ended");
        Assert.All(readers, r => Assert.True(r.Join(TimeSpan.FromSeconds(60)), "a reader ended"));
        Assert.Empty(errors);
        Assert.Equal(Total, table.Length);
        AppendNumbers(table, y, 1);
        Assert.InRange(table.Table.Rows!.Kept!.ChunkCount, 2, 3);

        void Read(bool moves)
        {
            var random = new Random(moves ? 1 : 2);
            var counts = 0;
            var pin = new RowPin(table.Table.Rows!);
            for (var seen = -1L; seen < Total && errors.IsEmpty; )
            {
                if (moves)
                {
                    _ = pin.MoveToNewest(table.Table.Rows!);
                }
                else
                {
                    pin.Release();
                    pin = new RowPin(table.Table.Rows!);
                }

                if (pin.Count == seen || pin.Count == 0)
                {
                    continue;
                }

                (seen, counts) = (pin.Count, counts + 1);
                var column = (Column<int>)table.Table.Pin(pin).GetColumn(1);
                var first = (int)Math.Max(0, seen - Capacity);
                var stats = column.GetTotalStats();
                Assert.Equal(
                    (first, (int)seen - 1, first, (int)seen - 1, true),
                    (stats.Min, stats.Max, stats.First, stats.Last, stats.IsNonDecreasing)
                );
                AssertNumbers(column);
                if (!moves)
                {
                    var row = random.NextInt64(first, seen);
                    try
                    {
                        Assert.Equal((int)row, live.GetValue(row));
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        Assert.True(row < table.FirstRow, "a row that is kept was refused");
                    }

                    Assert.True(live.GetTotalStats().Min >= first);
                }

                _ = Interlocked.Increment(ref reads);
            }

            pin.Release();
            Assert.True(counts >= 10 || !errors.IsEmpty, $"a reader saw {counts} counts");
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
                    errors.Enqueue(exception);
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
    /// An append given up leaves the rows kept as they were, whatever chunks it took, and the next one goes on from them.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps 10,000 rows of ints, each the row's number, with 5,000 rows; a pin of them.
    ///
    /// Steps:
    /// - Write 3 chunks of rows out of order and dispose of the append. Append 20,000 rows.
    ///
    /// Expected:
    /// - After the first, rows 0 to 4,999, in order. After the second, rows 15,000 to 24,999, in order: no chunk of the first is
    ///   among them. The pin still reads its rows.
    /// </remarks>
    [Fact]
    public void Dispose_WithoutCommit_LeavesTheRowsKept()
    {
        using var table = AppendableTable.Create().Add<int>("y").KeepLatest(10_000).Build();
        var y = table.Table.Col<int>("y");
        var live = (Column<int>)table.Table.GetColumn(0);
        AppendNumbers(table, y, 5_000);
        using var pin = new RowPin(table.Table.Rows!);
        using (var batch = table.BeginAppend(3 * Chunk))
        {
            var down = new int[3 * Chunk];
            for (var i = 0; i < down.Length; i++)
            {
                down[i] = -i;
            }

            batch.Write(y, down);
        }

        Assert.Equal((0L, 5_000L, true), (table.FirstRow, table.Length, live.IsNonDecreasing()));
        Assert.Equal((0, 4_999), (live.GetTotalStats().Min, live.GetTotalStats().Max));
        AppendNumbers(table, y, 20_000);
        Assert.Equal((15_000L, 25_000L, true), (table.FirstRow, table.Length, live.IsNonDecreasing()));
        Assert.Equal((15_000, 24_999, 10_000L), (live.GetTotalStats().Min, live.GetTotalStats().Max, live.GetTotalStats().Count));
        AssertNumbers((Column<int>)table.Table.Pin(pin).GetColumn(0));
    }

    /// <summary>
    /// The table's own columns give values and statistics of the rows kept, and refuse what would go on reading memory after
    /// the call.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps 100 rows of ints, each the row's number, of 250; and builders.
    ///
    /// Steps:
    /// - Read GetValue at the first row kept and the one before, GetStats, GetTotalStats, GetChunk; build a pyramid; search
    ///   the column, and extract M4 over it beside a fixed column of as many rows. Keep 0
    ///   rows; call KeepLatest after Build.
    ///
    /// Expected:
    /// - The values and statistics are those of rows 150 to 249. The dropped row, GetChunk, the pyramid, and the builder's
    ///   calls throw what the members' documentation names.
    /// </remarks>
    [Fact]
    public void LiveColumn_GivesValuesAndNoMemory()
    {
        using var pool = new PlotWorkerPool(1);
        using var table = AppendableTable.Create().Add<int>("y").KeepLatest(100).Build();
        AppendNumbers(table, table.Table.Col<int>("y"), 250);
        var live = (Column<int>)table.Table.GetColumn(0);
        Assert.Equal((150L, 250L), (live.FirstRow, table.Table.FirstRow + 100));
        Assert.Equal((150, 249), (live.GetValue(150), live.GetValue(249)));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => live.GetValue(149));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => live.GetValue(250));
        Assert.Equal((150, 249, 100L), (live.GetStats(0).Min, live.GetStats(0).Max, live.GetTotalStats().Count));
        _ = Assert.Throws<InvalidOperationException>(() => live.GetChunk(0).Length);
        _ = Assert.Throws<InvalidOperationException>(() => pool.BuildPyramid(live));
        _ = Assert.Throws<InvalidOperationException>(() => live.LowerBound(200, 0));
        using var fixedColumn = Column.Wrap(new float[250]);
        using var pyramid = pool.BuildPyramid(fixedColumn);
        _ = Assert.Throws<InvalidOperationException>(() => M4.Extract(live, pyramid, default, [0.0, 250.0], new M4Point[8]));

        _ = Assert.Throws<ArgumentOutOfRangeException>(() => AppendableTable.Create().KeepLatest(0));
        var builder = AppendableTable.Create().Add<int>("y");
        using var all = builder.Build();
        _ = Assert.Throws<InvalidOperationException>(() => builder.KeepLatest(5));
        Assert.Equal(0, all.FirstRow);
    }

    /// <summary>An append inside a chunk and a pin that moves with it allocate nothing, though rows are dropped.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A table that keeps 5,000 rows of two float columns, full; a pin.
    ///
    /// Steps:
    /// - Append 1,000 rows and move the pin to them, measured after 10 times.
    ///
    /// Expected:
    /// - 0 bytes on the thread, and the pin has the last rows.
    /// </remarks>
    [Fact]
    public void Append_InsideAChunkWithAPinThatFollows_AllocatesNothing()
    {
        using var table = AppendableTable.Create().Add<float>("a").Add<float>("b").KeepLatest(5_000).Build();
        var (a, b) = (table.Table.Col<float>("a"), table.Table.Col<float>("b"));
        var values = new float[1_000];
        using var pin = new RowPin(table.Table.Rows!);
        PerformanceAssert.DoesNotAllocate(
            () =>
            {
                using var batch = table.BeginAppend(values.Length);
                batch.Write(a, values);
                batch.Write(b, values);
                batch.Commit();
                _ = pin.MoveToNewest(table.Table.Rows!);
            },
            warmUps: 10
        );
        Assert.Equal((6_000L, 11_000L), (pin.First, pin.Count));
    }

    /// <summary>Appends rows of ints whose values are the rows' numbers, in batches.</summary>
    private static void AppendNumbers(AppendableTable table, ColumnRef<int> column, int count, int batch = 1 << 19)
    {
        var values = new int[Math.Min(count, batch)];
        for (var end = table.Length + count; table.Length < end; )
        {
            var part = values.AsSpan(0, (int)Math.Min(values.Length, end - table.Length));
            for (var i = 0; i < part.Length; i++)
            {
                part[i] = (int)table.Length + i;
            }

            AppendableTableTests.Append<int>(table, column, part);
        }
    }

    /// <summary>Checks that every value a pinned column keeps is its row's number.</summary>
    private static void AssertNumbers(Column<int> column)
    {
        for (var row = column.FirstRow; row < column.Length; )
        {
            var chunk = column.GetChunk((int)(row >> Column.ChunkShift));
            for (var at = (int)(row & (Chunk - 1)); at < chunk.Length; at++, row++)
            {
                if (chunk[at] != row)
                {
                    Assert.Fail($"Row {row} holds {chunk[at]}.");
                }
            }
        }
    }

    private static float[] Values(int length, Random random)
    {
        var values = new float[length];
        for (var i = 0; i < length; i++)
        {
            // The waves shrink, so that the rows dropped hold the extremes.
            values[i] = random.Next(100) == 0 ? float.NaN : (float)(Math.Sin(i * 0.001) * length / (i + 1.0)) + random.NextSingle();
        }

        return values;
    }

    private static void Check(ReadOnlySpan<float> values, in ChunkStats<float> stats)
    {
        var (count, sum, magnitude) = (0L, 0.0, 0.0);
        var (min, max) = (float.PositiveInfinity, float.NegativeInfinity);
        foreach (var value in values)
        {
            if (!float.IsNaN(value))
            {
                (count, sum, magnitude) = (count + 1, sum + value, magnitude + Math.Abs(value));
                (min, max) = (Math.Min(min, value), Math.Max(max, value));
            }
        }

        Assert.Equal((count, values.Length - count), (stats.Count, stats.NaNCount));
        Assert.InRange(stats.Sum, sum - (1e-9 * magnitude), sum + (1e-9 * magnitude));
        Assert.Equal((values[0], values[^1]), (stats.First, stats.Last));
        if (count > 0)
        {
            Assert.Equal((min, max), (stats.Min, stats.Max));
        }
    }

    private static void CheckRange(ReadOnlySpan<float> values, bool found, ScaleEnd low, ScaleEnd high)
    {
        var numbers = values.ToArray().Where(v => !float.IsNaN(v)).ToArray();
        Assert.Equal(numbers.Length > 0, found);
        if (found)
        {
            Assert.Equal(((double)numbers.Min(), (double)numbers.Max()), (low.Value, high.Value));
        }
    }
}
