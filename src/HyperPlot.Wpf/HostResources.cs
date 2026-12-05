using System.Windows.Media;
using System.Windows.Threading;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.Wpf;

/// <summary>
/// What a dispatcher's views share (design §7.2, row W1a): the Direct3D 9Ex device on adapter 0, one backend on that
/// adapter, so that its shared textures open there, and the count of <c>CompositionTarget.Rendering</c> events that the
/// views pass as the mark of their tick (design §8.4 "tick の始め方", Issue #747). Made for the dispatcher's first view (the
/// backend when a view needs the default one), and released when the dispatcher shuts down. A backend is for one thread,
/// and a dispatcher is one thread.
/// </summary>
internal sealed class HostResources
{
    [ThreadStatic]
    private static HostResources? _current;

    private readonly EventHandler _onRendering;
    private D3D11Backend? _backend;
    private long _events;
    private int _views;

    private HostResources(D3D9Host? d3d9)
    {
        D3D9 = d3d9;
        _onRendering = OnRendering;
    }

    /// <summary>Gets the Direct3D 9Ex device, or null when this machine has none: the views then read back.</summary>
    public D3D9Host? D3D9 { get; }

    /// <summary>Gets the backend the views share, made the first time on the Direct3D 9Ex device's adapter.</summary>
    public D3D11Backend Backend => _backend ??= D3D11Backend.Create(adapterLuid: D3D9?.AdapterLuid);

    /// <summary>Gets a value indicating whether the dispatcher shut down and the resources were released.</summary>
    public bool Released { get; private set; }

    /// <summary>
    /// Gets the mark of the current <c>Rendering</c> event (design §8.4 "印のある使い手"): the count of the events since the
    /// resources were made, as <see cref="TimeSpan"/> ticks. A view reads it in its handler, which runs after the count's, so
    /// every view of one event reads the same mark and the next event's is another.
    /// </summary>
    public TimeSpan Mark => TimeSpan.FromTicks(_events);

    /// <summary>Gets a value indicating whether the shared backend was made.</summary>
    internal bool HasBackend => _backend is not null;

    /// <summary>Gets a value indicating whether a view is hooked, so that the count's handler is on <c>Rendering</c>. Tests only.</summary>
    internal bool Hooked => _views > 0;

    /// <summary>Returns the current thread's resources, made the first time for its dispatcher.</summary>
    public static HostResources ForCurrentThread()
    {
        if (_current is { Released: false } current)
        {
            return current;
        }

        var made = new HostResources(D3D9Host.TryCreate());
        Dispatcher.CurrentDispatcher.ShutdownStarted += (_, _) => made.Release();
        _current = made;
        return made;
    }

    /// <summary>
    /// Adds a view's handler to <c>CompositionTarget.Rendering</c>, after the count's (design §8.4 "印のある使い手"): the first
    /// view hooked adds the count's handler before its own. <c>Rendering</c> calls its handlers in the order they were added,
    /// and the count's stays until no view is hooked, so it is called before every hooked view's in each event.
    /// </summary>
    /// <param name="view">The view's handler, not hooked yet.</param>
    public void Hook(EventHandler view)
    {
        if (_views++ == 0)
        {
            CompositionTarget.Rendering += _onRendering;
        }

        CompositionTarget.Rendering += view;
    }

    /// <summary>Removes a hooked view's handler from <c>CompositionTarget.Rendering</c>, and the count's after the last view's.</summary>
    /// <param name="view">The view's handler, hooked by <see cref="Hook"/>.</param>
    public void Unhook(EventHandler view)
    {
        CompositionTarget.Rendering -= view;
        if (--_views == 0)
        {
            CompositionTarget.Rendering -= _onRendering;
        }
    }

    // One more each event, before the views' handlers: what a view passes is this event's mark.
    private void OnRendering(object? sender, EventArgs e) => _events++;

    private void Release()
    {
        Released = true;
        _backend?.Dispose();
        D3D9?.Dispose();
    }
}
