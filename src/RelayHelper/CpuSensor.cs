using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RelayHelper;

/// <summary>One reading. <c>Celsius</c> is the CPU temperature to show: on AMD with a known PM table, the SMU's own
/// thermal value ("SMU": what Ryzen Master shows as CPU Temperature), else Tctl (AMD) or the package (Intel).
/// <c>Tctl</c>: AMD's control temperature, null on Intel. <c>Cores</c>: each core's °C, or empty. <c>Source</c>: what
/// Celsius is ("SMU", "Tctl", "CPU package", "hottest core"). <c>State</c>: "ok", or why there's no reading.</summary>
internal readonly record struct CpuReading(double? Celsius, double? Tctl, double[] Cores, string Source, string State)
{
    /// <summary>What the case fans follow: Tctl on AMD (unchanged since the fans were added; it runs a few degrees above
    /// the SMU value, so they err on the cool side); on Intel the same as Celsius.</summary>
    public double? Control => Tctl ?? Celsius;
}

/// <summary>
/// The CPU's temperature through PawnIO (pawnio.eu), the Microsoft-signed driver LibreHardwareMonitor and Fan Control
/// use in place of WinRing0. PawnIO runs only small modules signed by its author, so this loads them from
/// PawnIO.Modules' official release (LGPL-2.1), shipped next to this exe: AMDFamily17.bin or IntelMSR.bin, plus
/// RyzenSMU.bin on AMD Zen 4. The readings follow LibreHardwareMonitor's:
/// <list type="bullet">
/// <item>AMD Zen (family 17h, 19h, 1Ah): Tctl from SMN register 0x59800, bits 31:21 in eighths of a degree, less 49 °C
/// when RANGE_SEL (bit 19) or both TJ_SEL bits (17:16) are set. The Zen 1 / Zen+ parts whose Tctl runs hot by a fixed
/// offset (Linux k10temp's table) get it taken off, so this is HWiNFO's "CPU (Tctl/Tdie)" / Tdie.</item>
/// <item>AMD, from the SMU's PM table (RyzenSMU.bin: resolve, transfer to DRAM, read), whose layout depends on its
/// version (<see cref="Layouts"/>): the thermal limit, the SMU's thermal value that is held to it, and each core's
/// temperature. The thermal value is shown in place of Tctl: on a 7800X3D it matched Ryzen Master's CPU Temperature
/// gauge second by second (69-70 °C with brief peaks), where Tctl read 4-9 °C higher and the hottest core 2-7 °C lower.
/// A table whose limit isn't a plausible TjMax, another version, or a read that fails falls back to Tctl. SMU calls
/// hold the "Access_PCI" lock that HWiNFO and LibreHardwareMonitor share.</item>
/// <item>Intel: TjMax (MSR 0x1A2 bits 23:16; 100 when that can't be read) less the package sensor's distance to it (MSR
/// 0x1B1 bits 22:16), which is HWiNFO's "CPU Package". CPUs without a package sensor use their hottest core (MSR
/// 0x19C on each core).</item>
/// </list>
/// PawnIO's device is open to SYSTEM and Administrators only, which is why this runs in the service and the tray app
/// asks for the reading over the pipe ("sensors"). Nothing is loaded until the first request. When PawnIO isn't there
/// it tries again at most once a minute, so installing PawnIO later needs no restart.
/// </summary>
internal sealed class CpuSensor : IDisposable
{
    private const string DevicePath = @"\\?\GLOBALROOT\Device\PawnIO";
    private const uint DeviceType = 41394u << 16;
    private const uint IoctlLoadBinary = DeviceType | (0x821 << 2);
    private const uint IoctlExecute = DeviceType | (0x841 << 2);
    private const int FunctionNameLength = 32;
    private static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SmuFreshFor = TimeSpan.FromMilliseconds(900);

    /// <summary>PM table version → where (in 32-bit floats) its thermal limit, thermal value and per-core temperatures
    /// are, and how many core slots it has. 0x540104 is Raphael with one CCD (Ryzen 7 7700X, 7800X3D): limit and value
    /// at 10 and 11 as in LibreHardwareMonitor, Argus and TuxTimings, cores at 309 as in Argus and TuxTimings; checked
    /// against Ryzen Master on a 7800X3D (GamingEnjoyerRelay pm-table).</summary>
    private static readonly Dictionary<uint, (int Limit, int Value, int Cores, int Slots)> Layouts = new()
    {
        [0x540104] = (10, 11, 309, 8),
    };

    private readonly object _gate = new();
    private SafeFileHandle? _module;
    private bool _amd;
    private int _family;
    private double _amdOffset;      // Zen 1 / Zen+ Tctl offset (negative), else 0
    private int _tjMax;
    private bool _intelPackage;
    private DateTime _nextTry = DateTime.MinValue;
    private string _state = "not read yet";

    private PawnIoModule? _smu;     // RyzenSMU.bin, AMD only
    private Mutex? _pciLock;
    private uint _pmVersion;
    private (int Limit, int Value, int Cores, int Slots) _layout;
    private int _tableQwords;
    private double? _smuValue;
    private double[] _cores = [];
    private DateTime _smuAt = DateTime.MinValue, _nextSmuTry = DateTime.MinValue;
    private string _smuState = "not read yet";

    /// <summary>How the SMU reading is doing: "ok (PM table …)", or why the reading is Tctl instead.</summary>
    public string SmuState { get { lock (_gate) return _smuState; } }

    /// <summary>The CPU's temperature now (see <see cref="CpuReading"/>).</summary>
    public CpuReading Read()
    {
        lock (_gate)
        {
            if (_module is null)
            {
                if (DateTime.UtcNow < _nextTry) return None();
                _nextTry = DateTime.UtcNow + RetryEvery;
                Open();
                if (_module is null) return None();
            }
            try
            {
                if (!_amd)
                {
                    var c = ReadIntel();
                    SetState(c is null ? "no valid reading" : "ok");
                    return new(c, null, [], _intelPackage ? "CPU package" : "hottest core", _state);
                }
                var tctl = ReadAmd();
                var (value, cores) = ReadSmu();
                SetState("ok");
                return value is { } v ? new(v, tctl, cores, "SMU", _state) : new(tctl, tctl, [], "Tctl", _state);
            }
            catch (Win32Exception ex)
            {
                Close();
                SetState($"reading failed: {ex.Message}");
                return None();
            }
        }
    }

    private CpuReading None() => new(null, null, [], "", _state);

    private void SetState(string state)
    {
        if (state == _state) return;
        _state = state;
        Log.Write($"CPU temperature (PawnIO): {state}");
    }

    private void SetSmuState(string state)
    {
        if (state == _smuState) return;
        _smuState = state;
        Log.Write($"CPU temperature (RyzenSMU): {state}");
    }

    // The SMU's thermal value and each core's temperature from its PM table; (null, []) when there's none, and Tctl is
    // shown then. Refreshed at most every 900 ms, since the pipe, the case fans and the tray can all ask within the same
    // second. Called under _gate.
    private (double? Value, double[] Cores) ReadSmu()
    {
        if (_family != 0x19) return (null, []);
        if (DateTime.UtcNow - _smuAt < SmuFreshFor) return (_smuValue, _cores);
        if (_smu is null)
        {
            if (DateTime.UtcNow < _nextSmuTry) return (null, []);
            _nextSmuTry = DateTime.UtcNow + RetryEvery;
            OpenSmu();
            if (_smu is null) return (null, []);
        }

        try
        {
            // Another tool holding the lock for half a second: the last reading if it's recent, else Tctl this once.
            if (!SharedLock.Take(_pciLock!))
                return DateTime.UtcNow - _smuAt < TimeSpan.FromSeconds(5) ? (_smuValue, _cores) : (null, []);
            ulong[] table;
            try
            {
                _smu.Call("ioctl_update_pm_table", [], 0);
                table = _smu.Call("ioctl_read_pm_table", [], _tableQwords);
            }
            finally { _pciLock!.ReleaseMutex(); }

            double At(int i) => BitConverter.UInt32BitsToSingle((uint)(table[i / 2] >> (32 * (i % 2))));
            var limit = At(_layout.Limit);
            var value = At(_layout.Value);
            // The limit is TjMax (89 °C on a 7800X3D, 95 °C on most Ryzen 7000): anything else means the layout is wrong.
            if (!(limit is >= 70 and <= 115) || !(value is > 1 and < 125))
            {
                SetSmuState($"the PM table doesn't look right (limit {limit:0.#}, value {value:0.#}); showing Tctl");
                CloseSmu(); // resolved again in a minute
                return (null, []);
            }
            var cores = new List<double>();
            for (var slot = 0; slot < _layout.Slots; slot++)
            {
                var v = At(_layout.Cores + slot);
                if (v is > 1 and < 125) cores.Add(Math.Round(v, 1)); // disabled cores read 0
            }
            SetSmuState($"ok (PM table 0x{_pmVersion:X6}, limit {limit:0.#} °C, {cores.Count} cores)");
            _smuValue = Math.Round(value, 1);
            _cores = [.. cores];
            _smuAt = DateTime.UtcNow;
            return (_smuValue, _cores);
        }
        catch (Win32Exception ex)
        {
            SetSmuState($"PM table read failed ({ex.Message}); showing Tctl");
            CloseSmu();
            return (null, []);
        }
    }

    private void OpenSmu()
    {
        _smu = PawnIoModule.Load("RyzenSMU.bin", out var state);
        if (_smu is null) { SetSmuState($"{state}; showing Tctl"); return; }
        try
        {
            _pciLock ??= SharedLock.Open(SharedLock.Pci);
            if (!SharedLock.Take(_pciLock)) { CloseSmu(); _nextSmuTry = DateTime.MinValue; return; } // busy: try next time
            ulong[] resolved;
            try { resolved = _smu.Call("ioctl_resolve_pm_table", [], 2); }
            finally { _pciLock.ReleaseMutex(); }
            _pmVersion = (uint)resolved[0];
            if (!Layouts.TryGetValue(_pmVersion, out _layout))
            {
                SetSmuState($"PM table version 0x{_pmVersion:X6} isn't known; showing Tctl");
                CloseSmu();
                _nextSmuTry = DateTime.MaxValue; // only a new BIOS changes it, and that means a restart
                return;
            }
            var last = Math.Max(_layout.Value, _layout.Cores + _layout.Slots - 1);
            _tableQwords = last / 2 + 1; // two floats per 64-bit result
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            SetSmuState($"couldn't reach the SMU ({ex.Message}); showing Tctl");
            CloseSmu();
        }
    }

    private void CloseSmu()
    {
        _smu?.Dispose();
        _smu = null;
        _smuValue = null;
        _cores = [];
        _smuAt = DateTime.MinValue;
    }

    private void Open()
    {
        if (!X86Base.IsSupported) { SetState("not an x86 CPU"); return; }
        var (vendor, family, brand) = Identify();
        _family = family;
        string module;
        if (vendor == "AuthenticAMD" && family is 0x17 or 0x19 or 0x1A)
        {
            module = "AMDFamily17.bin";
            _amd = true;
            // linux/drivers/hwmon/k10temp.c tctl_offset_table, as LibreHardwareMonitor applies it.
            _amdOffset = brand.Contains("1600X") || brand.Contains("1700X") || brand.Contains("1800X") ? -20
                : brand.Contains("Threadripper 19") || brand.Contains("Threadripper 29") ? -27
                : brand.Contains("2700X") ? -10
                : 0;
        }
        else if (vendor == "GenuineIntel")
        {
            module = "IntelMSR.bin";
            _amd = false;
            _intelPackage = (X86Base.CpuId(6, 0).Eax & 0x40) != 0; // CPUID.06H:EAX[6]: package thermal management
        }
        else
        {
            SetState($"no PawnIO reading for this CPU ({vendor}, family {family:X}h)");
            return;
        }

        var blobPath = Path.Combine(AppContext.BaseDirectory, "pawnio", module);
        if (!File.Exists(blobPath)) { SetState($"{module} is missing next to the helper"); return; }

        var handle = CreateFileW(DevicePath, GenericRead | GenericWrite, FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            SetState(error is 2 or 3 ? "PawnIO isn't installed" : $"couldn't open PawnIO ({new Win32Exception(error).Message})");
            return;
        }

        var blob = File.ReadAllBytes(blobPath);
        if (!Ioctl(handle, IoctlLoadBinary, blob, blob.Length, [], 0, out _))
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            SetState($"PawnIO wouldn't load {module} ({new Win32Exception(error).Message})");
            return;
        }
        _module = handle;

        if (!_amd)
        {
            var target = Execute("ioctl_read_msr", 0x1A2);
            _tjMax = target is { } t && ((t >> 16) & 0xFF) is var tj and > 0 ? (int)tj : 100;
        }
        Log.Write($"CPU temperature (PawnIO): loaded {module} for {brand.Trim()}");
    }

    private double ReadAmd()
    {
        var value = Execute("ioctl_read_smn", 0x59800) ?? throw new Win32Exception(Marshal.GetLastPInvokeError());
        var raw = (uint)value;
        var c = (raw >> 21) * 0.125;
        if ((raw & 0x80000) != 0 || (raw & 0x30000) == 0x30000) c -= 49;
        return c + _amdOffset;
    }

    private double? ReadIntel()
    {
        if (_intelPackage)
        {
            var status = Execute("ioctl_read_msr", 0x1B1) ?? throw new Win32Exception(Marshal.GetLastPInvokeError());
            return (status & 0x80000000) != 0 ? _tjMax - (double)((status >> 16) & 0x7F) : null;
        }

        // No package sensor: the hottest core. The MSR is per core, so run on each logical CPU in turn (group 0).
        double? hottest = null;
        var thread = GetCurrentThread();
        var cpus = Math.Min(Environment.ProcessorCount, 64);
        var previous = SetThreadAffinityMask(thread, 1);
        try
        {
            for (var i = 0; i < cpus; i++)
            {
                if (SetThreadAffinityMask(thread, (UIntPtr)(1UL << i)) == UIntPtr.Zero) continue;
                if (Execute("ioctl_read_msr", 0x19C) is { } status && (status & 0x80000000) != 0)
                {
                    var c = _tjMax - (double)((status >> 16) & 0x7F);
                    if (hottest is null || c > hottest) hottest = c;
                }
            }
        }
        finally { if (previous != UIntPtr.Zero) SetThreadAffinityMask(thread, previous); }
        return hottest;
    }

    /// <summary>Runs one of the loaded module's functions with one 64-bit argument and one 64-bit result. Null when
    /// PawnIO refuses (the module denies that register, or the CPU doesn't have it).</summary>
    private ulong? Execute(string function, ulong argument)
    {
        var input = new byte[FunctionNameLength + 8];
        Encoding.ASCII.GetBytes(function, 0, Math.Min(function.Length, FunctionNameLength - 1), input, 0);
        BitConverter.TryWriteBytes(input.AsSpan(FunctionNameLength), argument);
        var output = new byte[8];
        if (!Ioctl(_module!, IoctlExecute, input, input.Length, output, output.Length, out var written) || written < 8) return null;
        return BitConverter.ToUInt64(output);
    }

    private static unsafe bool Ioctl(SafeFileHandle handle, uint code, byte[] input, int inputLength, byte[] output, int outputLength, out uint written)
    {
        fixed (byte* i = input, o = output)
            return DeviceIoControl(handle, code, i, (uint)inputLength, outputLength == 0 ? null : o, (uint)outputLength, out written, IntPtr.Zero);
    }

    /// <summary>CPUID's vendor ("AuthenticAMD", "GenuineIntel"), display family and brand string.</summary>
    private static (string Vendor, int Family, string Brand) Identify()
    {
        var (_, b, c, d) = X86Base.CpuId(0, 0);
        var vendor = Encoding.ASCII.GetString([.. BitConverter.GetBytes(b), .. BitConverter.GetBytes(d), .. BitConverter.GetBytes(c)]);
        var eax = X86Base.CpuId(1, 0).Eax;
        int baseFamily = (eax >> 8) & 0xF, family = baseFamily == 0xF ? baseFamily + ((eax >> 20) & 0xFF) : baseFamily;
        var brand = new StringBuilder();
        if ((uint)X86Base.CpuId(unchecked((int)0x80000000), 0).Eax >= 0x80000004)
        {
            for (var leaf = 0x80000002u; leaf <= 0x80000004u; leaf++)
            {
                var (r0, r1, r2, r3) = X86Base.CpuId(unchecked((int)leaf), 0);
                foreach (var r in new[] { r0, r1, r2, r3 }) brand.Append(Encoding.ASCII.GetString(BitConverter.GetBytes(r)));
            }
        }
        return (vendor, family, brand.ToString().TrimEnd('\0'));
    }

    private void Close()
    {
        _module?.Dispose();
        _module = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            Close();
            CloseSmu();
            _pciLock?.Dispose();
            _pciLock = null;
        }
    }

    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint FileShareRead = 1, FileShareWrite = 2, FileShareDelete = 4, OpenExisting = 3;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool DeviceIoControl(SafeFileHandle device, uint code, byte* input, uint inputSize, byte* output, uint outputSize, out uint written, IntPtr overlapped);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr thread, UIntPtr mask);
}
