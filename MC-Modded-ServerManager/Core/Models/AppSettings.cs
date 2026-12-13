namespace MC_Modded_ServerManager.Core.Models;

public sealed class AppSettings
{
    public Guid Id { get; set; } = Guid.Parse("06993b95-d85f-4fc6-9c9f-462b95cfd6db");
    public string Theme { get; set; } = "Dark";
    public string DefaultJavaPath { get; set; } = "java";
    public string DefaultBackupDirectory { get; set; } = string.Empty;
    public string DefaultServerDirectory { get; set; } = string.Empty;
    public int LogRetentionDays { get; set; } = 14;
    public int MaxConcurrentDownloads { get; set; } = 4;
    public bool ConfirmBeforeDestructiveOperations { get; set; } = true;
    public bool MinimizeToTray { get; set; }
    public bool StartWithWindows { get; set; }
    public string ProtectedCurseForgeApiKey { get; set; } = string.Empty;
    public bool EulaNoticeShown { get; set; }
    public bool LegacyServerDirectoryMigrated { get; set; }

    /// <summary>The unused "New Server" profile that older versions created on first start has been checked for removal.</summary>
    public bool LegacyPlaceholderProfileChecked { get; set; }

    /// <summary>Domain that points at this machine; servers get addresses below it (atm10.example.com).</summary>
    public string BaseDomain { get; set; } = string.Empty;

    /// <summary>Look for a newer version of the manager on GitHub at start and every 12 hours.</summary>
    public bool CheckForAppUpdates { get; set; } = true;

    /// <summary>The PC only runs servers, so memory suggestions can use most of the RAM.</summary>
    public bool DedicatedServerMachine { get; set; }

    /// <summary>Discord channel webhook; empty turns notifications off.</summary>
    public string DiscordWebhookUrl { get; set; } = string.Empty;
    public bool DiscordNotifyStatus { get; set; } = true;
    public bool DiscordNotifyCrashes { get; set; } = true;
    public bool DiscordNotifyPlayers { get; set; }
    public bool DiscordNotifyUpdates { get; set; } = true;
    public bool DiscordNotifyBackups { get; set; } = true;
}
