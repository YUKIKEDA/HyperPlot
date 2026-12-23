namespace HyperPlot;

/// <summary>
/// One axis of the view a picture is made for (design §5.5.3 "1 つの画面の密度"): the part of the scale space it shows and the
/// physical pixels it shows it on. Two frames with equal axes show the same picture.
/// </summary>
/// <param name="Domain">The range of the scale space, or of a band axis's positions.</param>
/// <param name="Descending">Whether the pixels decrease as the values increase.</param>
/// <param name="Size">The pixels.</param>
/// <param name="Band">The bands of a categorical axis, or <see langword="null"/>.</param>
/// <param name="IsFree">Whether what is drawn runs across the whole axis at every value of it, as a rule does: the domain is then the default.</param>
internal readonly record struct PictureAxis(ScaleRange Domain, bool Descending, int Size, BandAxis? Band, bool IsFree)
{
    /// <summary>Returns the axis of a panel that a frame records.</summary>
    public static PictureAxis Of(in GeomFrame.Axis axis, bool isFree) =>
        isFree ? new(default, Descending: false, axis.Size, null, true) : new(axis.Domain, axis.Descending, axis.Size, axis.Band, false);

    /// <summary>
    /// Returns the line that takes a difference from an origin to the pixel from the panel's edge. Over categories the
    /// difference is of the category's number, and the pixel is the middle of its band.
    /// </summary>
    /// <param name="origin">The origin of the differences.</param>
    /// <param name="categories">Whether the values are the numbers of categories.</param>
    /// <returns>The pixels of one unit, and the pixel of the origin. A free axis has 0 for both.</returns>
    public (double Slope, double Offset) LineFrom(long origin, bool categories)
    {
        if (IsFree)
        {
            return (0, 0);
        }

        var slope = (Descending ? -Size : Size) / (Domain.Upper - Domain.Lower);
        var edge = Descending ? Size : 0.0;
        if (categories && Band is { } band)
        {
            // Category c is at position c, or n - 1 - c in reverse, and its middle is half a width further.
            var first = band.Position(0) + (band.Width / 2);
            var turned = band.Reverse ? -slope : slope;
            return (turned, edge + (slope * (first - Domain.Origin - Domain.Lower)) + (turned * origin));
        }

        return (slope, edge + (slope * (ScaleSpace.Difference(origin, Domain.Origin) - Domain.Lower)));
    }

    /// <summary>Returns the difference from the domain's origin at a pixel from the panel's edge.</summary>
    public double DifferenceAt(double pixel) => Domain.Moved(Domain.Lower, (Descending ? Size - pixel : pixel) / Size);

    /// <summary>
    /// Returns where a picture made for this axis lies on another one: pixel p of the picture is at Offset + Scale · p.
    /// </summary>
    /// <param name="now">The axis of the frame.</param>
    /// <param name="scale">The frame's pixels of one pixel of the picture.</param>
    /// <param name="offset">The frame's pixel of the picture's edge.</param>
    /// <returns><see langword="false"/> when the picture cannot be moved there: the axis is turned over, or its bands differ.</returns>
    public bool TryMoveTo(in PictureAxis now, out double scale, out double offset)
    {
        (scale, offset) = (1, 0);
        if (this == now)
        {
            return true;
        }

        if (IsFree != now.IsFree || Descending != now.Descending || Band != now.Band || Size <= 0 || now.Size <= 0)
        {
            return false;
        }

        if (IsFree)
        {
            scale = (double)now.Size / Size;
            return true;
        }

        var (slope, start) = now.LineFrom(Domain.Origin, categories: false);
        offset = (slope * DifferenceAt(0)) + start;
        scale = ((slope * DifferenceAt(Size)) + start - offset) / Size;
        return double.IsFinite(offset) && double.IsFinite(scale) && scale > 0;
    }

    /// <summary>Returns whether this axis shows every value that another one shows.</summary>
    public bool Covers(in PictureAxis other)
    {
        if (IsFree || other.IsFree)
        {
            return IsFree == other.IsFree;
        }

        var shift = ScaleSpace.Difference(other.Domain.Origin, Domain.Origin);
        return Band == other.Band && other.Domain.Lower + shift >= Domain.Lower && other.Domain.Upper + shift <= Domain.Upper;
    }

    /// <summary>Returns the axis with its domain longer on each side by a share of its length, on as many pixels more.</summary>
    public PictureAxis Widened(double share)
    {
        if (IsFree)
        {
            return this;
        }

        var (lower, upper) = (Domain.Moved(Domain.Lower, -share), Domain.Moved(Domain.Upper, share));
        return ScaleRange.IsFiniteWidth(lower, upper) ? this with { Domain = new ScaleRange(Domain.Origin, lower, upper) } : this;
    }
}

/// <summary>
/// The view a picture is made for (design §5.5.3 "1 つの画面の密度"): the panel's two axes, and whether the first one runs down
/// the screen.
/// </summary>
/// <param name="Along">The axis of x.</param>
/// <param name="Across">The axis of y.</param>
/// <param name="Flipped">Whether x runs down the screen.</param>
internal readonly record struct PictureView(PictureAxis Along, PictureAxis Across, bool Flipped)
{
    /// <summary>Gets the physical pixels of a row of the screen.</summary>
    public int Width => Flipped ? Across.Size : Along.Size;

    /// <summary>Gets the physical pixels of a column of the screen.</summary>
    public int Height => Flipped ? Along.Size : Across.Size;

    /// <summary>Returns whether this view shows everything that another one shows.</summary>
    public bool Covers(in PictureView other) => Along.Covers(other.Along) && Across.Covers(other.Across);
}
