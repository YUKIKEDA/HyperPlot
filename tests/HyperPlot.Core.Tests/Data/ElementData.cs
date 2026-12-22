namespace HyperPlot.Tests;

/// <summary>
/// Seeded elements for the element index's tests. Every coordinate is a multiple of 1/1024 below 2^20, exact in a double and,
/// below 2^13, in a float, so that the reference decides a touch with integers alone.
/// </summary>
/// <param name="Kind">What the edges are.</param>
/// <param name="X0">The first edges on x.</param>
/// <param name="Y0">The first edges on y.</param>
/// <param name="X1">The second edges on x.</param>
/// <param name="Y1">The second edges on y.</param>
internal sealed record ElementData(ElementKind Kind, double[] X0, double[] Y0, double[] X1, double[] Y1)
{
    /// <summary>The number of units of a value of 1.</summary>
    public const int Unit = 1024;

    /// <summary>The side of the square that holds the elements, in units.</summary>
    public const int Side = 1 << 22;

    /// <summary>Gets the number of elements.</summary>
    public int Count => X0.Length;

    /// <summary>Makes the elements of a named shape.</summary>
    public static ElementData Make(string shape, int count, int seed)
    {
        var random = new Random(seed);
        var kind = shape is "segments" or "rules" or "long-segments" ? ElementKind.Segment : ElementKind.Rect;
        var made = new ElementData(kind, new double[count], new double[count], new double[count], new double[count]);
        for (var i = 0; i < count; i++)
        {
            int x = random.Next(Side);
            int y = random.Next(Side);
            var (w, h) = shape switch
            {
                "rects" => (random.Next(Side >> 7), random.Next(Side >> 7)),

                // From a unit to the whole square, each power of two as likely as another.
                "sizes" => (random.Next(1 << random.Next(1, 23)), random.Next(1 << random.Next(1, 23))),
                "bars" => (Side / count, random.Next(Side)),
                "segments" => (random.Next(-(Side >> 6), Side >> 6), random.Next(-(Side >> 6), Side >> 6)),
                "long-segments" => (random.Next(-Side, Side), random.Next(-Side, Side)),
                "rules" => (0, Side),
                "points" => (0, 0),
                "clusters" => (random.Next(64), random.Next(64)),
                "duplicates" => (3000, 5000),
                "one-place" => (7000, 9000),
                _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "No such shape."),
            };
            (x, y) = shape switch
            {
                "bars" => ((int)((long)Side * i / count), 0),
                "rules" => (x, 0),

                // Eight places, most elements at a few units of one.
                "clusters" => (((x & 7) * (Side >> 3)) + random.Next(200), ((x & 7) * (Side >> 3)) + random.Next(200)),
                "duplicates" => ((x & 15) << 18, (y & 15) << 18),
                "one-place" => (Side / 2, Side / 2),
                _ => (x, y),
            };
            made.Set(i, x, y, x + w, y + h);
        }

        return made;
    }

    /// <summary>Sets one element in units.</summary>
    public void Set(int i, long x0, long y0, long x1, long y1)
    {
        X0[i] = (double)x0 / Unit;
        Y0[i] = (double)y0 / Unit;
        X1[i] = (double)x1 / Unit;
        Y1[i] = (double)y1 / Unit;
    }

    /// <summary>Returns whether an element has a point in a closed view, decided with integers. An element with an edge that is not finite has none.</summary>
    /// <remarks>
    /// A segment is cut by the view's four half planes one after another, and the share of it that is left is kept as a pair of
    /// fractions: the code under test looks at the corners of the view instead.
    /// </remarks>
    public bool Hits(int i, in Box view)
    {
        if (!(double.IsFinite(X0[i]) && double.IsFinite(Y0[i]) && double.IsFinite(X1[i]) && double.IsFinite(Y1[i])))
        {
            return false;
        }

        var (x0, y0) = ((Int128)(X0[i] * Unit), (Int128)(Y0[i] * Unit));
        var (x1, y1) = ((Int128)(X1[i] * Unit), (Int128)(Y1[i] * Unit));
        if (Kind == ElementKind.Rect)
        {
            return Overlaps(x0, x1, view.Left, view.Right) && Overlaps(y0, y1, view.Low, view.High);
        }

        // The share of the segment in the view so far, from a / b to c / d, with b and d above 0.
        var (from, to) = ((Num: (Int128)0, Den: (Int128)1), (Num: (Int128)1, Den: (Int128)1));
        return Cut(x0 - view.Left, x1 - x0, ref from, ref to)
            && Cut(view.Right - x0, x0 - x1, ref from, ref to)
            && Cut(y0 - view.Low, y1 - y0, ref from, ref to)
            && Cut(view.High - y0, y0 - y1, ref from, ref to);
    }

    /// <summary>Counts the elements that have a point in a view, one by one.</summary>
    public long CountHits(in Box view)
    {
        var count = 0L;
        for (var i = 0; i < Count; i++)
        {
            count += Hits(i, view) ? 1 : 0;
        }

        return count;
    }

    // Two closed intervals, the first with its ends in either order.
    private static bool Overlaps(Int128 a, Int128 b, long low, long high) => !((a < low && b < low) || (a > high && b > high));

    // Keeps the shares t with start + t · change ≥ 0. Returns whether any is left.
    private static bool Cut(Int128 start, Int128 change, ref (Int128 Num, Int128 Den) from, ref (Int128 Num, Int128 Den) to)
    {
        if (change == 0)
        {
            return start >= 0;
        }

        // t ≥ −start / change when the value grows, and t ≤ −start / change when it falls.
        var at = change > 0 ? (Num: -start, Den: change) : (Num: start, Den: -change);
        if (change > 0)
        {
            from = at.Num * from.Den > from.Num * at.Den ? at : from;
        }
        else
        {
            to = at.Num * to.Den < to.Num * at.Den ? at : to;
        }

        return from.Num * to.Den <= to.Num * from.Den;
    }

    /// <summary>A closed view in units.</summary>
    internal readonly record struct Box(long Left, long Right, long Low, long High)
    {
        /// <summary>Returns the view as differences from the origins of a snapshot.</summary>
        public SpatialRect From(ElementSnapshot snapshot) =>
            new(
                Difference(Left, snapshot.XRange.Origin),
                Difference(Right, snapshot.XRange.Origin),
                Difference(Low, snapshot.YRange.Origin),
                Difference(High, snapshot.YRange.Origin)
            );

        // Exact: the origins of the tests' ranges lie among the values.
        private static double Difference(long units, long origin) => (double)(units - (origin * Unit)) / Unit;
    }

    /// <summary>Returns seeded views: of every size, zoomed on one axis, of no size, and with their edges on the edges of elements.</summary>
    public IEnumerable<Box> Views(int count, int seed)
    {
        var random = new Random(seed);
        yield return new Box(-Side, 3L * Side, -Side, 3L * Side);
        yield return new Box(0, Side, 0, Side);
        yield return new Box((2L * Side) + Unit, 3L * Side, 0, Side);
        for (var n = 0; n < count; n++)
        {
            var width = Side >> random.Next(0, 22);
            var height = Side >> random.Next(0, 22);
            var (left, low) = ((long)random.Next(Side), (long)random.Next(Side));
            var i = random.Next(Count);
            var finite = double.IsFinite(X0[i] + Y0[i] + X1[i] + Y1[i]);
            yield return (n & 7) switch
            {
                0 => new Box(left, left + width, -Side, 3L * Side),
                1 => new Box(-Side, 3L * Side, low, low + height),
                2 => new Box(left, left, low, low),

                // The view begins or ends where an element does, or a unit past it.
                3 when finite => Around((long)(Math.Max(X0[i], X1[i]) * Unit), (long)(Math.Max(Y0[i], Y1[i]) * Unit), width, height),
                4 when finite => Around((long)(Math.Min(X0[i], X1[i]) * Unit) - width, (long)(Math.Min(Y0[i], Y1[i]) * Unit) - height, width, height),
                5 when finite => Around((long)(X1[i] * Unit) + 1, (long)(Y1[i] * Unit), width, height),
                6 when finite => Around((long)(X0[i] * Unit) - (width / 2), (long)(Y0[i] * Unit) - (height / 2), width, height),
                _ => Around(left, low, width, height),
            };
        }
    }

    private static Box Around(long left, long low, long width, long height) => new(left, left + width, low, low + height);
}
