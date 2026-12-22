using System.Runtime.CompilerServices;

namespace HyperPlot;

/// <summary>
/// The cut of the keys of an <see cref="ElementIndex"/> into buckets (design §3.4 "要素の索引"): each bucket is one cell of a
/// group's quadtree, and the buckets are in the order of their keys. A sample of the keys decides which cells are split; the
/// table of the index does not depend on it, for the cells above the buckets are joined again where they hold too few.
/// </summary>
internal sealed class ElementPartition
{
    /// <summary>The most buckets: a bucket's number fits 16 bits beside the mark of a row that is not in the index.</summary>
    public const int MaxBuckets = 60_000;

    // The levels that one step of a look-up goes down: a step reads one of 256 entries.
    private const int StepLevels = 4;

    private readonly List<Cell> _cells = [];
    private readonly List<int> _entries = [];
    private readonly List<Bucket> _buckets = [];
    private readonly int[] _table;
    private readonly int[] _roots = new int[ElementKey.GroupCount];

    /// <summary>Initializes a new instance of the <see cref="ElementPartition"/> class.</summary>
    /// <param name="sample">The sample of the keys, in ascending order.</param>
    /// <param name="most">The most keys of the sample that a bucket is meant to hold: at least 1.</param>
    public ElementPartition(ReadOnlySpan<ulong> sample, long most)
    {
        // A sample that needs more buckets than there may be takes larger ones.
        while (!TryCut(sample, most))
        {
            most *= 2;
        }

        // One entry a group, and then the steps of each group's cells.
        for (var group = 0; group < ElementKey.GroupCount; group++)
        {
            _entries.Add(0);
        }

        for (var group = 0; group < ElementKey.GroupCount; group++)
        {
            _entries[group] = EntryOf(group);
        }

        _table = [.. _entries];
        _entries.Clear();
    }

    /// <summary>Gets the number of buckets.</summary>
    public int BucketCount => _buckets.Count;

    /// <summary>Gets the buckets in the order of their keys.</summary>
    public IReadOnlyList<Bucket> Buckets => _buckets;

    /// <summary>Gets the cells: first one a group, and the four children of a split cell next to each other in the order of their keys.</summary>
    public IReadOnlyList<Cell> Cells => _cells;

    /// <summary>Returns the bucket of a key.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The bucket.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int BucketOf(ulong key)
    {
        var table = _table;
        var entry = table[(int)(key >> ElementKey.GroupShift)];
        var shift = ElementKey.GroupShift;
        while (entry < 0)
        {
            shift -= 2 * StepLevels;
            entry = table[~entry + (int)((key >> shift) & 0xFF)];
        }

        return entry;
    }

    private bool TryCut(ReadOnlySpan<ulong> sample, long most)
    {
        _cells.Clear();
        _buckets.Clear();
        for (var group = 0; group < ElementKey.GroupCount; group++)
        {
            _cells.Add(default);
        }

        var from = 0;
        for (var group = 0; group < ElementKey.GroupCount; group++)
        {
            var key = (ulong)group << ElementKey.GroupShift;
            var to = from + LowerBound(sample[from..], key + (1UL << ElementKey.GroupShift));
            Cut(group, key, 0, sample[from..to], most);
            from = to;
        }

        return _buckets.Count <= MaxBuckets;
    }

    private void Cut(int cell, ulong key, int level, ReadOnlySpan<ulong> sample, long most)
    {
        if (sample.Length <= most || level == ElementKey.Bits || _buckets.Count > MaxBuckets)
        {
            _cells[cell] = new Cell(-1, _buckets.Count);
            _buckets.Add(new Bucket(key, level));
            return;
        }

        var first = _cells.Count;
        _cells[cell] = new Cell(first, -1);
        for (var child = 0; child < 4; child++)
        {
            _cells.Add(default);
        }

        var size = 1UL << (2 * (ElementKey.Bits - level - 1));
        for (var child = 0; child < 4; child++)
        {
            var at = key + ((ulong)child * size);
            var count = child == 3 ? sample.Length : LowerBound(sample, at + size);
            Cut(first + child, at, level + 1, sample[..count], most);
            sample = sample[count..];
        }
    }

    // A cell that is a bucket is the bucket's number; a split cell is the complement of where its 256 entries begin.
    private int EntryOf(int cell)
    {
        if (_cells[cell].FirstChild < 0)
        {
            return _cells[cell].Bucket;
        }

        var start = _entries.Count;
        for (var entry = 0; entry < 1 << (2 * StepLevels); entry++)
        {
            _entries.Add(0);
        }

        Fill(cell, start, StepLevels);
        return ~start;
    }

    private void Fill(int cell, int start, int levels)
    {
        var first = _cells[cell].FirstChild;
        if (levels == 0 || first < 0)
        {
            var entry = EntryOf(cell);
            for (var i = 0; i < 1 << (2 * levels); i++)
            {
                _entries[start + i] = entry;
            }

            return;
        }

        for (var child = 0; child < 4; child++)
        {
            Fill(first + child, start + (child << (2 * (levels - 1))), levels - 1);
        }
    }

    private static int LowerBound(ReadOnlySpan<ulong> keys, ulong key)
    {
        var (from, to) = (0, keys.Length);
        while (from < to)
        {
            var middle = (from + to) >>> 1;
            if (keys[middle] < key)
            {
                from = middle + 1;
            }
            else
            {
                to = middle;
            }
        }

        return from;
    }

    /// <summary>One bucket.</summary>
    /// <param name="Key">The least key of its cell.</param>
    /// <param name="Level">The level of its cell.</param>
    internal readonly record struct Bucket(ulong Key, int Level);

    /// <summary>One cell of the cut.</summary>
    /// <param name="FirstChild">The first of the four children, or −1 for a bucket.</param>
    /// <param name="Bucket">The bucket, or −1 for a split cell.</param>
    internal readonly record struct Cell(int FirstChild, int Bucket);
}
