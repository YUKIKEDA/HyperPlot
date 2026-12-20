// SPIKE (row R3e3, Issue #515). Not product code.
using System.Diagnostics;
using System.Runtime.Intrinsics.X86;

namespace HyperPlot.ElementDensity;

/// <summary>
/// A loose quadtree over the elements' centers, kept in the form of the spatial tile index (design §3.4): the elements are
/// sorted by a key, and a table of cells over the sorted order holds each cell's first element and count. An element goes
/// in by its center, in a group by the levels of its width and height: ℓx is the deepest level whose cell is at least the
/// element's width, ℓy the same for the height. Every element of group (ℓx, ℓy) whose center is in a cell lies inside the
/// cell widened by half a cell of level ℓx in x and of level ℓy in y. The isotropic form (a classic loose quadtree with a
/// loose factor of 2) takes ℓ = min(ℓx, ℓy) for both axes.
/// </summary>
public sealed class ElementIndex
{
    public const int Bits = 27;
    public const int MaxLevel = 26;

    public struct Node
    {
        public int First;
        public int Count;
        public int Child; // first of 4 children, or -1 for a leaf
        public int Ix;
        public int Iy;
        public int Level;
    }

    /// <summary>The bounding box of a cell's elements (the union of their boxes), when the index keeps boxes.</summary>
    public struct Box
    {
        public double X0, Y0, X1, Y1;
    }

    public struct Group
    {
        public int Lx;
        public int Ly;
        public int First;
        public int Count;
        public int Root;
    }

    public readonly Elements Src;
    public readonly bool Isotropic;
    public readonly int LeafCapacity;
    public ulong[] Keys = [];
    public int[] Order = [];
    public double[] SX0 = [], SY0 = [], SX1 = [], SY1 = [];
    public float[] SV = [];
    public Group[] Groups = [];
    public Node[] Nodes = [];
    public Box[] Boxes = [];
    public bool UseBoxes;

    /// <summary>With boxes: a cell inside the view widened by its group's half extents also counts whole (bounds the work).</summary>
    public bool Loose;

    /// <summary>Group levels are taken in steps of 2^Shift (coarser groups, fewer of them; extents rounded up).</summary>
    public int Shift;
    public int NodeCount;
    public double SortMs, CopyMs, TreeMs, KeyMs;

    public ElementIndex(Elements src, bool isotropic, int leafCapacity, bool copy = true, bool boxes = false, bool loose = false, int shift = 0)
    {
        UseBoxes = boxes;
        Loose = loose;
        Shift = shift;
        Src = src;
        Isotropic = isotropic;
        LeafCapacity = leafCapacity;
        var sw = Stopwatch.StartNew();
        var n = src.N;
        Keys = new ulong[n];
        Order = new int[n];
        var keys = Keys;
        var order = Order;
        Parallel.For(0, 64, Opt.Workers, p =>
        {
            var from = (int)((long)n * p / 64);
            var to = (int)((long)n * (p + 1) / 64);
            for (var i = from; i < to; i++)
            {
                src.Box(i, out var x0, out var y0, out var x1, out var y1);
                var lx = LevelOf(x1 - x0);
                var ly = LevelOf(y1 - y0);
                if (isotropic)
                {
                    lx = ly = Math.Min(lx, ly);
                }

                lx = (lx >> shift) << shift;
                ly = (ly >> shift) << shift;

                var qx = Quantize((x0 + x1) * 0.5);
                var qy = Quantize((y0 + y1) * 0.5);
                keys[i] = ((ulong)((lx * 32) + ly) << (2 * Bits)) | Morton(qx, qy);
                order[i] = i;
            }
        });
        KeyMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        ParallelSort.Sort(keys, order);
        SortMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        if (copy)
        {
            SX0 = new double[n];
            SY0 = new double[n];
            SX1 = new double[n];
            SY1 = new double[n];
            SV = new float[n];
            var (sx0, sy0, sx1, sy1, sv) = (SX0, SY0, SX1, SY1, SV);
            Parallel.For(0, 64, Opt.Workers, p =>
            {
                var from = (int)((long)n * p / 64);
                var to = (int)((long)n * (p + 1) / 64);
                for (var i = from; i < to; i++)
                {
                    var o = order[i];
                    sx0[i] = src.X0[o];
                    sy0[i] = src.Y0[o];
                    sx1[i] = src.X1[o];
                    sy1[i] = src.Y1[o];
                    sv[i] = src.V[o];
                }
            });
        }

        CopyMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        BuildTree();
        if (boxes)
        {
            BuildBoxes();
        }

        TreeMs = sw.Elapsed.TotalMilliseconds;
    }

    // Children come after their parent in the table, so one pass from the end makes every box from its leaves up.
    void BuildBoxes()
    {
        Boxes = new Box[NodeCount];
        var nodes = Nodes;
        var boxes = Boxes;
        // The leaves first, on the workers.
        Parallel.For(0, 64, Opt.Workers, p =>
        {
            var from = (int)((long)NodeCount * p / 64);
            var to = (int)((long)NodeCount * (p + 1) / 64);
            for (var id = from; id < to; id++)
            {
                ref readonly var nd = ref nodes[id];
                if (nd.Child >= 0)
                {
                    continue;
                }

                var b = new Box { X0 = double.MaxValue, Y0 = double.MaxValue, X1 = double.MinValue, Y1 = double.MinValue };
                for (var k = nd.First; k < nd.First + nd.Count; k++)
                {
                    b.X0 = Math.Min(b.X0, Math.Min(SX0[k], SX1[k]));
                    b.X1 = Math.Max(b.X1, Math.Max(SX0[k], SX1[k]));
                    b.Y0 = Math.Min(b.Y0, Math.Min(SY0[k], SY1[k]));
                    b.Y1 = Math.Max(b.Y1, Math.Max(SY0[k], SY1[k]));
                }

                boxes[id] = b;
            }
        });
        for (var id = NodeCount - 1; id >= 0; id--)
        {
            ref readonly var nd = ref nodes[id];
            if (nd.Child < 0)
            {
                continue;
            }

            var b = new Box { X0 = double.MaxValue, Y0 = double.MaxValue, X1 = double.MinValue, Y1 = double.MinValue };
            for (var q = 0; q < 4; q++)
            {
                if (nodes[nd.Child + q].Count == 0)
                {
                    continue;
                }

                ref readonly var c = ref boxes[nd.Child + q];
                b.X0 = Math.Min(b.X0, c.X0);
                b.Y0 = Math.Min(b.Y0, c.Y0);
                b.X1 = Math.Max(b.X1, c.X1);
                b.Y1 = Math.Max(b.Y1, c.Y1);
            }

            boxes[id] = b;
        }
    }

    public static int LevelOf(double extent)
    {
        if (!(extent > 0))
        {
            return MaxLevel;
        }

        // The deepest level L with 2^-L ≥ extent.
        var l = (int)Math.Floor(-Math.Log2(extent));
        if (l < 0)
        {
            return 0;
        }

        // Guard the rounding of Log2: 2^-l must be at least the extent.
        while (l > 0 && Math.ScaleB(1.0, -l) < extent)
        {
            l--;
        }

        return Math.Min(l, MaxLevel);
    }

    public static uint Quantize(double v) => (uint)Math.Clamp((long)(v * (1L << Bits)), 0, (1L << Bits) - 1);

    public static ulong Morton(uint x, uint y) =>
        Bmi2.X64.IsSupported
            ? Bmi2.X64.ParallelBitDeposit(x, 0x5555555555555555UL) | Bmi2.X64.ParallelBitDeposit(y, 0xAAAAAAAAAAAAAAAAUL)
            : Spread(x) | (Spread(y) << 1);

    static ulong Spread(uint v)
    {
        ulong x = v;
        x = (x | (x << 16)) & 0x0000FFFF0000FFFFUL;
        x = (x | (x << 8)) & 0x00FF00FF00FF00FFUL;
        x = (x | (x << 4)) & 0x0F0F0F0F0F0F0F0FUL;
        x = (x | (x << 2)) & 0x3333333333333333UL;
        x = (x | (x << 1)) & 0x5555555555555555UL;
        return x;
    }

    void BuildTree()
    {
        var n = Src.N;
        var groups = new List<Group>();
        var i = 0;
        while (i < n)
        {
            var g = Keys[i] >> (2 * Bits);
            var j = i;
            // Galloping to the end of the group.
            var step = 1;
            while (j + step < n && (Keys[j + step] >> (2 * Bits)) == g)
            {
                j += step;
                step *= 2;
            }

            while (step > 0)
            {
                if (j + step < n && (Keys[j + step] >> (2 * Bits)) == g)
                {
                    j += step;
                }

                step /= 2;
            }

            groups.Add(new Group { Lx = (int)(g / 32), Ly = (int)(g % 32), First = i, Count = j + 1 - i });
            i = j + 1;
        }

        Nodes = new Node[Math.Max(16, (int)Math.Min(int.MaxValue / 2, (long)n / LeafCapacity * 8) + (groups.Count * 8))];
        NodeCount = 0;
        var gs = groups.ToArray();
        for (var k = 0; k < gs.Length; k++)
        {
            gs[k].Root = NodeCount++;
            Nodes[gs[k].Root] = new Node { First = gs[k].First, Count = gs[k].Count, Child = -1, Level = 0 };
            Split(gs[k].Root);
        }

        Groups = gs;
    }

    void Split(int root)
    {
        var stack = new Stack<int>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            var nd = Nodes[id];
            if (nd.Count <= LeafCapacity || nd.Level >= Bits)
            {
                continue;
            }

            // Same center grid cell for all: a coincident leaf.
            var lo = Keys[nd.First] & ((1UL << (2 * Bits)) - 1);
            var hi = Keys[nd.First + nd.Count - 1] & ((1UL << (2 * Bits)) - 1);
            if (lo == hi)
            {
                continue;
            }

            if (NodeCount + 4 > Nodes.Length)
            {
                Array.Resize(ref Nodes, Nodes.Length * 2);
            }

            var child = NodeCount;
            NodeCount += 4;
            var shift = 2 * (Bits - nd.Level - 1);
            var start = nd.First;
            var end = nd.First + nd.Count;
            var at = start;
            for (var q = 0; q < 4; q++)
            {
                var stop = q == 3 ? end : LowerBound(at, end, (ulong)(q + 1), shift);
                var cx = (nd.Ix * 2) + (q & 1);
                var cy = (nd.Iy * 2) + (q >> 1);
                Nodes[child + q] = new Node { First = at, Count = stop - at, Child = -1, Ix = cx, Iy = cy, Level = nd.Level + 1 };
                if (stop - at > LeafCapacity)
                {
                    stack.Push(child + q);
                }

                at = stop;
            }

            Nodes[id].Child = child;
        }
    }

    // The first position in [from, to) whose 2 Morton bits at the shift are at least q.
    int LowerBound(int from, int to, ulong q, int shift)
    {
        while (from < to)
        {
            var mid = (int)(((uint)from + (uint)to) >> 1);
            if (((Keys[mid] >> shift) & 3) < q)
            {
                from = mid + 1;
            }
            else
            {
                to = mid;
            }
        }

        return from;
    }

    public long TableBytes => ((long)NodeCount * (UseBoxes ? 24 + 16 : 24)) + ((long)Groups.Length * 20);

    /// <summary>Statistics of one count.</summary>
    public struct CountResult
    {
        public long Upper;
        public long Exact;
        public long Nodes;
        public long Tests;
    }

    /// <summary>
    /// Counts the elements in a view. Upper: cells inside the widened view count whole, cells across its edge are split down
    /// to a leaf or to a cell no larger than a pixel on both axes, and count whole there. With exactLeaves, a leaf across
    /// the edge tests its elements against the view instead (only above the pixel stop).
    /// </summary>
    public CountResult Count(double vx0, double vy0, double vx1, double vy1, double px, double py, bool exactLeaves, List<(int From, int To)>? gather = null)
    {
        var r = default(CountResult);
        Span<int> stack = stackalloc int[4 * 64];
        foreach (ref readonly var g in Groups.AsSpan())
        {
            var ex = Math.ScaleB(1.0, -(g.Lx + 1));
            var ey = Math.ScaleB(1.0, -(g.Ly + 1));
            var e0x = vx0 - ex;
            var e1x = vx1 + ex;
            var e0y = vy0 - ey;
            var e1y = vy1 + ey;
            var sp = 0;
            stack[sp++] = g.Root;
            while (sp > 0)
            {
                var id = stack[--sp];
                ref readonly var nd = ref Nodes[id];
                if (nd.Count == 0)
                {
                    continue;
                }

                r.Nodes++;
                var s = Math.ScaleB(1.0, -nd.Level);
                bool inside;
                double sx = s, sy = s;
                if (UseBoxes)
                {
                    // The cell's elements' own box against the view itself.
                    ref readonly var b = ref Boxes[id];
                    if (b.X1 < vx0 || b.X0 > vx1 || b.Y1 < vy0 || b.Y0 > vy1)
                    {
                        continue;
                    }

                    inside = b.X0 >= vx0 && b.X1 <= vx1 && b.Y0 >= vy0 && b.Y1 <= vy1;
                    sx = b.X1 - b.X0;
                    sy = b.Y1 - b.Y0;
                    if (!inside && Loose)
                    {
                        var cx0 = nd.Ix * s;
                        var cy0 = nd.Iy * s;
                        inside = cx0 >= e0x && cx0 + s <= e1x && cy0 >= e0y && cy0 + s <= e1y;
                    }
                }
                else
                {
                    var cx0 = nd.Ix * s;
                    var cy0 = nd.Iy * s;
                    var cx1 = cx0 + s;
                    var cy1 = cy0 + s;
                    if (cx1 < e0x || cx0 > e1x || cy1 < e0y || cy0 > e1y)
                    {
                        continue;
                    }

                    inside = cx0 >= e0x && cx1 <= e1x && cy0 >= e0y && cy1 <= e1y;
                }

                if (inside || (sx <= px && sy <= py) || (nd.Child < 0 && !exactLeaves))
                {
                    r.Upper += nd.Count;
                    gather?.Add((nd.First, nd.First + nd.Count));
                    continue;
                }

                if (nd.Child < 0)
                {
                    // An exact test of the leaf's elements.
                    r.Tests += nd.Count;
                    var c = 0;
                    for (var k = nd.First; k < nd.First + nd.Count; k++)
                    {
                        if (Hits(k, vx0, vy0, vx1, vy1))
                        {
                            c++;
                        }
                    }

                    r.Upper += c;
                    gather?.Add((nd.First, nd.First + nd.Count));
                    continue;
                }

                for (var q = 3; q >= 0; q--)
                {
                    stack[sp++] = nd.Child + q;
                }
            }
        }

        return r;
    }

    /// <summary>Whether the sorted element k has a point in the view (closed boxes; segments by clipping).</summary>
    public bool Hits(int k, double vx0, double vy0, double vx1, double vy1) =>
        Geometry.Hits(Src.Kind, SX0[k], SY0[k], SX1[k], SY1[k], vx0, vy0, vx1, vy1);
}

public static class Geometry
{
    public static bool Hits(Kind kind, double x0, double y0, double x1, double y1, double vx0, double vy0, double vx1, double vy1)
    {
        var bx0 = Math.Min(x0, x1);
        var bx1 = Math.Max(x0, x1);
        var by0 = Math.Min(y0, y1);
        var by1 = Math.Max(y0, y1);
        if (bx1 < vx0 || bx0 > vx1 || by1 < vy0 || by0 > vy1)
        {
            return false;
        }

        if (kind == Kind.Rect)
        {
            return true;
        }

        // Liang–Barsky clip of the segment to the view.
        double t0 = 0, t1 = 1;
        var dx = x1 - x0;
        var dy = y1 - y0;
        return Clip(-dx, x0 - vx0, ref t0, ref t1) && Clip(dx, vx1 - x0, ref t0, ref t1)
            && Clip(-dy, y0 - vy0, ref t0, ref t1) && Clip(dy, vy1 - y0, ref t0, ref t1);
    }

    static bool Clip(double p, double q, ref double t0, ref double t1)
    {
        if (p == 0)
        {
            return q >= 0;
        }

        var r = q / p;
        if (p < 0)
        {
            if (r > t1)
            {
                return false;
            }

            if (r > t0)
            {
                t0 = r;
            }
        }
        else
        {
            if (r < t0)
            {
                return false;
            }

            if (r < t1)
            {
                t1 = r;
            }
        }

        return true;
    }

    /// <summary>The exact count by a scan of every element (the safe side: work in proportion to the elements).</summary>
    public static long BruteCount(Elements e, double vx0, double vy0, double vx1, double vy1)
    {
        long total = 0;
        var n = e.N;
        Parallel.For(0, 64, Opt.Workers, () => 0L, (p, _, acc) =>
        {
            var from = (int)((long)n * p / 64);
            var to = (int)((long)n * (p + 1) / 64);
            for (var i = from; i < to; i++)
            {
                if (Hits(e.Kind, e.X0[i], e.Y0[i], e.X1[i], e.Y1[i], vx0, vy0, vx1, vy1))
                {
                    acc++;
                }
            }

            return acc;
        }, acc => Interlocked.Add(ref total, acc));
        return total;
    }
}

public static class Opt
{
    public static ParallelOptions Workers = new() { MaxDegreeOfParallelism = 8 };
}

/// <summary>A sample sort of (key, payload) pairs on the workers.</summary>
public static class ParallelSort
{
    public static void Sort(ulong[] keys, int[] payload)
    {
        var n = keys.Length;
        const int B = 512;
        if (n < 1 << 16)
        {
            Array.Sort(keys, payload);
            return;
        }

        var r = new Rng(12345);
        var sample = new ulong[B * 32];
        for (var i = 0; i < sample.Length; i++)
        {
            sample[i] = keys[(int)(r.Next() % (ulong)n)];
        }

        Array.Sort(sample);
        var split = new ulong[B - 1];
        for (var i = 0; i < B - 1; i++)
        {
            split[i] = sample[(i + 1) * 32];
        }

        const int P = 64;
        var counts = new int[P, B];
        var bucketOf = new ushort[n];
        Parallel.For(0, P, Opt.Workers, p =>
        {
            var from = (int)((long)n * p / P);
            var to = (int)((long)n * (p + 1) / P);
            for (var i = from; i < to; i++)
            {
                var b = UpperBound(split, keys[i]);
                bucketOf[i] = (ushort)b;
                counts[p, b]++;
            }
        });
        var offsets = new int[P, B];
        var bucketStart = new int[B + 1];
        var acc = 0;
        for (var b = 0; b < B; b++)
        {
            bucketStart[b] = acc;
            for (var p = 0; p < P; p++)
            {
                offsets[p, b] = acc;
                acc += counts[p, b];
            }
        }

        bucketStart[B] = acc;
        var k2 = new ulong[n];
        var p2 = new int[n];
        Parallel.For(0, P, Opt.Workers, p =>
        {
            var from = (int)((long)n * p / P);
            var to = (int)((long)n * (p + 1) / P);
            var off = new int[B];
            for (var b = 0; b < B; b++)
            {
                off[b] = offsets[p, b];
            }

            for (var i = from; i < to; i++)
            {
                var at = off[bucketOf[i]]++;
                k2[at] = keys[i];
                p2[at] = payload[i];
            }
        });
        Parallel.For(0, B, Opt.Workers, b =>
        {
            var s = bucketStart[b];
            var len = bucketStart[b + 1] - s;
            Array.Sort(k2, p2, s, len);
            Array.Copy(k2, s, keys, s, len);
            Array.Copy(p2, s, payload, s, len);
        });
    }

    static int UpperBound(ulong[] split, ulong key)
    {
        int lo = 0, hi = split.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (split[mid] <= key)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }
}
