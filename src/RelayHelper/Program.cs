using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace RelayHelper;

/// <summary>
/// GamingEnjoyerRelay.exe: the Gaming Enjoyer relay helper.
/// <list type="bullet">
/// <item>(no arguments, started by Windows): the service. Creates the relay's WireGuard adapter (Tunnel) and takes
/// the tray app's commands on \\.\pipe\GamingEnjoyer.Relay (PipeServer): which game ranges go through it, up, down.</item>
/// <item><c>install [client.conf | --no-relay]</c> (as administrator): copies this exe, wireguard.dll and the PawnIO
/// modules to Program Files\Gaming Enjoyer, stores the relay's WireGuard client config (if given; else keeps the one
/// already stored; --no-relay deletes it) in %ProgramData%\GamingEnjoyer\relay, readable only by SYSTEM and
/// Administrators since it holds the private key, and installs or updates the service (LocalSystem: creating a network
/// adapter and opening PawnIO need it). With no config at all it runs for the CPU temperature only. The service's
/// Parameters key gets Relay = 1 or 0 so the tray app can tell the two apart without reading the config.</item>
/// <item><c>uninstall</c> (as administrator): stops and removes the service, its files and the stored config. PawnIO
/// itself stays: it's its own program (Apps in Settings), which other tools may use too.</item>
/// <item><c>console</c> (as administrator): runs the same thing in this window until Ctrl+C, for testing.</item>
/// <item><c>cpu-temp</c> (as administrator): prints the PawnIO CPU temperature a few times (with Tctl and each core on
/// AMD), for testing.</item>
/// <item><c>pm-table &lt;seconds&gt; &lt;out.csv&gt;</c> (as administrator, AMD): logs the SMU's PM table, for finding
/// a new table version's layout.</item>
/// </list>
/// The service's exe and wireguard.dll must stay in Program Files, which only administrators can change: a service
/// running files from a folder the user can write to would let any program the user runs swap them and run as SYSTEM.
/// </summary>
internal static class Program
{
    public const string ServiceName = "GamingEnjoyerRelay";
    private const string DisplayName = "Gaming Enjoyer relay helper";
    private const string Description = "Runs the Gaming Enjoyer game relay: a WireGuard tunnel to your own server that carries only the "
        + "game servers you switch on in the Gaming Enjoyer app. Also reads the CPU temperature through PawnIO when you turn that on.";
    private static readonly string[] Payload = ["GamingEnjoyerRelay.exe", "wireguard.dll", "wireguard-nt-LICENSE.txt",
        @"pawnio\AMDFamily17.bin", @"pawnio\IntelMSR.bin", @"pawnio\LpcIO.bin", @"pawnio\RyzenSMU.bin", @"pawnio\COPYING.txt", @"pawnio\README.txt"];

    public static string Version { get; } =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Gaming Enjoyer");
    public static string InstalledExe => Path.Combine(InstallDir, "GamingEnjoyerRelay.exe");
    public static string ConfigDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GamingEnjoyer", "relay");
    public static string ConfigFile => Path.Combine(ConfigDir, "relay.conf");

    private static int Main(string[] args)
    {
        switch (args.FirstOrDefault()?.ToLowerInvariant())
        {
            case null:
                if (ServiceHost.Run()) return 0;
                Console.Error.WriteLine("This is the Gaming Enjoyer relay helper service. Commands: install [client.conf], uninstall, console (as administrator).");
                return 2;
            case "install":
                return RequireAdmin() ?? Install(args.Length > 1 ? args[1] : null);
            case "uninstall":
                return RequireAdmin() ?? Uninstall();
            case "console":
                return RequireAdmin() ?? RunConsole();
            case "--version":
                Console.WriteLine(Version);
                return 0;
            case "cpu-temp":
                return RequireAdmin() ?? CpuTemp(args.Length > 1 && int.TryParse(args[1], out var n) ? Math.Clamp(n, 1, 3600) : 5);
            case "pm-table" when args.Length > 2 && int.TryParse(args[1], out var pmSeconds):
                return RequireAdmin() ?? PmTable(Math.Clamp(pmSeconds, 1, 600), args[2]);
            case "case-fans-test":
                return RequireAdmin() ?? CaseFansTest(args.Length > 1 && int.TryParse(args[1], out var s) ? Math.Clamp(s, 5, 600) : 30, args.Contains("--simulate"));
            case "fans":
                return RequireAdmin() ?? Fans(args.Length > 1 && int.TryParse(args[1], out var f) ? Math.Clamp(f, 1, 600) : 3);
            case "duplicate-test" when args.Length > 1:
                return DuplicateTest(args[1]);
            default:
                Console.Error.WriteLine($"Unknown command: {args[0]}");
                return 2;
        }
    }

    private static int? RequireAdmin()
    {
        if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return null;
        Console.Error.WriteLine("Run this as administrator.");
        return 5;
    }

    private static int RunConsole()
    {
        using var engine = new Engine();
        engine.Start();
        Console.WriteLine($"Relay helper {Version} running on \\\\.\\pipe\\{PipeServer.PipeName}. Ctrl+C to stop.");
        using var done = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
        done.Wait();
        return 0;
    }

    /// <summary>
    /// duplicate-test &lt;client.conf&gt; (no admin needed): runs the Duplicator for a few seconds with a stand-in for
    /// WireGuard that sends 5 numbered test packets, and prints which connections it used and what came back. The relay
    /// front-end passes them to WireGuard, which drops them (they aren't WireGuard packets), so no replies are expected.
    /// </summary>
    private static int DuplicateTest(string clientConfig)
    {
        var config = RelayConfig.Parse(File.ReadAllText(clientConfig));
        if (config.DuplicateEndpoint is null || config.DuplicateToken is null)
        {
            Console.Error.WriteLine("That config has no [GamingEnjoyer] DuplicateEndpoint.");
            return 2;
        }
        using var duplicator = new Duplicator(config.DuplicateEndpoint, config.DuplicateToken);
        duplicator.Start();
        using var wireGuard = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        for (var i = 1; i <= 5; i++)
        {
            var packet = System.Text.Encoding.ASCII.GetBytes($"ge-duplicate-test-{i}");
            wireGuard.Send(packet, packet.Length, duplicator.LocalEndPoint);
            Thread.Sleep(200);
        }
        Thread.Sleep(1000);
        foreach (var (name, phone, sent, received, _) in duplicator.Paths())
            Console.WriteLine($"{name}{(phone ? " (phone)" : "")}: sent {sent}, received {received}");
        return 0;
    }

    private static int CpuTemp(int count)
    {
        using var sensor = new CpuSensor();
        for (var i = 0; i < count; i++)
        {
            var r = sensor.Read();
            var detail = r.Tctl is { } t ? $", Tctl {t:0.0}" : "";
            if (r.Cores.Length > 0) detail += ", cores " + string.Join(" ", r.Cores.Select(c => $"{c:0.0}"));
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} {(r.Celsius is { } x ? $"{x:0.0} °C {r.Source}" : "no reading")}{detail} ({r.State})");
            Thread.Sleep(1000);
        }
        Console.WriteLine($"SMU: {sensor.SmuState}");
        return 0;
    }

    /// <summary>pm-table &lt;seconds&gt; &lt;out.csv&gt; (as administrator, AMD only): for finding which sensor another tool
    /// shows. Once a second it writes the time, Tctl, Tccd1-2 (SMN 0x59B08 + 4·n, Raphael's offset) and the SMU's whole PM
    /// table page as floats to a CSV. Only reads.</summary>
    private static int PmTable(int seconds, string outPath)
    {
        using var amd = PawnIoModule.Load("AMDFamily17.bin", out var amdState);
        using var smu = PawnIoModule.Load("RyzenSMU.bin", out var smuState);
        if (amd is null || smu is null) { Console.Error.WriteLine($"AMDFamily17: {amdState}; RyzenSMU: {smuState}"); return 1; }
        using var pci = SharedLock.Open(SharedLock.Pci);
        const int qwords = 512; // the module's limit: one page
        ulong[] Locked(Func<ulong[]> work)
        {
            if (!SharedLock.Take(pci)) throw new Win32Exception("the PCI lock stayed busy");
            try { return work(); } finally { pci.ReleaseMutex(); }
        }
        var resolved = Locked(() => smu.Call("ioctl_resolve_pm_table", [], 2));
        Console.WriteLine($"PM table version 0x{resolved[0]:X6} at 0x{resolved[1]:X}");
        using var csv = new StreamWriter(outPath);
        csv.WriteLine("time,tctl,tccd1,tccd2," + string.Join(",", Enumerable.Range(0, qwords * 2).Select(i => $"f{i}")));
        double? Ccd(int n)
        {
            var raw = (uint)amd.Call("ioctl_read_smn", [0x59B08UL + 4UL * (ulong)n], 1)[0];
            return (raw & 0x800) != 0 ? (raw & 0x7FF) * 0.125 - 49 : null;
        }
        for (var s = 0; s < seconds; s++)
        {
            var started = Environment.TickCount64;
            var raw = (uint)amd.Call("ioctl_read_smn", [0x59800UL], 1)[0];
            var tctl = (raw >> 21) * 0.125 - ((raw & 0x80000) != 0 || (raw & 0x30000) == 0x30000 ? 49 : 0);
            var table = Locked(() => { smu.Call("ioctl_update_pm_table", [], 0); return smu.Call("ioctl_read_pm_table", [], qwords); });
            var floats = table.SelectMany(q => new[] { BitConverter.UInt32BitsToSingle((uint)q), BitConverter.UInt32BitsToSingle((uint)(q >> 32)) });
            csv.WriteLine($"{DateTime.Now:HH:mm:ss.fff},{tctl:0.###},{Ccd(0):0.###},{Ccd(1):0.###}," + string.Join(",", floats.Select(f => float.IsFinite(f) ? f.ToString("0.####") : "")));
            csv.Flush();
            Thread.Sleep(Math.Max(0, 1000 - (int)(Environment.TickCount64 - started)));
        }
        Console.WriteLine($"Wrote {seconds} rows to {outPath}");
        return 0;
    }

    /// <summary>fans [seconds] (as administrator): finds the fan controller and prints each header's speed and duty with the
    /// CPU temperature, once a second. Only reads; nothing is changed.</summary>
    private static int Fans(int count)
    {
        using var chip = FanChip.Open(out var state);
        Console.WriteLine($"Fan controller: {state}");
        if (chip is null) return 1;
        using var sensor = new CpuSensor();
        for (var i = 0; i < count; i++)
        {
            var c = sensor.Read().Control;
            var fans = chip.Read();
            var line = string.Join(", ", fans.Select((f, n) => (f, n)).Where(x => x.f.Rpm > 0 || x.n < 2)
                .Select(x => $"{FanChip.FanNames[x.n]} {x.f.Rpm} rpm {x.f.Duty}%{(chip.IsManual(x.n) ? " (manual)" : "")}"));
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} CPU {(c is { } t ? $"{t:0.0} °C" : "?")}: {line}");
            Thread.Sleep(1000);
        }
        return 0;
    }

    /// <summary>case-fans-test [seconds] (as administrator): runs the case fans on the CPU temperature for that long,
    /// printing what they do every 2 seconds, then hands them back to the BIOS and prints that too. Nothing is kept.
    /// With --simulate the CPU "reads" 82 °C for the first half and 70 °C for the second, to try the all-fans rule.</summary>
    private static int CaseFansTest(int seconds, bool simulate)
    {
        using var cpu = new CpuSensor();
        var started = DateTime.UtcNow;
        var fans = new CaseFans(cpu, simulate ? () => (DateTime.UtcNow - started).TotalSeconds < seconds / 2.0 ? 82 : 70 : null);
        fans.SetMode(CaseFans.FollowCpu, keep: false);
        fans.Start();
        for (var t = 0; t < seconds; t += 2)
        {
            Thread.Sleep(2000);
            var shown = simulate ? ((DateTime.UtcNow - started).TotalSeconds < seconds / 2.0 ? "82 (simulated)" : "70 (simulated)") : $"{cpu.Read().Control:0.0}";
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} CPU {shown} °C: {Describe(fans.Status())}");
        }
        fans.Dispose();
        using var check = FanChip.Open(out _);
        var after = check?.Read();
        Console.WriteLine("Handed back to the BIOS: " + (check is null || after is null ? "couldn't check"
            : string.Join(", ", Enumerable.Range(0, 8).Where(f => after[f].Rpm > 0).Select(f => $"{FanChip.FanNames[f]} {after[f].Rpm} rpm {after[f].Duty}% manual={check.IsManual(f)}"))));
        return 0;

        static string Describe(System.Text.Json.Nodes.JsonObject status) =>
            $"mode {status["mode"]}, " + string.Join(", ", (status["headers"] as System.Text.Json.Nodes.JsonArray ?? [])
                .Select(h => $"{h!["name"]} {h["rpm"]} rpm {h["duty"]}%{((bool?)h["driven"] == true ? "*" : (bool?)h["full"] == true ? "!" : "")}")) + (status["error"] is { } e ? $" (error: {e})" : "");
    }

    private static int Install(string? clientConfig)
    {
        try
        {
            // Check the config before touching anything.
            string? config = null;
            var noRelay = clientConfig == "--no-relay";
            if (clientConfig is not null && !noRelay)
            {
                config = File.ReadAllText(clientConfig);
                RelayConfig.Parse(config); // throws with what's wrong
            }

            var exists = Sc("query", ServiceName) == 0;
            if (exists) StopService();

            Directory.CreateDirectory(InstallDir);
            var sourceDir = Path.GetDirectoryName(Environment.ProcessPath!)!;
            if (!string.Equals(Path.GetFullPath(sourceDir), Path.GetFullPath(InstallDir), StringComparison.OrdinalIgnoreCase))
            {
                foreach (var file in Payload)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(InstallDir, file))!);
                    // The old files can stay locked for a moment after the service stops.
                    for (var attempt = 1; ; attempt++)
                    {
                        try { File.Copy(Path.Combine(sourceDir, file), Path.Combine(InstallDir, file), overwrite: true); break; }
                        catch (IOException) when (attempt < 10) { Thread.Sleep(500); }
                    }
                }
            }

            if (config is not null)
            {
                var dir = Directory.CreateDirectory(ConfigDir);
                var acl = new DirectorySecurity();
                acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                    acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                dir.SetAccessControl(acl);
                File.WriteAllText(ConfigFile, config);
            }
            else if (noRelay && Directory.Exists(ConfigDir))
            {
                Directory.Delete(ConfigDir, recursive: true);
            }

            var binPath = $"\"{InstalledExe}\"";
            var code = exists
                ? Sc("config", ServiceName, "binPath=", binPath, "obj=", "LocalSystem", "start=", "auto", "DisplayName=", DisplayName)
                : Sc("create", ServiceName, "binPath=", binPath, "obj=", "LocalSystem", "start=", "auto", "DisplayName=", DisplayName);
            if (code != 0) throw new InvalidOperationException($"sc {(exists ? "config" : "create")} failed ({code})");

            Sc("description", ServiceName, Description);
            Sc("sidtype", ServiceName, "unrestricted");
            Sc("failure", ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/10000/restart/60000");
            var relay = File.Exists(ConfigFile);
            using (var parameters = Microsoft.Win32.Registry.LocalMachine.CreateSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}\Parameters"))
                parameters.SetValue("Relay", relay ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);

            code = Sc("start", ServiceName);
            if (code != 0 && code != 1056) throw new InvalidOperationException($"sc start failed ({code})"); // 1056: already running
            Console.WriteLine($"Installed {DisplayName} {Version}{(relay ? "" : " (CPU temperature only, no relay)")}.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Install failed: {ex.Message}");
            return 1;
        }
    }

    private static int Uninstall()
    {
        if (Sc("query", ServiceName) == 0)
        {
            StopService();
            var code = Sc("delete", ServiceName);
            if (code != 0) { Console.Error.WriteLine($"sc delete failed ({code})"); return 1; }
        }
        try
        {
            foreach (var file in Payload)
            {
                var path = Path.Combine(InstallDir, file);
                if (File.Exists(path)) File.Delete(path);
            }
            var modules = Path.Combine(InstallDir, "pawnio");
            if (Directory.Exists(modules) && !Directory.EnumerateFileSystemEntries(modules).Any()) Directory.Delete(modules);
            if (Directory.Exists(InstallDir) && !Directory.EnumerateFileSystemEntries(InstallDir).Any()) Directory.Delete(InstallDir);
            if (Directory.Exists(ConfigDir)) Directory.Delete(ConfigDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Removed the service, but not all its files: {ex.Message}");
        }
        Console.WriteLine($"Uninstalled {DisplayName}.");
        return 0;
    }

    private static void StopService()
    {
        Sc("stop", ServiceName);
        var until = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < until && !ScOutput("query", ServiceName).Contains("STOPPED")) Thread.Sleep(300);
    }

    private static int Sc(params string[] args) => Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), args, out _);

    private static string ScOutput(params string[] args)
    {
        Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), args, out var output);
        return output;
    }

    public static int Run(string exe, IEnumerable<string> args, out string output)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }
}

/// <summary>The tunnel plus the pipe, started and stopped together by the service or the console.</summary>
internal sealed class Engine : IDisposable
{
    private Tunnel? _tunnel;
    private PipeServer? _pipe;
    private CaseFans? _caseFans;

    public void Start()
    {
        // No relay config: installed for the CPU temperature only, so just the pipe.
        var config = File.Exists(Program.ConfigFile) ? RelayConfig.Parse(File.ReadAllText(Program.ConfigFile)) : null;
        if (config is not null)
        {
            _tunnel = new Tunnel(config);
            _tunnel.Start();
        }
        var cpu = new CpuSensor();
        _caseFans = new CaseFans(cpu);
        _caseFans.Start();
        _pipe = new PipeServer(_tunnel, config, cpu, _caseFans, Program.Version);
        _pipe.Start();
        Log.Write($"Started {Program.Version}{(config is null ? " (no relay config: CPU temperature only)" : "")}");
    }

    public void Dispose()
    {
        _pipe?.Dispose();
        _caseFans?.Dispose(); // the case fans go back to the BIOS
        _tunnel?.Dispose();
        Log.Write("Stopped");
    }
}

/// <summary>Messages go to the Windows Application event log (source: the service name).</summary>
internal static class Log
{
    public static unsafe void Write(string message)
    {
        try
        {
            Console.Error.WriteLine(message);
            var source = RegisterEventSourceW(null, Program.ServiceName);
            if (source == IntPtr.Zero) return;
            try
            {
                var text = Marshal.StringToHGlobalUni(message);
                try
                {
                    var strings = stackalloc IntPtr[1];
                    strings[0] = text;
                    ReportEventW(source, 4 /* EVENTLOG_INFORMATION_TYPE */, 0, 0, IntPtr.Zero, 1, 0, strings, IntPtr.Zero);
                }
                finally { Marshal.FreeHGlobal(text); }
            }
            finally { DeregisterEventSource(source); }
        }
        catch { }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterEventSourceW(string? server, string source);

    [DllImport("advapi32.dll")]
    private static extern unsafe bool ReportEventW(IntPtr log, ushort type, ushort category, uint eventId, IntPtr sid,
        ushort numStrings, uint dataSize, IntPtr* strings, IntPtr rawData);

    [DllImport("advapi32.dll")]
    private static extern bool DeregisterEventSource(IntPtr log);
}
