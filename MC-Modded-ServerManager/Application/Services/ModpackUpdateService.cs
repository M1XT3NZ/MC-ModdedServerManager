using System.IO;
using System.IO.Compression;
using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Core.Options;
using MC_Modded_ServerManager.Infrastructure.CurseForge;
using MC_Modded_ServerManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Application.Services;

public sealed class ModpackUpdateService : IModpackUpdateService
{
    private readonly ICurseForgeService _curseForgeService;
    private readonly ISettingsService _settingsService;
    private readonly IBackupService _backupService;
    private readonly IServerProcessService _serverProcessService;
    private readonly IServerProfileRepository _profileRepository;
    private readonly AppDataPaths _paths;
    private readonly ILogger<ModpackUpdateService> _logger;

    public ModpackUpdateService(
        ICurseForgeService curseForgeService,
        ISettingsService settingsService,
        IBackupService backupService,
        IServerProcessService serverProcessService,
        IServerProfileRepository profileRepository,
        AppDataPaths paths,
        ILogger<ModpackUpdateService> logger)
    {
        _curseForgeService = curseForgeService;
        _settingsService = settingsService;
        _backupService = backupService;
        _serverProcessService = serverProcessService;
        _profileRepository = profileRepository;
        _paths = paths;
        _logger = logger;
    }

    public async Task<OperationResult<UpdateCheckResult>> CheckForUpdateAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        if (!profile.CurseForge.Enabled)
        {
            return OperationResult<UpdateCheckResult>.Fail("CurseForge integration is disabled for this profile.");
        }

        var apiKey = await _settingsService.GetCurseForgeApiKeyAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return OperationResult<UpdateCheckResult>.Fail("CurseForge API key is missing. Add it in Settings.");
        }

        var modpack = await _curseForgeService.ResolveModpackAsync(profile, cancellationToken);
        if (!modpack.Success || modpack.Value is null)
        {
            return OperationResult<UpdateCheckResult>.Fail(modpack.Message);
        }

        CurseForgeModpackFile? latest;
        if (profile.CurseForge.InstallPinnedFile && profile.CurseForge.PinnedFileId.HasValue)
        {
            var pinned = await _curseForgeService.GetFileAsync(apiKey, modpack.Value.ProjectId, profile.CurseForge.PinnedFileId.Value, cancellationToken);
            if (!pinned.Success || pinned.Value is null)
            {
                return OperationResult<UpdateCheckResult>.Fail(pinned.Message);
            }

            latest = pinned.Value;
        }
        else
        {
            var files = await _curseForgeService.GetFilesAsync(profile, cancellationToken);
            if (!files.Success || files.Value is null)
            {
                return OperationResult<UpdateCheckResult>.Fail(files.Message);
            }

            latest = CurseForgeService.FilterCompatibleFiles(files.Value, profile.CurseForge).FirstOrDefault();
            if (latest is null)
            {
                return OperationResult<UpdateCheckResult>.Fail(
                    $"No compatible CurseForge file was found. Total files returned: {files.Value.Count}. " +
                    $"Filters: release={profile.CurseForge.PreferredReleaseType}, " +
                    $"minecraft={(string.IsNullOrWhiteSpace(profile.CurseForge.MinecraftVersion) ? "any" : profile.CurseForge.MinecraftVersion)}, " +
                    $"loader={profile.CurseForge.ModLoader}.");
            }
        }

        if (latest is null)
        {
            return OperationResult<UpdateCheckResult>.Fail("No compatible CurseForge file was found for this profile filters.");
        }

        var installed = profile.InstalledModpack;
        var updateAvailable = installed is null ||
                              installed.FileId != latest.FileId ||
                              installed.FileDate < latest.FileDate;

        return OperationResult<UpdateCheckResult>.Ok(new UpdateCheckResult
        {
            Modpack = modpack.Value,
            LatestFile = latest,
            InstalledVersion = installed,
            UpdateAvailable = updateAvailable,
            Message = updateAvailable ? $"Update available: {latest.DisplayName}" : "Installed modpack is current."
        });
    }

    public async Task<OperationResult<ModpackUpdateResult>> UpdateServerAsync(
        ServerProfile profile,
        ModpackUpdateRequest request,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!profile.CurseForge.Enabled)
        {
            return OperationResult<ModpackUpdateResult>.Fail("CurseForge integration is disabled for this profile.");
        }

        if (string.IsNullOrWhiteSpace(profile.ServerRootFolder))
        {
            return OperationResult<ModpackUpdateResult>.Fail("Server root folder is not configured.");
        }

        Directory.CreateDirectory(profile.ServerRootFolder);

        var apiKey = await _settingsService.GetCurseForgeApiKeyAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return OperationResult<ModpackUpdateResult>.Fail("CurseForge API key is missing. Add it in Settings.");
        }

        var runtime = _serverProcessService.GetRuntimeState(profile);
        var wasRunning = runtime.Status is ServerStatus.Online or ServerStatus.Starting;
        if (wasRunning)
        {
            if (!request.AllowStopRunningServer)
            {
                return OperationResult<ModpackUpdateResult>.Fail("Server must be stopped before updating.");
            }

            progress?.Report(new OperationProgress { Operation = "Update", Detail = "Stopping server", Percent = 2 });
            var stop = await _serverProcessService.StopAsync(profile, new ServerStopOptions
            {
                WarningMessage = "Server update is starting. The server will restart when complete.",
                ForceKillOnTimeout = profile.ForceKillOnStopTimeout,
                Timeout = TimeSpan.FromSeconds(profile.StopTimeoutSeconds)
            }, cancellationToken);
            if (!stop.Success)
            {
                return OperationResult<ModpackUpdateResult>.Fail(stop.Message);
            }
        }

        SetTransientState(profile, ServerStatus.Updating, "Updating");
        var updateRoot = Path.Combine(_paths.Temp, "updates", profile.Id.ToString("N"), Guid.NewGuid().ToString("N"));
        var downloads = Path.Combine(updateRoot, "downloads");
        var extracted = Path.Combine(updateRoot, "extracted");
        var stagingServer = Path.Combine(updateRoot, "server-staging");
        Directory.CreateDirectory(downloads);
        Directory.CreateDirectory(extracted);
        Directory.CreateDirectory(stagingServer);

        string? rollbackFolder = null;
        try
        {
            if (profile.CurseForge.BackupBeforeUpdate)
            {
                progress?.Report(new OperationProgress { Operation = "Update", Detail = "Creating pre-update backup", Percent = 5 });
                var backup = await _backupService.CreateBackupAsync(profile, "Pre-update", progress, cancellationToken);
                if (!backup.Success)
                {
                    return OperationResult<ModpackUpdateResult>.Fail($"Pre-update backup failed: {backup.Message}");
                }
            }

            var check = request.SelectedFile is not null
                ? OperationResult<UpdateCheckResult>.Ok(new UpdateCheckResult { LatestFile = request.SelectedFile, UpdateAvailable = true })
                : await CheckForUpdateAsync(profile, cancellationToken);
            if (!check.Success || check.Value?.LatestFile is null)
            {
                return OperationResult<ModpackUpdateResult>.Fail(check.Message);
            }

            var selectedFile = check.Value.LatestFile;
            var downloadFile = selectedFile;
            if (selectedFile.ServerPackFileId.HasValue)
            {
                var serverPack = await _curseForgeService.GetFileAsync(apiKey, selectedFile.ProjectId, selectedFile.ServerPackFileId.Value, cancellationToken);
                if (serverPack.Success && serverPack.Value is not null)
                {
                    downloadFile = serverPack.Value;
                }
            }
            else if (selectedFile.IsServerPack)
            {
                downloadFile = selectedFile;
            }

            progress?.Report(new OperationProgress { Operation = "Update", Detail = $"Downloading {downloadFile.DisplayName}", Percent = 15 });
            var zip = await _curseForgeService.DownloadFileAsync(apiKey, downloadFile, downloads, progress, cancellationToken);
            if (!zip.Success || zip.Value is null)
            {
                return OperationResult<ModpackUpdateResult>.Fail(zip.Message);
            }

            progress?.Report(new OperationProgress { Operation = "Update", Detail = "Extracting modpack", Percent = 35 });
            await Task.Run(() => ZipFile.ExtractToDirectory(zip.Value, extracted), cancellationToken);

            var manifest = await _curseForgeService.ReadManifestAsync(extracted, cancellationToken);
            CurseForgeManifest? parsedManifest = null;
            if (manifest.Success && manifest.Value is not null)
            {
                parsedManifest = manifest.Value;
                await BuildServerFromManifestAsync(apiKey, parsedManifest, extracted, stagingServer, progress, cancellationToken);
            }
            else
            {
                CopyDirectory(extracted, stagingServer, cancellationToken);
            }

            WriteInstallGuidanceIfNeeded(profile, parsedManifest, stagingServer);

            progress?.Report(new OperationProgress { Operation = "Update", Detail = "Comparing file changes", Percent = 65 });
            var changes = CompareDirectories(profile.ServerRootFolder, stagingServer, profile).ToList();
            if (profile.CurseForge.UpdateStrategy == UpdateStrategy.StagingPreview)
            {
                return OperationResult<ModpackUpdateResult>.Ok(new ModpackUpdateResult
                {
                    Changes = changes,
                    RollbackFolder = string.Empty
                }, "Staging preview completed. No files were changed.");
            }

            rollbackFolder = CreateRollbackFolder(profile);
            progress?.Report(new OperationProgress { Operation = "Update", Detail = "Applying update", Percent = 75 });
            ApplyChanges(profile.ServerRootFolder, stagingServer, rollbackFolder, changes, profile, cancellationToken);

            var installed = new InstalledModpackVersion
            {
                ProjectId = selectedFile.ProjectId,
                FileId = selectedFile.FileId,
                Name = check.Value.Modpack?.Name ?? parsedManifest?.Name ?? selectedFile.DisplayName,
                Version = parsedManifest?.Version ?? selectedFile.DisplayName,
                FileDate = selectedFile.FileDate,
                InstalledAt = DateTimeOffset.UtcNow,
                MinecraftVersion = parsedManifest?.MinecraftVersion ?? profile.CurseForge.MinecraftVersion,
                ModLoader = parsedManifest?.ModLoaderId ?? profile.CurseForge.ModLoader.ToString()
            };
            profile.InstalledModpack = installed;
            await _profileRepository.SaveAsync(profile, cancellationToken);

            if (request.RestartAfterUpdate || profile.CurseForge.RestartAfterUpdate || wasRunning)
            {
                progress?.Report(new OperationProgress { Operation = "Update", Detail = "Starting server", Percent = 95 });
                await _serverProcessService.StartAsync(profile, cancellationToken);
            }

            progress?.Report(new OperationProgress { Operation = "Update", Detail = "Complete", Percent = 100 });
            return OperationResult<ModpackUpdateResult>.Ok(new ModpackUpdateResult
            {
                InstalledVersion = installed,
                RollbackFolder = rollbackFolder,
                Changes = changes
            }, "Server updated.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Update failed for {ServerName}", profile.ServerName);
            if (!string.IsNullOrWhiteSpace(rollbackFolder))
            {
                TryRestoreRollback(profile.ServerRootFolder, rollbackFolder);
            }

            return OperationResult<ModpackUpdateResult>.Fail($"Update failed and rollback was attempted: {ex.Message}", ex);
        }
        finally
        {
            TryDeleteDirectory(updateRoot);
            var finalState = _serverProcessService.GetRuntimeState(profile);
            if (finalState.Status == ServerStatus.Updating)
            {
                SetTransientState(profile, ServerStatus.Offline, "Offline");
            }
        }
    }

    private async Task BuildServerFromManifestAsync(
        string apiKey,
        CurseForgeManifest manifest,
        string extracted,
        string stagingServer,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(stagingServer);
        var modsFolder = Path.Combine(stagingServer, "mods");
        Directory.CreateDirectory(modsFolder);

        for (var i = 0; i < manifest.Files.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifestFile = manifest.Files[i];
            var file = await _curseForgeService.GetFileAsync(apiKey, manifestFile.ProjectId, manifestFile.FileId, cancellationToken);
            if (!file.Success || file.Value is null)
            {
                if (manifestFile.Required)
                {
                    throw new InvalidOperationException(file.Message);
                }

                continue;
            }

            if (!file.Value.IsAvailable)
            {
                throw new InvalidOperationException($"CurseForge file {manifestFile.ProjectId}/{manifestFile.FileId} is not available for download.");
            }

            var download = await _curseForgeService.DownloadFileAsync(apiKey, file.Value, modsFolder, progress, cancellationToken);
            if (!download.Success)
            {
                throw new InvalidOperationException($"Failed to download manifest file {manifestFile.ProjectId}/{manifestFile.FileId}: {download.Message}");
            }
            progress?.Report(new OperationProgress
            {
                Operation = "Update",
                Detail = $"Downloaded mod {i + 1} of {manifest.Files.Count}",
                Percent = 35 + ((i + 1d) / Math.Max(1, manifest.Files.Count)) * 25
            });
        }

        var overrides = Path.Combine(extracted, manifest.OverridesFolder);
        if (Directory.Exists(overrides))
        {
            CopyDirectory(overrides, stagingServer, cancellationToken);
        }
    }

    private static IEnumerable<FileChangePreview> CompareDirectories(string currentRoot, string stagingRoot, ServerProfile profile)
    {
        var stagingFiles = Directory.EnumerateFiles(stagingRoot, "*", SearchOption.AllDirectories).ToList();
        var stagingRelative = stagingFiles.Select(file => Path.GetRelativePath(stagingRoot, file)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var stagingFile in stagingFiles)
        {
            var relative = Path.GetRelativePath(stagingRoot, stagingFile);
            var current = Path.Combine(currentRoot, relative);
            var protectedPath = IsProtected(relative, profile);
            if (protectedPath)
            {
                yield return new FileChangePreview
                {
                    RelativePath = relative,
                    ChangeKind = FileChangeKind.Preserved,
                    ExistingLength = File.Exists(current) ? new FileInfo(current).Length : null,
                    NewLength = new FileInfo(stagingFile).Length
                };
                continue;
            }

            if (!File.Exists(current))
            {
                yield return new FileChangePreview
                {
                    RelativePath = relative,
                    ChangeKind = FileChangeKind.Added,
                    NewLength = new FileInfo(stagingFile).Length
                };
                continue;
            }

            var currentInfo = new FileInfo(current);
            var stagingInfo = new FileInfo(stagingFile);
            if (currentInfo.Length == stagingInfo.Length && currentInfo.LastWriteTimeUtc == stagingInfo.LastWriteTimeUtc)
            {
                yield return new FileChangePreview
                {
                    RelativePath = relative,
                    ChangeKind = FileChangeKind.Unchanged,
                    ExistingLength = currentInfo.Length,
                    NewLength = stagingInfo.Length
                };
            }
            else
            {
                yield return new FileChangePreview
                {
                    RelativePath = relative,
                    ChangeKind = FileChangeKind.Updated,
                    ExistingLength = currentInfo.Length,
                    NewLength = stagingInfo.Length
                };
            }
        }

        if (profile.CurseForge.UpdateStrategy != UpdateStrategy.FullUpdate)
        {
            yield break;
        }

        foreach (var currentFile in Directory.EnumerateFiles(currentRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(currentRoot, currentFile);
            if (!stagingRelative.Contains(relative) && !IsProtected(relative, profile))
            {
                yield return new FileChangePreview
                {
                    RelativePath = relative,
                    ChangeKind = FileChangeKind.Removed,
                    ExistingLength = new FileInfo(currentFile).Length
                };
            }
        }
    }

    private static void ApplyChanges(
        string currentRoot,
        string stagingRoot,
        string rollbackRoot,
        IReadOnlyList<FileChangePreview> changes,
        ServerProfile profile,
        CancellationToken cancellationToken)
    {
        foreach (var change in changes.Where(change => change.ChangeKind != FileChangeKind.Unchanged && change.ChangeKind != FileChangeKind.Preserved))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.Combine(currentRoot, change.RelativePath);
            ValidateInsideRoot(currentRoot, target);

            if (change.ChangeKind is FileChangeKind.Updated or FileChangeKind.Removed)
            {
                BackupExistingFile(currentRoot, rollbackRoot, change.RelativePath);
            }

            if (change.ChangeKind == FileChangeKind.Removed)
            {
                if (File.Exists(target))
                {
                    File.Delete(target);
                }

                continue;
            }

            var source = Path.Combine(stagingRoot, change.RelativePath);
            ValidateInsideRoot(stagingRoot, source);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: true);
        }
    }

    private static void BackupExistingFile(string currentRoot, string rollbackRoot, string relativePath)
    {
        var source = Path.Combine(currentRoot, relativePath);
        if (!File.Exists(source))
        {
            return;
        }

        var target = Path.Combine(rollbackRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target, overwrite: true);
    }

    private static bool IsProtected(string relativePath, ServerProfile profile)
    {
        var normalized = relativePath.Replace('\\', '/');
        if (!profile.CurseForge.OverwriteAdminFiles &&
            ProtectedServerPaths.AlwaysProtectedFiles.Any(file => string.Equals(file, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return ProtectedServerPaths.AlwaysProtectedDirectories.Any(directory =>
            normalized.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase));
    }

    private static void CopyDirectory(string sourceRoot, string targetRoot, CancellationToken cancellationToken)
    {
        foreach (var directory in Directory.EnumerateDirectories(sourceRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourceRoot, directory);
            Directory.CreateDirectory(Path.Combine(targetRoot, relative));
        }

        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourceRoot, file);
            var destination = Path.Combine(targetRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private static void WriteInstallGuidanceIfNeeded(ServerProfile profile, CurseForgeManifest? manifest, string stagingServer)
    {
        if (manifest is null)
        {
            return;
        }

        var hasJar = Directory.EnumerateFiles(stagingServer, "*.jar", SearchOption.TopDirectoryOnly).Any();
        if (hasJar)
        {
            return;
        }

        var guidance = Path.Combine(stagingServer, "SERVER_INSTALL_REQUIRED.txt");
        File.WriteAllText(guidance,
            "This CurseForge pack did not include a ready-to-run server jar.\n" +
            $"Minecraft: {manifest.MinecraftVersion}\n" +
            $"Modloader: {manifest.ModLoaderId}\n\n" +
            "Install the matching Forge, NeoForge, Fabric, or Quilt server loader into this server folder, then set the profile jar or startup script path.\n" +
            "The manager preserved world and admin files during this update.\n");
    }

    private string CreateRollbackFolder(ServerProfile profile)
    {
        var rollback = Path.Combine(profile.ServerRootFolder, "update-rollbacks", DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
        Directory.CreateDirectory(rollback);
        return rollback;
    }

    private static void TryRestoreRollback(string currentRoot, string rollbackRoot)
    {
        if (!Directory.Exists(rollbackRoot))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(rollbackRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(rollbackRoot, file);
            var target = Path.Combine(currentRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private void SetTransientState(ServerProfile profile, ServerStatus status, string message)
    {
        var state = _serverProcessService.GetRuntimeState(profile);
        state.Status = status;
        state.StatusMessage = message;
    }

    private static void ValidateInsideRoot(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Path escapes server root: {path}");
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
