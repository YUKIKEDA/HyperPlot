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
        Split(0, first, 0, length, ref used);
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

    private void Split(int node, long first, int from, int to, ref int used)
    {
        var keys = scratch.Keys.AsSpan(from, to - from);
        var (low, high) = (ulong.MaxValue, 0UL);
        foreach (var key in keys)
        {
            low &= key;
            high |= key;
        }

        var made = ElementNode.Empty;
        made.Set(first + from, keys.Length, low, high);
        if (keys.Length <= index.LeafCapacity || low == high)
        {
            Cover(ref made, from, to);
            scratch.Nodes[node] = made;
            return;
        }

        // The cell of the level below, where the keys first differ, has elements in two children or more.
        Span<int> ends = stackalloc int[4];
        Cut(from, to, 2 * (ElementKey.Bits - made.Level - 1), ends);
        made.FirstChild = used;
        for (var child = 0; child < 4; child++)
        {
            made.ChildCount += (byte)(ends[child] > (child == 0 ? 0 : ends[child - 1]) ? 1 : 0);
        }

        used += made.ChildCount;
        if (used > scratch.Nodes.Length)
        {
            var grown = scratch.Nodes;
            Array.Resize(ref grown, 2 * used);
            scratch.Nodes = grown;
        }

        var row = made.FirstChild;
        var start = 0;
        for (var child = 0; child < 4; child++)
        {
            if (ends[child] > start)
            {
                Split(row, first, from + start, from + ends[child], ref used);
                made.Cover(scratch.Nodes[row]);
                row++;
                start = ends[child];
            }
        }

        scratch.Nodes[node] = made;
    }

    // Puts the keys in the order of the two bits at a shift. Elements with the same two bits keep their order.
    private void Cut(int from, int to, int shift, Span<int> ends)
    {
        var length = to - from;
        var keys = scratch.Keys.AsSpan(from, length);
        var order = scratch.Order.AsSpan(from, length);
        ends.Clear();
        foreach (var key in keys)
        {
            ends[(int)(key >> shift) & 3]++;
        }

        Span<int> next = [0, ends[0], ends[0] + ends[1], ends[0] + ends[1] + ends[2]];
        var newKeys = scratch.Longs.AsSpan(0, length);
        var newOrder = scratch.Pass.AsSpan(0, length);
        for (var i = 0; i < keys.Length; i++)
        {
            var key = keys[i];
            var place = next[(int)(key >> shift) & 3]++;
            newKeys[place] = key;
            newOrder[place] = order[i];
        }

        newKeys.CopyTo(keys);
        newOrder.CopyTo(order);
        next.CopyTo(ends);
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
