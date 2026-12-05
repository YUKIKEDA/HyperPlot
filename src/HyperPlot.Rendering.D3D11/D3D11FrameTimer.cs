using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.Rendering.D3D11;

/// <summary>
/// The GPU time and the count of unfinished outermost frames (design §5.2, §5.3): a ring of <see cref="Sets"/> query sets,
/// each a disjoint query, two timestamps, and an event. A frame's set starts at the frame's first call that sends commands,
/// and is read once the GPU has finished the frame, without waiting; a frame finds the ring full and is not timed or counted
/// rather than wait. A frame that sends nothing uses no set and sends nothing when it closes. Every result of the device goes
/// through <see cref="D3D11Backend.Check"/>, as every other call's does: a loss that a read sees throws (design §5.2).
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

    // Spike #641: the sets read, those dropped without a time, the last dropped frame and why (1 disjoint, 2 end before start),
    // and the frames that sent nothing or found the ring full.
    internal long SpikeRead;
    internal long SpikeDropped;
    internal long SpikeDroppedFrame = -1;
    internal int SpikeDropReason;
    internal long SpikeUnsent;
    internal long SpikeFull;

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

    /// <summary>
    /// Gets or sets a test hook that makes the event of the frames it returns true for read as not done: the event is read
    /// from the device, and its answer is then set to not done.
    /// </summary>
    internal Func<long, bool>? TestHold { get; set; }

    /// <summary>Gets or sets a value indicating whether the tests make every set read as disjoint (WARP never is).</summary>
    internal bool TestDisjoint { get; set; }

    internal void Make()
    {
        // Feature level 11_0 has the four kinds, so a query that cannot be made is the device's failure: it throws, and the
        // backend releases what was made and stays lost, as for a pipeline. The ring is whole, or there is none.
        var device = _backend.Device;
        for (var i = 0; i < Sets; i++)
        {
            ref var set = ref _sets[i];
            set = default;
            set.Disjoint = MakeQuery(device, D3D11_QUERY.D3D11_QUERY_TIMESTAMP_DISJOINT);
            set.Start = MakeQuery(device, D3D11_QUERY.D3D11_QUERY_TIMESTAMP);
            set.End = MakeQuery(device, D3D11_QUERY.D3D11_QUERY_TIMESTAMP);
            set.Event = MakeQuery(device, D3D11_QUERY.D3D11_QUERY_EVENT);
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
        if (_pending == Sets)
        {
            SpikeFull++;
            return;
        }

        var next = NextSet;
        ref var set = ref _sets[next];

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
            SpikeUnsent++;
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
        Poll();
    }

    /// <summary>
    /// Returns the closed outermost frames the GPU is not known to have finished (design §5.2 "終わっていないフレーム", §5.3
    /// "GPU の先行"), after reading every set that is ready, without waiting. Allocates nothing.
    /// </summary>
    /// <exception cref="GpuDeviceLostException">A read saw the device lost.</exception>
    internal int Count()
    {
        Poll();
        return _pending;
    }

    private ID3D11Query* MakeQuery(ID3D11Device* device, D3D11_QUERY kind)
    {
        var description = new D3D11_QUERY_DESC { Query = kind };
        ID3D11Query* query;
        _backend.Check(device->CreateQuery(&description, &query), "CreateQuery");
        return query;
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
        var context = _backend.Context;

        // The pending sets follow the oldest in the order of their frames: read from the oldest, and stop at the first not
        // ready, so that the times arrive in the order of the frames. The event, the last query of a set, comes first: while
        // it is not done, neither is the frame. The event, not the disjoint query, says so: D3D11_QUERY_EVENT is documented
        // to tell whether the GPU has finished the commands, and the prototype measured this reading (design §5.3 "数え方").
        while (_pending > 0)
        {
            ref var set = ref _sets[_oldest];
            BOOL done;
            if (!Read(context, set.Event, &done, (uint)sizeof(BOOL)))
            {
                return;
            }

            if (TestHold?.Invoke(set.Frame) == true)
            {
                done = BOOL.FALSE;
            }

            D3D11_QUERY_DATA_TIMESTAMP_DISJOINT info;
            ulong start;
            ulong end;
            if (
                !done
                || !Read(context, set.Disjoint, &info, (uint)sizeof(D3D11_QUERY_DATA_TIMESTAMP_DISJOINT))
                || !Read(context, set.Start, &start, sizeof(ulong))
                || !Read(context, set.End, &end, sizeof(ulong))
            )
            {
                // Not ready yet: the newer sets wait for it, so that times arrive in the order of the frames.
                return;
            }

            _oldest = (_oldest + 1) % Sets;
            _pending--;
            SpikeRead++;
            if (info.Disjoint || end < start)
            {
                // Spike #641: a set read and dropped without a time.
                SpikeDropped++;
                SpikeDroppedFrame = set.Frame;
                SpikeDropReason = info.Disjoint ? 1 : 2;
            }

            if (!info.Disjoint && !TestDisjoint && info.Frequency > 0 && end >= start)
            {
                // The ticks of the GPU clock over its frequency in Hz (design §5.3).
                var seconds = (end - start) / (double)info.Frequency;
                Last = new GpuFrameTime(set.Frame, TimeSpan.FromSeconds(seconds));
                TestTimed?.Invoke(Last.Value);
            }
        }
    }

    /// <summary>
    /// Reads a query without waiting and returns whether its data is there: <c>S_FALSE</c> is not yet, and a failure goes
    /// through <see cref="D3D11Backend.Check"/>, which throws <see cref="GpuDeviceLostException"/> for a loss (design §5.2).
    /// </summary>
    private bool Read(ID3D11DeviceContext* context, ID3D11Query* query, void* data, uint size)
    {
        var result = context->GetData((ID3D11Asynchronous*)query, data, size, (uint)D3D11_ASYNC_GETDATA_FLAG.D3D11_ASYNC_GETDATA_DONOTFLUSH);
        _backend.Check(result, "GetData");
        return result == S.S_OK;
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
