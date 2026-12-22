using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace HyperPlot.E2E;

/// <summary>
/// The scene of the GPU's lead (design §9 "GPU の先行", Issue #677's spike, row R3b2's Issue #686): one or two engines of
/// 1,920 × 1,080 on one D3D11 backend, one Points layer each (discs of 6 DIPs, opacity 0.6, seed k + 1), drawn in turn each
/// tick, a tick every 16.7 ms or more, the whole view moved by about a hundredth of the side each tick. For the view set at
/// tick f, the latency runs to the time the GPU was seen to finish the first frame of the engine that drew it: the time a
/// thread of the scene's own woke on a fence that the scene signals after each frame it draws closes (<see cref="DoneWatch"/>).
/// The host "shared" draws each engine's frame and its copy to a <see cref="D3D11SharedSurface"/> in one outermost frame and
/// takes the newest finished copy, as <c>HyperPlotView.Render</c> does. Each tick passes the engines one mark, as a host with
/// a display tick does (design §8.4 "tick の始め方"), so that they may skip it.
/// </summary>
/// <remarks>
/// The scene reads no query of the frame timer: the unfinished frames are counted only by the product's path, once a tick
/// (design §8.4), and the frames' GPU times come through the timer's test hook of every time read, when that path or a
/// frame's close reads them. Polling the timer about once a millisecond between the ticks, as the scene did before Issue
/// #704, made the driver wait 1 to 2.5 ms in the first <c>GetData</c> of the product's own reads. The backend's count of
/// outermost frames is read through an accessor of its private field.
/// </remarks>
internal static class LeadScene
{
    private const int Warmup = 120;
    private const int Capacity = 1 << 16;
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>Runs the scene; returns the exit code.</summary>
    /// <param name="args">The host ("engine" or "shared"), the measured ticks, then each engine's layer as "uniform[@count]" or "cluster:σ[@count]".</param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length is < 3 or > 4 || args[0] is not ("engine" or "shared"))
        {
            Console.Error.WriteLine("lead <engine|shared> <ticks> <layer> [<layer>]");
            return 2;
        }

        var shared = args[0] == "shared";
        var measured = int.Parse(args[1], CultureInfo.InvariantCulture);
        var kinds = args[2..].ToArray();
        var engineCount = kinds.Length;
        var columns = new List<IDisposable>();
        var plots = new PlotSpec[engineCount];
        for (var k = 0; k < engineCount; k++)
        {
            var (xs, ys) = Points(new Random(k + 1), kinds[k]);
            var (x, y) = (Column.Wrap(xs), Column.Wrap(ys));
            columns.Add(x);
            columns.Add(y);
            var table = DataTable.Create().Add("x", x).Add("y", y).Build();
            plots[k] = Plot.Create(table)
                .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Size(6).Opacity(0.6).Shape(MarkerShape.Circle).Draw(PointDraw.Points))
                .ScaleX(Scale.Linear().WithDomain(0, 100))
                .ScaleY(Scale.Linear().WithDomain(0, 100))
                .Build();
        }

        TickTimer.Begin();
        using var backend = D3D11Backend.Create();
        var pool = new PlotWorkerPool(Math.Max(1, Environment.ProcessorCount - 1));
        var engines = new List<PlotEngine>(engineCount);
        D3D11SharedSurface[]? surfaces = null;
        DoneWatch? watch = null;
        try
        {
            _ = DensityScene.Warm(backend);
            for (var k = 0; k < engineCount; k++)
            {
                engines.Add(new PlotEngine(backend, 1920, 1080, 1, pool));
                engines[k].SetPlot(plots[k]);
            }

            var total = Warmup + measured;
            var views = new PanelView2D[total];
            for (var f = 0; f < total; f++)
            {
                var t = (f % 300) / 300.0;
                var (cx, cy) = (50 + Math.Sin(t * 2 * Math.PI), 50 + Math.Cos(t * 2 * Math.PI));
                views[f] = new PanelView2D(ViewRange.FromValues(cx - 51, cx + 51), ViewRange.FromValues(cy - 51, cy + 51));
            }

            var shown = Stopwatch.StartNew();
            var (steady, marks) = (0, 0L);
            while (steady < 60)
            {
                if (shown.Elapsed > TimeSpan.FromMinutes(3))
                {
                    Console.Error.WriteLine("lead: the engines did not settle in 3 minutes");
                    return 1;
                }

                var mark = TimeSpan.FromTicks(++marks);
                foreach (var engine in engines)
                {
                    engine.RenderFrame(mark);
                }

                Thread.Sleep(Period);
                steady = engines.All(Settled) ? steady + 1 : 0;
            }

            if (shared)
            {
                surfaces = [.. engines.Select(e => new D3D11SharedSurface(backend, e.Width, e.Height))];
            }

            // Let the GPU drain, so that each build starts from an idle queue.
            Thread.Sleep(2000);
            var doneAt = new long[Capacity];
            var gpuMs = new double[Capacity];
            Array.Fill(gpuMs, double.NaN);
            backend.Timer.TestTimed = time =>
            {
                if (time.Frame < Capacity)
                {
                    gpuMs[time.Frame] = time.Duration.TotalMilliseconds;
                }
            };
            watch = new DoneWatch(backend, Frames(backend), doneAt);
            var closedAt = new long[Capacity];
            var drewFrame = new long[total, engineCount];
            var setAt = new long[total, engineCount];
            var (tickCpu, signalMs, bytes) = (new double[total], new double[total], new long[total]);
            var skippedCall = new List<double>(measured * engineCount);
            var skipped = new int[engineCount];
            var firstFrame = long.MaxValue;
            var load = MachineLoad.Now();
            var from = DateTime.Now;
            var began = Stopwatch.GetTimestamp();
            for (var f = 0; f < total; f++)
            {
                if (f == Warmup)
                {
                    firstFrame = Frames(backend);
                }

                var start = Stopwatch.GetTimestamp();
                var signalTicks = 0L;
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var tick = TimeSpan.FromTicks(++marks);
                for (var k = 0; k < engineCount; k++)
                {
                    engines[k].Views.SetView(Panel, views[f]);
                    setAt[f, k] = Stopwatch.GetTimestamp();
                    var call = Stopwatch.GetTimestamp();
                    var number = Frames(backend);
                    if (surfaces is null)
                    {
                        engines[k].RenderFrame(tick);
                    }
                    else
                    {
                        using (backend.BeginFrame())
                        {
                            engines[k].RenderFrame(tick);
                            if (!Skipped(engines[k]))
                            {
                                surfaces[k].Present(engines[k].Target);
                            }
                        }

                        _ = surfaces[k].TryTakeCompleted(out _);
                    }

                    if (Skipped(engines[k]))
                    {
                        drewFrame[f, k] = -1;
                        if (f >= Warmup)
                        {
                            skipped[k]++;
                            skippedCall.Add(Stopwatch.GetElapsedTime(call).TotalMilliseconds);
                        }

                        continue;
                    }

                    // The engine's outermost frame is the one the call opened: the host's, or the engine's own.
                    drewFrame[f, k] = number;
                    if (number < Capacity)
                    {
                        closedAt[number] = Stopwatch.GetTimestamp();
                    }

                    // The scene's own signal is timed apart, so that the tick's CPU time is the product's.
                    var signalled = Stopwatch.GetTimestamp();
                    watch.Signal(number);
                    signalTicks += Stopwatch.GetTimestamp() - signalled;
                }

                bytes[f] = GC.GetAllocatedBytesForCurrentThread() - allocated;
                tickCpu[f] = Stopwatch.GetElapsedTime(start).TotalMilliseconds - (signalTicks * 1000.0 / Stopwatch.Frequency);
                signalMs[f] = signalTicks * 1000.0 / Stopwatch.Frequency;

                // Sleep out the tick, in steps of a millisecond at most.
                while (Period - Stopwatch.GetElapsedTime(start) is var left && left > TimeSpan.Zero)
                {
                    TickTimer.Sleep(left > TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : left);
                }

                TickTimer.Record(start);
            }

            var seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
            var to = DateTime.Now;
            var (others, ownCores) = MachineLoad.CoresSince(load);
            var lastFrame = Frames(backend) - 1;

            // Wait for the GPU to finish every frame, so that the last views get their time too, then read the timer once
            // for the GPU times of the frames that no tick's read took.
            var drained = Stopwatch.StartNew();
            while (drained.Elapsed < TimeSpan.FromSeconds(10) && Enumerable.Range(0, engineCount).Any(k => Pending(k)))
            {
                Thread.Sleep(1);
            }

            watch.Dispose();
            _ = backend.FramesInFlight;
            backend.Timer.TestTimed = null;

            bool Pending(int k)
            {
                for (var f = total - 1; f >= 0; f--)
                {
                    if (drewFrame[f, k] >= 0)
                    {
                        return drewFrame[f, k] < Capacity && Volatile.Read(ref doneAt[drewFrame[f, k]]) == 0;
                    }
                }

                return false;
            }

            // The view of tick f is drawn by the engine's first frame at tick f or later.
            var (latency, ahead) = (new List<double>(), new List<double>());
            var perEngine = new List<double>[engineCount];
            var missing = 0;
            for (var k = 0; k < engineCount; k++)
            {
                perEngine[k] = [];
                for (var f = Warmup; f < total; f++)
                {
                    var g = f;
                    while (g < total && drewFrame[g, k] < 0)
                    {
                        g++;
                    }

                    if (g == total || drewFrame[g, k] >= Capacity || doneAt[drewFrame[g, k]] == 0)
                    {
                        missing++;
                        continue;
                    }

                    var v = drewFrame[g, k];
                    var done = doneAt[v];
                    var ms = Stopwatch.GetElapsedTime(setAt[f, k], done).TotalMilliseconds;
                    latency.Add(ms);
                    perEngine[k].Add(ms);

                    // The frames closed after v by the time the GPU was seen to finish v.
                    var count = 0;
                    for (var w = v + 1; w <= Math.Min(lastFrame, Capacity - 1); w++)
                    {
                        count += closedAt[w] != 0 && closedAt[w] <= done ? 1 : 0;
                    }

                    ahead.Add(count);
                }
            }

            var gpuTimes = new List<double>();
            for (var v = firstFrame; v <= Math.Min(lastFrame, Capacity - 1); v++)
            {
                if (closedAt[v] != 0 && !double.IsNaN(gpuMs[v]))
                {
                    gpuTimes.Add(gpuMs[v]);
                }
            }

            var drawn = Enumerable.Range(0, engineCount).Select(k => measured - skipped[k]).ToArray();
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"lead {args[0]} {string.Join(' ', kinds)}: ran {Clock(from)} to {Clock(to)} tick_period_ms={seconds * 1000 / total:F2} other_cores={others:F2} own_cores={ownCores:F2} settled_s={shown.Elapsed.TotalSeconds:F1}"
                )
            );
            Console.WriteLine($"latency_ms: {Stats(latency)} (views without a time: {missing})");
            for (var k = 0; k < engineCount; k++)
            {
                Console.WriteLine($"latency_engine{k}_ms: {Stats(perEngine[k])}");
            }

            Console.WriteLine($"frames_ahead_when_done: {Stats(ahead)}");
            Console.WriteLine($"gpu_frame_ms: {Stats(gpuTimes)}");
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"drawn_ticks: {string.Join('/', drawn)} skipped_ticks: {string.Join('/', skipped)} of {measured} per engine; drawn_per_s={drawn.Sum() / (seconds * measured / total):F1}"
                )
            );
            Console.WriteLine($"cpu_tick_ms: {Stats([.. tickCpu[Warmup..]])}");
            Console.WriteLine($"cpu_scene_signal_ms (not in cpu_tick_ms): {Stats([.. signalMs[Warmup..]])}");
            Console.WriteLine($"cpu_skipped_call_ms: {Stats(skippedCall)}");
            Console.WriteLine($"allocated after warm-up: {bytes.AsSpan(Warmup).ToArray().Sum()} bytes over {measured} ticks");
            _ = TickTimer.Report();
            return 0;
        }
        finally
        {
            TickTimer.End();
            watch?.Dispose();
            backend.Timer.TestTimed = null;
            foreach (var engine in engines)
            {
                engine.Dispose();
            }

            foreach (var surface in surfaces ?? [])
            {
                surface.Dispose();
            }

            pool.Dispose();
            foreach (var column in columns)
            {
                column.Dispose();
            }
        }
    }

    /// <summary>Returns whether the engine's last frame skipped the tick it was passed (<see cref="PlotEngine.LastFrameSkipped"/>).</summary>
    private static bool Skipped(PlotEngine engine) => engine.LastFrameSkipped;

    /// <summary>The backend's count of outermost frames opened: the number the next one takes.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_frames")]
    private static extern ref long FramesField(D3D11Backend backend);

    internal static long Frames(D3D11Backend backend) => FramesField(backend);

    internal static string Stats(List<double> values) =>
        values.Count == 0
            ? "none"
            : string.Create(
                CultureInfo.InvariantCulture,
                $"n={values.Count} p50={PointsScene.Percentile([.. values], 0.5):F3} p95={PointsScene.Percentile([.. values], 0.95):F3} min={values.Min():F3} max={values.Max():F3}"
            );

    private static (double[] Xs, double[] Ys) Points(Random seeded, string kind)
    {
        var at = kind.IndexOf('@', StringComparison.Ordinal);
        var count = at < 0 ? 8_000_000 : (int)double.Parse(kind.AsSpan(at + 1), CultureInfo.InvariantCulture);
        var name = at < 0 ? kind : kind[..at];
        var sigma = name.StartsWith("cluster", StringComparison.Ordinal) ? double.Parse(name.AsSpan(8), CultureInfo.InvariantCulture) : 0;
        var (xs, ys) = (new double[count], new double[count]);
        for (var i = 0; i < count; i++)
        {
            if (sigma > 0)
            {
                var r = sigma * Math.Sqrt(-2 * Math.Log(1 - seeded.NextDouble()));
                var a = 2 * Math.PI * seeded.NextDouble();
                (xs[i], ys[i]) = (50 + (r * Math.Cos(a)), 50 + (r * Math.Sin(a)));
            }
            else
            {
                (xs[i], ys[i]) = (seeded.NextDouble() * 100, seeded.NextDouble() * 100);
            }
        }

        return (xs, ys);
    }

    private static bool Settled(PlotEngine engine) =>
        !engine.IsProvisional && Parts(engine.Plan!).All(part => part.SpatialIndex is { IsComplete: true });

    private static IEnumerable<IndexedPointPlan> Parts(PlotPlan plan) =>
        plan.Panels.SelectMany(p => p.Layers[0] is SplitPlan split ? split.Parts : [p.Layers[0]]).OfType<IndexedPointPlan>();

    private static string Clock(DateTime time) =>
        string.Create(CultureInfo.InvariantCulture, $"{time.Hour:D2}:{time.Minute:D2}:{time.Second:D2}.{time.Millisecond:D3}");

    /// <summary>
    /// Notes when the GPU finishes the scene's frames without reading a query (Issue #704): after a frame closes, the scene
    /// signals a fence with the frame's number plus one on the immediate context, and a thread of its own waits on the
    /// fence's event and writes the time it woke for each frame the fence has passed.
    /// </summary>
    internal sealed unsafe class DoneWatch : IDisposable
    {
        private readonly long[] _doneAt;
        private readonly ID3D11DeviceContext4* _context;
        private readonly ID3D11Fence* _fence;
        private readonly HANDLE _event;
        private readonly Thread _thread;
        private volatile bool _stop;
        private Exception? _failure;
        private bool _disposed;

        /// <summary>Initializes a new instance of the <see cref="DoneWatch"/> class.</summary>
        /// <param name="backend">The backend whose frames are watched.</param>
        /// <param name="from">The number of the next outermost frame: the watch notes this frame and the later ones.</param>
        /// <param name="doneAt">The time each frame was seen done, by its number; frames past its end are not noted.</param>
        /// <exception cref="InvalidOperationException">The device has no fences.</exception>
        internal DoneWatch(D3D11Backend backend, long from, long[] doneAt)
        {
            _doneAt = doneAt;
            ID3D11Device5* device = null;
            ID3D11Fence* fence = null;
            ID3D11DeviceContext4* context = null;
            try
            {
                var deviceId = IID.IID_ID3D11Device5;
                Check(((IUnknown*)backend.Device)->QueryInterface(&deviceId, (void**)&device), "QueryInterface ID3D11Device5");
                var fenceId = IID.IID_ID3D11Fence;
                Check(device->CreateFence((ulong)from, D3D11_FENCE_FLAG.D3D11_FENCE_FLAG_NONE, &fenceId, (void**)&fence), "CreateFence");
                var contextId = IID.IID_ID3D11DeviceContext4;
                Check(((IUnknown*)backend.Context)->QueryInterface(&contextId, (void**)&context), "QueryInterface ID3D11DeviceContext4");
            }
            catch
            {
                Release(fence);
                Release(context);
                throw;
            }
            finally
            {
                Release(device);
            }

            _fence = fence;
            _context = context;
            _event = CreateEventW(null, BOOL.FALSE, BOOL.FALSE, null);
            _thread = new Thread(() => Watch((ulong)from))
            {
                IsBackground = true,
                Priority = ThreadPriority.Highest,
                Name = "lead: GPU done",
            };
            _thread.Start();
        }

        /// <summary>Signals the fence after the frame that just closed; call on the thread that draws.</summary>
        /// <param name="frame">The number of the outermost frame that closed.</param>
        internal void Signal(long frame)
        {
            Check(_context->Signal(_fence, (ulong)frame + 1), "Signal");

            // The frame's own close flushed its commands; whether Signal sends itself is not documented, so the scene sends
            // it at once rather than with the next frame's commands.
            _context->Flush();
        }

        /// <summary>Stops the thread and releases the fence; throws what the thread met.</summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stop = true;
            _ = SetEvent(_event);
            _thread.Join();
            _ = CloseHandle(_event);
            Release(_fence);
            Release(_context);
            if (_failure is not null)
            {
                throw new InvalidOperationException("The thread that watches the fence stopped.", _failure);
            }
        }

        private void Watch(ulong seen)
        {
            try
            {
                while (!_stop)
                {
                    // The event comes once the fence passes the value after the last seen, whichever frames came between.
                    Check(_fence->SetEventOnCompletion(seen + 1, _event), "SetEventOnCompletion");
                    _ = WaitForSingleObject(_event, INFINITE);
                    var at = Stopwatch.GetTimestamp();
                    var value = _fence->GetCompletedValue();

                    // A value v passed means that the frames before v are done; frames that signaled nothing get a time
                    // that no view reads.
                    for (var frame = seen; frame < value && frame < (ulong)_doneAt.Length; frame++)
                    {
                        Volatile.Write(ref _doneAt[frame], at);
                    }

                    seen = Math.Max(seen, value);
                }
            }
            catch (InvalidOperationException e)
            {
                _failure = e;
            }
        }

        private static void Check(HRESULT result, string call)
        {
            if (result.FAILED)
            {
                throw new InvalidOperationException($"{call} failed with 0x{result.Value:X8}.") { HResult = result.Value };
            }
        }

        private static void Release<T>(T* item)
            where T : unmanaged, IUnknown.Interface
        {
            if (item != null)
            {
                _ = item->Release();
            }
        }
    }
}
