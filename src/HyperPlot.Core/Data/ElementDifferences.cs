using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HyperPlot;

/// <summary>
/// The loops that turn stored values into differences from an origin for an <see cref="ElementIndex"/>, several values at a
/// time where the processor can: the build reads every value of its columns twice. Each difference is the one of
/// <see cref="ScaleSpace.Difference{T}(T, long)"/>.
/// </summary>
internal static class ElementDifferences
{
    /// <summary>Reads stored values.</summary>
    /// <param name="kind">The type of the values.</param>
    /// <param name="bytes">The bytes of as many values as <paramref name="destination"/> has room for.</param>
    /// <param name="origin">The origin.</param>
    /// <param name="destination">Where the differences go.</param>
    public static void Read(StoredKind kind, ReadOnlySpan<byte> bytes, long origin, Span<double> destination)
    {
        switch (kind)
        {
            case StoredKind.Byte:
                OneByOne(bytes, origin, destination);
                break;
            case StoredKind.Int32:
                Read(MemoryMarshal.Cast<byte, int>(bytes), origin, destination);
                break;
            case StoredKind.Int64:
                OneByOne(MemoryMarshal.Cast<byte, long>(bytes), origin, destination);
                break;
            case StoredKind.Single:
                Read(MemoryMarshal.Cast<byte, float>(bytes), origin, destination);
                break;
            default:
                Read(MemoryMarshal.Cast<byte, double>(bytes), origin, destination);
                break;
        }
    }

    /// <summary>Returns whether every value of a run is finite.</summary>
    /// <param name="values">The values.</param>
    /// <returns>Whether none is NaN or infinite.</returns>
    public static bool AreFinite(ReadOnlySpan<double> values)
    {
        // Zero times a finite value is zero, and times an infinity or NaN it is NaN, which stays in the sum.
        var sum = 0.0;
        var i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var sums = Vector256<double>.Zero;
            foreach (var part in MemoryMarshal.Cast<double, Vector256<double>>(values))
            {
                sums += part * Vector256<double>.Zero;
            }

            sum = Vector256.Sum(sums);
            i = values.Length - (values.Length % Vector256<double>.Count);
        }

        for (; i < values.Length; i++)
        {
            sum += values[i] * 0;
        }

        return sum == 0;
    }

    private static void Read(ReadOnlySpan<double> values, long origin, Span<double> destination)
    {
        var done = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var from = MemoryMarshal.Cast<double, Vector256<double>>(values);
            var to = MemoryMarshal.Cast<double, Vector256<double>>(destination);
            var subtracted = Vector256.Create((double)origin);
            for (var i = 0; i < from.Length; i++)
            {
                to[i] = from[i] - subtracted;
            }

            done = from.Length * Vector256<double>.Count;
        }

        OneByOne(values[done..], origin, destination[done..]);
    }

    private static void Read(ReadOnlySpan<float> values, long origin, Span<double> destination)
    {
        var done = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var from = MemoryMarshal.Cast<float, Vector256<float>>(values);
            var to = MemoryMarshal.Cast<double, Vector256<double>>(destination);
            var subtracted = Vector256.Create((double)origin);
            for (var i = 0; i < from.Length; i++)
            {
                var (lower, upper) = Vector256.Widen(from[i]);
                to[2 * i] = lower - subtracted;
                to[(2 * i) + 1] = upper - subtracted;
            }

            done = from.Length * Vector256<float>.Count;
        }

        OneByOne(values[done..], origin, destination[done..]);
    }

    private static void Read(ReadOnlySpan<int> values, long origin, Span<double> destination)
    {
        // A whole number between −2^51 and 2^51 lies in the lower bits of its sum with this double.
        const double Shift = (1L << 52) + (1L << 51);
        var done = 0;
        if (Vector256.IsHardwareAccelerated && origin is > -(1L << 50) and < 1L << 50)
        {
            var from = MemoryMarshal.Cast<int, Vector256<int>>(values);
            var to = MemoryMarshal.Cast<double, Vector256<double>>(destination);
            var moved = Vector256.Create(BitConverter.DoubleToInt64Bits(Shift) - origin);
            var shift = Vector256.Create(Shift);
            for (var i = 0; i < from.Length; i++)
            {
                var (lower, upper) = Vector256.Widen(from[i]);
                to[2 * i] = (lower + moved).AsDouble() - shift;
                to[(2 * i) + 1] = (upper + moved).AsDouble() - shift;
            }

            done = from.Length * Vector256<int>.Count;
        }

        OneByOne(values[done..], origin, destination[done..]);
    }

    private static void OneByOne<T>(ReadOnlySpan<T> values, long origin, Span<double> destination)
        where T : unmanaged, System.Numerics.INumber<T>
    {
        destination = destination[..values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            destination[i] = ScaleSpace.Difference(values[i], origin);
        }
    }
}
