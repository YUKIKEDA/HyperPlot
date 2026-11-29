using System.Numerics;

namespace HyperPlot.Rendering;

/// <summary>
/// A region cut into blocks of a power of two of units, which a buddy system hands out and takes back (design §5.5.2
/// "同時に読む数とステージング" "送り先", Issue #682): the region is a row of trees of the same number of units, and a block
/// never crosses a tree. A block given back joins its buddy when the buddy is free. Each node keeps the largest free block
/// under it, so a request walks from a root to its block and back, and nothing is searched unit by unit.
/// </summary>
/// <remarks>Called by one thread at a time. Allocates nothing after it is made.</remarks>
internal sealed class BuddyBlocks
{
    private readonly int _treeUnits;
    private readonly int _nodes;
    private readonly int _units;

    // Of each tree's nodes, root first and each node's children at 2n + 1 and 2n + 2: the units of the largest free block
    // under the node, 0 when none.
    private readonly int[] _largest;

    /// <summary>Initializes a new instance of the <see cref="BuddyBlocks"/> class: a region of free trees.</summary>
    /// <param name="trees">The trees, 1 or more.</param>
    /// <param name="treeUnits">The units of a tree, a power of two.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="trees"/> is 0 or less, or <paramref name="treeUnits"/> is not a power of two.</exception>
    internal BuddyBlocks(int trees, int treeUnits)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(trees);
        if (!int.IsPow2(treeUnits))
        {
            throw new ArgumentOutOfRangeException(nameof(treeUnits), treeUnits, "The units of a tree must be a power of two.");
        }

        (_treeUnits, _nodes) = (treeUnits, (2 * treeUnits) - 1);
        _largest = new int[trees * _nodes];
        for (var i = 0; i < _largest.Length; i++)
        {
            // A node at depth d, whose index in its tree is from 2^d − 1, holds a tree's units over 2^d.
            _largest[i] = treeUnits >> BitOperations.Log2((uint)((i % _nodes) + 1));
        }

        (_units, FreeUnits) = (trees * treeUnits, trees * treeUnits);
    }

    /// <summary>Gets the units of the region not handed out.</summary>
    internal int FreeUnits { get; private set; }

    /// <summary>
    /// Returns the units of the block that holds a count of items: the least power of two of units at least the count over
    /// the items a unit, and 0 for no item.
    /// </summary>
    /// <param name="count">The items, 0 or more.</param>
    /// <param name="unit">The items of a unit, 1 or more.</param>
    internal static int UnitsOf(int count, int unit) => count == 0 ? 0 : (int)BitOperations.RoundUpToPowerOf2((uint)((count + unit - 1) / unit));

    /// <summary>Hands out a free block, from the first tree that has one: the unit it begins at, or −1 when no block of the size is free.</summary>
    /// <param name="units">The units of the block, a power of two at most a tree's.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="units"/> is not a power of two, or is more than a tree's.</exception>
    internal int Take(int units)
    {
        if (!int.IsPow2(units) || units > _treeUnits)
        {
            throw new ArgumentOutOfRangeException(nameof(units), units, "A block is a power of two of units, at most a tree.");
        }

        for (var root = 0; root < _largest.Length; root += _nodes)
        {
            if (_largest[root] < units)
            {
                continue;
            }

            var (node, size) = (0, _treeUnits);
            while (size != units)
            {
                var left = (2 * node) + 1;
                node = _largest[root + left] >= units ? left : left + 1;
                size /= 2;
            }

            _largest[root + node] = 0;
            var at = ((node + 1) * size) - _treeUnits;
            while (node > 0)
            {
                node = (node - 1) / 2;
                _largest[root + node] = Math.Max(_largest[root + (2 * node) + 1], _largest[root + (2 * node) + 2]);
            }

            FreeUnits -= units;
            return ((root / _nodes) * _treeUnits) + at;
        }

        return -1;
    }

    /// <summary>Takes back a block handed out: it joins its buddy, and so on up, while the buddy is free.</summary>
    /// <param name="at">The unit the block begins at, from <see cref="Take"/>.</param>
    /// <param name="units">The units it was handed out with.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="units"/> is not a power of two of at most a tree's, or <paramref name="at"/> is outside the region or not on a multiple of them.</exception>
    /// <exception cref="InvalidOperationException">No block of the units begins at the unit handed out: it was given back already, or handed out with other units.</exception>
    internal void Give(int at, int units)
    {
        if (!int.IsPow2(units) || units > _treeUnits || at < 0 || at % units != 0 || at >= _units)
        {
            throw new ArgumentOutOfRangeException(
                nameof(at),
                at,
                "A block begins on a multiple of its units, a power of two of at most a tree's, inside the region."
            );
        }

        var (tree, within) = Math.DivRem(at, _treeUnits);
        var root = tree * _nodes;
        var node = (within / units) + (_treeUnits / units) - 1;

        // A node handed out holds 0, and its children, untouched since it was whole, hold their whole: a block given back
        // twice finds a node that is not 0, and one given back with other units a node that is not 0 or whose children
        // are handed out too (a node above blocks handed out holds 0 as well).
        var child = (2 * node) + 1;
        var whole = units / 2;
        if (_largest[root + node] != 0 || (units > 1 && (_largest[root + child] != whole || _largest[root + child + 1] != whole)))
        {
            throw new InvalidOperationException("A block is given back once, with the units it was handed out with.");
        }

        _largest[root + node] = units;
        for (var size = units; node > 0; size *= 2)
        {
            node = (node - 1) / 2;
            var (left, right) = (_largest[root + (2 * node) + 1], _largest[root + (2 * node) + 2]);
            _largest[root + node] = left == size && right == size ? 2 * size : Math.Max(left, right);
        }

        FreeUnits += units;
    }
}
