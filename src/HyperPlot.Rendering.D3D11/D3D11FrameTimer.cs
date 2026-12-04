using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.Rendering.D3D11;

/// <summary>
/// The GPU time and the count of unfinished outermost frames (design §5.2, §5.3): a ring of <see cref="Sets"/> query sets,
/// each a disjoint query, two timestamps, and an event. A frame's set starts at the frame's first call that sends commands,
/// and is read once the GPU has finished the frame, without waiting; a frame finds the ring full and is not timed or counted
/// rather than wait. A frame that sends nothing uses no set and sends nothing when it closes.
/// </summary>
internal sealed unsafe class D3D11FrameTimer
{
    /// <summary>
    /// The number of query sets. A set is read only when its frame is done, and on the reference machine, while the GPU was
    /// the bottleneck, a set became readable 64 outermost frames after its frame began (observed, not a documented driver
    /// limit): 4 sets timed 137 of 1,440 frames of Issue #675's two-engine scene, and 128 sets left no frame untimed
    /// (2026-11-28). Since an engine skips a tick at two unfinished frames (row R3b2, Issue #677), the sets stay for frames
    /// that do not skip, a headless render called back to back among them.
    /// </summary>
    internal const int Sets = 128;

    // Spike #704 (measurement only): 0 the product's poll (event, then disjoint and timestamps); 1 the disjoint query alone
    // (no event read); 2 the count cached at frame close (Count does not poll); 3 the count cached, polled only at 2 or more.
    internal static readonly int SpikeMode = int.TryParse(Environment.GetEnvironmentVariable("HP704_MODE"), out var mode) ? mode : 0;

    /// <summary>Spike #704: one GetData call: where (0 Count, 1 End, 2 another caller), the query (0 event, 1 disjoint, 2 start, 3 end), its ticks, its result, and the sets pending.</summary>
    internal readonly record struct SpikeCall(int Where, int Query, long Ticks, int Result, int Pending);

    /// <summary>Spike #704: one Count call: its ticks and the count it returned.</summary>
    internal readonly record struct SpikeCount(long Ticks, int Count, long At);

    internal static readonly SpikeCall[] SpikeCalls = new SpikeCall[1 << 21];
    internal static readonly SpikeCount[] SpikeCounts = new SpikeCount[1 << 16];
    internal static readonly long[] SpikeEndPolls = new long[1 << 16];
    internal static int SpikeCallsN;
    internal static int SpikeCountsN;
    internal static int SpikeEndPollsN;
    internal static bool SpikeOn;
    private int _where = 2;

    private readonly D3D11Backend _backend;
    private readonly QuerySet[] _sets = new QuerySet[Sets];
    private int _oldest;
    private int _pending;
    private int _current = -1;

    // The open outermost frame's number while its set may still start: -1 when no outermost frame is open, once its set
    // started, or when the frame saw a device loss (its time and count go with the lost queries, design §5.2).
    private long _frame = -1;

    // Whether the open outermost frame has called something that sends commands, so that its close sends them.
    private bool _sent;

    internal D3D11FrameTimer(D3D11Backend backend) => _backend = backend;

    /// <summary>Gets the time of the newest frame whose time is known.</summary>
    internal GpuFrameTime? Last { get; private set; }

    /// <summary>Gets the number of closed outermost frames whose set is not read yet. Tests only: the backend reads <see cref="Count"/>.</summary>
    internal int Pending => _pending;

    /// <summary>Gets the set the next frame that sends takes, when the ring is not full. Tests only.</summary>
    internal int NextSet => (_oldest + _pending) % Sets;

    /// <summary>Gets a value indicating whether the open outermost frame's set has started. Tests only.</summary>
    internal bool Timing => _current >= 0;

    /// <summary>Gets or sets a test hook called with every time read, in the order read.</summary>
    internal Action<GpuFrameTime>? TestTimed { get; set; }

    /// <summary>Gets or sets a test hook that makes the queries of the frames it returns true for read as not ready yet.</summary>
    internal Func<long, bool>? TestHold { get; set; }

    /// <summary>Gets or sets a value indicating whether the tests make every set read as disjoint (WARP never is).</summary>
    internal bool TestDisjoint { get; set; }

    internal void Make()
    {
        var device = _backend.Device;
        for (var i = 0; i < Sets; i++)
        {
            ref var set = ref _sets[i];
            set = new QuerySet
            {
                Disjoint = MakeQuery(device, D3D11_QUERY.D3D11_QUERY_TIMESTAMP_DISJOINT),
                Start = MakeQuery(device, D3D11_QUERY.D3D11_QUERY_TIMESTAMP),
                End = MakeQuery(device, D3D11_QUERY.D3D11_QUERY_TIMESTAMP),
                Event = MakeQuery(device, D3D11_QUERY.D3D11_QUERY_EVENT),
            };

            // A set with any query missing is not used: Send looks only at Disjoint, so all four go.
            if (set.Disjoint == null || set.Start == null || set.End == null || set.Event == null)
            {
                Release(ref set);
            }
        }

        _oldest = 0;
        _pending = 0;
        _current = -1;
    }

    internal void Release()
    {
        for (var i = 0; i < Sets; i++)
        {
            Release(ref _sets[i]);
        }

        // The lost queries take the open frame's time and count with them; what it sent is gone with the context.
        _pending = 0;
        _current = -1;
        _frame = -1;
        _sent = false;
    }

    /// <summary>Notes an outermost frame that opens; its set starts at its first call that sends (<see cref="Send"/>).</summary>
    internal void Open(long frame)
    {
        _frame = frame;
        _current = -1;
        _sent = false;
    }

    /// <summary>
    /// Notes a call that sends commands in the open frame (design §5.2 "何も送らないフレーム"): the outermost frame's first
    /// starts its set, if one is free; a frame that finds every set pending is not timed or counted.
    /// </summary>
    internal void Send()
    {
        _sent = true;
        if (_frame < 0)
        {
            return;
        }

        var frame = _frame;
        _frame = -1;
        var next = NextSet;
        ref var set = ref _sets[next];
        if (_pending == Sets || set.Disjoint == null)
        {
            return;
        }

        _current = next;
        set.Frame = frame;
        var context = _backend.Context;
        context->Begin((ID3D11Asynchronous*)set.Disjoint);
        context->End((ID3D11Asynchronous*)set.Start);
    }

    /// <summary>
    /// Ends the outermost frame that closes: when it sent commands, ends its set's timing and its event, sends the commands
    /// (a headless frame has no Present to send them), and reads every set that is ready, oldest first, without waiting. A
    /// frame that sent nothing sends nothing.
    /// </summary>
    internal void End()
    {
        _frame = -1;
        if (!_sent)
        {
            return;
        }

        _sent = false;
        var context = _backend.Context;
        if (_current >= 0)
        {
            ref var set = ref _sets[_current];
            context->End((ID3D11Asynchronous*)set.End);
            context->End((ID3D11Asynchronous*)set.Disjoint);
            context->End((ID3D11Asynchronous*)set.Event);
            _pending++;
            _current = -1;
        }

        context->Flush();
        _where = 1;
        var polled = System.Diagnostics.Stopwatch.GetTimestamp();
        Poll();
        if (SpikeOn && SpikeEndPollsN < SpikeEndPolls.Length)
        {
            SpikeEndPolls[SpikeEndPollsN++] = System.Diagnostics.Stopwatch.GetTimestamp() - polled;
        }

        _where = 2;
    }

    /// <summary>
    /// Returns the closed outermost frames the GPU is not known to have finished (design §5.2 "終わっていないフレーム", §5.3
    /// "GPU の先行"), after reading every set that is ready, without waiting. Allocates nothing.
    /// </summary>
    internal int Count()
    {
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        _where = 0;
        if (SpikeMode < 2 || (SpikeMode == 3 && _pending >= 2))
        {
            Poll();
        }

        _where = 2;
        if (SpikeOn && SpikeCountsN < SpikeCounts.Length)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            SpikeCounts[SpikeCountsN++] = new SpikeCount(now - began, _pending, began);
        }

        return _pending;
    }

    private HRESULT Get(int query, ID3D11Asynchronous* asynchronous, void* data, uint size, uint flags)
    {
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = _backend.Context->GetData(asynchronous, data, size, flags);
        if (SpikeOn && SpikeCallsN < SpikeCalls.Length)
        {
            SpikeCalls[SpikeCallsN++] = new SpikeCall(_where, query, System.Diagnostics.Stopwatch.GetTimestamp() - began, result.Value, _pending);
        }

        return result;
    }

    private static ID3D11Query* MakeQuery(ID3D11Device* device, D3D11_QUERY kind)
    {
        var description = new D3D11_QUERY_DESC { Query = kind };
        ID3D11Query* query;
        var result = device->CreateQuery(&description, &query);
        return result.SUCCEEDED ? query : null;
    }

    private static void Release(ref QuerySet set)
    {
        Release(ref set.Disjoint);
        Release(ref set.Start);
        Release(ref set.End);
        Release(ref set.Event);
    }

    private static void Release(ref ID3D11Query* query)
    {
        if (query != null)
        {
            _ = query->Release();
            query = null;
        }
    }

    private void Poll()
    {
        // The pending sets follow the oldest in the order of their frames: read from the oldest, and stop at the first not
        // ready, so that the times arrive in the order of the frames. The event, the last query of a set, comes first: while
        // it is not done, neither is the frame.
        while (_pending > 0)
        {
            ref var set = ref _sets[_oldest];
            BOOL done;
            D3D11_QUERY_DATA_TIMESTAMP_DISJOINT info;
            ulong start;
            ulong end;
            var flags = (uint)D3D11_ASYNC_GETDATA_FLAG.D3D11_ASYNC_GETDATA_DONOTFLUSH;
            if (
                !(
                    TestHold?.Invoke(set.Frame) != true
                    && (SpikeMode == 1 || (Get(0, (ID3D11Asynchronous*)set.Event, &done, (uint)sizeof(BOOL), flags) == S.S_OK && done))
                    && Get(1, (ID3D11Asynchronous*)set.Disjoint, &info, (uint)sizeof(D3D11_QUERY_DATA_TIMESTAMP_DISJOINT), flags) == S.S_OK
                    && Get(2, (ID3D11Asynchronous*)set.Start, &start, sizeof(ulong), flags) == S.S_OK
                    && Get(3, (ID3D11Asynchronous*)set.End, &end, sizeof(ulong), flags) == S.S_OK
                )
            )
            {
                // Not ready yet: the newer sets wait for it, so that times arrive in the order of the frames.
                return;
            }

            _oldest = (_oldest + 1) % Sets;
            _pending--;
            if (!info.Disjoint && !TestDisjoint && info.Frequency > 0 && end >= start)
            {
                // The ticks of the GPU clock over its frequency in Hz (design §5.3).
                var seconds = (end - start) / (double)info.Frequency;
                Last = new GpuFrameTime(set.Frame, TimeSpan.FromSeconds(seconds));
                TestTimed?.Invoke(Last.Value);
            }
        }
    }

    private struct QuerySet
    {
        public ID3D11Query* Disjoint;
        public ID3D11Query* Start;
        public ID3D11Query* End;
        public ID3D11Query* Event;
        public long Frame;
    }
}
