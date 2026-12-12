# Gaming Enjoyer (Steam Sync)

Windows tray app for gamingenjoyer.com. It reports which games are installed on this PC, so the
library's **Installed** flags keep themselves up to date, and opens the site's Library in a lightweight
window built to sit next to a running game. (The exe and data folder are still called SteamSync.)

Install: run `GamingEnjoyer-win-Setup.exe` from
[gaming-enjoyer-releases](https://github.com/WebcodingAU/gaming-enjoyer-releases/releases/latest).
It installs per user (no admin) to `%LocalAppData%\GamingEnjoyer`, adds a Start menu entry, installs the
WebView2 runtime if the PC lacks it, and updates itself.

## Library window

Tray → **Open Library** (or the Start menu entry, double-click the tray icon, or **Ctrl+Shift+mouse side button** from any
app: `MouseShortcut.cs`, a low-level mouse hook on its own top-priority thread; again minimizes it) opens gamingenjoyer.com
in a single-site window on the WebView2 (Edge) runtime that ships with Windows:

- Its own profile under `%LocalAppData%\SteamSync\WebView2`; sign in once.
- Play links launch games directly; other sites open in the default browser. **F11** is fullscreen.
- GPU on: software rendering measured ~100 MB lighter but made scrolling laggy, so it stays on.
- Not the active window → every process in Windows Efficiency mode, low-memory target.
- Minimized → page frozen; minimized for 2 minutes → the engine shuts down (back to ~30 MB) and the page
  reloads on restore. Closed → no browser processes at all.

Measured on the Library page (2026-10-14): ~310 MB open, ~30 MB unloaded, ~0% CPU when idle.

**Live stats in the header:** next to the Gaming Enjoyer logo, the Library window shows CPU and GPU use with their
temperatures, memory, the Windows drive's space, and how hard the running game's drive reads and writes, every 2 seconds
while the window is open (`LiveStats.cs` measures; `Scripts/library-stats.js` draws them, in the site's colours).
- The CPU temperature comes from PawnIO through the relay helper, MSI Afterburner or HWiNFO; the GPU's from NVIDIA's driver.
- **READ** and **WRITE** are the physical disk the running game is installed on, named in their labels (`G: READ`): the
  game whose window is in front, else the one last in front, else the newest; with no game running, the Windows drive.
  Windows' `PhysicalDisk(*)` counters, as in Task Manager, averaged over the 2 seconds.
- Their bars say whether the game is maxing the drive out: the speed as a share of the fastest that disk has been seen to
  read or write while the window was open (`%LOCALAPPDATA%\SteamSync\disk-peaks.json`, by drive letter, never under
  500 MB/s so an idle disk doesn't look maxed by its first file; a game loading or a big copy teaches it the disk's
  real speed). Grey when idle (under 1 MB/s), green, yellow from 70%, red from 90%. The tooltip has the numbers and Task
  Manager's "Active time".
- Bars turn orange from 70% and red from 90%, and temperatures from 75°C and 85°C.
- Where the header's buttons leave too little room, the GB figures go first, then READ and WRITE, then the whole panel.

## Releasing

**Beta channel.** `./release.ps1 -Channel beta` publishes `<Version>-beta.N` as a GitHub pre-release for the
`beta` channel only (`releases.beta.json`); copies on stable never see it. A copy follows beta when it was
installed from a beta (`GamingEnjoyer-beta-Setup.exe` on the pre-release) or when **Beta updates** is ticked in
the tray menu; unticking it keeps the current version until a newer stable one is out. Test a beta on your own
PC, then run `./release.ps1` (no `-Channel`) to release that version to everyone. The GitHub Actions build can
pack either channel (Run workflow → channel).

`./release.ps1` builds, packs (Velopack) and publishes `<Version>` from the csproj to the releases repo;
installed copies download it in the background and install it on their next start. They check a minute after starting
and every 6 hours, and **Check for updates** in the tray menu checks at once (a balloon says when it's up to date or the
check failed; the item reads "Checking for updates…" meanwhile). While it downloads, the tray icon
has a green progress bar along its foot, and its tooltip and menu show the percentage. Once it's ready, a balloon says
so, and an orange **Restart to update** button (the site's own orange) appears first among the buttons at the right of the Library window's
header (`Scripts/library-update.js`), as in Simple LLM; the tray menu has it too. From the Library window, the app
comes back with the Library open. `./release.ps1 -NoUpload` only builds the installer locally.
With `GAMING_ENJOYER_SIGN_THUMBPRINT` set to a code signing certificate's thumbprint, the release is
signed, and the script stops before uploading if the signature isn't valid.

## How it works

- Finds Steam via `HKCU\Software\Valve\Steam\SteamPath`, reads every library from
  `steamapps\libraryfolders.vdf`, and every installed game from
  `<library>\steamapps\appmanifest_<appid>.acf`. No drive crawling.
- Watches each library's `steamapps` folder; syncs ~10 s after a change (max 60 s
  during long downloads), plus every 30 minutes as a safety net.
- Sends the complete list to the `sync_device` Postgres function, which updates
  `steam_games.installed` (site owner) or `user_games.installed` (everyone else).
  Schema: `gamingenjoyer/sql/2026-10-14_steam_sync_devices.sql`.
- Holds only the Supabase **publishable** key (built in from `appsettings.json`) and
  its own device token, encrypted with DPAPI in `%LOCALAPPDATA%\SteamSync\device.bin`.

## Non-Steam games

Each sync also sends the non-Steam games on this PC as `p_nonsteam`. The site uses them to
keep the owner's `non_steam_games.installed` flags right, and lists installed games that
aren't in the library as suggestions on **Your PCs** (Add or Hide). Nothing is added automatically.

- **Steam shortcuts**: `userdata\<account>\config\shortcuts.vdf` (binary KeyValues). A shortcut
  is installed if its exe exists.
- **Xbox / Game Pass**: each drive's `.GamingRoot` names the Xbox folders; each game's
  `Content\MicrosoftGame.config` gives the package. A game counts as installed only once the
  package is registered for the current user, so half-finished downloads don't count.
- **Programs list** (Uninstall registry), allowlist only: Battle.net (`--uid=`), Ubisoft
  (`Uplay Install <id>`), EA (`__Installer\installerdata.xml`) and Battlestate games. Steam
  copies are skipped.
- Detections in the same folder become one game. A shortcut joins the launcher game whose
  folder holds its exe, or, if its exe is gone, an installed game with the same name.
- If any detector fails, that sync sends `p_nonsteam = null` and the server leaves non-Steam
  data alone. A partial list would untick games. The app tries once more about 10 s later, then
  waits for a watched file to change or for the 30-minute sync.
- `shortcuts.vdf` and the Xbox folders are watched. Registry-only installs are picked up by
  the 30-minute sync.
- If the server predates `p_nonsteam` (PostgREST `PGRST202`), the app retries without it and
  syncs Steam games only, checking again every hour.

## Play button for non-Steam games

The app registers `gamingenjoyer://` for the current user (`HKCU\Software\Classes\gamingenjoyer`, refreshed at
every start, removed on uninstall). The site's Play button links to `gamingenjoyer://play/<entity key>` for
non-Steam games that aren't in Steam, and Windows runs `SteamSync.exe --play <link>` (`GameLauncher.cs`):

- The PC is scanned again and the key must belong to an installed game that scan found. Nothing from the
  link is run or passed on, so a link on another site can at most start one of your installed games.
- Started the way its launcher starts it: Battle.net, Ubisoft and EA through their own links; Xbox and Game
  Pass through the game's `Content\gamelaunchhelper.exe` (else `shell:AppsFolder\<package family>!<app id>`);
  Battlestate by opening its launcher (the games
  need it to sign in); otherwise its Steam shortcut, if it has one.
- Problems (not installed here, no known way to start it) are shown in a message box.

## Play time and "Playing now"

`PlayTracker.cs` checks the running processes every second (only new processes are looked at). A game is running when a process's exe sits
inside its install folder (launchers and `gamelaunchhelper.exe` hand over to the real exe, so the launched
process isn't timed), or when it's a Java runtime the game's own process started (Minecraft); a process whose path is hidden (some anti-cheat-protected games) is matched by exe name
against the exes in each game folder. Crash reporters, updaters, installers and anti-cheat services don't count.

- A session is reported as running as soon as it's seen, and ends 2 seconds after the last process closes (back within a minute = the same session);
  runs under a minute don't count as play (one already reported is sent back with no length); sleep ends it.
- Starts and ends are sent at once, otherwise about once a minute, to `record_play_sessions`
  (`sql/2026-10-23_play_sessions.sql` in the website repo). Unsent ones wait in `play_sessions.json`.
- Steam games are reported too, but the site only uses them for "Playing now": Steam counts their time.
- Nothing is recorded before the PC is paired.

## Spotify player (beta builds only)

The Library window has a Spotify player (`Spotify/SpotifyPlayer.cs`). It's a Spotify Connect device called "Gaming
Enjoyer", built on Spotify's Web Playback SDK, so music plays from the app itself and the Spotify app can stay closed.
It needs Spotify Premium; that's Spotify's rule for the SDK.
- **Where it shows:** once you're signed in, a player bar runs along the bottom of the Library window. Its arrow (or a
  click on the song) expands it over the whole window: Home, Search, Liked Songs, your playlists, Queue. The arrow or
  Esc collapses it again. Play here moves playback over from another device. The tray's **Spotify → Show Spotify**
  opens the window expanded; sign-in starts from there.
- **The glass bar:** collapsed, the player's engine sits behind the site and the site's page draws the bar itself
  (`Spotify/glassbar.js`, added by `LibraryWindow` to the site's pages only, in a closed shadow root), so the library
  shows through it blurred. The player page reports what the bar shows (`bar`, `toast`) and the bar's clicks come back
  through the app; `SpotifyPlayer.BarCommandAsync` only passes on the actions the player's own bar has. Its down arrow
  minimises it to a round "Spotify" bubble in the bottom-left corner (green ring while playing); clicking the bubble
  brings the bar back. The choice is remembered in the site's localStorage (`ge_spotify_minimized`).
- **Hosting:** the page (`spotify.html`, embedded) is served from memory to its own WebView2 engine (profile
  `WebView2-Spotify`) as `https://spotify.gaming-enjoyer.invalid/`. It's a bare `CoreWebView2Controller` so it can
  move between windows. The SDK's Widevine DRM needs a secure page and WebView2's component updates; with
  `--disable-component-update` every song fails.
- **Closing the Library window** moves the player to a hidden window, so the music keeps playing. The tray menu then
  shows the song, with Play/Pause, Next and Previous, and the next Library window takes the player back. In the
  background and paused for 10 minutes, the engine shuts down. Its processes stay at normal priority (the rest of the
  app uses Efficiency mode), so audio doesn't stutter under a game.
- **Sign-in** (`SpotifyAuth.cs`) uses PKCE with the Spotify developer app's public Client ID (`SpotifyClientId` in
  `appsettings.json`; no secret). Spotify returns to `http://127.0.0.1:43819/spotify/callback`, which must be the
  app's redirect URI exactly: the dashboard rejects one without a port. The refresh token is DPAPI-encrypted in
  `spotify.bin`.
- **Spotify's Development Mode limits (February 2026):**
  - playlist songs come from `/playlists/{id}/items`, and only for playlists you own or collaborate on (others still
    play);
  - likes use `/me/library` with URIs;
  - search returns at most 10 per type and page;
  - artists have no top tracks;
  - at most five accounts can use the Client ID.

## YouTube and Twitch windows

**Open YouTube** and **Open Twitch** in the tray menu open the site in its own window (`WatchWindow.cs`; `WatchSite`
says what differs per site), for guides and streams on a second monitor without a browser open. **Shift+F1** and
**Shift+F2** do the same from any app (`GlobalHotkeys.cs`), and minimize the window when it's already in front; the menu
shows a shortcut only if Windows gave it to the app (another app may hold it). Each site has its own
WebView2 profile (`%LOCALAPPDATA%\SteamSync\WebView2-YouTube` / `WebView2-Twitch`, so its own sign-in), opens on the
second monitor the first time and then where it was left (`youtube-window.json` / `twitch-window.json`), and has
**Keep on top** in the title bar's menu (right-click the title bar). F11 is full screen. Only the site's own pages (and
Google's sign-in pages, for YouTube) open in it; other links go to the default browser. The page's scrollbar is
hidden. Closing a window ends its browser engine.

Ads are blocked by **AdVoid**, the user's own engine. It's developed in its own repo (`C:\Repos\advoid`) and copied
into `advoid/` here as a git subtree, so this repo builds on its own. `AdBlocker.cs` keeps EasyList and EasyPrivacy in
`%LOCALAPPDATA%\SteamSync\AdVoid` (fetched from their publishers, refreshed when 4 days old) and shares one engine
across windows. The window checks every request with it (`WebResourceRequested`), adds each page's element-hiding CSS,
and runs AdVoid's YouTube script, which removes the video ads YouTube schedules inside the video's own data.

Twitch splices its ads into the live stream's playlist instead, so the Twitch window answers the player's playlist
requests itself through AdVoid's `TwitchAds` (`AdBlocker.Twitch`): during an ad break the player gets the same quality
from Twitch's ad-free `embed` copy of the stream (then `popout`, then the 360p `autoplay`), or the ad cut out if every
copy has it. A break lasts about a minute (the ad, then its segments scrolling out of the playlist); the log notes each
one. The title shows how many requests were blocked and ad breaks skipped. While a window is open the tray process
stays out of Efficiency mode (`Efficiency.Held`), because the request checks run on its UI thread.

The YouTube window also shows **dislike counts** on watch pages, next to the dislike button, as YouTube did
before 2021 (`Scripts/youtube-dislikes.js` asks the app, `YouTubeDislikes.cs` fetches). The numbers are Return YouTube
Dislike's estimates (returnyoutubedislike.com, credited in the count's tooltip), cached 10 minutes and kept within its
API limits (100 calls a minute, 10,000 a day).

`tools/WatchCheck` drives these windows for AdVoid's nightly check (`advoid/tools/nightly-check.ps1`).
- `WatchCheck youtube [seconds]` plays a few popular videos. `WatchCheck twitch <channel> [seconds]` plays a stream.
- It watches for an ad on screen, a stall or a black picture, and prints a JSON report.
- It is muted and keeps its data in `%LOCALAPPDATA%\GamingEnjoyer-WatchCheck`: the app reads `GAMING_ENJOYER_DATA_DIR`
  for this, so the check never shares the installed app's profiles or log.

## PC load (beta builds only)

While a game runs, a beta build (a version with `-beta` in it) sends the PC's load once a second (`PcLoad.cs`,
`SystemStats.cs`): CPU and its speed, GPU (busiest engine) and its clock (NVIDIA only, via nvml.dll), memory load and use,
an approximate responsiveness and the game's own CPU,
the numbers Process Lasso graphs, plus the game's FPS (`fps`) when RivaTuner Statistics Server (MSI Afterburner) runs
and hooks the game: read from its shared memory, no admin needed, `null` otherwise. It goes through `report_live_ping` (the live ping table) as a sample with a
`system` object and `method` `pc_load`, and `null` when the game stops. Stable builds never start it.
`SteamSync.exe --system-stats out.jsonl [seconds] [pid...]` writes the samples without sending them.

The GPU's temperature (`system.gpu_temp_c`) comes from NVIDIA's driver. The CPU's (`system.cpu_temp_c`, one decimal,
`null` when nothing has it) comes from, in order: PawnIO, MSI Afterburner's shared memory, HWiNFO's shared memory.
PawnIO is opt-in: **PC load → CPU temperature (installs PawnIO)…** in the tray asks first, then downloads PawnIO's
official installer from its GitHub releases, runs it only if its SHA-256 matches the pin in `PawnIo.cs`, and lets it
ask for administrator rights itself. PawnIO is GPL-2.0, so the app never ships it. The relay helper does the reading
(`CpuSensor.cs`), because PawnIO's device is open to administrators only. It loads PawnIO's signed `AMDFamily17.bin`
(Zen: Tctl/Tdie) or `IntelMSR.bin` (CPU Package), and on Ryzen 7000 also `RyzenSMU.bin`. That one reads the SMU's PM
table, whose own thermal value is what Ryzen Master shows as **CPU Temperature**, so on a known table version that is
the reading. On a 7800X3D, Tctl runs 4–9 °C above it and the hottest core 2–7 °C below. Any other table version
falls back to Tctl. Each core's temperature and Tctl go over the pipe too. The modules are LGPL-2.1: they're fetched
at build time with a pinned hash and shipped with their licence. The tray app asks the helper over its pipe
(`sensors`). Without a relay, the helper is installed for this alone (`install` with no config; `Relay = 0` in its
service's `Parameters` key).
`GamingEnjoyerRelay.exe cpu-temp [n]` (as administrator) prints the reading. `pm-table <seconds> <out.csv>` logs the
whole PM table, for mapping a new table version against Ryzen Master (add it to `Layouts` in `CpuSensor.cs`).

A beta build also keeps a record of the CPU temperature (`CpuTempLog.cs`), whether or not a game runs. It reads it once a
second while the app runs and writes one line a minute (that minute's highest, average and lowest) to a file a day,
`%LOCALAPPDATA%\SteamSync\cpu-temperature\yyyy-MM-dd.csv`, local time, kept for 90 days. **PC load** in the tray shows
today's highest and opens the folder.

## Frame rate cap

Tray → **Frame rate cap** sets the NVIDIA driver's own **Max Frame Rate**: the Control Panel's Manage 3D settings →
Global settings value, which holds every game to it (`FrameCap.cs`, through NVAPI's driver settings).
- The choices are **Off**, **180 fps** (less work for the CPU and GPU, so heavy games run cooler), and 5 frames under the
  fastest display's refresh rate (235 fps on a 240 Hz monitor; with frame generation a 3-frame margin still let a one-second stretch reach 240). The last one keeps
  G-SYNC working and avoids V-Sync's extra lag. A value set in the Control Panel shows as a third choice.
- Nothing is injected into the game, so anti-cheat has nothing to object to and RivaTuner isn't needed.
- It needs no administrator rights. It stays set after the app closes or the PC restarts, until it's changed back.
- A game whose own NVIDIA profile sets a different Max Frame Rate keeps that one, as in the Control Panel.
- The menu shows only with an NVIDIA GPU and driver.

## Case fans

Tray → **Case fans** → **Follow the CPU temperature** makes the case fans speed up when the CPU heats up. The BIOS
drives them from the motherboard's temperature, so they stay slow in a game. The relay helper does it (`CaseFans.cs`,
`FanChip.cs`), because the fan controller needs administrator rights: it reaches the Nuvoton NCT6687D on MSI boards up
to the 600 series through PawnIO's LpcIO module.
- Every system fan header with a fan follows the curve: 40% up to 50°C, 50% at 60°C, 65% at 70°C, 80% at 75°C, and
  100% from 80°C. The CPU fan and pump headers stay with the BIOS, except that from 80°C they run at 100% too, until
  the CPU is back under 76°C.
- On AMD the curve follows Tctl, not the temperature the app shows. Tctl runs a few degrees higher, so the fans err on
  the cool side.
- The fans rise quickly (20% a second) and fall slowly (3% a second). They never go below 35%, and run at full speed if
  the CPU temperature can't be read for 5 seconds.
- Manual control is re-applied if the board takes it back after sleep.
- **BIOS controls them**, stopping the helper, or Windows shutting down hands every header back exactly as the BIOS
  had it. The choice is kept, so the helper resumes it at startup.
- An older helper shows **Add fan control**, which installs the packaged one (one UAC prompt).
- `GamingEnjoyerRelay fans [seconds]` (as administrator) only reads each header's speed and duty.
  `case-fans-test [seconds]` runs the curve for that long, then hands the fans back.

## Old ping helper

Live ping (0.4.0-beta.6 to beta.17) has been removed. Its ping helper was a Windows service in
`C:\Program Files\Gaming Enjoyer\`, which uninstalling the app doesn't remove. On a PC that still has it, the tray
menu shows **Remove old ping helper…** (`OldPingHelper.cs`): it runs the helper's own `uninstall` from a temporary
copy, with one UAC prompt.

## Pairing

1. On gamingenjoyer.com, sign in with Steam → **Settings** → **Your PCs** → **Get a pairing code**.
2. Tray icon → **Pair this PC…** → enter the code.

Pairing turns on **Start with Windows** (`HKCU\...\Run`); toggle it from the tray menu.

## Build

```
dotnet build src/SteamSync
dotnet publish src/SteamSync -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

AdVoid lives in `advoid/` as a git subtree of `C:\Repos\advoid`. After changing AdVoid there, bring the changes in
with `git subtree pull --prefix=advoid C:/Repos/advoid main`; after changing `advoid/` here, send them back with
`git subtree push --prefix=advoid C:/Repos/advoid from-gaming-enjoyer` and merge that branch there.

The equalizer's limiter (`src/SteamSync/limiter/limiter.c`, the "Only when needed" choice under **Prevent clipping**) is a
native VST2 plugin that Equalizer APO loads after the EQ. The build compiles it with [Zig](https://ziglang.org), downloaded
once into `src/SteamSync/obj` and hash-checked, so no C compiler needs installing.

`SteamSync.exe --dump scan.json` writes the local scan (Steam and non-Steam) to a file without
touching the network.

Logs: `%LOCALAPPDATA%\SteamSync\logs\steamsync.log`.
To point at another Supabase project without rebuilding, drop an `appsettings.json`
in `%LOCALAPPDATA%\SteamSync\`.

## Privacy

Nothing leaves the PC until you pair it. After pairing, each sync sends gamingenjoyer.com:

- the device name you chose when pairing (defaults to the PC's name),
- the signed-in Steam account ID and the app version,
- the installed Steam games (app IDs) and the detected non-Steam games (name, launcher, launch ID
  and install folder).

While a game runs, it also sends the game and when it started and stopped (play sessions). Beta builds also send,
once a second while a game runs, how busy the PC is (CPU, graphics card and memory use), and with the game relay set
up, each game's ping. To time a game server that ignores ping, the app may trace the route to it, send it a byte on a
closed port next to the game's, and download AWS's and Google Cloud's public address lists (ip-ranges.amazonaws.com,
gstatic.com, gcping.com; kept for a week) to time a public endpoint in the server's cloud region.

The app also checks the [releases repo](https://github.com/WebcodingAU/gaming-enjoyer-releases) on
GitHub for updates, and the Library window loads gamingenjoyer.com. The YouTube window sends the ID of each video you
open to returnyoutubedislikeapi.com, to show its dislike count. Nothing else is sent anywhere.
To stop syncing, choose **Unpair this PC** in the tray menu or remove the PC under **Settings** → **Your PCs**.

## Code signing policy

Releases are built from this repository's source, and only the maintainer below can approve them.

- Committers, reviewers and approvers: [Joshua Noeth](mailto:dev@gamingenjoyer.com)

Report a security problem to [dev@gamingenjoyer.com](mailto:dev@gamingenjoyer.com).

## License

[MIT](LICENSE).
