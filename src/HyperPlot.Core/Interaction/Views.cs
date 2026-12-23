namespace HyperPlot.Interaction;

/// <summary>
/// A range of a scale's space (design §3.6, §6.2, row I1a): an integer origin and the differences of the low and the high
/// end from it. The origin keeps values past 2^53 exact, as the nanoseconds of a time axis: read <see cref="Origin"/>,
/// <see cref="Lower"/>, and <see cref="Upper"/> and pass them back to keep a view as it is. Making a range checks neither its
/// ends nor its width: as a range with an end not finite, one whose width is not a finite double is refused where it is
/// used, with <see cref="ArgumentException"/> from <see cref="ViewOperations.SetView"/>, <see cref="ViewProposal.Set2D"/>,
/// <see cref="ViewProposal.Set3D"/>, and <see cref="PlotEngine.Select"/> (design §4.8 "範囲の幅", §6.2).
/// </summary>
/// <param name="Origin">The origin, an integer of the scale's space.</param>
/// <param name="Lower">The low end, as a difference from <see cref="Origin"/>.</param>
/// <param name="Upper">The high end, as a difference from <see cref="Origin"/>.</param>
public readonly record struct ViewRange(long Origin, double Lower, double Upper)
{
    /// <summary>Gets the low end as a value, rounded to a <see cref="double"/>.</summary>
    public double LowValue => Origin + Lower;

    /// <summary>Gets the high end as a value, rounded to a <see cref="double"/>.</summary>
    public double HighValue => Origin + Upper;

    /// <summary>Returns the range of two values given as doubles.</summary>
    /// <param name="low">The low end.</param>
    /// <param name="high">The high end.</param>
    /// <returns>The range, its origin the floor of <paramref name="low"/>.</returns>
    public static ViewRange FromValues(double low, double high) => FromScale(ScaleRange.FromDouble(low, high));

    /// <summary>
    /// Returns the range of two integers, exact: the origin is <paramref name="low"/> and the differences are 0 and
    /// <paramref name="high"/> − <paramref name="low"/>. Use it for a time axis's ticks or nanoseconds and long columns.
    /// </summary>
    /// <param name="low">The low end.</param>
    /// <param name="high">The high end.</param>
    /// <returns>The range.</returns>
    public static ViewRange FromValues(long low, long high) => FromScale(ScaleRange.FromInteger(low, high));

    internal static ViewRange FromScale(in ScaleRange range) => new(range.Origin, range.Lower, range.Upper);

    internal ScaleRange ToScale() => new(Origin, Lower, Upper);
}

/// <summary>
/// A panel of what an engine draws (design §6.2, row I1a): the plot's number (0 for a plot alone, the place in a figure) and
/// the panel's number within the plot (0 for a plot with no facet).
/// </summary>
/// <param name="Plot">The plot's number.</param>
/// <param name="Panel">The panel's number within the plot.</param>
public readonly record struct PanelId(int Plot, int Panel);

/// <summary>
/// A panel's view (design §6.2, invariant 12): what part of the scales the panel shows. One abstraction for every kind, so
/// that the contract does not assume two dimensions: <see cref="PanelView2D"/> and <see cref="PanelView3D"/>.
/// </summary>
public abstract record PanelView
{
    private protected PanelView() { }
}

/// <summary>A two-dimensional panel's view (design §6.2, row I1a): a range of the x scale and one of the y scale.</summary>
/// <param name="X">The x scale's range.</param>
/// <param name="Y">The y scale's range.</param>
public sealed record PanelView2D(ViewRange X, ViewRange Y) : PanelView;

/// <summary>
/// A three-dimensional panel's view (design §13.2, row K1): the ranges of the x, y, and z scales its axis box shows, and the
/// camera that looks at the box.
/// </summary>
/// <param name="X">The x scale's range.</param>
/// <param name="Y">The y scale's range.</param>
/// <param name="Z">The z scale's range.</param>
/// <param name="Camera">The camera.</param>
public sealed record PanelView3D(ViewRange X, ViewRange Y, ViewRange Z, Camera3D Camera) : PanelView;

/// <summary>
/// The scales an operation moves (design §6.2, rows I1a and I1b): each flag one scale. An operation in a panel moves them all,
/// a secondary scale by the same shares of its range as its primary; one on an axis moves that axis's scale alone.
/// </summary>
[Flags]
public enum ViewAxes
{
    /// <summary>No axis.</summary>
    None = 0,

    /// <summary>The x scale.</summary>
    X = 1,

    /// <summary>The y scale.</summary>
    Y = 2,

    /// <summary>The x and the y scale, not the secondary ones.</summary>
    Both = X | Y,

    /// <summary>
    /// The secondary x scale (row G6a). With none, x's second axis is a transform's, which follows x: the flag moves x.
    /// </summary>
    X2 = 4,

    /// <summary>The secondary y scale; with none, as <see cref="X2"/>, y.</summary>
    Y2 = 8,

    /// <summary>The z scale of a panel in three dimensions (row K1); a panel in two has none, and the flag moves nothing there.</summary>
    Z = 16,

    /// <summary>Every scale: x, y, the secondary x and y scales, and z, as an operation in a panel moves them.</summary>
    All = X | Y | X2 | Y2 | Z,
}

/// <summary>What changed a view (design §6.2).</summary>
public enum ViewChangeReason
{
    /// <summary>An input through a tool or a command.</summary>
    Input,

    /// <summary>The application's code, through <see cref="ViewOperations"/>.</summary>
    Code,

    /// <summary>A move back or forward in the history.</summary>
    History,

    /// <summary>A linked panel (row I3).</summary>
    Link,

    /// <summary>A new spec whose position scales map otherwise: the view went back to the full view.</summary>
    Spec,
}

/// <summary>
/// A change of a panel's view (design §6.2): the panel, the reason, and the view the change goes to. A change that animates
/// is told once, with the view it ends at. A value: reading it allocates nothing but <see cref="View"/>.
/// </summary>
public readonly struct ViewChange
{
    private readonly PanelDomains _domains;
    private readonly bool _space;

    /// <summary>Initializes a new instance of the <see cref="ViewChange"/> struct.</summary>
    /// <param name="panel">The panel.</param>
    /// <param name="reason">What changed the view.</param>
    /// <param name="domains">The view, with a range on every axis.</param>
    /// <param name="space">Whether the panel is three-dimensional.</param>
    internal ViewChange(PanelId panel, ViewChangeReason reason, in PanelDomains domains, bool space) =>
        (Panel, Reason, _domains, _space) = (panel, reason, domains, space);

    /// <summary>Gets the panel.</summary>
    public PanelId Panel { get; }

    /// <summary>Gets what changed the view.</summary>
    public ViewChangeReason Reason { get; }

    /// <summary>Gets the view the change goes to, as a new object.</summary>
    public PanelView View => ViewOf(_domains, _space);

    /// <summary>Gets the two ranges of a two-dimensional view with no allocation.</summary>
    /// <param name="x">The x scale's range.</param>
    /// <param name="y">The y scale's range.</param>
    /// <returns>Whether the view is two-dimensional; if not, the ranges are the default ones.</returns>
    public bool TryGet2D(out ViewRange x, out ViewRange y)
    {
        (x, y) = _space ? default : (ViewRange.FromScale(_domains.X), ViewRange.FromScale(_domains.Y));
        return !_space;
    }

    /// <summary>Gets the three ranges and the camera of a three-dimensional view with no allocation (row K1).</summary>
    /// <param name="x">The x scale's range.</param>
    /// <param name="y">The y scale's range.</param>
    /// <param name="z">The z scale's range.</param>
    /// <param name="camera">The camera.</param>
    /// <returns>Whether the view is three-dimensional; if not, the ranges and the camera are the default ones.</returns>
    public bool TryGet3D(out ViewRange x, out ViewRange y, out ViewRange z, out Camera3D camera) =>
        SpaceOf(_domains, _space, out x, out y, out z, out camera);

    /// <summary>Returns the view a panel's domains stand for, as a new object.</summary>
    internal static PanelView ViewOf(in PanelDomains domains, bool space) =>
        SpaceOf(domains, space, out var x, out var y, out var z, out var camera)
            ? new PanelView3D(x, y, z, camera)
            : new PanelView2D(ViewRange.FromScale(domains.X), ViewRange.FromScale(domains.Y));

    /// <summary>Reads the domains of a panel in three dimensions; false, with default values, for another panel.</summary>
    internal static bool SpaceOf(in PanelDomains domains, bool space, out ViewRange x, out ViewRange y, out ViewRange z, out Camera3D camera)
    {
        (x, y, z, camera) = space
            ? (ViewRange.FromScale(domains.X), ViewRange.FromScale(domains.Y), ViewRange.FromScale(domains.Z), domains.Camera ?? default)
            : default;
        return space;
    }
}

/// <summary>Handles a change of a view.</summary>
/// <param name="change">The change.</param>
public delegate void ViewChangedHandler(in ViewChange change);

/// <summary>
/// A view an operation proposes, before it takes effect (design §6.2): constraints read it, may change it, or refuse it. The
/// engine keeps one and reuses it, so a constraint allocates nothing to read or change it.
/// </summary>
public sealed class ViewProposal
{
    private PanelDomains _domains;
    private bool _space;

    internal ViewProposal() { }

    /// <summary>Gets the panel.</summary>
    public PanelId Panel { get; private set; }

    /// <summary>Gets what proposes the change.</summary>
    public ViewChangeReason Reason { get; private set; }

    /// <summary>Gets the panel's rectangle in device pixels, for constraints that limit by pixels.</summary>
    public (int Left, int Top, int Width, int Height) PanelRectangle { get; private set; }

    /// <summary>Gets the two ranges of a two-dimensional view.</summary>
    /// <param name="x">The x scale's range.</param>
    /// <param name="y">The y scale's range.</param>
    /// <returns>Whether the view is two-dimensional; if not, the ranges are the default ones.</returns>
    public bool TryGet2D(out ViewRange x, out ViewRange y)
    {
        (x, y) = _space ? default : (ViewRange.FromScale(_domains.X), ViewRange.FromScale(_domains.Y));
        return !_space;
    }

    /// <summary>Gets the three ranges and the camera of a three-dimensional view (row K1).</summary>
    /// <param name="x">The x scale's range.</param>
    /// <param name="y">The y scale's range.</param>
    /// <param name="z">The z scale's range.</param>
    /// <param name="camera">The camera.</param>
    /// <returns>Whether the view is three-dimensional; if not, the ranges and the camera are the default ones.</returns>
    public bool TryGet3D(out ViewRange x, out ViewRange y, out ViewRange z, out Camera3D camera) =>
        ViewChange.SpaceOf(_domains, _space, out x, out y, out z, out camera);

    /// <summary>Changes the two ranges of a two-dimensional view.</summary>
    /// <param name="x">The x scale's range.</param>
    /// <param name="y">The y scale's range.</param>
    /// <exception cref="ArgumentException">
    /// An end is not finite, a range's low end is not below its high end, or its width is not a finite double.
    /// </exception>
    /// <exception cref="InvalidOperationException">The view is three-dimensional (<see cref="Set3D"/>).</exception>
    public void Set2D(ViewRange x, ViewRange y)
    {
        if (_space)
        {
            throw new InvalidOperationException("The view is three-dimensional; Set3D changes it (design §13.2).");
        }

        ViewOperations.CheckRange(x, nameof(x));
        ViewOperations.CheckRange(y, nameof(y));
        _domains = _domains with { X = x.ToScale().Anchor(), Y = y.ToScale().Anchor() };
    }

    /// <summary>Changes the three ranges and the camera of a three-dimensional view (row K1).</summary>
    /// <param name="x">The x scale's range.</param>
    /// <param name="y">The y scale's range.</param>
    /// <param name="z">The z scale's range.</param>
    /// <param name="camera">The camera.</param>
    /// <exception cref="ArgumentException">
    /// An end is not finite, a range's low end is not below its high end, or its width is not a finite double.
    /// </exception>
    /// <exception cref="InvalidOperationException">The view is two-dimensional (<see cref="Set2D"/>).</exception>
    public void Set3D(ViewRange x, ViewRange y, ViewRange z, Camera3D camera)
    {
        if (!_space)
        {
            throw new InvalidOperationException("The view is two-dimensional; Set2D changes it (design §13.2).");
        }

        ViewOperations.CheckRange(x, nameof(x));
        ViewOperations.CheckRange(y, nameof(y));
        ViewOperations.CheckRange(z, nameof(z));
        _domains = PanelDomains.OfSpace(x.ToScale().Anchor(), y.ToScale().Anchor(), z.ToScale().Anchor(), camera);
    }

    /// <summary>Gets the view as it now is.</summary>
    internal PanelDomains Domains => _domains;

    internal void Start(
        PanelId panel,
        ViewChangeReason reason,
        (int Left, int Top, int Width, int Height) rectangle,
        in PanelDomains domains,
        bool space
    ) => (Panel, Reason, PanelRectangle, _domains, _space) = (panel, reason, rectangle, domains, space);
}

/// <summary>
/// Limits the views the engine takes (design §6.2): an application's bounds of zoom, a range a view may move in, an axis that
/// does not move. The engine passes each proposal through its constraints in order before the view changes.
/// </summary>
public interface IViewConstraint
{
    /// <summary>Reads a proposed view, and changes it or refuses it.</summary>
    /// <param name="proposal">The proposal; <see cref="ViewProposal.Set2D"/> or <see cref="ViewProposal.Set3D"/> changes it.</param>
    /// <returns>True to go on with the proposal as it now is; false to refuse the change, which then is not told.</returns>
    bool Constrain(ViewProposal proposal);
}
