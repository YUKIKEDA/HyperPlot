using HyperPlot.Interaction;

namespace HyperPlot;

/// <summary>What the axes with no view show (design §6.2 "追従", row C4b): the x axis's following, and whether y fits the rows it shows.</summary>
/// <param name="X">The x axis's following.</param>
/// <param name="FitY">Whether a y with no view fits the rows of the x shown, a latest range or a view (<see cref="AutoRangeY"/>).</param>
internal readonly record struct FollowRule(XFollow X, bool FitY);

/// <content>
/// The ranges of the axes with no view (design §6.2 "追従" and "全体表示の範囲", row C4b): the full range, which every learning
/// computes whether an axis has a view or not, and the home range, which the axis is drawn over with no view and a reset goes
/// to. They differ only while x follows the latest rows.
/// </content>
internal sealed partial class PlotPlan
{
    private FollowRule _follows;
    private PanelDomains[] _full = [];
    private PanelDomains[] _home = [];

    // Each panel's domains with no view, before the layout: learned, or of the latest rows (flagged as a view's, with no nice).
    private PanelDomains[] _unviewed = new PanelDomains[1];

    // The last y drawn that fitted the rows of x, kept while x shows none to fit.
    private ScaleRange _fittedY = ScaleRange.None;
    private bool _rangesDue;

    // Whether the ranges are of panels in three dimensions, which hold a z and a camera (PanelDomains).
    private bool _spaceRanges;

    /// <summary>
    /// Gets each panel's full range, after nice (rows I1a, I1b, C4b): what its axes show with no view and no latest range. Each
    /// learning updates every axis, one with a view included. A panel in three dimensions has its z, and no camera, which is no
    /// range of the data.
    /// </summary>
    internal ReadOnlySpan<PanelDomains> Full => _full;

    /// <summary>Gets each panel's domains with no view (row C4b): <see cref="Full"/>, or the latest range while x follows one, and the spec's camera.</summary>
    internal ReadOnlySpan<PanelDomains> Home => _home;

    /// <summary>Sets what the axes with no view show from the next <see cref="Prepare"/> on (row C4b). The plot does not learn again.</summary>
    internal void SetFollows(in FollowRule rule)
    {
        if (rule == _follows)
        {
            return;
        }

        (_follows, _fittedY) = (rule, ScaleRange.None);
        (_rangesDue, _viewChanged) = (true, true);
    }

    /// <summary>Returns a panel's domains with no view, from what it learned: the latest range of x, and the y that fits it, or all.</summary>
    private PanelDomains Unviewed(PlotSpec spec, PlotPanel panel)
    {
        var found = false;
        var all = spec.Coord is Cartesian3DCoordSpec space
            ? PanelDomains.OfSpace(panel.LearnedX, panel.LearnedY, panel.LearnedZ, space.Camera)
            : new PanelDomains(panel.LearnedX, panel.LearnedY, panel.LearnedX2, panel.LearnedY2);
        if (!TryLatest(spec, panel, out var x))
        {
            return all;
        }

        // A secondary scale takes the same shares of its range as its primary, so that the lines over both keep their overlap.
        var x2 = spec.ScaleX2 is { } secondX ? PlotEngine.Follow(panel.LearnedX, x, all.X2, Reversed(spec.ScaleX) == Reversed(secondX)) : all.X2;
        var (y, y2) = FitsY(spec) ? FittedY(spec, panel, x, out found) : (all.Y, all.Y2);
        _fittedY = found && IsNone(ViewOf(0).X) ? y : _fittedY;
        return new PanelDomains(x, y, x2, y2, Viewed: 1 | 4);
    }

    /// <summary>
    /// Returns a panel's domains with no view once x has one (design §6.2 "追従"): y fits the rows that view shows, not those of
    /// the latest x, which a reset goes to. The y fitted last is kept for a view with none to fit.
    /// </summary>
    private PanelDomains Beside(PlotSpec spec, PlotPanel panel, in PanelDomains view, in PanelDomains home)
    {
        if (IsNone(view.X) || !IsNone(view.Y) || !FitsY(spec))
        {
            return home;
        }

        var (y, y2) = FittedY(spec, panel, view.X, out var found);
        _fittedY = found ? y : _fittedY;
        return home with { Y = y, Y2 = y2 };
    }

    /// <summary>
    /// Returns whether a y with no view fits the rows of the x shown: a facet's panels, a plot in polar coordinates or in three dimensions, and a domain
    /// given keep theirs (design §6.2 "追従").
    /// </summary>
    private bool FitsY(PlotSpec spec) =>
        _follows.FitY && _facet is null && spec.Coord is CartesianCoordSpec && spec.ScaleY is ContinuousScaleSpec scale && Learns(scale);

    /// <summary>Returns the y and the y2 that fit the rows an x shows, before nice: the ones fitted last while it shows none to fit.</summary>
    private (ScaleRange Y, ScaleRange Y2) FittedY(PlotSpec spec, PlotPanel panel, in ScaleRange x, out bool found)
    {
        found = VisibleY(x, spec.ScaleY is ContinuousScaleSpec { ZeroOption: true }, out var y, out _);
        if (!found)
        {
            y = IsNone(_fittedY) ? panel.LearnedY : _fittedY;
        }

        var y2 = spec.ScaleY2 is { } second
            ? PlotEngine.Follow(panel.LearnedY, y, panel.LearnedY2, Reversed(spec.ScaleY) == Reversed(second))
            : panel.LearnedY2;
        return (y, y2);
    }

    /// <summary>
    /// Returns what the y axes with no view show beside a view of x (row C4b), nice applied: of the frame drawn when it was drawn
    /// over that x, and of the rows the frame read otherwise. The home range where y fits no x.
    /// </summary>
    internal PanelDomains HomeBeside(int panel, in ScaleRange x, in PanelDomains home)
    {
        if (_spec is not { } spec || panel != 0 || _guides.Empty || !FitsY(spec))
        {
            return home;
        }

        var (guide, drawn) = (_guides.PanelAt(0), ViewOf(0));
        if (drawn.X == x && IsNone(drawn.Y) && IsNone(drawn.Y2))
        {
            return home with { Y = guide.Y.FinalDomain, Y2 = spec.ScaleY2 is null ? home.Y2 : guide.Y2.FinalDomain };
        }

        var (y, y2) = FittedY(spec, _panels[0], x, out _);
        return home with
        {
            Y = _guides.WithNice(guide.Y, y, spec.Theme),
            Y2 = spec.ScaleY2 is null ? home.Y2 : _guides.WithNice(guide.Y2, y2, spec.Theme),
        };
    }

    /// <summary>Gets a value indicating whether a y with no view fits the rows of the x drawn (row C4b).</summary>
    internal bool YFits => _spec is { } spec && FitsY(spec);

    private PanelDomains ViewOf(int panel) => panel < _views.Length ? _views[panel] : PanelDomains.None;

    private static bool Reversed(ScaleSpec? scale) => scale is ContinuousScaleSpec { Reverse: true };

    /// <summary>
    /// Returns the latest range of x the plot follows, in the scale space: false while it follows the full range, or where the
    /// latest range has no meaning, which then shows all: a band, an angle, a domain given, fewer than 2 rows, or a range too
    /// narrow for the panel's boundaries.
    /// </summary>
    private bool TryLatest(PlotSpec spec, PlotPanel panel, out ScaleRange latest)
    {
        var learned = latest = panel.LearnedX;
        if (
            _follows.X == XFollow.Full
            || spec.ScaleX is not ContinuousScaleSpec scale
            || !Learns(scale)
            || spec.Coord is PolarCoordSpec { Theta: PolarTheta.X } or Cartesian3DCoordSpec
            || spec.Data.Length < 2
        )
        {
            return false;
        }

        var low =
            _follows.X.Rows > 0
                ? FirstOfLatest(spec, null, _follows.X.Rows, learned, out var high)
                : FirstOfWidth(_follows.X.Width, learned, out high);
        if (Shows(low, high, out latest))
        {
            return true;
        }

        // A panel with an x of its own whose rows end before the table's last ones shows its own last ones (Issue #835 decision 31).
        if (_follows.X.Rows > 0 && _facet is { } facet && facet.Arrangement.FreeXOf(scale))
        {
            low = FirstOfLatest(spec, panel, _follows.X.Rows, learned, out high);
            return Shows(low, high, out latest);
        }

        return false;

        bool Shows(double from, double to, out ScaleRange range)
        {
            range = new ScaleRange(learned.Origin, from, to).Anchor();
            return PlotEngine.ZoomLimits.Wide(range, Math.Max(_guides.Area.Width, _guides.Area.Height));
        }
    }

    /// <summary>Returns the low end of a width that ends where the learned range does, as a difference from its origin.</summary>
    private double FirstOfWidth(double width, in ScaleRange learned, out double high)
    {
        high = learned.Upper;
        if (_xTransform is not { } transform)
        {
            return high - width;
        }

        // The width is of the data: a low end the scale has no finite place for (0 or less on log) is the data's.
        Span<double> end = [learned.Origin + learned.Upper];
        transform.Inverse(end, end);
        end[0] -= width;
        transform.Forward(end, end);
        return double.IsFinite(end[0]) ? end[0] - learned.Origin : learned.Lower;
    }

    /// <summary>
    /// Returns the ends of the x of the last rows each layer draws on the primary x, of the table or of one panel's rows, as
    /// differences from the learned range's origin. An ordered column reads two values; another's run reads its statistics (§3.2).
    /// </summary>
    private double FirstOfLatest(PlotSpec spec, PlotPanel? own, long rows, in ScaleRange learned, out double high)
    {
        high = learned.Upper;
        _sink.Reset();
        var ordered = true;
        var run = own?.Data?.Rows ?? RowRange.All;
        for (var i = 0; i < spec.Layers.Count; i++)
        {
            if (spec.Layers[i].SecondaryX || Failed(i))
            {
                continue;
            }

            var channels = LayerPlan.AxisChannels(own is null ? spec.Layers[i] : own.Layers[i].Spec, ofX: true, _channels);
            foreach (var channel in _channels.AsSpan(0, channels))
            {
                var column = channel.Column;
                var end = run.EndIn(column.Length);
                if (end - run.Start <= rows)
                {
                    // Fewer rows than asked for: all of them, a bar's half width at the first one included.
                    return learned.Lower;
                }

                var first = end - rows;
                var sorted = column.TryIsNonDecreasing(run, out var rises) && rises;
                ordered &= sorted;
                if (_indexes.TryGetRange(column, new RowRange(first, sorted ? first + 1 : end), out var least, out var greatest))
                {
                    _sink.Add(least, greatest, string.Empty);
                }
            }
        }

        if (!_sink.Found)
        {
            return learned.Lower;
        }

        var range =
            _xTransform is { } transform ? Mapped(transform, _sink.Min, _sink.Max, string.Empty, string.Empty)
            : _sink.Integer ? ScaleRange.FromInteger(_sink.IntegerMin, _sink.IntegerMax)
            : ScaleRange.FromDouble(_sink.Min, _sink.Max);

        // The last row of an ordered column is the greatest x: the learned end, which holds a bar's half width too.
        var shift = ScaleSpace.Difference(range.Origin, learned.Origin);
        high = ordered ? high : shift + range.Upper;
        return shift + range.Lower;
    }

    /// <summary>
    /// Takes the full and the home ranges after a layout (row C4b): an axis just drawn over one of them has it, nice applied; the
    /// others are computed apart when the plot learned, its looks or its place changed, or the following did. A shared axis is
    /// computed once.
    /// </summary>
    private void TakeRanges(PlotSpec spec)
    {
        var renew = _rangesDue;
        _rangesDue = false;
        if (_full.Length != _panels.Length || _spaceRanges != spec.Coord is Cartesian3DCoordSpec)
        {
            // A z and a camera do not stay as the ranges of secondary axes, nor the other way.
            _spaceRanges = spec.Coord is Cartesian3DCoordSpec;
            (_full, _home) = (new PanelDomains[_panels.Length], new PanelDomains[_panels.Length]);
            _full.AsSpan().Fill(PanelDomains.None);
            _home.AsSpan().Fill(PanelDomains.None);
            renew = true;
        }

        for (var p = 0; p < _panels.Length; p++)
        {
            var (panel, guide, first) = (_panels[p], _guides.PanelAt(p), _guides.PanelAt(0));
            var (drawn, home, oldFull, oldHome) = (_learned[p], _unviewed[p], _full[p], _home[p]);
            var x = Range(guide.X, first.X, panel.LearnedX, drawn.X, home.X, 1, _full[0].X, oldFull.X, _home[0].X, oldHome.X);
            var y = Range(guide.Y, first.Y, panel.LearnedY, drawn.Y, home.Y, 2, _full[0].Y, oldFull.Y, _home[0].Y, oldHome.Y);
            if (spec.Coord is Cartesian3DCoordSpec space)
            {
                var z = Range(guide.Z, first.Z, panel.LearnedZ, drawn.Z, home.Z, 4, _full[0].Z, oldFull.Z, _home[0].Z, oldHome.Z);
                _full[p] = PanelDomains.OfSpace(x.Full, y.Full, z.Full, camera: null);
                _home[p] = PanelDomains.OfSpace(x.Home, y.Home, z.Home, space.Camera);
                continue;
            }

            var x2 = spec.ScaleX2 is null
                ? (Full: oldFull.X2, Home: oldHome.X2)
                : Range(guide.X2, first.X2, panel.LearnedX2, drawn.X2, home.X2, 4, _full[0].X2, oldFull.X2, _home[0].X2, oldHome.X2);
            var y2 = spec.ScaleY2 is null
                ? (Full: oldFull.Y2, Home: oldHome.Y2)
                : Range(guide.Y2, first.Y2, panel.LearnedY2, drawn.Y2, home.Y2, 8, _full[0].Y2, oldFull.Y2, _home[0].Y2, oldHome.Y2);
            _full[p] = new PanelDomains(x.Full, y.Full, x2.Full, y2.Full);
            _home[p] = new PanelDomains(x.Home, y.Home, x2.Home, y2.Home);

            (ScaleRange Full, ScaleRange Home) Range(
                TickAxis axis,
                TickAxis firstAxis,
                in ScaleRange all,
                in ScaleRange shown,
                in ScaleRange unviewed,
                byte bit,
                in ScaleRange firstFull,
                in ScaleRange full,
                in ScaleRange firstHome,
                in ScaleRange homeRange
            )
            {
                if (p > 0 && ReferenceEquals(axis, firstAxis))
                {
                    return (firstFull, firstHome);
                }

                var nice = (drawn.Viewed & bit) == 0;
                var one =
                    nice && shown == all ? axis.FinalDomain
                    : renew ? _guides.WithNice(axis, all, spec.Theme)
                    : full;
                var other =
                    (home.Viewed & bit) != 0 ? unviewed
                    : unviewed == all ? one
                    : nice && shown == unviewed ? axis.FinalDomain
                    : renew ? _guides.WithNice(axis, unviewed, spec.Theme)
                    : homeRange;
                return (one, other);
            }
        }
    }
}
