using System.Globalization;

namespace SteamSync;

/// <summary>
/// Beta builds only: a record of the CPU's temperature, so "how hot did it get today?" has an answer (nothing else kept
/// one: the PC load, the Library's live stats and the menu only show the reading now). While the app runs it reads
/// CpuTemperature (PawnIO through the relay helper, else MSI Afterburner or HWiNFO) once a second, and writes one line a
/// minute with that minute's highest, average and lowest, into a file a day in the app's data folder, local time:
/// <code>
/// cpu-temperature\2026-12-09.csv
///   time,max_c,avg_c,min_c
///   21:14,84.2,80.1,76.3
/// </code>
/// A minute with no reading has no line. The PC load menu shows today's highest (TodaysPeak); files older than
/// <see cref="KeepDays"/> days are deleted.
/// </summary>
internal sealed class CpuTempLog : IDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    private const int KeepDays = 90;
    private const string Header = "time,max_c,avg_c,min_c";
    public static readonly string Dir = Path.Combine(AppInfo.DataDir, "cpu-temperature");

    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();
    private DateTime _minute;                   // the minute being collected (local)
    private double _max, _min, _sum;
    private int _count;
    private DateTime _peakDay;                  // the day _peak belongs to (local date)
    private double? _peak;
    private DateTime _peakAt;
    private bool _writeFailed;
    private int _ticking;

    public CpuTempLog() => _timer = new(_ => Sample());

    public void Start()
    {
        if (!UpdateChannel.IsBetaBuild) return;
        lock (_gate)
        {
            LoadPeak(DateTime.Today);
            Prune(DateTime.Today);
        }
        _timer.Change(TimeSpan.FromSeconds(5), Tick);
    }

    /// <summary>Today's highest reading and when it was, or null when there's none yet today. From today's file after a
    /// restart, so the time is then to the minute.</summary>
    public (double Celsius, DateTime At)? TodaysPeak
    {
        get
        {
            lock (_gate) return _peak is { } p && _peakDay == DateTime.Today ? (p, _peakAt) : null;
        }
    }

    private void Sample()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try
        {
            var celsius = CpuTemperature.Read();
            var now = DateTime.Now;
            var minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Local);
            lock (_gate)
            {
                if (minute != _minute)
                {
                    Flush();
                    if (minute.Date != _minute.Date && _minute != default) Prune(minute.Date);
                    _minute = minute;
                }
                if (celsius is not { } c) return;
                if (_count == 0) _max = _min = c;
                else { _max = Math.Max(_max, c); _min = Math.Min(_min, c); }
                _sum += c;
                _count++;
                if (_peakDay != now.Date) { _peakDay = now.Date; _peak = null; }
                if (_peak is null || c > _peak) { _peak = c; _peakAt = now; }
            }
        }
        catch (Exception ex) { Log.Error("CPU temperature log: sampling failed", ex); }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    // Under _gate: the minute collected so far as a line in its day's file, then a fresh minute.
    private void Flush()
    {
        if (_count == 0) return;
        var file = FileFor(_minute.Date);
        var line = string.Create(CultureInfo.InvariantCulture, $"{_minute:HH:mm},{_max:0.0},{_sum / _count:0.0},{_min:0.0}");
        _count = 0;
        _sum = 0;
        try
        {
            Directory.CreateDirectory(Dir);
            var text = File.Exists(file) ? line + "\n" : $"{Header}\n{line}\n";
            File.AppendAllText(file, text);
            if (_writeFailed) Log.Info("CPU temperature log: writing again");
            _writeFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_writeFailed) Log.Error($"CPU temperature log: writing {file} failed", ex);
            _writeFailed = true;
        }
    }

    // Under _gate: the highest line in the day's file, for after a restart.
    private void LoadPeak(DateTime day)
    {
        var file = FileFor(day);
        if (!File.Exists(file)) return;
        try
        {
            foreach (var line in File.ReadLines(file))
            {
                var parts = line.Split(',');
                if (parts.Length < 2 || !TimeSpan.TryParseExact(parts[0], @"hh\:mm", CultureInfo.InvariantCulture, out var time)
                    || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var c)) continue;
                if (_peak is null || c > _peak) { _peak = c; _peakAt = day + time; _peakDay = day; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error($"CPU temperature log: reading {file} failed", ex);
        }
    }

    // Deletes day files older than KeepDays (only files named like one, so nothing else in the folder is touched).
    private static void Prune(DateTime today)
    {
        try
        {
            if (!Directory.Exists(Dir)) return;
            foreach (var file in Directory.EnumerateFiles(Dir, "????-??-??.csv"))
            {
                if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    && day < today.AddDays(-KeepDays))
                    File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("CPU temperature log: deleting old days failed", ex);
        }
    }

    private static string FileFor(DateTime day) => Path.Combine(Dir, $"{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.csv");

    /// <summary>Stops sampling and writes the minute collected so far.</summary>
    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate) Flush();
    }
}
