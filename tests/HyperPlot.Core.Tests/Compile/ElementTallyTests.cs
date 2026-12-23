namespace HyperPlot.Tests;

/// <summary>
/// The count of the pixels that a layer's elements paint (design §5.5.3 "塗る画素と記録の時間", Issue #829), against pixels
/// worked out by hand, and the weights that turn it into a time.
/// </summary>
public sealed class ElementTallyTests
{
    private static readonly PartLines Same = new(1, 0, 1, 0);

    /// <summary>A rectangle counts its part inside the panel and the pixels its edges cut; one outside it, or without a place or a color, counts nothing.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A panel of 200 × 100 pixels, a pixel a unit; the corners in both orders.
    ///
    /// Steps:
    /// - Count each of the rectangles alone.
    ///
    /// Expected:
    /// - (width + 5.4)(height + 8.3) of the clipped rectangle on the screen, the two swapped with flipped axes, and 1 drawn; 0 and 0 drawn for the last four. Each is read.
    /// </remarks>
    [Theory]
    [InlineData(10, 20, 40, 60, 1, 30, 40)]
    [InlineData(40, 60, 10, 20, 1, 30, 40)]
    [InlineData(10, 20, 40, 60, 1, 30, 40, true)]
    [InlineData(-1000, -1000, 5000, 5000, 1, 200, 100)]
    [InlineData(190, 90, 300, 300, 1, 10, 10)]
    [InlineData(50, 20, 50, 60, 1, 0, 40)]
    [InlineData(201, 20, 300, 60, 1, double.NaN, 0)]
    [InlineData(10, -30, 40, -1, 1, double.NaN, 0)]
    [InlineData(double.NaN, 20, 40, 60, 1, double.NaN, 0)]
    [InlineData(10, 20, 40, 60, double.NaN, double.NaN, 0)]
    public void Rect_CountsItsPartInThePanel(
        double x0,
        double y0,
        double x1,
        double y1,
        double value,
        double width,
        double height,
        bool flipped = false
    )
    {
        var tally = ElementTally.Of(Part(ElementForm.Rect, 0, 0), Same, View(flipped), new([x0], [y0], [x1], [y1], [value]));
        var isSeen = !double.IsNaN(width);
        var (edgeX, edgeY) = flipped ? (ElementTally.EdgeHeight, ElementTally.EdgeWidth) : (ElementTally.EdgeWidth, ElementTally.EdgeHeight);
        Assert.Equal(isSeen ? (width + edgeX) * (height + edgeY) : 0, tally.Pixels, 9);
        Assert.Equal((isSeen ? 1L : 0L, 1L), (tally.Drawn, tally.Read));
    }

    /// <summary>A line counts its length inside the panel times its quad's width, which is its stroke and a pixel on each side, and an error bar its caps.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A panel of 200 × 100 pixels, a pixel a unit; lines of 2 pixels, whose quads are 4 wide.
    ///
    /// Steps:
    /// - Count each of the lines alone, the last one with caps of 6 pixels.
    ///
    /// Expected:
    /// - (length + 4) · 4: of a line inside, of the diagonal of a 3-4-5 triangle, of a line cut 2 pixels outside the panel on
    ///   both sides, and of a rule, which spans the panel and the reach of its quad whatever its ends; 0 for a line outside.
    ///   The caps add 2 · (6 + 4) · 4.
    /// </remarks>
    [Theory]
    [InlineData(1, 50, 10, 50, 70, 0, 60)]
    [InlineData(1, 50, 10, 80, 50, 0, 50)]
    [InlineData(1, 50, -900, 50, 900, 0, 104)]
    [InlineData(2, 50, 7, 50, 7, 0, 100)]
    [InlineData(3, 7, 50, 7, 50, 0, 200)]
    [InlineData(1, 250, 10, 250, 70, 0, -1)]
    [InlineData(1, 50, 10, 50, 70, 3, 60)]
    public void Line_CountsItsLengthTimesItsQuad(int form, double x0, double y0, double x1, double y1, double cap, double length)
    {
        var tally = ElementTally.Of(Part((ElementForm)form, 2, cap), Same, View(flipped: false), new([x0], [y0], [x1], [y1], []));
        Assert.Equal(length < 0 ? 0 : ((length + 4) * 4) + (cap > 0 ? 80 : 0), tally.Pixels, 9);
        Assert.Equal(length < 0 ? 0 : 1, tally.Drawn);
    }

    /// <summary>
    /// On a polar panel an arc counts its length at its radius, a radial line its length, and an element past the ring nothing.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A ring from radius 20 to 100 pixels, x or y the angle; lines of 2 pixels.
    ///
    /// Steps:
    /// - Count a rule over the whole angle at 30 pixels from the inner edge, one over the whole radius, and one at 90 pixels.
    ///
    /// Expected:
    /// - (2π · 50 · 1.37 + 4) · 4 to a thousandth, for the outer circle is of whole pixels; (80 + 4) · 4; and 0.
    /// </remarks>
    [Theory]
    [InlineData(PolarTheta.X)]
    [InlineData(PolarTheta.Y)]
    public void PolarLine_CountsItsArc(PolarTheta theta)
    {
        var map = new PolarTransform(100, 100, 100, 20, new PolarCoordSpec { Theta = theta });
        var (arc, radial) = theta == PolarTheta.X ? (ElementForm.RuleAtY, ElementForm.RuleAtX) : (ElementForm.RuleAtX, ElementForm.RuleAtY);
        double Pixels(ElementForm form, double at) => ElementTally.Of(Part(form, 2, 0), Same, map, new([at], [at], [at], [at], [])).Pixels;
        Assert.Equal(1, Pixels(arc, 30) / (((2 * Math.PI * 50 * ElementTally.ArcOverlap) + 4) * 4), 3);
        Assert.Equal(84 * 4, Pixels(radial, 30), 6);
        Assert.Equal(0, Pixels(arc, 90));
    }

    /// <summary>The step of a polar layer is the least power of two in time, and smaller again only under 0.8 times the threshold.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Costs of the GPU alone, whose time at step n is 1.56 + G / n ms; the threshold is 14.1 ms, and 0.8 times it 11.28.
    ///
    /// Steps:
    /// - Ask for the next step from a step.
    ///
    /// Expected:
    /// - G = 12: 1 from 1, and 2 from 2, since 13.56 is over 11.28. G = 9: 1 from 2. G = 60: 8 from 1 (9.06; 16.56 at 4), and
    ///   from 8. G = 24: 2 from 1 (13.56), and 4 from 4 (7.56, since 13.56 at 2 is over 11.28). A scale of 2 doubles all: G = 6
    ///   at 2 is 15.12, so 2. The recording's time is thinned too and takes no scale.
    /// </remarks>
    [Theory]
    [InlineData(1, 12, 0, 1, 1)]
    [InlineData(2, 12, 0, 1, 2)]
    [InlineData(2, 9, 0, 1, 1)]
    [InlineData(1, 60, 0, 1, 8)]
    [InlineData(8, 60, 0, 1, 8)]
    [InlineData(1, 24, 0, 1, 2)]
    [InlineData(4, 24, 0, 1, 4)]
    [InlineData(1, 6, 0, 2, 2)]
    [InlineData(1, 0, 24, 2, 4)]
    public void NextStep_IsTheLeastInTime(int current, double gpu, double cpu, double scale, int expected) =>
        Assert.Equal(expected, ElementLayer.NextStep(current, new ElementCost(gpu, cpu), scale));

    private static PictureView View(bool flipped) =>
        new(
            new PictureAxis(new ScaleRange(0, 0, 200), false, 200, null, false),
            new PictureAxis(new ScaleRange(0, 0, 100), false, 100, null, false),
            flipped
        );

    private static ElementPart Part(ElementForm form, double stroke, double cap) => new(form, false, default, null, default, stroke, cap);
}
