using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HyperPlot.DataPath;

/// <summary>What the process has in memory of the pages that Windows can take back: a share of the pages of a copy, and the page faults.</summary>
internal static partial class ResidentPages
{
    private const int Samples = 1 << 16;

    /// <summary>Returns the share of the pages of an octree's positions that are in the working set, from pages at even distances.</summary>
    internal static unsafe double ShareOf(OctreeSnapshot snapshot)
    {
        if (!OperatingSystem.IsWindows() || snapshot.PointCount == 0)
        {
            return double.NaN;
        }

        var count = (int)Math.Min(Samples, snapshot.PointCount);
        var pages = new Page[count];
        for (var i = 0; i < count; i++)
        {
            // The address is only asked about, never read: the question must not bring the page in.
            var first = (long)((Int128)snapshot.PointCount * i / count);
            pages[i].Address = (nint)Unsafe.AsPointer(ref MemoryMarshal.GetReference(snapshot.Positions(first, 1)));
        }

        fixed (Page* asked = pages)
        {
            if (!QueryWorkingSetEx(GetCurrentProcess(), asked, (uint)(count * sizeof(Page))))
            {
                return double.NaN;
            }
        }

        return pages.Count(static page => (page.Attributes & 1) != 0) / (double)count;
    }

    /// <summary>Returns the page faults of the process so far, those that found the page in memory and those that read the disk together.</summary>
    internal static unsafe uint Faults()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        var counters = new Counters { Size = (uint)sizeof(Counters) };
        return GetProcessMemoryInfo(GetCurrentProcess(), &counters, counters.Size) ? counters.PageFaultCount : 0;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", EntryPoint = "K32QueryWorkingSetEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryWorkingSetEx(nint process, Page* pages, uint size);

    [LibraryImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetProcessMemoryInfo(nint process, Counters* counters, uint size);

    // PSAPI_WORKING_SET_EX_INFORMATION: bit 0 of the attributes says that the page is in the working set.
    [StructLayout(LayoutKind.Sequential)]
    private struct Page
    {
        public nint Address;
        public nuint Attributes;
    }

    // PROCESS_MEMORY_COUNTERS.
    [StructLayout(LayoutKind.Sequential)]
    private struct Counters
    {
        public uint Size;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
    }
}
