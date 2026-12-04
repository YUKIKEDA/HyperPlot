// Spike for Issue #711: prints each allocating frame's bytes by stage and the growth sites logged in it. Never merged.
namespace HyperPlot.E2E;

using System.Globalization;

/// <summary>Keeps each frame's stage bytes (<see cref="AllocProbe"/>) and prints the frames that allocate.</summary>
internal sealed class ProbeReport
{
    private readonly long[,] _stages;
    private readonly long[] _totals;

    /// <summary>Makes the report's arrays and turns the probe on for the calling thread.</summary>
    public ProbeReport(int frames)
    {
        _stages = new long[frames, AllocProbe.Bytes.Length];
        _totals = new long[frames];
        AllocProbe.On();
    }

    /// <summary>Call right before the frame's window.</summary>
    public static void Before(int frame)
    {
        AllocProbe.Frame = frame;
        AllocProbe.ClearBytes();
    }

    /// <summary>Call right after the frame's window, with the window's bytes.</summary>
    public void After(int frame, long total)
    {
        _totals[frame] = total;
        for (var s = 0; s < AllocProbe.Bytes.Length; s++)
        {
            _stages[frame, s] = AllocProbe.Bytes[s];
        }
    }

    /// <summary>Prints each frame that allocated: its bytes, each stage's, what no stage took, and the sites logged on it.</summary>
    public void Print(string label)
    {
        var c = CultureInfo.InvariantCulture;
        long sum = 0;
        var log = 0;
        for (var f = 0; f < _totals.Length; f++)
        {
            sum += _totals[f];
            if (_totals[f] == 0)
            {
                continue;
            }

            var line = new System.Text.StringBuilder();
            _ = line.Append(c, $"probe {label} frame {f}: {_totals[f]} B |");
            long staged = 0;
            for (var s = 0; s < AllocProbe.Bytes.Length; s++)
            {
                if (_stages[f, s] != 0)
                {
                    staged += _stages[f, s];
                    _ = line.Append(c, $" {AllocProbe.Names[s]}={_stages[f, s]}");
                }
            }

            _ = line.Append(c, $" | outside stages={_totals[f] - staged}");
            Console.WriteLine(line.ToString());
        }

        for (var i = 0; i < AllocProbe.LogCount; i++)
        {
            log++;
            Console.WriteLine(
                string.Create(c, $"probe {label} site frame {AllocProbe.LogFrame[i]}: {AllocProbe.LogSite[i]} {AllocProbe.LogBytes[i]} B, length {AllocProbe.LogLength[i]}")
            );
        }

        Console.WriteLine(string.Create(c, $"probe {label} total {sum} B over {_totals.Length} frames, {log} sites logged"));
    }
}
