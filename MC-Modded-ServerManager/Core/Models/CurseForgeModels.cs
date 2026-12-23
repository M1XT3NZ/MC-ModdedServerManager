using MC_Modded_ServerManager.Core.Enums;

namespace MC_Modded_ServerManager.Core.Models;

public sealed class CurseForgeModpackSettings
{
    public bool Enabled { get; set; }
    public string ModpackReference { get; set; } = string.Empty;
    public int? ProjectId { get; set; }
    public int? PinnedFileId { get; set; }
    public ModpackUpdateMode UpdateMode { get; set; } = ModpackUpdateMode.ManualOnly;
    public int CheckEveryHours { get; set; } = 12;
    public CurseForgeReleaseType PreferredReleaseType { get; set; } = CurseForgeReleaseType.Release;
    public string MinecraftVersion { get; set; } = string.Empty;
    public ModLoaderType ModLoader { get; set; } = ModLoaderType.Unknown;
    public bool InstallPinnedFile { get; set; }
    public UpdateStrategy UpdateStrategy { get; set; } = UpdateStrategy.SafeUpdate;
    public bool BackupBeforeUpdate { get; set; } = true;
    public bool RestartAfterUpdate { get; set; } = false;
    public bool OverwriteAdminFiles { get; set; } = false;
}

public sealed class CurseForgeModpack
{
    public int ProjectId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string WebsiteUrl { get; set; } = string.Empty;
}

public sealed class CurseForgeModpackFile
{
    public int ProjectId { get; set; }
    public int FileId { get; set; }
    public int? ServerPackFileId { get; set; }
    public int? ParentProjectFileId { get; set; }
    public int? AlternateFileId { get; set; }
    public bool IsAvailable { get; set; } = true;
    public bool IsServerPack { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public CurseForgeReleaseType ReleaseType { get; set; } = CurseForgeReleaseType.Release;
    public DateTimeOffset FileDate { get; set; }
    public long FileLength { get; set; }
    public List<string> GameVersions { get; set; } = new();
    public List<CurseForgeFileHash> Hashes { get; set; } = new();
    public List<CurseForgeFileDependency> Dependencies { get; set; } = new();
}

public sealed class CurseForgeFileHash
{
    public int Algo { get; set; }
    public string Value { get; set; } = string.Empty;
}

public sealed class CurseForgeFileDependency
{
    public int ModId { get; set; }
    public int RelationType { get; set; }
}

public sealed class CurseForgeManifest
{
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string MinecraftVersion { get; set; } = string.Empty;
    public string ModLoaderId { get; set; } = string.Empty;
    public string OverridesFolder { get; set; } = "overrides";
    public List<CurseForgeManifestFile> Files { get; set; } = new();
}

public sealed class CurseForgeManifestFile
{
    public int ProjectId { get; set; }
    public int FileId { get; set; }
    public bool Required { get; set; } = true;
}

public sealed class InstalledModpackVersion
{
    public int ProjectId { get; set; }
    public int FileId { get; set; }
    public int? ClientFileId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public DateTimeOffset InstalledAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset FileDate { get; set; }
    public string MinecraftVersion { get; set; } = string.Empty;
    public string ModLoader { get; set; } = string.Empty;
}

public sealed class UpdateCheckResult
{
    public bool UpdateAvailable { get; set; }
    public string Message { get; set; } = string.Empty;
    public CurseForgeModpack? Modpack { get; set; }
    public CurseForgeModpackFile? LatestFile { get; set; }
    public InstalledModpackVersion? InstalledVersion { get; set; }
}

public sealed class ModpackUpdateRequest
{
    public bool RestartAfterUpdate { get; init; }
    public bool AllowStopRunningServer { get; init; } = true;
    public CurseForgeModpackFile? SelectedFile { get; init; }
}

public sealed class IncompleteModpackRollbackException(string message, Exception cause) : Exception(message, cause);

public sealed class ModpackUpdateResult
{
    public InstalledModpackVersion? InstalledVersion { get; set; }
    public string RollbackFolder { get; set; } = string.Empty;
    public IReadOnlyList<FileChangePreview> Changes { get; set; } = Array.Empty<FileChangePreview>();
}

public sealed class FileChangePreview
{
    public string RelativePath { get; set; } = string.Empty;
    public FileChangeKind ChangeKind { get; set; }
    public long? ExistingLength { get; set; }
    public long? NewLength { get; set; }
}

/// <summary>A mod found by a CurseForge search.</summary>
public sealed class CurseForgeModResult
{
    public int ProjectId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public long DownloadCount { get; set; }
    public string WebsiteUrl { get; set; } = string.Empty;

    public string DownloadsText => DownloadCount switch
    {
        >= 1_000_000 => $"{DownloadCount / 1_000_000d:0.#}M downloads",
        >= 1_000 => $"{DownloadCount / 1_000d:0.#}K downloads",
        _ => $"{DownloadCount} downloads"
    };
}
