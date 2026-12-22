// SPIKE (row R3g, Issue #841). Not product code.
//
// End condition, written before the first measurement: every scene below runs once, with three rounds that take the forms in
// turn (the order turned round in the second), after one unrecorded round. No scene is added after the figures are read, except the scenes named
// "check" here, which the cost model's fit does not use. The run stops at -budget seconds; scenes left are reported as not
// measured. If the figures do not settle a question, the safe side is taken: the count is the slower form's time.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using HyperPlot;
using HyperPlot.SeriesCount;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int W = 1920, H = 1080, Workers = 8;
ThreadPool.SetMinThreads(24, 24);
var full = new Window(0, 1, -0.05, 1.05);
var part = new Window(0.3712345, 0.5141, 0.3, 0.62);     // 1/7 of x, the line leaves the view up and down
switch (args[0])
{
    case "equal":
        Equal();
        break;
    case "time":
        Time(args[1], double.Parse(args[2]));
        break;
    case "png":
        Png(args[1]);
        break;
    case "norm-time":
        Compare3();
        break;
    case "beat":
        Beat();
        break;
}

void Equal()
{
    Console.WriteLine("kind,series,rows,x,shape,view,form,pixels_touched,ref_sum,form_sum,excess_pct,pixels_differ,pixels_differ_pct,max_abs,form_less_pixels");
    using var view = new View(W, H, Workers);
    foreach (var (series, rows) in new[] { (200, 10_000_000L), (10_000, 10_000_000L) })
    {
        foreach (var kind in new[] { "smooth", "noisy", "steep", "walk", "nan-gaps", "nan-dense" })
        {
            foreach (var stored in new[] { false, true })
            {
                using var scene = new Scene(new(kind, series, rows, stored));
                foreach (var step in new[] { false, true })
                {
                    foreach (var zoom in series == 200 ? new[] { false, true } : [false])
                    {
                        var v = zoom ? part : full;
                        var truth = Reference.Count(scene, v, step, W, H, Workers);
                        foreach (var form in Forms())
                        {
                            Compare($"{kind},{series},{rows},{(stored ? "stored" : "uniform")},{(step ? "step" : "line")},{(zoom ? "part" : "full")},{Name(form)}", truth, view.Run(scene, v, form, step, Workers).Count);
                        }
                    }
                }
            }
        }
    }
}

static void Compare(string name, ushort[] truth, ushort[] got)
{
    long sum = 0, other = 0, differ = 0, touched = 0, less = 0;
    var max = 0;
    for (var i = 0; i < truth.Length; i++)
    {
        sum += truth[i];
        other += got[i];
        touched += truth[i] > 0 ? 1 : 0;
        differ += truth[i] != got[i] ? 1 : 0;
        less += got[i] < truth[i] ? 1 : 0;
        max = Math.Max(max, Math.Abs(truth[i] - got[i]));
    }

    Console.WriteLine($"{name},{touched},{sum},{other},{100.0 * (other - sum) / sum:F4},{differ},{100.0 * differ / Math.Max(1, touched):F4},{max},{less}");
}

void Time(string size, double budget)
{
    var clock = Stopwatch.StartNew();
    Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
    const long E7 = 10_000_000, E8 = 100_000_000;
    (SceneKey Key, bool Step, bool Zoom)[] scenes = size == "1e7"
        ?
        [
            (new("noisy", 1000, E7, false), false, false),
            (new("noisy", 1000, E7, false), true, false),
            (new("noisy", 1000, E7, true), false, false),
            (new("noisy", 10000, E7, false), false, false),
            (new("noisy", 10000, E7, false), true, false),
            (new("noisy", 10000, E7, true), false, false),

            // check
            (new("smooth", 1000, E7, false), false, false),
            (new("steep", 1000, E7, false), false, false),
            (new("steep", 10000, E7, false), false, false),
            (new("walk", 3000, 3 * E7, false), false, false),
            (new("walk", 3000, 3 * E7, true), false, true),
            (new("nan-dense", 1000, E7, false), false, false),
        ]
        :
        [
            (new("noisy", 1000, E8, false), false, false),
            (new("noisy", 1000, E8, false), true, false),
            (new("noisy", 10000, E8, false), false, false),
            (new("noisy", 10000, E8, false), true, false),
            (new("noisy", 1000, E8, true), false, false),
            (new("noisy", 10000, E8, true), false, false),
        ];
    Console.WriteLine("kind,series,rows,x,shape,view,form,workers,round,wall_ms,m4_ms,walk_ms,reduce_ms,points,deposits,rows_touched,other_cpu_pct,available_mb");
    using var view = new View(W, H, Workers);
    Scene? scene = null;
    foreach (var (key, step, zoom) in scenes)
    {
        if (clock.Elapsed.TotalSeconds > budget)
        {
            Console.WriteLine($"# not measured (budget): {key} step={step}");
            continue;
        }

        if (scene?.Key != key)
        {
            scene?.Dispose();
            scene = new Scene(key);
        }

        var v = zoom ? new Window(0.41, 0.51, -0.05, 1.05) : full;
        var idle = Machine.Load();
        Thread.Sleep(500);
        Console.WriteLine($"# load before {key} step={step}: {idle.OtherPercent():F0} % of 16 logical processors, {Machine.AvailableMb()} MB available");
        (Form Form, int Workers)[] runs = [.. from n in new[] { 1, Workers } from f in Forms() select (f, n)];
        for (var round = 0; round <= 3; round++)
        {
            foreach (var (form, n) in round == 2 ? runs.Reverse() : runs)
            {
                var load = Machine.Load();
                Result r;
                if (n == 1)
                {
                    // One thread is held to a performance core (bench.mdc); eight are placed by the OS.
                    var old = Machine.Pin(1 << 2);
                    r = view.Run(scene, v, form, step, n);
                    Machine.Pin(old);
                }
                else
                {
                    r = view.Run(scene, v, form, step, n);
                }

                var other = load.OtherPercent();
                if (round > 0)
                {
                    Console.WriteLine($"{key.Kind},{key.Series},{key.Rows},{(key.Stored ? "stored" : "uniform")},{(step ? "step" : "line")},{(zoom ? "tenth" : "full")},{Name(form)},{n},{round},{r.Wall:F2},{r.M4:F2},{r.Walk:F2},{r.Reduce:F2},{r.Points},{r.Deposits},{r.RowsTouched},{other:F0},{Machine.AvailableMb()}");
                }
            }
        }
    }

    var after = Machine.Load();
    Thread.Sleep(500);
    Console.WriteLine($"# load after: {after.OtherPercent():F0} %");
    scene?.Dispose();
    Console.WriteLine($"# seconds {clock.Elapsed.TotalSeconds:F0}");
}

// The stripes that the rows' x positions make against the pixel columns. For each pixel column: the sum, the largest value,
// and the median of the values above 0; each over its mean in a window of 121 columns, over the inner columns: the 1st and
// 99th percentile, less 1.
void Beat()
{
    Console.WriteLine("kind,series,rows_per_series,x,measure,total_p1,total_p99,largest_p1,largest_p99,median_p1,median_p99");
    using var view = new View(W, H, Workers);
    var keys = new List<SceneKey> { new("mixed", 10_000, 20_000_000, false) };
    foreach (var kind in new[] { "noisy-band", "smooth-band" })
    {
        foreach (var n in new[] { 500, 1000, 2000, 4000, 7600, 10_000, 100_000 })
        {
            keys.Add(new(kind, 1000, 1000L * n, false));
            keys.Add(new(kind, 1000, 1000L * n, true));
        }
    }

    foreach (var key in keys)
    {
        using var scene = new Scene(key);
        var three = Three(view, scene, true);
        foreach (var (name, grid) in new[] { ("count", three[0]), ("normalized", three[1]), ("additive", three[2]) })
        {
            var stats = new[] { new double[W], new double[W], new double[W] };
            var some = new List<double>();
            for (var c = 0; c < W; c++)
            {
                some.Clear();
                for (var y = 0; y < H; y++)
                {
                    var value = grid[(y * W) + c];
                    if (value > 0)
                    {
                        some.Add(value);
                    }
                }

                some.Sort();
                (stats[0][c], stats[1][c], stats[2][c]) = (some.Sum(), some[^1], some[some.Count / 2]);
            }

            var text = "";
            foreach (var stat in stats)
            {
                var ratios = new List<double>();
                for (var c = 60; c < W - 60; c++)
                {
                    ratios.Add((stat[c] / stat.AsSpan(c - 60, 121).ToArray().Average()) - 1);
                }

                ratios.Sort();
                text += $",{100 * ratios[ratios.Count / 100]:F1},{100 * ratios[ratios.Count * 99 / 100]:F1}";
            }

            Console.WriteLine($"{key.Kind},{key.Series},{scene.N},{(key.Stored ? "own" : "shared")},{name}{text}");
        }
    }
}

// Count, normalized, additive; checks that the first two touch the same pixels and, when every series crosses every column
// inside the view, that a normalized column totals the number of series but for the rounding.
double[][] Three(View view, Scene scene, bool whole)
{
    var count = Array.ConvertAll(view.Run(scene, full, new(Source.M4, Sink.Diff), false, Workers).Count, x => (double)x);
    view.Run(scene, full, new(Source.M4, Sink.Norm), false, Workers);
    var norm = Array.ConvertAll(view.Norm, x => x / (double)Walker.One);
    var sums = new double[W];
    for (var i = 0; i < norm.Length; i++)
    {
        sums[i % W] += norm[i];
        if (norm[i] > 0 != count[i] > 0)
        {
            throw new InvalidOperationException("The measures touch different pixels.");
        }
    }

    if (whole)
    {
        Console.WriteLine($"# {scene.Key.Kind} {scene.Key.Series} x {scene.N}: normalized column totals over the series: {sums.Min() / scene.Key.Series:F6} to {sums.Max() / scene.Key.Series:F6}");
    }

    return [count, norm, Picture.Additive(scene, full, W, H, Workers)];
}

void Png(string dir)
{
    using var view = new View(W, H, Workers);
    foreach (var key in new SceneKey[] { new("mixed", 10_000, 20_000_000, false), new("walk", 1_000, 10_000_000, false), new("cross", 2_000, 20_000_000, false) })
    {
        using var scene = new Scene(key);
        var three = Three(view, scene, false);

        // Pixel columns 320 to 1,600 of the 1,920, one to one: the stripes stay those of a 1,920 px view.
        var tops = Picture.Panels(Path.Combine(dir, $"three-{key.Kind}-{key.Series}-count-normalized-additive.png"), three, W, H, 320, 1600);
        var names = new[] { "1-count", "2-normalized", "3-additive" };
        for (var i = 0; i < 3; i++)
        {
            Picture.Panels(Path.Combine(dir, $"panel-{key.Kind}-{key.Series}-{names[i]}.png"), [three[i]], W, H, 320, 1600);
            Console.WriteLine($"{key.Kind} {names[i]}: top of the color map {tops[i]:F1}, largest {three[i].Max():F1}");
        }
    }
}

// Count against normalized, 8 workers, three alternating rounds after one unrecorded; the end of the measuring.
void Compare3()
{
    Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
    Console.WriteLine("series,rows,form,round,wall_ms,m4_ms,walk_ms,grids_ms");
    using var view = new View(W, H, Workers);
    foreach (var series in new[] { 1000, 10_000 })
    {
        using var scene = new Scene(new("noisy", series, 10_000_000, false));
        var load = Machine.Load();
        Thread.Sleep(500);
        Console.WriteLine($"# load before {series}: {load.OtherPercent():F0} %");
        Form[] forms = [new(Source.M4, Sink.Diff), new(Source.M4, Sink.Norm), new(Source.Scan, Sink.Diff), new(Source.Scan, Sink.Norm)];
        for (var round = 0; round <= 3; round++)
        {
            foreach (var form in round == 2 ? forms.Reverse() : forms)
            {
                var r = view.Run(scene, full, form, false, Workers);
                if (round > 0)
                {
                    Console.WriteLine($"{series},10000000,{Name(form)},{round},{r.Wall:F1},{r.M4:F1},{r.Walk:F1},{r.Reduce:F1}");
                }
            }
        }
    }
}

static Form[] Forms() => [new(Source.M4, Sink.Diff), new(Source.M4, Sink.Touch), new(Source.Scan, Sink.Diff)];

static string Name(Form f) => $"{f.From}+{f.Sink}".ToLowerInvariant();

internal static unsafe partial class Machine
{
    public static nuint Pin(nuint mask) => SetThreadAffinityMask(GetCurrentThread(), mask);

    public static State Load() => new();

    public static long AvailableMb()
    {
        var s = default(MemoryStatus);
        s.Length = (uint)sizeof(MemoryStatus);
        GlobalMemoryStatusEx(&s);
        return (long)(s.AvailPhys >> 20);
    }

    [LibraryImport("kernel32")]
    private static partial nint GetCurrentThread();

    [LibraryImport("kernel32")]
    private static partial nuint SetThreadAffinityMask(nint thread, nuint mask);

    [LibraryImport("kernel32")]
    private static partial int GetSystemTimes(long* idle, long* kernel, long* user);

    [LibraryImport("kernel32")]
    private static partial int GlobalMemoryStatusEx(MemoryStatus* status);

    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended;
    }

    /// <summary>The share of all 16 logical processors that other processes use from here on.</summary>
    public readonly struct State
    {
        private readonly long _busy, _all;
        private readonly double _own;

        public State() => (_busy, _all, _own) = Read();

        public double OtherPercent()
        {
            var (busy, all, own) = Read();
            return all == _all ? 0 : Math.Max(0, 100 * (busy - _busy - (own - _own)) / (all - _all));
        }

        private static (long Busy, long All, double Own) Read()
        {
            long idle, kernel, user;
            GetSystemTimes(&idle, &kernel, &user);
            return (kernel + user - idle, kernel + user, Process.GetCurrentProcess().TotalProcessorTime.Ticks);
        }
    }
}
