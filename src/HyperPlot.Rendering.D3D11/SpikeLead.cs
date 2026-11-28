using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace HyperPlot.Rendering.D3D11;

/// <summary>
/// Issue #677 spike: how far the CPU runs ahead of the GPU. Each outermost frame that closes gets a value (1, 2, ...): with
/// <c>fence</c>, an <c>ID3D11Fence</c> is signalled with it and a waiter thread stamps the time it completes; with
/// <c>event</c> (no extra submission), an event query is ended for it and the frame thread stamps it when
/// <see cref="Poll"/> first sees it done. <see cref="WaitFrames"/> &gt; 0 makes an outermost BeginFrame wait until frame
/// k − N is done before frame k opens (option a).
/// </summary>
internal sealed unsafe class SpikeLead : IDisposable
{
    internal const int Capacity = 1 << 16;
    private const int Ring = 256;

    private readonly bool _useFence;
    private readonly D3D11Backend _backend;
    private readonly ID3D11Fence* _fence;
    private readonly ID3D11DeviceContext4* _context;
    private readonly ID3D11Query*[] _events = new ID3D11Query*[Ring];
    private readonly HANDLE _frameEvent;
    private readonly HANDLE _waiterEvent;
    private readonly Thread? _waiter;
    private volatile bool _stop;
    private long _eventDone;

    internal SpikeLead(D3D11Backend backend, bool useFence)
    {
        (_backend, _useFence) = (backend, useFence);
        if (useFence)
        {
            ID3D11Device5* device;
            var iid = IID.IID_ID3D11Device5;
            Check(((IUnknown*)backend.Device)->QueryInterface(&iid, (void**)&device), "ID3D11Device5");
            ID3D11Fence* fence;
            var fenceId = IID.IID_ID3D11Fence;
            var made = device->CreateFence(0, D3D11_FENCE_FLAG.D3D11_FENCE_FLAG_NONE, &fenceId, (void**)&fence);
            _ = device->Release();
            Check(made, "CreateFence");
            _fence = fence;
            ID3D11DeviceContext4* context;
            var contextId = IID.IID_ID3D11DeviceContext4;
            Check(((IUnknown*)backend.Context)->QueryInterface(&contextId, (void**)&context), "ID3D11DeviceContext4");
            _context = context;
            _frameEvent = CreateEventW(null, FALSE, FALSE, null);
            _waiterEvent = CreateEventW(null, FALSE, FALSE, null);
            _waiter = new Thread(Wait) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "s677 fence waiter" };
            _waiter.Start();
        }
        else
        {
            var description = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_EVENT };
            for (var i = 0; i < Ring; i++)
            {
                ID3D11Query* query;
                Check(backend.Device->CreateQuery(&description, &query), "CreateQuery");
                _events[i] = query;
            }
        }
    }

    /// <summary>Gets the Stopwatch time each value completed (index = value), 0 while not seen.</summary>
    internal long[] DoneAt { get; } = new long[Capacity];

    /// <summary>Gets the Stopwatch time each outermost frame closed (index = value).</summary>
    internal long[] ClosedAt { get; } = new long[Capacity];

    /// <summary>Gets the number of outermost frames closed (the last value given).</summary>
    internal long Signalled { get; private set; }

    /// <summary>Gets the newest value known done.</summary>
    internal long Completed => _useFence ? (long)_fence->GetCompletedValue() : _eventDone;

    /// <summary>Gets the number of closed frames not known done.</summary>
    internal long InFlight => Signalled - Completed;

    /// <summary>Gets or sets N of option (a): frame k opens once frame k − N is done; 0 does not wait.</summary>
    internal int WaitFrames { get; set; }

    /// <summary>Gets the number of the last outermost frame begun.</summary>
    internal long LastFrame { get; private set; } = -1;

    /// <summary>Gets the Stopwatch ticks BeginFrame waited in total.</summary>
    internal long WaitedTicks { get; private set; }

    /// <summary>Gets the number of frames that waited.</summary>
    internal long Waits { get; private set; }

    /// <summary>Gets the most ticks one BeginFrame waited.</summary>
    internal long MaxWaitTicks { get; private set; }

    /// <summary>Called by an outermost BeginFrame of the backend's frame <paramref name="frame"/>.</summary>
    internal void Begin(long frame)
    {
        LastFrame = frame;
        Poll();
        if (WaitFrames <= 0)
        {
            return;
        }

        // The frame that opens gets the value Signalled + 1; frame k − N has the value Signalled + 1 − N.
        var needed = Signalled + 1 - WaitFrames;
        if (needed <= 0 || Completed >= needed)
        {
            return;
        }

        var start = TimeProvider.System.GetTimestamp();
        if (_useFence)
        {
            Check(_fence->SetEventOnCompletion((ulong)needed, _frameEvent), "SetEventOnCompletion");
            _ = WaitForSingleObject(_frameEvent, INFINITE);
        }
        else
        {
            // The product's form: GetData on the event query until it is done (here with a yield between reads).
            while (Completed < needed)
            {
                Poll();
                if (Completed < needed)
                {
                    _ = Thread.Yield();
                }
            }
        }

        var waited = TimeProvider.System.GetTimestamp() - start;
        WaitedTicks += waited;
        MaxWaitTicks = Math.Max(MaxWaitTicks, waited);
        Waits++;
    }

    /// <summary>Called by an outermost EndFrame before the timer's flush.</summary>
    internal void Signal()
    {
        var value = ++Signalled;
        if (value < Capacity)
        {
            ClosedAt[value] = TimeProvider.System.GetTimestamp();
        }

        if (_useFence)
        {
            Check(_context->Signal(_fence, (ulong)value), "Signal");
        }
        else
        {
            _backend.Context->End((ID3D11Asynchronous*)_events[value % Ring]);
        }
    }

    /// <summary>Stamps the event queries found done, oldest first, without waiting (frame thread only).</summary>
    internal void Poll()
    {
        if (_useFence)
        {
            return;
        }

        while (_eventDone < Signalled)
        {
            var next = _eventDone + 1;
            var result = _backend.Context->GetData(
                (ID3D11Asynchronous*)_events[next % Ring],
                null,
                0,
                (uint)D3D11_ASYNC_GETDATA_FLAG.D3D11_ASYNC_GETDATA_DONOTFLUSH
            );
            if (result != S.S_OK)
            {
                return;
            }

            if (next < Capacity)
            {
                DoneAt[next] = TimeProvider.System.GetTimestamp();
            }

            _eventDone = next;
        }
    }

    public void Dispose()
    {
        if (_useFence)
        {
            _stop = true;
            _ = SetEvent(_waiterEvent);
            _waiter!.Join();
            _ = CloseHandle(_frameEvent);
            _ = CloseHandle(_waiterEvent);
            _ = _context->Release();
            _ = _fence->Release();
            return;
        }

        for (var i = 0; i < Ring; i++)
        {
            _ = _events[i]->Release();
        }
    }

    private static void Check(HRESULT result, string what)
    {
        if (result.FAILED)
        {
            throw new InvalidOperationException($"{what} failed with 0x{result.Value:X8}");
        }
    }

    // Stamps each value as it completes: wait for v, then stamp every value that completed meanwhile.
    private void Wait()
    {
        long next = 1;
        while (!_stop && next < Capacity)
        {
            _ = _fence->SetEventOnCompletion((ulong)next, _waiterEvent);
            _ = WaitForSingleObject(_waiterEvent, INFINITE);
            var now = TimeProvider.System.GetTimestamp();
            var done = (long)_fence->GetCompletedValue();
            for (; next <= done && next < Capacity; next++)
            {
                DoneAt[next] = now;
            }
        }
    }
}

/// <summary>Issue #677 spike: the time the frame thread spends in the calls that can wait for the GPU.</summary>
internal static unsafe class SpikeWaits
{
    internal static long FlushTicks;
    internal static long FlushMax;
    internal static long MapTicks;
    internal static long MapMax;
    internal static long UpdateTicks;
    internal static long UpdateMax;
    internal static long DrawTicks;
    internal static long EndTicks;
    internal static long EndMax;
    internal static long ClearTicks;
    internal static long ClearMax;

    internal static void Reset() =>
        (FlushTicks, FlushMax, MapTicks, MapMax, UpdateTicks, UpdateMax, DrawTicks, EndTicks, EndMax, ClearTicks, ClearMax) = (0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    internal static void Flush(ID3D11DeviceContext* context)
    {
        var start = TimeProvider.System.GetTimestamp();
        context->Flush();
        var spent = TimeProvider.System.GetTimestamp() - start;
        FlushTicks += spent;
        FlushMax = Math.Max(FlushMax, spent);
    }

    internal static void Clear(ID3D11DeviceContext* context, ID3D11RenderTargetView* view, float* rgba)
    {
        var start = TimeProvider.System.GetTimestamp();
        context->ClearRenderTargetView(view, rgba);
        var spent = TimeProvider.System.GetTimestamp() - start;
        ClearTicks += spent;
        ClearMax = Math.Max(ClearMax, spent);
    }

    internal static void End(long start)
    {
        var spent = TimeProvider.System.GetTimestamp() - start;
        EndTicks += spent;
        EndMax = Math.Max(EndMax, spent);
    }

    internal static HRESULT Map(ID3D11DeviceContext* context, ID3D11Resource* resource, uint sub, D3D11_MAP type, uint flags, D3D11_MAPPED_SUBRESOURCE* mapped)
    {
        var start = TimeProvider.System.GetTimestamp();
        var result = context->Map(resource, sub, type, flags, mapped);
        var spent = TimeProvider.System.GetTimestamp() - start;
        MapTicks += spent;
        MapMax = Math.Max(MapMax, spent);
        return result;
    }

    internal static void Update(ID3D11DeviceContext* context, ID3D11Resource* resource, uint sub, D3D11_BOX* box, void* source, uint row, uint depth)
    {
        var start = TimeProvider.System.GetTimestamp();
        context->UpdateSubresource(resource, sub, box, source, row, depth);
        var spent = TimeProvider.System.GetTimestamp() - start;
        UpdateTicks += spent;
        UpdateMax = Math.Max(UpdateMax, spent);
    }
}
