using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HyperPlot;

/// <summary>
/// Clips a layer's rows to the axis box on the CPU (design §13.2 "箱の外の切り取り", Issue #509 Decision 34), before the
/// camera: a point stays when its center is in the box, the faces included, and a line is cut where it crosses a face. The
/// positions come in as differences from the ranges' origins (design §3.6) and go out as the 3-component commands take
/// them, differences from the ranges' low ends in <see cref="float"/>. Allocates nothing.
/// </summary>
/// <remarks>
/// The box is taken in the scale space, not in [−1, 1]: the map between them is a scale and a move for each axis, which
/// changes neither what is inside nor where a segment crosses a face, and a row inside then goes out as it came in.
/// </remarks>
internal readonly struct BoxClip3D
{
    /// <summary>What stands in <c>rows</c> for a vertex that is no row: a cut at a face, or a break of the line.</summary>
    public const int NoRow = -1;

    /// <summary>The most vertices <see cref="Polyline"/> writes for a row: a break and the two cuts of a segment that crosses the box.</summary>
    public const int VerticesPerRow = 3;

    // The code of a row that is not finite; the six bits below it are the box's faces, the low and the high one of each axis.
    private const int Broken = 1 << 6;

    private readonly Double3 _lower;
    private readonly Double3 _upper;

    /// <summary>Initializes a new instance of the <see cref="BoxClip3D"/> struct.</summary>
    /// <param name="x">The x range the box shows.</param>
    /// <param name="y">The y range the box shows.</param>
    /// <param name="z">The z range the box shows.</param>
    public BoxClip3D(in ScaleRange x, in ScaleRange y, in ScaleRange z) =>
        (_lower, _upper) = (new Double3(x.Lower, y.Lower, z.Lower), new Double3(x.Upper, y.Upper, z.Upper));

    /// <summary>Writes the points whose centers are in the box, in the order of the rows. A row that is not finite is left out.</summary>
    /// <param name="x">Each row's x, as a difference from the x range's origin.</param>
    /// <param name="y">Each row's y, as many as <paramref name="x"/>.</param>
    /// <param name="z">Each row's z, as many as <paramref name="x"/>.</param>
    /// <param name="points">Takes the points; room for one a row.</param>
    /// <param name="rows">Takes each point's row; room for one a row.</param>
    /// <returns>The number of points written.</returns>
    public int Points(ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, Span<Vector3> points, Span<int> rows)
    {
        y = y[..x.Length];
        z = z[..x.Length];
        var writer = new Writer(points[..x.Length], rows[..x.Length]);
        var i = 0;
        for (; i <= x.Length - Block.Rows; i += Block.Rows)
        {
            var block = new Block(x, y, z, i);
            var inside = block.Inside(_lower, _upper);
            if (inside == Block.All)
            {
                writer.Write(block, _lower, i);
            }
            else if (inside != 0)
            {
                var row = i + BitOperations.TrailingZeroCount(inside);
                writer.Write(Move(new Double3(x[row], y[row], z[row])), row);
            }
        }

        for (; i < x.Length; i++)
        {
            var point = new Double3(x[i], y[i], z[i]);
            if (Code(point) == 0)
            {
                writer.Write(Move(point), i);
            }
        }

        return writer.Count;
    }

    /// <summary>
    /// Writes the parts of a line in the box, in the order of the rows. A row that is not finite breaks the line, and so does
    /// a stretch outside: a vertex of NaN stands between two parts, where <c>DrawPolyline3D</c> breaks the line. A part ends
    /// at the row on a face, or at the cut where the segment crosses it. A segment that only touches the box at one point
    /// between two rows outside is left out, and so is one whose two rows are farther than about 1e15 times the box's width,
    /// where a <see cref="double"/> no longer tells the two cuts apart.
    /// </summary>
    /// <param name="x">Each row's x, as a difference from the x range's origin.</param>
    /// <param name="y">Each row's y, as many as <paramref name="x"/>.</param>
    /// <param name="z">Each row's z, as many as <paramref name="x"/>.</param>
    /// <param name="points">Takes the vertices; room for <see cref="VerticesPerRow"/> a row.</param>
    /// <param name="rows">Takes each vertex's row, <see cref="NoRow"/> for a cut and a break; as long as <paramref name="points"/>.</param>
    /// <returns>The number of vertices written.</returns>
    public int Polyline(ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, Span<Vector3> points, Span<int> rows)
    {
        var most = checked(x.Length * VerticesPerRow);
        y = y[..x.Length];
        z = z[..x.Length];
        var writer = new Writer(points[..most], rows[..most]);
        var (previous, before) = (default(Double3), Broken);
        for (var i = 0; i < x.Length; )
        {
            var end = Math.Min(i + Block.Rows, x.Length);
            if (end - i == Block.Rows)
            {
                var block = new Block(x, y, z, i);
                if (before == 0 && block.Inside(_lower, _upper) == Block.All)
                {
                    writer.Write(block, _lower, i);
                    previous = new Double3(x[end - 1], y[end - 1], z[end - 1]);
                    i = end;
                    continue;
                }

                // Rows all past one face, the row before them too, have no segment in the box. Not-finite rows among them
                // break a line that is not there.
                if ((before & ~Broken) != 0 && (before & block.Outside(_lower, _upper)) != 0)
                {
                    previous = new Double3(x[end - 1], y[end - 1], z[end - 1]);
                    before = Code(previous);
                    i = end;
                    continue;
                }
            }

            for (; i < end; i++)
            {
                var point = new Double3(x[i], y[i], z[i]);
                var code = Code(point);
                Segment(ref writer, previous, before, point, code);
                if (code == 0)
                {
                    if (before != 0)
                    {
                        Enter(ref writer, previous, before, point);
                    }

                    writer.Write(Move(point), i);
                }

                (previous, before) = (point, code);
            }
        }

        return writer.Count;
    }

    /// <summary>Returns the share of the way from one value to another at which a face between them is.</summary>
    private static double Share(double from, double to, double face) => (face - from) / (to - from);

    private static double At(double from, double to, double share) => from + (share * (to - from));

    /// <summary>Returns the row's faces it is past, 0 for a row in the box, and <see cref="Broken"/> for one not finite.</summary>
    private int Code(in Double3 p)
    {
        if (!(double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z)))
        {
            return Broken;
        }

        return (p.X < _lower.X ? 1 << 0 : 0)
            | (p.X > _upper.X ? 1 << 1 : 0)
            | (p.Y < _lower.Y ? 1 << 2 : 0)
            | (p.Y > _upper.Y ? 1 << 3 : 0)
            | (p.Z < _lower.Z ? 1 << 4 : 0)
            | (p.Z > _upper.Z ? 1 << 5 : 0);
    }

    /// <summary>Writes what a segment that ends outside the box leaves in it: the cut where it goes out, or both cuts.</summary>
    private void Segment(ref Writer writer, Double3 from, int fromCode, Double3 to, int toCode)
    {
        if (toCode == 0 || ((fromCode | toCode) & Broken) != 0 || (fromCode & toCode) != 0)
        {
            return;
        }

        var (last, lastFace) = Leave(from, to, toCode);
        if (fromCode == 0)
        {
            // 0 when the row stands on the face the segment goes out through: the row itself ends the part.
            if (last > 0)
            {
                writer.Write(Cut(from, to, last, lastFace), NoRow);
            }

            return;
        }

        var (first, firstFace) = Reach(from, to, fromCode);
        if (first < last)
        {
            writer.Break();
            writer.Write(Cut(from, to, first, firstFace), NoRow);
            writer.Write(Cut(from, to, last, lastFace), NoRow);
        }
    }

    /// <summary>Starts a part at a row in the box, with the cut where the segment from the row before came in.</summary>
    private void Enter(ref Writer writer, Double3 from, int fromCode, Double3 to)
    {
        writer.Break();
        if (fromCode == Broken)
        {
            return;
        }

        // Taken from the row in the box, which keeps the digits when the row before is far away.
        var (share, face) = Leave(to, from, fromCode);
        if (share > 0)
        {
            writer.Write(Cut(to, from, share, face), NoRow);
        }
    }

    /// <summary>Returns where a segment first goes past a face its end is past, and the face's bit.</summary>
    private (double Share, int Face) Leave(Double3 from, Double3 to, int toCode)
    {
        var (share, face) = (double.PositiveInfinity, 0);
        for (; toCode != 0; toCode &= toCode - 1)
        {
            var bit = BitOperations.TrailingZeroCount(toCode);
            var at = Share(from[bit >> 1], to[bit >> 1], Face(bit));
            if (at < share)
            {
                (share, face) = (at, bit);
            }
        }

        return (share, face);
    }

    /// <summary>Returns where a segment has come back from every face its start is past, and the last such face's bit.</summary>
    private (double Share, int Face) Reach(Double3 from, Double3 to, int fromCode)
    {
        var (share, face) = (double.NegativeInfinity, 0);
        for (; fromCode != 0; fromCode &= fromCode - 1)
        {
            var bit = BitOperations.TrailingZeroCount(fromCode);
            var at = Share(from[bit >> 1], to[bit >> 1], Face(bit));
            if (at > share)
            {
                (share, face) = (at, bit);
            }
        }

        return (share, face);
    }

    private double Face(int bit) => (bit & 1) == 0 ? _lower[bit >> 1] : _upper[bit >> 1];

    /// <summary>Returns the point at a share of a segment, exactly on its face, and inside the others whatever the rounding.</summary>
    private Vector3 Cut(Double3 from, Double3 to, double share, int face)
    {
        // Measured from the nearer end, so that a far one does not take the digits.
        if (share > 0.5)
        {
            (from, to, share) = (to, from, 1 - share);
        }

        var cut = new Double3(
            Math.Clamp(At(from.X, to.X, share), _lower.X, _upper.X),
            Math.Clamp(At(from.Y, to.Y, share), _lower.Y, _upper.Y),
            Math.Clamp(At(from.Z, to.Z, share), _lower.Z, _upper.Z)
        );
        return Move(cut.With(face >> 1, Face(face)));
    }

    private Vector3 Move(Double3 p) => new((float)(p.X - _lower.X), (float)(p.Y - _lower.Y), (float)(p.Z - _lower.Z));

    /// <summary>
    /// Two rows, read at once. 128 bits and no wider: NativeAOT publishes for a processor without AVX2 unless the application
    /// says otherwise, and there <see cref="Vector256"/> is not in hardware.
    /// </summary>
    private readonly struct Block
    {
        /// <summary>The number of rows in a block.</summary>
        public const int Rows = 2;

        /// <summary>The mask of a block whose rows are all inside.</summary>
        public const uint All = 0b11;

        private readonly Vector128<double> _x;
        private readonly Vector128<double> _y;
        private readonly Vector128<double> _z;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Block(ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, int row)
        {
            _x = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(x), (nuint)row);
            _y = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(y), (nuint)row);
            _z = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(z), (nuint)row);
        }

        /// <summary>Returns a bit for each row in the box.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Inside(in Double3 lower, in Double3 upper) =>
            (
                Vector128.GreaterThanOrEqual(_x, Vector128.Create(lower.X))
                & Vector128.LessThanOrEqual(_x, Vector128.Create(upper.X))
                & Vector128.GreaterThanOrEqual(_y, Vector128.Create(lower.Y))
                & Vector128.LessThanOrEqual(_y, Vector128.Create(upper.Y))
                & Vector128.GreaterThanOrEqual(_z, Vector128.Create(lower.Z))
                & Vector128.LessThanOrEqual(_z, Vector128.Create(upper.Z))
            ).ExtractMostSignificantBits();

        /// <summary>Returns the faces, as a row's code has them, that both rows are past.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Outside(in Double3 lower, in Double3 upper) =>
            (Vector128.LessThanAll(_x, Vector128.Create(lower.X)) ? 1 << 0 : 0)
            | (Vector128.GreaterThanAll(_x, Vector128.Create(upper.X)) ? 1 << 1 : 0)
            | (Vector128.LessThanAll(_y, Vector128.Create(lower.Y)) ? 1 << 2 : 0)
            | (Vector128.GreaterThanAll(_y, Vector128.Create(upper.Y)) ? 1 << 3 : 0)
            | (Vector128.LessThanAll(_z, Vector128.Create(lower.Z)) ? 1 << 4 : 0)
            | (Vector128.GreaterThanAll(_z, Vector128.Create(upper.Z)) ? 1 << 5 : 0);

        /// <summary>Writes the two rows, moved to the box's low ends.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void CopyTo(Span<Vector3> points, in Double3 lower)
        {
            var xy = Vector128.Narrow(_x - Vector128.Create(lower.X), _y - Vector128.Create(lower.Y));
            var z = Vector128.Narrow(_z - Vector128.Create(lower.Z), Vector128<double>.Zero);
            points[1] = new Vector3(xy[1], xy[3], z[1]);
            points[0] = new Vector3(xy[0], xy[2], z[0]);
        }
    }

    private ref struct Writer(Span<Vector3> points, Span<int> rows)
    {
        private readonly Span<Vector3> _points = points;
        private readonly Span<int> _rows = rows;

        public int Count { get; private set; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(Vector3 point, int row)
        {
            _points[Count] = point;
            _rows[Count++] = row;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(in Block block, in Double3 lower, int row)
        {
            block.CopyTo(_points.Slice(Count, Block.Rows), lower);
            _rows[Count + 1] = row + 1;
            _rows[Count] = row;
            Count += Block.Rows;
        }

        /// <summary>Ends the part before, if there is one.</summary>
        public void Break()
        {
            if (Count > 0)
            {
                Write(new Vector3(float.NaN), NoRow);
            }
        }
    }
}
