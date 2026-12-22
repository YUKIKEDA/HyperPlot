using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// Finds the point of an octree nearest to a pixel (design §13.3 "レイのヒットテストの探し方", K-7): of the points within half a pixel
/// of the least distance, the one with the least row, as for a layer of few points. Keep one and reuse it: once its array
/// has grown, it allocates nothing.
/// </summary>
internal sealed class OctreeSearch
{
    // Points whose distances differ by no more than this are equally near (design §6.3, Issue #471 Decision 16).
    private const double Tolerance = 0.5;

    // A run of at most this many points is tested point by point.
    private const int FewPoints = 64;

    // The points of a grid cell of the deepest level no wider than this, in pixels, are taken to be at one pixel.
    private const double OnePlace = 1e-3;

    // How much a lower bound is lowered, in pixels, for the rounding of the products.
    private const double Slack = 1e-6;

    private Entry[] _waiting = new Entry[64];
    private int _waitingCount;

    /// <summary>Gets the number of nodes whose points the last search read, for the benchmarks.</summary>
    public long NodeCount { get; private set; }

    /// <summary>Gets the number of points the last search tested one by one, for the benchmarks.</summary>
    public long TestedCount { get; private set; }

    /// <summary>Finds the point that answers for a pixel.</summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <param name="view">The view. A point outside the axis box or the panel does not answer.</param>
    /// <param name="x">The pixel's x, in physical pixels of the target.</param>
    /// <param name="y">The pixel's y.</param>
    /// <param name="reach">The greatest distance of an answer, in pixels.</param>
    /// <returns>The answer, or <see langword="null"/> when no point is within <paramref name="reach"/>.</returns>
    public OctreeHit? Find(OctreeSnapshot snapshot, in OctreeView view, double x, double y, double reach)
    {
        (NodeCount, TestedCount) = (0, 0);
        var nodes = snapshot.Nodes;
        if (nodes.Length == 0 || view.Transform is not { Width: > 0, Height: > 0 } || !(reach >= 0))
        {
            return null;
        }

        var frame = new OctreeFrame(snapshot, view, x, y);

        // The least square above that of the reach, so that a point at the reach is less.
        var (squared, nearest) = (double.BitIncrement(reach * reach), -1L);
        FindNearest(snapshot, nodes, frame, ref squared, ref nearest);
        if (nearest < 0)
        {
            return null;
        }

        var least = Math.Sqrt(squared);
        var row = FindLeastRow(snapshot, nodes, frame, Math.Min(least + Tolerance, reach), (uint)nearest);
        return new OctreeHit(snapshot.RowOf(row), least);
    }

    // The nodes in the order of the lower bounds of their points' distances, until a bound reaches the least distance found.
    private void FindNearest(OctreeSnapshot snapshot, ReadOnlySpan<OctreeNode> nodes, in OctreeFrame frame, ref double squared, ref long nearest)
    {
        _waitingCount = 0;
        OfferByBound(nodes, 0, frame, squared);
        while (_waitingCount > 0)
        {
            var entry = Take();
            if (entry.Key * entry.Key >= squared)
            {
                return;
            }

            NodeCount++;
            ref readonly var node = ref nodes[entry.Node];
            var cube = OctreeCube.Of(node);
            var run = new Run(snapshot, entry.Node, node, frame, cube);
            FindNearest(run, cube, new Piece(0, node.Count, node.Level, 0), ref squared, ref nearest);
            for (var child = entry.Node + 1; child < node.SubtreeEnd; child = nodes[child].SubtreeEnd)
            {
                OfferByBound(nodes, child, frame, squared);
            }
        }
    }

    private void OfferByBound(ReadOnlySpan<OctreeNode> nodes, int row, in OctreeFrame frame, double squared)
    {
        var bound = BoundOf(frame, OctreeCube.Of(nodes[row]));
        if (bound * bound < squared)
        {
            Offer(new Entry(bound, row));
        }
    }

    // Searches the points of a node that lie in one cube of it, the nearer halves first.
    private void FindNearest(in Run run, in OctreeCube cube, in Piece piece, ref double squared, ref long nearest)
    {
        var (start, end) = (piece.Start, piece.End);
        if (end - start > FewPoints && piece.Level < OctreePosition.GridBits)
        {
            Span<Piece> halves = stackalloc Piece[8];
            Span<double> bounds = stackalloc double[8];
            run.Cut(piece, halves);
            for (var part = 0; part < halves.Length; part++)
            {
                bounds[part] = halves[part].End > halves[part].Start ? BoundOf(run.Frame, cube.Child(part)) : double.PositiveInfinity;
            }

            while (true)
            {
                var best = 0;
                for (var part = 1; part < bounds.Length; part++)
                {
                    best = bounds[part] < bounds[best] ? part : best;
                }

                if (!(bounds[best] * bounds[best] < squared))
                {
                    return;
                }

                bounds[best] = double.PositiveInfinity;
                FindNearest(run, cube.Child(best), halves[best], ref squared, ref nearest);
            }
        }

        if (end - start > FewPoints && IsOnePlace(run.Frame, cube))
        {
            end = start + 1;
        }

        TestedCount += end - start;
        run.FindNearest(start, end, ref squared, ref nearest);
    }

    // The nodes in the order of their least rows, until that row is no less than the answer so far.
    private uint FindLeastRow(OctreeSnapshot snapshot, ReadOnlySpan<OctreeNode> nodes, in OctreeFrame frame, double radius, uint answer)
    {
        _waitingCount = 0;
        OfferByRow(nodes, 0, frame, radius, answer);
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

            NodeCount++;
            var run = new Run(snapshot, entry.Node, node, frame, cube);
            FindLeastRow(run, cube, new Piece(0, node.Count, node.Level, 0), radius, ref answer);
            for (var child = entry.Node + 1; child < node.SubtreeEnd; child = nodes[child].SubtreeEnd)
            {
                OfferByRow(nodes, child, frame, radius, answer);
            }
        }

        return answer;
    }

    private void OfferByRow(ReadOnlySpan<OctreeNode> nodes, int row, in OctreeFrame frame, double radius, uint answer)
    {
        if (nodes[row].LeastRow < answer && BoundOf(frame, OctreeCube.Of(nodes[row])) <= radius)
        {
            Offer(new Entry(nodes[row].LeastRow, row));
        }
    }

    private void FindLeastRow(in Run run, in OctreeCube cube, in Piece piece, double radius, ref uint answer)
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
                    if (half.End > half.Start && run.MayHoldBelow(half, answer) && BoundOf(run.Frame, cube.Child(part)) <= radius)
                    {
                        FindLeastRow(run, cube.Child(part), half, radius, ref answer);
                    }
                }

                return;
            }

            if (IsOnePlace(run.Frame, cube))
            {
                var first = uint.MaxValue;
                run.FindLeastRow(start, start + 1, radius, ref first);
                if (first != uint.MaxValue)
                {
                    answer = Math.Min(answer, run.LeastRowOf(piece));
                }

                return;
            }
        }

        TestedCount += end - start;
        run.FindLeastRow(start, end, radius, ref answer);
    }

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

    // The key is a lower bound of the distances or the least row, which a double holds exactly.
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Entry(double Key, int Node);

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

        public void FindNearest(int start, int end, ref double squared, ref long nearest)
        {
            var rows = _rows[start..end];
            var positions = _positions[start..end];
            for (var i = 0; i < positions.Length; i++)
            {
                var (x, y, z) = ((double)positions[i].X, (double)positions[i].Y, (double)positions[i].Z);
                var (a, d, w) = (_across.At(x, y, z), _down.At(x, y, z), _w.At(x, y, z));
                var length = (a * a) + (d * d);
                if (length < squared * (w * w) && length / (w * w) < squared && Shows(x, y, z, a, d, w))
                {
                    (squared, nearest) = (length / (w * w), rows[i]);
                }
            }
        }

        public void FindLeastRow(int start, int end, double radius, ref uint answer)
        {
            var rows = _rows[start..end];
            var positions = _positions[start..end];
            for (var i = 0; i < rows.Length; i++)
            {
                if (rows[i] >= answer)
                {
                    continue;
                }

                var (x, y, z) = ((double)positions[i].X, (double)positions[i].Y, (double)positions[i].Z);
                var (a, d, w) = (_across.At(x, y, z), _down.At(x, y, z), _w.At(x, y, z));
                if ((a * a) + (d * d) <= radius * radius * (w * w) && Shows(x, y, z, a, d, w))
                {
                    answer = rows[i];
                }
            }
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
