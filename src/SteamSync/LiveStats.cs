using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SteamSync;

/// <summary>
/// The Library window's live stats, shown in the site's header next to the logo (LibraryWindow.StatsScript): CPU and GPU
/// use with their temperatures, memory, the Windows drive's space, and how hard the game's disk is reading and writing.
/// Its own small PDH query for the CPU (Task Manager's "% Processor Utility") and every physical disk, so it never touches
/// SystemStats and its frame trace; the GPU's use and temperature from NVIDIA's driver (NvidiaGpu), the CPU's temperature
/// from wherever the PC load gets it (CpuTemperature: PawnIO through the relay helper, MSI Afterburner or HWiNFO).
/// Anything that can't be read is null and the panel leaves it out.
/// <para>
/// READ and WRITE are the disk the game in front is installed on (PlayTracker), or with no game running the Windows
/// drive's. Each bar is that disk's speed as a share of the fastest it has been seen to go (<see cref="DiskPeaks"/>), which
/// is what says whether the game is maxing it out; Task Manager's "Active time" goes in the tooltip.
/// </para>
/// </summary>
internal sealed class LiveStats : IDisposable
{
    private const uint PdhFmtDouble = 0x200, PdhFmtNoCap100 = 0x8000, PdhMoreData = 0x800007D2;
    private readonly PlayTracker? _play;
    private readonly DiskPeaks _peaks = new();
    private IntPtr _query, _cpu, _diskRead, _diskWrite, _diskIdle;
    private bool _primed;
    private string? _lastFocused; // the game last in front

    public LiveStats(PlayTracker? play = null)
    {
        _play = play;
        if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0) { _query = IntPtr.Zero; return; }
        _cpu = Add(@"\Processor Information(_Total)\% Processor Utility");
        // Every physical disk at once, each named "<number> <its drive letters>" ("1 D:", "2 E: F:"), so the panel can
        // follow a game to another disk without waiting a sample for a new counter's first rate.
        _diskRead = Add(@"\PhysicalDisk(*)\Disk Read Bytes/sec");
        _diskWrite = Add(@"\PhysicalDisk(*)\Disk Write Bytes/sec");
        _diskIdle = Add(@"\PhysicalDisk(*)\% Idle Time");
    }

    private IntPtr Add(string path) => PdhAddEnglishCounter(_query, path, IntPtr.Zero, out var counter) == 0 ? counter : IntPtr.Zero;

    private static double? Value(IntPtr counter) =>
        counter != IntPtr.Zero && PdhGetFormattedCounterValue(counter, PdhFmtDouble | PdhFmtNoCap100, out _, out var v) == 0 && v.Status == 0
            ? v.Double : null;

    /// <summary>A wildcard counter's value for each of its instances.</summary>
    private static Dictionary<string, double> Values(IntPtr counter)
    {
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (counter == IntPtr.Zero) return values;
        uint size = 0;
        if (PdhGetFormattedCounterArray(counter, PdhFmtDouble | PdhFmtNoCap100, ref size, out _, IntPtr.Zero) != PdhMoreData || size == 0)
            return values;
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArray(counter, PdhFmtDouble | PdhFmtNoCap100, ref size, out var count, buffer) != 0) return values;
            var itemSize = Marshal.SizeOf<CounterValueItem>();
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<CounterValueItem>(buffer + i * itemSize);
                if (item.Value.Status == 0 && Marshal.PtrToStringUni(item.Name) is { } name) values[name] = item.Value.Double;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return values;
    }

    /// <summary>The numbers now. The CPU's use and the disks' speeds are rates since the last call, so the first call has none.</summary>
    public JsonObject Sample()
    {
        double? cpu = null;
        Dictionary<string, double> reads = [], writes = [], idle = [];
        if (_query != IntPtr.Zero && PdhCollectQueryData(_query) == 0 && _primed)
        {
            cpu = Value(_cpu) is { } load ? Math.Clamp(load, 0, 100) : null;
            reads = Values(_diskRead);
            writes = Values(_diskWrite);
            idle = Values(_diskIdle);
            _peaks.Learn(reads, writes);
        }
        _primed = true;

        var (game, ioDrive, disk) = IoDisk(reads.Keys);
        double? read = disk is not null && reads.TryGetValue(disk, out var readNow) ? Math.Max(readNow, 0) : null;
        double? write = disk is not null && writes.TryGetValue(disk, out var writeNow) ? Math.Max(writeNow, 0) : null;
        double? active = disk is not null && idle.TryGetValue(disk, out var idleNow) ? Math.Clamp(100 - idleNow, 0, 100) : null;
        var (readPeak, writePeak) = _peaks.For(disk);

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
            ["io_drive"] = ioDrive,
            ["io_game"] = game?.Name,
            ["disk_read_bps"] = read is { } rb ? (long)Math.Round(rb) : null,
            ["disk_write_bps"] = write is { } wb ? (long)Math.Round(wb) : null,
            ["disk_read_pct"] = read is { } rp ? (int)Math.Round(Math.Min(100, 100 * rp / readPeak)) : null,
            ["disk_write_pct"] = write is { } wp ? (int)Math.Round(Math.Min(100, 100 * wp / writePeak)) : null,
            ["disk_read_peak_bps"] = (long)readPeak,
            ["disk_write_peak_bps"] = (long)writePeak,
            ["disk_active_pct"] = active is { } a ? (int)Math.Round(a) : null,
        };
    }

    // The disk READ and WRITE show: the running game's (the one whose window has the focus, else the one last in front,
    // else the one started last), or with no game running, or one on a drive PDH doesn't list, the Windows drive's.
    private (RunningGame? Game, string Drive, string? Disk) IoDisk(IReadOnlyCollection<string> disks)
    {
        var games = _play?.Running ?? [];
        var focused = PcLoad.FocusedGame(games);
        if (focused is not null) _lastFocused = focused.Key;
        var game = focused ?? games.FirstOrDefault(g => g.Key == _lastFocused) ?? games.LastOrDefault();
        if (game is not null && DriveOf(game.Folder) is { } drive && DiskOf(disks, drive) is { } disk) return (game, drive, disk);
        var windows = DriveOf(Environment.SystemDirectory) ?? "C:";
        return (null, windows, DiskOf(disks, windows));
    }

    /// <summary>"G:" for G:\Games\…; null for a network path.</summary>
    private static string? DriveOf(string path) =>
        Path.GetPathRoot(path) is { Length: 3 } root && root[1] == ':' ? root[..2].ToUpperInvariant() : null;

    private static string? DiskOf(IEnumerable<string> disks, string drive) =>
        disks.FirstOrDefault(d => Letters(d).Contains(drive, StringComparer.OrdinalIgnoreCase));

    /// <summary>A PDH disk's drive letters: "2 E: F:" gives E: and F:; _Total and a disk without a letter give none.</summary>
    private static string[] Letters(string disk)
    {
        var parts = disk.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return disk == "_Total" || parts.Length < 2 ? [] : parts[1..];
    }

    public void Dispose()
    {
        _peaks.Save();
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
        _query = _cpu = _diskRead = _diskWrite = _diskIdle = IntPtr.Zero;
    }

    /// <summary>
    /// The fastest each disk has read and written while the Library window was open, by its drive letters, kept in
    /// disk-peaks.json. A drive's real top speed depends on the drive (SATA, NVMe, a USB box), so this is what READ and
    /// WRITE measure "maxed out" against. Never below <see cref="Floor"/>, so a disk that has only idled doesn't look
    /// maxed out by the first file it reads; a game loading or a big copy soon teaches it the disk's real speed.
    /// </summary>
    private sealed class DiskPeaks
    {
        private const double Floor = 500.0 * 1024 * 1024;
        private const double Glitch = 32.0 * 1024 * 1024 * 1024; // above this a reading is a counter glitch, not a disk
        private static readonly string FilePath = Path.Combine(AppInfo.DataDir, "disk-peaks.json");
        private static readonly TimeSpan SaveEvery = TimeSpan.FromMinutes(1);
        private readonly Dictionary<string, Peak> _peaks;
        private bool _dirty;
        private DateTime _saved = DateTime.UtcNow;

        public sealed class Peak
        {
            public double Read { get; set; }
            public double Write { get; set; }
        }

        public DiskPeaks()
        {
            Dictionary<string, Peak>? saved = null;
            try { saved = JsonSerializer.Deserialize<Dictionary<string, Peak>>(File.ReadAllText(FilePath)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            _peaks = new(saved ?? [], StringComparer.OrdinalIgnoreCase);
        }

        public void Learn(Dictionary<string, double> reads, Dictionary<string, double> writes)
        {
            foreach (var (disk, read) in reads)
            {
                var key = string.Join(" ", Letters(disk));
                if (key.Length == 0) continue;
                if (!_peaks.TryGetValue(key, out var peak)) _peaks[key] = peak = new Peak();
                if (read is > 0 and < Glitch && read > peak.Read) { peak.Read = read; _dirty = true; }
                if (writes.TryGetValue(disk, out var write) && write is > 0 and < Glitch && write > peak.Write) { peak.Write = write; _dirty = true; }
            }
            if (_dirty && DateTime.UtcNow - _saved > SaveEvery) Save();
        }

        /// <summary>What <paramref name="disk"/>'s speeds are measured against, read and write.</summary>
        public (double Read, double Write) For(string? disk) =>
            disk is not null && _peaks.TryGetValue(string.Join(" ", Letters(disk)), out var peak)
                ? (Math.Max(peak.Read, Floor), Math.Max(peak.Write, Floor))
                : (Floor, Floor);

        public void Save()
        {
            if (!_dirty) return;
            _saved = DateTime.UtcNow;
            try
            {
                Directory.CreateDirectory(AppInfo.DataDir);
                var temp = FilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(_peaks));
                File.Move(temp, FilePath, overwrite: true);
                _dirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error("Could not save the disks' top speeds", ex);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue { public uint Status; public double Double; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValueItem { public IntPtr Name; public CounterValue Value; }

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

    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr items);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);
}
