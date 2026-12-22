using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>The value type of a three-dimensional panel's transform (design §13.2, §10 row K1).</summary>
public sealed class Transform3DTests
{
    private static readonly double[] Matrix = [.. Enumerable.Range(1, 16).Select(i => i / 8.0)];

    /// <summary>
    /// The transform gives back what it was made of.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A matrix of 16 different elements, origins of the size of a time axis, offsets, and a panel off the target's corner.
    ///
    /// Steps:
    /// - Make the transform, read every member, and write its float form.
    ///
    /// Expected:
    /// - The element at (row, column) is the one at row × 4 + column, in <see cref="double"/> and in the float form; the
    ///   origins, the offsets, and the panel are the ones given.
    /// </remarks>
    [Fact]
    public void Constructor_KeepsTheValues()
    {
        var transform = new Transform3D(Matrix, [long.MaxValue, -2, 3], [0.5, -0.25, 1e300], -7, 8, 9, 0);
        var single = new float[16];
        transform.CopyMatrixTo(single);
        for (var row = 0; row < 4; row++)
        {
            for (var column = 0; column < 4; column++)
            {
                Assert.Equal(Matrix[(row * 4) + column], transform[row, column]);
                Assert.Equal((float)Matrix[(row * 4) + column], single[(row * 4) + column]);
            }
        }

        Assert.Equal((long.MaxValue, -2L, 3L), (transform.OriginX, transform.OriginY, transform.OriginZ));
        Assert.Equal((0.5, -0.25, 1e300), (transform.OffsetX, transform.OffsetY, transform.OffsetZ));
        Assert.Equal((-7, 8, 9, 0), (transform.Left, transform.Top, transform.Width, transform.Height));
    }

    /// <summary>
    /// The transform refuses spans of a wrong length and values that are not finite.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A matrix of 15 and of 17 elements, 2 and 4 origins, 2 and 4 offsets, a matrix whose last element is NaN or ∞, and
    ///   an offset of NaN or −∞.
    ///
    /// Steps:
    /// - Make a transform of each, the other arguments valid.
    ///
    /// Expected:
    /// - Each throws <see cref="ArgumentException"/> that names the argument.
    /// </remarks>
    [Fact]
    public void Constructor_WrongLengthOrNotFinite_Throws()
    {
        foreach (var length in (int[])[0, 15, 17])
        {
            Assert.Throws<ArgumentException>("matrix", () => new Transform3D(new double[length], new long[3], new double[3], 0, 0, 1, 1));
        }

        foreach (var length in (int[])[0, 2, 4])
        {
            Assert.Throws<ArgumentException>("origin", () => new Transform3D(Matrix, new long[length], new double[3], 0, 0, 1, 1));
            Assert.Throws<ArgumentException>("offset", () => new Transform3D(Matrix, new long[3], new double[length], 0, 0, 1, 1));
        }

        foreach (var value in (double[])[double.NaN, double.PositiveInfinity, double.NegativeInfinity])
        {
            Assert.Throws<ArgumentException>("matrix", () => new Transform3D([.. Matrix[..15], value], new long[3], new double[3], 0, 0, 1, 1));
            Assert.Throws<ArgumentException>("offset", () => new Transform3D(Matrix, new long[3], [0, 0, value], 0, 0, 1, 1));
        }
    }

    /// <summary>
    /// The transform refuses a negative size and an index outside the matrix.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A width and a height of −1; rows and columns of −1 and 4.
    ///
    /// Steps:
    /// - Make the transforms, and read the elements.
    ///
    /// Expected:
    /// - Each throws <see cref="ArgumentOutOfRangeException"/> that names the argument.
    /// </remarks>
    [Fact]
    public void SizeOrIndex_OutOfRange_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>("width", () => new Transform3D(Matrix, new long[3], new double[3], 0, 0, -1, 1));
        Assert.Throws<ArgumentOutOfRangeException>("height", () => new Transform3D(Matrix, new long[3], new double[3], 0, 0, 1, -1));
        foreach (var index in (int[])[-1, 4])
        {
            Assert.Throws<ArgumentOutOfRangeException>("row", () => default(Transform3D)[index, 0]);
            Assert.Throws<ArgumentOutOfRangeException>("column", () => default(Transform3D)[0, index]);
        }
    }

    /// <summary>
    /// Transforms are equal when every value is, and differ when one is changed alone.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A transform, one made again of the same values, and 26 others that change one element, origin, offset, or side.
    ///
    /// Steps:
    /// - Compare them with Equals, ==, and !=.
    ///
    /// Expected:
    /// - The one made again is equal, with the same hash code; each of the others differs.
    /// - default(Transform3D) has a zero matrix and an empty panel, and projects no point.
    /// </remarks>
    [Fact]
    public void Equality_ComparesEveryValue()
    {
        // 16 elements, 3 origins, 3 offsets, 4 sides.
        static Transform3D Make(int changed)
        {
            double Of(int slot, double value) => slot == changed ? value + 1 : value;
            return new Transform3D(
                [.. Matrix.Select((value, i) => Of(i, value))],
                [(long)Of(16, 1), (long)Of(17, 2), (long)Of(18, 3)],
                [Of(19, 0.1), Of(20, 0.2), Of(21, 0.3)],
                (int)Of(22, 4),
                (int)Of(23, 5),
                (int)Of(24, 6),
                (int)Of(25, 7)
            );
        }

        var transform = Make(-1);
        Assert.True(transform == Make(-1), "the same values are not equal");
        Assert.Equal(transform.GetHashCode(), Make(-1).GetHashCode());
        Assert.True(transform.Equals((object)Make(-1)), "the boxed value is not equal");
        for (var slot = 0; slot < 26; slot++)
        {
            Assert.True(transform != Make(slot), $"a change of slot {slot} is not seen");
            Assert.False(transform.Equals(Make(slot)), $"a change of slot {slot} is not seen by Equals");
        }

        Assert.Equal(0, default(Transform3D)[3, 3]);
        Assert.Equal(0, default(Transform3D).Width);
        Assert.True(double.IsNaN(default(Transform3D).Project(new Double3(1, 2, 3)).X), "the default transform projects a point");
    }
}
