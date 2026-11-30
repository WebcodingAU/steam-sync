using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace RelayHelper;

/// <summary>
/// Case fans that follow the CPU's temperature. The BIOS drives the system fan headers from the motherboard's own
/// temperature, so they stay slow while the CPU heats up in a game; with this on, every system fan header that has a fan
/// (System fan 1-6, never the CPU fan or pump headers, which stay with the BIOS) follows <see cref="Curve"/> instead.
/// <para>
/// Once a second: the CPU temperature (CpuSensor) gives a target duty from the curve. The fans rise quickly (up to 20%
/// a second) and fall slowly (3% a second), so a brief spike doesn't make them surge and settle. Safety:
/// <list type="bullet">
/// <item>never below 35%</item>
/// <item>full speed when the temperature can't be read for 5 seconds</item>
/// <item>manual control is re-applied if the board takes it back (it can after sleep)</item>
/// <item>the BIOS gets each header back as it was when this is turned off, the service stops or Windows shuts down</item>
/// </list>
/// The choice is kept in the service's Parameters key (CaseFans = "cpu"), so it carries on after a restart.
/// </para>
/// </summary>
internal sealed class CaseFans : IDisposable
{
    public const string FollowCpu = "cpu", Bios = "bios";

    /// <summary>CPU °C → case fan duty %, straight lines between the points.</summary>
    public static readonly (double Celsius, int Duty)[] Curve = [(50, 40), (60, 50), (70, 65), (75, 80), (80, 100)];
    private const int Floor = 35, RisePerSecond = 20, FallPerSecond = 3;
    private const string ParametersKey = $@"SYSTEM\CurrentControlSet\Services\{Program.ServiceName}\Parameters";

    private readonly CpuSensor _cpu;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private FanChip? _chip;
    private string _chipState = "not opened yet";
    private DateTime _nextOpen = DateTime.MinValue;
    private string _mode;
    private readonly List<int> _driven = [];
    private double _duty = 100;
    private int _unread;
    private int _tick;
    private string? _lastError;

    public CaseFans(CpuSensor cpu)
    {
        _cpu = cpu;
        _mode = ReadSetting();
    }

    public void Start() => _ = Task.Run(() => Loop(_stop.Token));

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            lock (_gate)
            {
                try { Step(); }
                catch (Win32Exception ex) { Fail($"fan control stopped: {ex.Message}"); }
            }
            try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    // Called under _gate, once a second.
    private void Step()
    {
        if (_mode != FollowCpu || _stop.IsCancellationRequested) return;
        if (Chip() is not { } chip) return;

        if (_driven.Count == 0)
        {
            var fans = chip.Read();
            for (var fan = 2; fan < 8; fan++) if (fans[fan].Rpm > 0) _driven.Add(fan);
            if (_driven.Count == 0) { Fail("no case fans are connected to the system fan headers"); return; }
            _duty = fans[_driven[0]].Duty; // start from where the BIOS had them
            Log.Write($"Case fans: following the CPU temperature ({string.Join(", ", _driven.Select(f => FanChip.FanNames[f]))})");
        }

        var (celsius, _) = _cpu.Read();
        double target;
        if (celsius is { } c) { _unread = 0; target = Target(c); }
        else target = ++_unread >= 5 ? 100 : _duty;

        var next = target > _duty ? Math.Min(target, _duty + RisePerSecond) : Math.Max(target, _duty - FallPerSecond);
        next = Math.Max(next, Floor);
        var reassert = ++_tick % 10 == 0 && _driven.Any(f => !chip.IsManual(f));
        if ((int)Math.Round(next) != (int)Math.Round(_duty) || reassert || _tick == 1)
            foreach (var fan in _driven) chip.SetDuty(fan, (int)Math.Round(next));
        _duty = next;
    }

    public static double Target(double celsius)
    {
        if (celsius <= Curve[0].Celsius) return Curve[0].Duty;
        for (var i = 1; i < Curve.Length; i++)
        {
            if (celsius > Curve[i].Celsius) continue;
            var (c0, d0) = Curve[i - 1];
            var (c1, d1) = Curve[i];
            return d0 + (d1 - d0) * (celsius - c0) / (c1 - c0);
        }
        return 100;
    }

    private FanChip? Chip()
    {
        if (_chip is not null || DateTime.UtcNow < _nextOpen) return _chip;
        _nextOpen = DateTime.UtcNow.AddMinutes(1);
        _chip = FanChip.Open(out _chipState);
        if (_chip is null) Log.Write($"Case fans: {_chipState}");
        return _chip;
    }

    private void Fail(string why)
    {
        Log.Write($"Case fans: {why}; handing them back to the BIOS");
        _lastError = why;
        HandBack();
        _mode = Bios;
    }

    // Under _gate: every driven header back to the BIOS.
    private void HandBack()
    {
        foreach (var fan in _driven)
        {
            try { _chip?.Release(fan); } catch (Win32Exception) { }
        }
        _driven.Clear();
        _tick = 0;
    }

    /// <summary>"cpu" or "bios", from the tray. Kept for after a restart.</summary>
    public void SetMode(string mode, bool keep = true)
    {
        if (mode is not (FollowCpu or Bios)) throw new FormatException("mode must be \"cpu\" or \"bios\"");
        lock (_gate)
        {
            if (mode == Bios) HandBack();
            else { _lastError = null; _nextOpen = DateTime.MinValue; }
            _mode = mode;
            if (keep) try
            {
                using var key = Registry.LocalMachine.CreateSubKey(ParametersKey);
                key.SetValue("CaseFans", mode);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
            Log.Write($"Case fans: {(mode == Bios ? "back to the BIOS" : "follow the CPU temperature")}");
        }
    }

    /// <summary>For the tray's "fans" request: mode, the controller's state, and every header's speed.</summary>
    public JsonObject Status()
    {
        lock (_gate)
        {
            var chip = Chip();
            var headers = new JsonArray();
            if (chip is not null)
            {
                try
                {
                    var fans = chip.Read();
                    for (var fan = 0; fan < 8; fan++)
                    {
                        if (fans[fan].Rpm == 0 && fan > 1) continue;
                        headers.Add((JsonNode)new JsonObject
                        {
                            ["name"] = FanChip.FanNames[fan], ["rpm"] = fans[fan].Rpm, ["duty"] = fans[fan].Duty,
                            ["case"] = fan >= 2, ["driven"] = _driven.Contains(fan),
                        });
                    }
                }
                catch (Win32Exception ex) { _chipState = $"reading failed: {ex.Message}"; }
            }
            return new JsonObject
            {
                ["available"] = chip is not null,
                ["state"] = _chipState,
                ["mode"] = _mode,
                ["error"] = _lastError,
                ["headers"] = headers,
            };
        }
    }

    private static string ReadSetting()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ParametersKey);
            return key?.GetValue("CaseFans") as string == FollowCpu ? FollowCpu : Bios;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return Bios; }
    }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_gate)
        {
            HandBack();
            _chip?.Dispose();
            _chip = null;
        }
    }
}
