namespace HyperPlot;

/// <summary>
/// The elements of a layer in one view, which a worker read from the index (design §5.5.3 "行 R3e3 の大きなデータの道"): at most
/// <see cref="LayerPlan.MaxElements"/> of all series together, each series' in the order of its rows, as the frame records
/// them. The frame records them again for a view that they cover without another read.
/// </summary>
/// <param name="view">The view that holds every element of the set.</param>
/// <param name="state">The number of the state of the snapshots read.</param>
/// <param name="parts">The number of series.</param>
internal sealed class ElementSet(in PictureView view, long state, int parts)
{
    /// <summary>Gets the view that holds every element of the set.</summary>
    public PictureView View { get; } = view;

    /// <summary>Gets the number of the state of the snapshots read.</summary>
    public long State { get; } = state;

    /// <summary>Gets each series' elements.</summary>
    public Part[] Parts { get; } = new Part[parts];

    /// <summary>
    /// Reads the elements of a view on a worker: of a view wider by a quarter on each side when they are few enough, so that a
    /// small pan reads nothing.
    /// </summary>
    /// <param name="pool">The pool.</param>
    /// <param name="parts">The series, each with a snapshot.</param>
    /// <param name="view">The view.</param>
    /// <param name="state">The number of the state of the snapshots.</param>
    /// <returns>The set, or <see langword="null"/> when the view holds more than <see cref="LayerPlan.MaxElements"/>.</returns>
    public static async Task<ElementSet?> Read(PlotWorkerPool pool, ElementPart[] parts, PictureView view, long state)
    {
        foreach (var part in parts)
        {
            _ = part.Snapshot!.TryAddReference();
        }

        try
        {
            ElementSet? made = null;
            await pool.RunChunks(1, _ => made = ReadHere(parts, view, state), first: true).ConfigureAwait(false);
            return made;
        }
        finally
        {
            foreach (var part in parts)
            {
                part.Snapshot!.Release();
            }
        }
    }

    private static ElementSet? ReadHere(ElementPart[] parts, in PictureView view, long state)
    {
        const double Margin = 0.25;
        var wide = new PictureView(view.Along.Widened(Margin), view.Across.Widened(Margin), view.Flipped);
        var count = 0L;
        foreach (ref readonly var part in parts.AsSpan())
        {
            var rect = part.RectOf(wide, 0, wide.Along.Size, 0, wide.Across.Size);
            count += part.Snapshot!.CountAtMost(rect, 0, 0, LayerPlan.MaxElements, default).Elements;
        }

        var held = count <= LayerPlan.MaxElements ? wide : view;
        var set = new ElementSet(held, state, parts.Length);
        var left = LayerPlan.MaxElements;
        for (var at = 0; at < parts.Length; at++)
        {
            var part = parts[at];
            var rect = part.RectOf(held, 0, held.Along.Size, 0, held.Across.Size);
            if (Part.Read(part, rect, left) is not { } read)
            {
                return null;
            }

            set.Parts[at] = read;
            left -= read.Count;
        }

        return set;
    }

    /// <summary>The elements of a series: their rows, their edges as differences from the snapshot's origins, and their values.</summary>
    internal sealed class Part
    {
        private Part(long originX, long originY, int count, bool hasValues)
        {
            (OriginX, OriginY, Count) = (originX, originY, count);
            (Rows, X0, Y0, X1, Y1) = (new long[count], new double[count], new double[count], new double[count], new double[count]);
            Values = hasValues ? new double[count] : [];
        }

        /// <summary>Gets the origin of the edges on x.</summary>
        public long OriginX { get; }

        /// <summary>Gets the origin of the edges on y.</summary>
        public long OriginY { get; }

        /// <summary>Gets the number of elements.</summary>
        public int Count { get; }

        /// <summary>Gets the rows, in increasing order.</summary>
        public long[] Rows { get; }

        /// <summary>Gets the first edges on x.</summary>
        public double[] X0 { get; }

        /// <summary>Gets the first edges on y.</summary>
        public double[] Y0 { get; }

        /// <summary>Gets the second edges on x.</summary>
        public double[] X1 { get; }

        /// <summary>Gets the second edges on y.</summary>
        public double[] Y1 { get; }

        /// <summary>Gets the values, or nothing for a layer without them.</summary>
        public double[] Values { get; }

        /// <summary>Reads the elements of a series that have a point in a rectangle, or <see langword="null"/> when they are more than a limit.</summary>
        public static Part? Read(in ElementPart part, in SpatialRect rect, int limit)
        {
            const int Block = 256;
            var snapshot = part.Snapshot!;
            var kind = part.Input.Kind;
            var ranges = new ElementRange[64];
            var found = snapshot.CountAtMost(rect, 0, 0, long.MaxValue, ranges);
            if (found.Ranges > ranges.Length)
            {
                ranges = new ElementRange[found.Ranges];
                _ = snapshot.CountAtMost(rect, 0, 0, long.MaxValue, ranges);
            }

            // The places in the index of the elements that lie in the rectangle, and their rows.
            Span<double> edges = stackalloc double[4 * Block];
            Span<long> rows = stackalloc long[Block];
            var (places, keys, count) = (new long[Math.Min(limit, found.Elements)], new long[Math.Min(limit, found.Elements)], 0);
            foreach (var range in ranges.AsSpan(0, found.Ranges))
            {
                for (var done = 0L; done < range.Count; done += Block)
                {
                    var length = (int)Math.Min(Block, range.Count - done);
                    var x0 = edges[..length];
                    var y0 = edges.Slice(Block, length);
                    var x1 = edges.Slice(2 * Block, length);
                    var y1 = edges.Slice(3 * Block, length);
                    snapshot.ReadElements(range.First + done, x0, y0, x1, y1);
                    snapshot.ReadRows(range.First + done, rows[..length]);
                    for (var i = 0; i < length; i++)
                    {
                        if (!ElementHit.Test(kind, x0[i], y0[i], x1[i], y1[i], rect))
                        {
                            continue;
                        }

                        if (count == limit)
                        {
                            return null;
                        }

                        (places[count], keys[count]) = (range.First + done + i, rows[i]);
                        count++;
                    }
                }
            }

            keys.AsSpan(0, count).Sort(places.AsSpan(0, count), static (a, b) => a.CompareTo(b));
            var made = new Part(snapshot.XRange.Origin, snapshot.YRange.Origin, count, part.Input.Values is not null);
            keys.AsSpan(0, count).CopyTo(made.Rows);
            for (var i = 0; i < count; i++)
            {
                snapshot.ReadElements(places[i], made.X0.AsSpan(i, 1), made.Y0.AsSpan(i, 1), made.X1.AsSpan(i, 1), made.Y1.AsSpan(i, 1));
                if (made.Values.Length > 0)
                {
                    snapshot.ReadValues(places[i], made.Values.AsSpan(i, 1));
                }
            }

            return made;
        }
    }
}
