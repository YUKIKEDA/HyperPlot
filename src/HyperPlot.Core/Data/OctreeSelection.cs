namespace HyperPlot;

/// <summary>
/// The nodes of an octree for one view (design §13.3 "節点の選び方"): the largest on the screen first, a node only after the
/// one above it, until the next one would pass the number of points allowed. Keep one a view and reuse it: once its arrays
/// have grown to the view's size, it allocates nothing.
/// </summary>
/// <remarks>The list for a larger number of points begins with the list for a smaller one, so a still view can add nodes over its frames.</remarks>
internal sealed class OctreeSelection
{
    /// <summary>The points a view may draw while it moves, when the caller does not say.</summary>
    public const long DefaultBudget = 10_000_000;

    private Entry[] _waiting = new Entry[64];
    private int _waitingCount;
    private int[] _nodes = new int[64];
    private int _nodeCount;

    /// <summary>Gets the chosen nodes, as rows of <see cref="OctreeSnapshot.Nodes"/>, the largest on the screen first.</summary>
    public ReadOnlySpan<int> Nodes => _nodes.AsSpan(0, _nodeCount);

    /// <summary>Gets the number of points of the chosen nodes.</summary>
    public long PointCount { get; private set; }

    /// <summary>Gets a value indicating whether every node with a part in the view is chosen.</summary>
    public bool IsWhole => _waitingCount == 0;

    /// <summary>Starts a new list, which has no node yet.</summary>
    /// <param name="snapshot">The snapshot, which the caller holds until it is done with the list.</param>
    /// <param name="view">The view. <see cref="Extend"/> takes the same one until the next call.</param>
    public void Begin(OctreeSnapshot snapshot, in OctreeView view)
    {
        (_waitingCount, _nodeCount, PointCount) = (0, 0, 0);
        if (snapshot.Nodes.Length > 0 && view.Transform is { Width: > 0, Height: > 0 })
        {
            var frame = FrameOf(snapshot, view);
            Offer(snapshot.Nodes, 0, frame, view.Margin);
        }
    }

    /// <summary>Adds nodes until the next one would make more than a number of points.</summary>
    /// <param name="snapshot">The snapshot that <see cref="Begin"/> took.</param>
    /// <param name="view">The view that <see cref="Begin"/> took.</param>
    /// <param name="budget">The most points of all chosen nodes together.</param>
    public void Extend(OctreeSnapshot snapshot, in OctreeView view, long budget)
    {
        var nodes = snapshot.Nodes;
        var frame = _waitingCount > 0 ? FrameOf(snapshot, view) : default;
        while (_waitingCount > 0)
        {
            var row = _waiting[0].Node;
            ref readonly var node = ref nodes[row];
            if (PointCount + node.Count > budget)
            {
                return;
            }

            Take();
            if (_nodeCount == _nodes.Length)
            {
                Array.Resize(ref _nodes, 2 * _nodes.Length);
            }

            _nodes[_nodeCount++] = row;
            PointCount += node.Count;
            for (var child = row + 1; child < node.SubtreeEnd; child = nodes[child].SubtreeEnd)
            {
                Offer(nodes, child, frame, view.Margin);
            }
        }
    }

    // The sizes and the edges do not depend on the reference pixel. The panel's center keeps the numbers small.
    private static OctreeFrame FrameOf(OctreeSnapshot snapshot, in OctreeView view)
    {
        var t = view.Transform;
        return new OctreeFrame(snapshot, view, t.Left + (t.Width / 2.0), t.Top + (t.Height / 2.0));
    }

    private void Offer(ReadOnlySpan<OctreeNode> nodes, int row, in OctreeFrame frame, double margin)
    {
        var cube = OctreeCube.Of(nodes[row]);
        if (!frame.TryClip(cube, out var part) || !frame.Meets(part, margin))
        {
            return;
        }

        if (_waitingCount == _waiting.Length)
        {
            Array.Resize(ref _waiting, 2 * _waiting.Length);
        }

        // A binary heap whose first entry comes before all others.
        var entry = new Entry(frame.SizeOf(cube, part), row);
        var place = _waitingCount++;
        while (place > 0 && entry.IsBefore(_waiting[(place - 1) / 2]))
        {
            _waiting[place] = _waiting[(place - 1) / 2];
            place = (place - 1) / 2;
        }

        _waiting[place] = entry;
    }

    private void Take()
    {
        var last = _waiting[--_waitingCount];
        var place = 0;
        while (true)
        {
            var child = (2 * place) + 1;
            if (child >= _waitingCount)
            {
                break;
            }

            if (child + 1 < _waitingCount && _waiting[child + 1].IsBefore(_waiting[child]))
            {
                child++;
            }

            if (!_waiting[child].IsBefore(last))
            {
                break;
            }

            _waiting[place] = _waiting[child];
            place = child;
        }

        _waiting[place] = last;
    }

    // Nodes of one size come in the order of the table, so that a view has one list.
    private readonly record struct Entry(double Size, int Node)
    {
        public bool IsBefore(in Entry other) => Size > other.Size || (Size == other.Size && Node < other.Node);
    }
}
