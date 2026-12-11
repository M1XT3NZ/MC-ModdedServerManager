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
}
