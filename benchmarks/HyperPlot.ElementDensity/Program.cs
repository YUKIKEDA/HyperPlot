// SPIKE (row R3e3, Issue #515): the density of segments and rects. Not product code.
// Usage: HyperPlot.ElementDensity <measure|color|count|build> <out.md> [n] [rounds] [scenes,comma,separated]
using System.Diagnostics;
using System.Text;
using HyperPlot.ElementDensity;

var mode = args[0];
var outPath = args[1];
var n = args.Length > 2 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 10_000_000;
var rounds = args.Length > 3 ? int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : 3;
var scenes = args.Length > 4 ? args[4].Split(',') : ["rect-uniform", "rect-cluster", "rect-heatmap", "bar", "segment", "rule-v"];
if (Environment.GetEnvironmentVariable("SPIKE_VARIANTS") is { Length: > 0 } vs)
{
    CountRun.VariantNames = vs.Split(',');
}

var o = new StringBuilder();
o.AppendLine($"<!-- {mode} n={n} rounds={rounds} variants={string.Join(',', CountRun.VariantNames)} scenes={string.Join(',', scenes)} {DateTime.Now:yyyy-MM-dd HH:mm:ss} {Environment.ProcessorCount} cpus, AOT={!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported} -->");
var sw = Stopwatch.StartNew();
switch (mode)
{
    case "measure":
        MeasureRun.Run(o);
        break;
    case "color":
        ColorRun.Run(o);
        break;
    case "count":
        CountRun.Run(o, n, scenes, rounds);
        break;
    case "view":
        ViewRun.Time(o, n, scenes, rounds);
        break;
    case "coarse":
        ViewRun.Coarse(o, n, scenes, Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        break;
    case "build":
        BuildRun.Run(o, n, scenes, rounds);
        o.Append(BuildRun.MemoryReport);
        break;
    default:
        throw new ArgumentException(mode);
}

o.AppendLine($"<!-- elapsed {sw.Elapsed.TotalSeconds:F1} s, peak working set {Process.GetCurrentProcess().PeakWorkingSet64 / 1e9:F2} GB -->");
File.WriteAllText(outPath, o.ToString().Replace("\r", ""));
Console.WriteLine($"done {mode} {sw.Elapsed.TotalSeconds:F1} s");
