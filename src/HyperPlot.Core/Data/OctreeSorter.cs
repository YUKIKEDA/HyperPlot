using System.Numerics;

namespace HyperPlot;

/// <summary>Sorts the points of a bucket by their keys. Points with one key keep their order.</summary>
internal static class OctreeSorter
{
    // Up to this many points are put in place one by one.
    private const int FewPoints = 32;

    // A digit has at most this many bits, and about 8 points fall on each of its values.
    private const int MostDigitBits = 11;

    /// <summary>Sorts points.</summary>
    /// <param name="items">The points.</param>
    /// <param name="room">Room for as many points, whose contents are lost.</param>
    public static void Sort(Span<OctreeItem> items, Span<OctreeItem> room)
    {
        if (items.Length <= FewPoints)
        {
            Insert(items);
            return;
        }

        var differing = 0UL;
        var first = items[0].Key;
        foreach (ref readonly var item in items)
        {
            differing |= item.Key ^ first;
        }

        if (differing == 0)
        {
            return;
        }

        // The highest bit in which two keys differ is in the digit, so each call splits the points. The digits of nested
        // calls share the 63 bits of a key, which bounds the stack.
        var bits = 64 - BitOperations.LeadingZeroCount(differing);
        var digit = Math.Min(bits, Math.Clamp(BitOperations.Log2((uint)items.Length) - 3, 1, MostDigitBits));
        var shift = bits - digit;
        var mask = (1 << digit) - 1;
        Span<int> ends = stackalloc int[mask + 1];
        ends.Clear();
        foreach (ref readonly var item in items)
        {
            ends[(int)(item.Key >> shift) & mask]++;
        }

        var next = 0;
        foreach (ref var end in ends)
        {
            (end, next) = (next, next + end);
        }

        room = room[..items.Length];
        foreach (ref readonly var item in items)
        {
            room[ends[(int)(item.Key >> shift) & mask]++] = item;
        }

        room.CopyTo(items);
        if (shift == 0)
        {
            return;
        }

        var start = 0;
        foreach (var end in ends)
        {
            if (end - start > 1)
            {
                Sort(items[start..end], room[start..end]);
            }

            start = end;
        }
    }

    private static void Insert(Span<OctreeItem> items)
    {
        for (var i = 1; i < items.Length; i++)
        {
            var item = items[i];
            var place = i;
            while (place > 0 && items[place - 1].Key > item.Key)
            {
                items[place] = items[place - 1];
                place--;
            }

            items[place] = item;
        }
    }
}
