using System.Runtime.InteropServices;

namespace SteamSync;

/// <summary>
/// The frame rate cap: the NVIDIA driver's own "Max Frame Rate" (NVIDIA Control Panel → Manage 3D settings → Global
/// settings), read and set through NVAPI's driver settings (DRS). The driver holds every game to it. Nothing is
/// injected into the game, so anti-cheat has nothing to object to and no RivaTuner is needed. The setting lives in the
/// driver's profile store, so the cap stays after the app closes or the PC restarts, until it's changed back. A game
/// whose own NVIDIA profile sets a different Max Frame Rate keeps that one, as in the Control Panel.
/// Without an NVIDIA GPU and driver, <see cref="Get"/> returns null and the menu doesn't show.
/// </summary>
internal static class FrameCap
{
    private const uint MaxFrameRateId = 0x10835002;  // FRL_FPS_ID in NvApiDriverSettings.h; 0 = off
    private const int SettingNotFound = -160;        // NVAPI_SETTING_NOT_FOUND: never set, so off

    // NVDRS_SETTING_V1: version, a 2048-character name, five 32-bit fields, then two 4100-byte unions (the predefined
    // and the current value; a DWORD setting uses the first 4 bytes of each).
    private const int SettingSize = 12320;
    private const uint SettingVersion = SettingSize | (1 << 16);
    private const int IdOffset = 4100, TypeOffset = 4104, CurrentOffset = 8220;

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvInitialize();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvSession(out IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvSessionOp(IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvProfile(IntPtr session, out IntPtr profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvGetSetting(IntPtr session, IntPtr profile, uint id, IntPtr setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvSetSetting(IntPtr session, IntPtr profile, IntPtr setting);

    private static readonly object Gate = new();
    private static bool? _ready;

    private static T Function<T>(uint id) where T : Delegate
    {
        var pointer = QueryInterface(id);
        if (pointer == IntPtr.Zero) throw new EntryPointNotFoundException($"NVAPI function 0x{id:X8}");
        return Marshal.GetDelegateForFunctionPointer<T>(pointer);
    }

    private static bool Ready()
    {
        if (_ready is { } ready) return ready;
        try { _ready = Function<NvInitialize>(0x0150E828)() == 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { _ready = false; }
        return _ready.Value;
    }

    /// <summary>The cap in frames per second (0 = off), or null without an NVIDIA driver or if it can't be read.</summary>
    public static int? Get()
    {
        lock (Gate)
        {
            if (!Ready()) return null;
            return WithGlobalProfile((session, profile, setting) =>
            {
                var status = Function<NvGetSetting>(0x73BF8338)(session, profile, MaxFrameRateId, setting);
                if (status == SettingNotFound) return 0;
                if (status != 0) throw new NvApiException("reading the frame rate cap", status);
                return Marshal.ReadInt32(setting, CurrentOffset);
            }, save: false);
        }
    }

    /// <summary>Sets the cap (0 = off) in the driver's global settings. False, with the reason logged, if it couldn't.</summary>
    public static bool Set(int fps)
    {
        lock (Gate)
        {
            if (!Ready()) return false;
            var done = WithGlobalProfile((session, profile, setting) =>
            {
                Marshal.WriteInt32(setting, IdOffset, unchecked((int)MaxFrameRateId));
                Marshal.WriteInt32(setting, TypeOffset, 0); // NVDRS_DWORD_TYPE
                Marshal.WriteInt32(setting, CurrentOffset, fps);
                var status = Function<NvSetSetting>(0x577DD202)(session, profile, setting);
                if (status != 0) throw new NvApiException("setting the frame rate cap", status);
                return fps;
            }, save: true);
            if (done is not null) Log.Info(fps == 0 ? "Frame rate cap off (NVIDIA Max Frame Rate)" : $"Frame rate cap set to {fps} fps (NVIDIA Max Frame Rate)");
            return done is not null;
        }
    }

    // Opens a driver settings session on the current global profile (what the Control Panel's Global settings edit),
    // with a zeroed NVDRS_SETTING to work in, and saves the store afterwards when asked.
    private static int? WithGlobalProfile(Func<IntPtr, IntPtr, IntPtr, int> work, bool save)
    {
        var setting = Marshal.AllocHGlobal(SettingSize);
        var session = IntPtr.Zero;
        try
        {
            unsafe { new Span<byte>((void*)setting, SettingSize).Clear(); }
            Marshal.WriteInt32(setting, 0, unchecked((int)SettingVersion));
            Check(Function<NvSession>(0x0694D52E)(out session), "opening the driver settings");
            Check(Function<NvSessionOp>(0x375DBD6B)(session), "loading the driver settings");
            Check(Function<NvProfile>(0x617BFF9F)(session, out var profile), "finding the global profile");
            var result = work(session, profile, setting);
            if (save) Check(Function<NvSessionOp>(0xFCBC7E14)(session), "saving the driver settings");
            return result;
        }
        catch (Exception ex) when (ex is NvApiException or EntryPointNotFoundException)
        {
            Log.Error("Frame rate cap", ex);
            return null;
        }
        finally
        {
            if (session != IntPtr.Zero) Function<NvSessionOp>(0xDAD9CFF8)(session);
            Marshal.FreeHGlobal(setting);
        }
    }

    private static void Check(int status, string what)
    {
        if (status != 0) throw new NvApiException(what, status);
    }

    private sealed class NvApiException(string what, int status) : Exception($"NVAPI error {status} {what}");

    /// <summary>The highest refresh rate any display is running at now (the LG UltraGear's 240 Hz here), or 0.</summary>
    public static int FastestDisplayHz()
    {
        var fastest = 0;
        foreach (var screen in Screen.AllScreens)
        {
            var mode = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
            if (EnumDisplaySettings(screen.DeviceName, -1, ref mode)) fastest = Math.Max(fastest, mode.Frequency);
        }
        return fastest;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string device, int mode, ref DevMode devMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public short SpecVersion, DriverVersion, Size, DriverExtra;
        public int Fields, PositionX, PositionY, Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public short LogPixels;
        public int BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, Frequency;
        public int IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }
}
