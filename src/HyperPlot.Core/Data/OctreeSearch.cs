using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HyperPlot;

/// <summary>
/// Finds the point of an octree nearest to a pixel (design §13.3 "レイのヒットテストの探し方", K-7): of the points within half a pixel
/// of the least distance, the one with the least row, as for a layer of few points. Keep one and reuse it: once its arrays
/// have grown, it allocates nothing.
/// </summary>
internal sealed class OctreeSearch
{
    // Points whose distances differ by no more than this are equally near (design §6.3, Issue #471 Decision 16).
    private const double Tolerance = 0.5;

    // A run of at most this many points is tested point by point.
    private const int FewPoints = 64;

    // The points of a grid cell of the deepest level no wider than this, in pixels, are taken to be at one pixel.
    private const double OnePlace = 1e-3;

    // The most points kept for the second part. Rows in a random order keep a few; rows in the order of the distance keep all.
    private const int MostCandidates = 64;

    // How much a lower bound is lowered, in pixels, for the rounding of the products.
    private const double Slack = 1e-6;

    // The points tested so far that may answer, none both nearer and of a lower row than another, until they are too many
    // (ReadsAgain). Then these are only some of them.
    private readonly Candidate[] _candidates = new Candidate[MostCandidates];
    private int _candidateCount;

    private Entry[] _waiting = new Entry[64];
    private int _waitingCount;

    // The square of the least distance so far, and the square below which a point may still answer: that of half a pixel
    // more, or of the reach.
    private double _squared;
    private double _limit;
    private double _reach;

    /// <summary>Gets the number of nodes whose points the last search read: for the least distance, and then for the least row.</summary>
    public (int Nearest, int LeastRow) NodeCounts { get; private set; }

    /// <summary>Gets the number of points the last search tested, for the least distance and then for the least row.</summary>
    public (long Nearest, long LeastRow) TestedCounts { get; private set; }

    /// <summary>Gets the number of times the last search took the points of a cube to be at one pixel (<see cref="OnePlace"/>).</summary>
    public int OnePlaceCount { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the last search met more points that may answer than it keeps, and so read the
    /// points within reach of the answer again for the least row.
    /// </summary>
    public bool ReadsAgain { get; private set; }

    /// <summary>Gets the number of kept points that the last search compared with the points it found: at most a constant for each point.</summary>
    public long ComparedCount { get; private set; }

    /// <summary>Gets or sets what a search calls once it has the least distance, so that a benchmark can time the two parts.</summary>
    public Action? NearestFound { get; set; }

    /// <summary>Finds the point that answers for a pixel.</summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <param name="view">The view. A point outside the axis box or the panel does not answer.</param>
    /// <param name="x">The pixel's x, in physical pixels of the target.</param>
    /// <param name="y">The pixel's y.</param>
    /// <param name="reach">The greatest distance of an answer, in pixels.</param>
    /// <returns>The answer, or <see langword="null"/> when no point is within <paramref name="reach"/>.</returns>
    public OctreeHit? Find(OctreeSnapshot snapshot, in OctreeView view, double x, double y, double reach)
    {
        (NodeCounts, TestedCounts, OnePlaceCount) = ((0, 0), (0, 0), 0);
        (ReadsAgain, ComparedCount) = (false, 0);
        var nodes = snapshot.Nodes;
        if (nodes.Length == 0 || view.Transform is not { Width: > 0, Height: > 0 } || !(reach >= 0))
        {
            return null;
        }

        var frame = new OctreeFrame(snapshot, view, x, y);

        // The least square above that of the reach, so that a point at the reach is less.
        (_reach, _candidateCount) = (reach, 0);
        _squared = _limit = double.BitIncrement(reach * reach);
        FindNearest(snapshot, nodes, frame);
        NearestFound?.Invoke();
        if (_candidateCount == 0)
        {
            return null;
        }

        var least = Math.Sqrt(_squared);
        var row = FindLeastRow(snapshot, nodes, frame, Math.Min(least + Tolerance, reach));
        return new OctreeHit(snapshot.RowOf(row), least);
    }

    // The nodes in the order of the lower bounds of their points' distances, until a bound reaches the least distance found.
    // The bound of a cube is never below that of the cube around it, so that this reads exactly the cubes whose bound is
    // below the least distance, and others that were nearer than what it had found by then.
    private void FindNearest(OctreeSnapshot snapshot, ReadOnlySpan<OctreeNode> nodes, in OctreeFrame frame)
    {
        _waitingCount = 0;
        OfferByBound(nodes, 0, frame, 0);
        while (_waitingCount > 0)
        {
            var entry = Take();
            if (entry.Bound * entry.Bound >= _squared)
            {
                return;
            }

            NodeCounts = (NodeCounts.Nearest + 1, 0);
            ref readonly var node = ref nodes[entry.Node];
            var cube = OctreeCube.Of(node);
            var run = new Run(snapshot, entry.Node, node, frame, cube);
            FindNearest(run, cube, new Piece(0, node.Count, node.Level, 0), entry.Bound);
            for (var child = entry.Node + 1; child < node.SubtreeEnd; child = nodes[child].SubtreeEnd)
            {
                OfferByBound(nodes, child, frame, entry.Bound);
            }
        }
    }

    private void OfferByBound(ReadOnlySpan<OctreeNode> nodes, int row, in OctreeFrame frame, double around)
    {
        var bound = Math.Max(around, BoundOf(frame, OctreeCube.Of(nodes[row])));
        if (bound * bound < _squared)
        {
            Offer(new Entry(bound, bound, row));
        }
    }

    // Searches the points of a node that lie in one cube of it, the nearer halves first.
    private void FindNearest(in Run run, in OctreeCube cube, in Piece piece, double around)
    {
        var (start, end) = (piece.Start, piece.End);
        if (end - start > FewPoints && piece.Level < OctreePosition.GridBits)
        {
            Span<Piece> halves = stackalloc Piece[8];
            Span<double> bounds = stackalloc double[8];
            run.Cut(piece, halves);
            for (var part = 0; part < halves.Length; part++)
            {
                bounds[part] =
                    halves[part].End > halves[part].Start ? Math.Max(around, BoundOf(run.Frame, cube.Child(part))) : double.PositiveInfinity;
            }

            while (true)
            {
                var best = 0;
                for (var part = 1; part < bounds.Length; part++)
                {
                    best = bounds[part] < bounds[best] ? part : best;
                }

                var bound = bounds[best];
                if (!(bound * bound < _squared))
                {
                    return;
                }

                bounds[best] = double.PositiveInfinity;
                FindNearest(run, cube.Child(best), halves[best], bound);
            }
        }

        // The points of a cube at one place may be many, and stand in the order of their rows: the first one that shows has
        // the least row of those that do, and its distance is that of all.
        var isOnePlace = end - start > FewPoints && IsOnePlace(run.Frame, cube);
        OnePlaceCount += isOnePlace ? 1 : 0;
        while (start < end && run.TryNext(ref start, end, _limit, uint.MaxValue, out var candidate))
        {
            Add(candidate);
            if (isOnePlace)
            {
                break;
            }
        }

        TestedCounts = (TestedCounts.Nearest + start - piece.Start, 0);
    }

    // Moves the limit when a point is nearer than those before it, and keeps the point when it may answer.
    private void Add(in Candidate added)
    {
        if (added.Squared < _squared)
        {
            _squared = added.Squared;
            var radius = Math.Min(Math.Sqrt(_squared) + Tolerance, _reach);
            _limit = double.BitIncrement(radius * radius);
        }

        if (ReadsAgain)
        {
            return;
        }

        ComparedCount += _candidateCount;
        var kept = 0;
        for (var i = 0; i < _candidateCount; i++)
        {
            var old = _candidates[i];
            if (old.Squared <= added.Squared && old.Row <= added.Row)
            {
                return;
            }

            if (old.Squared < _limit && (old.Squared < added.Squared || old.Row < added.Row))
            {
                _candidates[kept++] = old;
            }
        }

        // A return above comes before anything was dropped: the limit has not moved then, for the old one is no farther, and
        // what the new one replaces would be replaced by the old one too.
        _candidateCount = kept;
        if (kept == MostCandidates)
        {
            // To keep them all takes a time that grows with the square of their number.
            ReadsAgain = true;
            return;
        }

        _candidates[_candidateCount++] = added;
    }

    // The nodes in the order of their least rows, until that row is no less than the answer so far. The first part has
    // tested the cubes whose bound is below the least distance, so only those beyond it, up to half a pixel, remain, unless
    // it did not keep every point that may answer.
    private uint FindLeastRow(OctreeSnapshot snapshot, ReadOnlySpan<OctreeNode> nodes, in OctreeFrame frame, double radius)
    {
        var answer = uint.MaxValue;
        foreach (var candidate in _candidates.AsSpan(0, _candidateCount))
        {
            answer = candidate.Squared < _limit ? Math.Min(answer, candidate.Row) : answer;
        }

        _waitingCount = 0;
        OfferByRow(nodes, 0, frame, radius, 0, answer);
        while (_waitingCount > 0)
        {
            var entry = Take();
            if (entry.Key >= answer)
            {
                break;
            }

            ref readonly var node = ref nodes[entry.Node];
            var cube = OctreeCube.Of(node);
            if (IsWithin(frame, cube, radius))
            {
                return node.LeastRow;
            }

            NodeCounts = (NodeCounts.Nearest, NodeCounts.LeastRow + 1);
            var run = new Run(snapshot, entry.Node, node, frame, cube);
            FindLeastRow(run, cube, new Piece(0, node.Count, node.Level, 0), radius, entry.Bound, ref answer);
            for (var child = entry.Node + 1; child < node.SubtreeEnd; child = nodes[child].SubtreeEnd)
            {
                OfferByRow(nodes, child, frame, radius, entry.Bound, answer);
            }
        }

        return answer;
    }

    private void OfferByRow(ReadOnlySpan<OctreeNode> nodes, int row, in OctreeFrame frame, double radius, double around, uint answer)
    {
        if (nodes[row].LeastRow < answer)
        {
            var bound = Math.Max(around, BoundOf(frame, OctreeCube.Of(nodes[row])));
            if (bound <= radius)
            {
                Offer(new Entry(nodes[row].LeastRow, bound, row));
            }
        }
    }

    private void FindLeastRow(in Run run, in OctreeCube cube, in Piece piece, double radius, double around, ref uint answer)
    {
        var (start, end) = (piece.Start, piece.End);
        if (end - start > FewPoints)
        {
            if (IsWithin(run.Frame, cube, radius))
            {
                answer = Math.Min(answer, run.LeastRowOf(piece));
                return;
            }

            if (piece.Level < OctreePosition.GridBits)
            {
                Span<Piece> halves = stackalloc Piece[8];
                run.Cut(piece, halves);
                for (var part = 0; part < halves.Length; part++)
                {
                    var half = halves[part];
                    if (half.End > half.Start && run.MayHoldBelow(half, answer))
                    {
                        var bound = Math.Max(around, BoundOf(run.Frame, cube.Child(part)));
                        if (bound <= radius)
                        {
                            FindLeastRow(run, cube.Child(part), half, radius, bound, ref answer);
                        }
                    }
                }

                return;
            }
        }

        if (WasTested(around))
        {
            return;
        }

        // Of a cube at one place the first point that shows is enough, as in the first part, whatever its row is.
        var isOnePlace = end - start > FewPoints && IsOnePlace(run.Frame, cube);
        while (start < end && run.TryNext(ref start, end, _limit, isOnePlace ? uint.MaxValue : answer, out var candidate))
        {
            answer = Math.Min(answer, candidate.Row);
            if (isOnePlace)
            {
                break;
            }
        }

        TestedCounts = (TestedCounts.Nearest, TestedCounts.LeastRow + start - piece.Start);
    }

    // Whether the first part has tested the points of a cube that it does not cut, and kept those that may answer.
    private bool WasTested(double bound) => !ReadsAgain && bound * bound < _squared;

    // A lower bound of the distances of the points in a cube, or infinity when none of them shows. For any unit vector n,
    // a point at (a, d) / w is at least n · (a, d) / w away, and n points to the cube's center.
    private static double BoundOf(in OctreeFrame frame, in OctreeCube cube)
    {
        if (!frame.TryClip(cube, out var part))
        {
            return double.PositiveInfinity;
        }

        var w = frame.W.Greatest(part);
        if (!(w > 0))
        {
            return double.PositiveInfinity;
        }

        var across = frame.Across;
        var down = frame.Down;
        var (a, d) = (across.At(part), down.At(part));
        var length = Math.Sqrt((a * a) + (d * d));
        var reach =
            (Math.Abs((a * across.X) + (d * down.X)) * part.HalfX)
            + (Math.Abs((a * across.Y) + (d * down.Y)) * part.HalfY)
            + (Math.Abs((a * across.Z) + (d * down.Z)) * part.HalfZ);

        // A center at the pixel itself makes the quotient NaN, and the bound 0.
        var bound = ((length - (reach / length)) / w) - Slack;
        return bound > 0 ? bound : 0;
    }

    // Whether every point of a cube shows and is within a distance of the pixel.
    private static bool IsWithin(in OctreeFrame frame, in OctreeCube cube, double radius)
    {
        if (
            !(frame.Left <= -radius && frame.Right >= radius && frame.Top <= -radius && frame.Bottom >= radius)
            || !(cube.X >= frame.Low.X && cube.X + cube.Side <= frame.High.X)
            || !(cube.Y >= frame.Low.Y && cube.Y + cube.Side <= frame.High.Y)
            || !(cube.Z >= frame.Low.Z && cube.Z + cube.Side <= frame.High.Z)
        )
        {
            return false;
        }

        var (part, reach) = WholeOf(frame, cube);
        var (a, d) = (frame.Across.At(part), frame.Down.At(part));
        return Math.Sqrt((a * a) + (d * d)) + reach <= (radius - Slack) * frame.W.Least(part);
    }

    private static bool IsOnePlace(in OctreeFrame frame, in OctreeCube cube)
    {
        // Between two points of the cube, a / w differs by at most that much for the change of a and of w together.
        var (part, reach) = WholeOf(frame, cube);
        var w = frame.W.Least(part);
        var (a, d) = (frame.Across.At(part), frame.Down.At(part));
        var away = (Math.Sqrt((a * a) + (d * d)) + reach) / w;
        return w > 0 && 2 * (reach + (away * frame.W.Reach(part))) <= OnePlace * w;
    }

    // The whole cube, and the most that (across, down) of a point in it differs from that of its center.
    private static (OctreePart Part, double Reach) WholeOf(in OctreeFrame frame, in OctreeCube cube)
    {
        var half = cube.Side / 2;
        var across = frame.Across;
        var down = frame.Down;
        var reach =
            Math.Sqrt((across.X * across.X) + (down.X * down.X))
            + Math.Sqrt((across.Y * across.Y) + (down.Y * down.Y))
            + Math.Sqrt((across.Z * across.Z) + (down.Z * down.Z));
        return (new OctreePart(cube.X + half, cube.Y + half, cube.Z + half, half, half, half), reach * half);
    }

    // A binary heap whose first entry has the least key.
    private void Offer(in Entry entry)
    {
        if (_waitingCount == _waiting.Length)
        {
            Array.Resize(ref _waiting, 2 * _waiting.Length);
        }

        var place = _waitingCount++;
        while (place > 0 && entry.Key < _waiting[(place - 1) / 2].Key)
        {
            _waiting[place] = _waiting[(place - 1) / 2];
            place = (place - 1) / 2;
        }

        _waiting[place] = entry;
    }

    private Entry Take()
    {
        var first = _waiting[0];
        var last = _waiting[--_waitingCount];
        var place = 0;
        while (true)
        {
            var child = (2 * place) + 1;
            if (child >= _waitingCount)
            {
                break;
            }

            if (child + 1 < _waitingCount && _waiting[child + 1].Key < _waiting[child].Key)
            {
                child++;
            }

            if (!(_waiting[child].Key < last.Key))
            {
                break;
            }

            _waiting[place] = _waiting[child];
            place = child;
        }

        _waiting[place] = last;
        return first;
    }

    // The key is the lower bound of the distances or the least row, which a double holds exactly.
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Entry(double Key, double Bound, int Node);

    // The square of a point's distance in pixels, and its row.
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Candidate(double Squared, uint Row);

    // The points of a node that lie in one cube of it: from Start to End among the node's own, the cube's level, and its
    // number among the cubes of its depth in the node, which counts only down to the last depth of the node's cells.
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Piece(int Start, int End, int Level, int Cell);

    /// <summary>The points of one node, and the view in the units of their positions.</summary>
    private readonly ref struct Run
    {
        private readonly ReadOnlySpan<OctreePosition> _positions;
        private readonly ReadOnlySpan<uint> _rows;
        private readonly ReadOnlySpan<OctreeCell> _cells;
        private readonly int _level;
        private readonly int _lastLevel;
        private readonly OctreeFrame.Linear _across;
        private readonly OctreeFrame.Linear _down;
        private readonly OctreeFrame.Linear _w;
        private readonly OctreeFilter _filter;
        private readonly Double3 _low;
        private readonly Double3 _high;

        public Run(OctreeSnapshot snapshot, int row, in OctreeNode node, in OctreeFrame frame, in OctreeCube cube)
        {
            _positions = snapshot.Positions(node.First, node.Count);
            _rows = snapshot.Rows(node.First, node.Count);
            _cells = snapshot.Cells(row);
            _level = node.Level;
            _lastLevel = node.Level + OctreeCell.DepthOf(node);
            Frame = frame;
            _across = frame.Across.InUnits(cube);
            _down = frame.Down.InUnits(cube);
            _w = frame.W.InUnits(cube);
            _filter = new OctreeFilter(_across, _down, _w);

            // A position is the low corner of the units that hold its point, so a point on the low face of the axis box
            // has a position up to that many units below it: exactly that many at the upper end of the range.
            var units = (1L << OctreePosition.UnitBits) / cube.Side;
            var cut = 1L << node.Coarseness;
            _low = new Double3(
                ((frame.Low.X - cube.X) * units) - cut,
                ((frame.Low.Y - cube.Y) * units) - cut,
                ((frame.Low.Z - cube.Z) * units) - cut
            );
            _high = new Double3((frame.High.X - cube.X) * units, (frame.High.Y - cube.Y) * units, (frame.High.Z - cube.Z) * units);
        }

        public OctreeFrame Frame { get; }

        // Cuts the points of a cube into those of its eight halves. The order of the points is that of their keys, so each
        // half is a run: the cells tell where it begins, and below them a binary search does.
        public void Cut(in Piece piece, Span<Piece> halves)
        {
            var (start, level) = (piece.Start, piece.Level + 1);
            if (level <= _lastLevel)
            {
                var cells = CellsOf(level);
                for (var part = 0; part < halves.Length; part++)
                {
                    var cell = (8 * piece.Cell) + part;
                    var end = part == halves.Length - 1 ? piece.End : cells[cell + 1].Start;
                    halves[part] = new Piece(start, end, level, cell);
                    start = end;
                }

                return;
            }

            var shift = OctreePosition.UnitBits - (level - _level);
            for (var part = 0; part < halves.Length; part++)
            {
                var (low, high) = (start, piece.End);
                while (low < high)
                {
                    var middle = (int)(((uint)low + (uint)high) / 2);
                    var p = _positions[middle];
                    var half = ((p.X >> shift) & 1) | (((p.Y >> shift) & 1) << 1) | (((p.Z >> shift) & 1) << 2);
                    (low, high) = half <= part ? (middle + 1, high) : (low, middle);
                }

                halves[part] = new Piece(start, low, level, 0);
                start = low;
            }
        }

        // Whether a row below an answer may be in a cube: below the cells, any may.
        public bool MayHoldBelow(in Piece piece, uint answer) => piece.Level > _lastLevel || CellsOf(piece.Level)[piece.Cell].LeastRow < answer;

        public uint LeastRowOf(in Piece piece)
        {
            if (piece.Level <= _lastLevel)
            {
                return CellsOf(piece.Level)[piece.Cell].LeastRow;
            }

            var least = uint.MaxValue;
            foreach (var row in _rows[piece.Start..piece.End])
            {
                least = Math.Min(least, row);
            }

            return least;
        }

        // Finds the next point whose square is below a limit and whose row is below another one, and moves the start past it.
        public bool TryNext(ref int start, int end, double limit, uint below, out Candidate found)
        {
            var positions = _positions[..end];
            var i = start;
            if (end - i >= OctreeFilter.Points)
            {
                var pixels = Math.Sqrt(limit);
                var radius = Vector128.Create((float)pixels);
                var slack = _filter.SlackOf(pixels);
                for (; end - i >= OctreeFilter.Points; i += OctreeFilter.Points)
                {
                    for (var near = _filter.Near(positions[i..], radius, slack); near != 0; near &= near - 1)
                    {
                        var point = i + BitOperations.TrailingZeroCount(near);
                        if (_rows[point] < below && Test(point, limit) is { } passed)
                        {
                            (start, found) = (point + 1, passed);
                            return true;
                        }
                    }
                }
            }

            for (; i < end; i++)
            {
                if (_rows[i] < below && Test(i, limit) is { } passed)
                {
                    (start, found) = (i + 1, passed);
                    return true;
                }
            }

            (start, found) = (end, default);
            return false;
        }

        // Returns the square and the row of a point that shows and whose square is below a limit.
        private Candidate? Test(int point, double limit)
        {
            var p = _positions[point];
            var (x, y, z) = ((double)p.X, (double)p.Y, (double)p.Z);
            var (a, d, w) = (_across.At(x, y, z), _down.At(x, y, z), _w.At(x, y, z));
            var (length, square) = ((a * a) + (d * d), w * w);

            // The product rejects most points without a division.
            return length < limit * square && length / square < limit && Shows(x, y, z, a, d, w)
                ? new Candidate(length / square, _rows[point])
                : null;
        }

        private ReadOnlySpan<OctreeCell> CellsOf(int level) =>
            _cells[OctreeCell.CountAbove(level - _level)..OctreeCell.CountAbove(level - _level + 1)];

        // Whether a point is in front of the camera, in the axis box, and in the panel, the faces and the edges included.
        private bool Shows(double x, double y, double z, double a, double d, double w) =>
            w > 0
            && x >= _low.X
            && x <= _high.X
            && y >= _low.Y
            && y <= _high.Y
            && z >= _low.Z
            && z <= _high.Z
            && a >= Frame.Left * w
            && a <= Frame.Right * w
            && d >= Frame.Top * w
            && d <= Frame.Bottom * w;
    }
}
