# Modded Minecraft Server Manager

A desktop application for managing one or more modded Minecraft servers, built with [Avalonia UI](https://avaloniaui.net/).

The app targets `.NET 10`, uses Avalonia 12 with the Fluent theme (dark), MVVM with `CommunityToolkit.Mvvm`, dependency injection through `Microsoft.Extensions.Hosting`, Serilog file logging, and LiteDB local storage.

## Features

- Multiple server profiles
- Start, stop, restart, and force-kill Minecraft server processes
- Graceful shutdown with `say`, `save-all`, and `stop`
- Live stdout/stderr log capture
- RCON command support with stdin fallback
- Scheduled restarts with countdown warnings
- Manual and automatic zip backups
- Backup retention by count and age
- Backup restore from the UI
- CurseForge modpack update checks and staged updates
- Automatic server pack resolution, with a manifest-driven fallback for client-only packs
- Automatic modloader server install (Forge, NeoForge, Fabric, Quilt) for packs without a ready-to-run server
- Client-only mods skipped when building a server from a client pack
- Live player count on the dashboard and in admin messages
- Automatic Java runtime selection and download (Eclipse Temurin) based on the Minecraft version
- Startup script detection (`startserver.bat`, `run.bat`, ...) for server packs
- Protected world/admin files during updates
- Update rollback folder creation
- Manual and random admin broadcasts
- DPAPI-protected CurseForge API key storage
- Minimize to tray, Start with Windows, and per-profile auto-start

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
├── logs              application logs
└── temp              update staging
```

Older versions stored data under `%LOCALAPPDATA%\ModdedMinecraftServerManager`. On first start, the manager copies the database, backups, Java runtimes and manual downloads to the new location (logs are not copied). Files that already exist are skipped, and if anything fails the copy is retried on the next start; failures are written to the application log.

On first launch, the manager shows a one-time notice about the [Minecraft EULA](https://aka.ms/MinecraftEULA). Installs and updates write `eula=true` to `eula.txt`; by running servers with this app you agree to the EULA.

## Create a Server Profile

1. Select **+** next to **Servers** in the sidebar.
2. Enter a server name. The server folder is created under the default server directory (set in **Settings**) and a backup folder under the backups directory. If another profile already uses that folder, a suffix such as ` (2)` is added to the name and folders.
3. Open **Server Settings** and adjust as needed:
   - Working directory
   - Java executable path
   - Server jar path or startup script path
   - Memory values such as `4G` and `8G`
4. Configure RCON if the server supports it.
5. Select **Save Changes**.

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

1. Open **Settings**.
2. Paste the CurseForge API key.
3. Select **Save API Key**.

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
   - Safe, full, or preview update strategy
5. Use **Check for Updates**, **Preview**, or **Update Now**.

Updates are downloaded to a temp folder, extracted into staging, compared against the current server folder, then applied while preserving protected paths.

How the server files are chosen:

1. The project's main file is used if it matches the profile's Minecraft version and release type filters; otherwise the newest file that matches is used.
2. The matching server pack is looked up through CurseForge's server pack links, then by file name (`server-...` files whose version part matches exactly).
3. If the pack has no server pack, the client pack is downloaded and the server is built from its `manifest.json`: every listed mod is downloaded into `mods`, and the `overrides` folder is copied. Mods that CurseForge tags as **Client** but not **Server** are skipped and listed in the update progress and application log.
4. If the zip wraps everything in a single top-level folder, its contents are installed directly into the server root.
5. If the result has neither a startup script nor a server jar, the modloader named in `manifest.json` is installed into the staging folder:
   - **Forge / NeoForge:** the official installer is downloaded and run with `--installServer`. 1.17+ produces `run.bat` (the profile's memory settings are added to `user_jvm_args.txt`); older Forge produces a `forge-*.jar`.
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

## Scheduled Restarts

1. Open **Schedules**.
2. Enable restart scheduling.
3. Configure daily restart times such as `04:00`.
4. Optionally enable restart every X hours.
5. Configure countdown warnings.
6. Enable backup before restart and update check before restart if needed.

The restart sequence saves the server, stops it gracefully, creates an optional backup, optionally applies a CurseForge update, and starts it again.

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

Backups include worlds, admin files, and optionally `config`. Logs, crash reports, libraries, and cache folders can be excluded.

Backup file names use:

```text
servername_yyyy-MM-dd_HH-mm-ss.zip
```

Restore requires confirmation and overwrites files contained in the selected backup.

## Rollback Behavior

Before a modpack update overwrites or removes a file, the previous file is copied to:

```text
server-root\update-rollbacks\yyyy-MM-dd_HH-mm-ss
```

If an update fails during apply, the manager attempts to copy files from that rollback folder back into the server root.

## Tray and Startup

In **Settings**:

- **Minimize to tray:** minimizing the window hides it to the notification area; servers keep running. Double-click the tray icon (or use **Open** in its menu) to bring the window back; **Exit** closes the manager.
- **Start with Windows:** adds the manager to your Windows startup programs (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`) with `--minimized`. It opens minimized, or straight to the tray when **Minimize to tray** is on.

Profiles with **Auto-start** enabled are started when the manager opens.

## Project Layout

- `App/` – `Program.cs` (entry point: builds the host, migrates old data, starts Avalonia), `App.axaml` (theme, colors, style classes), `MainWindow.axaml`
- `Presentation/Views/` – one `.axaml` view per sidebar page, plus the new-profile dialog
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

- Discord webhook notifications
- Web dashboard
- Remote agent for Linux servers
- Multiple machine/server-node support
- Modrinth support
- Plugin support for Paper/Spigot servers
- Crash analysis
- Performance graphs
- Server TPS monitoring
