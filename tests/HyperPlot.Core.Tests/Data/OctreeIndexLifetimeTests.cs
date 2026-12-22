namespace HyperPlot.Tests;

/// <summary>The states of an octree: its rebuilds, its failures, and its disposal (design §3.4 "状態と公開", §13.3, row K2).</summary>
[Collection("Large data")]
public sealed class OctreeIndexLifetimeTests
{
    private const int Watchdog = 30_000;

    /// <summary>Until the first build ends, a borrowed snapshot holds nothing and says so.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 3,000 seeded points; the build stands still at the end of the counting.
    ///
    /// Steps:
    /// - Borrow the snapshot, ask it, let the build go, and borrow again.
    ///
    /// Expected:
    /// - The first is provisional and has no node, no choice of nodes, and no hit.
    /// - The second is another one, not provisional, with every point.
    /// </remarks>
    [Fact]
    public void Acquire_BeforeTheFirstBuildEnds_LendsASnapshotThatHoldsNothing()
    {
        using var rig = new Rig(OctreeJob.Table);
        rig.WaitForWorker();
        var early = rig.Index.Acquire();
        var view = OctreeScene.Of(rig.Data, "perspective").View;
        var selection = new OctreeSelection();
        selection.Begin(early, view);
        Assert.True(early.IsProvisional);
        Assert.False(early.IsFull);
        Assert.Equal((0, 0), (early.PointCount, early.Nodes.Length));
        Assert.True(selection.IsWhole);
        Assert.Null(new OctreeSearch().Find(early, view, 300, 200, 1_000));
        rig.Release();
        Eventually.Completes(rig.Index.Completion);
        var late = rig.Index.Acquire();
        Assert.NotSame(early, late);
        Assert.False(late.IsProvisional);
        Assert.Equal(rig.Data.Count, late.PointCount);
        early.Release();
        late.Release();
    }

    /// <summary>Disposing an octree at any stage of its build ends the build and frees its copy.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 3,000 seeded points; the build stands still at the end of a job of the stage.
    ///
    /// Steps:
    /// - Dispose the index on another thread, let the job go, and wait for the disposal.
    ///
    /// Expected:
    /// - The completion ends with ObjectDisposedException, the copy is freed, and Acquire throws.
    /// - The columns can be disposed then: no worker reads them.
    /// </remarks>
    [Theory]
    [InlineData("Allocate")]
    [InlineData("Range")]
    [InlineData("EndRange")]
    [InlineData("First")]
    [InlineData("Pass")]
    [InlineData("Table")]
    [InlineData("Write")]
    [InlineData("EndWrite")]
    [InlineData("Heads")]
    [InlineData("Compete")]
    [InlineData("Split")]
    public void Dispose_AtAStageOfTheBuild_EndsItAndFreesTheCopy(string stage)
    {
        using var rig = new Rig(Enum.Parse<OctreeJob>(stage));
        rig.WaitForWorker();
        var disposing = Task.Run(rig.Index.Dispose, TestContext.Current.CancellationToken);
        Eventually.True(() => rig.Index.State == SpatialIndexState.Disposed, "Dispose to set the state");
        rig.Release();
        Eventually.Completes(disposing);
        Assert.IsType<ObjectDisposedException>(Eventually.Faults(rig.Index.Completion));
        Eventually.True(() => Assert.Single(rig.Allocator.Requests).Copy!.IsDisposed, "the copy to be freed");
        Assert.Throws<ObjectDisposedException>(rig.Index.Acquire);
    }

    /// <summary>A column that changes while the octree is built, before or after its rows were placed, has it built again.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 3,000 seeded points in clusters; the build stands still at the end of the stage.
    ///
    /// Steps:
    /// - Mirror every x, make each tenth row's y NaN, call Invalidate, and let the build go.
    /// - Wait for the build again.
    ///
    /// Expected:
    /// - The first build does not fail. The snapshot at the end is not provisional, came from a second copy, and equals the
    ///   octree that is built from the new values at once.
    /// </remarks>
    [Theory]
    [InlineData("EndRange")]
    [InlineData("EndFirst")]
    [InlineData("Table")]
    [InlineData("EndWrite")]
    public void Invalidate_DuringTheBuild_BuildsAgain(string stage)
    {
        using var rig = new Rig(Enum.Parse<OctreeJob>(stage));
        rig.WaitForWorker();
        var data = rig.Data;
        for (var i = 0; i < data.Count; i++)
        {
            data.X[i] = 1 - data.X[i];
            data.Y[i] = i % 10 == 0 ? double.NaN : data.Y[i];
        }

        rig.Invalidate(0);
        rig.Invalidate(1);
        rig.Release();
        Eventually.Completes(rig.Index.WhenComplete());
        var snapshot = rig.Index.Acquire();
        Assert.Null(rig.Index.Fault);
        Assert.False(snapshot.IsProvisional);
        Assert.Equal(2, rig.Allocator.Requests.Length);
        Assert.Equal(300, snapshot.ExcludedCount);
        using var expected = OctreeBuilt.Of(data);
        Assert.Equal(expected.Snapshot.Nodes.ToArray(), snapshot.Nodes.ToArray());
        Assert.Equal(expected.Snapshot.Rows(0, 2_700).ToArray(), snapshot.Rows(0, 2_700).ToArray());
        snapshot.Release();
    }

    /// <summary>A change after the build has the old snapshot answer until the new one is made, and frees the old one after its last borrower.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The finished octree of 3,000 seeded points, with its snapshot borrowed.
    ///
    /// Steps:
    /// - Double every y, call Invalidate, wait for the rebuild, and give the old snapshot back.
    ///
    /// Expected:
    /// - The old snapshot is provisional after Invalidate and still has its points. The new one has the new range.
    /// - The old one is freed after its release and not before.
    /// </remarks>
    [Fact]
    public void Invalidate_AfterTheBuild_ReplacesTheSnapshot()
    {
        using var rig = new Rig(null);
        Eventually.Completes(rig.Index.Completion);
        var old = rig.Index.Acquire();
        for (var i = 0; i < rig.Data.Count; i++)
        {
            rig.Data.Y[i] *= 2;
        }

        rig.Invalidate(1);
        Assert.True(old.IsProvisional);
        Eventually.Completes(rig.Index.WhenComplete());
        var fresh = rig.Index.Acquire();
        Assert.NotSame(old, fresh);
        Assert.Equal((1, 2), (old.YRange.Upper, fresh.YRange.Upper));
        Assert.Equal(3_000, old.Rows(0, 3_000).ToArray().Distinct().Count());
        Assert.False(old.IsFreed);
        old.Release();
        Eventually.True(() => old.IsFreed, "the replaced snapshot to be freed");
        fresh.Release();
    }

    /// <summary>A build that throws sets the fault, frees its copy, and is tried again after a change.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 3,000 seeded points and a transform of x that throws.
    ///
    /// Steps:
    /// - Wait for the build; then stop the transform's throwing, invalidate a column, and wait again.
    ///
    /// Expected:
    /// - The completion and the fault have the transform's exception, and the copy is freed.
    /// - The second build ends with every point.
    /// </remarks>
    [Fact]
    public void Build_TransformThatThrows_SetsTheFaultAndIsTriedAgain()
    {
        var thrown = new InvalidOperationException("The scale of the test threw.");
        var scale = new ThrowingScale(thrown);
        using var rig = new Rig(null, scale);
        Assert.Same(thrown, Eventually.Faults(rig.Index.Completion));
        Assert.Same(thrown, rig.Index.Fault);
        Eventually.True(() => rig.Allocator.Requests[0].Copy!.IsDisposed, "the copy of the failed build to be freed");
        scale.Thrown = null;
        rig.Invalidate(0);
        Eventually.Completes(rig.Index.WhenComplete());
        Assert.True(rig.Index.IsComplete);
        var snapshot = rig.Index.Acquire();
        Assert.Equal(3_000, snapshot.PointCount);
        snapshot.Release();
    }

    /// <summary>The copy of memory-mapped columns goes to a temporary file, and the octree is that of the same arrays.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 3,000 seeded points, their x in a mapped file and the others in arrays.
    ///
    /// Steps:
    /// - Build the octree with a folder for the temporary file; then dispose it.
    ///
    /// Expected:
    /// - The copy is mapped, was asked for in the folder, and takes 16 bytes a point. Its points are those of the arrays.
    /// - After the disposal the folder is empty.
    /// </remarks>
    [Fact]
    public void Build_MappedColumn_PutsTheCopyInATemporaryFile()
    {
        using var folder = new TempFolder();
        using var plain = new Rig(null);
        Eventually.Completes(plain.Index.Completion);
        using var file = TempFile.Write<double>(plain.Data.X, 0);
        using var x = Column.MapFile<double>(file.Path);
        using var pool = new PlotWorkerPool(3);
        var allocator = new RecordingCopyAllocator();
        var input = OctreeBuilt.InputOf([x, plain.Columns[1], plain.Columns[2]]) with { TempFolder = folder.Path };
        using (var index = pool.BuildOctree(input, OctreeBuilt.Small, allocator))
        {
            Eventually.Completes(index.Completion);
            var (left, right) = (plain.Index.Acquire(), index.Acquire());
            Assert.Equal(left.Nodes.ToArray(), right.Nodes.ToArray());
            Assert.Equal(left.Positions(0, 3_000).ToArray(), right.Positions(0, 3_000).ToArray());
            left.Release();
            right.Release();
        }

        var request = Assert.Single(allocator.Requests);
        Assert.Equal((true, folder.Path), (request.Mapped, request.TempFolder));
        Assert.True(request.Copy!.IsMapped);
        Assert.InRange(request.Copy.ByteCount, 16 * 3_000, (16 * 3_000) + 128);
        Eventually.Completes(request.Copy.Closed);
        Assert.Empty(folder.CopyFiles());
    }

    /// <summary>An input that is not one is refused before a build starts.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A column of 10 rows, one of 9, and a uniform one of 2^32 + 1.
    ///
    /// Steps:
    /// - Ask for an octree with columns of two lengths, with rows that begin below 0, with more than 2^32 rows, with each
    ///   constant out of its range, and on a disposed pool.
    ///
    /// Expected:
    /// - ArgumentException, and ObjectDisposedException for the pool.
    /// </remarks>
    [Fact]
    public void BuildOctree_ArgumentsThatAreNotValid_Throw()
    {
        using var ten = Column.Wrap(new double[10]);
        using var nine = Column.Wrap(new double[9]);
        var many = Column.Uniform(0, 1, (1L << 32) + 1);
        using var pool = new PlotWorkerPool(1);
        var input = OctreeBuilt.InputOf([ten, ten, ten]);
        Assert.Throws<ArgumentException>(() => pool.BuildOctree(input with { Y = nine }));
        Assert.Throws<ArgumentException>(() => pool.BuildOctree(input with { Rows = new RowRange(-1, 5) }));
        Assert.Throws<ArgumentException>(() => pool.BuildOctree(OctreeBuilt.InputOf([many, many, many])));
        var small = OctreeBuilt.Small;
        OctreeTuning[] wrong =
        [
            small with
            {
                RowsPerUnit = 500,
            },
            small with
            {
                LeafCapacity = 0,
            },
            small with
            {
                ThinningBits = 0,
            },
            small with
            {
                ThinningBits = 9,
            },
            small with
            {
                BucketTarget = small.LeastBucketTarget - 1,
            },
        ];
        foreach (var tuning in wrong)
        {
            Assert.Throws<ArgumentException>(() => pool.BuildOctree(input, tuning, SpatialCopyAllocator.Default));
        }

        pool.Dispose();
        Assert.Throws<ObjectDisposedException>(() => pool.BuildOctree(input));
    }

    // An octree of 3,000 seeded points in clusters whose build may be held at the end of a job, once.
    private sealed class Rig : IDisposable
    {
        private readonly PlotWorkerPool _pool = new(3);
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Rig(OctreeJob? hold, IScale? transform = null)
        {
            Data = OctreeData.Make("clusters", 3_000, seed: 61);
            Columns = [Column.Wrap(Data.X), Column.Wrap(Data.Y), Column.Wrap(Data.Z)];
            var tuning = OctreeBuilt.Small with
            {
                JobEnded = (job, _) =>
                {
                    if (job == hold)
                    {
                        _entered.TrySetResult();
                        _released.Task.Wait(Watchdog);
                    }
                },
            };
            Index = _pool.BuildOctree(OctreeBuilt.InputOf(Columns) with { XTransform = transform }, tuning, Allocator);
        }

        public OctreeData Data { get; }

        public Column[] Columns { get; }

        public RecordingCopyAllocator Allocator { get; } = new();

        public OctreeIndex Index { get; }

        public void WaitForWorker() => Assert.True(_entered.Task.Wait(Watchdog), "No worker reached the hold within the watchdog.");

        public void Release() => _released.TrySetResult();

        public void Invalidate(int column) => ((Column<double>)Columns[column]).Invalidate();

        public void Dispose()
        {
            Release();
            Index.Dispose();
            foreach (var column in Columns)
            {
                (column as IDisposable)?.Dispose();
            }

            _pool.Dispose();
        }
    }
}
