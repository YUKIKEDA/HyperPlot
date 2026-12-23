using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// One bucket of the build of an <see cref="OctreeIndex"/> (design §13.3 "構築の段"): a cube whose points one worker sorts,
/// and what the later stages made of them.
/// </summary>
internal sealed unsafe class OctreeBucket : IDisposable
{
    private readonly byte[] _headLevels = new byte[OctreePosition.GridBits];
    private readonly int[] _takenBefore = new int[OctreePosition.GridBits + 1];
    private OctreePoint* _taken;
    private int _takenCount;

    /// <summary>Initializes a new instance of the <see cref="OctreeBucket"/> class.</summary>
    /// <param name="row">The leaf of the counting table.</param>
    /// <param name="isStreamed">Whether the points share one grid cell and are too many to sort.</param>
    public OctreeBucket(in SpatialRow row, bool isStreamed)
    {
        (Code, Level, First, Count, IsStreamed) = (row.Code, row.Level, row.First, row.Count, isStreamed);
    }

    /// <summary>Gets the cube.</summary>
    public ulong Code { get; }

    /// <summary>Gets the cube's level.</summary>
    public int Level { get; }

    /// <summary>Gets the position in the copy of the bucket's first point, as the writing stage left it.</summary>
    public long First { get; }

    /// <summary>Gets the number of points.</summary>
    public long Count { get; }

    /// <summary>Gets a value indicating whether the bucket is read in parts and not sorted: all its points share one grid cell.</summary>
    public bool IsStreamed { get; }

    /// <summary>Gets or sets the bucket's first points in the shuffled order.</summary>
    public OctreeHead[] Heads { get; set; } = [];

    /// <summary>Gets the number of heads that nodes above the bucket took.</summary>
    public int HeadsTaken { get; private set; }

    /// <summary>Gets or sets the nodes of the bucket in pre-order, with rows and positions from the bucket's first.</summary>
    public OctreeNode[] Nodes { get; set; } = [];

    /// <summary>Gets or sets the number of points of <see cref="Nodes"/>, which take the first places of the bucket.</summary>
    public long KeptCount { get; set; }

    /// <summary>Gets the points that the nodes above the bucket took.</summary>
    public int TakenCount => _takenCount;

    /// <summary>Gives the next head to the node above the bucket at a level.</summary>
    /// <param name="level">The level, greater than that of the call before.</param>
    public void TakeHead(int level) => _headLevels[HeadsTaken++] = (byte)level;

    /// <summary>Returns the level of the node that took a head.</summary>
    /// <param name="head">The head, among the first <see cref="HeadsTaken"/>.</param>
    /// <returns>The level.</returns>
    public int HeadLevel(int head) => _headLevels[head];

    /// <summary>Allocates the points that the nodes above the bucket took.</summary>
    /// <param name="takenBefore">For each level, the number of points that the levels above it took; and the number of all.</param>
    /// <returns>The points, for the caller to set.</returns>
    public Span<OctreePoint> AllocateTaken(ReadOnlySpan<int> takenBefore)
    {
        takenBefore.CopyTo(_takenBefore);
        _takenBefore.AsSpan(takenBefore.Length).Fill(takenBefore[^1]);
        var count = takenBefore[^1];
        if (count > 0)
        {
            _taken = (OctreePoint*)NativeMemory.Alloc((nuint)count, (nuint)sizeof(OctreePoint));
            _takenCount = count;
        }

        return new Span<OctreePoint>(_taken, _takenCount);
    }

    /// <summary>Returns the points that the node above the bucket at a level took, in the order of their keys.</summary>
    /// <param name="level">The level, below <see cref="Level"/>.</param>
    /// <returns>The points, with positions in that node.</returns>
    public ReadOnlySpan<OctreePoint> TakenAt(int level) =>
        new ReadOnlySpan<OctreePoint>(_taken, _takenCount)[_takenBefore[level].._takenBefore[level + 1]];

    /// <summary>Frees the points that the nodes above the bucket took.</summary>
    public void Dispose()
    {
        NativeMemory.Free(_taken);
        _taken = null;
        _takenCount = 0;
    }
}
