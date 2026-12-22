using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using HyperPlot.Benchmarks.Shared;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Rendering.D3D11;

namespace HyperPlot.E2E;

/// <summary>
/// Spike #517 (row R3d2), throwaway: resident markers whose size and color come from 4 bytes a point, at 1,920 × 1,080, a
/// frame every 16.7 ms. The layer is a plain one of 12 DIP (the greatest diameter, so that the cells in view are the ones
/// SizeBy needs); the backend's spike shaders replace its look. Sets: "check" compares the forms' pixels, "forms" times the
/// forms, "area" times sizes spread in several ways and views, against the predicted time of row R3b2 by three areas.
/// </summary>
internal static class EncodedScene
{
    private const int Warmup = 45;
    private const double Least = 2;
    private const double Most = 12;
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(1000.0 / 60);
    private static readonly PanelId Panel = new(0, 0);

    public static int Run(ReadOnlySpan<string> args)
    {
        if (args.Length < 3 || args[2] is not ("check" or "forms" or "area"))
        {
            Console.Error.WriteLine("encoded <counts, comma> <uniform|cluster> <check|forms|area> [rounds] [frames] [opacity]");
            return 2;
        }

        var counts = Array.ConvertAll(args[0].Split(','), s => (int)double.Parse(s, CultureInfo.InvariantCulture));
        var rounds = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 1;
        var frames = args.Length > 4 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 120;
        var opacity = args.Length > 5 ? double.Parse(args[5], CultureInfo.InvariantCulture) : 0.6;
        TickTimer.Begin();
        try
        {
            foreach (var count in counts)
            {
                Measure(count, args[1], args[2], rounds, frames, opacity);
            }
        }
        finally
        {
            _ = TickTimer.Report();
            TickTimer.End();
        }

        return 0;
    }

    private static void Measure(int count, string distribution, string set, int rounds, int frames, double opacity)
    {
        var random = new Random(1);
        var (xs, ys) = (new double[count], new double[count]);
        for (var i = 0; i < count; i++)
        {
            if (distribution == "cluster")
            {
                var r = 10 * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble()));
                var a = 2 * Math.PI * random.NextDouble();
                (xs[i], ys[i]) = (50 + (r * Math.Cos(a)), 50 + (r * Math.Sin(a)));
            }
            else
            {
                (xs[i], ys[i]) = (random.NextDouble() * 100, random.NextDouble() * 100);
            }
        }

        using var x = Column.Wrap(xs);
        using var y = Column.Wrap(ys);
        var table = DataTable.Create().Add("x", x).Add("y", y).Build();
        var plot = Plot.Create(table)
            .Point(table.Col<double>("x"), table.Col<double>("y"), p => p.Size((float)Most).Opacity(opacity).Draw(PointDraw.Points))
            .ScaleX(Scale.Linear().WithDomain(0, 100))
            .ScaleY(Scale.Linear().WithDomain(0, 100))
            .Build();
        using var device = D3D11Backend.Create();
        var pipeline = device.ResidentMarkers;
        pipeline.KeepsPoints = true;
        using var engine = new PlotEngine(device, 1920, 1080);
        engine.SetPlot(plot);
        engine.RenderFrame();
        var part = (IndexedPointPlan)engine.Plan!.Layers[0];
        while (engine.IsProvisional || part.SpatialIndex is not { IsComplete: true })
        {
            Thread.Sleep(1);
            engine.RenderFrame();
        }

        var snapshot = part.SpatialIndex!.Acquire();
        var cells = snapshot.ResidentCells.ToArray();
        var origin = (double)snapshot.XRange.Origin;
        snapshot.Release();

        var squares = new Dictionary<int, float[]>();
        void Spread(string spread, bool layoutB)
        {
            squares.Clear();
            pipeline.EncodedSize = new Vector2((float)Least, (float)((Most - Least) / (layoutB ? 254 : 65534)));
            pipeline.EncodeAll((slot, points, looks) =>
            {
                var area = new float[points.Length];
                for (var i = 0; i < points.Length; i++)
                {
                    var p = points[i];
                    var hash = Mix(((ulong)p.X << 32) | (p.Y ^ (p.Cell * 0x9E3779B9u)));
                    var u = (hash >> 40) / (double)(1 << 24);
                    var c = cells[p.Cell];
                    var along = (origin + c.CornerX + (p.X / 4294967296.0 * c.ExtentX)) / 100;
                    var t = spread switch
                    {
                        "even" => u,
                        "skew" => u * u * u * u,
                        "rare" => u < 0.01 ? 1 : 0,
                        "slope" => Math.Clamp(along, 0, 1),
                        _ => double.NaN,
                    };
                    var d = double.IsNaN(t)
                        ? double.Parse(spread.AsSpan(1), CultureInfo.InvariantCulture)
                        : Math.Sqrt((Least * Least) + (t * ((Most * Most) - (Least * Least))));
                    var share = (d - Least) / (Most - Least);
                    area[i] = (float)(d * d);
                    var color = (uint)((hash >> 8) & 0xFF);
                    looks[i] = layoutB ? (color << 8) | ((1 + (uint)Math.Round(share * 254)) << 24) : color | ((1 + (uint)Math.Round(share * 65534)) << 16);
                }

                squares[slot] = area;
            });
        }

        if (set == "check")
        {
            Check(engine, pipeline, opacity, Spread);
            return;
        }

        Colors(pipeline, opacity, null);
        foreach (var round in Enumerable.Range(1, rounds))
        {
            var scenes = new List<(EncodedMarkers Form, string Spread, string View)>();
            if (set == "forms")
            {
                foreach (var view in (string[])["whole", "zoom"])
                {
                    scenes.AddRange(
                        [
                            (EncodedMarkers.None, "=12", view),
                            (EncodedMarkers.Size, "=12", view),
                            (EncodedMarkers.Size, "even", view),
                            (EncodedMarkers.Wide, "even", view),
                            (EncodedMarkers.Packed, "even", view),
                            (EncodedMarkers.PackedB, "even", view),
                        ]
                    );
                }
            }
            else
            {
                foreach (var spread in (string[])["=2", "=6", "=12", "even", "skew", "rare", "slope"])
                {
                    foreach (var view in (string[])["whole", "left", "right"])
                    {
                        scenes.Add((EncodedMarkers.Size, spread, view));
                    }
                }
            }

            // The even rounds in the reverse order.
            if (round % 2 == 0)
            {
                scenes.Reverse();
            }

            var last = string.Empty;
            foreach (var (form, spread, view) in scenes)
            {
                var layoutB = form == EncodedMarkers.PackedB;
                if (last != spread + layoutB)
                {
                    Spread(spread, layoutB);
                    last = spread + layoutB;
                }

                pipeline.EncodedForm = form;
                var name = $"round={round} n={count} {distribution} opacity={opacity.ToString(CultureInfo.InvariantCulture)} form={form} sizes={spread} view={view}";
                Time(device, engine, part, squares, frames, name, view);
            }
        }

        pipeline.EncodedForm = EncodedMarkers.None;
    }

    private static void Time(D3D11Backend device, PlotEngine engine, IndexedPointPlan part, Dictionary<int, float[]> squares, int frames, string name, string view)
    {
        var total = Warmup + (view == "zoom" ? Math.Max(frames, 300) : frames);
        var (cpu, gpu, of) = (new double[total], new double[total + 64], new long[total]);
        Array.Fill(gpu, double.NaN);
        var first = device.FramesBegun;
        device.Timer.TestTimed = time =>
        {
            var at = time.Frame - first;
            if (at >= 0 && at < gpu.Length)
            {
                gpu[at] = time.Duration.TotalMilliseconds;
            }
        };
        var load = MachineLoad.Now();
        var from = DateTime.Now;
        for (var f = 0; f < total + 8; f++)
        {
            var start = Stopwatch.GetTimestamp();
            engine.Views.SetView(Panel, View(view, f));
            var number = device.FramesBegun - first;
            engine.RenderFrame();
            if (f < total)
            {
                (cpu[f], of[f]) = (Stopwatch.GetElapsedTime(start).TotalMilliseconds, number);
            }

            var left = Period - Stopwatch.GetElapsedTime(start);
            if (left > TimeSpan.Zero)
            {
                TickTimer.Sleep(left);
            }

            TickTimer.Record(start);
        }

        var to = DateTime.Now;
        var (others, _) = MachineLoad.CoresSince(load);
        device.Timer.TestTimed = null;
        var (gpus, sums) = (new List<double>(), new List<double>());
        for (var f = Warmup; f < total; f++)
        {
            var ms = of[f] < gpu.Length ? gpu[of[f]] : double.NaN;
            if (!double.IsNaN(ms))
            {
                gpus.Add(ms);
                sums.Add(ms + cpu[f]);
            }
        }

        // The points of the runs of the last frame, and the mean squared diameter of them and of the whole layer.
        long drawn = 0;
        var (inRuns, all, points) = (0.0, 0.0, 0L);
        foreach (ref readonly var run in engine.Plan!.List.ResidentRuns)
        {
            drawn += run.Count;
            foreach (var square in squares[run.Slot].AsSpan(run.First, run.Count))
            {
                inRuns += square;
            }
        }

        foreach (var area in squares.Values)
        {
            points += area.Length;
            foreach (var square in area)
            {
                all += square;
            }
        }

        var choice = part.Switch;
        double Predicted(double diameter) =>
            PredictedTime.Fixed + PredictedTime.Terms(choice.LastCount, choice.LastCount, 0, 0, diameter, choice.LastLargestBin);
        var (meanAll, meanRuns) = (Math.Sqrt(all / points), Math.Sqrt(inRuns / Math.Max(1, drawn)));
        List<double> cpus = [.. cpu.Skip(Warmup)];
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{name} from={from:HH:mm:ss.fff} to={to:HH:mm:ss.fff} others={others:F1} timed={gpus.Count} gpu_p50={P(gpus, 0.5):F2} gpu_p95={P(gpus, 0.95):F2} cpu_p50={P(cpus, 0.5):F2} cpu_p95={P(cpus, 0.95):F2} sum_p95={P(sums, 0.95):F2} runs={engine.Plan!.List.ResidentRuns.Length} drawn={drawn} in_view={choice.LastCount} bin={choice.LastLargestBin:F2} rms_all={meanAll:F2} rms_runs={meanRuns:F2} pred_mean={Predicted(meanAll):F2} pred_max={Predicted(Most):F2} pred_runs={Predicted(meanRuns):F2}"
            )
        );
    }

    private static PanelView2D View(string view, int f)
    {
        // Moved by a hundred-thousandth every other frame, so that each frame draws.
        var shift = (f & 1) * 1e-5;
        var turn = f % 300 / 300.0;
        var (cx, cy, span) = view switch
        {
            "left" => (25.0, 50.0, 50.0),
            "right" => (75.0, 50.0, 50.0),
            "zoom" => (
                50 + (20 * Math.Sin(turn * 2 * Math.PI)),
                50 + (10 * Math.Cos(turn * 2 * Math.PI)),
                100 * Math.Pow(10, -Math.Sin(turn * Math.PI))
            ),
            _ => (50.0, 50.0, 102.0),
        };
        return new(
            ViewRange.FromValues(cx - (span / 2) + shift, cx + (span / 2) + shift),
            ViewRange.FromValues(cy - (span / 2), cy + (span / 2))
        );
    }

    // The pixels of one frame of each form: the product at 12 DIP against the size form at 12, and the forms over the same sizes.
    private static void Check(PlotEngine engine, D3D11ResidentMarkerPipeline pipeline, double opacity, Action<string, bool> spread)
    {
        var pixels = new Dictionary<string, byte[]>();
        void Take(string name, EncodedMarkers form)
        {
            pipeline.EncodedForm = form;
            for (var i = 0; i < 2; i++)
            {
                engine.Views.SetView(Panel, View("whole", i));
                engine.RenderFrame();
            }

            var bytes = new byte[1920 * 1080 * 4];
            engine.ReadPixels(bytes);
            pixels[name] = bytes;
        }

        spread("=12", false);
        Take("product 12", EncodedMarkers.None);
        var color = engine.Plan!.List.ResidentRuns[0].Color;
        Take("size 12", EncodedMarkers.Size);
        Compare("product 12", "size 12");

        // Every color the run's: the wide and the packed forms against the size form.
        Colors(pipeline, opacity, color);
        spread("even", false);
        Take("size even", EncodedMarkers.Size);
        Take("wide even", EncodedMarkers.Wide);
        Take("packed even", EncodedMarkers.Packed);
        Compare("size even", "wide even");
        Compare("size even", "packed even");
        Compare("product 12", "size even");

        // With the 256 colors: layout B's sizes are coarser.
        Colors(pipeline, opacity, null);
        Take("wide map", EncodedMarkers.Wide);
        Take("packed map", EncodedMarkers.Packed);
        spread("even", true);
        Take("packedB map", EncodedMarkers.PackedB);
        Compare("wide map", "packed map");
        Compare("packed map", "packedB map");

        void Compare(string a, string b)
        {
            var (different, most) = (0, 0);
            for (var i = 0; i < pixels[a].Length; i++)
            {
                var d = Math.Abs(pixels[a][i] - pixels[b][i]);
                (different, most) = (different + (d > 0 ? 1 : 0), Math.Max(most, d));
            }

            Console.WriteLine($"check {a} / {b}: {different} channels differ, by {most} at most");
        }
    }

    private static void Colors(D3D11ResidentMarkerPipeline pipeline, double opacity, Vector4? one)
    {
        var colors = new Vector4[256];
        for (var i = 0; i < 256; i++)
        {
            var c = ColorMaps.Viridis[i];
            colors[i] = one ?? RenderList.Premultiply(c with { A = (byte)Math.Round(c.A * opacity) });
        }

        pipeline.SetEncodedColors(colors);
    }

    private static ulong Mix(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private static double P(List<double> values, double share)
    {
        if (values.Count == 0)
        {
            return double.NaN;
        }

        var sorted = values.Order().ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(sorted.Length * share) - 1)];
    }
}
