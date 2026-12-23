namespace HyperPlot;

/// <summary>
/// The work on one bucket of an <see cref="OctreeIndex"/> (design §13.3 "構築の段"): its first points in the shuffled
/// order, and the split of its points into nodes.
/// </summary>
/// <param name="build">The build.</param>
/// <param name="tuning">The constants of the build.</param>
/// <param name="scratch">The work area of the worker.</param>
internal readonly ref struct OctreeSplitter(OctreeBuild build, OctreeTuning tuning, OctreeScratch scratch)
{
    // The points read at a time where the whole bucket is not in the work area.
    private const int BlockLength = 1 << 14;

    /// <summary>
    /// Finds the points that nodes above the bucket may take where their grid cells are as large as the bucket or larger:
    /// each such node takes at most one, the first of those left. A bucket that is not sorted gives every node one point.
    /// </summary>
    /// <param name="bucket">The bucket.</param>
    public void FindHeads(OctreeBucket bucket)
    {
        var wanted = bucket.IsStreamed ? OctreePosition.GridBits : bucket.Level - tuning.ThinningBits;
        if (wanted <= 0)
        {
            return;
        }

        var heads = new OctreeHead[(int)Math.Min(wanted, bucket.Count)];
        heads.AsSpan().Fill(new OctreeHead(ulong.MaxValue, 0));
        var region = build.Copy!.GetRegion<uint>(OctreeBuild.RowRegion);
        for (var done = 0L; done < bucket.Count && !build.IsStopped; done += BlockLength)
        {
            var rows = region.Read(bucket.First + done, (int)Math.Min(BlockLength, bucket.Count - done));
            for (var i = 0; i < rows.Length; i++)
            {
                var priority = tuning.PriorityOf(rows[i]);
                if (priority > heads[^1].Priority)
                {
                    continue;
                }

                var place = heads.Length - 1;
                for (; place > 0 && heads[place - 1].Priority > priority; place--)
                {
                    heads[place] = heads[place - 1];
                }

                heads[place] = new OctreeHead(priority, done + i);
            }
        }

        bucket.Heads = heads;
    }

    /// <summary>
    /// Splits the points of a bucket into nodes. The nodes' points take the first places of the bucket in the copy, and the
    /// points that nodes above the bucket take are set apart.
    /// </summary>
    /// <param name="bucket">The bucket.</param>
    public void Split(OctreeBucket bucket)
    {
        if (bucket.IsStreamed)
        {
            Stream(bucket);
            return;
        }

        var cube = new Cube(bucket);
        var count = Load(bucket, cube, out var heads);
        var items = scratch.Items.AsSpan(0, count);
        OctreeSorter.Sort(items, scratch.Room);
        count = SetApart(bucket, cube, items, heads);
        scratch.Nodes.Clear();
        var kept = 0L;
        if (count > 0)
        {
            Split(bucket, cube, items[..count], bucket.Level, ref kept);
        }

        bucket.Nodes = [.. scratch.Nodes];
        bucket.KeptCount = kept;
    }

    // Moves the first point in the shuffled order of each run of points in one grid cell to `kept`, and the others
    // together. Both keep their order. Returns the number of the others.
    private static int Thin(Span<OctreeItem> items, int cellLevel, in OctreeTuning tuning, Span<OctreeItem> kept, out int keptCount)
    {
        var shift = OctreeBuild.Layout.BitsBelow(cellLevel);
        keptCount = 0;
        var rest = 0;
        for (var start = 0; start < items.Length; )
        {
            var cell = items[start].Key >> shift;
            var end = start + 1;
            var best = start;
            if (end < items.Length && items[end].Key >> shift == cell)
            {
                var least = tuning.PriorityOf(items[start].Point.Row);
                for (; end < items.Length && items[end].Key >> shift == cell; end++)
                {
                    var priority = tuning.PriorityOf(items[end].Point.Row);
                    if (priority < least)
                    {
                        (least, best) = (priority, end);
                    }
                }
            }

            kept[keptCount++] = items[best];
            for (var i = start; i < end; i++)
            {
                if (i != best)
                {
                    items[rest++] = items[i];
                }
            }

            start = end;
        }

        return rest;
    }

    // Reads the bucket into the work area without the heads that nodes above took, which come in the order of their levels.
    private int Load(OctreeBucket bucket, in Cube cube, out OctreeItem[] heads)
    {
        var count = checked((int)bucket.Count);
        scratch.GrowItems(count, tuning.BucketTarget);
        var positions = build.Copy!.GetRegion<OctreePosition>(OctreeBuild.PositionRegion).Read(bucket.First, count);
        var rows = build.Copy!.GetRegion<uint>(OctreeBuild.RowRegion).Read(bucket.First, count);
        var items = scratch.Items.AsSpan(0, count);
        for (var i = 0; i < items.Length; i++)
        {
            items[i] = new OctreeItem(cube.KeyOf(positions[i]), new OctreePoint(positions[i], rows[i]));
        }

        heads = [];
        if (bucket.HeadsTaken == 0)
        {
            return count;
        }

        heads = new OctreeItem[bucket.HeadsTaken];
        Span<int> holes = stackalloc int[heads.Length + 1];
        for (var head = 0; head < heads.Length; head++)
        {
            holes[head] = (int)bucket.Heads[head].Offset;
            heads[head] = items[holes[head]];
        }

        holes[^1] = count;
        holes.Sort(static (a, b) => a.CompareTo(b));
        for (var hole = 1; hole < holes.Length; hole++)
        {
            // The points between two holes move down by the number of holes before them.
            items[(holes[hole - 1] + 1)..holes[hole]].CopyTo(items[(holes[hole - 1] + 1 - hole)..]);
        }

        return count - heads.Length;
    }

    // Takes what the nodes above the bucket keep of its sorted points: the heads that the levels far above took, and the
    // points that the levels whose grid cells lie in the bucket thin out here. Returns the number of the others.
    private int SetApart(OctreeBucket bucket, in Cube cube, Span<OctreeItem> items, OctreeItem[] heads)
    {
        Span<int> before = stackalloc int[bucket.Level + 1];
        var room = scratch.Room.AsSpan();
        var (used, head, rest) = (0, 0, items.Length);
        for (var level = 0; level < bucket.Level; level++)
        {
            before[level] = used;
            if (level + tuning.ThinningBits < bucket.Level)
            {
                if (head < heads.Length && bucket.HeadLevel(head) == level)
                {
                    room[used++] = heads[head++];
                }
            }
            else
            {
                rest = Thin(items[..rest], Math.Min(level + tuning.ThinningBits, OctreePosition.GridBits), tuning, room[used..], out var kept);
                used += kept;
            }
        }

        before[bucket.Level] = used;
        var taken = bucket.AllocateTaken(before);
        for (var level = 0; level < bucket.Level; level++)
        {
            for (var i = before[level]; i < before[level + 1]; i++)
            {
                taken[i] = cube.InNode(room[i].Point, level);
            }
        }

        return rest;
    }

    // Makes the node of a cube and those below it from sorted points, and returns the least of their rows.
    private uint Split(OctreeBucket bucket, in Cube cube, Span<OctreeItem> items, int level, ref long next)
    {
        var index = scratch.Nodes.Count;
        var code = items[0].Key >> OctreeBuild.Layout.BitsBelow(level);
        scratch.Nodes.Add(default);
        ReadOnlySpan<OctreeItem> own = items;
        var rest = Span<OctreeItem>.Empty;
        if (items.Length > tuning.LeafCapacity)
        {
            if (level == OctreePosition.GridBits)
            {
                var most = Math.Min(tuning.MostKept, items.Length);
                own = items[..most];
                rest = items[most..];
            }
            else
            {
                var cells = Math.Min(level + tuning.ThinningBits, OctreePosition.GridBits);
                var count = Thin(items, cells, tuning, scratch.Room, out var kept);
                own = scratch.Room.AsSpan(0, kept);
                rest = items[..count];
            }
        }

        var first = next;
        next += own.Length;
        var least = Write(cube, own, bucket.First + first, level);
        if (level == OctreePosition.GridBits)
        {
            // The points of a cell of the deepest level that one node does not hold go to more nodes of the cell.
            while (rest.Length > 0)
            {
                var part = rest[..Math.Min(tuning.MostKept, rest.Length)];
                rest = rest[part.Length..];
                var partLeast = Write(cube, part, bucket.First + next, level);
                scratch.Nodes.Add(MakeNode(bucket, code, level, next, part.Length, scratch.Nodes.Count + 1, partLeast));
                next += part.Length;
                least = Math.Min(least, partLeast);
            }
        }

        var shift = OctreeBuild.Layout.BitsBelow(level + 1);
        while (rest.Length > 0)
        {
            var child = rest[0].Key >> shift;
            var end = 1;
            while (end < rest.Length && rest[end].Key >> shift == child)
            {
                end++;
            }

            least = Math.Min(least, Split(bucket, cube, rest[..end], level + 1, ref next));
            rest = rest[end..];
        }

        scratch.Nodes[index] = MakeNode(bucket, code, level, first, own.Length, scratch.Nodes.Count, least);
        return least;
    }

    private uint Write(in Cube cube, ReadOnlySpan<OctreeItem> items, long first, int level)
    {
        var positions = build.Copy!.GetRegion<OctreePosition>(OctreeBuild.PositionRegion).Write(first, items.Length);
        var rows = build.Copy!.GetRegion<uint>(OctreeBuild.RowRegion).Write(first, items.Length);
        var least = uint.MaxValue;
        for (var i = 0; i < items.Length; i++)
        {
            var point = cube.InNode(items[i].Point, level);
            positions[i] = point.Position;
            rows[i] = point.Row;
            least = Math.Min(least, point.Row);
        }

        return least;
    }

    private static OctreeNode MakeNode(OctreeBucket bucket, ulong code, int level, long first, int count, int subtreeEnd, uint least) =>
        new()
        {
            Code = code,
            First = first,
            Count = count,
            SubtreeEnd = subtreeEnd,
            LeastRow = least,
            Level = (byte)level,
            Coarseness = (byte)Math.Max(0, level - bucket.Level - 1),
        };

    // A bucket whose points share one grid cell and may be more than the work area holds. Each node above the deepest level
    // has one cell with points, and so takes one point; the others are cut in the order of the rows.
    private void Stream(OctreeBucket bucket)
    {
        var positions = build.Copy!.GetRegion<OctreePosition>(OctreeBuild.PositionRegion);
        var rows = build.Copy!.GetRegion<uint>(OctreeBuild.RowRegion);
        var cube = new Cube(bucket);
        var key = cube.KeyOf(positions.Read(bucket.First, 1)[0]);

        // The heads in the order of the levels that take them. The levels far above took theirs before.
        Span<int> levels = stackalloc int[OctreePosition.GridBits];
        var used = 0;
        for (; used < bucket.HeadsTaken; used++)
        {
            levels[used] = bucket.HeadLevel(used);
        }

        for (var level = Math.Max(0, bucket.Level - tuning.ThinningBits); level < OctreePosition.GridBits; level++)
        {
            levels[used++] = level;
        }

        Span<OctreePoint> heads = stackalloc OctreePoint[used];
        Span<long> holes = stackalloc long[used + 1];
        for (var head = 0; head < used; head++)
        {
            holes[head] = bucket.Heads[head].Offset;
            var place = bucket.First + holes[head];
            heads[head] = cube.InNode(new OctreePoint(positions.Read(place, 1)[0], rows.Read(place, 1)[0]), levels[head]);
        }

        holes[used] = bucket.Count;
        holes.Sort(static (a, b) => a.CompareTo(b));

        Span<int> before = stackalloc int[bucket.Level + 1];
        var above = 0;
        for (var level = 0; level < bucket.Level; level++)
        {
            before[level] = above;
            above += above < used && levels[above] == level ? 1 : 0;
        }

        before[bucket.Level] = above;
        heads[..above].CopyTo(bucket.AllocateTaken(before));

        // The points between two holes move down by the number of holes before them.
        var source = 0L;
        for (var hole = 0; hole <= used; hole++)
        {
            while (source < holes[hole] && !build.IsStopped)
            {
                var length = (int)Math.Min(BlockLength, holes[hole] - source);
                var (from, to) = (bucket.First + source, bucket.First + source - hole);
                rows.Read(from, length).CopyTo(rows.Write(to, length));
                var old = positions.Read(from, length);
                var moved = positions.Write(to, length);
                for (var i = 0; i < old.Length; i++)
                {
                    moved[i] = cube.InNode(old[i], OctreePosition.GridBits);
                }

                source += length;
            }

            source = holes[hole] + 1;
        }

        // One node a level down to the deepest one, whose points stand after the others in the copy.
        var rest = bucket.Count - used;
        var chain = used - above;
        var nodes = new OctreeNode[chain + (int)((rest + tuning.MostKept - 1) / tuning.MostKept)];
        for (var i = 0; i < chain; i++)
        {
            var place = rest + i;
            positions.Write(bucket.First + place, 1)[0] = heads[above + i].Position;
            rows.Write(bucket.First + place, 1)[0] = heads[above + i].Row;
            var level = bucket.Level + i;
            nodes[i] = MakeNode(bucket, key >> OctreeBuild.Layout.BitsBelow(level), level, place, 1, nodes.Length, heads[above + i].Row);
        }

        for (var i = chain; i < nodes.Length; i++)
        {
            var place = (i - chain) * (long)tuning.MostKept;
            var count = (int)Math.Min(tuning.MostKept, rest - place);

            // The points are in the order of the rows, so the first one has the least row.
            var least = rows.Read(bucket.First + place, 1)[0];
            nodes[i] = MakeNode(bucket, key, OctreePosition.GridBits, place, count, i == chain ? nodes.Length : i + 1, least);
        }

        for (var i = chain - 1; i >= 0; i--)
        {
            nodes[i].LeastRow = Math.Min(nodes[i].LeastRow, nodes[i + 1].LeastRow);
        }

        bucket.Nodes = nodes;
        bucket.KeptCount = bucket.Count - above;
    }

    // The cube of a bucket, which gives the 32 bits of its points their place on the whole range.
    private readonly struct Cube(OctreeBucket bucket)
    {
        private readonly int _level = bucket.Level;
        private readonly uint _x = SpatialCode.Axis3(bucket.Code, 0);
        private readonly uint _y = SpatialCode.Axis3(bucket.Code, 1);
        private readonly uint _z = SpatialCode.Axis3(bucket.Code, 2);

        public ulong KeyOf(OctreePosition below) =>
            SpatialCode.Interleave((uint)(PlaceOnX(below) >> 32), (uint)(PlaceOnY(below) >> 32), (uint)(PlaceOnZ(below) >> 32));

        public OctreePosition InNode(OctreePosition below, int level) =>
            new(
                OctreePosition.InNode(PlaceOnX(below), level),
                OctreePosition.InNode(PlaceOnY(below), level),
                OctreePosition.InNode(PlaceOnZ(below), level)
            );

        public OctreePoint InNode(OctreePoint point, int level) => new(InNode(point.Position, level), point.Row);

        private ulong PlaceOnX(OctreePosition below) => OctreePosition.PlaceOf(_x, _level, (uint)below.X);

        private ulong PlaceOnY(OctreePosition below) => OctreePosition.PlaceOf(_y, _level, (uint)below.Y);

        private ulong PlaceOnZ(OctreePosition below) => OctreePosition.PlaceOf(_z, _level, (uint)below.Z);
    }
}
