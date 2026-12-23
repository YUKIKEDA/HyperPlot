using System.Diagnostics;
using System.Globalization;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// The scenes of large elements (design §9 "塗る画素（行 R3e5）", Issue #829): the GPU time of one layer of rects, bars, or
/// error bars of up to 131,072 elements at 1,920 × 1,080 on the hardware, with the number of elements and the size of each
/// varied apart. A frame every 16.7 ms with a mark of its own, or back to back when one takes longer. It prints the pixels
/// that the rectangles shade, the frames' GPU time, CPU time, and allocations, and the GPU's clock and performance state
/// every 200 ms; or, for "step", the frames after the layer took the place of a small one on a GPU at its lowest clock.
/// </summary>
internal static class RectFillScene
{
    private const int Width = 1920;
    private const int Height = 1080;

    // A scene of more pixels than this is not drawn: at the 1.13e11 pixels a second of the probe it is about 155 ms a frame
    // at P0 (1,920 MHz), and about 1.4 s at P8 (210 MHz), under Windows' 2 s limit of a GPU command.
    private const double MaxPixels = 1.75e10;

    // The host's mark of the last display tick.
    private static long _mark;

    /// <summary>Runs the scene and prints its figures; returns the exit code.</summary>
    /// <param name="args">
    /// rect (squares, corners seeded, each inside the panel), bar (full height, x seeded), row (rects of the full width, y
    /// seeded), or errorbar (vertical, x and the low end seeded); number or one (a color by the row's number, or one color);
    /// opaque or half (alpha 128); the elements; the size of each in percent of the panel: of its area, of its width for a
    /// bar, and of its height for a row and an error bar (above 100, a rect wider than the panel on every side, clipped by
    /// it); the seconds measured (5 by default) and "pan" to move the view at every frame, or "step" for the frames after a
    /// small layer.
    /// </param>
    public static int Run(ReadOnlySpan<string> args)
    {
        if (
            args.Length < 5
            || args[0] is not ("rect" or "bar" or "row" or "errorbar")
            || args[1] is not ("number" or "one")
            || args[2] is not ("opaque" or "half")
        )
        {
            Console.Error.WriteLine(
                "rect-fill <rect|bar|row|errorbar> <number|one> <opaque|half> <count> <percent of the panel each> [seconds|step] [pan]"
            );
            return 2;
        }

        var geom = args[0];
        var numbered = args[1] == "number";
        var alpha = (byte)(args[2] == "half" ? 128 : 255);
        var count = int.Parse(args[3], CultureInfo.InvariantCulture);
        var share = double.Parse(args[4], CultureInfo.InvariantCulture) / 100;
        if (args.Length > 5 && args[5] == "step")
        {
            return Step(geom, numbered, alpha, count, share);
        }

        var pans = args.Length > 6 && args[6] == "pan";
        var seconds = args.Length > 5 ? double.Parse(args[5], CultureInfo.InvariantCulture) : 5;
        var each = Math.Min(share, 1) * Width * Height;
        if (geom != "errorbar" && count * each > MaxPixels)
        {
            Console.Error.WriteLine(
                string.Create(CultureInfo.InvariantCulture, $"{count * each:E2} pixels a frame are over the scene's limit of {MaxPixels:E1}.")
            );
            return 2;
        }

        using var backend = D3D11Backend.Create();
        using var engine = new PlotEngine(backend, Width, Height) { WaitsForIndexes = !pans };

        // The clock rises on a part of the elements first, so that no frame of the whole layer runs at the lowest clock.
        engine.SetPlot(Spec(geom, numbered, alpha, Math.Clamp((int)(1e9 / each), 1, count), share));
        for (var start = Stopwatch.GetTimestamp(); Stopwatch.GetElapsedTime(start).TotalSeconds < 1; )
        {
            engine.RenderFrame(TimeSpan.FromTicks(++_mark));
        }

        engine.SetPlot(Spec(geom, numbered, alpha, count, share));

        var capacity = (int)((seconds + 3) * 1000 / 16) + 1;
        var cpu = new double[capacity];
        var allocated = new long[capacity];
        var gpu = new List<double>(capacity);
        long lastTimed = -1;
        var period = TimeSpan.FromMilliseconds(16.7);
        var clocks = new List<(int Mhz, string State)>();
        var measuring = false;
        PanelView2D[] views =
        [
            new(ViewRange.FromValues(0.0, 100.0), ViewRange.FromValues(0.0, 100.0)),
            new(ViewRange.FromValues(0.05, 100.05), ViewRange.FromValues(0.0, 100.0)),
        ];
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
        var load = MachineLoad.Now();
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

            if (pans)
            {
                // A pixel to and fro: every frame records the layer again.
                engine.Views.SetView(new PanelId(0, 0), views[frames & 1]);
            }

            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            engine.RenderFrame(TimeSpan.FromTicks(++_mark));
            var time = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var made = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (measuring && !engine.LastFrameSkipped)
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
        var (others, _) = MachineLoad.CoresSince(load);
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
                $"RESULT scene={args[0]} color={args[1]} paint={args[2]} count={count} percent={args[4]} records={records} images={engine.Plan!.List.Images.Length} pixels={pixels:E3} layers={pixels / ((double)Width * Height):F1} frames={frames} gpu_frames={gpuKept.Length} gpu_p50={p50:F3} gpu_p95={Percentile(gpuKept, 0.95):F3} gpu_max={(gpuKept.Length > 0 ? gpuKept.Max() : double.NaN):F3} cpu_p50={Percentile(cpuKept, 0.5):F3} cpu_p95={Percentile(cpuKept, 0.95):F3} mhz_p50={Percentile(mhzs, 0.5):F0} mhz_min={(mhzs.Length > 0 ? mhzs.Min() : double.NaN):F0} mhz_max={(mhzs.Length > 0 ? mhzs.Max() : double.NaN):F0} states={states} rate={pixels / (p50 / 1000):E3} allocated={allocated.Sum()} other_cores={others:F1}"
            )
        );
        _ = TickTimer.Report();
        return 0;
    }

    // Draws a small layer for 4 seconds, in which the GPU falls to its lowest clock, and then the scene's layer: what each of
    // its frames drew and took. The engine waits for nothing, as an application's.
    private static int Step(string geom, bool numbered, byte alpha, int count, double share)
    {
        const int Frames = 240;
        using var backend = D3D11Backend.Create();
        using var engine = new PlotEngine(backend, Width, Height);
        var gpu = new Dictionary<long, double>();
        backend.Timer.TestTimed = time => gpu[time.Frame] = time.Duration.TotalMilliseconds;
        var rows = new List<(long Frame, bool Skipped, int Images, double Cpu)>(Frames);
        TickTimer.Begin();
        try
        {
            engine.SetPlot(Spec(geom, numbered, alpha, 8, 0.0001));
            for (var f = 0; f < 240; f++)
            {
                _ = Draw();
            }

            engine.SetPlot(Spec(geom, numbered, alpha, count, share));
            for (var f = 0; f < Frames; f++)
            {
                rows.Add(Draw());
            }

            for (var f = 0; f < 8; f++)
            {
                _ = Draw();
            }
        }
        finally
        {
            TickTimer.End();
            backend.Timer.TestTimed = null;
        }

        var drawn = rows.Where(r => !r.Skipped).ToArray();
        var times = drawn.Select(r => gpu.GetValueOrDefault(r.Frame, double.NaN)).Where(double.IsFinite).ToArray();
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"STEP scene={geom} count={count} percent={share * 100} frames={drawn.Length} skipped={rows.Count - drawn.Length} gpu_p50={Percentile(times, 0.5):F2} gpu_p95={Percentile(times, 0.95):F2} gpu_max={times.Max():F2} first=[{string.Join(' ', drawn.Take(24).Select(r => string.Create(CultureInfo.InvariantCulture, $"{(r.Images > 0 ? "d" : "e")}{gpu.GetValueOrDefault(r.Frame, double.NaN):F1}")))}] density={drawn.Count(r => r.Images > 0)} changes={drawn.Zip(drawn.Skip(1)).Count(p => p.First.Images > 0 != p.Second.Images > 0)}"
            )
        );
        return 0;

        (long, bool, int, double) Draw()
        {
            var number = backend.FramesBegun;
            var start = Stopwatch.GetTimestamp();
            engine.RenderFrame(TimeSpan.FromTicks(++_mark));
            var cpu = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var left = TimeSpan.FromMilliseconds(16.7) - Stopwatch.GetElapsedTime(start);
            if (left > TimeSpan.Zero)
            {
                TickTimer.Sleep(left);
            }

            return (number, engine.LastFrameSkipped, engine.Plan!.List.Images.Length, cpu);
        }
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

    private static PlotSpec Spec(string geom, bool numbered, byte alpha, int count, double share)
    {
        var random = new Random(1);
        var (sideX, sideY) = geom switch
        {
            "bar" => (share, 1),
            "row" => (1, share),
            "errorbar" => (0, share),
            _ => (Math.Sqrt(share), Math.Sqrt(share)),
        };
        var x0 = new double[count];
        var y0 = new double[count];
        for (var i = 0; i < count; i++)
        {
            // Inside the panel at random; one wider than the panel lies over its middle.
            x0[i] = 100 * (sideX > 1 ? (1 - sideX) / 2 : random.NextDouble() * (1 - sideX));
            y0[i] = 100 * (sideY > 1 ? (1 - sideY) / 2 : random.NextDouble() * (1 - sideY));
        }

        if (geom is "bar" or "errorbar")
        {
            Array.Sort(x0);
        }

        var table = DataTable
            .Create()
            .Add("x0", Column.Wrap(x0))
            .Add("y0", Column.Wrap(y0))
            .Add("x1", Column.Wrap([.. x0.Select(v => v + (100 * sideX))]))
            .Add("y1", Column.Wrap([.. y0.Select(v => v + (100 * sideY))]))
            .Add("middle", Column.Wrap([.. x0.Select(v => v + (50 * sideX))]))
            .Add("top", Column.Wrap([.. x0.Select(_ => 100.0)]))
            .Add("v", Column.Wrap([.. Enumerable.Range(0, count).Select(i => (double)i)]))
            .Build();
        ColumnRef? color = numbered ? table.Col<double>("v") : null;
        Color? fill = numbered ? null : new Color(31, 119, 180, alpha);
        LayerSpec layer = geom switch
        {
            "bar" => new BarLayerSpec
            {
                X = table.Col<double>("middle"),
                Y = table.Col<double>("top"),
                Width = 100 * sideX,
                Fill = fill,
                ColorBy = color,
            },
            "errorbar" => new ErrorBarLayerSpec
            {
                X = table.Col<double>("x0"),
                YMin = table.Col<double>("y0"),
                YMax = table.Col<double>("y1"),
                ColorBy = color,
            },
            _ => new RectLayerSpec
            {
                XMin = table.Col<double>("x0"),
                XMax = table.Col<double>("x1"),
                YMin = table.Col<double>("y0"),
                YMax = table.Col<double>("y1"),
                Fill = fill,
                ColorBy = color,
            },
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
