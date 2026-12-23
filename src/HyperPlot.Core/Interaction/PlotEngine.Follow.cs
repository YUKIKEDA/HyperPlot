namespace HyperPlot.Interaction;

/// <content>
/// Following the data (design §6.2 "追従", row C4b): what the axes with no view show, stopping them, and the full range told to
/// the application.
/// </content>
public sealed partial class PlotEngine
{
    // What each plot's axes with no view show, as the next frame draws them.
    private FollowRule[] _follows = [];

    /// <summary>
    /// Occurs in a <see cref="RenderFrame"/> that found another full range of some axis of a panel drawn (design §6.2
    /// "全体表示の範囲", row C4b): at most once a frame, after the plots are drawn, whether the axes follow the data or have a
    /// view. Read the ranges with <see cref="FullRange"/>. The first frame of a plot tells its first ranges.
    /// </summary>
    public event Action? FullRangeChanged;

    /// <summary>
    /// Returns the full range of an axis of a panel (design §6.2 "全体表示の範囲", row C4b): the range of all the data drawn, after
    /// nice, or the domain given to its scale, as the last frame drawn knew them, whatever view or latest range the axis shows. An
    /// axis drawn over another range has nice chosen for the panel's size as it is now, so that a reset, whose labels may move the
    /// panel, can end at a slightly other range. Allocates nothing.
    /// </summary>
    /// <param name="panel">The panel.</param>
    /// <param name="axis">
    /// One axis; a secondary flag with no secondary scale asks for its primary. z is an axis of a panel in three dimensions alone.
    /// </param>
    /// <returns>The range; its ends are NaN while the plot's first layers are being made or the plot has no room to draw.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="axis"/> is not one axis the panel can have, or the panel is not drawn.</exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame, or the call comes from another thread.</exception>
    /// <exception cref="ObjectDisposedException">The engine was disposed.</exception>
    public ViewRange FullRange(PanelId panel, ViewAxes axis)
    {
        CheckPanel(panel);
        var (full, space) = (_states[panel.Plot].Full[panel.Panel], IsSpace(panel));
        return ViewRange.FromScale(
            WithScales(panel.Plot, axis) switch
            {
                ViewAxes.X => full.X,
                ViewAxes.Y => full.Y,
                ViewAxes.X2 when !space => full.X2,
                ViewAxes.Y2 when !space => full.Y2,
                ViewAxes.Z when space => full.Z,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(axis),
                    axis,
                    "The axis is one of x, y, and the secondary x and y, or z in three dimensions."
                ),
            }
        );
    }

    internal XFollow GetFollow(int plot)
    {
        CheckPlot(plot);
        return _states[plot].Follow;
    }

    internal void SetFollow(int plot, XFollow follow)
    {
        CheckPlot(plot);
        if (_states[plot].Follow != follow)
        {
            // The plot is drawn again, not copied from the one kept.
            (_states[plot].Follow, _kept) = (follow, false);
            RequestFrame();
        }
    }

    internal bool IsFollowing(PanelId panel, ViewAxes axes)
    {
        CheckPanel(panel);
        CheckAxes(axes);
        axes = WithScales(panel.Plot, axes);
        var target = _states[panel.Plot].Target[panel.Panel];
        if (IsSpace(panel))
        {
            return ((axes & ViewAxes.X) == 0 || PlotPlan.IsNone(target.X))
                && ((axes & ViewAxes.Y) == 0 || PlotPlan.IsNone(target.Y))
                && ((axes & ViewAxes.Z) == 0 || PlotPlan.IsNone(target.Z));
        }

        return ((axes & ViewAxes.X) == 0 || PlotPlan.IsNone(target.X))
            && ((axes & ViewAxes.Y) == 0 || PlotPlan.IsNone(target.Y))
            && ((axes & ViewAxes.X2) == 0 || PlotPlan.IsNone(target.X2))
            && ((axes & ViewAxes.Y2) == 0 || PlotPlan.IsNone(target.Y2));
    }

    internal void StopFollowing(PanelId panel, ViewAxes axes)
    {
        CheckPanel(panel);
        CheckAxes(axes);
        _active = panel;

        // A secondary scale stops with its primary, as a drag over the panel moves the two (row I1b).
        axes |= ((axes & ViewAxes.X) != 0 ? ViewAxes.X2 : ViewAxes.None) | ((axes & ViewAxes.Y) != 0 ? ViewAxes.Y2 : ViewAxes.None);
        axes = Movable(panel.Plot, axes);
        var state = _states[panel.Plot];
        var target = state.Target[panel.Panel];
        var home = Resolve(panel.Plot, panel.Panel, target);
        state.Target.CopyTo(state.Work, 0);
        var x = (axes & ViewAxes.X) != 0 && PlotPlan.IsNone(target.X) ? home.X : target.X;
        var y = (axes & ViewAxes.Y) != 0 && PlotPlan.IsNone(target.Y) ? home.Y : target.Y;
        state.Work[panel.Panel] = IsSpace(panel)
            ? PanelDomains.OfSpace(x, y, (axes & ViewAxes.Z) != 0 && PlotPlan.IsNone(target.Z) ? home.Z : target.Z, target.Camera)
            : new PanelDomains(
                x,
                y,
                (axes & ViewAxes.X2) != 0 && PlotPlan.IsNone(target.X2) ? home.X2 : target.X2,
                (axes & ViewAxes.Y2) != 0 && PlotPlan.IsNone(target.Y2) ? home.Y2 : target.Y2
            );
        Share(panel.Plot, panel.Panel, state.Work);
        Apply(panel.Plot, animate: false, HistoryMode.Push);
    }

    private static void CheckAxes(ViewAxes axes)
    {
        if ((axes & ViewAxes.All) == 0 || (axes & ~ViewAxes.All) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(axes), axes, "The axes are one or more of x, y, the secondary x and y, and z.");
        }
    }

    private void CheckPlot(int plot)
    {
        CheckThread();
        if (plot < 0 || plot >= _states.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(plot), plot, "The engine has no such plot set.");
        }
    }

    /// <summary>Takes what each plot's axes with no view show in the frame: its following, and whether a constraint fits y.</summary>
    private void TakeFollows()
    {
        var fits = false;
        foreach (var constraint in Constraints)
        {
            fits |= constraint is AutoRangeY;
        }

        for (var k = 0; k < _follows.Length; k++)
        {
            _follows[k] = new FollowRule(_states[k].Follow, fits);
        }
    }

    /// <summary>Tells once that some panel's full range is another than the last told (row C4b).</summary>
    private void TellFullRange()
    {
        var changed = false;
        for (var k = 0; k < PlotCount; k++)
        {
            var full = PlanOf(k).Full;
            var told = _states[k].Full;
            if (full.Length == told.Length && !SameViews(full, told))
            {
                full.CopyTo(told);
                changed = true;
            }
        }

        if (changed)
        {
            FullRangeChanged?.Invoke();
        }
    }
}
