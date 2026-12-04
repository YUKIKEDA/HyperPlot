// Spike for Issue #711: the bytes each stage of a frame allocates on the UI thread, and each growth of a reused structure.
// Scratch code on the branch spike/711-stage-split; never merged.
namespace HyperPlot;

/// <summary>Counts the bytes each stage of a frame allocates on one thread, exclusive of the stages nested in it, and logs each growth site's bytes.</summary>
public static class AllocProbe
{
    /// <summary>The stages.</summary>
    public static readonly string[] Names =
    [
        "engine.other", // 0
        "plan.compile", // 1
        "prepare.poll", // 2
        "prepare.learn", // 3
        "layout+ticks", // 4
        "prepare.other", // 5
        "extract", // 6
        "finish.readseries", // 7
        "finish.join", // 8
        "finish.keep", // 9
        "record.behind", // 10
        "scan", // 11
        "decide", // 12
        "record.layers", // 13
        "request.points", // 14
        "request.density", // 15
        "record.over", // 16
        "finish.other", // 17
        "draw.begin", // 18
        "draw.other", // 19
        "overlay", // 20
        "text.shape-miss", // 21
        "glyph.add", // 22
        "draw.textprepare", // 23
        "draw.uploadpages", // 24
        "draw.uploadimages", // 25
        "renderer.other", // 26
        "record.list-clear", // 27
    ];

    /// <summary>The bytes of each stage since the last reset.</summary>
    public static readonly long[] Bytes = new long[32];

    /// <summary>The log's capacity.</summary>
    public const int LogSize = 1 << 16;

    /// <summary>The frame of each log entry.</summary>
    public static readonly int[] LogFrame = new int[LogSize];

    /// <summary>The site of each log entry.</summary>
    public static readonly string[] LogSite = new string[LogSize];

    /// <summary>The bytes of each log entry.</summary>
    public static readonly long[] LogBytes = new long[LogSize];

    /// <summary>The new length of each log entry.</summary>
    public static readonly long[] LogLength = new long[LogSize];

    private static readonly int[] Stack = new int[64];
    private static readonly long[] Start = new long[64];
    private static readonly long[] Child = new long[64];
    private static int _depth;
    private static int _thread = -1;

    /// <summary>Gets or sets the frame the log entries are put on.</summary>
    public static int Frame { get; set; }

    /// <summary>Gets the number of log entries.</summary>
    public static int LogCount { get; private set; }

    /// <summary>Counts on the calling thread from now on.</summary>
    public static void On()
    {
        _thread = Environment.CurrentManagedThreadId;
        _depth = 0;
        Array.Clear(Bytes);
        LogCount = 0;
    }

    /// <summary>Clears the stage bytes.</summary>
    public static void ClearBytes() => Array.Clear(Bytes);

    /// <summary>Gets the bytes allocated on the thread so far.</summary>
    public static long Now() => GC.GetAllocatedBytesForCurrentThread();

    /// <summary>Enters a stage.</summary>
    public static void Enter(int stage)
    {
        if (Environment.CurrentManagedThreadId != _thread)
        {
            return;
        }

        var d = _depth++;
        Stack[d] = stage;
        Child[d] = 0;
        Start[d] = GC.GetAllocatedBytesForCurrentThread();
    }

    /// <summary>Leaves the stage entered last.</summary>
    public static void Exit()
    {
        if (Environment.CurrentManagedThreadId != _thread)
        {
            return;
        }

        var now = GC.GetAllocatedBytesForCurrentThread();
        var d = --_depth;
        var total = now - Start[d];
        Bytes[Stack[d]] += total - Child[d];
        if (d > 0)
        {
            Child[d - 1] += total;
        }
    }

    /// <summary>Logs a site's bytes since a count, when there are any.</summary>
    public static void Site(string site, long since, long length)
    {
        if (Environment.CurrentManagedThreadId != _thread)
        {
            return;
        }

        var bytes = GC.GetAllocatedBytesForCurrentThread() - since;
        if (bytes > 0 && LogCount < LogSize)
        {
            var at = LogCount++;
            (LogFrame[at], LogSite[at], LogBytes[at], LogLength[at]) = (Frame, site, bytes, length);
        }
    }
}
