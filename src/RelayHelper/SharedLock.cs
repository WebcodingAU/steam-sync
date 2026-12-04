using System.Security.AccessControl;
using System.Security.Principal;

namespace RelayHelper;

/// <summary>
/// The global locks HWiNFO, LibreHardwareMonitor and others share so that two tools never interleave their hardware
/// accesses: "Access_ISABUS.HTP.Method" for the Super I/O (FanChip), "Access_PCI" for the AMD SMU mailbox (CpuSensor).
/// </summary>
internal static class SharedLock
{
    public const string IsaBus = @"Global\Access_ISABUS.HTP.Method";
    public const string Pci = @"Global\Access_PCI";

    /// <summary>Opened asking only for the right to wait on it and release it, which works whoever created it; created,
    /// when nobody has yet, so that everyone may do the same. (A plain new Mutex() from this service, running as SYSTEM,
    /// left one that no other program could open.)</summary>
    public static Mutex Open(string name)
    {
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

    /// <summary>Waits up to half a second; false when another tool held it all that time.</summary>
    public static bool Take(Mutex mutex)
    {
        try { return mutex.WaitOne(500); }
        catch (AbandonedMutexException) { return true; } // its last holder died; it's ours now
    }
}
