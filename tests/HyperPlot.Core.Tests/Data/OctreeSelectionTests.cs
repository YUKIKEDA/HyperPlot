namespace HyperPlot.Tests;

/// <summary>The choice of an octree's nodes for a view (design §13.3 "節点の選び方", row K2).</summary>
[Collection("Large data")]
public sealed class OctreeSelectionTests
{
    /// <summary>Gets the scenes.</summary>
    public static TheoryData<string> Scenes => OctreeScene.Names;

    /// <summary>Without a limit, every point that shows is in a chosen node, and a node with no part in the view is not chosen.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 6,000 seeded points in clusters, and a scene.
    ///
    /// Steps:
    /// - Choose nodes with a budget above the number of points, and project every row from its values.
    ///
    /// Expected:
    /// - The list is whole, and has no node twice.
    /// - Each row that shows is in a chosen node.
    /// - No chosen node's cube lies outside the shown ranges, or has all its eight corners past one edge of the panel.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Scenes))]
    public void Extend_NoLimit_ChoosesWhatShows(string name)
    {
        var data = OctreeData.Make("clusters", 6_000, seed: 41);
        using var built = OctreeBuilt.Of(data);
        var scene = OctreeScene.Of(data, name);
        var selection = new OctreeSelection();
        selection.Begin(built.Snapshot, scene.View);
        selection.Extend(built.Snapshot, scene.View, long.MaxValue);
        Assert.True(selection.IsWhole);
        var chosen = selection.Nodes.ToArray();
        Assert.Equal(chosen.Length, chosen.Distinct().Count());
        var rows = new HashSet<int>();
        foreach (var row in chosen)
        {
            var node = built.Snapshot.Nodes[row];
            rows.UnionWith(built.Snapshot.Rows(node.First, node.Count).ToArray().Select(r => (int)r));
            Assert.False(IsOutside(scene, node), $"Node {row} is outside the view.");
        }

        Assert.Equal(rows.Count, selection.PointCount);
        var shown = Enumerable.Range(0, data.Count).Where(row => scene.PixelOf(row) is not null).ToList();
        Assert.NotEmpty(shown);
        Assert.All(shown, row => Assert.Contains(row, rows));
    }

    /// <summary>The nodes come from the largest on the screen to the smallest, each after the one above it, and stop before the budget.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 6,000 seeded points in clusters, a scene, and budgets from 0 to more than all points.
    ///
    /// Steps:
    /// - Choose nodes for each budget on its own; and once more by adding to one list, budget after budget.
    /// - Measure each cube by projecting places a small step apart around the center of its part in the box.
    ///
    /// Expected:
    /// - Every list is the beginning of the list without a limit, has at most the budget's points, and ends where the
    ///   next node would pass it. The list that grew is the same.
    /// - Each node is no smaller than any other node that could stand in its place, and of equal ones the first of the table.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Scenes))]
    public void Extend_Budget_TakesTheLargestFirst(string name)
    {
        var data = OctreeData.Make("clusters", 6_000, seed: 42);
        using var built = OctreeBuilt.Of(data);
        var snapshot = built.Snapshot;
        var scene = OctreeScene.Of(data, name);
        var whole = Choose(snapshot, scene.View, long.MaxValue);
        var growing = new OctreeSelection();
        growing.Begin(snapshot, scene.View);
        foreach (var budget in (long[])[0, 1, 63, 64, 500, 501, 2_000, 10_000])
        {
            var list = Choose(snapshot, scene.View, budget);
            Assert.Equal(whole[..list.Length], list);
            var points = list.Sum(row => (long)snapshot.Nodes[row].Count);
            Assert.True(points <= budget);
            Assert.True(list.Length == whole.Length || points + snapshot.Nodes[whole[list.Length]].Count > budget);
            growing.Extend(snapshot, scene.View, budget);
            Assert.Equal(list, growing.Nodes.ToArray());
            Assert.Equal((points, list.Length == whole.Length), (growing.PointCount, growing.IsWhole));
        }

        var visible = whole.ToHashSet();
        var parents = ParentsOf(snapshot);
        var waiting = new Dictionary<int, double> { [0] = SizeOf(scene, snapshot.Nodes[0]) };
        foreach (var row in whole)
        {
            Assert.True(waiting.Remove(row, out var size), $"Node {row} came before the node above it.");
            foreach (var (other, otherSize) in waiting)
            {
                var margin = size * 1e-5;
                Assert.True(otherSize < size + margin);
                if (scene.View.Transform[3, 0] == 0 && snapshot.Nodes[other].Level == snapshot.Nodes[row].Level)
                {
                    // With parallel rays, the cubes of a level have one size exactly.
                    Assert.True(other > row);
                }
            }

            foreach (var child in visible.Where(child => parents[child] == row))
            {
                waiting.Add(child, SizeOf(scene, snapshot.Nodes[child]));
            }
        }
    }

    /// <summary>The margin of a view takes in nodes whose points lie outside the panel by less than a marker's radius.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 3,000 seeded points over the range, and the scene whose panel shows a corner of the box.
    ///
    /// Steps:
    /// - Choose all nodes without a margin and with one of 120 pixels.
    ///
    /// Expected:
    /// - Each row whose pixel is within 120 pixels of the panel is in the second list, and one of them is not in the first.
    /// </remarks>
    [Fact]
    public void Extend_Margin_TakesInTheNodesBesideThePanel()
    {
        var data = OctreeData.Make("uniform", 3_000, seed: 43);
        using var built = OctreeBuilt.Of(data);
        var scene = OctreeScene.Of(data, "small panel");
        var t = scene.View.Transform;
        var without = RowsOf(built.Snapshot, scene.View);
        var with = RowsOf(built.Snapshot, scene.View with { Margin = 120 });
        var near = Enumerable
            .Range(0, data.Count)
            .Where(row =>
            {
                var (x, y) = scene.Project(data.X[row], data.Y[row], data.Z[row]);
                return x >= t.Left - 120 && x <= t.Left + t.Width + 120 && y >= t.Top - 120 && y <= t.Top + t.Height + 120;
            })
            .ToList();
        Assert.All(near, row => Assert.Contains(row, with));
        Assert.Contains(near, row => !without.Contains(row));
    }

    /// <summary>There is nothing to choose from an empty octree, one that is not built, or in a panel without a pixel.</summary>
    /// <remarks>
    /// Preconditions:
    /// - An octree of no point; one of 3,000 points, and a transform whose panel is 0 pixels high.
    ///
    /// Steps:
    /// - Choose nodes without a limit.
    ///
    /// Expected:
    /// - A whole list of no node.
    /// </remarks>
    [Fact]
    public void Begin_NothingToShow_ChoosesNothing()
    {
        var data = OctreeData.Make("uniform", 3_000, seed: 44);
        using var none = OctreeBuilt.Of(OctreeData.Make("uniform", 0, seed: 44));
        using var built = OctreeBuilt.Of(data);
        var view = OctreeScene.Of(data, "perspective").View;
        Assert.Empty(Choose(none.Snapshot, view, long.MaxValue));
        Assert.Empty(Choose(built.Snapshot, view with { Transform = default }, long.MaxValue));
        Assert.Empty(Choose(built.Snapshot, view with { X = new ScaleRange(2, 0, 1) }, long.MaxValue));
    }

    /// <summary>A list that was made once for a view allocates nothing when it is made again.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 6,000 seeded points, and a list made once without a limit.
    ///
    /// Steps:
    /// - Make the list again 20 times, in two parts each.
    ///
    /// Expected:
    /// - The thread allocates 0 bytes.
    /// </remarks>
    [Fact]
    public void Extend_AgainForAView_AllocatesNothing()
    {
        var data = OctreeData.Make("clusters", 6_000, seed: 45);
        using var built = OctreeBuilt.Of(data);
        var view = OctreeScene.Of(data, "perspective").View;
        var selection = new OctreeSelection();
        Make();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++)
        {
            Make();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Make()
        {
            selection.Begin(built.Snapshot, view);
            selection.Extend(built.Snapshot, view, 1_000);
            selection.Extend(built.Snapshot, view, long.MaxValue);
        }
    }

    private static int[] Choose(OctreeSnapshot snapshot, in OctreeView view, long budget)
    {
        var selection = new OctreeSelection();
        selection.Begin(snapshot, view);
        selection.Extend(snapshot, view, budget);
        return selection.Nodes.ToArray();
    }

    private static HashSet<int> RowsOf(OctreeSnapshot snapshot, in OctreeView view)
    {
        var rows = new HashSet<int>();
        foreach (var row in Choose(snapshot, view, long.MaxValue))
        {
            var node = snapshot.Nodes[row];
            rows.UnionWith(snapshot.Rows(node.First, node.Count).ToArray().Select(r => (int)r));
        }

        return rows;
    }

    private static int[] ParentsOf(OctreeSnapshot snapshot)
    {
        var parents = new int[snapshot.Nodes.Length];
        parents[0] = -1;
        for (var row = 0; row < parents.Length; row++)
        {
            for (var child = row + 1; child < snapshot.Nodes[row].SubtreeEnd; child = snapshot.Nodes[child].SubtreeEnd)
            {
                parents[child] = row;
            }
        }

        return parents;
    }

    private static (double X, double Y, double Z, double Side) CubeOf(in OctreeNode node)
    {
        var side = Math.ScaleB(1, -node.Level);
        return (SpatialCode.Axis3(node.Code, 0) * side, SpatialCode.Axis3(node.Code, 1) * side, SpatialCode.Axis3(node.Code, 2) * side, side);
    }

    private static bool IsOutside(OctreeScene scene, in OctreeNode node)
    {
        // A cube that ends exactly at the low face may hold the point of the face, so the test leaves 1e-8 beside a face.
        const double Face = 1e-8;
        var (x, y, z, side) = CubeOf(node);
        foreach (var (low, range) in ((double, ScaleRange)[])[(x, scene.View.X), (y, scene.View.Y), (z, scene.View.Z)])
        {
            if (low > range.Origin + range.Upper || low + side < range.Origin + range.Lower - Face)
            {
                return true;
            }
        }

        var corners = Enumerable
            .Range(0, 8)
            .Select(c => scene.Project(x + ((c & 1) * side), y + (((c >> 1) & 1) * side), z + ((c >> 2) * side)))
            .ToList();
        var t = scene.View.Transform;
        return corners.TrueForAll(c => c.X < t.Left)
            || corners.TrueForAll(c => c.X > t.Left + t.Width)
            || corners.TrueForAll(c => c.Y < t.Top)
            || corners.TrueForAll(c => c.Y > t.Top + t.Height);
    }

    // The root of the sum of the squared lengths of the cube's edges, each as long as a step at the center of its part shows.
    private static double SizeOf(OctreeScene scene, in OctreeNode node)
    {
        var (x, y, z, side) = CubeOf(node);
        double[] center = [Middle(x, scene.View.X), Middle(y, scene.View.Y), Middle(z, scene.View.Z)];
        var sum = 0.0;
        for (var axis = 0; axis < 3; axis++)
        {
            const double Step = 1e-4;
            var (low, high) = ((double[])center.Clone(), (double[])center.Clone());
            low[axis] -= Step / 2;
            high[axis] += Step / 2;
            var (from, to) = (scene.Project(low[0], low[1], low[2]), scene.Project(high[0], high[1], high[2]));
            sum += Math.Pow((to.X - from.X) / Step * side, 2) + Math.Pow((to.Y - from.Y) / Step * side, 2);
        }

        return Math.Sqrt(sum);

        double Middle(double low, ScaleRange range) =>
            (Math.Max(low, range.Origin + range.Lower) + Math.Min(low + side, range.Origin + range.Upper)) / 2;
    }
}
