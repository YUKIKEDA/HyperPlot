using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <content>
/// The guides of a plot in three dimensions (design §13.2 "軸の箱", row K1): the box's far faces and their grid behind the
/// data, and the axes on three of its edges over it, chosen from the camera as <see cref="AxisBox3D"/> says.
/// </content>
internal sealed partial class PlotGuides
{
    // The corners of a box, and so the most of its outline as the camera sees it.
    private const int BoxCorners = 8;

    // The ems of a label the room beside the box holds. The room is the same for every camera and every label (Issue #509
    // Decision 37); a longer label reaches into the slack between the box and its bounding sphere.
    private const float LabelEms = 3;

    // The grid of a panel as one line with breaks, so that it is one command and its crossings are not painted twice.
    private Vector2[] _boxLines = new Vector2[64];
    private int _boxLineCount;

    // The rectangles of the labels drawn beside the current box, so that two axes that meet do not write over each other.
    private (Vector2 Low, Vector2 High)[] _boxLabels = new (Vector2, Vector2)[32];
    private int _boxLabelCount;

    /// <summary>Lays out one panel in three dimensions: the whole figure but the padding, the title's band, and the legend's.</summary>
    private void LayoutBox(PlotSpec spec, Theme theme, Cartesian3DCoordSpec coord, IScale? xTransform, IScale? yTransform, in PanelDomains domains)
    {
        var padding = Round(theme.Padding);
        var gap = Round(theme.Spacing);
        _titleBand = HeadBand(spec, theme, gap);
        Top = _top + padding + _titleBand;
        Height = _top + _height - padding - Top;
        var tickStyle = Style(theme, theme.TickLabelSize);
        _legendBand = LegendBand(spec, theme, gap, Round(theme.TickLength), Height, tickStyle, _text.Measure("0", tickStyle).Height);
        Left = _left + padding;
        Width = _left + _width - padding - _legendBand - Left;
        if (Width < 1 || Height < 1)
        {
            return;
        }

        PlaceBox(spec, theme, coord);
        PrepareBox(spec, theme, xTransform, yTransform, domains, (true, true, true));
    }

    /// <summary>
    /// Lays a facet's panels in three dimensions out on their grid (Issue #509 Decision 39): equal panels a gap apart with the
    /// strips of <see cref="LayoutFacets"/>, each with its own box and axes and the one camera. The ticks of a shared axis are
    /// chosen once.
    /// </summary>
    private void LayoutFacetsBox(
        PlotSpec spec,
        Theme theme,
        Cartesian3DCoordSpec coord,
        FacetArrangement facet,
        IScale? xTransform,
        IScale? yTransform,
        ReadOnlySpan<PanelDomains> learned
    )
    {
        var (rows, columns, count) = (facet.Rows, facet.Columns, facet.Cells.Length);
        var free = (facet.FreeOf(0, spec.ScaleX), facet.FreeOf(1, spec.ScaleY), facet.FreeOf(2, _space.ZScale));
        var first = _panels[0];
        var padding = Round(theme.Padding);
        var gap = Round(theme.Spacing);
        var (figureLeft, figureTop) = (_left + padding, _top + padding);
        var (figureRight, figureBottom) = (_left + _width - padding, _top + _height - padding);
        _titleBand = HeadBand(spec, theme, gap);
        var strip = Ceiling(_text.Measure("0", Style(theme, theme.AxisTitleSize)).Height) + gap;
        var above = facet.Wrap ? strip : 0;
        var columnStrip = !facet.Wrap && facet.ColumnLabels.Length > 0 ? strip : 0;
        var rowStrip = !facet.Wrap && facet.RowLabels.Length > 0 ? strip : 0;
        var gridTop = figureTop + _titleBand + columnStrip;
        var height = (int)Math.Floor((figureBottom - gridTop - (rows * above) - ((rows - 1) * gap)) / (double)rows);
        var tickStyle = Style(theme, theme.TickLabelSize);
        _legendBand = LegendBand(
            spec,
            theme,
            gap,
            Round(theme.TickLength),
            (rows * height) + ((rows - 1) * gap),
            tickStyle,
            _text.Measure("0", tickStyle).Height
        );
        var width = (int)Math.Floor((figureRight - figureLeft - _legendBand - rowStrip - ((columns - 1) * gap)) / (double)columns);
        for (var p = 0; p < count; p++)
        {
            var panel = _panels[p];
            panel.X = free.Item1 ? panel.OwnX : first.OwnX;
            panel.Y = free.Item2 ? panel.OwnY : first.OwnY;
            panel.Z = free.Item3 ? panel.OwnZ : first.OwnZ;
            (panel.Row, panel.Column) = (facet.Cells[p].Row, facet.Cells[p].Column);
            panel.Strip = facet.Wrap ? facet.Cells[p].Strip : null;
            (panel.Left, panel.Width) = (figureLeft + (panel.Column * (width + gap)), width);
            (panel.Top, panel.Height) = (gridTop + above + (panel.Row * (height + above + gap)), height);
        }

        (_gridLeft, _gridWidth) = (figureLeft, (columns * width) + ((columns - 1) * gap));
        (_gridTop, _gridHeight) = (gridTop + above, (rows * height) + ((rows - 1) * (gap + above)));
        if (width < 1 || height < 1)
        {
            return;
        }

        for (var p = 0; p < count; p++)
        {
            _current = _panels[p];
            PlaceBox(spec, theme, coord);
            PrepareBox(spec, theme, xTransform, yTransform, learned[p], p == 0 ? (true, true, true) : free);
        }
    }

    /// <summary>
    /// Stands the current panel's box in its rectangle less the room of the ticks, the labels, and the titles, which depends
    /// on the theme and on whether an axis has a title, not on the camera or the labels.
    /// </summary>
    private void PlaceBox(PlotSpec spec, Theme theme, Cartesian3DCoordSpec coord)
    {
        var (across, down) = (0, 0);
        if (theme.ShowAxes)
        {
            var gap = Round(theme.Spacing);
            var titled = HasText(BoxScale(spec, 0).Title) || HasText(BoxScale(spec, 1).Title) || HasText(BoxScale(spec, 2).Title);
            var room = Round(theme.TickLength) + gap + (titled ? gap + Ceiling(_text.Measure("0", Style(theme, theme.AxisTitleSize)).Height) : 0);
            across = room + Round(LabelEms * theme.TickLabelSize);
            down = room + Ceiling(_text.Measure("0", Style(theme, theme.TickLabelSize)).Height);
        }

        var ratio = coord.BoxRatio;
        _current.Box = new BoxPlacement3D(
            coord.Camera,
            BoxExtent3D.FromRatio(ratio.X, ratio.Y, ratio.Z),
            Left + across,
            Top + down,
            Width - (2 * across),
            Height - (2 * down)
        );
    }

    /// <summary>
    /// Chooses the ticks of the current panel's axes that are its own (Issue #509 Decision 37): over the length of
    /// <see cref="BoxPlacement3D.TickLength"/>, at the spacing of a vertical axis for all three, since any of them may stand
    /// upright.
    /// </summary>
    private void PrepareBox(PlotSpec spec, Theme theme, IScale? xTransform, IScale? yTransform, in PanelDomains domains, (bool X, bool Y, bool Z) own)
    {
        var box = _current.Box!.Value;
        if (box.IsEmpty)
        {
            return;
        }

        var style = Style(theme, theme.TickLabelSize);
        var lineHeight = _text.Measure("0", style).Height;
        for (var axis = 0; axis < 3; axis++)
        {
            var (mine, transform, domain) = axis switch
            {
                0 => (own.X, xTransform, domains.X),
                1 => (own.Y, yTransform, domains.Y),
                _ => (own.Z, _space.ZTransform, domains.Z),
            };
            if (!mine)
            {
                continue;
            }

            var ticks = BoxAxis(axis);

            // z runs up the panel, where its labels stand over one another; x and y mostly run across.
            (ticks.Horizontal, ticks.Circular) = (axis != 2, false);
            Prepare(ticks, BoxScale(spec, axis), transform, domain, box.TickLength(axis), theme.TickSpacingY, style, lineHeight, theme);
        }
    }

    private TickAxis BoxAxis(int axis) =>
        axis switch
        {
            0 => _current.X,
            1 => _current.Y,
            _ => _current.Z,
        };

    private AxisScale BoxScale(PlotSpec spec, int axis) =>
        axis switch
        {
            0 => new(spec.ScaleX),
            1 => new(spec.ScaleY),
            _ => new(_space.ZScale),
        };

    /// <summary>
    /// Records what stands behind the data: the box's three far faces, filled, their outline, and a line across them at each
    /// tick. The far faces cover the box's whole outline as the camera sees it, so they are one fill.
    /// </summary>
    private void RecordBoxBehind(RenderList list, PlotSpec spec, in BoxPlacement3D box)
    {
        var theme = spec.Theme;
        list.SetClip(Left, Top, Width, Height);
        FillBox(list, box, theme.PanelBackground);
        if (theme.ShowGrid)
        {
            var far = AxisBox3D.Of(box.Camera).Far;
            _boxLineCount = 0;
            for (var axis = 0; axis < 3; axis++)
            {
                var (one, other) = ((axis + 1) % 3, (axis + 2) % 3);

                // The edges along the axis that lie on a far face: all but the one nearest to the camera.
                AddBoxLine(box, far, axis, theme);
                AddBoxLine(box, far.With(one, -far[one]), axis, theme);
                AddBoxLine(box, far.With(other, -far[other]), axis, theme);

                // The axis's ticks, across the far faces of the other two axes. A tick at an end lies on an edge.
                var ticks = BoxAxis(axis);
                var scale = BoxScale(spec, axis);
                foreach (var pixel in ticks.Pixels)
                {
                    var share = Share(ticks, scale, pixel);
                    if (share is > 1e-9 and < 1 - 1e-9)
                    {
                        var at = far.With(axis, (2 * share) - 1);
                        AddBoxLine(box, at, one, theme);
                        AddBoxLine(box, at, other, theme);
                    }
                }
            }

            list.DrawPolyline(_boxLines.AsSpan(0, _boxLineCount), new LineStyle(theme.GridColor, theme.GridWidth * _scale));
        }

        list.ResetClip();
    }

    /// <summary>
    /// Fills the box's outline: the hull of its corners, cut into upright strips. The cuts stand on whole pixels beside each
    /// corner of the outline, so that no two strips share a pixel, which would show as a seam.
    /// </summary>
    private static void FillBox(RenderList list, in BoxPlacement3D box, Color color)
    {
        Span<Vector2> corners = stackalloc Vector2[BoxCorners];
        for (var i = 0; i < BoxCorners; i++)
        {
            corners[i] = box.Project(new Double3(((i & 1) * 2) - 1, (i & 2) - 1, ((i & 4) / 2) - 1));
        }

        Span<Vector2> upper = stackalloc Vector2[BoxCorners];
        Span<Vector2> lower = stackalloc Vector2[BoxCorners];
        MemoryExtensions.Sort(corners, static (a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        var above = upper[..Chain(corners, upper, sign: 1)];
        var below = lower[..Chain(corners, lower, sign: -1)];
        var (left, right) = (corners[0].X, corners[BoxCorners - 1].X);
        Span<float> cuts = stackalloc float[(2 * BoxCorners) + 2];
        var count = 0;
        cuts[count++] = left;
        foreach (var corner in corners)
        {
            foreach (var cut in (ReadOnlySpan<float>)[MathF.Floor(corner.X), MathF.Ceiling(corner.X)])
            {
                if (cut > cuts[count - 1] && cut < right)
                {
                    cuts[count++] = cut;
                }
            }
        }

        cuts[count++] = right;
        Span<ColumnTrapezoid> strips = stackalloc ColumnTrapezoid[count - 1];
        for (var i = 0; i < strips.Length; i++)
        {
            var (from, to) = (cuts[i], cuts[i + 1]);
            strips[i] = new ColumnTrapezoid(from, to, At(above, from), At(above, to), At(below, from), At(below, to));
        }

        list.DrawColumns(strips, color);

        // Andrew's monotone chain over points sorted by x: the side of the hull at the least y (sign 1) or the greatest.
        static int Chain(ReadOnlySpan<Vector2> sorted, Span<Vector2> chain, int sign)
        {
            var count = 0;
            foreach (var point in sorted)
            {
                while (count > 1 && sign * Turn(chain[count - 2], chain[count - 1], point) <= 0)
                {
                    count--;
                }

                chain[count++] = point;
            }

            return count;
        }

        static double Turn(Vector2 a, Vector2 b, Vector2 c) =>
            (((double)b.X - a.X) * ((double)c.Y - a.Y)) - (((double)b.Y - a.Y) * ((double)c.X - a.X));

        // The chain's y at an x. Where the chain stands upright, at an end, its inner end.
        static float At(ReadOnlySpan<Vector2> chain, float x)
        {
            for (var i = 1; i < chain.Length; i++)
            {
                if (x <= chain[i].X && chain[i].X > chain[i - 1].X)
                {
                    var share = ((double)x - chain[i - 1].X) / ((double)chain[i].X - chain[i - 1].X);
                    return (float)(chain[i - 1].Y + (share * ((double)chain[i].Y - chain[i - 1].Y)));
                }
            }

            return chain[^1].Y;
        }
    }

    /// <summary>Adds the line through a point along an axis, from the box's low face to its high one, to the grid's.</summary>
    private void AddBoxLine(in BoxPlacement3D box, in Double3 through, int axis, Theme theme)
    {
        if (_boxLines.Length < _boxLineCount + 3)
        {
            Array.Resize(ref _boxLines, _boxLines.Length * 2);
        }

        var (from, to) = Aligned(box.Project(through.With(axis, -1)), box.Project(through.With(axis, 1)), Round(theme.GridWidth));
        (_boxLines[_boxLineCount], _boxLines[_boxLineCount + 1], _boxLines[_boxLineCount + 2]) = (from, to, new Vector2(float.NaN));
        _boxLineCount += 3;
    }

    /// <summary>Puts a line that runs along the pixels' rows or columns on them, as the lines of two dimensions are (design §4.6); any other stays.</summary>
    private static (Vector2 From, Vector2 To) Aligned(Vector2 from, Vector2 to, int width)
    {
        // Closer than this, the line covers the same pixels from end to end.
        const float Straight = 0.01f;
        if (MathF.Abs(from.X - to.X) < Straight)
        {
            from.X = to.X = Snap(from.X, width);
        }

        if (MathF.Abs(from.Y - to.Y) < Straight)
        {
            from.Y = to.Y = Snap(from.Y, width);
        }

        return (from, to);
    }

    /// <summary>Records the current panel's axes over the data, each on the edge the camera gives it.</summary>
    private void RecordBoxAxes(RenderList list, PlotSpec spec, in BoxPlacement3D box, int gap, int tick)
    {
        var faces = AxisBox3D.Of(box.Camera);
        _boxLabelCount = 0;
        for (var axis = 0; axis < 3; axis++)
        {
            RecordBoxAxis(list, spec, box, faces.Edge(axis), axis, gap, tick);
        }
    }

    /// <summary>
    /// Records an axis: its line, the ticks out from it, the labels past them, and the title past the labels. The labels stand
    /// upright beside the ends of their ticks and are thinned where the camera brings them together (Issue #509 Decision 37);
    /// one that would touch a label of an axis before it, where the two edges meet, is left out.
    /// An axis seen nearly end-on, shorter than a line of its labels, is its line alone.
    /// </summary>
    private void RecordBoxAxis(RenderList list, PlotSpec spec, in BoxPlacement3D box, in BoxEdge3D edge, int axis, int gap, int tick)
    {
        var theme = spec.Theme;
        var (start, end) = (box.Project(edge.Start), box.Project(edge.End));
        var (from, to) = Aligned(start, end, Round(theme.AxisWidth));
        Line(list, from, to, new LineStyle(theme.AxisColor, theme.AxisWidth * _scale));
        var style = Style(theme, theme.TickLabelSize);
        var lineHeight = _text.Measure("0", style).Height;
        var along = end - start;
        if (along.Length() < lineHeight)
        {
            return;
        }

        // Upright to the edge on the screen, on the side away from the box's center: the title goes that way, and so do the
        // ticks where the camera sees their own direction end-on.
        var center = box.Project(default);
        var outward = Vector2.Normalize(new Vector2(along.Y, -along.X));
        outward = Vector2.Dot(outward, ((start + end) / 2) - center) < 0 ? -outward : outward;

        var ticks = BoxAxis(axis);
        var scale = BoxScale(spec, axis);
        var pixels = ticks.Pixels;
        var labels = ticks.TickLabels;
        var stroke = new LineStyle(theme.AxisColor, theme.TickWidth * _scale);
        for (var i = 0; i < pixels.Length; i++)
        {
            var (at, direction) = TickAt(box, edge, axis, Share(ticks, scale, pixels[i]), outward);
            Line(list, at, at + (direction * tick), stroke);
        }

        // The least step at which the labels keep apart, and how far they reach out from the edge.
        var step = 1;
        while (!LabelsApart(box, edge, axis, ticks, scale, outward, step, tick + gap, style, lineHeight))
        {
            step++;
        }

        var (reach, labeled, others) = ((float)tick, 0, _boxLabelCount);
        var labelStyle = style with { Horizontal = TextAlign.Left, Vertical = TextBaseline.Top };
        for (var i = 0; i < pixels.Length; i++)
        {
            if (labels[i].Length == 0 || labeled++ % step != 0)
            {
                continue;
            }

            var (at, direction) = TickAt(box, edge, axis, Share(ticks, scale, pixels[i]), outward);
            var half = new Vector2(_text.Measure(labels[i], style).Width, lineHeight) / 2;
            var middle = at + (direction * (tick + gap + Reach(direction, half)));
            if (TouchesLabel(middle - half, middle + half, others))
            {
                continue;
            }

            if (_boxLabels.Length == _boxLabelCount)
            {
                Array.Resize(ref _boxLabels, _boxLabels.Length * 2);
            }

            _boxLabels[_boxLabelCount++] = (middle - half, middle + half);
            list.DrawText(labels[i], middle - half, labelStyle);
            reach = MathF.Max(reach, Vector2.Dot(middle - at, outward) + Reach(outward, half));
        }

        if (scale.Title is { Length: > 0 } title)
        {
            var titleStyle = Style(theme, theme.AxisTitleSize) with { Horizontal = TextAlign.Left, Vertical = TextBaseline.Top };
            var size = _text.Measure(title, titleStyle);
            var half = new Vector2(size.Width, size.Height) / 2;
            var middle = ((start + end) / 2) + (outward * (reach + gap + Reach(outward, half)));

            // Held inside the plot's rectangle: a long title is not cut off beside a box that stands near the edge.
            var corner = Vector2.Min(middle - half, new Vector2(_left + _width, _top + _height) - (2 * half));
            list.DrawText(title, Vector2.Max(corner, new Vector2(_left, _top)), titleStyle);
        }
    }

    /// <summary>Returns whether a rectangle touches one of the first labels drawn beside the current box.</summary>
    private bool TouchesLabel(Vector2 low, Vector2 high, int count)
    {
        foreach (var label in _boxLabels.AsSpan(0, count))
        {
            if (low.X < label.High.X && label.Low.X < high.X && low.Y < label.High.Y && label.Low.Y < high.Y)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns the pixel of a share of an edge, and the way its tick runs on the screen, of length 1.</summary>
    private static (Vector2 At, Vector2 Direction) TickAt(in BoxPlacement3D box, in BoxEdge3D edge, int axis, double share, Vector2 away)
    {
        var point = edge.Start.With(axis, (2 * share) - 1);
        var at = box.Project(point);

        // The way the box's other axis runs from here, over a short stretch: a perspective bends no line.
        var direction = box.Project(point.With(edge.TickAxis, point[edge.TickAxis] + (0.1 * edge.TickSign))) - at;
        var length = direction.Length();

        // Under a tenth of a pixel for a tenth of the half box, the camera looks along it, and rounding decides where it runs.
        return (at, length < 0.1f ? away : direction / length);
    }

    /// <summary>Returns how far a box of these half sides reaches from its middle in a direction of length 1.</summary>
    private static float Reach(Vector2 direction, Vector2 half) => (MathF.Abs(direction.X) * half.X) + (MathF.Abs(direction.Y) * half.Y);

    /// <summary>Returns whether every step-th label of an axis stands apart from the next one, by half an em across or not at all over it.</summary>
    private bool LabelsApart(
        in BoxPlacement3D box,
        in BoxEdge3D edge,
        int axis,
        TickAxis ticks,
        AxisScale scale,
        Vector2 away,
        int step,
        int offset,
        in TextStyle style,
        float lineHeight
    )
    {
        var pixels = ticks.Pixels;
        var labels = ticks.TickLabels;
        var (before, beforeHalf, any, labeled) = (Vector2.Zero, Vector2.Zero, false, 0);
        for (var i = 0; i < pixels.Length; i++)
        {
            if (labels[i].Length == 0 || labeled++ % step != 0)
            {
                continue;
            }

            var (at, direction) = TickAt(box, edge, axis, Share(ticks, scale, pixels[i]), away);
            var half = new Vector2(_text.Measure(labels[i], style).Width, lineHeight) / 2;
            var middle = at + (direction * (offset + Reach(direction, half)));
            var apart = Vector2.Abs(middle - before) - half - beforeHalf;
            if (any && apart.X < style.Size / 2 && apart.Y < 0)
            {
                return false;
            }

            (before, beforeHalf, any) = (middle, half, true);
        }

        return true;
    }
}
