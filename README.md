# Modded Minecraft Server Manager

A desktop application for managing one or more modded Minecraft servers, built with [Avalonia UI](https://avaloniaui.net/).

The app targets `.NET 10`, uses Avalonia 12 with the Fluent theme (dark), MVVM with `CommunityToolkit.Mvvm`, dependency injection through `Microsoft.Extensions.Hosting`, Serilog file logging, and LiteDB local storage.

## Features

- Guided setup: install a CurseForge modpack, adopt an existing server folder, or start empty
- Dashboard setup checklist (API key, install, launch files, EULA, RCON, Windows Firewall) with one-click fixes
- Servers keep running when the manager closes; it reconnects to them on the next start
- Multiple server profiles
- Start, stop, restart, and force-kill Minecraft server processes
- Graceful shutdown with `say`, `save-all`, and `stop`
- Live stdout/stderr log capture
- RCON command support with stdin fallback
- Scheduled restarts with countdown warnings
- Manual and automatic zip backups, optionally copied to a second drive or network share
- Backup retention by count and age
- Free disk space checked before backups and modpack updates
- Backup restore from the UI
- Add mods on top of a modpack, from CurseForge or a jar, kept through updates
- CurseForge modpack update checks and staged updates
- Automatic server pack resolution, with a manifest-driven fallback for client-only packs
- Automatic modloader server install (Forge, NeoForge, Fabric, Quilt) for packs without a ready-to-run server
- Client-only mods skipped when building a server from a client pack
- Live player count and names on the dashboard and in admin messages
- Console with Enter-to-send and command history (Up/Down)
- Log filtering by kind (problems, players, activity) and text
- Automatic Java runtime selection and download (Eclipse Temurin) based on the Minecraft version
- Startup script detection (`startserver.bat`, `run.bat`, ...) for server packs
- Protected world/admin files during updates
- Update rollback folder creation
- Manual and random admin broadcasts
- DPAPI-protected CurseForge API key storage
- Minimize to tray, Start with Windows, and per-profile auto-start
- Discord webhook notifications (start/stop, crashes, players, updates, failed backups)
- Server addresses on your own domain (atm10.example.com): shows the DNS records to add and checks them

## Requirements

- Windows 10 or 11 (the UI also runs on Linux and macOS, see Known Limitations)
- .NET 10 SDK
- Internet access for CurseForge and, when needed, automatic Java downloads from Adoptium
- A CurseForge API key for CurseForge update features

## Build and Run

```powershell
dotnet restore
dotnet build
dotnet run --project .\MC-Modded-ServerManager\MC-Modded-ServerManager.csproj
```

Application data is stored under:

```text
%APPDATA%\ModdedMinecraftServerManager
├── data              LiteDB database (settings, profiles)
├── servers           default location for new server folders
├── backups           default backup location
├── java-runtimes     Java runtimes downloaded by the manager
├── manual-downloads  manually downloaded CurseForge files
├── rollbacks         files replaced by modpack updates (newest 5 per server)
├── logs              application logs
└── temp              update staging and installer downloads
```

Only these live outside it:

- Server folders you choose yourself (**Use an existing server folder**, or a different default server folder in **App Settings**). Each server's own files, such as `eula.txt`, `server.properties` and Forge's `user_jvm_args.txt`, are always in its server folder.
- The **Start with Windows** entry, which Windows reads from the registry (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`).

Older versions stored data under `%LOCALAPPDATA%\ModdedMinecraftServerManager`. On first start, the manager copies the database, backups, Java runtimes and manual downloads to the new location (logs are not copied). Files that already exist are skipped, and if anything fails the copy is retried on the next start; failures are written to the application log. Once the copy is complete, the old folder is renamed to `ModdedMinecraftServerManager.migrated`, so deleting the new folder gives a genuinely fresh start instead of re-importing old profiles. Delete the `.migrated` folder once you no longer need it.

On first launch, the manager shows a one-time notice about the [Minecraft EULA](https://aka.ms/MinecraftEULA). Installs and updates write `eula=true` to `eula.txt`; by running servers with this app you agree to the EULA.

## Create a Server

On first launch the manager shows a welcome screen. Later, select **+** next to **Servers** in the sidebar to open the same page. Pick a card, and its details form opens right there on the page:

- **Install a CurseForge modpack**: paste the modpack link, slug or project ID. The server is named after the pack, and the server pack and modloader are installed straight away. The first time, the form also asks for your CurseForge API key.
- **Use an existing server folder**: browse to a folder you already have. Files stay where they are. The startup script or server jar is detected, and RCON settings are copied from `server.properties` if RCON is enabled there.
- **Start empty**: creates a folder under the default server directory. Put your server files there, then use **Detect** in **Server Settings**.

New servers get their own folder and backup folder; if a name is taken, a suffix such as ` (2)` is added. Memory defaults to half of the PC's RAM, between 4 and 12 GB. With **Start the server when setup finishes** checked, the server starts once it has launch files.

### Setup checklist

Until a server is ready, the dashboard lists what is missing, each with a button to fix it:

| Step | Fix |
| --- | --- |
| CurseForge API key (modpack servers) | Opens **App Settings** |
| Install the modpack | Installs it now |
| Server launch files | **Detect** finds a startup script or server jar in the server folder |
| Minecraft EULA | Writes `eula=true` after you confirm |
| Remote console (RCON), optional | Enables RCON in `server.properties` with a random password and a free port, and fills in the profile. Also done automatically at every start (see [Closing the Manager](#closing-the-manager)) |
| Server address, optional | Opens **Server Settings → Server address** (see [Server Address](#server-address)) |
| Windows Firewall, optional | Adds an inbound TCP rule for the server's port (`server-port`, default 25565). Shows the Windows admin prompt |

**Hide** dismisses the checklist for that server; it comes back if you press **Start** while something required is missing. **Start** also offers to accept the EULA if needed, instead of letting the server stop right away.

### Server Settings

Every path field has a **Browse…** button. Jar and script paths inside the server folder are stored relative to it. Select **Save Changes** after editing.

The start command uses either:

```text
java -Xms{min} -Xmx{max} {jvmArgs} -jar {serverJar} {serverArgs}
```

or the configured `.bat` / `.cmd` / `.sh` startup script. New profiles use `nogui` as the server argument; profiles saved by older versions that had `nogui` in the JVM arguments are launched with it moved after the jar.

The working directory is the profile's **Working directory** if set; otherwise the startup script's folder (script launches) or the server root.

### Java Runtime

Before starting, the manager checks the configured Java against the profile's Minecraft version:

| Minecraft | Java |
| --- | --- |
| 1.20.5 and newer | 21 or newer |
| 1.18 – 1.20.4 | 17 or newer |
| 1.17 | 16 or newer |
| older than 1.17 | exactly 8 |

If no Minecraft version is set, the requirement is read from the startup script when possible. If the configured Java does not fit, the matching Eclipse Temurin runtime is downloaded to `java-runtimes` and used. For startup scripts, the resolved Java is passed via `JAVA_HOME` and `PATH`; if resolution fails, the script still starts and uses its own Java detection. Jar launches fail with an error instead.

## Add a CurseForge API Key

Get a free key from the [CurseForge console](https://console.curseforge.com/). Enter it when you create your first modpack server, or:

1. Open **App Settings**.
2. Paste the CurseForge API key.
3. Select **Save Key**.

The key is stored using Windows DPAPI for the current Windows user. It is not hardcoded and is not written to source files.

## Configure CurseForge Updates

1. Open **Updates**.
2. Enable CurseForge integration.
3. Enter a modpack URL, slug, or project ID.
4. Optionally set:
   - Pinned file ID
   - Minecraft version filter
   - Modloader filter
   - Release type policy
   - Update strategy:
     - **Safe** (default) removes only files the previous pack version installed that the new one dropped (for example old mod jars, which otherwise leave two copies of a mod and stop the server from starting). Files you added yourself stay. The manager records the pack's files in `.manager-pack-files.txt`; for a server installed before that record existed, the first update removes only stale jars in `mods` (except mods registered under **Mods**).
     - **Full** removes everything the pack doesn't contain, except the worlds (by `level-name`), `logs`, `crash-reports`, `local`, `journeymap`, `backups` and the admin files.
   - Mode:
     - **Manual only**: nothing happens on its own.
     - **Check when the app starts** and **Check every X hours**: only check, and report a new version in the activity feed and on Discord.
     - **Check and apply at scheduled restarts**: installs updates during scheduled restarts.
5. Use **Check for Updates**, **Preview**, or **Update Now**.

Updates are downloaded to a temp folder, extracted into staging and compared against the current server folder while the server keeps running. Only then is the server stopped, backed up and updated, so a failed download or a preview never takes it offline. If the update fails after the server was stopped, the changed files are rolled back and the server is started again. **Update Now** on a server that is already current does nothing. A download that fails on a network error or a CurseForge server error is tried up to 3 times.

How the server files are chosen:

1. The project's main file is used if it matches the profile's Minecraft version and release type filters; otherwise the newest file that matches is used.
2. The matching server pack is looked up through CurseForge's server pack links, then by file name (`server-...` files whose version part matches exactly).
3. If the pack has no server pack, the client pack is downloaded and the server is built from its `manifest.json`: every listed mod is downloaded into `mods`, and the `overrides` folder is copied. Mods that CurseForge tags as **Client** but not **Server** are skipped and listed in the update progress and application log.
4. If the zip wraps everything in a single top-level folder, its contents are installed directly into the server root.
5. If the result has neither a startup script nor a server jar, the modloader named in `manifest.json` is installed into the staging folder:
   - **Forge / NeoForge:** the official installer is downloaded and run with `--installServer`. 1.17+ produces `run.bat`; older Forge produces a `forge-*.jar`.
   - **Fabric:** the server launcher `fabric-server-launch.jar` is downloaded from Fabric Meta; it downloads the vanilla server on first start.
   - **Quilt:** the Quilt installer is run with `install server ... --download-server`, producing `quilt-server-launch.jar`.

   The installer runs with the Java version the Minecraft version needs. If the install fails, `SERVER_INSTALL_REQUIRED.txt` is written with the reason and the loader to install by hand.

After an update is applied, a startup script found in the pack (or created by the loader installer) is set on the profile, unless the profile already has a working startup script or a working jar launch. A loader jar replaces an older loader jar, but not a jar you configured yourself. **Preview** never changes the profile or the server folder.

The update check treats an install as current when its server pack or client file matches the latest file, so installs from older versions of the manager are not reinstalled.

If CurseForge does not return a download URL for a file, the manager tries the CurseForge CDN directly. If that also fails, it reports the project/file ID and file name. Download that exact file manually from CurseForge and place it under:

```text
%APPDATA%\ModdedMinecraftServerManager\manual-downloads
```

Then retry the update. The manager validates the manually supplied file against CurseForge metadata before using it.

When a profile is loaded with a modpack reference but no Minecraft version, the version is filled in from CurseForge in the background. A version you set yourself is only replaced when you change the modpack reference.

Protected by default:

- `world`
- `world_nether`
- `world_the_end`
- `server.properties`
- `whitelist.json`
- `ops.json`
- `banned-players.json`
- `banned-ips.json`
- `backups`

`server.properties` and the admin JSON files can be overwritten by enabling **Overwrite admin files**.

## Adding Mods

**Mods** adds mods on top of the modpack, and modpack updates keep them:

- **Add from CurseForge:** search CurseForge and click **Add**. The newest server file that fits the server's Minecraft version and modloader (from the installed pack, or as set under **Modpack Updates**) is downloaded into `mods`. Releases are preferred over betas. Client-only mods are refused. If the mod needs other mods the pack may not include, they are named.
- **Add Jar:** pick a jar from disk. To keep a jar you already put into `mods` by hand through updates, pick it there.

The manager keeps its own copy of each added mod (`%APPDATA%\ModdedMinecraftServerManager\extra-mods`). After every modpack update, it puts the mods back in case the update removed them. It warns when the pack now ships another version of the same mod, or moved to a Minecraft version an added mod isn't made for. **Remove** deletes the jar from `mods` and needs the server stopped, because a running server keeps its jars open. Added mods load at the server's next start.

## Scheduled Restarts

1. Open **Schedules**.
2. Enable restart scheduling.
3. Configure daily restart times such as `04:00`.
4. Optionally enable restart every X hours.
5. Configure countdown warnings.
6. Enable backup before restart and update check before restart if needed.

The restart sequence saves the server, stops it gracefully, creates an optional backup, optionally applies a CurseForge update, and starts it again.

Times are 24-hour times of day (`4`, `04:00`, `16:30`); anything else is shown as an error under the field and not saved. Countdown warnings are sent as their moment arrives, so starting the manager shortly before a restart doesn't send all earlier warnings at once. A restart missed by more than five minutes (manager closed, PC asleep) is skipped rather than run late.

**Restart every X hours** counts from the last time you started the server (or from when the last scheduled restart was due). A restart after a crash doesn't reset it, so the restarts stay on the same times, and neither does closing and reopening the manager.

## Crashes

With **Restart on crash**, a crashed server is started again after 5 seconds. So a broken mod or config can't cause an endless restart loop, the server is left stopped, with a note in the log and on Discord, when it crashes:

- more than 3 times within 10 minutes, or
- 3 times in a row before it finished starting. A big modpack takes minutes to load, so it would never reach the first limit.

If the restart itself fails, that is reported too. A server that exits with code 0 (an op typing `/stop`) counts as stopped, not crashed.

**Stop while the server is still loading:** Minecraft only reads `stop` once it has finished loading. The manager waits for that, up to 15 minutes on top of the stop timeout, and the server then saves and stops by itself. Before Minecraft starts loading (a modloader install, for example) there is no world to save, so the manager ends it right away. While the server is still loading, scheduled restarts are skipped, and restart warnings and random admin messages wait until it is online. A backup asks you to wait, or to stop the server first. If the manager itself restarts during loading, it reads the server's `logs/latest.log` to tell whether it has finished starting.

## Random Admin Messages

1. Open **Schedules**.
2. Enable admin messages and random messages.
3. Configure min/max random interval.
4. Configure quiet hours and cooldown.
5. Edit message templates in the grid.

Supported variables:

- `{serverName}`
- `{onlinePlayers}`
- `{maxPlayers}`
- `{time}`
- `{nextRestart}`
- `{modpackVersion}`

`{onlinePlayers}` and `{maxPlayers}` are refreshed with the `list` command right before a message is sent (over RCON when enabled, otherwise through the server console). Between messages, the count is kept up to date from join/leave lines in the console. They render as `unknown` while the server is starting or stopped.

## Backups and Restore

Manual backups are available in **Backups** and **Dashboard**.

Backups include the worlds (the `level-name` from `server.properties` plus its `_nether`/`_the_end` folders), admin files, and optionally `config`. Logs, crash reports, libraries, and cache folders can be excluded. The server's own `backups` folder (used by backup mods) is not included.

A backup of a running server pauses saving (`save-off`, `save-all flush`) while the files are copied and turns it back on afterwards (`save-on`), so the world in the backup is consistent.

Backup file names use:

```text
servername_yyyy-MM-dd_HH-mm-ss.zip
```

Restore requires confirmation and a stopped server. It first backs up the current state, then replaces each world in the backup as a whole (so chunks created after the backup don't remain) and overwrites the other files the backup contains.

**Also copy each backup to** (in **Backups**) puts a second copy on another drive or a network share such as `\\nas\backups`, in a subfolder named after the server. The copy is written under a temporary name and renamed when complete, and the same retention rules apply there. The newest backup is always kept, even when it is older than the age limit. If the copy fails, the backup itself is kept and the failure is reported (and sent to Discord when enabled).

Before a backup, the manager checks for free space on the backup drive (about the size of the last backup, plus some room). Before a modpack update it needs about 3 GB free on the server drive and in the app's temp folder; this is checked before the server is stopped.

## Rollback Behavior

Before a modpack update overwrites or removes a file, the previous file is copied to:

```text
%APPDATA%\ModdedMinecraftServerManager\rollbacks\{profile id}\yyyy-MM-dd_HH-mm-ss
```

If an update fails during apply, the manager copies the files from that rollback folder back into the server root and removes the files the update had already added, so no mod ends up in `mods` twice. The newest 5 rollbacks per server are kept. Older versions put rollbacks in `update-rollbacks` inside the server folder; those can be deleted.

## Tray and Startup

In **Settings**:

- **Minimize to tray:** minimizing the window hides it to the notification area; servers keep running. Double-click the tray icon (or use **Open** in its menu) to bring the window back; **Exit** closes the manager.
- **Start with Windows:** adds the manager to your Windows startup programs (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`) with `--minimized`. It opens minimized, or straight to the tray when **Minimize to tray** is on.

Profiles with **Auto-start** enabled are started when the manager opens.

**This PC is a dedicated server** (in **App Settings**) changes the memory suggested for new servers from half the RAM (up to 12 GB) to all but 4 GB (up to 24 GB).

## Closing the Manager

Closing the manager does not stop your servers. Their process IDs are saved in `data\running-servers.json`, together with each process's start time, so a PID that Windows has since reused for another program is never mistaken for a server. On the next start the manager reconnects to every server that is still running:

- Uptime continues from the original start.
- Console output comes from the server's `logs\latest.log`, because the console pipe ends when the manager closes. Lines written while the manager was closed are not shown.
- Commands, player lists and graceful stops go over RCON. That is why RCON is turned on automatically when a server starts (or restored, if a modpack update replaced `server.properties`). If you turn RCON off for a server, it is turned on again at its next start.
- Auto-start skips servers that are already running.

Servers that stopped while the manager was closed are shown as offline, with a note in the log. The manager can't tell whether they stopped cleanly or crashed, so **Restart on crash** does not apply to them.

**Signing out of Windows still stops the servers:** Windows ends every program in your session when you sign out. On a server reached over Remote Desktop, close the Remote Desktop window (disconnect) instead of signing out.

## Server Address

If you own a domain that points at the server, each server can get its own address, such as `atm10.example.com`, so players never type an IP or port. In **Server Settings → Server address**, enter your domain once (it is shared by all servers) and a name for the server. The app shows the records to add at your DNS provider, each with a **Copy** button and a zone-file line:

| Record | Name | Value | When |
| --- | --- | --- | --- |
| CNAME | `atm10` | `example.com` | Always |
| SRV | `_minecraft._tcp.atm10` | priority 0, weight 5, the server's port, target `example.com` | When the server's `server-port` isn't 25565, so players don't need to type `:port` |

If your provider has a proxy or CDN switch (an orange cloud), turn it off for these records; Minecraft can't go through it.

**Check** looks the records up using this PC's own DNS servers (no outside service) and confirms the name and, if needed, the SRV record lead to the same address as your domain. New records can take a few minutes to appear. Once the check passes, the address shows in the header (click to copy) and the checklist step is done. If the server's port changes later, check again.

## How a Server Starts

Server packs don't all start the same way, so the manager lets the pack's own start script do the setup once and then takes over:

1. **First start:** the pack's start script runs, so it can install the modloader, download mods or Java, and ask its questions. You can answer them in the console on the Dashboard.
2. **Once the server is ready**, the manager records the Java command the script used: the server's own Java, not a launcher in between.
3. **Every later start** runs that Java command directly, with the memory and extra arguments from **Server Settings**. The script no longer runs, so its restart loops and prompts can't get in the way.

After a modpack install or update, the recorded command is cleared and the next start runs the script again. The same happens when the files the command needs are gone. If Java quits before Minecraft writes its first log line, the manager quietly starts the script instead, and records the command again. None of this is reported to Discord as a crash or an extra start. **Run setup again** on the card does it by hand.

**Server Settings → Launch → How this server starts** shows which way the server starts now. For the first start, the manager reads the start files to handle each kind of pack:

| Pack start | Examples | What the manager does |
|---|---|---|
| ServerPackCreator (`variables.txt` + `start.ps1`) | many CurseForge server packs | Writes the memory into `JAVA_ARGS` and sets `RESTART=false` and `WAIT_FOR_USER_INPUT=false`. Answers the "path contains spaces" question. |
| Script with settings in environment variables | ATM10/ATM11, Lucky World | Sets `ATM10_RESTART=false` (and the pack's Java variable) for the script. Memory goes into `user_jvm_args.txt`. |
| ServerStarter (`server-setup-config.yaml`) | Craftoria | Writes `maxRam`, `minRam` and `autoRestart: false` into the yaml. |
| `settings.bat` with `MIN_RAM`/`MAX_RAM` | SkyFactory 4 | Writes the memory into `settings.bat`. |
| Plain Forge/NeoForge `run.bat`, or a script with one `java -jar` line | most smaller packs | Starts Java directly with the script's arguments, skipping its restart loop and `pause`. Memory comes from Server Settings. |
| Only a modloader installer | SkyFactory 5, some Forge packs | Runs `java -jar <installer> --installServer` once on the first start (output in the log), then starts the server. |
| Other scripts | Better MC, Vault Hunters | Runs the script. Questions it asks (like Vault Hunters' "Sky Vaults?") can be answered in the console on the Dashboard while it starts. |
| FTB installer only | FTB packs | Not started: run the FTB server installer first. |

On the first start under the manager, memory already set in the pack's files is taken over into **Server Settings** instead of being overwritten. After that, the memory in Server Settings is what the server gets. When the memory is written into the start script itself, the card says so, and it has to be changed in the script.

## Start Scripts with Their Own Restart Loop

Some server packs start through a script that restarts Java whenever it exits. ATM10's `startserver.bat` does this unless the environment variable `ATM10_RESTART` is `false`. NeoForge's `run.bat` instead waits at `pause` once Java exits. Both would defeat a normal stop, so for servers started through a script the manager watches the Java process under the script:

- **Stop / Restart:** the script is paused first so it can't start Java again, `stop` is sent, the manager waits for Java to save and exit, then ends the script.
- **`/stop` in game or in the console:** Java exits with code 0. The manager ends the script right away, so it can't start Java again, and the server stays offline.
- **Crashes:** the script's own restart is left in place. When Java crashes and the script starts it again, the manager logs it, shows the crash, and reports it to Discord.
- **Scripts that don't restart** (`run.bat` waiting at `pause`): after 30 seconds without a new Java process, the manager ends the script. A crash then counts as a crash (with **Restart on crash** if enabled), and a clean exit counts as stopped.

## Discord Notifications

In **App Settings → Discord notifications**, paste a channel webhook URL (in Discord: **Channel settings → Integrations → Webhooks → New Webhook → Copy Webhook URL**), choose the events, and use **Send Test**. **Save Settings** to turn them on.

Events: a server is online, stops or restarts; a server crashes; a player joins or leaves (off by default); a modpack is installed or updated, or an update fails; a backup fails. Reconnecting after the manager restarts is not reported as a start.

Times are Discord timestamps, so everyone sees them in their own time zone:

- **Online** is posted once the server is ready for players (its `Done (...)!` line), with the time it was started and how long it took. A big modpack can take minutes.
- **Stopped** and **crashed** say when, and how long the server was online, or that it was still starting.
- **Crashed** also says what the manager does next: restart it in 5 seconds, leave it offline (**Restart after a crash** is off), or give up after 4 crashes within 10 minutes. A restart after a crash is posted as **back online after the crash**. Messages are queued and sent in the background, so a slow or unreachable Discord never delays a server.

## Updating the Manager

The manager checks GitHub for a newer release at start and every 12 hours (turn this off under **App Settings → App updates**, where **Check Now** checks right away). When one is found, an **Update to x.y.z** button appears in the sidebar. It downloads the release, verifies its checksum, replaces the exe and restarts the manager. Your servers keep running and the new version reconnects to them.

Only the published single-file exe can update itself. A development build opens the release page instead. Version 1.0.0 has no updater, so download 1.1.0 once by hand.

## Project Layout

- `App/` – `Program.cs` (entry point: builds the host, migrates old data, starts Avalonia), `App.axaml` (theme, colors, style classes), `MainWindow.axaml`
- `Presentation/Views/` – one `.axaml` view per sidebar page, and the welcome / add-a-server page
- `Infrastructure/Minecraft/ServerFolderInspector.cs` – launch file detection, `server.properties`/`eula.txt` handling, memory recommendation
- `Presentation/Converters/` – status colors, log colors, byte sizes, page switching
- `Presentation/Dialogs/` – themed message/confirmation dialogs (`DialogService`)
- `Presentation/ViewModels/MainViewModel.cs` – the single view model all views bind to
- `Core/`, `Application/`, `Infrastructure/`, `Data/` – models, services, and storage (UI-independent)

The window is a sidebar (pages and a server list with live status dots) beside a header showing the selected server's status with Start, Stop, Restart and Kill, which stay visible on every page.

Shared style classes in `App.axaml`:

- Surfaces: `Border.card` (section card), `Border.tile` (dashboard stat), `Border.pill` (status badge), `Ellipse.dot` (status dot)
- Text: `TextBlock.page-title`, `section-title`, `section-hint`, `field-label`, `caption`, `muted`, `mono`
- Buttons: `Button.accent` (Fluent built-in), `Button.danger`, `Button.danger-outline`, `Button.icon`
- Layout: `Grid.input-row` (text box with a button beside it), `ListBox.nav`, `ListBox.servers`, `ListBox.console`

Icons are `StreamGeometry` resources (`IconPlay`, `IconStop`, …) used with `PathIcon`.

## Known Limitations

- Client-only mods are detected from CurseForge's Client/Server tags. Mods without these tags are always installed, so an untagged client-only mod still has to be removed by hand.
- Player counts come from the server console and the `list` command; modded servers that change those messages are not recognized.
- Linux and macOS: the UI runs, but CurseForge API key storage (DPAPI), **Start with Windows**, and the automatic Java download are Windows-only. Startup scripts are `.bat`-first.

## Future Features

- Web dashboard
- Remote agent for Linux servers
- Multiple machine/server-node support
- Modrinth support
- Plugin support for Paper/Spigot servers
- Crash analysis
- Performance graphs
- Server TPS monitoring
