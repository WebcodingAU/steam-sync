using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace SteamSync;

internal sealed class TrayApp : ApplicationContext
{
    private readonly AppConfig _config;
    private readonly SyncService _sync;
    private readonly PlayTracker _play;
    private readonly PcLoad _pcLoad;            // beta builds only
    private readonly CpuTempLog _cpuTempLog = new(); // beta builds only
    private readonly GameRelay _relay;          // menu shown in beta builds that carry the relay helper, or once set up
    private readonly ToolStripMenuItem _relayItem = new("Game relay");
    private readonly ToolStripMenuItem _pcLoadItem = new("PC load") { Visible = UpdateChannel.IsBetaBuild };
    private readonly ToolStripMenuItem _spotifyItem = new("Spotify") { Visible = UpdateChannel.IsBetaBuild };
    // Beta builds: the Spotify player. It lives in the Library window and keeps playing in the background after it closes.
    private readonly SpotifyPlayer? _spotify;
    private readonly Equalizer? _eq = Equalizer.Find(); // menu shown only when Equalizer APO is installed
    private readonly ToolStripMenuItem _eqItem = new("Equalizer");
    // The NVIDIA driver's Max Frame Rate (FrameCap); shown once the driver answers.
    // Case fans on the CPU temperature (the relay helper's CaseFans); shown when the helper is installed.
    private readonly ToolStripMenuItem _caseFansItem = new("Case fans")
    {
        Visible = false,
        ToolTipText = "The BIOS runs the case fans from the motherboard's temperature, so they stay slow while the CPU heats up in a "
            + "game. This makes them follow the CPU's temperature instead. From 80°C every fan runs at 100%, the CPU fan and pump too; "
            + "below that the CPU fan and pump stay with the BIOS.",
    };
    private readonly ToolStripMenuItem _capItem = new("Frame rate cap")
    {
        Visible = false,
        ToolTipText = "Caps every game's frame rate in the NVIDIA driver (the Control Panel's Max Frame Rate). A few frames under "
            + "the display's refresh rate keeps G-SYNC working and avoids V-Sync's extra lag. Stays set after the app closes.",
    };
    private readonly SynchronizationContext _ui;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _statusItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _lastSyncItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _syncNowItem = new("Sync now");
    private readonly ToolStripMenuItem _pairItem = new();
    private readonly ToolStripMenuItem _startupItem = new("Start with Windows") { CheckOnClick = true };
    private readonly ToolStripMenuItem _betaItem = new("Beta updates")
    {
        CheckOnClick = true,
        ToolTipText = "Get test versions before everyone else. Turning it off keeps this version until a newer stable one is out.",
    };
    private readonly ToolStripMenuItem _oldHelperItem = new("Remove old ping helper…")
    {
        ToolTipText = "Live ping was a test feature and is gone. This removes the small Windows service it used (asks for administrator rights).",
    };
    private readonly RegisteredWaitHandle _openWait;
    private readonly Updater _updater = new();
    private readonly ToolStripMenuItem _updateItem = new() { Visible = false };
    private SyncStatus _syncStatus = null!; // set by Render, from the constructor on
    private Icon? _progressIcon;            // the tray icon with the update's download progress drawn on it
    private string? _announced;             // the ready update the balloon has told about
    private LibraryWindow? _library;
    private readonly Dictionary<WatchSite, WatchWindow> _watch = [];
    private readonly GlobalHotkeys _hotkeys = new(); // Shift+F1 YouTube, Shift+F2 Twitch, from any app
    private readonly MouseShortcut _mouse;           // Ctrl+Shift+mouse side button: the Library
    private EqualizerWindow? _eqWindow;
    private readonly System.Windows.Forms.Timer _limiterWatch = new() { Interval = 30_000 };
    private readonly Dictionary<SyncState, Icon> _icons = new()
    {
        [SyncState.Synced] = TrayIcons.Create(),
        [SyncState.Syncing] = TrayIcons.Create(),
        [SyncState.Error] = TrayIcons.Create(Color.FromArgb(232, 52, 52)),
        [SyncState.NotPaired] = TrayIcons.Create(Color.FromArgb(150, 150, 150)),
        [SyncState.NotConfigured] = TrayIcons.Create(Color.FromArgb(150, 150, 150)),
    };

    public TrayApp(AppConfig config, bool background, WaitHandle openSignal, bool openLibrary)
    {
        _config = config;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _mouse = new MouseShortcut(() => _ui.Post(_ => ToggleLibrary(), null));
        _sync = new SyncService(config);
        _play = new PlayTracker(config);
        _sync.Scanned += _play.UpdateGames;
        _relay = new GameRelay(_play);
        _pcLoad = new PcLoad(config, _play, _relay);
        _relayItem.DropDownItems.Add("…"); // rebuilt each time it opens (BuildRelayMenu); this only shows the arrow
        _relayItem.DropDownOpening += (_, _) => BuildRelayMenu();
        _pcLoadItem.DropDownItems.Add("…"); // rebuilt each time it opens (BuildPcLoadMenu)
        _pcLoadItem.DropDownOpening += (_, _) => BuildPcLoadMenu();
        if (UpdateChannel.IsBetaBuild) _spotify = new SpotifyPlayer(config);
        _spotifyItem.DropDownItems.Add("…"); // rebuilt each time it opens (BuildSpotifyMenu)
        _spotifyItem.DropDownOpening += (_, _) => BuildSpotifyMenu();
        _eqItem.DropDownItems.Add("…"); // rebuilt each time it opens (BuildEqualizerMenu)
        _eqItem.DropDownOpening += (_, _) => BuildEqualizerMenu();
        _caseFansItem.DropDownItems.Add("…"); // rebuilt each time it opens (BuildCaseFansMenu)
        _caseFansItem.DropDownOpening += async (_, _) => await BuildCaseFansMenuAsync();
        _ = RelayClient.SendAsync(new JsonObject { ["cmd"] = "fans" }).ContinueWith(t => _ui.Post(_ => ShowCaseFans(t.Result), null), TaskScheduler.Default);
        _capItem.DropDownItems.Add("…"); // rebuilt each time it opens (BuildCapMenu)
        _capItem.DropDownOpening += (_, _) => BuildCapMenu();
        _ = Task.Run(FrameCap.Get).ContinueWith(t => _ui.Post(_ =>
        {
            _capItem.Visible = t.Result is not null;
            _capItem.Text = CapLabel(t.Result);
        }, null), TaskScheduler.Default);
        _eqItem.Visible = _eq is not null;
        if (_eq is not null)
        {
            // Moves config.txt on to this build's limiter, and keeps hold of its counts so they last between songs.
            try { _eq.RefreshLimiter(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Error("Updating the equalizer's limiter failed", ex); }
            _limiterWatch.Tick += (_, _) => Equalizer.ReadLimiterStats();
            _limiterWatch.Start();
        }

        _syncNowItem.Click += async (_, _) => await _sync.SyncNowAsync();
        _pairItem.Click += (_, _) => TogglePairing();
        _startupItem.Checked = StartWithWindows.IsEnabled;
        _startupItem.CheckedChanged += (_, _) => StartWithWindows.Set(_startupItem.Checked);
        _betaItem.Checked = UpdateChannel.IsBeta;
        _betaItem.CheckedChanged += (_, _) =>
        {
            UpdateChannel.Set(_betaItem.Checked);
            Log.Info($"Update channel set to {(_betaItem.Checked ? "beta" : "stable")}");
            _updater.CheckNow();
        };

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(
        [
            new ToolStripMenuItem("Open Library", null, (_, _) => OpenLibrary())
            {
                Font = new Font(menu.Font, FontStyle.Bold),
                ShortcutKeyDisplayString = _mouse.Active ? "Ctrl+Shift+Mouse side button" : null,
            },
            WatchItem("Open YouTube", WatchSite.YouTube, Keys.F1, "YouTube in its own window, with AdVoid blocking ads"),
            WatchItem("Open Twitch", WatchSite.Twitch, Keys.F2, "Twitch in its own window, with AdVoid skipping stream ads"),
            _spotifyItem,
            new ToolStripSeparator(),
            _statusItem,
            _lastSyncItem,
            new ToolStripSeparator(),
            _syncNowItem,
            _pairItem,
            _startupItem,
            _betaItem,
            _relayItem,
            _pcLoadItem,
            _capItem,
            _caseFansItem,
            _eqItem,
            _oldHelperItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem($"Open {new Uri(config.WebsiteUrl).Host} in browser", null, (_, _) => OpenUrl(config.WebsiteUrl)),
            new ToolStripMenuItem("Open log", null, (_, _) => OpenUrl(Log.FilePath)),
            new ToolStripSeparator(),
            _updateItem,
            new ToolStripMenuItem("Exit", null, (_, _) => ExitThread()),
        ]);
        _tray = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        _oldHelperItem.Click += async (_, _) => await RemoveOldHelperAsync();
        menu.Opening += (_, _) =>
        {
            _oldHelperItem.Visible = OldPingHelper.IsInstalled;
            _relayItem.Visible = GameRelay.IsSetUp || GameRelay.CanSetUp;
            if (_eq is not null) _eqItem.Text = EqualizerLabel(_eq.Read());
        };
        _oldHelperItem.Visible = OldPingHelper.IsInstalled;
        _relayItem.Visible = GameRelay.IsSetUp || GameRelay.CanSetUp;

        _updateItem.Click += async (_, _) =>
        {
            if (_updater.Ready is not null) RestartToUpdate(openLibrary: _library is not null);
            else await CheckForUpdatesAsync();
        };
        _updater.Changed += () => _ui.Post(_ => ShowUpdateState(), null);
        _tray.DoubleClick += (_, _) => OpenLibrary();
        _openWait = ThreadPool.RegisterWaitForSingleObject(openSignal, (_, _) => _ui.Post(_ => OpenLibrary(), null), null, Timeout.Infinite, executeOnlyOnce: false);

        _sync.StatusChanged += s => _ui.Post(_ => Render(s), null);
        Render(_sync.Status);
        ShowUpdateState();
        _sync.Start();
        _play.Start();
        _pcLoad.Start();
        _cpuTempLog.Start();
        _relay.Start();
        _updater.Start();

        StartWithWindows.RefreshPathIfEnabled();
        GameLauncher.Register(); // gamingenjoyer:// for the site's Play button, kept pointing at this exe

        if (_sync.Status.State == SyncState.NotConfigured)
            _tray.ShowBalloonTip(5000, AppInfo.Name, "Supabase settings are missing — see the README.", ToolTipIcon.Warning);
        else if (!_sync.IsPaired && !background)
            _ui.Post(_ => TogglePairing(), null);
        // Live ping is gone; a PC that installed its helper is told once per start how to remove it.
        else if (OldPingHelper.IsInstalled)
            _tray.ShowBalloonTip(6000, AppInfo.Name, "Live ping has been removed. Choose \"Remove old ping helper…\" in this menu to remove its Windows service (it asks for administrator rights).", ToolTipIcon.Info);

        if (openLibrary) _ui.Post(_ => OpenLibrary(), null);
    }

    /// <summary>Shows the library window, starting its browser engine only now; closing it shuts the engine down again.</summary>
    private void OpenLibrary()
    {
        if (_library is null || _library.IsDisposed)
        {
            _library = new LibraryWindow(_config, _updater, _play, _spotify);
            _library.FormClosed += (_, _) => _library = null;
            // The header's "Restart to update" button. Posted, so the window isn't closed from inside its own page's message.
            _library.RestartToUpdateClicked += () => _ui.Post(_ => RestartToUpdate(openLibrary: true), null);
            _library.Show();
        }
        else if (_library.WindowState == FormWindowState.Minimized)
        {
            _library.WindowState = FormWindowState.Normal;
        }
        _library.Activate();
    }

    // The helper's "fans" reply: the menu shows once the helper answers; its label says what the case fans follow.
    private void ShowCaseFans(JsonObject? reply)
    {
        _caseFansItem.Visible = reply is not null;
        var fans = reply?["fans"] as JsonObject;
        _caseFansItem.Text = fans is null ? "Case fans" : (string?)fans["mode"] == "cpu" ? "Case fans: follow the CPU" : "Case fans: BIOS";
    }

    private async Task BuildCaseFansMenuAsync()
    {
        var items = _caseFansItem.DropDownItems;
        items.Clear();
        items.Add(new ToolStripMenuItem("Checking…") { Enabled = false });
        var reply = await RelayClient.SendAsync(new JsonObject { ["cmd"] = "fans" });
        ShowCaseFans(reply);
        items.Clear();
        if (reply is null)
        {
            items.Add(new ToolStripMenuItem("The relay helper isn't answering") { Enabled = false });
            return;
        }
        if (reply["fans"] is not JsonObject fans)
        {
            // A helper from before fan control: the packaged one has it.
            items.Add(new ToolStripMenuItem("Add fan control (one administrator prompt)", null, async (_, _) =>
            {
                var problem = await GameRelay.InstallHelperAsync();
                if (!string.IsNullOrEmpty(problem)) _tray.ShowBalloonTip(5000, AppInfo.Name, problem, ToolTipIcon.Warning);
            }));
            return;
        }
        if ((bool?)fans["available"] != true)
        {
            items.Add(new ToolStripMenuItem($"Fan control isn't available: {fans["state"]}") { Enabled = false });
            // Helper 1.3.0 was installed without LpcIO.bin; the packaged helper (1.3.1+) copies it.
            if (_relay.HelperOutdated)
                items.Add(new ToolStripMenuItem("Update relay helper (one administrator prompt)", null, async (_, _) =>
                {
                    var problem = await GameRelay.InstallHelperAsync();
                    if (!string.IsNullOrEmpty(problem)) _tray.ShowBalloonTip(5000, AppInfo.Name, problem, ToolTipIcon.Warning);
                }));
            return;
        }
        var followsCpu = (string?)fans["mode"] == "cpu";
        items.Add(CaseFanChoice("Follow the CPU temperature", "cpu", followsCpu));
        items.Add(CaseFanChoice("BIOS controls them", "bios", !followsCpu));
        if (fans["error"] is { } error) items.Add(new ToolStripMenuItem($"Stopped: {error}") { Enabled = false });
        items.Add(new ToolStripSeparator());
        foreach (var header in fans["headers"] as JsonArray ?? [])
        {
            var who = (bool?)header!["full"] == true ? " (100%: CPU at 80°C)" : (bool?)header["driven"] == true ? " (following the CPU)" : " (BIOS)";
            items.Add(new ToolStripMenuItem($"{header["name"]}: {(int?)header["rpm"]:N0} rpm, {header["duty"]}%{who}") { Enabled = false });
        }
    }

    private ToolStripMenuItem CaseFanChoice(string text, string mode, bool chosen) => new(text, null, async (_, _) =>
    {
        var reply = await RelayClient.SendAsync(new JsonObject { ["cmd"] = "case_fans", ["mode"] = mode });
        if (reply is null || (bool?)reply["ok"] != true)
            _tray.ShowBalloonTip(5000, AppInfo.Name, $"Couldn't change the case fans: {reply?["error"] ?? "the relay helper isn't answering"}", ToolTipIcon.Warning);
        ShowCaseFans(reply);
    }) { Checked = chosen };

    private static string CapLabel(int? fps) => fps is > 0 ? $"Frame rate cap: {fps} fps" : "Frame rate cap: off";

    // Off, 5 frames under the fastest display's refresh rate (235 fps on a 240 Hz monitor: with frame generation, a 3-frame margin
    // still let a one-second stretch reach 240), 180 fps to give the CPU and
    // GPU less work (heavy games such as Death Stranding 2 run cooler), and any other value set in the NVIDIA Control
    // Panel, read fresh from the driver each time.
    private const int LighterCap = 180;
    private void BuildCapMenu()
    {
        var current = FrameCap.Get();
        _capItem.Text = CapLabel(current);
        var items = _capItem.DropDownItems;
        items.Clear();
        var hz = FrameCap.FastestDisplayHz();
        var underRefresh = hz > 30 ? hz - 5 : 0;
        items.Add(CapChoice("Off", 0, current));
        if (underRefresh > 0) items.Add(CapChoice($"{underRefresh} fps (5 under your {hz} Hz display)", underRefresh, current));
        if (LighterCap < underRefresh) items.Add(CapChoice($"{LighterCap} fps (less work, runs cooler)", LighterCap, current));
        if (current is > 0 && current != underRefresh && current != LighterCap)
            items.Add(CapChoice($"{current} fps (set in the NVIDIA Control Panel)", current.Value, current));
    }

    private ToolStripMenuItem CapChoice(string text, int fps, int? current) => new(text, null, (_, _) =>
    {
        if (!FrameCap.Set(fps))
            _tray.ShowBalloonTip(5000, AppInfo.Name, "Couldn't change the NVIDIA frame rate cap. The log says why.", ToolTipIcon.Warning);
        _capItem.Text = CapLabel(FrameCap.Get());
    }) { Checked = current == fps };

    /// <summary>The mouse shortcut: opens the Library from anywhere, or minimizes it when it's already the window in front.
    /// The hook's input doesn't give this app the right to come to the front, so it's brought there explicitly.</summary>
    private void ToggleLibrary()
    {
        if (_library is { IsDisposed: false } && Form.ActiveForm == _library && _library.WindowState != FormWindowState.Minimized)
        {
            _library.WindowState = FormWindowState.Minimized;
            return;
        }
        OpenLibrary();
        if (_library is not null) MouseShortcut.BringToFront(_library);
    }

    /// <summary>The menu item for a site's window, and its Shift+F-key shortcut (shown on the item when Windows gave it
    /// to us). The shortcut opens the window from anywhere, or minimizes it when it's already the window in front.</summary>
    private ToolStripMenuItem WatchItem(string text, WatchSite site, Keys key, string tip)
    {
        var item = new ToolStripMenuItem(text, null, (_, _) => OpenWatch(site)) { ToolTipText = tip };
        if (_hotkeys.RegisterShift(key, () => ToggleWatch(site))) item.ShortcutKeyDisplayString = "Shift+" + key;
        return item;
    }

    private void ToggleWatch(WatchSite site)
    {
        if (_watch.TryGetValue(site, out var window) && !window.IsDisposed && Form.ActiveForm == window
            && window.WindowState != FormWindowState.Minimized)
            window.WindowState = FormWindowState.Minimized;
        else
            OpenWatch(site);
    }

    /// <summary>Shows the site's window (one per site), starting its browser engine only now.</summary>
    private void OpenWatch(WatchSite site)
    {
        if (!_watch.TryGetValue(site, out var window) || window.IsDisposed)
        {
            window = new WatchWindow(site);
            _watch[site] = window;
            window.FormClosed += (_, _) => _watch.Remove(site);
            window.Show();
        }
        else if (window.WindowState == FormWindowState.Minimized)
        {
            window.WindowState = FormWindowState.Normal;
        }
        window.Activate();
    }

    private void Render(SyncStatus s)
    {
        _syncStatus = s;
        RenderTray();
        _statusItem.Text = s.Message;
        _lastSyncItem.Text = s.LastSuccess is { } t ? $"Last synced {t:HH:mm} ({s.GameCount} games)" : "Not synced yet";
        _syncNowItem.Enabled = _sync.IsPaired && s.State != SyncState.Syncing;
        _pairItem.Text = _sync.IsPaired ? "Unpair this PC" : "Pair this PC…";
        _pairItem.Enabled = s.State != SyncState.NotConfigured;
    }

    // The tray icon and its tooltip: the sync state, plus a progress bar along the icon's foot and a line with the
    // percentage while an update downloads.
    private void RenderTray()
    {
        var s = _syncStatus;
        // Synced reads as a green dot and the word; anything else says what's going on.
        var text = Truncate($"{AppInfo.Name} — {(s.State == SyncState.Synced && s.LastSuccess is not null ? "🟢 Synced" : s.Message)}", 100);
        var previous = _progressIcon;
        if (_updater.Downloading is not null)
        {
            _progressIcon = TrayIcons.WithProgress(_icons[s.State], _updater.Percent);
            _tray.Icon = _progressIcon;
            _tray.Text = $"{text}\nDownloading update… {_updater.Percent}%";
        }
        else
        {
            _progressIcon = null;
            _tray.Icon = _icons[s.State];
            _tray.Text = text;
        }
        previous?.Dispose(); // only once the tray holds the new one
    }

    // The menu's update item follows the updater, as in Simple LLM: "Check for updates", then "Checking for updates…" and
    // the download's progress while they run, then "Restart to update", which a balloon announces once. A copy that isn't
    // installed (a dev build) can't update, so it has none.
    private void ShowUpdateState()
    {
        RenderTray();
        _updateItem.Visible = _updater.IsInstalled;
        (_updateItem.Text, _updateItem.Enabled) = _updater switch
        {
            { Ready: { } ready } => ($"Restart to update to {ready}", true),
            { Downloading: { } version } => ($"Downloading update {version}… {_updater.Percent}%", false),
            { Checking: true } => ("Checking for updates…", false),
            _ => ("Check for updates", true),
        };
        if (_updater.Ready is not { } readyVersion || _announced == readyVersion) return;
        _announced = readyVersion;
        _tray.ShowBalloonTip(5000, AppInfo.Name, $"Version {readyVersion} is ready. It installs next time {AppInfo.Name} starts, "
            + "or use \"Restart to update\" in the Library window or this menu.", ToolTipIcon.Info);
    }

    /// <summary>"Check for updates": checks now, and says so when there's nothing new or the check failed.</summary>
    private async Task CheckForUpdatesAsync()
    {
        // On a worker thread: Velopack does some of its work before its first await.
        switch (await Task.Run(() => _updater.CheckAsync()))
        {
            case Updater.Outcome.UpToDate:
                _tray.ShowBalloonTip(4000, AppInfo.Name, $"{AppInfo.Name} {AppInfo.Version} is up to date.", ToolTipIcon.Info);
                break;
            case Updater.Outcome.Failed:
                _tray.ShowBalloonTip(5000, AppInfo.Name, $"Couldn't check for updates: {_updater.LastError}", ToolTipIcon.Warning);
                break;
            // Ready: ShowUpdateState's balloon says so. AlreadyChecking: the menu shows how that check is going.
        }
    }

    /// <summary>
    /// Installs the downloaded update and starts the new version, with the Library window open again if
    /// <paramref name="openLibrary"/>. The window closes first, so it keeps its size and place.
    /// </summary>
    private void RestartToUpdate(bool openLibrary)
    {
        if (_updater.Ready is null) return;
        _library?.Close();
        _tray.Visible = false; // gone at once, rather than left in the tray until the mouse passes over it
        try
        {
            _updater.RestartToUpdate(openLibrary);
        }
        catch (Exception ex)
        {
            Log.Error("Restart to update failed", ex);
            _tray.Visible = true;
            _tray.ShowBalloonTip(5000, AppInfo.Name, $"The update couldn't be installed: {ex.Message}", ToolTipIcon.Warning);
        }
    }

    private void TogglePairing()
    {
        if (_sync.IsPaired)
        {
            var answer = MessageBox.Show(
                "Stop syncing this PC? It will also need to be removed on the website to delete its data.",
                AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer == DialogResult.Yes) _sync.Unpair();
            return;
        }

        using var dialog = new PairDialog(_sync, _config.WebsiteUrl);
        if (dialog.ShowDialog() == DialogResult.OK)
        {
            if (!StartWithWindows.IsEnabled)
            {
                StartWithWindows.Set(true);
                _startupItem.Checked = true;
            }
            _tray.ShowBalloonTip(4000, AppInfo.Name, "Paired! Your installed Steam games will stay in sync.", ToolTipIcon.Info);
        }
        Render(_sync.Status);
    }

    private async Task RemoveOldHelperAsync()
    {
        _oldHelperItem.Enabled = false;
        try
        {
            var problem = await OldPingHelper.RemoveAsync();
            if (!string.IsNullOrEmpty(problem)) MessageBox.Show(problem, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else if (problem is null) _tray.ShowBalloonTip(4000, AppInfo.Name, "Old ping helper removed.", ToolTipIcon.Info);
        }
        finally
        {
            _oldHelperItem.Enabled = true;
            _oldHelperItem.Visible = OldPingHelper.IsInstalled;
        }
    }

    /// <summary>
    /// The Game relay submenu: the setup until it has run, then the relay's status, a tick per game (running games
    /// and every game with relay settings; ticked by default, untick to keep a game off the relay), Compare ping for
    /// the running game, relay.json for typed-in ranges, and replacing the relay's client config.
    /// </summary>
    private void BuildRelayMenu()
    {
        var items = _relayItem.DropDownItems;
        items.Clear();
        if (!GameRelay.IsSetUp)
        {
            items.Add(new ToolStripMenuItem("Set up game relay…", null, async (_, _) => await SetUpRelayAsync())
            {
                ToolTipText = "Pick your relay's WireGuard client config. Asks for administrator rights once, to install the relay helper.",
            });
            return;
        }

        items.Add(new ToolStripMenuItem(_relay.Status) { Enabled = false });
        if (_relay.HelperOutdated)
            items.Add(new ToolStripMenuItem("Update relay helper…", null, async (_, _) => await RelayAdminAsync(GameRelay.UpdateHelperAsync(), "Relay helper updated.")));
        if (_relay.Pending) items.Add(new ToolStripMenuItem("Changes apply when your game closes") { Enabled = false });
        items.Add(new ToolStripSeparator());
        var games = _relay.Games();
        if (games.Count == 0) items.Add(new ToolStripMenuItem("Every game goes through the relay; start one to see it here") { Enabled = false });
        else items.Add(new ToolStripMenuItem("Untick a game to keep it off the relay") { Enabled = false });
        foreach (var (key, name, enabled, ranges, running) in games)
        {
            var label = $"{name}{(running ? " (running)" : "")} — {(ranges == 0 ? "no servers learned yet" : $"{ranges} range{(ranges == 1 ? "" : "s")}")}";
            var item = new ToolStripMenuItem(label) { Checked = enabled, CheckOnClick = true };
            item.CheckedChanged += (_, _) => _relay.SetEnabled(key, name, item.Checked);
            items.Add(item);
        }
        items.Add(new ToolStripSeparator());
        var midGame = new ToolStripMenuItem("Switch mid-game (one brief disconnect)")
        {
            Checked = _relay.SwitchMidGame,
            CheckOnClick = true,
            ToolTipText = "A game server the relay hasn't seen before goes through it as soon as it's learned, like ExitLag: the game drops that "
                + "connection once and most games reconnect by themselves. Off: new servers go through the relay from the game's next launch.",
        };
        midGame.CheckedChanged += (_, _) => _relay.SetSwitchMidGame(midGame.Checked);
        items.Add(midGame);
        var backup = new ToolStripMenuItem("Use phone as backup (send every packet twice)")
        {
            Checked = _relay.Duplicate,
            CheckOnClick = true,
            Enabled = _relay.DuplicateAvailable || _relay.Duplicate,
            ToolTipText = _relay.DuplicateAvailable
                ? "Sends each relayed packet over every connection (Starlink and a USB-tethered phone), so a packet one drops still arrives. Only relayed game traffic uses mobile data."
                : "Your relay config has no packet duplication set up ([GamingEnjoyer] DuplicateEndpoint). Use \"Replace relay config…\" with a config that has it.",
        };
        backup.CheckedChanged += (_, _) => _relay.SetDuplicate(backup.Checked);
        items.Add(backup);
        if (_relay.Duplicate)
            foreach (var line in _relay.PathLines) items.Add(new ToolStripMenuItem("    " + line) { Enabled = false });
        items.Add(new ToolStripSeparator());
        items.Add(new ToolStripMenuItem("Compare ping (relay vs direct)", null, async (_, _) =>
        {
            var result = await _relay.CompareAsync();
            MessageBox.Show(result, $"{AppInfo.Name} — game relay", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }) { Enabled = _play.Running.Count > 0 });
        items.Add(new ToolStripMenuItem("Edit relay ranges (relay.json)", null, (_, _) => OpenUrl(GameRelay.SettingsFile))
        {
            Enabled = File.Exists(GameRelay.SettingsFile),
        });
        items.Add(new ToolStripMenuItem("Replace relay config…", null, async (_, _) =>
        {
            if (PickRelayConfig() is { } file)
                await RelayAdminAsync(GameRelay.SetUpAsync(file), "Relay config replaced. The relay helper restarted with it.");
        })
        {
            ToolTipText = "Pick a new WireGuard client config for the relay (to add packet duplication, say). Installs this app's relay helper with it, "
                + "asking for administrator rights once. Your games' relay settings are kept.",
        });
        items.Add(new ToolStripMenuItem("Remove game relay…", null, async (_, _) =>
        {
            if (MessageBox.Show(PawnIo.Enabled
                    ? "Remove the game relay from this PC? Its tunnel and the stored relay config are removed; the relay helper service stays, for the CPU temperature (asks for administrator rights)."
                    : "Remove the game relay from this PC? Its tunnel, the relay helper service and the stored relay config are removed (asks for administrator rights).",
                    AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                await RelayAdminAsync(GameRelay.RemoveAsync(), "Game relay removed.");
        }));
    }

    /// <summary>
    /// The Spotify submenu (beta builds): what the Spotify player shows as playing (here or on another Spotify Connect
    /// device), Play/Pause, Next and Previous, and showing it in the Library window. The player keeps running in the
    /// background after the Library window closes, so these work without it on screen.
    /// </summary>
    private void BuildSpotifyMenu()
    {
        var items = _spotifyItem.DropDownItems;
        items.Clear();
        if (_spotify?.Current is { } now)
        {
            items.Add(new ToolStripMenuItem($"♪ {Truncate(now.Title, 60)}") { Enabled = false });
            if (now.Artist.Length > 0) items.Add(new ToolStripMenuItem($"     {Truncate(now.Artist, 60)}") { Enabled = false });
            if (!now.Here && now.Device is { } device) items.Add(new ToolStripMenuItem($"     on {Truncate(device, 50)}") { Enabled = false });
            items.Add(new ToolStripSeparator());
            items.Add(new ToolStripMenuItem(now.Playing ? "Pause" : "Play", null, async (_, _) => await SpotifyAsync("toggle")));
            items.Add(new ToolStripMenuItem("Next", null, async (_, _) => await SpotifyAsync("next")));
            items.Add(new ToolStripMenuItem("Previous", null, async (_, _) => await SpotifyAsync("previous")));
            items.Add(new ToolStripSeparator());
        }
        else if (SpotifyAuth.HasStoredSignIn)
        {
            items.Add(new ToolStripMenuItem("Play", null, async (_, _) => await SpotifyAsync("toggle"))
            {
                ToolTipText = "Starts the Spotify player in the background and plays where you left off.",
            });
        }
        items.Add(new ToolStripMenuItem("Show Spotify", null, async (_, _) => await SpotifyAsync(null))
        {
            Font = new Font(_spotifyItem.Font, FontStyle.Bold),
            ToolTipText = "Opens the Library window with Spotify over the whole window. Collapse it to a player bar along the bottom.",
        });
    }

    /// <summary>Shows Spotify in the Library window (action null) or sends the player play/pause, next or previous.</summary>
    private async Task SpotifyAsync(string? action)
    {
        if (_spotify is null) return;
        if (action is not null) { await _spotify.CommandAsync(action); return; }
        OpenLibrary();
        if (_library is { } library) await library.ShowSpotifyAsync();
    }

    /// <summary>
    /// The PC load submenu (beta builds): the CPU temperature through PawnIO, off until the user turns it on. Turning it
    /// on asks first, then installs PawnIO with its own installer if it isn't there (PawnIo.EnableAsync). Above it, today's
    /// highest CPU temperature and the folder of daily temperature logs (CpuTempLog), whichever tool the reading comes from.
    /// </summary>
    private void BuildPcLoadMenu()
    {
        var items = _pcLoadItem.DropDownItems;
        items.Clear();
        if (PawnIo.Enabled)
        {
            items.Add(new ToolStripMenuItem($"CPU temperature: {PawnIo.Status}") { Enabled = false });
            AddCpuTempLogItems(items);
            items.Add(new ToolStripSeparator());
            items.Add(new ToolStripMenuItem("CPU temperature through PawnIO", null, (_, _) => PawnIo.Enabled = false)
            {
                Checked = true,
                ToolTipText = "Untick to stop reading it through PawnIO (MSI Afterburner's or HWiNFO's reading is used when one is running). PawnIO stays installed; remove it from Apps in Windows Settings.",
            });
            return;
        }
        if (AddCpuTempLogItems(items)) items.Add(new ToolStripSeparator());
        var installed = PawnIo.IsInstalled;
        items.Add(new ToolStripMenuItem(installed ? "CPU temperature through PawnIO…" : "CPU temperature (installs PawnIO)…", null,
            async (_, _) => await EnableCpuTemperatureAsync(installed))
        {
            ToolTipText = "Reads the CPU's temperature for the site's PC load with PawnIO, the Microsoft-signed sensor driver LibreHardwareMonitor and Fan Control use. "
                + "Without it, the temperature comes from MSI Afterburner or HWiNFO while one is running.",
        });
    }

    /// <summary>Today's highest CPU temperature and "Open temperature log", when there's one; true when anything was added.</summary>
    private bool AddCpuTempLogItems(ToolStripItemCollection items)
    {
        var count = items.Count;
        if (_cpuTempLog.TodaysPeak is { } peak)
            items.Add(new ToolStripMenuItem($"Today's highest: {peak.Celsius:0.0} °C at {peak.At:t}") { Enabled = false });
        if (Directory.Exists(CpuTempLog.Dir))
            items.Add(new ToolStripMenuItem("Open temperature log", null, (_, _) => OpenUrl(CpuTempLog.Dir))
            {
                ToolTipText = "A file a day: each minute's highest, average and lowest CPU temperature while Gaming Enjoyer runs. Kept for 90 days.",
            });
        return items.Count > count;
    }

    private async Task EnableCpuTemperatureAsync(bool installed)
    {
        const string helper = "Gaming Enjoyer's relay helper service does the reading; if it isn't installed or is out of date, Windows asks for administrator rights for that too.";
        var question = installed
            ? $"PawnIO is already installed on this PC. Read the CPU's temperature with it?\n\n{helper}"
            : "Read the CPU's temperature with PawnIO?\n\nPawnIO is a free, Microsoft-signed driver for reading hardware sensors (pawnio.eu), the one LibreHardwareMonitor and Fan Control use. "
              + $"Gaming Enjoyer downloads its official installer and runs it, and Windows asks for administrator rights.\n\n{helper}\n\nYou can remove PawnIO later from Apps in Windows Settings.";
        if (MessageBox.Show(question, $"{AppInfo.Name} — CPU temperature", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

        _pcLoadItem.Enabled = false;
        try
        {
            var problem = await PawnIo.EnableAsync();
            if (problem == "") return; // a UAC prompt was declined
            if (problem is not null) MessageBox.Show(problem, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else _tray.ShowBalloonTip(5000, AppInfo.Name, "CPU temperature on: it's read through PawnIO while a game runs.", ToolTipIcon.Info);
        }
        finally { _pcLoadItem.Enabled = true; }
    }

    // Switched on but installed on no connected device means nothing is heard (a big Windows update can remove it).
    private static string EqualizerLabel(Equalizer.EqState s) =>
        s.OtherApp ? "Equalizer (Peace)"
        : !s.On ? "Equalizer: off"
        : Equalizer.Devices().Count == 0 ? "Equalizer: not active on any device"
        : $"Equalizer: on — {s.Preset}";

    /// <summary>
    /// The Equalizer submenu: the on/off switch, a radio list of presets (picking one switches it on), importing Peace's
    /// current settings as a preset, and which connected devices Equalizer APO is installed on (where it's heard).
    /// </summary>
    private void BuildEqualizerMenu()
    {
        var eq = _eq!;
        var items = _eqItem.DropDownItems;
        items.Clear();
        eq.RestoreBuiltInPresets();
        eq.RefreshLimiter();
        var state = eq.Read();
        var presets = eq.Presets();
        // Off remembers its preset; the first switch-on falls back to the first preset, or to Peace's settings.
        var preset = state.Preset is { } p && presets.Contains(p) ? p : presets.FirstOrDefault();

        var on = new ToolStripMenuItem("On")
        {
            Checked = state.On && !state.OtherApp,
            Enabled = preset is not null || eq.CanImportPeace,
            Font = new Font(_eqItem.Font, FontStyle.Bold),
        };
        on.Click += (_, _) => EqualizerAction(() => eq.Set(!on.Checked, preset ?? eq.ImportPeace()));
        items.Add(on);
        if (state.OtherApp)
            items.Add(new ToolStripMenuItem("Peace is in control: switching on here takes over") { Enabled = false });
        else if (Equalizer.PeaceRunning)
            items.Add(new ToolStripMenuItem("Close Peace, or it can undo this") { Enabled = false });

        items.Add(new ToolStripSeparator());
        if (presets.Count == 0) items.Add(new ToolStripMenuItem("No presets yet") { Enabled = false });
        foreach (var name in presets)
            items.Add(new ToolStripMenuItem(name, null, (_, _) => EqualizerAction(() => eq.Set(true, name)))
            {
                Checked = !state.OtherApp && name == state.Preset,
                ToolTipText = state.On ? "Picking it again also picks up edits to its file" : "Switches the equalizer on with this preset",
            });

        items.Add(new ToolStripSeparator());
        items.Add(new ToolStripMenuItem("Show curve…", null, (_, _) =>
        {
            if (_eqWindow is null || _eqWindow.IsDisposed)
            {
                _eqWindow = new EqualizerWindow(eq);
                _eqWindow.FormClosed += (_, _) => _eqWindow = null;
                _eqWindow.Show();
            }
            if (_eqWindow.WindowState == FormWindowState.Minimized) _eqWindow.WindowState = FormWindowState.Normal;
            _eqWindow.Activate();
        })
        {
            ToolTipText = "What the equalizer does to each frequency, the values of its filters, and whether it's on.",
        });
        var clip = new ToolStripMenuItem("Prevent clipping") { Enabled = preset is not null && !state.OtherApp };
        void Clipping(string label, Equalizer.Clipping choice, string tip) =>
            clip.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) => EqualizerAction(() => eq.Set(state.On, preset!, choice)))
            {
                Checked = state.Clipping == choice,
                ToolTipText = tip,
            });
        Clipping("Only when needed", Equalizer.Clipping.Limiter, "Keeps full volume and turns down just the peaks that would clip, for a moment. Adds 2 ms of delay.");
        Clipping(state.Clipping == Equalizer.Clipping.Preamp && state.Preamp < 0 ? $"Always lower the volume ({state.Preamp:0.0} dB)" : "Always lower the volume",
            Equalizer.Clipping.Preamp, "Lowers everything by the preset's loudest boost. Worked out again each time a preset is picked.");
        Clipping("Off", Equalizer.Clipping.Off, "Loud sounds can distort where the preset boosts them.");
        if (state.Clipping == Equalizer.Clipping.Limiter)
        {
            clip.DropDownItems.Add(new ToolStripSeparator());
            clip.DropDownItems.Add(new ToolStripMenuItem(Equalizer.DescribeLimiter(Equalizer.ReadLimiterStats())) { Enabled = false });
        }
        items.Add(clip);
        if (eq.CanImportPeace)
            items.Add(new ToolStripMenuItem("Import Peace's current settings", null, (_, _) => EqualizerAction(() =>
            {
                var name = eq.ImportPeace();
                _tray.ShowBalloonTip(4000, AppInfo.Name, $"Peace's settings are now the preset \"{name}\".", ToolTipIcon.Info);
            }))
            {
                ToolTipText = "Saves what Peace is applying right now as a preset named after its selected configuration (replacing one of that name).",
            });
        items.Add(new ToolStripMenuItem("Open presets folder", null, (_, _) =>
        {
            Directory.CreateDirectory(eq.PresetDir);
            OpenUrl(eq.PresetDir);
        })
        {
            ToolTipText = "Each preset is an Equalizer APO config file (.txt). Add or edit them here.",
        });

        items.Add(new ToolStripSeparator());
        var devices = Equalizer.Devices();
        foreach (var device in devices) items.Add(new ToolStripMenuItem($"Heard on {device}") { Enabled = false });
        if (devices.Count == 0)
            items.Add(new ToolStripMenuItem("Not installed on any connected device…", null, (_, _) => eq.OpenDeviceSelector())
            {
                ToolTipText = "A big Windows update can remove Equalizer APO from your devices, or Windows may see your headphones' device as new (another USB port, say). Tick it in Equalizer APO's Device Selector and restart when asked.",
            });
    }

    private static void EqualizerAction(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Equalizer change failed", ex);
            MessageBox.Show($"The equalizer couldn't be changed: {ex.Message}", AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static string? PickRelayConfig()
    {
        using var pick = new OpenFileDialog
        {
            Title = "Your relay's WireGuard client config",
            Filter = "WireGuard config (*.conf)|*.conf|All files (*.*)|*.*",
        };
        return pick.ShowDialog() == DialogResult.OK ? pick.FileName : null;
    }

    private async Task SetUpRelayAsync()
    {
        if (PickRelayConfig() is not { } file) return;
        if (await RelayAdminAsync(GameRelay.SetUpAsync(file),"Game relay set up. Every game goes through it: the first time, a game disconnects once briefly while it switches over. Untick one in the Game relay menu to keep it off."))
            _relay.Start();
    }

    /// <summary>Waits for one of the relay's admin steps; shows what went wrong, or the balloon when it worked.</summary>
    private async Task<bool> RelayAdminAsync(Task<string?> step, string done)
    {
        _relayItem.Enabled = false;
        try
        {
            var problem = await step;
            if (problem == "") return false; // UAC prompt declined
            if (problem is not null)
            {
                MessageBox.Show(problem, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            _tray.ShowBalloonTip(5000, AppInfo.Name, done, ToolTipIcon.Info);
            return true;
        }
        finally { _relayItem.Enabled = true; }
    }

    private static void OpenUrl(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error($"Could not open {target}", ex); }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    protected override void ExitThreadCore()
    {
        _openWait.Unregister(null);
        _hotkeys.Dispose();
        _mouse.Dispose();
        _updater.Dispose();
        _library?.Close();
        _spotify?.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _pcLoad.Dispose();
        _cpuTempLog.Dispose();
        _relay.Dispose();
        _play.Dispose();
        _sync.Dispose();
        base.ExitThreadCore();
    }
}

/// <summary>
/// The tray icon is the app logo at the taskbar's icon size (picked from app.ico, so it isn't rescaled), with a
/// coloured dot in the corner when something needs attention. Syncing has no dot: it lasts seconds and would flicker.
/// </summary>
internal static class TrayIcons
{
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    public static Icon Create(Color? badge = null)
    {
        using var app = AppInfo.LoadIcon();
        var logo = new Icon(app, SystemInformation.SmallIconSize);
        if (badge is not { } color) return logo;

        using (logo)
        using (var bmp = logo.ToBitmap())
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float size = bmp.Width, dot = size * 0.5f, gap = Math.Max(1f, size / 12f);
                // Cut a transparent ring around the dot so it reads against the logo on light and dark taskbars.
                using (var cut = new GraphicsPath())
                {
                    cut.AddEllipse(size - dot - gap, size - dot - gap, dot + gap * 2, dot + gap * 2);
                    g.CompositingMode = CompositingMode.SourceCopy;
                    using var clear = new SolidBrush(Color.Transparent);
                    g.FillPath(clear, cut);
                    g.CompositingMode = CompositingMode.SourceOver;
                }
                using var fill = new SolidBrush(color);
                g.FillEllipse(fill, size - dot, size - dot, dot, dot);
            }
            var handle = bmp.GetHicon();
            try { return (Icon)Icon.FromHandle(handle).Clone(); }
            finally { DestroyIcon(handle); }
        }
    }

    /// <summary>
    /// <paramref name="icon"/> with a progress bar along its foot (an update downloading): green on a dark track, so it
    /// reads on light and dark taskbars.
    /// </summary>
    public static Icon WithProgress(Icon icon, int percent)
    {
        using var bmp = icon.ToBitmap();
        using (var g = Graphics.FromImage(bmp))
        {
            float size = bmp.Width, height = MathF.Max(3f, MathF.Round(size / 5f)), top = size - height;
            using var track = new SolidBrush(Color.FromArgb(235, 24, 26, 32));
            using var fill = new SolidBrush(Color.FromArgb(34, 197, 94));
            g.FillRectangle(track, 0, top, size, height);
            g.FillRectangle(fill, 0, top, size * Math.Clamp(percent, 0, 100) / 100f, height);
        }
        var handle = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }
}
