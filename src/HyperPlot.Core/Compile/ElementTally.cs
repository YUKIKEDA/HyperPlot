namespace HyperPlot;

/// <summary>
/// What a recording of elements one by one paints and reads (design §5.5.3 "塗る画素と記録の時間", Issue #829), counted from their
/// edges before anything is recorded: the pixels of their quads clipped to the panel, and the elements.
/// </summary>
/// <remarks>The weights were fitted on the reference machine (docs/benchmarks/r3e5-painted-pixels.md). Nothing here allocates.</remarks>
/// <param name="Pixels">The pixels, in units of the weight of the shape.</param>
/// <param name="Drawn">The elements that touch the panel, each of which makes a record.</param>
/// <param name="Read">The elements that the recording reads, those outside the panel too.</param>
internal readonly record struct ElementTally(double Pixels, long Drawn, long Read)
{
    /// <summary>The GPU's time of a pixel of a rectangle, in ms.</summary>
    internal const double RectPixel = 9.1e-9;

    /// <summary>
    /// The pixels that a rectangle's width on the screen counts beyond what it covers: the GPU shades blocks of pixels, and
    /// those that an edge cuts cost as much as whole ones.
    /// </summary>
    internal const double EdgeWidth = 5.4;

    /// <summary>The same of a rectangle's height, whose blocks are taller: a flat rectangle costs more than an upright one.</summary>
    internal const double EdgeHeight = 8.3;

    /// <summary>The GPU's time of a pixel of a rule's quad in cartesian coordinates, in ms.</summary>
    internal const double RulePixel = 20e-9;

    /// <summary>The GPU's time of a pixel of a segment's or an error bar's quads in cartesian coordinates, in ms.</summary>
    internal const double LinePixel = 34e-9;

    /// <summary>The GPU's time of a pixel of a line's or an arc's quads in polar coordinates, in ms.</summary>
    internal const double PolarPixel = 67e-9;

    /// <summary>The share by which the quads of an arc's sectors, which lie over one another at their ends, pass its ring.</summary>
    internal const double ArcOverlap = 1.37;

    /// <summary>The GPU's time of an element whatever its size, in ms.</summary>
    internal const double PerElement = 3e-6;

    /// <summary>The time of the frame's own thread to read an element, in ms.</summary>
    internal const double CpuRead = 10e-6;

    /// <summary>The time of the frame's own thread to color an element and to write its record, in ms.</summary>
    internal const double CpuDrawn = 45e-6;

    // How far a line's quad reaches on each side past half of the line's width.
    private const double Reach = 1;

    public static ElementTally operator +(ElementTally a, ElementTally b) => new(a.Pixels + b.Pixels, a.Drawn + b.Drawn, a.Read + b.Read);

    /// <summary>Counts a run of elements in a cartesian panel.</summary>
    /// <param name="part">The series.</param>
    /// <param name="lines">The lines from the edges to the panel's pixels.</param>
    /// <param name="view">The panel's view.</param>
    /// <param name="edges">The edges.</param>
    public static ElementTally Of(in ElementPart part, in PartLines lines, in PictureView view, in ElementEdges edges) =>
        part.Form == ElementForm.Rect ? Rects(lines, view, edges) : Lines(part, lines, view.Along.Size, view.Across.Size, edges);

    /// <summary>Counts a run of rules, error bars, or segments in a polar panel, whose edges map to the stretched space of design §4.4.</summary>
    /// <param name="part">The series.</param>
    /// <param name="lines">The lines from the edges to the pixels along x and along y of the stretched space.</param>
    /// <param name="polar">The panel's polar transform.</param>
    /// <param name="edges">The edges.</param>
    public static ElementTally Of(in ElementPart part, in PartLines lines, in PolarTransform polar, in ElementEdges edges)
    {
        var wide = part.Stroke + (2 * Reach);
        var caps = CapsOf(part, wide);
        var (turn, height) = (2 * Math.PI / polar.Circumference, (double)(polar.Radius - polar.Inner));
        var (pixels, drawn) = (0.0, 0L);
        for (var i = 0; i < edges.Count; i++)
        {
            var (x0, y0, x1, y1) = Ends(part.Form, lines, polar.AlongSize, polar.AcrossSize, edges, i);
            var (a0, c0, a1, c1) = polar.ThetaIsX ? (x0, y0, x1, y1) : (y0, x0, y1, x1);

            // The part of the element inside the ring, along which the angle changes in proportion to the radius.
            var (low, high) = (Math.Max(0, Math.Min(c0, c1)), Math.Min(height, Math.Max(c0, c1)));
            var angle = Math.Abs(a1 - a0) * turn;
            if (!(low <= high) || !double.IsFinite(angle) || !edges.HasColor(i))
            {
                continue;
            }

            var whole = Math.Abs(c1 - c0);
            angle *= whole > 0 ? (high - low) / whole : 1;
            var arc = angle * (polar.Inner + ((low + high) / 2)) * ArcOverlap;
            pixels += ((Math.Sqrt((arc * arc) + ((high - low) * (high - low))) + wide) * wide) + caps;
            drawn++;
        }

        return new ElementTally(pixels, drawn, edges.Count);
    }

    /// <summary>Returns the predicted time of the elements.</summary>
    /// <param name="form">What the elements are.</param>
    /// <param name="isPolar">Whether the panel is polar.</param>
    public ElementCost CostOf(ElementForm form, bool isPolar)
    {
        var weight = form switch
        {
            _ when isPolar => PolarPixel,
            ElementForm.Rect => RectPixel,
            ElementForm.Line => LinePixel,
            _ => RulePixel,
        };
        return new ElementCost((Pixels * weight) + (Drawn * PerElement), (Read * CpuRead) + (Drawn * CpuDrawn));
    }

    private static ElementTally Rects(in PartLines lines, in PictureView view, in ElementEdges edges)
    {
        var (along, across) = ((double)view.Along.Size, (double)view.Across.Size);
        var (edgeAlong, edgeAcross) = view.Flipped ? (EdgeHeight, EdgeWidth) : (EdgeWidth, EdgeHeight);
        var (kx, mx, ky, my) = (lines.SlopeX, lines.OffsetX, lines.SlopeY, lines.OffsetY);
        var x0 = edges.X0;
        var y0 = edges.Y0[..x0.Length];
        var x1 = edges.X1[..x0.Length];
        var y1 = edges.Y1[..x0.Length];
        var (pixels, drawn) = (0.0, 0L);
        for (var i = 0; i < x0.Length; i++)
        {
            var (a0, a1) = ((kx * x0[i]) + mx, (kx * x1[i]) + mx);
            var (c0, c1) = ((ky * y0[i]) + my, (ky * y1[i]) + my);
            var width = Math.Min(along, Math.Max(a0, a1)) - Math.Max(0, Math.Min(a0, a1));
            var height = Math.Min(across, Math.Max(c0, c1)) - Math.Max(0, Math.Min(c0, c1));

            // An edge that a scale does not map is NaN, and NaN is at least nothing.
            if (width >= 0 && height >= 0 && edges.HasColor(i))
            {
                pixels += (width + edgeAlong) * (height + edgeAcross);
                drawn++;
            }
        }

        return new ElementTally(pixels, drawn, x0.Length);
    }

    private static ElementTally Lines(in ElementPart part, in PartLines lines, double along, double across, in ElementEdges edges)
    {
        var wide = part.Stroke + (2 * Reach);
        var reach = wide / 2;
        var caps = CapsOf(part, wide);
        var (pixels, drawn) = (0.0, 0L);
        for (var i = 0; i < edges.Count; i++)
        {
            var (x0, y0, x1, y1) = Ends(part.Form, lines, along, across, edges, i);
            var (dx, dy) = (x1 - x0, y1 - y0);
            var (from, to) = (0.0, 1.0);
            if (!Cut(x0, dx, -reach, along + reach, ref from, ref to) || !Cut(y0, dy, -reach, across + reach, ref from, ref to) || !edges.HasColor(i))
            {
                continue;
            }

            var length =
                dx == 0 ? Math.Abs(dy)
                : dy == 0 ? Math.Abs(dx)
                : Math.Sqrt((dx * dx) + (dy * dy));
            pixels += ((((to - from) * length) + wide) * wide) + caps;
            drawn++;
        }

        return new ElementTally(pixels, drawn, edges.Count);
    }

    // The pixels of the quads of an error bar's two caps.
    private static double CapsOf(in ElementPart part, double wide) => part.Cap > 0 ? 2 * ((2 * part.Cap) + wide) * wide : 0;

    // Cuts the share of a line from one end to the other to the part of an axis that a panel shows; false when none is left.
    private static bool Cut(double at, double length, double low, double high, ref double from, ref double to)
    {
        if (length == 0)
        {
            return at >= low && at <= high;
        }

        var (a, b) = ((low - at) / length, (high - at) / length);
        (from, to) = (Math.Max(from, Math.Min(a, b)), Math.Min(to, Math.Max(a, b)));
        return from <= to;
    }

    // The ends of a line in the pixels along x and along y. A rule runs across the whole of the axis it has no place on.
    private static (double X0, double Y0, double X1, double Y1) Ends(
        ElementForm form,
        in PartLines lines,
        double along,
        double across,
        in ElementEdges edges,
        int at
    )
    {
        var (x0, x1) =
            form == ElementForm.RuleAtY ? (0, along) : ((lines.SlopeX * edges.X0[at]) + lines.OffsetX, (lines.SlopeX * edges.X1[at]) + lines.OffsetX);
        var (y0, y1) =
            form == ElementForm.RuleAtX
                ? (0, across)
                : ((lines.SlopeY * edges.Y0[at]) + lines.OffsetY, (lines.SlopeY * edges.Y1[at]) + lines.OffsetY);
        return (x0, y0, x1, y1);
    }
}
