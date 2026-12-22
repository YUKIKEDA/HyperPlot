using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// The sorting of one bucket of an <see cref="ElementIndex"/> (design §3.4 "要素の索引"): the elements are cut into the four
/// children of their cell again and again until a leaf is left, each cut keeping the order of the rows, and the cells take
/// the boxes of their elements on the way back.
/// </summary>
/// <param name="index">The index.</param>
/// <param name="build">The build.</param>
/// <param name="scratch">The work area of the worker.</param>
internal readonly ref struct ElementSorter(ElementIndex index, ElementBuild build, ElementScratch scratch)
{
    // The elements read at a time of a bucket that is one cell of the grid, which has no order to make.
    private const int BlockLength = 1 << 12;

    /// <summary>Sorts one bucket in the copy and sets its cells.</summary>
    /// <param name="number">The bucket.</param>
    public void Sort(int number)
    {
        var first = build.BucketStarts[number];
        var count = build.BucketStarts[number + 1] - first;
        if (count == 0)
        {
            return;
        }

        var bucket = build.Partition.Buckets[number];
        if (bucket.Level == ElementKey.Bits)
        {
            build.BucketNodes[number] = [MakeSingleCell(bucket.Key, first, count)];
            return;
        }

        var length = checked((int)count);
        scratch.Grow(length);
        ReadShares(first, length);
        MakeKeys(bucket, length);
        if (scratch.Nodes.Length == 0)
        {
            scratch.Nodes = new ElementNode[64];
        }

        var used = 1;
        Split(0, first, 0, length, bucket.Level, moved: false, ref used);
        build.BucketNodes[number] = scratch.Nodes.AsSpan(0, used).ToArray();
        Permute(first, length);
    }

    // Rounded to the side that keeps every element inside the box.
    private static float Down(double share)
    {
        var rounded = (float)share;
        return rounded > share ? MathF.BitDecrement(rounded) : rounded;
    }

    private static float Up(double share)
    {
        var rounded = (float)share;
        return rounded < share ? MathF.BitIncrement(rounded) : rounded;
    }

    private static void Gather<T>(SpatialCopy.Region<T> region, long first, ReadOnlySpan<int> order, Span<ulong> room)
        where T : unmanaged
    {
        var values = region.Write(first, order.Length);
        var old = MemoryMarshal.Cast<ulong, T>(room)[..order.Length];
        values.CopyTo(old);
        for (var i = 0; i < order.Length; i++)
        {
            values[i] = old[order[i]];
        }
    }

    // Every element has one key: only the box is left to find.
    private ElementNode MakeSingleCell(ulong key, long first, long count)
    {
        scratch.Grow(BlockLength);
        var node = ElementNode.Empty;
        for (long done = 0; done < count && !build.IsStopped; done += BlockLength)
        {
            var length = (int)Math.Min(BlockLength, count - done);
            ReadShares(first + done, length);
            for (var i = 0; i < length; i++)
            {
                scratch.Order[i] = i;
            }

            Cover(ref node, 0, length);
        }

        node.Set(first, count, key, key);
        return node;
    }

    private void ReadShares(long first, int length)
    {
        ReadOnlySpan<long> rows = default;
        if (index.NeedsRows)
        {
            index.ReadRows(build.Copy!, build.Start, first, scratch.Rows.AsSpan(0, length));
            rows = scratch.Rows.AsSpan(0, length);
        }

        for (var edge = 0; edge < ElementScratch.EdgeCount; edge++)
        {
            var axis = (edge & 1) == 0 ? build.XAxis : build.YAxis;
            var values = scratch.Edge(edge).AsSpan(0, length);
            index.Lane(edge).ReadCopy(build.Copy!, first, rows, axis.Range.Origin, values);
            axis.ToShares(values);
        }
    }

    private void MakeKeys(ElementPartition.Bucket bucket, int length)
    {
        var x0 = scratch.Edge(0).AsSpan(0, length);
        var y0 = scratch.Edge(1).AsSpan(0, length);
        var x1 = scratch.Edge(2).AsSpan(0, length);
        var y1 = scratch.Edge(3).AsSpan(0, length);
        var keys = scratch.Keys.AsSpan(0, length);
        var order = scratch.Order.AsSpan(0, length);
        ElementKey.Fill(x0, y0, x1, y1, keys);
        for (var i = 0; i < keys.Length; i++)
        {
            // A value that changed after the counting may have a key of another bucket. It stays here: its box still holds
            // it, and the version of its column has the index built again.
            if (ElementKey.CellOf(keys[i], bucket.Level) != bucket.Key)
            {
                keys[i] = bucket.Key;
            }

            order[i] = i;
        }
    }

    // Sorts the elements from one place to another, which share a cell of a level, and sets the cell's row. The keys and the
    // order lie in one of two pairs of arrays, and a cut moves them to the other pair; a leaf ends in scratch.Order.
    private void Split(int node, long first, int from, int to, int level, bool moved, ref int used)
    {
        var length = to - from;
        var keys = (moved ? scratch.Longs : scratch.Keys).AsSpan(from, length);
        var made = ElementNode.Empty;
        Span<int> starts = stackalloc int[4];
        var children = 0;
        while (length > index.LeafCapacity && children < 2 && level < ElementKey.Bits)
        {
            // A cell whose elements lie in one child is that child.
            children = CountChildren(keys, 2 * (ElementKey.Bits - ++level), starts);
        }

        if (children < 2)
        {
            var (low, high) = (ulong.MaxValue, 0UL);
            foreach (var key in keys)
            {
                low &= key;
                high |= key;
            }

            made.Set(first + from, length, low, high);
            if (moved)
            {
                scratch.Pass.AsSpan(from, length).CopyTo(scratch.Order.AsSpan(from, length));
            }

            Cover(ref made, from, to);
            scratch.Nodes[node] = made;
            return;
        }

        made.First = first + from;
        made.Count = length;
        made.Level = (byte)(level - 1);
        made.Key = ElementKey.CellOf(keys[0], level - 1);
        made.FirstChild = used;
        made.ChildCount = (byte)children;
        used += children;
        if (used > scratch.Nodes.Length)
        {
            var grown = scratch.Nodes;
            Array.Resize(ref grown, 2 * used);
            scratch.Nodes = grown;
        }

        Cut(from, to, 2 * (ElementKey.Bits - level), starts, moved);
        var row = made.FirstChild;
        for (var child = 0; child < 4; child++)
        {
            var end = child == 3 ? length : starts[child + 1];
            if (end > starts[child])
            {
                Split(row, first, from + starts[child], from + end, level, !moved, ref used);
                made.Cover(scratch.Nodes[row]);
                row++;
            }
        }

        scratch.Nodes[node] = made;
    }

    // Counts the elements of each child by the two bits of the keys at a shift. Returns the number of children that have one,
    // and where each child begins.
    private static int CountChildren(ReadOnlySpan<ulong> keys, int shift, Span<int> starts)
    {
        var (first, second, third) = (0, 0, 0);
        foreach (var key in keys)
        {
            var child = (int)(key >> shift) & 3;
            first += child == 0 ? 1 : 0;
            second += child == 1 ? 1 : 0;
            third += child == 2 ? 1 : 0;
        }

        (starts[0], starts[1], starts[2], starts[3]) = (0, first, first + second, first + second + third);
        return (first > 0 ? 1 : 0) + (second > 0 ? 1 : 0) + (third > 0 ? 1 : 0) + (starts[3] < keys.Length ? 1 : 0);
    }

    // Moves the keys and the order to the other arrays, child by child. The elements of a child keep their order.
    private void Cut(int from, int to, int shift, ReadOnlySpan<int> starts, bool moved)
    {
        var length = to - from;
        var (oldKeys, newKeys) = moved ? (scratch.Longs, scratch.Keys) : (scratch.Keys, scratch.Longs);
        var (oldOrder, newOrder) = moved ? (scratch.Pass, scratch.Order) : (scratch.Order, scratch.Pass);
        var keys = oldKeys.AsSpan(from, length);
        var order = oldOrder.AsSpan(from, length);
        var keysTo = newKeys.AsSpan(from, length);
        var orderTo = newOrder.AsSpan(from, length);
        Span<int> next = stackalloc int[4];
        starts.CopyTo(next);
        for (var i = 0; i < keys.Length; i++)
        {
            var key = keys[i];
            var place = next[(int)(key >> shift) & 3]++;
            keysTo[place] = key;
            orderTo[place] = order[i];
        }
    }

    private void Cover(ref ElementNode node, int from, int to)
    {
        var (x0, y0, x1, y1) = (scratch.Edge(0), scratch.Edge(1), scratch.Edge(2), scratch.Edge(3));
        var (left, low) = (double.PositiveInfinity, double.PositiveInfinity);
        var (right, high) = (double.NegativeInfinity, double.NegativeInfinity);
        foreach (var i in scratch.Order.AsSpan(from, to - from))
        {
            left = double.MinNative(left, double.MinNative(x0[i], x1[i]));
            right = double.MaxNative(right, double.MaxNative(x0[i], x1[i]));
            low = double.MinNative(low, double.MinNative(y0[i], y1[i]));
            high = double.MaxNative(high, double.MaxNative(y0[i], y1[i]));
        }

        node.X0 = Math.Min(node.X0, Down(left));
        node.X1 = Math.Max(node.X1, Up(right));
        node.Y0 = Math.Min(node.Y0, Down(low));
        node.Y1 = Math.Max(node.Y1, Up(high));
    }

    private void Permute(long first, int length)
    {
        var copy = build.Copy!;
        var order = scratch.Order.AsSpan(0, length);
        for (var region = 0; region < copy.RegionCount; region++)
        {
            // The bits of a value are moved whatever its type, so an unsigned integer of the same width stands for it.
            switch (copy.Width(region))
            {
                case sizeof(byte):
                    Gather(copy.GetRegion<byte>(region), first, order, scratch.Longs);
                    break;
                case sizeof(uint):
                    Gather(copy.GetRegion<uint>(region), first, order, scratch.Longs);
                    break;
                default:
                    Gather(copy.GetRegion<ulong>(region), first, order, scratch.Longs);
                    break;
            }
        }
    }
}
