using System.Runtime.CompilerServices;

namespace HyperPlot.Rendering;

/// <summary>
/// The transform of a three-dimensional panel (design §13.2): a 4×4 matrix in <see cref="double"/>, the start point the
/// positions are measured from, and the panel's rectangle in physical pixels. The matrix takes the column vector
/// (x − <see cref="OriginX"/> − <see cref="OffsetX"/>, the same for y and z, 1) to clip space, where x and y in [−1, 1] are
/// the panel's left to right and bottom to top, and z in [0, 1] is the depth. The default value has a zero matrix and an
/// empty panel. Internal until row K1b, which brings the command that takes it.
/// </summary>
internal readonly struct Transform3D : IEquatable<Transform3D>
{
    private const int MatrixLength = 16;

    private readonly Elements _matrix;

    /// <summary>Initializes a new instance of the <see cref="Transform3D"/> struct.</summary>
    /// <param name="matrix">The 16 elements of the matrix, row by row.</param>
    /// <param name="origin">The start point's origins in the scale space, for x, y, and z.</param>
    /// <param name="offset">The start point's differences from <paramref name="origin"/>, for x, y, and z.</param>
    /// <param name="left">The panel's left edge, in physical pixels.</param>
    /// <param name="top">The panel's top edge, in physical pixels.</param>
    /// <param name="width">The panel's width in physical pixels, 0 or more.</param>
    /// <param name="height">The panel's height in physical pixels, 0 or more.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="matrix"/> does not hold 16 values, <paramref name="origin"/> or <paramref name="offset"/> does not hold
    /// 3, or an element or an offset is not finite.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="width"/> or <paramref name="height"/> is below 0.</exception>
    public Transform3D(ReadOnlySpan<double> matrix, ReadOnlySpan<long> origin, ReadOnlySpan<double> offset, int left, int top, int width, int height)
    {
        if (matrix.Length != MatrixLength)
        {
            throw new ArgumentException("The matrix has 16 elements.", nameof(matrix));
        }

        if (origin.Length != 3)
        {
            throw new ArgumentException("The start point has 3 origins.", nameof(origin));
        }

        if (offset.Length != 3)
        {
            throw new ArgumentException("The start point has 3 offsets.", nameof(offset));
        }

        foreach (var element in matrix)
        {
            if (!double.IsFinite(element))
            {
                throw new ArgumentException("Each element of the matrix is finite.", nameof(matrix));
            }
        }

        foreach (var difference in offset)
        {
            if (!double.IsFinite(difference))
            {
                throw new ArgumentException("Each offset of the start point is finite.", nameof(offset));
            }
        }

        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        matrix.CopyTo(_matrix);
        (OriginX, OriginY, OriginZ) = (origin[0], origin[1], origin[2]);
        (OffsetX, OffsetY, OffsetZ) = (offset[0], offset[1], offset[2]);
        (Left, Top, Width, Height) = (left, top, width, height);
    }

    /// <summary>Gets the start point's origin on x, an integer of the scale space.</summary>
    public long OriginX { get; }

    /// <summary>Gets the start point's origin on y, an integer of the scale space.</summary>
    public long OriginY { get; }

    /// <summary>Gets the start point's origin on z, an integer of the scale space.</summary>
    public long OriginZ { get; }

    /// <summary>Gets the start point's difference from <see cref="OriginX"/>.</summary>
    public double OffsetX { get; }

    /// <summary>Gets the start point's difference from <see cref="OriginY"/>.</summary>
    public double OffsetY { get; }

    /// <summary>Gets the start point's difference from <see cref="OriginZ"/>.</summary>
    public double OffsetZ { get; }

    /// <summary>Gets the panel's left edge, in physical pixels.</summary>
    public int Left { get; }

    /// <summary>Gets the panel's top edge, in physical pixels.</summary>
    public int Top { get; }

    /// <summary>Gets the panel's width, in physical pixels.</summary>
    public int Width { get; }

    /// <summary>Gets the panel's height, in physical pixels.</summary>
    public int Height { get; }

    /// <summary>Gets an element of the matrix.</summary>
    /// <param name="row">The row, 0 to 3.</param>
    /// <param name="column">The column, 0 to 3.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="row"/> or <paramref name="column"/> is not from 0 to 3.</exception>
    public double this[int row, int column]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)row, 3u, nameof(row));
            ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)column, 3u, nameof(column));
            return _matrix[(row * 4) + column];
        }
    }

    /// <summary>Returns whether two transforms have equal matrices, start points, and panels.</summary>
    /// <param name="left">The first transform.</param>
    /// <param name="right">The second transform.</param>
    /// <returns>Whether they are equal.</returns>
    public static bool operator ==(Transform3D left, Transform3D right) => left.Equals(right);

    /// <summary>Returns whether two transforms differ in their matrices, start points, or panels.</summary>
    /// <param name="left">The first transform.</param>
    /// <param name="right">The second transform.</param>
    /// <returns>Whether they differ.</returns>
    public static bool operator !=(Transform3D left, Transform3D right) => !left.Equals(right);

    /// <inheritdoc />
    public bool Equals(Transform3D other) =>
        (OriginX, OriginY, OriginZ) == (other.OriginX, other.OriginY, other.OriginZ)
        && (OffsetX, OffsetY, OffsetZ) == (other.OffsetX, other.OffsetY, other.OffsetZ)
        && (Left, Top, Width, Height) == (other.Left, other.Top, other.Width, other.Height)
        && ((ReadOnlySpan<double>)_matrix).SequenceEqual(other._matrix);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Transform3D other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = default(HashCode);
        foreach (var element in (ReadOnlySpan<double>)_matrix)
        {
            hash.Add(element);
        }

        hash.Add((OriginX, OriginY, OriginZ));
        hash.Add((OffsetX, OffsetY, OffsetZ));
        hash.Add((Left, Top, Width, Height));
        return hash.ToHashCode();
    }

    /// <summary>
    /// Writes the matrix as the renderer sends it: 16 floats, row by row, for a column vector on the right. The product is
    /// made in <see cref="double"/> and rounded here once (design §13.2).
    /// </summary>
    /// <param name="destination">Room for 16 values.</param>
    internal void CopyMatrixTo(Span<float> destination)
    {
        destination = destination[..MatrixLength];
        for (var i = 0; i < destination.Length; i++)
        {
            destination[i] = (float)_matrix[i];
        }
    }

    /// <summary>
    /// Projects a position in <see cref="double"/>: the pixel of the target a point is drawn at, and its depth. For the
    /// guides and the hit test (design §13.2, §13.8).
    /// </summary>
    /// <param name="position">The position, as differences from the start point.</param>
    /// <returns>The pixel's x and y and the depth in z; all NaN for a position at or behind the camera.</returns>
    internal Double3 Project(Double3 position)
    {
        var w = Row(3, position);
        if (!(w > 0))
        {
            return new Double3(double.NaN, double.NaN, double.NaN);
        }

        var x = Row(0, position) / w;
        var y = Row(1, position) / w;
        return new Double3(Left + ((x + 1) / 2 * Width), Top + ((1 - y) / 2 * Height), Row(2, position) / w);
    }

    private double Row(int row, Double3 p)
    {
        ReadOnlySpan<double> m = _matrix;
        m = m.Slice(row * 4, 4);
        return (m[0] * p.X) + (m[1] * p.Y) + (m[2] * p.Z) + m[3];
    }

    [InlineArray(MatrixLength)]
    private struct Elements
    {
        private double _first;
    }
}
