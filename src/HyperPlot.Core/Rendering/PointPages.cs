using System.Numerics;
using System.Runtime.InteropServices;

namespace HyperPlot.Rendering;

/// <summary>
/// The pages of points a backend keeps on the GPU (design §5.1 "生の点のページ", §5.5.2, row R3a): a page is a run of 65,536
/// points of a spatial snapshot's copy, or the rest of it, 12 bytes a point. Core decides which pages stay, by the byte
/// budget it shares with the tiles and one least-recently-used order over the tiles and the pages (design §5.5.2 "1 つの
/// LRU"), and the frame sends the pages the workers have read; the
/// backend makes a buffer for each and draws from it. A page is cut into blocks of a size its layer's parts set (row R3b2,
/// design §5.5.2 "ブロック"), and holds each block's points in steps of <see cref="Stride"/> through the copy's order, so a
/// page is drawn by whole blocks.
/// </summary>
/// <remarks>
/// The frame's thread never reads a copy (design §5.5.2 "ページの読み出し", row R3b2): a page not on the GPU takes a read
/// of the bytes it holds, out of <see cref="ReadPages"/> pages' worth, a worker of the snapshot's index's pool reads it into
/// the staging, and a later frame sends it. The members other than the readers' are called by one thread at a time.
/// Allocates nothing after the first request, but for the first request of a pool, which registers the pool's reader.
/// </remarks>
internal sealed class PointPages
{
    /// <summary>The points of a page: the last page of a copy holds the rest.</summary>
    internal const int PagePoints = 65_536;

    /// <summary>The bytes of a point on the GPU.</summary>
    internal const int PointBytes = 12;

    /// <summary>The most points of a block: half a page, the block of a layer of one part.</summary>
    internal const int MaxBlockPoints = 32_768;

    /// <summary>The fewest points of a block that is not a page's last: the block of a layer of 64 parts or more.</summary>
    internal const int MinBlockPoints = 512;

    /// <summary>
    /// The whole pages' worth of points the reads asked for, being read, and read but not yet sent hold at once (design
    /// §5.5.2 "同時に読む数とステージング", Issue #682): two frames of <see cref="ResidencyCache.FrameUpload"/>, so that a copy
    /// not in the page cache still sends five whole pages a frame, and as many bytes of thinned pages. One set a cache, shared
    /// by every plot and layer that draws with it, whatever their pools.
    /// </summary>
    internal static readonly int ReadPages = SpikeEnv("HP709_READPAGES", 10);

    /// <summary>
    /// The points a read's destination is counted in (design §5.5.2 "送り先"): those of a page at the least step, 1/512 of a
    /// page; a read takes a power of two of them.
    /// </summary>
    internal const int ReadUnit = PagePoints >> Halvings;

    /// <summary>
    /// The reads a cache keeps (design §5.5.2 "読みの記録"): enough for <see cref="ReadPages"/> pages' worth of pages at the
    /// least step, 5,120.
    /// </summary>
    internal static readonly int Reads = ReadPages * (PagePoints / ReadUnit);

    /// <summary>
    /// The whole pages a read sorts from (design §5.5.2 "並べ替えの元"): one for each read being read, shared, so that at most
    /// ten workers read at once.
    /// </summary>
    internal const int Sources = 10;

    /// <summary>The points of the staging: the pages to read into, then the pages' worth to send from.</summary>
    internal static readonly int StagingPoints = (Sources + ReadPages) * PagePoints;

    // Spike #709 (measurement only): the frames a read lives past the product's, and the log of the reads let go of.
    internal static readonly int SpikeLife = SpikeEnv("HP709_LIFE", 0);

    internal static int SpikeEnv(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : fallback;

    /// <summary>Spike #709: one event. Type 0 let go at a frame's start, 1 let go for a Shrink's room, 2 withdrawn for room, 3 sent, 4 withdrawn unasked, 5 asked for and not refreshed (full), 6 asked for and not refreshed (slot does not rebuild).</summary>
    internal readonly record struct SpikeEvent(int Type, int Kind, int Other, long Frame, long AskedFrame, long Wanted, long LastRequested, long Refused, long AskedTicks, long TakenTicks, long EndTicks, long AtTicks, int Count, int Reason, int State);

    internal readonly List<SpikeEvent> SpikeEvents = new(1 << 16);
    internal readonly List<(long Frame, long Ticks)> SpikeFrames = new(1 << 12);
    private readonly Dictionary<Key, long> _spikeRequested = new(1 << 16);
    internal bool SpikeOn { get; set; }

    private void SpikeLog(int type, ReadSlot read, int kind, int other, int reason)
    {
        if (!SpikeOn)
        {
            return;
        }

        var requested = _spikeRequested.TryGetValue(read.Key, out var at) ? at : -1;
        SpikeEvents.Add(new SpikeEvent(type, kind, other, _owner.Frame, read.AskedFrame, read.Wanted, requested, read.Refused, read.AskedTicks, read.TakenTicks, read.EndTicks, TimeProvider.System.GetTimestamp(), read.Count, reason, Volatile.Read(ref read.State)));
    }

    /// <summary>
    /// The step through a block's points in the copy's order: point k of the block on the GPU is point k × 104,729 modulo
    /// the block's count. The step is a prime above the points of a block, so every point is taken once.
    /// </summary>
    /// <remarks>
    /// Measured, not explained: 1e7 discs of 6 pixels at alpha 0.6 took 15.9 ms of GPU time a frame in the copy's order,
    /// where a point's neighbors lie within a pixel of it, and 11.3 to 12.0 ms in steps through the page (RTX 3060 Ti,
    /// 1,920 × 1,080; Issue #438, docs/benchmarks/r3a-points.md). A layer of 8 parts took 15.3 to 16.1 ms in steps through
    /// the page and 9.9 ms in steps through blocks of 4,096 points (Issue #472, sweep 1). What in the GPU makes the
    /// differences was not found.
    /// </remarks>
    internal const int Stride = 104_729;

    /// <summary>
    /// The halvings from the whole of a block to the least step of a <see cref="PointDraw.Points"/> layer over the budget
    /// (design §5.5.2 "`Points` と予算" "段"): 1/512, at which a block of the fewest points, 512, keeps one.
    /// </summary>
    internal const int Halvings = 9;

    // The states of a read (design §5.5.2 "読みの場所の状態"): the frame's thread moves Free to Asked and back, and Read to
    // Free; a worker moves Asked to Reading, winning the exchange, and Reading to Read.
    private const int Free = 0;
    private const int Asked = 1;
    private const int Reading = 2;
    private const int Read = 3;

    private readonly ResidencyCache _owner;
    private readonly Dictionary<Key, int> _slots = [];
    private readonly List<PointUpload> _uploads = [];
    private readonly List<int> _dropped = [];
    private readonly List<PageReader> _readers = [];

    // The smallest destination, in units, a read of each kind could not find room for in this frame once it had withdrawn
    // what yields to it (Ask): a later request of the kind at as many units or more searches nothing until a read lets
    // room go.
    private readonly int[] _roomless = [int.MaxValue, int.MaxValue, int.MaxValue];

    // The headless render waits on it for the reads in flight; a worker pulses it when one ends and someone waits.
    private readonly object _readGate = new();

    // The reads, the index of each read held from its key, the destinations, and the reads staged to send, made with the
    // staging at the first request (design §5.5.2 "読みの記録"). The workers read the array.
    private ReadSlot[] _reads = [];
    private Dictionary<Key, int>? _readOf;
    private BuddyBlocks? _destinations;
    private List<int>? _scheduled;

    // The lowest read that may not be held, where the search for one begins; and one past the last read held, which every
    // look over the reads stops at (a frame with no read held looks at none). Held reads are kept low: a read is taken
    // from the lowest free one. The workers read the second: volatile writes.
    private int _firstFree;
    private int _top;

    // The reads asked for, which a worker's turn reads first (design §5.5.2 "読みの記録"); the sort sources being read
    // from, a bit each; and whether a worker found every source taken and did not read. Interlocked.
    private int _asked;
    private int _sources;
    private int _starved;

    private Key?[] _keys = [];
    private long[] _lastUsed = [];

    // The release (ResidencyCache.Releases) at which each slot was last let go of, which a kept list checks (design §5.5.2
    // "予算").
    private long[] _lastFreed = [];
    private int[] _counts = [];

    // The step each slot's page holds (design §5.5.2 "`Points` と予算" "ページが持つもの"): one page, one step at a time; and
    // the step it was last asked for at.
    private int[] _steps = [];
    private int[] _wanted = [];
    private ResidentPoint[]? _staging;
    private int _staged;
    private int _waiters;

    // Written by the frame's thread, read by the workers: volatile reads and writes.
    private bool _detached;

    internal PointPages(ResidencyCache owner) => _owner = owner;

    // The reads up to the last held, for the frame's thread.
    private ReadOnlySpan<ReadSlot> Live => _reads.AsSpan(0, _top);

    // The same for the workers and a pool's disposal: the top is read first, as the frame writes the reads before it.
    private ReadOnlySpan<ReadSlot> Shared
    {
        get
        {
            var top = Volatile.Read(ref _top);
            var reads = Volatile.Read(ref _reads);
            return reads.AsSpan(0, Math.Min(top, reads.Length));
        }
    }

    /// <summary>Gets the bytes of the pages that are on the GPU or staged for it.</summary>
    internal long BytesInUse { get; private set; }

    /// <summary>Gets the bytes of the pages staged since the backend last sent, a part of <see cref="ResidencyCache.BytesThisFrame"/>.</summary>
    internal long BytesThisFrame => (long)_staged * PointBytes;

    /// <summary>Gets the pages to send before the frame draws: the backend makes a buffer for each slot.</summary>
    internal ReadOnlySpan<PointUpload> Uploads => CollectionsMarshal.AsSpan(_uploads);

    /// <summary>Gets the slots whose pages were let go of since the last <see cref="Sent"/>: the backend releases their buffers before it sends.</summary>
    internal ReadOnlySpan<int> Dropped => CollectionsMarshal.AsSpan(_dropped);

    /// <summary>Gets the number of pages on the GPU or staged for it. Tests only.</summary>
    internal int PagesInUse => _slots.Count;

    /// <summary>Gets the bytes of the staging, 0 before the first request (design §5.5.2 "同時に読む数とステージング"). Tests only.</summary>
    internal long StagingBytes => (_staging?.LongLength ?? 0) * PointBytes;

    /// <summary>Gets the number of pools a reader is registered with. Tests only.</summary>
    internal int ReaderCount => _readers.Count;

    /// <summary>Gets the number of reads asked for, being read, or read and not yet sent. Tests only.</summary>
    internal int ReadsInUse
    {
        get
        {
            var count = 0;
            foreach (var read in Live)
            {
                count += Volatile.Read(ref read.State) != Free ? 1 : 0;
            }

            return count;
        }
    }

    /// <summary>
    /// Gets the bytes of the destinations the reads asked for, being read, or read and not yet sent hold, at most
    /// <see cref="ReadPages"/> whole pages (design §5.5.2 "送り先"). Tests and measurements only.
    /// </summary>
    internal long ReadBytesInUse =>
        _destinations is null ? 0 : ((long)ReadPages * PagePoints * PointBytes) - ((long)_destinations.FreeUnits * ReadUnit * PointBytes);

    /// <summary>
    /// Gets the number of reads a look over them sees: up to the last one held (design §5.5.2 "読みの記録"), none once every
    /// read is let go of and a frame has started. Tests only.
    /// </summary>
    internal int ReadsLookedAt => _top;

    /// <summary>Gets the number of sort sources a worker reads into now (design §5.5.2 "並べ替えの元"). Tests only.</summary>
    internal int SourcesInUse => BitOperations.PopCount((uint)Volatile.Read(ref _sources));

    /// <summary>Gets the ticks of the last <see cref="BeginFrame"/>, which looks at every read (design §9, Issue #682). Measurements only.</summary>
    internal long BeginTicks { get; private set; }

    /// <summary>Gets the number of requests of the current frame that found their page not on the GPU.</summary>
    internal int MissedThisFrame { get; private set; }

    /// <summary>Gets the number of pages the current frame staged to send.</summary>
    internal int ScheduledThisFrame { get; private set; }

    /// <summary>Gets the number of pages on the GPU or staged for it that the current frame used.</summary>
    internal int UsedThisFrame { get; private set; }

    /// <summary>
    /// Gets the number of requests of the current frame that searched the reads or the slots for a page not on the GPU
    /// (design §5.5.2 "予算が満ちたフレーム"): none once the frame is known full. Tests only.
    /// </summary>
    internal int SearchesThisFrame { get; private set; }

    /// <summary>
    /// Gets the number of requests of the current frame whose page on the GPU still waits to be put again at the step asked
    /// for (<see cref="Rebuilds"/>): a render that waits goes on for them (design §5.5.2 "送り直し").
    /// </summary>
    internal int WaitingThisFrame { get; private set; }

    /// <summary>Gets the number of pages put on the GPU again in their slots at another step so far (design §5.5.2 "送り直し"). Tests and measurements only.</summary>
    internal int Rebuilt { get; private set; }

    /// <summary>
    /// Gets the number of reads asked for that a frame's start withdrew so far, as the frame before did not ask for them
    /// again (design §5.5.2 "要らなくなった読み"). Measurements only (Issue #697).
    /// </summary>
    internal int WithdrawnUnasked { get; private set; }

    /// <summary>
    /// Gets the number of reads asked for that a request withdrew so far to make room in the destinations for its own
    /// (design §5.5.2 "取り下げ", Issue #682). Measurements only (Issue #697).
    /// </summary>
    internal int WithdrawnForRoom { get; private set; }

    /// <summary>
    /// Gets the number of pages read and let go of unsent so far: at a frame's start (not asked for again, stale, or failed)
    /// or for the room of a shorter page put again (design §5.5.2 "要らなくなった読み"). Measurements only (Issue #697).
    /// </summary>
    internal int LetGoUnsent { get; private set; }

    /// <summary>
    /// Gets or sets a value indicating whether a recording draws every block of each page it draws a block of, in view or
    /// not: the form the blocks in view are compared with (design §9 "重なりと予算", §10 R3b2 row). Tests and benchmarks
    /// only.
    /// </summary>
    internal bool DrawsWholePages { get; set; }

    /// <summary>
    /// Gets or sets a hook a worker calls before it reads a page, with the snapshot and the page: a test holds the reads in
    /// it, or makes one throw. Tests only.
    /// </summary>
    internal Action<SpatialSnapshot, int>? TestRead { get; set; }

    /// <summary>
    /// Returns the points of a block of a layer's pages (design §5.5.2 "ブロック"): 32,768 over the parts, rounded up to a
    /// power of two, from 512 to 32,768. A block's size divides a page's, so no block crosses a page.
    /// </summary>
    /// <param name="parts">The parts of the layer that lie over one another in a panel, 1 or more.</param>
    internal static int BlockPoints(int parts)
    {
        var block = MinBlockPoints;
        while (block < MaxBlockPoints && (long)block * parts < MaxBlockPoints)
        {
            block *= 2;
        }

        return block;
    }

    /// <summary>Returns the number of points of a page of a snapshot.</summary>
    internal static int PointsOf(SpatialSnapshot snapshot, int page) => (int)Math.Min(PagePoints, snapshot.PointCount - ((long)page * PagePoints));

    /// <summary>
    /// Returns the least step of a <see cref="PointDraw.Points"/> layer over the budget (design §5.5.2 "`Points` と予算"
    /// "段"): steps go from 0, the whole of every block, down by a ratio of 2 to the power of 1 over the steps a halving, to
    /// 1/512 (<see cref="Halvings"/>). A step past it draws no point.
    /// </summary>
    /// <param name="perHalving">The steps a halving: 1 for the ratio 2 (<see cref="ResidencyCache.StepsPerHalving"/>).</param>
    internal static int LeastStep(int perHalving) => Halvings * perHalving;

    /// <summary>Returns the share of a block's points a step keeps: 2^(−step ÷ <paramref name="perHalving"/>), 1 at step 0.</summary>
    internal static double Fraction(int step, int perHalving)
    {
        var (halvings, rest) = Math.DivRem(step, perHalving);
        var share = rest == 0 ? 1 : Math.Pow(2, -(double)rest / perHalving);
        return Math.ScaleB(share, -halvings);
    }

    /// <summary>
    /// Returns the step of a share (design §5.5.2 "`Points` と予算" "段"): the step of the largest fraction at most the share
    /// (the lowest number of such steps), 0 for a share of 1 or more, and <see cref="LeastStep"/> plus 1, which draws no point, for a share under the least
    /// step's or one that is NaN.
    /// </summary>
    internal static int StepFor(double share, int perHalving)
    {
        var least = LeastStep(perHalving);
        for (var step = 0; step <= least; step++)
        {
            if (Fraction(step, perHalving) <= share)
            {
                return step;
            }
        }

        return least + 1;
    }

    /// <summary>
    /// Returns the points a step keeps of a block (design §5.5.2 "ページが持つもの"): the first ⌊share × the block's points⌋
    /// of its order on the GPU; none past <see cref="LeastStep"/>.
    /// </summary>
    internal static int Kept(int points, int step, int perHalving) =>
        step == 0 ? points
        : step > LeastStep(perHalving) ? 0
        : (int)Math.Floor(points * Fraction(step, perHalving));

    /// <summary>Returns the points a page of a step holds: each block's kept points, block by block, the last block holding the rest.</summary>
    internal static int KeptOfPage(int points, int block, int step, int perHalving)
    {
        var (whole, rest) = Math.DivRem(points, block);
        return (whole * Kept(block, step, perHalving)) + Kept(rest, step, perHalving);
    }

    /// <summary>Returns the staged points of an upload.</summary>
    internal ReadOnlySpan<ResidentPoint> Staged(in PointUpload upload) => _staging.AsSpan(upload.Offset, upload.Count);

    /// <summary>Returns the step the page in a slot holds (design §5.5.2 "`Points` と予算" "ページが持つもの"): 0 for the whole of each block.</summary>
    internal int StepOf(int slot) => _steps[slot];

    /// <summary>
    /// Returns the slot of a page, or −1 when it is not on the GPU and cannot be sent this frame (design §5.5.2 "ページの
    /// 読み出し"). A page a worker has read is sent when the frame's upload and the budget allow; a page not read yet takes a
    /// free read, which a worker of the snapshot's index's pool reads, and is sent in a later frame. A page used this frame
    /// is never let go of for another this frame. Once the frame is known full, a page not on the GPU is −1 at once, with no
    /// search (design §5.5.2 "予算が満ちたフレーム").
    /// </summary>
    /// <param name="snapshot">The full snapshot, which the caller borrows.</param>
    /// <param name="page">The page: the points from page × 65,536.</param>
    /// <param name="block">
    /// The points of a block, from <see cref="BlockPoints"/>: the page is put in steps block by block, and the page's last
    /// block holds the rest. A page asked for with another block is another page, and the first is let go of as any page
    /// not used.
    /// </param>
    /// <param name="step">
    /// The step the page is asked for at (design §5.5.2 "`Points` と予算"): 0 for the whole of each block, or a step to
    /// <see cref="LeastStep"/> that keeps the first points of each block. A page on the GPU at another step stays and is
    /// drawn as it is (<see cref="StepOf"/>), and is put again in its place at this step (design §5.5.2 "送り直し"): at once
    /// when it holds fewer points, and only while the cache has less room than <see cref="ResidencyCache.FrameUpload"/> when
    /// it holds more. A page not on the GPU is read at this step.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="block"/> is 0 or less, or <paramref name="step"/> is outside 0 to <see cref="LeastStep"/>.</exception>
    internal int Request(SpatialSnapshot snapshot, int page, int block, int step = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(block);
        ArgumentOutOfRangeException.ThrowIfNegative(step);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(step, LeastStep(_owner.StepsPerHalving));
        var key = new Key(snapshot, page, block);
        var frame = _owner.Frame;
        if (SpikeOn)
        {
            _spikeRequested[key] = frame;
        }

        if (_slots.TryGetValue(key, out var slot))
        {
            if (_lastUsed[slot] != frame)
            {
                _lastUsed[slot] = frame;
                UsedThisFrame++;
            }

            _wanted[slot] = step;
            if (Rebuilds(slot))
            {
                Rebuild(key, slot, step, frame);
                WaitingThisFrame += Rebuilds(slot) ? 1 : 0;
            }
            else if (SpikeOn && _readOf is not null && _readOf.TryGetValue(key, out var held) && _reads[held].Held && _reads[held].Wanted != frame)
            {
                SpikeLog(6, _reads[held], (int)_reads[held].Kind, 0, 0);
            }

            return slot;
        }

        // A frame known full sends no page more, so the rest of its requests search for none (design §5.5.2 "予算が満ちた
        // フレーム"): every tile and page is this frame's, and the budget has no room for one.
        MissedThisFrame++;
        if (_owner.IsFull((long)KeptOfPage(PointsOf(snapshot, page), block, step, _owner.StepsPerHalving) * PointBytes))
        {
            if (SpikeOn && _readOf is not null && _readOf.TryGetValue(key, out var held) && _reads[held].Held && _reads[held].Wanted != frame)
            {
                SpikeLog(5, _reads[held], (int)_reads[held].Kind, 0, 0);
            }

            return -1;
        }

        SearchesThisFrame++;
        var r = FindRead(key);
        if (r < 0)
        {
            Ask(key, frame, step, ReadKind.New);
            return -1;
        }

        var read = _reads[r];
        read.Wanted = frame;
        if (Volatile.Read(ref read.State) != Read)
        {
            return -1;
        }

        if (read.Failure is not null)
        {
            // The index records the failure (design §5.5.2 "読みの例外"): the layer fails at its next poll.
            Release(read);
            return -1;
        }

        if (read.Lost || read.Generation != read.AskedGeneration)
        {
            // Read for a snapshot given back, or before the device was lost: asked again.
            Release(read);
            Ask(key, frame, step, ReadKind.New);
            return -1;
        }

        // A page read at another step than this frame asks for is sent at the step it was read at (design §5.5.2 "送り直
        // し"), and put again in a later frame when it holds fewer points. The frame's upload is every plan's of the frame
        // (design §5.5.2 "1 tick に送る量").
        var bytes = (long)read.Count * PointBytes;
        if (!_owner.Admits(bytes))
        {
            read.Refused = frame;
            return -1;
        }

        // Room in the budget: the tiles and the pages used longest ago before this frame go first, of any kind (design
        // §5.5.2 "1 つの LRU").
        if (!_owner.MakeRoom(bytes))
        {
            read.Refused = frame;
            return -1;
        }

        slot = Array.IndexOf(_keys, null);
        if (slot < 0)
        {
            slot = _keys.Length;
            var length = Math.Max(16, slot * 2);
            Array.Resize(ref _keys, length);
            Array.Resize(ref _lastUsed, length);
            Array.Resize(ref _lastFreed, length);
            Array.Resize(ref _counts, length);
            Array.Resize(ref _steps, length);
            Array.Resize(ref _wanted, length);
        }

        MissedThisFrame--;
        Schedule(read, r, slot);
        (_keys[slot], _lastUsed[slot], _wanted[slot]) = (key, frame, step);
        _slots.Add(key, slot);
        BytesInUse += bytes;
        UsedThisFrame++;

        // A slot let go of and taken again in one frame is not released after its new buffer is made. A page read at
        // another step than this frame asks for waits to be put again.
        _ = _dropped.Remove(slot);
        WaitingThisFrame += Rebuilds(slot) ? 1 : 0;
        return slot;
    }

    /// <summary>
    /// Puts a page on the GPU again in its slot at another step (design §5.5.2 "`Points` と予算" "送り直し"): asks for a read
    /// at the step, after the reads of pages not on the GPU, or sends one read, at the step it was asked at. The slot keeps
    /// its page, drawn as it is, until the backend has sent the new one. Only a recording asks, so the list that draws the
    /// new page is recorded after it was staged.
    /// </summary>
    private void Rebuild(in Key key, int slot, int step, long frame)
    {
        var r = FindRead(key);
        if (r < 0)
        {
            Ask(key, frame, step, step > _steps[slot] ? ReadKind.Shrink : ReadKind.Grow);
            return;
        }

        var read = _reads[r];
        read.Wanted = frame;
        if (Volatile.Read(ref read.State) != Read || read.Scheduled)
        {
            return;
        }

        if (read.Failure is not null || read.Step == _steps[slot])
        {
            // A failure the index records; or a read of the step the slot holds, which sends nothing new.
            Release(read);
            return;
        }

        // A read for the slot's page that would move it the other way from the step asked for now (the step changed
        // while it was read, from fewer points to more or back) is let go of and asked for again (PR #683's review): sent,
        // it would lose points the page is asked to keep, or take room the page no longer needs.
        if (read.Lost || read.Generation != read.AskedGeneration || (read.Step > _steps[slot]) != (step > _steps[slot]))
        {
            Release(read);
            Ask(key, frame, step, step > _steps[slot] ? ReadKind.Shrink : ReadKind.Grow);
            return;
        }

        var bytes = (long)read.Count * PointBytes;
        var grows = bytes - ((long)_counts[slot] * PointBytes);
        if (!_owner.Admits(bytes) || (grows > 0 && !_owner.MakeRoom(grows)))
        {
            read.Refused = frame;
            return;
        }

        Schedule(read, r, slot);

        BytesInUse += grows;
        Rebuilt++;
    }

    // Stages a page read to send into a slot: the read stays taken until the backend has sent the page from its staging.
    private void Schedule(ReadSlot read, int r, int slot)
    {
        read.Scheduled = true;
        ScheduledThisFrame++;
        _scheduled!.Add(r);
        _uploads.Add(new PointUpload(slot, read.Destination, read.Count));
        _staged += read.Count;
        _owner.Stage((long)read.Count * PointBytes);
        (_counts[slot], _steps[slot]) = (read.Count, read.Step);
    }

    /// <summary>
    /// Starts a frame (design §5.5.2 "要らなくなった読み"): a read asked for that the last frame did not ask for again is
    /// withdrawn, and a page read that the last frame did not ask for, or that is stale or failed, is let go of unsent.
    /// </summary>
    internal void BeginFrame()
    {
        var began = TimeProvider.System.GetTimestamp();
        var last = _owner.Frame - 1 - SpikeLife;
        if (SpikeOn)
        {
            SpikeFrames.Add((_owner.Frame, began));
        }

        (MissedThisFrame, ScheduledThisFrame, UsedThisFrame, SearchesThisFrame, WaitingThisFrame) = (0, 0, 0, 0, 0);
        Array.Fill(_roomless, int.MaxValue);
        foreach (var read in Live)
        {
            var state = Volatile.Read(ref read.State);
            if (state == Asked && read.Wanted < last)
            {
                SpikeLog(4, read, (int)read.Kind, 0, 0);
                WithdrawnUnasked += Withdraw(read) ? 1 : 0;
            }
            else if (state == Free && read.Held)
            {
                // Freed by a pool's disposal, which leaves the bookkeeping to this thread (Abandon).
                Let(read);
            }
            else if (
                state == Read
                && !read.Scheduled
                && (read.Wanted < last || read.Failure is not null || read.Lost || read.Generation != read.AskedGeneration)
            )
            {
                SpikeLog(0, read, (int)read.Kind, 0, read.Failure is not null ? 2 : read.Lost || read.Generation != read.AskedGeneration ? 3 : 1);
                LetGoUnsent++;
                Release(read);
            }
        }

        // The reads let go of at the top no longer count: the next looks stop lower.
        var top = _top;
        while (top > 0 && !_reads[top - 1].Held)
        {
            top--;
        }

        Volatile.Write(ref _top, top);
        BeginTicks = TimeProvider.System.GetTimestamp() - began;
    }

    /// <summary>
    /// Lets go of every page of a snapshot the caller gives back: its copy is no longer read. A read of it asked for is
    /// withdrawn, one read is let go of unsent, and one being read is sent nowhere when it ends (design §5.5.2 "要らなくなった
    /// 読み"). Waits for no read.
    /// </summary>
    internal void Forget(SpatialSnapshot snapshot)
    {
        for (var s = 0; s < _keys.Length; s++)
        {
            if (_keys[s] is { } key && ReferenceEquals(key.Snapshot, snapshot))
            {
                Drop(s);
            }
        }

        foreach (var read in Live)
        {
            if (read.Held && ReferenceEquals(read.Key.Snapshot, snapshot))
            {
                Forget(read);
            }
        }
    }

    /// <summary>Says that the backend made the buffers of the uploads and released the dropped ones: the staging is free again.</summary>
    internal void Sent()
    {
        if (_scheduled is not null)
        {
            foreach (var r in _scheduled)
            {
                if (_reads[r].Scheduled)
                {
                    SpikeLog(3, _reads[r], (int)_reads[r].Kind, 0, 0);
                    Release(_reads[r]);
                }
            }

            _scheduled.Clear();
        }

        _uploads.Clear();
        _dropped.Clear();
        _staged = 0;
    }

    /// <summary>
    /// Forgets every page after the device was lost: they are read again from Core (invariant 10). A read asked for is
    /// withdrawn, and a read being read is sent nowhere when it ends.
    /// </summary>
    internal void Reset()
    {
        _slots.Clear();
        Array.Clear(_keys);
        (BytesInUse, UsedThisFrame) = (0, 0);
        foreach (var read in Live)
        {
            Forget(read);
        }

        Sent();
    }

    /// <summary>
    /// Waits until no read is asked for or being read, and returns whether a render that waits draws again to send more
    /// (design §5.5.2 "ヘッドレス"): reads were in flight, a page read is there that this frame did not refuse, or this frame
    /// sent pages and missed others or left others waiting to be put again at their step (design §5.5.2 "送り直し"). A frame
    /// that sent none, refused every page read, and has none in flight gets no more, as when the budget holds no more pages.
    /// </summary>
    internal bool AwaitReads()
    {
        var waited = false;
        Interlocked.Increment(ref _waiters);
        try
        {
            lock (_readGate)
            {
                while (InFlight())
                {
                    waited = true;
                    _ = Monitor.Wait(_readGate);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _waiters);
        }

        return waited || Ready() || (ScheduledThisFrame > 0 && (MissedThisFrame > 0 || WaitingThisFrame > 0));
    }

    /// <summary>
    /// Takes the readers off their pools once the cache is let go of (design §5.5.2 "ページの読み出し"): no worker reads for
    /// it again. A read asked for and not taken is withdrawn, so that a wait for the reads does not wait for it; a read in
    /// flight ends into the staging, which nothing sends. Waits for no read.
    /// </summary>
    internal void Detach()
    {
        Volatile.Write(ref _detached, true);
        foreach (var reader in _readers)
        {
            reader.Pool.Unregister(reader);
        }

        _readers.Clear();
        foreach (var read in Live)
        {
            if (Withdraw(read))
            {
                Woken();
            }
        }
    }

    /// <summary>Returns the slot of the page used longest ago before a frame, and its frame; −1 when every page was used since.</summary>
    internal int Oldest(long before, out long when)
    {
        var oldest = -1;
        when = before;
        for (var s = 0; s < _keys.Length; s++)
        {
            if (_keys[s] is not null && _lastUsed[s] < when)
            {
                (oldest, when) = (s, _lastUsed[s]);
            }
        }

        return oldest;
    }

    /// <summary>Lets go of the page in a slot for the budget (design §5.5.2 "1 つの LRU"); the backend releases its buffer.</summary>
    internal void Evict(int slot) => Drop(slot);

    /// <summary>
    /// Returns whether a slot still holds the page it held when <see cref="ResidencyCache.Releases"/> was a count (design
    /// §5.5.2 "予算", Issue #636): a page is there, and the slot was not let go of after that release. Searches nothing.
    /// </summary>
    internal bool Holds(int slot, long since) => slot >= 0 && slot < _keys.Length && _keys[slot] is not null && _lastFreed[slot] <= since;

    /// <summary>
    /// Returns whether the page in a slot waits to be put again at the step it was last asked for (design §5.5.2 "送り直
    /// し"): it holds fewer points, or more while the cache has less room than <see cref="ResidencyCache.FrameUpload"/>. A
    /// list kept from before records again while one of its pages does, since only a request puts the page again. Searches
    /// nothing.
    /// </summary>
    internal bool Rebuilds(int slot)
    {
        var (held, wanted) = (_steps[slot], _wanted[slot]);
        return held != wanted && (held > wanted || _owner.Budget - _owner.BytesInUse < ResidencyCache.FrameUpload);
    }

    /// <summary>Marks a slot that holds a page as used in this frame, so that the page is not let go of for another in it.</summary>
    internal void Keep(int slot)
    {
        var frame = _owner.Frame;
        if (_lastUsed[slot] != frame)
        {
            _lastUsed[slot] = frame;
            UsedThisFrame++;
        }
    }

    // Where a sort source begins: the sources come first in the staging, the destinations after them.
    private static int SourceOf(int source) => source * PagePoints;

    // Lets a read go of its key, its destination, its snapshot, and its pool, once no worker writes it (design §5.5.2
    // "読みの場所の状態"): room for another read, which a request that found none may search for again.
    private void Let(ReadSlot read)
    {
        _ = _readOf!.Remove(read.Key);
        if (read.Units > 0)
        {
            _destinations!.Give(read.Unit, read.Units);
        }

        (read.Held, read.Units, read.Key, read.Pool) = (false, 0, default, null);
        _firstFree = Math.Min(_firstFree, read.Index);
        Array.Fill(_roomless, int.MaxValue);
    }

    // The frame's thread lets a read go once no worker writes it: it holds neither the snapshot nor the pool.
    private void Release(ReadSlot read)
    {
        (read.Scheduled, read.Failure) = (false, null);
        Let(read);
        Volatile.Write(ref read.State, Free);
    }

    // The frame's thread withdraws a request a worker has not taken; one taken is read to the end. True when withdrawn: the
    // read is the frame's again, and holds neither the snapshot nor the pool.
    private bool Withdraw(ReadSlot read)
    {
        if (Interlocked.CompareExchange(ref read.State, Free, Asked) != Asked)
        {
            return false;
        }

        _ = Interlocked.Decrement(ref _asked);
        Let(read);
        return true;
    }

    private void Forget(ReadSlot read)
    {
        read.Generation++;
        var state = Volatile.Read(ref read.State);
        if (state == Asked)
        {
            _ = Withdraw(read);
        }
        else if (state == Read)
        {
            Release(read);
        }
        else if (state == Free && read.Held)
        {
            Let(read);
        }
    }

    // A frame's points of a page, block by block in steps through the copy's order, the last block holding the rest; at a
    // step, the first points of each block in that order, packed in the blocks' order (design §5.5.2 "ページが持つもの").
    private static void Place(ReadOnlySpan<ResidentPoint> ordered, Span<ResidentPoint> staged, int block, int step, int perHalving)
    {
        var to = 0;
        for (var start = 0; start < ordered.Length; start += block)
        {
            var length = Math.Min(block, ordered.Length - start);
            var kept = Kept(length, step, perHalving);
            var from = 0;
            for (var k = 0; k < kept; k++)
            {
                staged[to + k] = ordered[start + from];
                from = (int)((from + (long)Stride) % length);
            }

            to += kept;
        }
    }

    // The read of a page held now, from the key's index (design §5.5.2 "読みの記録"); −1 when none. A read a pool's disposal
    // freed is let go of here.
    private int FindRead(in Key key)
    {
        if (_readOf is null || !_readOf.TryGetValue(key, out var r))
        {
            return -1;
        }

        var read = _reads[r];
        if (Volatile.Read(ref read.State) == Free)
        {
            Let(read);
            return -1;
        }

        return r;
    }

    // Takes a read for a page, if its destination finds room, for a worker of the snapshot's index's pool: the request
    // goes to the next frame otherwise (design §5.5.2 "同時に読む数とステージング"). Without room (design §5.5.2 "送り直し"),
    // a read that yields is let go of, one at a time, until the room is free: a page not on the GPU takes the room of reads
    // asked for to put a page again at more points that no worker has taken (a block with nothing is a hole, and a short
    // one only a fainter picture); a page put again at fewer points, which frees the room the pages not on the GPU wait
    // for, takes that of reads of those or of the pages put again at more points that no worker has taken, then of those
    // of pages not on the GPU that were read and not staged.
    private void Ask(in Key key, long frame, int step, ReadKind kind)
    {
        var pool = key.Snapshot.Index.Pool;
        if (!Readies(pool))
        {
            return;
        }

        // The staging, the reads, and the destinations, made once (design §5.5.2 "読みの記録").
        if (_staging is null)
        {
            Make();
        }

        var points = PointsOf(key.Snapshot, key.Page);
        var count = KeptOfPage(points, key.Block, step, _owner.StepsPerHalving);
        var units = BuddyBlocks.UnitsOf(count, ReadUnit);
        if (units >= _roomless[(int)kind])
        {
            return;
        }

        var unit = Room(units, kind);
        if (unit < 0)
        {
            _roomless[(int)kind] = units;
            return;
        }

        var r = Unheld();
        if (r < 0)
        {
            // Every read is held by pages of no point, which take no room: the room goes back.
            if (units > 0)
            {
                _destinations!.Give(unit, units);
            }

            return;
        }

        var free = _reads[r];
        _readOf!.Add(key, r);
        (free.Held, free.Unit, free.Units) = (true, unit, units);
        (free.Key, free.Pool, free.Points, free.Wanted) = (key, pool, points, frame);
        (free.Step, free.Count, free.Kind) = (step, count, kind);
        (free.AskedGeneration, free.Failure, free.Lost) = (free.Generation, null, false);
        (free.AskedFrame, free.AskedTicks, free.TakenTicks, free.EndTicks) = (frame, TimeProvider.System.GetTimestamp(), 0L, 0L);

        // The fields are written before the state: a worker that sees the request sees them. The count comes first, so a
        // worker that sees the request does not pass it over for a count of none. The exchange is a full barrier before the
        // pool's flag is read, as the pool's disposal writes the flag before it abandons the reads: if the disposal began
        // meanwhile, either it sees the request, or this sees the flag and abandons the request itself.
        _ = Interlocked.Increment(ref _asked);
        _ = Interlocked.Exchange(ref free.State, Asked);
        if (pool.IsDisposed)
        {
            Abandon(pool);
            return;
        }

        pool.Wake();
    }

    // The staging, the reads with the index of their keys, the destinations, and the list of reads staged, made at the
    // first request (design §5.5.2 "読みの記録"): nothing of them is made again.
    private void Make()
    {
        var reads = new ReadSlot[Reads];
        for (var r = 0; r < reads.Length; r++)
        {
            reads[r] = new ReadSlot { Index = r };
        }

        (_readOf, _scheduled) = (new Dictionary<Key, int>(Reads), new List<int>(Reads));
        _destinations = new BuddyBlocks(ReadPages, PagePoints / ReadUnit);
        _staging = new ResidentPoint[StagingPoints];
        Volatile.Write(ref _reads, reads);
    }

    // Room for a destination of a count of units (Ask): the unit it begins at, or −1. None is taken for a page of no point.
    private int Room(int units, ReadKind kind)
    {
        if (units == 0)
        {
            return 0;
        }

        var unit = _destinations!.Take(units);

        // Reads a pool's disposal freed hold their room until this thread lets them go: first, since they cost no read.
        for (var r = 0; unit < 0 && r < _top; r++)
        {
            var read = _reads[r];
            if (read.Held && read.Units > 0 && Volatile.Read(ref read.State) == Free)
            {
                Let(read);
                unit = _destinations.Take(units);
            }
        }

        for (var r = 0; unit < 0 && kind != ReadKind.Grow && r < _top; r++)
        {
            var read = _reads[r];
            var yields = kind == ReadKind.New ? read.Kind == ReadKind.Grow : read.Kind != ReadKind.Shrink;
            if (read.Held && yields && read.Units > 0 && Volatile.Read(ref read.State) == Asked && Withdraw(read))
            {
                SpikeLog(2, read, (int)kind, (int)read.Kind, 0);
                WithdrawnForRoom++;
                unit = _destinations.Take(units);
            }
        }

        for (var r = 0; unit < 0 && kind == ReadKind.Shrink && r < _top; r++)
        {
            var read = _reads[r];
            if (read.Held && read.Kind == ReadKind.New && read.Units > 0 && !read.Scheduled && Volatile.Read(ref read.State) == Read)
            {
                SpikeLog(1, read, (int)kind, (int)read.Kind, 0);
                LetGoUnsent++;
                Release(read);
                unit = _destinations.Take(units);
            }
        }

        return unit;
    }

    // A read not held, from where the last search ended; −1 when every read is held. A read a pool's disposal freed is let
    // go of first.
    private int Unheld()
    {
        for (var r = _firstFree; r < _reads.Length; r++)
        {
            var read = _reads[r];
            if (read.Held && Volatile.Read(ref read.State) == Free)
            {
                Let(read);
            }

            if (!read.Held)
            {
                _firstFree = r + 1;
                if (r >= _top)
                {
                    Volatile.Write(ref _top, r + 1);
                }

                return r;
            }
        }

        _firstFree = _reads.Length;
        return -1;
    }

    // The pool's reader, registered the first time a page of its snapshots is asked for (design §5.5.2 "プール"): once a
    // pool, since a registration makes the pool's array of works again. False for a pool disposed, whose reader is
    // registered or not, and for a cache let go of: neither reads anything.
    private bool Readies(PlotWorkerPool pool)
    {
        if (Volatile.Read(ref _detached) || pool.IsDisposed)
        {
            return false;
        }

        foreach (var reader in _readers)
        {
            if (reader.Pool == pool)
            {
                return true;
            }
        }

        var made = new PageReader(this, pool);
        if (!pool.Register(made))
        {
            return false;
        }

        _readers.Add(made);
        return true;
    }

    // A page read that the next recording can send: one this frame did not try and refuse for the frame's upload or the budget.
    private bool Ready()
    {
        foreach (var read in Live)
        {
            if (Volatile.Read(ref read.State) == Read && !read.Scheduled && read.Refused != _owner.Frame)
            {
                return true;
            }
        }

        return false;
    }

    private bool InFlight()
    {
        foreach (var read in Live)
        {
            var state = Volatile.Read(ref read.State);
            if (state is Asked or Reading)
            {
                return true;
            }
        }

        return false;
    }

    // A worker's turn: the first read asked for of a snapshot of its pool, taken by the exchange from Asked to Reading,
    // with a sort source (design §5.5.2 "並べ替えの元"). With no read asked for, it looks at none; it takes a source only
    // once it has met a read of its pool, and with no source free, it takes no read and says so to the worker that gives
    // the next source back.
    private int Take(PlotWorkerPool pool)
    {
        if (Volatile.Read(ref _detached) || Volatile.Read(ref _asked) == 0)
        {
            return -1;
        }

        var source = -1;
        var reads = Shared;
        for (var r = 0; r < reads.Length; r++)
        {
            var read = reads[r];
            if (Volatile.Read(ref read.State) != Asked || read.Pool != pool)
            {
                continue;
            }

            if (source < 0)
            {
                source = TakeSource();
                if (source < 0)
                {
                    // The flag is written with a full barrier before the sources are read again, as a worker that gives a
                    // source back writes the sources before it reads the flag: either this finds the source, or that one
                    // sees the flag.
                    _ = Interlocked.Exchange(ref _starved, 1);
                    source = TakeSource();
                    if (source < 0)
                    {
                        return -1;
                    }
                }
            }

            if (Interlocked.CompareExchange(ref read.State, Reading, Asked) != Asked)
            {
                continue;
            }

            // The frame may have withdrawn the request and asked for another of another pool before the exchange: the
            // fields are read again now that they cannot change. Put back, the request's pool is woken, since its workers
            // may have passed the read over while this one held it.
            _ = Interlocked.Decrement(ref _asked);
            var owner = read.Pool;
            if (owner == pool)
            {
                read.Source = source;
                read.TakenTicks = TimeProvider.System.GetTimestamp();
                return r;
            }

            _ = Interlocked.Increment(ref _asked);
            Volatile.Write(ref read.State, Asked);
            owner?.Wake();
        }

        if (source >= 0)
        {
            GiveSource(source);
        }

        return -1;
    }

    // A sort source no worker reads into, taken by the exchange of its bit; −1 when all are.
    private int TakeSource()
    {
        while (true)
        {
            var taken = Volatile.Read(ref _sources);
            var source = BitOperations.TrailingZeroCount(~taken);
            if (source >= Sources)
            {
                return -1;
            }

            if (Interlocked.CompareExchange(ref _sources, taken | (1 << source), taken) == taken)
            {
                return source;
            }
        }
    }

    // Gives a sort source back. A worker that found none, of this pool or another, may have gone to sleep: the pools of the
    // reads asked for are woken.
    private void GiveSource(int source)
    {
        _ = Interlocked.And(ref _sources, ~(1 << source));
        if (Volatile.Read(ref _starved) == 0 || Interlocked.Exchange(ref _starved, 0) == 0)
        {
            return;
        }

        PlotWorkerPool? woken = null;
        foreach (var read in Shared)
        {
            if (Volatile.Read(ref read.State) == Asked && read.Pool is { } owner && owner != woken)
            {
                owner.Wake();
                woken = owner;
            }
        }
    }

    // Reads a page on a worker (design §5.5.2 "ページの読み出し"): with a reference of its own to the snapshot, which stays
    // readable until it is given back, into the read's sort source, then in steps into its destination.
    private void ReadPage(int r)
    {
        var read = Volatile.Read(ref _reads)[r];
        var snapshot = read.Key.Snapshot;
        try
        {
            if (!snapshot.TryAddReference())
            {
                // Every reference went back before the read took one: the copy is freed, and nothing asks for it.
                read.Lost = true;
            }
            else
            {
                try
                {
                    TestRead?.Invoke(snapshot, read.Key.Page);
                    var staging = _staging!;
                    var ordered = staging.AsSpan(SourceOf(read.Source), read.Points);
                    snapshot.ReadBlock((long)read.Key.Page * PagePoints, ordered);
                    Place(ordered, staging.AsSpan(read.Destination, read.Count), read.Key.Block, read.Step, _owner.StepsPerHalving);
                }
                finally
                {
                    snapshot.Release();
                }
            }
        }
        catch (Exception exception)
        {
            // The read's failure is the layer's index's (design §5.5.2 "読みの例外"): the frame lets the read go.
            read.Failure = exception;
            snapshot.Index.FailRead(exception);
        }
        finally
        {
            // On every path, a throw of the record of the failure included: a source kept would be one of ten fewer for
            // good, and a read left Reading would never end (PR #693's review).
            GiveSource(read.Source);
            Ended(read);
        }
    }

    // The pool was disposed: a read asked for of it is read by no worker, and is freed (design §5.5.2 "読みの例外", Issue
    // #603's decision of 2026-11-27). It is no read's failure: the layer does not fail, and its page is not asked for again,
    // since a disposed pool takes no request. Called by the pool's disposal, and by a request that saw the disposal begin;
    // the frame's thread lets the read go of its key and its destination when it next meets it.
    private void Abandon(PlotWorkerPool pool)
    {
        foreach (var read in Shared)
        {
            if (read.Pool == pool && Interlocked.CompareExchange(ref read.State, Free, Asked) == Asked)
            {
                _ = Interlocked.Decrement(ref _asked);
                Woken();
            }
        }
    }

    private void Ended(ReadSlot read)
    {
        read.EndTicks = TimeProvider.System.GetTimestamp();
        _ = Interlocked.Exchange(ref read.State, Read);
        Woken();
    }

    // A read left flight: a wait for the reads is woken. The state was written with a full barrier before the count of
    // waiters is read, as the waiter writes the count before it reads the states: one of the two sees the other.
    private void Woken()
    {
        if (Volatile.Read(ref _waiters) > 0)
        {
            lock (_readGate)
            {
                Monitor.PulseAll(_readGate);
            }
        }
    }

    private void Drop(int slot)
    {
        // A page staged this frame and dropped again is not sent.
        for (var u = _uploads.Count - 1; u >= 0; u--)
        {
            if (_uploads[u].Slot == slot)
            {
                _staged -= _uploads[u].Count;
                _uploads.RemoveAt(u);
            }
        }

        _ = _slots.Remove(_keys[slot]!.Value);
        _keys[slot] = null;
        _lastFreed[slot] = _owner.Release();
        if (_lastUsed[slot] == _owner.Frame)
        {
            UsedThisFrame--;
        }

        BytesInUse -= (long)_counts[slot] * PointBytes;
        _dropped.Add(slot);
    }

    /// <summary>A page to send: its slot, where its points begin in the staging, and how many they are.</summary>
    internal readonly record struct PointUpload(int Slot, int Offset, int Count);

    private readonly record struct Key(SpatialSnapshot Snapshot, int Page, int Block);

    // What a read is for (design §5.5.2 "送り直し"): a page not on the GPU, a page put again at more points, or at fewer.
    internal enum ReadKind
    {
        New,
        Grow,
        Shrink,
    }

    /// <summary>
    /// A read of a page (design §5.5.2 "読みの場所", "読みの記録"): its state, which the frame's thread and the workers move,
    /// and what the frame wrote before it asked. A worker writes only the state, the failure, whether the copy was gone, and
    /// its sort source; the frame's thread writes the rest, the generation also while a worker reads.
    /// </summary>
    private sealed class ReadSlot
    {
        public int State;
        public Key Key;
        public PlotWorkerPool? Pool;

        // The points of the page, which the worker reads whole, and those it stages: the first points of each block at the
        // read's step (design §5.5.2 "ページが持つもの").
        public int Points;
        public int Count;
        public int Step;

        // What the read is for: a page not on the GPU, or one put again at more points or at fewer (Ask).
        public ReadKind Kind;

        // The frame that last asked for the page.
        public long Wanted;

        // Spike #709: the frame and the time of the request, and the times a worker took it and ended it.
        public long AskedFrame;
        public long AskedTicks;
        public long TakenTicks;
        public long EndTicks;

        // Moved on when the page's snapshot is given back or the device is lost; the request remembers the one it was asked at.
        public int Generation;
        public int AskedGeneration;

        // The read's page is staged to send: the read stays taken until the backend has sent it.
        public bool Scheduled;

        // The frame that found the page read and had no room to send it: the frame's upload or the budget was full.
        public long Refused;
        public bool Lost;
        public Exception? Failure;

        // The read is the frame's thread's, from its request until the thread lets it go (Let): its key is in the index of
        // the reads, and its destination taken. A read a pool's disposal frees is held until the thread meets it.
        public bool Held;

        // The destination, in units from the destinations' start, and its units: 0 for a page of no point.
        public int Unit;
        public int Units;

        // The sort source the worker reads into: written by the worker that takes the read.
        public int Source;

        // The read's place among the reads.
        public int Index;

        // Where the destination's points begin in the staging, after the sort sources.
        public int Destination => (Sources * PagePoints) + (Unit * ReadUnit);
    }

    /// <summary>The pool's work of reading pages (design §8.1 "ページの読み出しの仕事"): a request a turn, before the builds' turns.</summary>
    private sealed class PageReader(PointPages pages, PlotWorkerPool pool) : PoolWork
    {
        public PlotWorkerPool Pool => pool;

        internal override void OnPoolDisposed() => pages.Abandon(pool);

        // Reads are requested work only: they are taken in the pool's turn of requested chunks (design §8.1).
        private protected override int TryTake(bool requestedOnly) => requestedOnly ? pages.Take(pool) : -1;

        private protected override void Build(int chunk) => pages.ReadPage(chunk);
    }
}
