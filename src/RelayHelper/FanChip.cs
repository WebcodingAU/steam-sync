using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RelayHelper;

/// <summary>
/// The motherboard's fan controller: the Nuvoton NCT6687D that MSI boards up to the 600 series (X670E, B650, Z790, ...)
/// use, reached through PawnIO's LpcIO module (author-signed, LGPL-2.1, shipped next to this exe like the CPU modules).
/// The register map follows LibreHardwareMonitor's Nct677X (this is our own code, not a copy):
/// <list type="bullet">
/// <item>Found at Super I/O 0x2E or 0x4E: config mode is entered with 0x87, 0x87 and left with 0xAA; chip ID 0xD5,
/// revision 0x92; the hardware monitor is logical device 0x0B, its base address in registers 0x60/0x61.</item>
/// <item>The registers sit in the chip's EC space, paged: base+4 takes the page (0xFF frees it for others), base+5 the
/// index, base+6 the data.</item>
/// <item>Fan speed: 16-bit RPM, big-endian, at 0x140 + 2·fan. Output duty: 0x160 + fan (0-255).</item>
/// <item>Manual control: bit `fan` of 0xA00 set, duty in 0xA28 + fan, written between a request (0x80) and a complete
/// (0x40) in 0xA01, as MSI's firmware expects.</item>
/// </list>
/// Fans: 0 is the CPU fan header (CPU_FAN1), 1 the pump header (PUMP_FAN1), 2-7 the system fan headers. The MSI 800
/// series (X870, B850, Z890) uses a different scheme (LibreHardwareMonitor's NCT6687DR) and is refused here. Every
/// access holds the "Access_ISABUS.HTP.Method" mutex that HWiNFO, LibreHardwareMonitor and others use, so two tools
/// never interleave their register accesses.
/// </summary>
internal sealed class FanChip : IDisposable
{
    public const int CpuFan = 0;
    public static readonly string[] FanNames = ["CPU fan", "Pump", "System fan 1", "System fan 2", "System fan 3", "System fan 4", "System fan 5", "System fan 6"];

    private const ushort ModeRegister = 0xA00, RequestRegister = 0xA01, DutyCommand = 0xA28, RpmRegister = 0x140, DutyOut = 0x160;
    private const byte Request = 0x80, Complete = 0x40, PageFree = 0xFF;

    private readonly PawnIoModule _io;
    private readonly Mutex _isaBus;
    private readonly ushort _base;
    private readonly bool[] _saved = new bool[8];
    private readonly byte[] _savedModeBit = new byte[8], _savedDuty = new byte[8];

    private FanChip(PawnIoModule io, Mutex isaBus, ushort baseAddress)
    {
        _io = io;
        _isaBus = isaBus;
        _base = baseAddress;
    }

    /// <summary>The chip, or null with the reason (no PawnIO, another chip, an MSI 800-series board...).</summary>
    public static FanChip? Open(out string state)
    {
        var io = PawnIoModule.Load("LpcIO.bin", out state);
        if (io is null) return null;
        Mutex isaBus;
        try { isaBus = OpenIsaBus(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            io.Dispose();
            state = $"couldn't share the Super I/O lock with other tools ({ex.Message})";
            return null;
        }
        FanChip? chip = null;
        state = "no supported fan controller (only the Nuvoton NCT6687D on MSI boards up to the 600 series)";
        try
        {
            if (!Take(isaBus)) state = "another tool held the Super I/O for too long";
            else
            {
                try
                {
                    foreach (var (slot, port) in new[] { (0UL, 0x2EUL), (1UL, 0x4EUL) })
                    {
                        io.Call("ioctl_select_slot", [slot], 0);
                        io.Call("ioctl_pio_outb", [port, 0x87], 0);
                        io.Call("ioctl_pio_outb", [port, 0x87], 0);
                        var id = io.Call("ioctl_superio_inb", [0x20], 1)[0];
                        var revision = io.Call("ioctl_superio_inb", [0x21], 1)[0];
                        if (id != 0xD5 || revision != 0x92)
                        {
                            io.Call("ioctl_pio_outb", [port, 0xAA], 0);
                            continue;
                        }
                        io.Call("ioctl_superio_outb", [0x07, 0x0B], 0); // the hardware monitor's logical device
                        var address = (ushort)io.Call("ioctl_superio_inw", [0x60], 1)[0];
                        io.Call("ioctl_find_bars", [], 0);              // lets LpcIO reach that address range
                        io.Call("ioctl_pio_outb", [port, 0xAA], 0);
                        if (address is 0 or 0xFFFF) state = "the fan controller has no address";
                        else
                        {
                            state = "ok";
                            chip = new FanChip(io, isaBus, address);
                        }
                        break;
                    }
                }
                finally { isaBus.ReleaseMutex(); }
            }
        }
        catch (Win32Exception ex)
        {
            state = $"Super I/O access failed: {ex.Message}";
        }
        if (chip is null)
        {
            io.Dispose();
            isaBus.Dispose();
        }
        return chip;
    }

    // The lock HWiNFO, LibreHardwareMonitor and others share. Opened asking only for the right to wait on it and release
    // it, which works whoever created it; created, when nobody has yet, so that everyone may do the same. (A plain
    // new Mutex() from this service, running as SYSTEM, left one that no other program could open.)
    private static Mutex OpenIsaBus()
    {
        const string name = @"Global\Access_ISABUS.HTP.Method";
        if (MutexAcl.TryOpenExisting(name, MutexRights.Synchronize | MutexRights.Modify, out var existing)) return existing;
        var security = new MutexSecurity();
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), MutexRights.Synchronize | MutexRights.Modify, AccessControlType.Allow));
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), MutexRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), MutexRights.FullControl, AccessControlType.Allow));
        try { return MutexAcl.Create(false, name, out _, security); }
        catch (UnauthorizedAccessException)
        {
            // Someone created it in between, with tighter rights: open theirs.
            return MutexAcl.OpenExisting(name, MutexRights.Synchronize | MutexRights.Modify);
        }
    }

    private static bool Take(Mutex mutex)
    {
        try { return mutex.WaitOne(500); }
        catch (AbandonedMutexException) { return true; } // its last holder died; it's ours now
    }

    /// <summary>Each fan header's speed (RPM, 0 when nothing's connected) and output duty (%).</summary>
    public (int Rpm, int Duty)[] Read() => Locked(() =>
    {
        var fans = new (int, int)[8];
        for (var i = 0; i < 8; i++)
        {
            var rpm = (ReadByte((ushort)(RpmRegister + 2 * i)) << 8) | ReadByte((ushort)(RpmRegister + 2 * i + 1));
            fans[i] = (rpm is > 0 and < 20000 ? rpm : 0, (int)Math.Round(ReadByte((ushort)(DutyOut + i)) / 2.55));
        }
        return fans;
    });

    /// <summary>Whether the header is under manual (our) control right now; the board can drop it, e.g. after sleep.</summary>
    public bool IsManual(int fan) => Locked(() => (ReadByte(ModeRegister) & (1 << fan)) != 0);

    /// <summary>Takes the header into manual control at this duty (%), remembering the BIOS's own setting first.</summary>
    public void SetDuty(int fan, int percent) => Locked(() =>
    {
        var bit = (byte)(1 << fan);
        if (!_saved[fan])
        {
            _savedModeBit[fan] = (byte)(ReadByte(ModeRegister) & bit);
            _savedDuty[fan] = ReadByte((ushort)(DutyCommand + fan));
            _saved[fan] = true;
        }
        WriteByte(RequestRegister, Request);
        Thread.Sleep(50);
        WriteByte(ModeRegister, (byte)(ReadByte(ModeRegister) | bit));
        WriteByte((ushort)(DutyCommand + fan), (byte)Math.Round(Math.Clamp(percent, 0, 100) * 2.55));
        WriteByte(RequestRegister, Complete);
        Thread.Sleep(50);
        return 0;
    });

    /// <summary>Hands the header back to the BIOS's fan curve, as it was before <see cref="SetDuty"/>.</summary>
    public void Release(int fan) => Locked(() =>
    {
        if (!_saved[fan]) return 0;
        var bit = (byte)(1 << fan);
        WriteByte(ModeRegister, (byte)((ReadByte(ModeRegister) & ~bit) | _savedModeBit[fan]));
        WriteByte(RequestRegister, Request);
        Thread.Sleep(50);
        WriteByte((ushort)(DutyCommand + fan), _savedDuty[fan]);
        WriteByte(RequestRegister, Complete);
        Thread.Sleep(50);
        _saved[fan] = false;
        return 0;
    });

    private T Locked<T>(Func<T> work)
    {
        if (!Take(_isaBus)) throw new Win32Exception("another tool held the Super I/O for too long");
        try { return work(); }
        finally { _isaBus.ReleaseMutex(); }
    }

    private void SelectPage(byte page, byte index)
    {
        // Wait for the page register to be free (0xFF); after half a second, take it anyway.
        var until = Environment.TickCount64 + 500;
        while (In(_base + 4) != PageFree && Environment.TickCount64 < until) Thread.Sleep(1);
        Out(_base + 4, PageFree);
        Out(_base + 4, page);
        Out(_base + 5, index);
    }

    private byte ReadByte(ushort address)
    {
        SelectPage((byte)(address >> 8), (byte)address);
        var value = In(_base + 6);
        Out(_base + 4, PageFree);
        return value;
    }

    private void WriteByte(ushort address, byte value)
    {
        SelectPage((byte)(address >> 8), (byte)address);
        Out(_base + 6, value);
        Out(_base + 4, PageFree);
    }

    private byte In(int port) => (byte)_io.Call("ioctl_pio_inb", [(ulong)port], 1)[0];

    private void Out(int port, byte value) => _io.Call("ioctl_pio_outb", [(ulong)port, value], 0);

    public void Dispose()
    {
        for (var fan = 0; fan < 8; fan++)
        {
            try { Release(fan); } catch (Win32Exception) { }
        }
        _io.Dispose();
        _isaBus.Dispose();
    }
}

/// <summary>One PawnIO module loaded on its own handle: <see cref="Call"/> runs one of its functions with 64-bit
/// arguments and results. (CpuSensor keeps its own handle for the CPU module.)</summary>
internal sealed class PawnIoModule : IDisposable
{
    private const string DevicePath = @"\\?\GLOBALROOT\Device\PawnIO";
    private const uint DeviceType = 41394u << 16;
    private const uint IoctlLoadBinary = DeviceType | (0x821 << 2);
    private const uint IoctlExecute = DeviceType | (0x841 << 2);
    private const int FunctionNameLength = 32;

    private readonly SafeFileHandle _handle;

    private PawnIoModule(SafeFileHandle handle) => _handle = handle;

    public static PawnIoModule? Load(string module, out string state)
    {
        var blobPath = Path.Combine(AppContext.BaseDirectory, "pawnio", module);
        if (!File.Exists(blobPath)) { state = $"{module} is missing next to the helper"; return null; }
        var handle = CreateFileW(DevicePath, 0xC0000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            state = error is 2 or 3 ? "PawnIO isn't installed" : $"couldn't open PawnIO ({new Win32Exception(error).Message})";
            return null;
        }
        var blob = File.ReadAllBytes(blobPath);
        if (!Ioctl(handle, IoctlLoadBinary, blob, [], out _))
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            state = $"PawnIO wouldn't load {module} ({new Win32Exception(error).Message})";
            return null;
        }
        state = "ok";
        return new PawnIoModule(handle);
    }

    /// <summary>Runs a module function; throws Win32Exception when PawnIO or the module refuses.</summary>
    public ulong[] Call(string function, ulong[] arguments, int results)
    {
        var input = new byte[FunctionNameLength + 8 * arguments.Length];
        Encoding.ASCII.GetBytes(function, 0, Math.Min(function.Length, FunctionNameLength - 1), input, 0);
        for (var i = 0; i < arguments.Length; i++) BitConverter.TryWriteBytes(input.AsSpan(FunctionNameLength + 8 * i), arguments[i]);
        var output = new byte[8 * results];
        if (!Ioctl(_handle, IoctlExecute, input, output, out var written) || written < output.Length)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"PawnIO {function} failed ({new Win32Exception(Marshal.GetLastPInvokeError()).Message})");
        var values = new ulong[results];
        for (var i = 0; i < results; i++) values[i] = BitConverter.ToUInt64(output, 8 * i);
        return values;
    }

    private static unsafe bool Ioctl(SafeFileHandle handle, uint code, byte[] input, byte[] output, out uint written)
    {
        fixed (byte* i = input, o = output)
            return DeviceIoControl(handle, code, i, (uint)input.Length, output.Length == 0 ? null : o, (uint)output.Length, out written, IntPtr.Zero);
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool DeviceIoControl(SafeFileHandle device, uint code, byte* input, uint inputSize, byte* output, uint outputSize, out uint written, IntPtr overlapped);
}
