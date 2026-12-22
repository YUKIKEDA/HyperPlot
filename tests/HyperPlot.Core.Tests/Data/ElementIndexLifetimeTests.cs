namespace HyperPlot.Tests;

/// <summary>The states of an element index: its rebuilds, its failures, and its disposal (design §3.4 "状態と公開", row R3e3).</summary>
[Collection("Large data")]
public sealed class ElementIndexLifetimeTests
{
    private const int Watchdog = 30_000;

    /// <summary>Until the first build ends, a borrowed snapshot holds nothing and says so.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 3,000 seeded rectangles; the build stands still at the end of the counting.
    ///
    /// Steps:
    /// - Borrow the snapshot, ask it, let the build go, and borrow again.
    ///
    /// Expected:
    /// - The first is provisional, with a count of 0, and a query throws InvalidOperationException.
    /// - The second is another one, not provisional, with every element.
    /// </remarks>
    [Fact]
    public void Acquire_BeforeTheFirstBuildEnds_LendsASnapshotThatHoldsNothing()
    {
        using var rig = new Rig(ElementJob.Place);
        rig.WaitForWorker();
        var early = rig.Index.Acquire();
        Assert.True(early.IsProvisional);
        Assert.False(early.IsFull);
        Assert.Equal(0, early.ElementCount);
        Assert.Throws<InvalidOperationException>(() => early.CountExact(new SpatialRect(0, 1, 0, 1), 1, default));
        Assert.Throws<InvalidOperationException>(() => early.CountAtMost(new SpatialRect(0, 1, 0, 1), 0, 0, 1, default));
        rig.Release();
        Eventually.Completes(rig.Index.Completion);
        var late = rig.Index.Acquire();
        Assert.NotSame(early, late);
        Assert.False(late.IsProvisional);
        Assert.Equal(rig.Data.Count, late.ElementCount);
        early.Release();
        late.Release();
    }

    /// <summary>Disposing an index at any stage of its build ends the build and frees its copy.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 3,000 seeded rectangles; the build stands still at the end of a job of the stage.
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
    [InlineData("Partition")]
    [InlineData("Count")]
    [InlineData("Place")]
    [InlineData("Write")]
    [InlineData("Order")]
    [InlineData("Sort")]
    public void Dispose_AtAStageOfTheBuild_EndsItAndFreesTheCopy(string stage)
    {
        using var rig = new Rig(Enum.Parse<ElementJob>(stage));
        rig.WaitForWorker();
        var disposing = Task.Run(rig.Index.Dispose, TestContext.Current.CancellationToken);
        Eventually.True(() => rig.Index.State == SpatialIndexState.Disposed, "Dispose to set the state");
        rig.Release();
        Eventually.Completes(disposing);
        Assert.IsType<ObjectDisposedException>(Eventually.Faults(rig.Index.Completion));
        Eventually.True(() => Assert.Single(rig.Allocator.Requests).Copy!.IsDisposed, "the copy to be freed");
        Assert.Throws<ObjectDisposedException>(rig.Index.Acquire);
    }

    /// <summary>A column that changes while the index is built, before or after its rows were placed, has the index built again.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 3,000 seeded rectangles; the build stands still at the end of the stage.
    ///
    /// Steps:
    /// - Move every rectangle to the mirrored place, make each tenth row's first edge NaN, call Invalidate, and let the
    ///   build go.
    /// - Wait for the build again, and count 30 seeded views.
    ///
    /// Expected:
    /// - The first build does not fail. The snapshot at the end is not provisional, came from a second copy, and agrees with
    ///   the reference over the new values.
    /// </remarks>
    [Theory]
    [InlineData("Partition")]
    [InlineData("Place")]
    [InlineData("Order")]
    public void Invalidate_DuringTheBuild_BuildsAgain(string stage)
    {
        using var rig = new Rig(Enum.Parse<ElementJob>(stage));
        rig.WaitForWorker();
        var data = rig.Data;
        for (var i = 0; i < data.Count; i++)
        {
            (data.X0[i], data.X1[i]) = (4_096 - data.X0[i], 4_096 - data.X1[i]);
            data.X0[i] = i % 10 == 0 ? double.NaN : data.X0[i];
        }

        rig.Invalidate(0);
        rig.Invalidate(2);
        rig.Release();
        Eventually.Completes(rig.Index.WhenComplete());
        var snapshot = rig.Index.Acquire();
        Assert.Null(rig.Index.Fault);
        Assert.False(snapshot.IsProvisional);
        Assert.Equal(2, rig.Allocator.Requests.Length);
        Assert.Equal(300, snapshot.ExcludedCount);
        foreach (var view in data.Views(30, seed: 23))
        {
            Assert.Equal(data.CountHits(view), snapshot.CountExact(view.From(snapshot), long.MaxValue, default).Elements);
        }

        snapshot.Release();
    }

    /// <summary>A change after the build has the old snapshot answer until the new one is made, and frees the old one after its last borrower.</summary>
    /// <remarks>
    /// Preconditions:
    /// - The finished index of 3,000 seeded rectangles, with its snapshot borrowed.
    ///
    /// Steps:
    /// - Double the y of every rectangle, call Invalidate, wait for the rebuild, and give the old snapshot back.
    ///
    /// Expected:
    /// - The old snapshot is provisional after Invalidate and still answers. The new one has the new range.
    /// - The old one is freed after its release and not before.
    /// </remarks>
    [Fact]
    public void Invalidate_AfterTheBuild_ReplacesTheSnapshot()
    {
        using var rig = new Rig(null);
        Eventually.Completes(rig.Index.Completion);
        var old = rig.Index.Acquire();
        var upper = old.YRange.Origin + old.YRange.Upper;
        for (var i = 0; i < rig.Data.Count; i++)
        {
            rig.Data.Y1[i] *= 2;
        }

        rig.Invalidate(3);
        Assert.True(old.IsProvisional);
        Eventually.Completes(rig.Index.WhenComplete());
        var fresh = rig.Index.Acquire();
        Assert.NotSame(old, fresh);
        Assert.Equal(2 * upper, fresh.YRange.Origin + fresh.YRange.Upper);
        var everything = new SpatialRect(double.NegativeInfinity, double.PositiveInfinity, double.NegativeInfinity, double.PositiveInfinity);
        Assert.Equal(3_000, old.CountExact(everything, long.MaxValue, default).Elements);
        Assert.False(old.IsFreed);
        old.Release();
        Eventually.True(() => old.IsFreed, "the replaced snapshot to be freed");
        fresh.Release();
    }

    /// <summary>A build that throws sets the fault, frees its copy, and is tried again after a change.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 3,000 seeded rectangles and a transform of x that throws.
    ///
    /// Steps:
    /// - Wait for the build; then stop the transform's throwing, invalidate a column, and wait again.
    ///
    /// Expected:
    /// - The completion and the fault have the transform's exception, and the copy is freed.
    /// - The second build ends with every element. The fault stays, as it does for the point index.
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
        Assert.Same(thrown, rig.Index.Fault);
        Assert.True(rig.Index.IsComplete);
        var snapshot = rig.Index.Acquire();
        Assert.Equal(3_000, snapshot.ElementCount);
        snapshot.Release();
    }

    /// <summary>The copy of memory-mapped columns goes to a temporary file, and the index answers as the one of the same arrays.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 3,000 seeded segments, their first x in a mapped file and the other edges in arrays.
    ///
    /// Steps:
    /// - Build the index with a folder for the temporary file, and count 30 seeded views; then dispose it.
    ///
    /// Expected:
    /// - The copy was asked for as a mapped one in the folder. The counts are the reference's.
    /// - After the disposal the folder is empty.
    /// </remarks>
    [Fact]
    public void Build_MappedColumn_PutsTheCopyInATemporaryFile()
    {
        var data = ElementData.Make("segments", 3_000, seed: 24);
        using var folder = new TempFolder();
        using var file = TempFile.Write<double>(data.X0, 0);
        Column[] columns = [Column.MapFile<double>(file.Path), Column.Wrap(data.Y0), Column.Wrap(data.X1), Column.Wrap(data.Y1)];
        var allocator = new RecordingCopyAllocator();
        SpatialCopy copy;
        using (
            var built = ElementBuilt.Over(columns, ElementBuilt.InputOf(data.Kind, columns) with { TempFolder = folder.Path }, allocator: allocator)
        )
        {
            var request = Assert.Single(allocator.Requests);
            Assert.Equal((true, folder.Path), (request.Mapped, request.TempFolder));
            copy = request.Copy!;
            Assert.True(copy.IsMapped);
            foreach (var view in data.Views(30, seed: 25))
            {
                Assert.Equal(data.CountHits(view), built.Snapshot.CountExact(view.From(built.Snapshot), long.MaxValue, default).Elements);
            }
        }

        Eventually.Completes(copy.Closed);
        Assert.Empty(folder.CopyFiles());
    }

    /// <summary>An input that is not one is refused before a build starts.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A column of 10 rows and one of 9.
    ///
    /// Steps:
    /// - Ask for an index with no column, with columns of two lengths among the edges and the values, with an offset that is
    ///   not finite, with rows that begin below 0, with units that are not a power of two, and on a disposed pool.
    ///
    /// Expected:
    /// - ArgumentException, and ObjectDisposedException for the pool.
    /// </remarks>
    [Fact]
    public void BuildElementIndex_ArgumentsThatAreNotValid_Throw()
    {
        using var ten = Column.Wrap(new double[10]);
        using var nine = Column.Wrap(new double[9]);
        using var pool = new PlotWorkerPool(1);
        Column[] columns = [ten, ten, ten, ten];
        var input = ElementBuilt.InputOf(ElementKind.Rect, columns);
        var constant = ElementEdge.At(1);
        ElementIndexInput[] wrong =
        [
            input with
            {
                X0 = constant,
                X1 = constant,
                Y0 = constant,
                Y1 = constant,
                Values = ten,
            },
            input with
            {
                Y1 = ElementEdge.Of(nine),
            },
            input with
            {
                Values = nine,
            },
            input with
            {
                X0 = ElementEdge.Of(ten, double.NaN),
            },
            input with
            {
                Rows = new RowRange(-1, 5),
            },
        ];
        foreach (var each in wrong)
        {
            Assert.Throws<ArgumentException>(() => pool.BuildElementIndex(each));
        }

        Assert.Throws<ArgumentException>(() =>
            pool.BuildElementIndex(input, ElementBuilt.Small with { RowsPerUnit = 500 }, SpatialCopyAllocator.Default)
        );
        pool.Dispose();
        Assert.Throws<ObjectDisposedException>(() => pool.BuildElementIndex(input));
    }

    // An index of 3,000 seeded rectangles whose build may be held at the end of a job, once.
    private sealed class Rig : IDisposable
    {
        private readonly PlotWorkerPool _pool = new(3);
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Rig(ElementJob? hold, IScale? transform = null)
        {
            Data = ElementData.Make("rects", 3_000, seed: 22);
            Columns = [Column.Wrap(Data.X0), Column.Wrap(Data.Y0), Column.Wrap(Data.X1), Column.Wrap(Data.Y1)];
            var tuning = ElementBuilt.Small with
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
            Index = _pool.BuildElementIndex(ElementBuilt.InputOf(Data.Kind, Columns) with { XTransform = transform }, tuning, Allocator);
        }

        public ElementData Data { get; }

        public Column[] Columns { get; }

        public RecordingCopyAllocator Allocator { get; } = new();

        public ElementIndex Index { get; }

        public void WaitForWorker() => Assert.True(_entered.Task.Wait(Watchdog), "No worker reached the hold within the watchdog.");

        public void Release() => _released.TrySetResult();

        public void Invalidate(int edge) => ((Column<double>)Columns[edge]).Invalidate();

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
