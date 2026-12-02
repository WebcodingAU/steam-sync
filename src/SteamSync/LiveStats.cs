using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace SteamSync;

/// <summary>
/// The Library window's live stats, shown in the site's header next to the logo (LibraryWindow.StatsScript): CPU and GPU
/// use with their temperatures, memory, and the Windows drive's space. Its own small PDH query for the CPU (Task
/// Manager's "% Processor Utility"), so it never touches SystemStats and its frame trace; the GPU's use and temperature
/// from NVIDIA's driver (NvidiaGpu), the CPU's temperature from wherever the PC load gets it (CpuTemperature: PawnIO
/// through the relay helper, MSI Afterburner or HWiNFO). Anything that can't be read is null and the panel leaves it out.
/// </summary>
internal sealed class LiveStats : IDisposable
{
    private const uint PdhFmtDouble = 0x200, PdhFmtNoCap100 = 0x8000;
    private IntPtr _query, _cpu;
    private bool _primed;

    public LiveStats()
    {
        if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0) { _query = IntPtr.Zero; return; }
        if (PdhAddEnglishCounter(_query, @"\Processor Information(_Total)\% Processor Utility", IntPtr.Zero, out _cpu) != 0) _cpu = IntPtr.Zero;
    }

    /// <summary>The numbers now. The CPU's use is a rate, so the first call has none.</summary>
    public JsonObject Sample()
    {
        double? cpu = null;
        if (_query != IntPtr.Zero && PdhCollectQueryData(_query) == 0 && _primed && _cpu != IntPtr.Zero
            && PdhGetFormattedCounterValue(_cpu, PdhFmtDouble | PdhFmtNoCap100, out _, out var v) == 0 && v.Status == 0)
            cpu = Math.Clamp(v.Double, 0, 100);
        _primed = true;

        var memory = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        var haveMemory = GlobalMemoryStatusEx(ref memory);
        DriveInfo? drive = null;
        try
        {
            drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            if (!drive.IsReady) drive = null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }

        const double Gb = 1024.0 * 1024 * 1024;
        return new JsonObject
        {
            ["cpu_pct"] = cpu is { } c ? (int)Math.Round(c) : null,
            ["cpu_temp_c"] = CpuTemperature.Read() is { } t ? (int)Math.Round(t) : null,
            ["gpu_pct"] = NvidiaGpu.UtilizationPct(),
            ["gpu_temp_c"] = NvidiaGpu.TemperatureC(),
            ["mem_pct"] = haveMemory ? (int)memory.MemoryLoad : null,
            ["mem_used_gb"] = haveMemory ? Math.Round((memory.TotalPhys - memory.AvailPhys) / Gb, 1) : null,
            ["mem_total_gb"] = haveMemory ? Math.Round(memory.TotalPhys / Gb, 1) : null,
            ["disk_pct"] = drive is null ? null : (int)Math.Round(100.0 * (drive.TotalSize - drive.TotalFreeSpace) / drive.TotalSize),
            ["disk_used_gb"] = drive is null ? null : (int)Math.Round((drive.TotalSize - drive.TotalFreeSpace) / Gb),
            ["disk_total_gb"] = drive is null ? null : (int)Math.Round(drive.TotalSize / Gb),
        };
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
        _query = _cpu = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue { public uint Status; public double Double; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? source, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out CounterValue value);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);
}
