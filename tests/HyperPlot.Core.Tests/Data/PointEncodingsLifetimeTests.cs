namespace HyperPlot.Tests;

/// <summary>
/// What becomes of the encodings of a layer's points when a value or a scale changes, a build is stopped or fails, and the
/// encodings, the index, or the pool is disposed (design §5.5.2 "行 R3d2 のエンコードの列", §3.4 "状態と公開").
/// </summary>
public sealed class PointEncodingsLifetimeTests
{
    private const int Count = 5_000;
    private const int Watchdog = 30_000;

    /// <summary>A changed value makes the encodings again, and not the index; the codes of the replaced snapshot are used again.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The complete encodings of 5,000 points by a column whose row i holds i / 5,000, and a borrowed snapshot.
    ///
    /// Steps:
    /// - Set the value of row 17 to 1 and invalidate it; wait for the encodings; read the code of the row, and the one of the
    ///   snapshot borrowed before. Release that one and wait until its codes are given back.
    /// - Set the value to 0, wait, and read again.
    ///
    /// Expected:
    /// - The new snapshot has the color of 1, and the borrowed one keeps the color it had and says it is provisional. The
    ///   index has the version it had.
    /// - Two blocks of codes were asked for: the first build's, and the second's while the first was borrowed. The third
    ///   build asks for none, and the row has the color of 0.
    /// </remarks>
    [Fact]
    public void Acquire_AfterAValueChanged_MakesOnlyTheEncodingsAgain()
    {
        var values = Values();
        using var column = Column.Wrap(values);
        using var rig = Rig();
        var made = rig.Build(new PointEncodingInput(column, null, Map()));
        var version = rig.Index.Version;
        var place = Array.IndexOf(PointEncodingsTests.RowsOf(rig.Points), 17);
        var before = made.Acquire();
        var old = before.Read(place, 1)[0];
        Assert.Equal(0, PointCode.ColorOf(old, reverse: false));

        values[17] = 1;
        column.Invalidate(17, 1);
        Assert.True(before.IsProvisional);
        Eventually.Completes(made.WhenComplete());
        var after = made.Acquire();
        Assert.NotSame(before, after);
        Assert.False(after.IsProvisional);
        Assert.Equal(255, PointCode.ColorOf(after.Read(place, 1)[0], reverse: false));
        Assert.Equal(old, before.Read(place, 1)[0]);
        Assert.Equal(version, rig.Index.Version);
        Assert.Equal(2, rig.Allocator.Requests.Length);
        Assert.All(rig.Allocator.Requests, request => Assert.Equal((Count, 4), (request.Capacity, request.ValueWidths.Single())));

        after.Release();
        before.Release();
        Eventually.True(() => made.HasSpare, "the codes of the replaced snapshot");
        values[17] = 0;
        column.Invalidate(17, 1);
        Eventually.Completes(made.WhenComplete());
        var last = made.Acquire();
        Assert.Equal(0, PointCode.ColorOf(last.Read(place, 1)[0], reverse: false));
        last.Release();
        Assert.Equal(2, rig.Allocator.Requests.Length);
    }

    /// <summary>Another scale makes the encodings again; the same one does not, and one for other columns is refused.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The complete encodings of 5,000 points by a color over the domain 0 to 1.
    ///
    /// Steps:
    /// - Set an equal map; then one over the domain 0 to 2, and wait; then one with a size scale.
    ///
    /// Expected:
    /// - The equal map leaves the encodings complete at their version.
    /// - The new one gives each point the color of half its value, and the snapshot says which map it was made with.
    /// - The last call throws ArgumentException.
    /// </remarks>
    [Fact]
    public void SetMap_ToAnotherScale_MakesTheEncodingsAgain()
    {
        var values = Values();
        using var column = Column.Wrap(values);
        using var rig = Rig();
        var made = rig.Build(new PointEncodingInput(column, null, Map()));
        var version = made.Version;
        made.SetMap(Map());
        Assert.True(made.IsComplete);
        Assert.Equal(version, made.Version);

        var wider = PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), 0, 2), null);
        made.SetMap(wider);
        Assert.False(made.IsComplete);
        Eventually.Completes(made.WhenComplete());
        var snapshot = made.Acquire();
        Assert.Equal(wider, snapshot.Map);
        var rows = PointEncodingsTests.RowsOf(rig.Points);
        var codes = PointEncodingsTests.CodesOf(snapshot, Count);
        for (var i = 0; i < Count; i++)
        {
            Assert.Equal((int)(values[rows[i]] * 128), PointCode.ColorOf(codes[i], reverse: false));
        }

        snapshot.Release();
        var other = PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), 0, 2), EncodingRig.SizesOf(Scale.Size(), 0, 1));
        Assert.Throws<ArgumentException>(() => made.SetMap(other));
    }

    /// <summary>A scale set while a build starts is the scale of the complete encodings: none is lost between the map and its version.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The complete encodings of 5,000 points, and two maps.
    ///
    /// Steps:
    /// - 1,000 times: set the one map and ask for the snapshot, so that a worker starts a build; after 0 to 50 µs, by turns,
    ///   set the other map; wait for the encodings.
    ///
    /// Expected:
    /// - The snapshot has the other map each time.
    /// </remarks>
    [Fact]
    public void SetMap_WhileABuildStarts_IsNeverLost()
    {
        using var column = Column.Wrap(Values());
        using var rig = Rig();
        var (first, second) = (Map(), PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), 0, 2), null));
        var made = rig.Build(new PointEncodingInput(column, null, first));
        for (var i = 0; i < 1_000; i++)
        {
            made.SetMap(first);
            made.Acquire().Release();
            var began = TimeProvider.System.GetTimestamp();
            while (TimeProvider.System.GetElapsedTime(began) < TimeSpan.FromMicroseconds(i % 51))
            {
                Thread.SpinWait(1);
            }

            made.SetMap(second);
            Eventually.Completes(made.WhenComplete());
            var snapshot = made.Acquire();
            Assert.Equal(second, snapshot.Map);
            snapshot.Release();
        }
    }

    /// <summary>A value that changes while the codes are written, or between the codes and the means, is there when the encodings are complete.</summary>
    /// <remarks>
    /// Preconditions:
    /// - One worker, held at the end of the first unit of codes, or at the single job after the last one.
    ///
    /// Steps:
    /// - While the worker stands there, set every value to 0.75, but row 5 to NaN, and invalidate the column. Let the worker
    ///   go and wait for the encodings.
    ///
    /// Expected:
    /// - Two builds ran. Every point has the color 192, but row 5's is not drawn, and the mean over every point is 0.75.
    /// </remarks>
    [Theory]
    [InlineData((int)PointEncodingJob.Write)]
    [InlineData((int)PointEncodingJob.EndWrite)]
    public void Build_WhenAValueChangesDuringIt_RunsAgain(int at)
    {
        var values = Values();
        using var column = Column.Wrap(values);
        using var rig = Rig(workers: 1);
        using var stop = new Stop((PointEncodingJob)at);
        var made = rig.Start(new PointEncodingInput(column, null, Map()), EncodingRig.Small with { JobEnded = stop.OnJobEnded });
        stop.WaitForWorker();
        Array.Fill(values, 0.75);
        values[5] = double.NaN;
        column.Invalidate(0, Count);
        stop.Release();
        Eventually.Completes(made.WhenComplete());

        Assert.Equal(2, stop.CountOf(PointEncodingJob.Publish));
        var snapshot = made.Acquire();
        Assert.False(snapshot.IsProvisional);
        Assert.Equal(Count - 1, snapshot.DrawnCount);
        var rows = PointEncodingsTests.RowsOf(rig.Points);
        var codes = PointEncodingsTests.CodesOf(snapshot, Count);
        for (var i = 0; i < Count; i++)
        {
            Assert.Equal(rows[i] == 5 ? 0U : (1U << 16) | (1U << 8) | 192, codes[i]);
        }

        Assert.True(snapshot.Means!.TryGetTile(0, 0, out var root));
        var (sum, count) = (0.0, 0UL);
        for (var bin = 0; bin < MeanTiles.BinCount; bin++)
        {
            var (x, y) = (bin % MeanTiles.Side, bin / MeanTiles.Side);
            count += root.CountAt(x, y);
            sum += root.CountAt(x, y) == 0 ? 0 : root.MeanAt(x, y) * root.CountAt(x, y);
        }

        Assert.Equal((ulong)Count - 1, count);
        Assert.Equal(0.75, sum / count, 1e-6);
        snapshot.Release();
    }

    /// <summary>Encodings disposed in the middle of a build stop it, publish nothing, and free the codes and the index's snapshot.</summary>
    /// <remarks>
    /// Preconditions:
    /// - One worker, held at the end of a unit of codes, of the single job after them, or of a unit of the means.
    ///
    /// Steps:
    /// - Dispose the encodings on another thread, let the worker go, and wait for the disposal. Then dispose the index and
    ///   release its snapshot.
    ///
    /// Expected:
    /// - The completion ends with ObjectDisposedException, and so does Acquire. No publishing job ran.
    /// - The one block of codes that was asked for is freed, and the snapshot of the index too, once the test released it.
    /// </remarks>
    [Theory]
    [InlineData((int)PointEncodingJob.Write)]
    [InlineData((int)PointEncodingJob.EndWrite)]
    [InlineData((int)PointEncodingJob.Means)]
    public void Dispose_DuringABuild_StopsItAndFreesTheCodes(int at)
    {
        using var column = Column.Wrap(Values());
        var rig = Rig(workers: 1);
        var points = rig.Points;
        using var stop = new Stop((PointEncodingJob)at);
        var made = rig.Start(new PointEncodingInput(column, null, Map()), EncodingRig.Small with { JobEnded = stop.OnJobEnded });
        stop.WaitForWorker();
        var disposing = Task.Run(made.Dispose, TestContext.Current.CancellationToken);
        Eventually.True(() => made.State == SpatialIndexState.Disposed, "the state of the disposal");
        stop.Release();
        Eventually.Completes(disposing);

        Assert.IsType<ObjectDisposedException>(Eventually.Faults(made.Completion));
        Assert.Throws<ObjectDisposedException>(made.Acquire);
        Assert.Equal(0, stop.CountOf(PointEncodingJob.Publish));
        Assert.True(Assert.Single(rig.Allocator.Requests).Copy!.IsDisposed);
        Assert.False(points.IsFreed);
        rig.Dispose();
        Assert.True(points.IsFreed);
    }

    /// <summary>A borrowed snapshot is readable after the encodings and the index are disposed, and its release frees everything.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The complete encodings of 5,000 points, whose snapshot the test borrows, and a second build before it, so that the
    ///   encodings also keep a spare block of codes.
    ///
    /// Steps:
    /// - Dispose the encodings, their pool, and the index with its pool. Read the codes and a tile. Release the snapshot.
    ///
    /// Expected:
    /// - The codes are those from before the disposal, and the tile of the root counts every point: the snapshot still borrows
    ///   the density tiles.
    /// - After the release, every block of codes and the snapshot of the index are freed.
    /// </remarks>
    [Fact]
    public void Release_AfterTheDisposal_FreesTheCodesAndTheIndexsSnapshot()
    {
        using var column = Column.Wrap(Values());
        var rig = Rig();
        var points = rig.Points;
        var made = rig.Build(new PointEncodingInput(column, null, Map()));
        column.Invalidate(0, 1);
        Eventually.Completes(made.WhenComplete());
        Eventually.True(() => made.HasSpare, "the codes of the first build");
        var snapshot = made.Acquire();
        var codes = PointEncodingsTests.CodesOf(snapshot, Count);
        rig.Dispose();

        Assert.False(points.IsFreed);
        Assert.Equal(codes, PointEncodingsTests.CodesOf(snapshot, Count));
        Assert.True(snapshot.Means!.TryGetTile(0, 0, out var root));
        var count = 0UL;
        for (var bin = 0; bin < MeanTiles.BinCount; bin++)
        {
            count += root.CountAt(bin % MeanTiles.Side, bin / MeanTiles.Side);
        }

        Assert.Equal((ulong)Count, count);
        snapshot.Release();
        Assert.True(snapshot.IsFreed);
        Assert.True(points.IsFreed);
        Assert.Equal(2, rig.Allocator.Requests.Length);
        Assert.All(rig.Allocator.Requests, request => Assert.True(request.Copy!.IsDisposed));
    }

    /// <summary>A read that throws ends the build with its exception, and a change of the column builds again.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A color column whose reads throw on a worker.
    ///
    /// Steps:
    /// - Start the encodings and wait for their completion. Let the reads pass, invalidate the column, and wait.
    ///
    /// Expected:
    /// - The completion and Fault have the exception of the read, Acquire lends a snapshot that holds nothing and refuses to
    ///   read, and the codes of the failed build are freed.
    /// - The second build is complete, and Fault keeps the exception.
    /// </remarks>
    [Fact]
    public void Build_WhenAReadThrows_KeepsTheExceptionUntilAColumnChanges()
    {
        using var column = TestStorage<double>.MakeColumn(Values(), out var storage);
        storage.FailOn(0, fail: true);
        using var rig = Rig();
        var made = rig.Start(new PointEncodingInput(column, null, Map()));
        var exception = Assert.IsType<IOException>(Eventually.Faults(made.Completion));
        Assert.Same(exception, made.Fault);
        var empty = made.Acquire();
        Assert.True(empty.IsProvisional);
        Assert.Null(empty.Means);
        Assert.Throws<InvalidOperationException>(() => empty.Read(0, 1).Length);
        empty.Release();
        Eventually.True(() => rig.Allocator.Requests.Single().Copy!.IsDisposed, "the codes of the failed build");

        storage.FailOn(0, fail: false);
        column.Invalidate(0, 1);
        Eventually.Completes(made.WhenComplete());
        Assert.Same(exception, made.Fault);
    }

    /// <summary>The codes go where the copy of the index is: a temporary file for memory-mapped x and y, which is gone at the end.</summary>
    /// <remarks>
    /// Preconditions:
    /// - x and y in memory-mapped files, a color in memory, and a folder of the test for the temporary files.
    ///
    /// Steps:
    /// - Make the index and the encodings with the folder, read the codes, and dispose everything.
    ///
    /// Expected:
    /// - One mapped block of 4 B a point was asked for, in the folder, and the colors are those of the rows.
    /// - The folder is empty after the block closed.
    /// </remarks>
    [Fact]
    public void Build_OverAMappedIndex_PutsTheCodesInATemporaryFile()
    {
        using var folder = new TempFolder();
        var (xs, ys) = SpatialData.Nested(Count, seed: 7);
        var (xPath, yPath) = (Path.Combine(folder.Path, "x"), Path.Combine(folder.Path, "y"));
        File.WriteAllBytes(xPath, System.Runtime.InteropServices.MemoryMarshal.AsBytes<double>(xs).ToArray());
        File.WriteAllBytes(yPath, System.Runtime.InteropServices.MemoryMarshal.AsBytes<double>(ys).ToArray());
        var values = Values();
        var allocator = new RecordingCopyAllocator();
        using (var column = Column.Wrap(values))
        using (
            var built = SpatialBuilt.Over(
                Column.MapFile<double>(xPath),
                Column.MapFile<double>(yPath),
                new SpatialIndexInput { Rows = RowRange.All, TempFolder = folder.Path }
            )
        )
        using (var pool = new PlotWorkerPool(2))
        using (var made = pool.BuildPointEncodings(built.Snapshot, new PointEncodingInput(column, null, Map()), EncodingRig.Small, allocator))
        {
            Eventually.Completes(made.Completion);
            var request = Assert.Single(allocator.Requests);
            Assert.True(request.Mapped);
            Assert.Equal(folder.Path, request.TempFolder);
            Assert.True(request.Copy!.IsMapped);
            var snapshot = made.Acquire();
            Assert.Equal(Count * 4, snapshot.CodeBytes);
            var rows = PointEncodingsTests.RowsOf(built.Snapshot);
            var codes = PointEncodingsTests.CodesOf(snapshot, Count);
            Assert.All(Enumerable.Range(0, Count), i => Assert.Equal((int)(values[rows[i]] * 256), PointCode.ColorOf(codes[i], reverse: false)));
            snapshot.Release();
        }

        Eventually.Completes(allocator.Requests[0].Copy!.Closed);
        Eventually.True(() => Directory.GetFiles(folder.Path).Length == 2, "the end of the temporary files");
    }

    /// <summary>A pool that is disposed ends a wait for the encodings, and one disposed before refuses them.</summary>
    /// <remarks>
    /// Preconditions:
    /// - One worker, held at the end of a unit of codes.
    ///
    /// Steps:
    /// - Dispose the pool on another thread, let the worker go, and ask the disposed pool for encodings.
    ///
    /// Expected:
    /// - The completion ends with ObjectDisposedException, the codes are freed, and the second request throws
    ///   ObjectDisposedException without keeping the index's snapshot.
    /// </remarks>
    [Fact]
    public void Dispose_OfThePool_EndsTheBuild()
    {
        using var column = Column.Wrap(Values());
        var rig = Rig(workers: 1);
        var points = rig.Points;
        using var stop = new Stop(PointEncodingJob.Write);
        var made = rig.Start(new PointEncodingInput(column, null, Map()), EncodingRig.Small with { JobEnded = stop.OnJobEnded });
        stop.WaitForWorker();
        var disposing = Task.Run(rig.Pool.Dispose, TestContext.Current.CancellationToken);
        Eventually.True(() => rig.Pool.IsDisposed, "the flag of the disposed pool");
        stop.Release();
        Eventually.Completes(disposing);
        Assert.IsType<ObjectDisposedException>(Eventually.Faults(made.Completion));
        Assert.True(Assert.Single(rig.Allocator.Requests).Copy!.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => rig.Start(new PointEncodingInput(column, null, Map())));
        rig.Dispose();
        Assert.True(points.IsFreed);
    }

    private static double[] Values() => [.. Enumerable.Range(0, Count).Select(i => (double)i / Count)];

    private static PointEncodingMap Map() => PointEncodingMap.Of(EncodingRig.ColorsOf(Scale.Sequential(), 0, 1), null);

    private static EncodingRig Rig(int workers = 3)
    {
        var (xs, ys) = SpatialData.Nested(Count, seed: 7);
        return new EncodingRig(xs, ys, workers);
    }

    // Holds the first worker that ends a job of a kind until its release, and counts the jobs that ended.
    private sealed class Stop(PointEncodingJob at) : IDisposable
    {
        private readonly ManualResetEventSlim _entered = new();
        private readonly ManualResetEventSlim _released = new();
        private readonly int[] _ended = new int[Enum.GetValues<PointEncodingJob>().Length];

        public int CountOf(PointEncodingJob job) => Volatile.Read(ref _ended[(int)job]);

        public void OnJobEnded(PointEncodingJob job, long ticks)
        {
            Interlocked.Increment(ref _ended[(int)job]);
            if (job == at && !_entered.IsSet)
            {
                _entered.Set();
                _released.Wait(Watchdog);
            }
        }

        public void WaitForWorker() => Assert.True(_entered.Wait(Watchdog), "No worker reached the hold within the watchdog.");

        public void Release() => _released.Set();

        public void Dispose()
        {
            _entered.Dispose();
            _released.Dispose();
        }
    }
}
