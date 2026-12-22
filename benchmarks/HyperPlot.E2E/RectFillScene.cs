using System.Diagnostics;
using System.Globalization;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scenes of Issue #833's spike: the GPU time of one rect layer, or one bar layer, of up to 131,072 elements at
/// 1,920 × 1,080 on the hardware, with the number of elements and the area of each varied apart. A frame every 16.7 ms, or
/// back to back when one takes longer. It prints the pixels the frame shades, counted from the recorded rectangles, the
/// frames' GPU time, CPU time, and allocations, and the GPU's clock and performance state every 200 ms.
/// </summary>
internal static class RectFillScene
{
    private const int Width = 1920;
    private const int Height = 1080;

    // A scene of more pixels than this is not drawn: at the 1.13e11 pixels a second of the probe it is about 155 ms a frame
    // at P0 (1,920 MHz), and about 1.4 s at P8 (210 MHz), under Windows' 2 s limit of a GPU command.
    private const double MaxPixels = 1.75e10;

    /// <summary>Runs the scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">
    /// rect (corners seeded, each inside the panel) or bar (full height, x seeded); number or one (a color by the row's
    /// number, or one color); opaque or half (alpha 128); the elements; the area of each in percent of the panel (above 100,
    /// a rect wider than the panel on every side, clipped by it); the seconds measured (5 by default).
    /// </param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 5 || args[0] is not ("rect" or "bar") || args[1] is not ("number" or "one") || args[2] is not ("opaque" or "half"))
        {
            Console.Error.WriteLine("rect-fill <rect|bar> <number|one> <opaque|half> <count> <percent of the panel each> [seconds]");
            return 2;
        }

        var bar = args[0] == "bar";
        var numbered = args[1] == "number";
        var alpha = (byte)(args[2] == "half" ? 128 : 255);
        var count = int.Parse(args[3], CultureInfo.InvariantCulture);
        var share = double.Parse(args[4], CultureInfo.InvariantCulture) / 100;
        var seconds = args.Length > 5 ? double.Parse(args[5], CultureInfo.InvariantCulture) : 5;
        var each = Math.Min(share, 1) * Width * Height;
        if (count * each > MaxPixels)
        {
            Console.Error.WriteLine(
                string.Create(CultureInfo.InvariantCulture, $"{count * each:E2} pixels a frame are over the scene's limit of {MaxPixels:E1}.")
            );
            return 2;
        }

        using var backend = D3D11Backend.Create();
        using var engine = new PlotEngine(backend, Width, Height) { WaitsForIndexes = true };

        // The clock rises on a part of the elements first, so that no frame of the whole layer runs at the lowest clock.
        engine.SetPlot(Spec(bar, numbered, alpha, Math.Clamp((int)(1e9 / each), 1, count), share));
        for (var start = Stopwatch.GetTimestamp(); Stopwatch.GetElapsedTime(start).TotalSeconds < 1; )
        {
            engine.RenderFrame();
        }

        engine.SetPlot(Spec(bar, numbered, alpha, count, share));

        var capacity = (int)((seconds + 3) * 1000 / 16) + 1;
        var cpu = new double[capacity];
        var allocated = new long[capacity];
        var gpu = new List<double>(capacity);
        long lastTimed = -1;
        var period = TimeSpan.FromMilliseconds(16.7);
        var clocks = new List<(int Mhz, string State)>();
        var measuring = false;
        using var smi = new Process
        {
            StartInfo = new ProcessStartInfo("nvidia-smi", "--query-gpu=clocks.gr,pstate --format=csv,noheader,nounits -lms 200")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        smi.OutputDataReceived += (_, e) =>
        {
            var parts = e.Data?.Split(',', StringSplitOptions.TrimEntries);
            if (Volatile.Read(ref measuring) && parts is { Length: 2 } && int.TryParse(parts[0], CultureInfo.InvariantCulture, out var mhz))
            {
                lock (clocks)
                {
                    clocks.Add((mhz, parts[1]));
                }
            }
        };
        _ = smi.Start();
        smi.BeginOutputReadLine();

        // A wait of a few milliseconds needs the timer's finer step (.cursor/rules/bench.mdc).
        TickTimer.Begin();
        var began = Stopwatch.GetTimestamp();
        var frames = 0;
        while (frames < capacity)
        {
            var elapsed = Stopwatch.GetElapsedTime(began).TotalSeconds;
            if (elapsed >= 2 + seconds)
            {
                break;
            }

            // Drawn for 2 seconds before it is measured (.cursor/rules/bench.mdc).
            if (elapsed >= 2 && !measuring)
            {
                Volatile.Write(ref measuring, true);
                lastTimed = backend.LastFrameTime?.Frame ?? -1;
            }

            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            engine.RenderFrame();
            var time = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var made = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (measuring)
            {
                (cpu[frames], allocated[frames]) = (time, made);
                frames++;
                if (backend.LastFrameTime is { } last && last.Frame > lastTimed)
                {
                    lastTimed = last.Frame;
                    gpu.Add(last.Duration.TotalMilliseconds);
                }
            }

            var left = period - Stopwatch.GetElapsedTime(start);
            if (left > TimeSpan.Zero)
            {
                TickTimer.Sleep(left);
            }

            TickTimer.Record(start);
        }

        TickTimer.End();
        Volatile.Write(ref measuring, false);
        smi.Kill();
        smi.WaitForExit();
        var (records, pixels) = Shaded(engine.Plan!);
        var cpuKept = cpu.AsSpan(0, frames).ToArray();
        var gpuKept = gpu.ToArray();
        var p50 = Percentile(gpuKept, 0.5);
        double[] mhzs;
        string states;
        lock (clocks)
        {
            mhzs = [.. clocks.Select(c => (double)c.Mhz)];
            states = string.Join("/", clocks.GroupBy(c => c.State).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}:{g.Count()}"));
        }

        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"RESULT scene={args[0]} color={args[1]} paint={args[2]} count={count} percent={args[4]} records={records} pixels={pixels:E3} layers={pixels / ((double)Width * Height):F1} frames={frames} gpu_frames={gpuKept.Length} gpu_p50={p50:F3} gpu_p95={Percentile(gpuKept, 0.95):F3} gpu_max={(gpuKept.Length > 0 ? gpuKept.Max() : double.NaN):F3} cpu_p50={Percentile(cpuKept, 0.5):F3} cpu_p95={Percentile(cpuKept, 0.95):F3} mhz_p50={Percentile(mhzs, 0.5):F0} mhz_min={(mhzs.Length > 0 ? mhzs.Min() : double.NaN):F0} mhz_max={(mhzs.Length > 0 ? mhzs.Max() : double.NaN):F0} states={states} rate={pixels / (p50 / 1000):E3} allocated={allocated.Sum()}"
            )
        );
        _ = TickTimer.Report();
        return 0;
    }

    // The layer's rectangles recorded, and the pixels of the panel that RectPS runs for: each rectangle widened outward to
    // whole pixels as RectVS does, inside the panel. The other records (the background, and the color bar of a numeric color
    // with its 200 rows of a pixel, which no theme hides) have another clip than the panel's and are left out.
    private static (int Records, double Pixels) Shaded(PlotPlan plan)
    {
        var rects = plan.List.Rects;
        var clips = plan.List.RectClips;
        var frames = plan.Panels[0].Frames;
        var (left, top) = ((double)frames.X.Offset, (double)frames.Y.Offset);
        var (right, bottom) = (left + frames.X.Size, top + frames.Y.Size);
        var records = 0;
        double pixels = 0;
        for (var i = 0; i < rects.Length; i++)
        {
            var clip = clips[i];
            if (clip.Left != (long)left || clip.Right != (long)right || clip.Top != (long)top || clip.Bottom != (long)bottom)
            {
                continue;
            }

            var r = rects[i];
            var x = Math.Min(Math.Ceiling((double)(r.X + r.Width)), right) - Math.Max(Math.Floor((double)r.X), left);
            var y = Math.Min(Math.Ceiling((double)(r.Y + r.Height)), bottom) - Math.Max(Math.Floor((double)r.Y), top);
            pixels += Math.Max(x, 0) * Math.Max(y, 0);
            records++;
        }

        return (records, pixels);
    }

    private static PlotSpec Spec(bool bar, bool numbered, byte alpha, int count, double share)
    {
        var random = new Random(1);
        var side = bar ? share : Math.Sqrt(share);
        var x0 = new double[count];
        var y0 = new double[count];
        for (var i = 0; i < count; i++)
        {
            // Inside the panel at random; one wider than the panel lies over its middle.
            x0[i] = 100 * (side > 1 ? (1 - side) / 2 : random.NextDouble() * (1 - side));
            y0[i] = 100 * (side > 1 ? (1 - side) / 2 : random.NextDouble() * (1 - side));
        }

        if (bar)
        {
            Array.Sort(x0);
        }

        var table = DataTable
            .Create()
            .Add("x0", Column.Wrap(x0))
            .Add("y0", Column.Wrap(y0))
            .Add("x1", Column.Wrap([.. x0.Select(v => v + (100 * side))]))
            .Add("y1", Column.Wrap([.. y0.Select(v => v + (100 * side))]))
            .Add("middle", Column.Wrap([.. x0.Select(v => v + (50 * side))]))
            .Add("top", Column.Wrap([.. x0.Select(_ => 100.0)]))
            .Add("v", Column.Wrap([.. Enumerable.Range(0, count).Select(i => (double)i)]))
            .Build();
        ColumnRef? color = numbered ? table.Col<double>("v") : null;
        Color? fill = numbered ? null : new Color(31, 119, 180, alpha);
        LayerSpec layer = bar
            ? new BarLayerSpec
            {
                X = table.Col<double>("middle"),
                Y = table.Col<double>("top"),
                Width = 100 * side,
                Fill = fill,
                ColorBy = color,
            }
            : new RectLayerSpec
            {
                XMin = table.Col<double>("x0"),
                XMax = table.Col<double>("x1"),
                YMin = table.Col<double>("y0"),
                YMax = table.Col<double>("y1"),
                Fill = fill,
                ColorBy = color,
            };
        var map = new ColorMap(new Color(68, 1, 84, alpha), new Color(33, 145, 140, alpha), new Color(253, 231, 37, alpha));
        return new PlotSpec
        {
            Data = table,
            Layers = [layer],
            Theme = Theme.Light with { ShowAxes = false, ShowGrid = false, Padding = 0 },
            ScaleX = Scale.Linear().WithDomain(0, 100),
            ScaleY = Scale.Linear().WithDomain(0, 100),
            ScaleColor = numbered ? Scale.Sequential(map, Scale.Linear().WithDomain(0, Math.Max(count - 1, 1))) : null,
        };
    }

    private static double Percentile(double[] values, double share)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * share))];
    }
}
