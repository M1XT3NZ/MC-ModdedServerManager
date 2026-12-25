using MC_Modded_ServerManager.Core.Enums;

namespace MC_Modded_ServerManager.Core.Models;

public sealed class ServerProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ServerName { get; set; } = "New Server";
    public string ServerRootFolder { get; set; } = string.Empty;
    public string JavaExecutablePath { get; set; } = "java";
    public string JavaMemoryMin { get; set => field = string.IsNullOrWhiteSpace(value) ? "4G" : value; } = "4G";
    public string JavaMemoryMax { get; set => field = string.IsNullOrWhiteSpace(value) ? "8G" : value; } = "8G";
    public string ServerJarPath { get; set; } = string.Empty;
    public string StartupScriptPath { get; set; } = string.Empty;
    public string AdditionalJvmArguments { get; set => field = value ?? string.Empty; } = string.Empty;
    public string AdditionalServerArguments { get; set => field = value ?? string.Empty; } = "nogui";
    public string WorkingDirectory { get; set; } = string.Empty;
    public bool UseStartupScript { get; set; }

    /// <summary>
    /// The start script's user_jvm_args.txt follows the memory set here. False until the first start, which adopts
    /// sizes already in the file instead of overwriting them.
    /// </summary>
    public bool MemoryManagedInArgsFile { get; set; }

    /// <summary>
    /// How the pack's start script started Java, recorded on the first start once the server was ready. Later starts
    /// run this Java command directly instead of the script. Cleared when the pack changes.
    /// </summary>
    public RecordedLaunch? RecordedLaunch { get; set; }
    public bool AutoStart { get; set; }
    public bool AutoRestartOnCrash { get; set; } = true;
    public bool ForceKillOnStopTimeout { get; set; } = false;
    public int StopTimeoutSeconds { get; set; } = 60;
    public RconSettings Rcon { get; set; } = new();
    public CurseForgeModpackSettings CurseForge { get; set; } = new();
    public BackupSettings Backup { get; set; } = new();
    public RestartSchedule RestartSchedule { get; set; } = new();
    public AdminMessageSettings AdminMessages { get; set; } = new();
    public InstalledModpackVersion? InstalledModpack { get; set; }

    /// <summary>Mods added on top of the modpack; kept (and put back) through modpack updates.</summary>
    public List<ExtraMod> ExtraMods { get; set; } = new();

    /// <summary>The user hid the dashboard setup checklist for this server.</summary>
    public bool SetupChecklistDismissed { get; set; }

    /// <summary>Name before the app-wide domain, e.g. "atm10" for atm10.example.com.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Address whose DNS records were last checked and found correct, with the port it was checked for.</summary>
    public string VerifiedAddress { get; set; } = string.Empty;
    public int VerifiedAddressPort { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A Java command line copied from a running server that its start script launched.</summary>
public sealed class RecordedLaunch
{
    /// <summary>The start script it was recorded from, as in <see cref="ServerProfile.StartupScriptPath"/>.</summary>
    public string Script { get; set; } = string.Empty;

    /// <summary>The Java executable the script used (a full path, or "java" when it came from PATH).</summary>
    public string JavaPath { get; set; } = string.Empty;

    /// <summary>Everything after the Java executable, one argument per entry.</summary>
    public List<string> Arguments { get; set; } = new();
    public string WorkingDirectory { get; set; } = string.Empty;
    public DateTimeOffset RecordedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class RconSettings
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 25575;
    public string Password { get; set; } = string.Empty;
}

public sealed class ServerStopOptions
{
    public bool BroadcastWarning { get; init; } = true;
    public string WarningMessage { get; init; } = "Server is stopping. Please disconnect safely.";
    public bool SaveAll { get; init; } = true;
    public bool WaitForGracefulExit { get; init; }
    public bool ForceKillOnTimeout { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);
}

public sealed class ServerRuntimeState
{
    public Guid ServerId { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public ServerStatus Status { get; set; } = ServerStatus.Offline;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? LastStoppedAt { get; set; }
    public DateTimeOffset? LastCrashAt { get; set; }

    /// <summary>
    /// What "restart every X hours" counts from: the last start by a person or by the schedule. Restarts after a crash
    /// keep it, so the schedule stays on the same times.
    /// </summary>
    public DateTimeOffset? ScheduleAnchor { get; set; }

    /// <summary>When the server printed its "Done (...)!" line in the current run; null while it is still starting.</summary>
    public DateTimeOffset? ReadyAt { get; set; }

    /// <summary>What the app shows: a server that is running but still loading shows as Starting.</summary>
    public ServerStatus DisplayStatus => Status == ServerStatus.Online && ReadyAt is null ? ServerStatus.Starting : Status;

    /// <summary>For the last crash: what ended it ("exit code 1"), and what the manager does next.</summary>
    public string? CrashReason { get; set; }
    public string? CrashFollowUp { get; set; }

    public string LastRestartReason { get; set; } = string.Empty;
    public int? ProcessId { get; set; }
    public string StatusMessage { get; set; } = "Offline";

    /// <summary>
    /// Set for a change the manager makes behind the scenes (falling back to the start script when a recorded start
    /// fails), which is not news for Discord.
    /// </summary>
    public bool Quiet { get; set; }

    /// <summary>Players online, or null while unknown (server not running or not finished starting).</summary>
    public int? OnlinePlayers { get; set; }
    public int? MaxPlayers { get; set; }
    public List<string> Players { get; set; } = new();
    public string PlayerSummary => OnlinePlayers is null
        ? "Unknown"
        : $"{OnlinePlayers} / {(MaxPlayers?.ToString() ?? "?")}";
    public TimeSpan Uptime => StartedAt is null ? TimeSpan.Zero : DateTimeOffset.UtcNow - StartedAt.Value;
}

/// <summary>A mod added to a server by hand or from CurseForge, on top of its modpack.</summary>
public sealed class ExtraMod
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;

    /// <summary>Jar file name in the server's mods folder (and in the manager's copy of it).</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>Set for mods added from CurseForge.</summary>
    public int? ProjectId { get; set; }
    public int? FileId { get; set; }
    public string Version { get; set; } = string.Empty;

    /// <summary>Minecraft versions the CurseForge file is made for, to warn after a pack moves to another version.</summary>
    public List<string> GameVersions { get; set; } = new();
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;

    public string Source => ProjectId is null ? "Added jar" : "CurseForge";
}
