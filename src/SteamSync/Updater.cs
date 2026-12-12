using Velopack;
using Velopack.Sources;

namespace SteamSync;

/// <summary>
/// Quiet self-updates from the public releases repo. A new version downloads in the background and installs the next
/// time the app starts (Velopack applies downloaded updates on startup); "Restart to update" (the tray menu, or the
/// button in the Library window's header) installs it straight away. While it downloads, the tray shows how far along it
/// is (<see cref="Downloading"/>, <see cref="Percent"/>). Only active in an installed copy, never in a dev build.
/// <para>
/// Two channels (<see cref="UpdateChannel"/>): stable reads releases.win.json from normal releases; beta reads
/// releases.beta.json from pre-releases, so a beta only ever reaches copies set to beta. Leaving beta never goes
/// back a version: the copy stays on its beta build until a stable release is newer.
/// </para>
/// </summary>
internal sealed class Updater : IDisposable
{
    private const string ReleasesRepo = "https://github.com/WebcodingAU/gaming-enjoyer-releases";
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(1); // after startup syncing has settled
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    private volatile UpdateManager _manager = CreateManager(); // replaced when the channel changes
    private readonly System.Threading.Timer _timer;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile UpdateInfo? _ready;

    /// <summary>
    /// Raised (on a worker thread) when a check starts or ends, a download starts or moves on a percent, or an update is
    /// ready.
    /// </summary>
    public event Action? Changed;

    /// <summary>How a check went, for the tray's "Check for updates".</summary>
    public enum Outcome { NotInstalled, AlreadyChecking, UpToDate, Ready, Failed }

    /// <summary>Asking the releases repo what's new now.</summary>
    public bool Checking { get; private set; }

    /// <summary>Why the last check failed (offline, GitHub's rate limit…), for people.</summary>
    public string? LastError { get; private set; }

    /// <summary>The version downloading now, or null.</summary>
    public string? Downloading { get; private set; }

    /// <summary>How far along <see cref="Downloading"/> is, 0–100.</summary>
    public int Percent { get; private set; }

    /// <summary>The downloaded version waiting for a restart, or null.</summary>
    public string? Ready => _ready?.TargetFullRelease.Version.ToString();

    public Updater() => _timer = new(_ => _ = CheckAsync());

    private static UpdateManager CreateManager()
    {
        var beta = UpdateChannel.IsBeta;
        return new UpdateManager(new GithubSource(ReleasesRepo, null, prerelease: beta),
            new UpdateOptions { ExplicitChannel = beta ? "beta" : "win" });
    }

    /// <summary>After the channel changes: read the new channel's feed now rather than in up to six hours.</summary>
    public void CheckNow()
    {
        _manager = CreateManager();
        if (_manager.IsInstalled) _ = CheckAsync();
    }

    public bool IsInstalled => _manager.IsInstalled;

    public void Start()
    {
        if (!_manager.IsInstalled)
        {
            Log.Info("Not running from an installed copy; automatic updates are off");
            return;
        }
        _timer.Change(FirstCheck, Interval);
    }

    /// <summary>
    /// Checks for a newer version and downloads it. The timer runs it every six hours and the tray's "Check for updates"
    /// on demand; one at a time, so a second call while one runs gets <see cref="Outcome.AlreadyChecking"/>.
    /// </summary>
    public async Task<Outcome> CheckAsync()
    {
        if (!_manager.IsInstalled) return Outcome.NotInstalled;
        if (!await _gate.WaitAsync(0)) return Outcome.AlreadyChecking;
        try
        {
            if (_ready is not null) return Outcome.Ready; // already downloaded; it installs on the next start
            Checking = true;
            Changed?.Invoke();
            Log.Info($"Checking for updates ({(UpdateChannel.IsBeta ? "beta" : "stable")} channel)");
            var update = await _manager.CheckForUpdatesAsync();
            Checking = false;
            if (update is null) return Outcome.UpToDate;

            var version = update.TargetFullRelease.Version.ToString();
            Log.Info($"Downloading update {version}");
            Downloading = version;
            Percent = 0;
            Changed?.Invoke();
            await _manager.DownloadUpdatesAsync(update, percent =>
            {
                percent = Math.Clamp(percent, 0, 100);
                if (percent == Percent) return;
                Percent = percent;
                Changed?.Invoke();
            });
            _ready = update;
            Log.Info($"Update {version} downloaded; it installs on the next start");
            return Outcome.Ready;
        }
        catch (Exception ex)
        {
            Log.Error("Update check failed", ex); // offline, rate-limited, etc.: the next check tries again
            LastError = ex.Message;
            return Outcome.Failed;
        }
        finally
        {
            Checking = false;
            Downloading = null;
            _gate.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Installs the downloaded update now and starts the new version in the background, with the Library window open
    /// again when <paramref name="openLibrary"/> (the restart came from its button). The app exits here.
    /// </summary>
    public void RestartToUpdate(bool openLibrary)
    {
        if (_ready is not { } ready) return;
        Log.Info($"Restarting to install update {ready.TargetFullRelease.Version}");
        _manager.ApplyUpdatesAndRestart(ready, openLibrary ? ["--background", "--open-library"] : ["--background"]);
    }

    public void Dispose()
    {
        _timer.Dispose();
        _gate.Dispose();
    }
}
