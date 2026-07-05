# Modded Minecraft Server Manager

A Windows WPF desktop application for managing one or more modded Minecraft servers.

The app targets `.NET 10`, uses MVVM with `CommunityToolkit.Mvvm`, dependency injection through `Microsoft.Extensions.Hosting`, Serilog file logging, LiteDB local storage, and a dark admin-focused WPF UI with `iNKORE.UI.WPF.Modern` referenced for modern WPF styling support.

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
- Manifest-driven mod downloads through the official CurseForge API
- Protected world/admin files during updates
- Update rollback folder creation
- Manual and random admin broadcasts
- DPAPI-protected CurseForge API key storage

## Requirements

- Windows
- .NET 10 SDK
- Java runtime suitable for the Minecraft/modloader version you run
- A CurseForge API key for CurseForge update features

## Build and Run

```powershell
dotnet restore
dotnet build
dotnet run --project .\MC-Modded-ServerManager\MC-Modded-ServerManager.csproj
```

Application data is stored under:

```text
%LOCALAPPDATA%\ModdedMinecraftServerManager
```

## Create a Server Profile

1. Open the **Profiles** tab.
2. Select **New Profile**.
3. Set:
   - Server name
   - Server root folder
   - Working directory
   - Java executable path
   - Server jar path or startup script path
   - Memory values such as `4G` and `8G`
4. Configure RCON if the server supports it.
5. Select **Save Profile**.

The start command uses either:

```text
java -Xms{min} -Xmx{max} {jvmArgs} -jar {serverJar} {serverArgs}
```

or the configured `.bat` / `.cmd` startup script.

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

Some CurseForge files do not allow automated third-party downloads through the API. When this happens, the manager reports the blocked project/file ID and file name. Download that exact file manually from CurseForge and place it under:

```text
%LOCALAPPDATA%\ModdedMinecraftServerManager\manual-downloads
```

Then retry the update. The manager validates the manually supplied file against CurseForge metadata before using it.

Protected by default:

- `world`
- `world_nether`
- `world_the_end`
- `server.properties`
- `whitelist.json`
- `ops.json`
- `banned-players.json`
- `banned-ips.json`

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

Player count variables currently render as `unknown`; RCON player-list parsing is prepared as a future feature.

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

## Known Limitations

- Modloader server installer automation is not fully implemented yet. If a CurseForge client pack has no runnable server jar, the app writes `SERVER_INSTALL_REQUIRED.txt` into the staged update result.
- CurseForge download restrictions are respected; files without an available API download URL are reported as errors.
- Player counts are not parsed yet.
- Tray minimization and Windows startup flags are stored but not yet wired to shell integration.
- Dialog UX is currently simple WPF confirmation dialogs; richer dialog controls can be added under `Presentation/Dialogs`.
- No automated integration tests are included yet.

## Future Features

- Player list via RCON
- Discord webhook notifications
- Web dashboard
- Remote agent for Linux servers
- Multiple machine/server-node support
- Modrinth support
- Plugin support for Paper/Spigot servers
- Automatic Java version detection
- Crash analysis
- Performance graphs
- Server TPS monitoring
