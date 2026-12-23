namespace HyperPlot;

/// <summary>
/// The last job of the build of an <see cref="OctreeIndex"/> (design §13.3 "構築の段"): it writes the nodes above the
/// buckets, joins all nodes in pre-order, and closes the gaps that the points of those nodes left in the buckets.
/// </summary>
/// <param name="build">The build, whose buckets are split.</param>
/// <param name="nodes">Room for the nodes, as many as <see cref="CountNodes"/> returns.</param>
internal ref struct OctreeJoiner(OctreeBuild build, Span<OctreeNode> nodes)
{
    // The points moved at a time.
    private const int BlockLength = 1 << 20;

    private readonly Span<OctreeNode> _nodes = nodes;
    private int _nodeCount;
    private int _bucket;

    // The next place of the points of the nodes above the buckets, and that of the next bucket's points.
    private long _above;
    private long _below;

    /// <summary>Returns the number of nodes of a build.</summary>
    /// <param name="build">The build.</param>
    /// <returns>The number.</returns>
    public static int CountNodes(OctreeBuild build)
    {
        // A cell above the buckets has its first bucket below it, so a cell is new where that bucket's cell differs from
        // the cell of the bucket before.
        var count = 0L;
        OctreeBucket? before = null;
        foreach (var bucket in build.Buckets)
        {
            count += bucket.Nodes.Length;
            for (var level = bucket.Level - 1; level >= 0; level--)
            {
                if (before != null && level < before.Level && OctreeBuild.CellOf(before, level) == OctreeBuild.CellOf(bucket, level))
                {
                    break;
                }

                count++;
            }

            before = bucket;
        }

        return checked((int)count);
    }

    /// <summary>Joins the nodes and moves the points.</summary>
    /// <returns>Whether the build was not stopped meanwhile.</returns>
    public bool Join()
    {
        var taken = 0L;
        foreach (var bucket in build.Buckets)
        {
            taken += bucket.TakenCount;
        }

        if (!Move(taken))
        {
            return false;
        }

        _below = taken;
        while (_bucket < build.Buckets.Length)
        {
            Add(0);
        }

        return true;
    }

    // The points of the nodes above the buckets go first, so each bucket's points move up: by the points taken from it and
    // from the buckets after it. The last bucket moves first, and of a bucket the last points.
    private readonly bool Move(long taken)
    {
        if (build.Copy is not { } copy)
        {
            return true;
        }

        var positions = copy.GetRegion<OctreePosition>(OctreeBuild.PositionRegion);
        var rows = copy.GetRegion<uint>(OctreeBuild.RowRegion);
        var by = 0L;
        for (var number = build.Buckets.Length - 1; number >= 0; number--)
        {
            var bucket = build.Buckets[number];
            by += bucket.TakenCount;
            for (var left = bucket.KeptCount; left > 0 && by > 0; )
            {
                if (build.IsStopped)
                {
                    return false;
                }

                var length = (int)Math.Min(BlockLength, left);
                left -= length;
                var from = bucket.First + left;
                positions.Read(from, length).CopyTo(positions.Write(from + by, length));
                rows.Read(from, length).CopyTo(rows.Write(from + by, length));
            }
        }

        // Every place of the copy up to the number of points is a bucket's, so the points now fill it without a gap.
        return by == taken;
    }

    // Adds the node of the next bucket's cube at a level and the nodes below it. Returns the least of their rows.
    private uint Add(int level)
    {
        var bucket = build.Buckets[_bucket];
        if (bucket.Level == level)
        {
            return AddBucket(bucket);
        }

        var index = _nodeCount++;
        var cell = OctreeBuild.CellOf(bucket, level);
        var (first, least) = (_above, uint.MaxValue);
        for (var number = _bucket; IsIn(number, level, cell); number++)
        {
            var points = build.Buckets[number].TakenAt(level);
            var positions = build.Copy!.GetRegion<OctreePosition>(OctreeBuild.PositionRegion).Write(_above, points.Length);
            var rows = build.Copy!.GetRegion<uint>(OctreeBuild.RowRegion).Write(_above, points.Length);
            for (var i = 0; i < points.Length; i++)
            {
                (positions[i], rows[i]) = (points[i].Position, points[i].Row);
                least = Math.Min(least, points[i].Row);
            }

            _above += points.Length;
        }

        var count = checked((int)(_above - first));
        while (IsIn(_bucket, level, cell))
        {
            least = Math.Min(least, Add(level + 1));
        }

        _nodes[index] = new OctreeNode
        {
            Code = cell,
            First = first,
            Count = count,
            SubtreeEnd = _nodeCount,
            LeastRow = least,
            Level = (byte)level,
        };
        return least;
    }

    private readonly bool IsIn(int number, int level, ulong cell) =>
        number < build.Buckets.Length && OctreeBuild.CellOf(build.Buckets[number], level) == cell;

    private uint AddBucket(OctreeBucket bucket)
    {
        _bucket++;
        var (start, firstNode) = (_below, _nodeCount);
        foreach (var node in bucket.Nodes)
        {
            var moved = node;
            moved.First += start;
            moved.SubtreeEnd += firstNode;
            _nodes[_nodeCount++] = moved;
        }

        _below += bucket.KeptCount;
        return bucket.Nodes.Length > 0 ? bucket.Nodes[0].LeastRow : uint.MaxValue;
    }
}
