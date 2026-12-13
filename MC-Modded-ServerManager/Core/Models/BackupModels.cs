namespace MC_Modded_ServerManager.Core.Models;

public sealed class BackupSettings
{
    public bool Enabled { get; set; } = true;
    public string BackupDirectory { get; set; } = string.Empty;
    public bool IncludeConfigFolder { get; set; } = true;
    public bool ExcludeLogs { get; set; } = true;
    public bool ExcludeCrashReports { get; set; } = true;
    public bool ExcludeLibrariesAndCache { get; set; } = true;
    public int KeepLastBackups { get; set; } = 10;
    public int DeleteBackupsOlderThanDays { get; set; } = 30;

    /// <summary>Second folder (another drive or a network share) that each backup is also copied to; empty = off.</summary>
    public string CopyToDirectory { get; set; } = string.Empty;
}

public sealed class BackupEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ServerId { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string Reason { get; set; } = string.Empty;
}
