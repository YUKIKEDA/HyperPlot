namespace HyperPlot;

/// <summary>What the elements of a layer are to a picture and to a recording (design §5.5.3 "行 R3e3 の大きなデータの道").</summary>
internal enum ElementForm
{
    /// <summary>Rectangles: rects and bars. The amount of a pixel is the area they cover.</summary>
    Rect,

    /// <summary>Segments, and error bars, whose line alone counts (Issue #504 Decision 27). The amount is their length.</summary>
    Line,

    /// <summary>Lines at an x, over the whole panel along y.</summary>
    RuleAtX,

    /// <summary>Lines at a y, over the whole panel along x.</summary>
    RuleAtY,
}

/// <summary>What the workers read and draw of one series of a layer.</summary>
/// <param name="Form">What the elements are.</param>
/// <param name="Categories">Whether the x is the number of a category.</param>
/// <param name="Input">The edges in the columns, which a sample is read from before the index is there.</param>
/// <param name="Snapshot">The index's answers, or <see langword="null"/> before the first.</param>
/// <param name="Color">The series' color, for a layer without a column of values.</param>
/// <param name="Stroke">The width of the lines, in physical pixels.</param>
/// <param name="Cap">Half of the length of an error bar's caps, in physical pixels, or 0 for none.</param>
/// <param name="Version">The state of the columns, for a series drawn from them; 0 for one with an index, whose snapshot is its state.</param>
internal readonly record struct ElementPart(
    ElementForm Form,
    bool Categories,
    ElementIndexInput Input,
    ElementSnapshot? Snapshot,
    Color Color,
    double Stroke,
    double Cap,
    long Version = 0
)
{
    /// <summary>Returns the lines that take the differences of the part's elements from their origins to a view's pixels.</summary>
    public PartLines LinesIn(in PictureView view, long originX, long originY)
    {
        var (kx, mx) = view.Along.LineFrom(originX, Categories);
        var (ky, my) = view.Across.LineFrom(originY, categories: false);
        return new PartLines(kx, mx, ky, my);
    }

    /// <summary>
    /// Returns the part of the snapshot's space that a rectangle of a view's pixels shows, wider by half of a line's width.
    /// </summary>
    public SpatialRect RectOf(in PictureView view, double along0, double along1, double across0, double across1)
    {
        var lines = LinesIn(view, Snapshot!.XRange.Origin, Snapshot.YRange.Origin);
        var pad = Form == ElementForm.Rect ? 0 : Stroke / 2;
        var (x0, x1) = Ends(lines.SlopeX, lines.OffsetX, along0 - pad, along1 + pad);
        var (y0, y1) = Ends(lines.SlopeY, lines.OffsetY, across0 - pad, across1 + pad);
        return new SpatialRect(x0, x1, y0, y1);

        // A free axis shows every element.
        static (double Low, double High) Ends(double slope, double offset, double from, double to)
        {
            if (slope == 0)
            {
                return (double.NegativeInfinity, double.PositiveInfinity);
            }

            var (a, b) = ((from - offset) / slope, (to - offset) / slope);
            return a < b ? (a, b) : (b, a);
        }
    }
}

/// <summary>The lines from the differences of elements to pixels: the pixel along of x is SlopeX · x + OffsetX, and the pixel across of y likewise.</summary>
internal readonly record struct PartLines(double SlopeX, double OffsetX, double SlopeY, double OffsetY);
