using System.Numerics;

namespace HyperPlot.Interaction;

/// <summary>
/// The operations on an engine's views (design §6.2, rows I1a and I1b): zoom, pan, a rectangle, a view set directly, the full view,
/// and the history. The built-in tools call these and nothing else; an application's buttons and menus call the same, so
/// that both go through the same rules: the origin moved again (§3.6), the constraints, the history, the animation, and
/// the notice.
/// </summary>
/// <remarks>
/// Call it from the engine's thread only. Before the engine has drawn its first frame of a plot, there is no layout to read
/// pixels against, and the operations throw <see cref="InvalidOperationException"/>. A facet's panels share the view of a
/// shared axis; each plot of a figure has its own views and history, and the history goes back and forward on the plot last
/// operated on. A polar plot moves its radius alone (row I1b). A panel in three dimensions has the ranges of x, y, and z
/// and a camera (design §13.8, row K1): zooms and pans move the ranges, and <see cref="Rotate"/> the camera.
/// </remarks>
public sealed class ViewOperations
{
    private readonly PlotEngine _engine;

    internal ViewOperations(PlotEngine engine) => _engine = engine;

    /// <summary>Gets a value indicating whether there is a view to go back to.</summary>
    public bool CanGoBack => _engine.CanGoBack;

    /// <summary>Gets a value indicating whether there is a view to go forward to.</summary>
    public bool CanGoForward => _engine.CanGoForward;

    /// <summary>
    /// Zooms a panel's view at a pixel: the value under the pixel stays under it. A panel in three dimensions zooms about its
    /// axis box's center, wherever the pixel is (design §13.8).
    /// </summary>
    /// <remarks>
    /// At the panel and pixel of the zoom before, over the view that zoom left, it zooms at that zoom's share of each range
    /// again, though the tick labels of the new view moved the panel (design §6.2, Issue #633): turns in and out at a still
    /// pointer then give the view back. Another pixel, a view changed otherwise, a <see cref="PlotEngine.Resize"/>, or a
    /// <see cref="PlotEngine.SetPlot"/> or <see cref="PlotEngine.SetFigure"/> reads the share from the panel drawn now.
    /// </remarks>
    /// <param name="panel">The panel.</param>
    /// <param name="pixel">The pixel, in device pixels; not read in three dimensions.</param>
    /// <param name="factor">The zoom: above 1 zooms in, below 1 out; finite and above 0.</param>
    /// <param name="axes">The axes it moves.</param>
    /// <param name="animate">Whether it animates; null for the default, which does.</param>
    /// <param name="group">
    /// Whether it joins the entry of the history that the zooms and pans just before made, as a wheel's turns do until a
    /// pause of <see cref="InteractionOptions.WheelGroupGap"/> (design §6.2).
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">The factor is not finite or not above 0, or the panel is not drawn.</exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame.</exception>
    public void ZoomAt(PanelId panel, Vector2 pixel, double factor, ViewAxes axes = ViewAxes.All, bool? animate = null, bool group = false)
    {
        if (!double.IsFinite(factor) || factor <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(factor), factor, "The factor is finite and above 0.");
        }

        _engine.ZoomAt(panel, pixel, factor, axes, animate ?? true, group);
    }

    /// <summary>
    /// Moves a panel's view by pixels: the data move with the pointer, as when a pointer drags them. In three dimensions they
    /// move along the screen, at the depth of the axis box's center, and each axis's range by its part of that move (design
    /// §13.8).
    /// </summary>
    /// <param name="panel">The panel.</param>
    /// <param name="pixels">The move, in device pixels.</param>
    /// <param name="axes">The axes it moves.</param>
    /// <param name="group">Whether it joins the entry of the history just before, as a scroll's turns do (design §6.2).</param>
    /// <exception cref="ArgumentOutOfRangeException">A move is not finite, or the panel is not drawn.</exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame.</exception>
    public void Pan(PanelId panel, Vector2 pixels, ViewAxes axes = ViewAxes.All, bool group = false)
    {
        if (!float.IsFinite(pixels.X) || !float.IsFinite(pixels.Y))
        {
            throw new ArgumentOutOfRangeException(nameof(pixels), pixels, "The move is finite.");
        }

        _engine.Pan(panel, pixels, axes, group);
    }

    /// <summary>
    /// Turns the camera of a panel in three dimensions by pixels, as a drag that takes hold of the box does (design §13.8, row
    /// K1): the panel's width to the right takes π from the azimuth, and its height downward adds π to the elevation, which
    /// stops at −π/2 and π/2.
    /// </summary>
    /// <param name="panel">The panel.</param>
    /// <param name="pixels">The move, in device pixels.</param>
    /// <exception cref="ArgumentException">The panel is not three-dimensional.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A move is not finite, or the panel is not drawn.</exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame.</exception>
    public void Rotate(PanelId panel, Vector2 pixels)
    {
        if (!float.IsFinite(pixels.X) || !float.IsFinite(pixels.Y))
        {
            throw new ArgumentOutOfRangeException(nameof(pixels), pixels, "The move is finite.");
        }

        _engine.Rotate(panel, pixels);
    }

    /// <summary>Shows a rectangle of a panel, in device pixels, as its view.</summary>
    /// <param name="panel">The panel.</param>
    /// <param name="corner">One corner.</param>
    /// <param name="opposite">The opposite corner.</param>
    /// <param name="axes">The axes it moves: an axis whose side of the rectangle is under 4 DIPs keeps its range.</param>
    /// <param name="animate">Whether it animates; null for the default, which does.</param>
    /// <exception cref="ArgumentException">The panel is three-dimensional: a rectangle of the screen has no one depth (design §13.8).</exception>
    /// <exception cref="ArgumentOutOfRangeException">A corner is not finite, or the panel is not drawn.</exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame.</exception>
    public void ZoomToRect(PanelId panel, Vector2 corner, Vector2 opposite, ViewAxes axes = ViewAxes.All, bool? animate = null)
    {
        if (!float.IsFinite(corner.X) || !float.IsFinite(corner.Y) || !float.IsFinite(opposite.X) || !float.IsFinite(opposite.Y))
        {
            throw new ArgumentOutOfRangeException(nameof(corner), (corner, opposite), "The corners are finite.");
        }

        _engine.ZoomToRect(panel, corner, opposite, axes, animate ?? true);
    }

    /// <summary>
    /// Sets a panel's view (requirement I-9): its x and y ranges, a secondary scale following its primary by the same shares,
    /// and a facet's shared axis on every panel that shares it (row I1b). In three dimensions, its x, y, and z ranges and its
    /// camera, which a facet's panels share (row K1).
    /// </summary>
    /// <param name="panel">The panel.</param>
    /// <param name="view">The view: a <see cref="PanelView2D"/>, or a <see cref="PanelView3D"/> of a panel in three dimensions.</param>
    /// <param name="animate">Whether it animates; false by default.</param>
    /// <exception cref="ArgumentNullException"><paramref name="view"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The view has another number of dimensions than the panel, an end is not finite, a low end is not below its high
    /// end, a range's width is not a finite double (design §4.8), or the range of a polar plot's angle is not its full turn
    /// (row I1b).
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The panel is not drawn.</exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame.</exception>
    public void SetView(PanelId panel, PanelView view, bool animate = false)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (view is PanelView3D space)
        {
            _engine.SetView(panel, PanelDomains.OfSpace(Range(space.X), Range(space.Y), Range(space.Z), space.Camera), space: true, animate);
            return;
        }

        var flat = (PanelView2D)view;
        _engine.SetView(panel, new PanelDomains(Range(flat.X), Range(flat.Y), ScaleRange.None, ScaleRange.None), space: false, animate);

        static ScaleRange Range(in ViewRange range)
        {
            CheckRange(range, nameof(view));
            return range.ToScale().Anchor();
        }
    }

    /// <summary>
    /// Drops a panel's view: each axis shows what it shows with none, and follows the data again (design §6.2 "追従", row C4b):
    /// the full range, or the latest one of <see cref="SetFollow"/>. A panel in three dimensions shows its spec's camera again (row K1).
    /// </summary>
    /// <param name="panel">The panel.</param>
    /// <param name="animate">Whether it animates; null for the default, which does.</param>
    /// <exception cref="ArgumentOutOfRangeException">The panel is not drawn.</exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame.</exception>
    public void Reset(PanelId panel, bool? animate = null) => _engine.Reset(panel, animate ?? true);

    /// <summary>Drops the view of every panel of every plot, as <see cref="Reset"/> does.</summary>
    /// <param name="animate">Whether it animates; null for the default, which does.</param>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame.</exception>
    public void ResetAll(bool? animate = null) => _engine.ResetAll(animate ?? true);

    /// <summary>
    /// Sets what a plot's x axis shows while it has no view (design §6.2 "追従", requirement P-7, row C4b): the full range, or
    /// the latest width or rows, moved by each frame that finds new rows. The y axes keep the range of all the rows; with an
    /// <see cref="AutoRangeY"/> in <see cref="PlotEngine.Constraints"/>, they fit the rows shown, but in a facet, in polar
    /// coordinates, or in three dimensions, where they keep the range of all the rows.
    /// </summary>
    /// <remarks>
    /// An x axis that has a view keeps it: <see cref="Reset"/> goes to the range set here. The setting outlives the views and
    /// a new spec, until the number of plots changes. It may be set before the first frame. A scale with a domain given, a
    /// band scale, the angle of a polar plot, and a plot in three dimensions show their whole range whatever it is. A secondary x scale shows the same
    /// shares of its full range as x of its own. The moves of following are told by no <see cref="PlotEngine.ViewChanged"/>,
    /// copied to no linked panel, and enter no history.
    /// </remarks>
    /// <param name="follow">What to show.</param>
    /// <param name="plot">The plot: 0 for a plot alone, its number in a figure.</param>
    /// <exception cref="ArgumentOutOfRangeException">The engine has no such plot set.</exception>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    public void SetFollow(XFollow follow, int plot = 0) => _engine.SetFollow(plot, follow);

    /// <summary>Returns what <see cref="SetFollow"/> set for a plot: <see cref="XFollow.Full"/> by default.</summary>
    /// <param name="plot">The plot: 0 for a plot alone, its number in a figure.</param>
    /// <returns>The following.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The engine has no such plot set.</exception>
    /// <exception cref="InvalidOperationException">The call comes from another thread than the engine's.</exception>
    public XFollow GetFollow(int plot = 0) => _engine.GetFollow(plot);

    /// <summary>
    /// Returns whether axes of a panel follow the data (design §6.2 "追従", row C4b): they have no view, so that new rows move
    /// them. An operation that moves an axis stops it; <see cref="Reset"/>, or a step in the history to a view it had none in,
    /// makes it follow again. While a reset animates, the axis follows already.
    /// </summary>
    /// <param name="panel">The panel.</param>
    /// <param name="axes">The axes asked for; a secondary flag with no secondary scale asks for its primary.</param>
    /// <returns>Whether every one of them follows.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="axes"/> is none, or the panel is not drawn.</exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame.</exception>
    public bool IsFollowing(PanelId panel, ViewAxes axes = ViewAxes.All) => _engine.IsFollowing(panel, axes);

    /// <summary>
    /// Stops axes of a panel where they are (design §6.2 "追従", row C4b): the range each goes to now becomes its view, which new
    /// rows do not move. A secondary scale stops with its primary; its own flag stops it alone. An axis with a view keeps it. One entry of the history, as <see cref="SetView"/>; told, and copied to
    /// the linked panels, as every operation's view. A polar plot's angle does not take a view.
    /// </summary>
    /// <param name="panel">The panel.</param>
    /// <param name="axes">The axes to stop.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="axes"/> is none, or the panel is not drawn.</exception>
    /// <exception cref="InvalidOperationException">The engine has drawn no frame.</exception>
    public void StopFollowing(PanelId panel, ViewAxes axes = ViewAxes.All) => _engine.StopFollowing(panel, axes);

    /// <summary>Goes back to the view before in the history; nothing when there is none.</summary>
    /// <returns>Whether it went back.</returns>
    public bool Back() => _engine.MoveInHistory(-1);

    /// <summary>Goes forward to the view after in the history; nothing when there is none.</summary>
    /// <returns>Whether it went forward.</returns>
    public bool Forward() => _engine.MoveInHistory(+1);

    /// <summary>
    /// Starts a gesture: the views the operations set until <see cref="EndGesture"/> make one entry of the history, as a drag
    /// does.
    /// </summary>
    public void BeginGesture() => _engine.BeginGesture();

    /// <summary>Ends a gesture: the view it reached becomes one entry of the history.</summary>
    public void EndGesture() => _engine.EndGesture();

    internal static void CheckRange(in ViewRange range, string name)
    {
        if (!double.IsFinite(range.Lower) || !double.IsFinite(range.Upper) || !(range.Lower < range.Upper))
        {
            throw new ArgumentException($"The range {range} has an end that is not finite, or its low end is not below its high end.", name);
        }

        if (!ScaleRange.IsFiniteWidth(range.Lower, range.Upper))
        {
            throw new ArgumentException($"The range {range} has a width that is not a finite double (design §4.8).", name);
        }
    }
}
