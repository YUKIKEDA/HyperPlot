using System.Numerics;

namespace HyperPlot;

/// <summary>
/// The block of one chunk's pyramid (design §3.3): spans over its levels' minima, maxima, counts, and sums, where a
/// <see cref="PyramidLayout"/> puts them. A pyramid's blocks and an appended chunk's (§3.5) are read and written through it.
/// </summary>
/// <remarks>
/// The owner allocated the block for the layout, and frees it only when nothing reads or writes it. Every read and write
/// goes through a span of the level's length, so it is bounds-checked.
/// </remarks>
internal readonly unsafe struct PyramidBlock<T>(nint block, PyramidLayout layout)
    where T : unmanaged, INumber<T>
{
    // The spans cover regions of the block that its layout counted into ByteCount, the size the owner allocated.
    public Span<double> Sums => new((byte*)block + layout.SumOffset, layout.Count(PyramidLayout.SumLevel));

    public Span<T> Mins(int level) => new((byte*)block + layout.MinOffset(level), layout.Count(level));

    public Span<T> Maxs(int level) => new((byte*)block + layout.MaxOffset(level), layout.Count(level));

    /// <summary>Returns a level's counts of values that are not NaN, in the width <see cref="PyramidLayout.NumberWidth"/> gives.</summary>
    public Span<TNumber> Numbers<TNumber>(int level)
        where TNumber : unmanaged => new((byte*)block + layout.NumberOffset(level), layout.Count(level));

    /// <summary>Returns a bucket's count of values that are not NaN, read in its level's width.</summary>
    public int NumberOf(int level, int bucket) =>
        PyramidLayout.NumberWidth(level) switch
        {
            1 => Numbers<byte>(level)[bucket],
            2 => Numbers<ushort>(level)[bucket],
            _ => (int)Numbers<uint>(level)[bucket],
        };

    /// <summary>
    /// Makes the buckets [<paramref name="first"/>, <paramref name="end"/>) of a level above the first from their children: the
    /// next finer level's 8 each, or as many as that level has.
    /// </summary>
    public void Combine(int level, int first, int end)
    {
        var childMins = Mins(level - 1);
        var childMaxs = Maxs(level - 1);
        var childCount = layout.Count(level - 1);
        var mins = Mins(level);
        var maxs = Maxs(level);
        for (var bucket = first; bucket < end; bucket++)
        {
            var numbers = 0;
            var min = default(T);
            var max = default(T);
            var childEnd = Math.Min((bucket + 1) << PyramidLayout.ShiftStep, childCount);
            for (var child = bucket << PyramidLayout.ShiftStep; child < childEnd; child++)
            {
                var childNumbers = NumberOf(level - 1, child);
                if (childNumbers == 0)
                {
                    continue;
                }

                min = numbers > 0 ? T.Min(min, childMins[child]) : childMins[child];
                max = numbers > 0 ? T.Max(max, childMaxs[child]) : childMaxs[child];
                numbers += childNumbers;
            }

            (mins[bucket], maxs[bucket]) = (min, max);
            SetNumber(level, bucket, numbers);
        }
    }

    private void SetNumber(int level, int bucket, int number)
    {
        switch (PyramidLayout.NumberWidth(level))
        {
            case 1:
                Numbers<byte>(level)[bucket] = (byte)number;
                break;
            case 2:
                Numbers<ushort>(level)[bucket] = (ushort)number;
                break;
            default:
                Numbers<uint>(level)[bucket] = (uint)number;
                break;
        }
    }
}
