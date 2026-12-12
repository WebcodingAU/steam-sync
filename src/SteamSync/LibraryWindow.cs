using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SteamSync;

/// <summary>
/// A single-purpose window for gamingenjoyer.com on the WebView2 (Edge) runtime that ships with Windows, built to stay
/// out of a game's way: one profile, no extensions or background services, Efficiency mode whenever it isn't the
/// active window, frozen while minimized, and every browser process gone once it is closed.
/// <para>
/// In beta builds, once the user has signed in to Spotify, a Spotify player bar runs along the bottom (SpotifyPlayer,
/// its own engine apart from the site's) and expands to the whole window. Closing the window hands the player back
/// to the tray app, which keeps it playing in the background.
/// </para>
/// </summary>
internal sealed class LibraryWindow : Form
{
    private static readonly string ProfileDir = Path.Combine(AppInfo.DataDir, "WebView2");
    private static readonly string BoundsFile = Path.Combine(AppInfo.DataDir, "window.json");

    // Chromium switches that only cost memory or network in a one-site window. Unknown switches are ignored.
    // The GPU stays on: turning it off measured ~100 MB lighter (218 vs 314 MB on the Library page) but made
    // scrolling noticeably laggy, and the 2-minute unload already frees everything while a game runs.
    private const string BrowserArguments =
        "--disable-background-networking --disable-component-update --disable-sync --disable-default-apps "
        + "--no-first-run --disable-features=Translate,OptimizationHints,MediaRouter,AutofillServerCommunication,"
        + "msSmartScreenProtection,msEdgeShoppingAssistant,msShowSearchInSidebar";

    // The launch links the site itself allows (is_allowed_launch_uri in gamingenjoyer). From the site they start the
    // game directly instead of WebView2's "open this app?" prompt.
    private static readonly HashSet<string> LaunchSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "battlenet", "blizzard", "goggalaxy", "uplay", "origin", "origin2", "com.epicgames.launcher",
        "amazon-games", "itch", "minecraft", "rockstar", "playnite", "heroic", "ea", "eagames", "riot-client",
        GameLauncher.Scheme, // games started by this app (GameLauncher), not through Steam
    };

    // Minimized this long, the browser engine is shut down entirely (freeing ~300 MB, e.g. for a game) and the page
    // reloads on restore. Shorter alt-tabs keep the frozen page and come back instantly.
    private static readonly TimeSpan UnloadAfter = TimeSpan.FromMinutes(2);

    private WebView2 _web;
    private readonly System.Windows.Forms.Timer _unloadTimer = new() { Interval = (int)UnloadAfter.TotalMilliseconds };
    private bool _unloaded;
    private Uri? _resumeAt;
    private readonly Uri _home;
    private readonly HashSet<string> _siteHosts;
    private bool _active;
    private bool? _efficient;
    private bool _fullScreen;
    private FormWindowState _stateBeforeFullScreen;
    private readonly SpotifyPlayer? _spotify;
    // The player fills the window, behind the site while the glass bar shows and in front when expanded. Behind (not
    // hidden) keeps its page counted as visible, so its timers aren't throttled and the bar stays up to date.
    private readonly Panel _spotifyPanel = new() { Dock = DockStyle.Fill, Visible = false, BackColor = Color.FromArgb(10, 12, 17) };
    // The title bar follows the site's light/dark switch (html[data-theme="light"] is light, anything else dark), and
    // starts as it was last time so it doesn't flash light before the page loads.
    private bool _dark;
    private const string ThemeScript = """
        (() => {
          const hosts = __HOSTS__;
          if (!window.chrome?.webview || window.top !== window || !hosts.includes(location.hostname.toLowerCase())) return;
          let last = null;
          const send = () => {
            const dark = document.documentElement.getAttribute("data-theme") !== "light";
            if (dark !== last) { last = dark; chrome.webview.postMessage({ type: "ge-theme", dark }); }
          };
          // <html> doesn't exist yet when this runs; the page sets data-theme in its <head>, before this event.
          document.addEventListener("DOMContentLoaded", () => {
            new MutationObserver(send).observe(document.documentElement, { attributes: true, attributeFilter: ["data-theme"] });
            send();
          });
        })();
        """;
    // The live stats in the site's header (Scripts/library-stats.js draws them; LiveStats measures), every 2 seconds
    // while the window isn't minimized.
    private static readonly Lazy<string> StatsScript = new(() =>
    {
        using var script = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("SteamSync.library-stats.js")!;
        return new StreamReader(script).ReadToEnd();
    });
    private readonly System.Windows.Forms.Timer _statsTimer = new() { Interval = 2000 };
    private LiveStats? _stats;

    private static readonly Lazy<string> GlassBarScript = new(() =>
    {
        using var script = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("SteamSync.glassbar.js")!;
        return new StreamReader(script).ReadToEnd();
    });

    // "Restart to update" in the site's header once an update has downloaded (Scripts/library-update.js), as Simple LLM
    // shows it in its toolbar. The click comes back as RestartToUpdateClicked; the tray app restarts.
    private static readonly Lazy<string> UpdateScript = new(() =>
    {
        using var script = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("SteamSync.library-update.js")!;
        return new StreamReader(script).ReadToEnd();
    });
    private readonly Updater _updater;
    private readonly PlayTracker _play; // the running game, whose disk the stats' READ and WRITE follow

    /// <summary>The header's "Restart to update" button was clicked (with an update ready).</summary>
    public event Action? RestartToUpdateClicked;

    public LibraryWindow(AppConfig config, Updater updater, PlayTracker play, SpotifyPlayer? spotify = null)
    {
        _updater = updater;
        _play = play;
        _updater.Changed += OnUpdaterChanged;
        FormClosed += (_, _) => _updater.Changed -= OnUpdaterChanged;
        _spotify = spotify;
        var site = new Uri(config.WebsiteUrl);
        _home = new Uri(site, "/library.php");
        var bare = site.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? site.Host[4..] : site.Host;
        _siteHosts = new(StringComparer.OrdinalIgnoreCase) { bare, "www." + bare };

        Text = AppInfo.Name;
        Icon = AppInfo.LoadIcon();
        BackColor = Color.FromArgb(10, 12, 17);
        MinimumSize = new Size(480, 360);
        StartPosition = FormStartPosition.Manual;
        LoadBounds();
        _web = NewWebView();
        Controls.Add(_spotifyPanel);
        Controls.Add(_web);
        _unloadTimer.Tick += (_, _) => UnloadIfStillMinimized();
        _statsTimer.Tick += (_, _) => SendStats();

        Load += async (_, _) =>
        {
            var site = InitAsync(_home);
            if (_spotify is { } player)
            {
                player.ExpandedChanged += LayOutSpotify;
                player.RunningChanged += LayOutSpotify;
                player.BarMessage += OnBarMessage;
                if (player.SignedIn || player.Running) await AttachSpotifyAsync();
            }
            await site;
        };
        Activated += (_, _) => { _active = true; UpdateEfficiency(); };
        Deactivate += (_, _) => { _active = false; UpdateEfficiency(); };
        Resize += async (_, _) => { UpdateEfficiency(); await OnResizedAsync(); };
        DpiChanged += (_, _) => LayOutSpotify();
        FormClosing += (_, _) =>
        {
            SaveBounds();
            if (_spotify is { } player)
            {
                player.ExpandedChanged -= LayOutSpotify;
                player.RunningChanged -= LayOutSpotify;
                player.BarMessage -= OnBarMessage;
                player.Detach(_spotifyPanel); // keeps playing in the background
            }
        };
    }

    /// <summary>Shows the Spotify player over the whole window (the tray's "Show Spotify").</summary>
    public async Task ShowSpotifyAsync()
    {
        if (_spotify is null) return;
        _spotify.SetExpanded(true);
        await AttachSpotifyAsync();
    }

    private async Task AttachSpotifyAsync()
    {
        _spotifyPanel.Visible = true;
        LayOutSpotify();
        await _spotify!.AttachAsync(_spotifyPanel);
        LayOutSpotify();
    }

    /// <summary>
    /// The whole window when expanded; otherwise the player sits behind the site and the site's page shows the glass
    /// bar (glassbar.js) along its bottom, so the library shows through it.
    /// </summary>
    private void LayOutSpotify()
    {
        if (InvokeRequired) { BeginInvoke(LayOutSpotify); return; }
        if (_spotify is null || IsDisposed) return;
        var shown = _spotify.Running || _spotify.SignedIn;
        _spotifyPanel.Visible = _spotify.Expanded || shown;
        if (_spotify.Expanded) _spotifyPanel.BringToFront();
        else _web.BringToFront();
        PostToSite(new JsonObject { ["kind"] = "visible", ["visible"] = shown });
    }

    private void OnBarMessage(string kind, string json)
    {
        if (InvokeRequired) { BeginInvoke(() => OnBarMessage(kind, json)); return; }
        PostToSite(kind == "toast"
            ? new JsonObject { ["kind"] = "toast", ["text"] = JsonNode.Parse(json) }
            : new JsonObject { ["kind"] = "bar", ["data"] = JsonNode.Parse(json) });
    }

    /// <summary>To the glass bar, only while the window shows the site (never Steam's sign-in pages).</summary>
    private void PostToSite(JsonObject message)
    {
        var core = _web.CoreWebView2;
        if (core is null || _spotify is null || !Uri.TryCreate(core.Source, UriKind.Absolute, out var page) || !_siteHosts.Contains(page.Host)) return;
        message["type"] = "ge-spotify";
        try { core.PostWebMessageAsJson(message.ToJsonString()); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
    }

    /// <summary>The glass bar's clicks: "ready" when a page loads, else a player action (SpotifyPlayer checks it).</summary>
    private async void OnSiteMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_spotify is null || !Uri.TryCreate(e.Source, UriKind.Absolute, out var source) || !_siteHosts.Contains(source.Host)) return;
        JsonObject? message;
        try { message = JsonNode.Parse(e.WebMessageAsJson) as JsonObject; }
        catch (JsonException) { return; }
        if (message is null || (string?)message["type"] != "ge-spotify" || (string?)message["action"] is not { } action) return;
        if (action == "ready")
        {
            LayOutSpotify();
            if (_spotify.Bar is { } bar) OnBarMessage("bar", bar);
            return;
        }
        double? value = message["value"] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
        if (action == "expand") await ShowSpotifyAsync();
        else await _spotify.BarCommandAsync(action, value);
    }

    /// <summary>The site's light/dark switch (ThemeScript): the title bar follows it.</summary>
    private void OnThemeMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!Uri.TryCreate(e.Source, UriKind.Absolute, out var source) || !_siteHosts.Contains(source.Host)) return;
        JsonObject? message;
        try { message = JsonNode.Parse(e.WebMessageAsJson) as JsonObject; }
        catch (JsonException) { return; }
        if (message is null || (string?)message["type"] != "ge-theme" || message["dark"] is not JsonValue v || !v.TryGetValue<bool>(out var dark)) return;
        _dark = dark;
        ApplyTitleBarTheme();
    }

    /// <summary>An update finished downloading: the page shows the button now (else on the next page load).</summary>
    private void OnUpdaterChanged()
    {
        if (_updater.Ready is null || !IsHandleCreated || IsDisposed) return;
        try { BeginInvoke(PostUpdateState); }
        catch (InvalidOperationException) { } // the window is closing
    }

    /// <summary>Tells the site's page (Scripts/library-update.js) which update is ready, if one is.</summary>
    private void PostUpdateState()
    {
        if (_updater.Ready is not { } version) return;
        var core = _web.CoreWebView2;
        if (core is null || !Uri.TryCreate(core.Source, UriKind.Absolute, out var page) || !_siteHosts.Contains(page.Host)) return;
        var message = new JsonObject { ["type"] = "ge-update", ["version"] = version, ["current"] = AppInfo.Version };
        try { core.PostWebMessageAsJson(message.ToJsonString()); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
    }

    /// <summary>The header's "Restart to update" button.</summary>
    private void OnUpdateMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!Uri.TryCreate(e.Source, UriKind.Absolute, out var source) || !_siteHosts.Contains(source.Host)) return;
        JsonObject? message;
        try { message = JsonNode.Parse(e.WebMessageAsJson) as JsonObject; }
        catch (JsonException) { return; }
        if (message is null || (string?)message["type"] != "ge-update" || (string?)message["action"] != "restart") return;
        if (_updater.Ready is not null) RestartToUpdateClicked?.Invoke();
    }

    private void ApplyTitleBarTheme()
    {
        if (!IsHandleCreated) return;
        var on = _dark ? 1 : 0;
        DwmSetWindowAttribute(Handle, DwmUseImmersiveDarkMode, ref on, sizeof(int));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTitleBarTheme();
    }

    private const int DwmUseImmersiveDarkMode = 20;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private WebView2 NewWebView()
    {
        var web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(10, 12, 17) };
        // F11 pressed inside the page reaches the WebView as an accelerator key, not the form's ProcessCmdKey.
        web.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.F11 || e.Modifiers != Keys.None) return;
            e.Handled = true;
            SetFullScreen(!_fullScreen);
        };
        return web;
    }

    private async Task InitAsync(Uri start)
    {
        try
        {
            var options = new CoreWebView2EnvironmentOptions(BrowserArguments) { AreBrowserExtensionsEnabled = false };
            var env = await CoreWebView2Environment.CreateAsync(null, ProfileDir, options);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            Log.Error("WebView2 runtime is not installed", ex);
            MessageBox.Show(this, "The Microsoft Edge WebView2 Runtime is needed to show your library.\n\n"
                + "It comes with Windows 11; on Windows 10 install it from microsoft.com/edge/webview2.",
                AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Close();
            return;
        }
        catch (Exception ex)
        {
            Log.Error("Library window could not start", ex);
            MessageBox.Show(this, $"The library window could not start: {ex.Message}", AppInfo.Name,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Close();
            return;
        }

        var core = _web.CoreWebView2;
        var settings = core.Settings;
        settings.IsStatusBarEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsReputationCheckingRequired = false; // SmartScreen look-ups; the window only shows one site
        settings.IsSwipeNavigationEnabled = false;
#if !DEBUG
        settings.AreDevToolsEnabled = false;
#endif

        core.NavigationStarting += OnNavigationStarting;
        core.NewWindowRequested += OnNewWindowRequested;
        core.LaunchingExternalUriScheme += OnLaunchingExternalUriScheme;
        core.DocumentTitleChanged += (_, _) => Text = string.IsNullOrWhiteSpace(core.DocumentTitle) ? AppInfo.Name : core.DocumentTitle;
        core.NavigationCompleted += (_, e) =>
        {
            if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                Log.Info($"Library page failed to load: {e.WebErrorStatus}");
        };
        core.ProcessFailed += OnProcessFailed;
        var hosts = JsonSerializer.Serialize(_siteHosts.Select(h => h.ToLowerInvariant()).ToArray());
        await core.AddScriptToExecuteOnDocumentCreatedAsync(ThemeScript.Replace("__HOSTS__", hosts));
        core.WebMessageReceived += OnThemeMessage;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(StatsScript.Value.Replace("__HOSTS__", hosts));
        _stats ??= new LiveStats(_play);
        _statsTimer.Start();
        core.NavigationCompleted += (_, _) => SendStats(); // a new page gets numbers at once, not in up to 2 seconds
        await core.AddScriptToExecuteOnDocumentCreatedAsync(UpdateScript.Value.Replace("__HOSTS__", hosts));
        core.WebMessageReceived += OnUpdateMessage;
        core.NavigationCompleted += (_, _) => PostUpdateState();
        if (_spotify is not null)
        {
            await core.AddScriptToExecuteOnDocumentCreatedAsync(GlassBarScript.Value.Replace("__HOSTS__", hosts));
            core.WebMessageReceived += OnSiteMessage;
        }
        // A page asking for fullscreen (a video's fullscreen button) gets the whole screen, as in Chrome.
        core.ContainsFullScreenElementChanged += (_, _) => SetFullScreen(core.ContainsFullScreenElement);
        core.Environment.ProcessInfosChanged += (_, _) => ApplyEfficiency();

        Log.Info($"Library window opened (WebView2 {core.Environment.BrowserVersionString})");
        core.Navigate(start.AbsoluteUri);
        _efficient = null; // focus may have changed while the engine started: apply the current state in full
        UpdateEfficiency();
    }

    /// <summary>The site and Steam's sign-in stay in the window; any other web page opens in the default browser.</summary>
    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return; // launch links and the like are handled by OnLaunchingExternalUriScheme
        if (IsInApp(uri)) return;
        e.Cancel = true;
        OpenExternally(uri.AbsoluteUri);
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true; // never a second browser window
        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && _siteHosts.Contains(uri.Host))
            _web.CoreWebView2.Navigate(uri.AbsoluteUri);
        else
            OpenExternally(e.Uri);
    }

    private void OnLaunchingExternalUriScheme(object? sender, CoreWebView2LaunchingExternalUriSchemeEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || !LaunchSchemes.Contains(uri.Scheme)) return;
        if (!Uri.TryCreate(e.InitiatingOrigin, UriKind.Absolute, out var origin) || !_siteHosts.Contains(origin.Host)) return;
        e.Cancel = true; // skip the prompt: the site only offers launch links it already allow-lists
        OpenExternally(e.Uri);
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        Log.Info($"Library window: WebView2 {e.ProcessFailedKind} ({e.Reason})");
        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            BeginInvoke(Close); // the whole engine is gone; opening the window again starts a fresh one
        else if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            _web.CoreWebView2?.Reload();
    }

    /// <summary>F11 toggles fullscreen, like Chrome. The WebView passes keys it doesn't use up to the form.</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F11)
        {
            SetFullScreen(!_fullScreen);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>Borderless and maximized covers the taskbar; leaving restores the window exactly as it was.</summary>
    private void SetFullScreen(bool on)
    {
        if (on == _fullScreen) return;
        _fullScreen = on;
        if (on)
        {
            _stateBeforeFullScreen = WindowState;
            WindowState = FormWindowState.Normal; // re-maximizing after the border change makes it cover the taskbar
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            WindowState = _stateBeforeFullScreen;
            // Leaving fullscreen with F11 while a video is fullscreen: tell the page too.
            if (_web.CoreWebView2?.ContainsFullScreenElement == true)
                _ = _web.CoreWebView2.ExecuteScriptAsync("document.exitFullscreen && document.exitFullscreen()");
        }
    }

    private bool IsInApp(Uri uri) =>
        _siteHosts.Contains(uri.Host)
        || uri.Host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath.StartsWith("/openid", StringComparison.OrdinalIgnoreCase)
        || uri.Host.Equals("login.steampowered.com", StringComparison.OrdinalIgnoreCase);

    private static void OpenExternally(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Could not open a link from the library window", ex); }
    }

    /// <summary>Minimized: freeze the page and trim its memory. Restored: wake it.</summary>
    private async Task OnResizedAsync()
    {
        if (WindowState == FormWindowState.Minimized)
        {
            if (!_unloaded && !_unloadTimer.Enabled) _unloadTimer.Start();
        }
        else
        {
            _unloadTimer.Stop();
            if (_unloaded)
            {
                // Bring the engine back on the page the window was showing.
                _unloaded = false;
                Controls.Add(_web);
                LayOutSpotify(); // the re-added site goes back under (or above) the Spotify bar
                await InitAsync(_resumeAt ?? _home);
                return;
            }
        }

        var core = _web.CoreWebView2;
        if (core is null) return;
        try
        {
            if (WindowState == FormWindowState.Minimized)
            {
                if (core.IsSuspended) return;
                _web.Visible = false; // suspending needs a hidden WebView
                core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                if (!await core.TrySuspendAsync())
                    Log.Info("Library window: the page declined to sleep (it may be playing media)");
            }
            else if (!_web.Visible)
            {
                _web.Visible = true; // the memory target follows activation, in UpdateEfficiency
                if (core.IsSuspended) core.Resume();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log.Error("Library window could not change its sleep state", ex);
        }
    }

    /// <summary>Minimized for <see cref="UnloadAfter"/>: shut the whole engine down so it costs no memory at all.</summary>
    private void SendStats()
    {
        if (_stats is null || WindowState == FormWindowState.Minimized || !Visible) return;
        var core = _web.CoreWebView2;
        if (core is null || !Uri.TryCreate(core.Source, UriKind.Absolute, out var page) || !_siteHosts.Contains(page.Host)) return;
        var sample = _stats.Sample();
        sample["type"] = "ge-stats";
        try { core.PostWebMessageAsJson(sample.ToJsonString()); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
    }

    private void UnloadIfStillMinimized()
    {
        _unloadTimer.Stop();
        if (_unloaded || WindowState != FormWindowState.Minimized || _web.CoreWebView2 is null) return;

        var source = _web.Source;
        _resumeAt = source is not null && IsInApp(source) ? source : _home;
        Controls.Remove(_web);
        _web.Dispose(); // the last WebView of the environment: its browser, GPU and renderer processes exit
        _web = NewWebView(); // not started until the window is restored
        _unloaded = true;
        Log.Info($"Library window unloaded after {UnloadAfter.TotalMinutes:0} minutes minimized; memory freed");
    }

    /// <summary>
    /// Efficiency mode whenever the window isn't the one being used. Minimized counts as not in use even though
    /// Windows can report a minimized window as active, which is why both are checked.
    /// </summary>
    private void UpdateEfficiency()
    {
        var on = !_active || WindowState == FormWindowState.Minimized;
        if (on == _efficient) return;
        _efficient = on;
        Efficiency.SetSelf(on); // the tray process hosts this window, so it idles whenever the window isn't in use
        ApplyEfficiency();
        // Low asks the engine to drop caches and decoded images it can rebuild, e.g. while a game has the screen.
        if (_web.CoreWebView2 is { } core)
            core.MemoryUsageTargetLevel = on ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
    }

    private void ApplyEfficiency()
    {
        var core = _web.CoreWebView2;
        if (core is null || _efficient is not { } on) return;
        try
        {
            foreach (var info in core.Environment.GetProcessInfos())
                Efficiency.Set(info.ProcessId, on);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // The engine is shutting down; nothing left to adjust.
        }
    }

    private void LoadBounds()
    {
        var bounds = new Rectangle(0, 0, 1280, 820);
        var maximized = false;
        try
        {
            if (File.Exists(BoundsFile) && JsonSerializer.Deserialize<SavedBounds>(File.ReadAllText(BoundsFile)) is { } saved)
            {
                bounds = new Rectangle(saved.X, saved.Y, Math.Max(saved.Width, 480), Math.Max(saved.Height, 360));
                maximized = saved.Maximized;
                _dark = saved.Dark;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }

        // Only reuse the saved spot if it's still on a connected screen; otherwise centre on the primary one.
        if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(bounds) && Rectangle.Intersect(s.WorkingArea, bounds).Width >= 200))
        {
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 820);
            bounds = new Rectangle(area.X + (area.Width - bounds.Width) / 2, area.Y + (area.Height - bounds.Height) / 2,
                Math.Min(bounds.Width, area.Width), Math.Min(bounds.Height, area.Height));
        }
        Bounds = bounds;
        if (maximized) WindowState = FormWindowState.Maximized;
    }

    private void SaveBounds()
    {
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        try
        {
            File.WriteAllText(BoundsFile, JsonSerializer.Serialize(new SavedBounds(b.X, b.Y, b.Width, b.Height, WindowState == FormWindowState.Maximized, _dark)));
        }
        catch (IOException) { }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        // Disposing the only WebView2 ends its browser, GPU and renderer processes, so a closed window costs nothing.
        _unloadTimer.Dispose();
        _statsTimer.Dispose();
        _stats?.Dispose();
        _web.Dispose();
        Efficiency.SetSelf(true);
        base.OnFormClosed(e);
    }

    private sealed record SavedBounds(int X, int Y, int Width, int Height, bool Maximized, bool Dark = false);
}
