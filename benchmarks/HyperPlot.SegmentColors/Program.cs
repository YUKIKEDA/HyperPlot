using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using HyperPlot.SegmentColors;

// SPIKE (row R3e4, Issue #516): how elements of different colors on one polyline composite. Not product code.
//   cpu <out>                    every composite of Cpu.Names on the scenes of Scene.Small, against the reference
//                                (each element alone, in record order); a table, and a BMP of each image under <out>
//   check <out> [--hardware]     the one-pass candidate (SegmentColors.hlsl) on WARP or the hardware, against the CPU reference
//   time [--frames 1200] [--warmup 120] [--rounds 3] [--count 131072] [--period 16.7]
//                                GPU time of 1,920 × 1,080 frames of rules and errorbars: today's line aggregated a pixel
//                                column (today-agg), today's line with every element in one color (today-all), and the
//                                candidate (owner); alternated, a frame every period, clocks from nvidia-smi
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
return args.Length == 0 ? Usage() : args[0] switch
{
    "cpu" when args.Length >= 2 => RunCpu(args[1]),
    "check" when args.Length >= 2 => RunCheck(args[1], args.Contains("--hardware")),
    "time" => RunTime(args),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("cpu <out> | check <out> [--hardware] | time [--frames n] [--warmup n] [--rounds n] [--count n] [--period ms]");
    return 2;
}

static int RunCpu(string output)
{
    Directory.CreateDirectory(output);
    Console.WriteLine("| scene | elements | drawn px | " + string.Join(" | ", Cpu.Names.Skip(1).Select(n => $"{n} max / >1 / >16")) + " |");
    Console.WriteLine("| --- | --- | --- |" + string.Concat(Enumerable.Repeat(" --- |", Cpu.Names.Length - 1)));
    foreach (var scene in Scene.Small())
    {
        var reference = Cpu.Draw("reference", scene);
        Cpu.WriteBmp(Path.Combine(output, $"{scene.Name}-reference.bmp"), reference, scene.Width, scene.Height);
        var cells = new List<string>();
        var drawn = 0;
        foreach (var name in Cpu.Names.Skip(1))
        {
            var image = Cpu.Draw(name, scene);
            Cpu.WriteBmp(Path.Combine(output, $"{scene.Name}-{name}.bmp"), image, scene.Width, scene.Height);
            var (max, over1, over16, d) = Cpu.Compare(image, reference);
            drawn = d;
            cells.Add($"{max} / {over1} / {over16}");
        }

        Console.WriteLine($"| {scene.Name} | {scene.Elements.Length} | {drawn} | {string.Join(" | ", cells)} |");
    }

    return 0;
}

static int RunCheck(string output, bool hardware)
{
    Directory.CreateDirectory(output);
    var worst = 0;
    Console.WriteLine(
        $"| scene | {(hardware ? "hardware" : "WARP")} owner vs reference: max / >1 | vs half-away | vs float | vs reversed order | most elements on a pixel | most elements on a pixel >1 off | max off where ≤ 2 elements | draw calls |");
    Console.WriteLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");
    foreach (var scene in Scene.Small())
    {
        using var gpu = new Gpu(!hardware, scene.Width, scene.Height);
        gpu.Clear();
        gpu.DrawOwner(scene);
        var image = gpu.Read();
        Cpu.WriteBmp(Path.Combine(output, $"{scene.Name}-gpu-{(hardware ? "hw" : "warp")}.bmp"), image, scene.Width, scene.Height);
        var reference = Cpu.Draw("reference", scene);
        var (max, over1, _, _) = Cpu.Compare(image, reference);
        var away = Cpu.Compare(image, Cpu.Variant(scene, "away"));
        var exact = Cpu.Compare(image, Cpu.Variant(scene, "float"));
        var reversed = Cpu.Compare(image, Cpu.Variant(scene, "reversed"));
        var depth = new int[scene.Width * scene.Height];
        _ = Cpu.Variant(scene, "even", depth);
        int deepest = 0, deepestOff = 0, shallowMax = 0;
        for (var p = 0; p < depth.Length; p++)
        {
            var off = 0;
            for (var c = 0; c < 4; c++)
            {
                off = Math.Max(off, Math.Abs(image[(p * 4) + c] - reference[(p * 4) + c]));
            }

            deepest = Math.Max(deepest, depth[p]);
            if (off > 1)
            {
                deepestOff = Math.Max(deepestOff, depth[p]);
            }

            if (depth[p] <= 2)
            {
                shallowMax = Math.Max(shallowMax, off);
            }
        }

        worst = Math.Max(worst, shallowMax);
        Console.WriteLine(
            $"| {scene.Name} | {max} / {over1} | {away.Max} / {away.Over1} | {exact.Max} / {exact.Over1} | {reversed.Max} / {reversed.Over1} | {deepest} | {deepestOff} | {shallowMax} | {gpu.DrawCalls} |");
    }

    Console.WriteLine($"worst where at most 2 elements cover a pixel: {worst}");
    return worst <= 1 ? 0 : 1;
}

static int RunTime(string[] args)
{
    string Option(string name, string fallback)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
    }

    var frames = int.Parse(Option("--frames", "1200"));
    var warmup = int.Parse(Option("--warmup", "120"));
    var rounds = int.Parse(Option("--rounds", "3"));
    var count = int.Parse(Option("--count", "131072"));
    var period = double.Parse(Option("--period", "16.7"));
    using var process = Process.GetCurrentProcess();
    process.PriorityClass = ProcessPriorityClass.High;
    _ = TimeBeginPeriod(1);

    var scenes = new[] { Scene.Timed("rule", count), Scene.Timed("errorbar", count) };
    var color = new Vector4(31 / 255f, 119 / 255f, 180 / 255f, 1);
    var clocks = new List<(double At, int Mhz, string State)>();
    var clock = Stopwatch.StartNew();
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
        if (parts is { Length: 2 } && int.TryParse(parts[0], out var mhz))
        {
            lock (clocks)
            {
                clocks.Add((clock.Elapsed.TotalSeconds, mhz, parts[1]));
            }
        }
    };
    _ = smi.Start();
    smi.BeginOutputReadLine();

    using var gpu = new Gpu(false, 1920, 1080);
    Console.WriteLine("| round | scene | variant | segments or instances | draws | GPU p50 ms | p95 | max | frames | clock MHz (min–max) | pstates |");
    Console.WriteLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
    for (var round = 1; round <= rounds; round++)
    {
        foreach (var scene in scenes)
        {
            var aggregated = Aggregate(scene);
            var all = AllSegments(scene);
            var variants = round % 2 == 1 ? new[] { "today-agg", "today-all", "owner" } : new[] { "owner", "today-all", "today-agg" };
            foreach (var variant in variants)
            {
                var times = new List<(long Frame, double Ms)>();
                var next = clock.Elapsed.TotalMilliseconds;
                var startAt = 0.0;
                for (long f = 0; f < warmup + frames; f++)
                {
                    if (f == warmup)
                    {
                        startAt = clock.Elapsed.TotalSeconds;
                    }

                    var timed = gpu.Begin(f);
                    gpu.Clear();
                    switch (variant)
                    {
                        case "owner":
                            gpu.DrawOwner(scene);
                            break;
                        case "today-all":
                            gpu.DrawToday(all, scene.LineWidth, color);
                            break;
                        default:
                            gpu.DrawToday(aggregated, scene.LineWidth, color);
                            break;
                    }

                    if (timed)
                    {
                        gpu.End();
                    }
                    else
                    {
                        gpu.Flush();
                    }

                    gpu.Poll(times, wait: false);
                    next += period;
                    while (clock.Elapsed.TotalMilliseconds < next - 1.5)
                    {
                        Thread.Sleep(1);
                    }

                    while (clock.Elapsed.TotalMilliseconds < next)
                    {
                        Thread.SpinWait(100);
                    }
                }

                gpu.Poll(times, wait: true);
                var endAt = clock.Elapsed.TotalSeconds;
                var measured = times.Where(t => t.Frame >= warmup).Select(t => t.Ms).Order().ToArray();
                (double At, int Mhz, string State)[] inside;
                lock (clocks)
                {
                    inside = [.. clocks.Where(c => c.At >= startAt && c.At <= endAt)];
                }

                var states = string.Join(" ", inside.GroupBy(c => c.State).Select(g => $"{g.Key}:{g.Count()}"));
                var range = inside.Length > 0 ? $"{inside.Min(c => c.Mhz)}–{inside.Max(c => c.Mhz)}" : "none";
                var instances = variant == "owner" ? scene.Elements.Length * scene.Parts : variant == "today-all" ? all.Length : aggregated.Length;
                Console.WriteLine(
                    $"| {round} | {scene.Name} | {variant} | {instances} | {gpu.DrawCalls} | {Quantile(measured, 0.5):F3} | {Quantile(measured, 0.95):F3} | {(measured.Length > 0 ? measured[^1] : double.NaN):F3} | {measured.Length} | {range} | {states} |");
            }
        }
    }

    smi.Kill();
    return 0;
}

static double Quantile(double[] sorted, double q) => sorted.Length == 0 ? double.NaN : sorted[(int)Math.Min(sorted.Length - 1, Math.Floor(q * sorted.Length))];

// Today's records for more than 4W elements (design §5.5.3): a rule a pixel column that holds one, at the column's
// center over the panel's height; an errorbar line a pixel column from the least top to the greatest bottom, no caps.
static Segment[] Aggregate(Scene scene)
{
    var top = new float[scene.Width];
    var bottom = new float[scene.Width];
    var has = new bool[scene.Width];
    foreach (var e in scene.Elements)
    {
        var c = Math.Clamp((int)MathF.Floor(e.A.X), 0, scene.Width - 1);
        var t = MathF.Min(e.A.Y, e.B.Y);
        var b = MathF.Max(e.A.Y, e.B.Y);
        top[c] = has[c] ? MathF.Min(top[c], t) : t;
        bottom[c] = has[c] ? MathF.Max(bottom[c], b) : b;
        has[c] = true;
    }

    var list = new List<Segment>();
    for (var c = 0; c < scene.Width; c++)
    {
        if (has[c])
        {
            list.Add(new Segment { Start = new(c + 0.5f, top[c]), End = new(c + 0.5f, bottom[c]) });
        }
    }

    return [.. list];
}

// Today's records for 4W elements or fewer: every part a run of its own in one polyline (one color).
static Segment[] AllSegments(Scene scene)
{
    var list = new Segment[scene.Elements.Length * scene.Parts];
    Span<(Vector2 S, Vector2 T)> parts = stackalloc (Vector2, Vector2)[3];
    var n = 0;
    foreach (var e in scene.Elements)
    {
        var k = Scene.PartsOf(e, parts, scene.Parts);
        for (var j = 0; j < k; j++)
        {
            list[n++] = new Segment { Start = parts[j].S, End = parts[j].T };
        }
    }

    return list;
}

[DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
static extern uint TimeBeginPeriod(uint period);
