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
    private readonly IModLoaderInstallerService _modLoaderInstaller;
    private readonly AppDataPaths _paths;
    private readonly ILogger<ModpackUpdateService> _logger;

    private readonly INotificationService _notifications;
    private readonly IExtraModService _extraMods;

    public ModpackUpdateService(
        ICurseForgeService curseForgeService,
        ISettingsService settingsService,
        IBackupService backupService,
        IServerProcessService serverProcessService,
        IServerProfileRepository profileRepository,
        IModLoaderInstallerService modLoaderInstaller,
        INotificationService notifications,
        IExtraModService extraMods,
        AppDataPaths paths,
        ILogger<ModpackUpdateService> logger)
    {
        _notifications = notifications;
        _extraMods = extraMods;
        _curseForgeService = curseForgeService;
        _settingsService = settingsService;
        _backupService = backupService;
        _serverProcessService = serverProcessService;
        _profileRepository = profileRepository;
        _modLoaderInstaller = modLoaderInstaller;
        _paths = paths;
        _logger = logger;
    }

    public async Task<OperationResult<UpdateCheckResult>> CheckForUpdateAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        if (!profile.CurseForge.Enabled)
        {
            return OperationResult<UpdateCheckResult>.Fail("CurseForge updates are off for this server. Turn them on under Updates.");
        }

        var apiKey = await _settingsService.GetCurseForgeApiKeyAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return OperationResult<UpdateCheckResult>.Fail(await _settingsService.GetMissingApiKeyMessageAsync(cancellationToken));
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

            var resolvedPinned = await _curseForgeService.ResolveServerPackFileAsync(apiKey, pinned.Value, cancellationToken);
            // Without a server pack, keep the client file; the update builds the server from its manifest.
            latest = resolvedPinned.Success && resolvedPinned.Value is not null ? resolvedPinned.Value : pinned.Value;
        }
        else
        {
            var latestServerPack = await _curseForgeService.GetLatestServerPackFileAsync(modpack.Value.ProjectId, profile.CurseForge, cancellationToken);
            if (!latestServerPack.Success || latestServerPack.Value is null)
            {
                return OperationResult<UpdateCheckResult>.Fail(latestServerPack.Message);
            }

            latest = latestServerPack.Value;
        }

        if (latest is null)
        {
            return OperationResult<UpdateCheckResult>.Fail("No compatible CurseForge file was found for this profile filters.");
        }

        var installed = profile.InstalledModpack;
        var updateAvailable = installed is null || !IsSameVersion(installed, latest);

        return OperationResult<UpdateCheckResult>.Ok(new UpdateCheckResult
        {
            Modpack = modpack.Value,
            LatestFile = latest,
            InstalledVersion = installed,
            UpdateAvailable = updateAvailable,
            Message = updateAvailable ? $"Update available: {latest.DisplayName}" : "Installed modpack is current."
        });
    }

    private static bool IsSameVersion(InstalledModpackVersion installed, CurseForgeModpackFile latest)
    {
        // Older installs stored the client file id; newer ones store the server pack id plus the client id.
        var installedIds = new[] { (int?)installed.FileId, installed.ClientFileId }
            .Where(id => id is > 0)
            .ToHashSet();
        var latestIds = new[] { (int?)latest.FileId, latest.ParentProjectFileId, latest.AlternateFileId }
            .Where(id => id is > 0);
        return latestIds.Any(installedIds.Contains);
    }

    public async Task<OperationResult<ModpackUpdateResult>> UpdateServerAsync(
        ServerProfile profile,
        ModpackUpdateRequest request,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var firstInstall = profile.InstalledModpack is null;
        var result = await UpdateServerCoreAsync(profile, request, progress, cancellationToken);
        if (result.Success && result.Value?.InstalledVersion is { } installed)
        {
            _notifications.Notify(NotificationKind.Update, firstInstall
                ? $"📦 **{profile.ServerName}**: installed {installed.Name} {installed.Version}."
                : $"📦 **{profile.ServerName}** updated to {installed.Name} {installed.Version}.");
        }
        else if (!result.Success)
        {
            _notifications.Notify(NotificationKind.Update, $"⚠️ **{profile.ServerName}**: modpack update failed. {result.Message}");
        }

        return result;
    }

    private async Task<OperationResult<ModpackUpdateResult>> UpdateServerCoreAsync(
        ServerProfile profile,
        ModpackUpdateRequest request,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!profile.CurseForge.Enabled)
        {
            return OperationResult<ModpackUpdateResult>.Fail("CurseForge updates are off for this server. Turn them on under Updates.");
        }

        if (string.IsNullOrWhiteSpace(profile.ServerRootFolder))
        {
            return OperationResult<ModpackUpdateResult>.Fail("Server root folder is not configured.");
        }

        Directory.CreateDirectory(profile.ServerRootFolder);

        var apiKey = await _settingsService.GetCurseForgeApiKeyAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return OperationResult<ModpackUpdateResult>.Fail(await _settingsService.GetMissingApiKeyMessageAsync(cancellationToken));
        }

        // Checked before stopping the server, so a full disk never leaves it offline for nothing.
        // Server packs unpack to a few GB at most; the staging copy and the server folder both need room.
        foreach (var (folder, purpose) in new[] { (_paths.Temp, "the update download"), (profile.ServerRootFolder, "the updated server files") })
        {
            var space = DiskSpace.Require(folder, 3 * DiskSpace.Gigabyte, purpose);
            if (!space.Success)
            {
                return OperationResult<ModpackUpdateResult>.Fail(space.Message);
            }
        }

        var updateRoot = Path.Combine(_paths.Temp, "updates", profile.Id.ToString("N"), Guid.NewGuid().ToString("N"));
        var downloads = Path.Combine(updateRoot, "downloads");
        var extracted = Path.Combine(updateRoot, "extracted");
        var stagingServer = Path.Combine(updateRoot, "server-staging");
        Directory.CreateDirectory(downloads);
        Directory.CreateDirectory(extracted);
        Directory.CreateDirectory(stagingServer);

        string? rollbackFolder = null;
        IReadOnlyList<FileChangePreview> appliedChanges = [];
        var wasRunning = false;
        var stopped = false;
        var restarted = false;
        try
        {
            // Everything up to the file swap happens while the server keeps running: a failed download or a
            // preview never takes it offline.
            var check = request.SelectedFile is not null
                ? OperationResult<UpdateCheckResult>.Ok(new UpdateCheckResult { LatestFile = request.SelectedFile, UpdateAvailable = true })
                : await CheckForUpdateAsync(profile, cancellationToken);
            if (!check.Success || check.Value?.LatestFile is null)
            {
                return OperationResult<ModpackUpdateResult>.Fail(check.Message);
            }

            // Nothing to do: don't stop the server to reinstall the same version.
            if (request.SelectedFile is null && profile.InstalledModpack is not null && !check.Value.UpdateAvailable)
            {
                return OperationResult<ModpackUpdateResult>.Ok(new ModpackUpdateResult { RollbackFolder = string.Empty }, check.Value.Message);
            }

            var selectedFile = check.Value.LatestFile;
            var downloadFile = selectedFile;
            if (!downloadFile.IsServerPack)
            {
                var resolved = await _curseForgeService.ResolveServerPackFileAsync(apiKey, downloadFile, cancellationToken);
                if (resolved.Success && resolved.Value is not null)
                {
                    downloadFile = resolved.Value;
                }
                else
                {
                    _logger.LogInformation(
                        "No server pack for {ProjectId}/{FileId}; building the server from the client pack manifest. {Message}",
                        downloadFile.ProjectId,
                        downloadFile.FileId,
                        resolved.Message);
                }
            }

            progress?.Report(new OperationProgress { Operation = "Update", Detail = $"Downloading {downloadFile.DisplayName}", Percent = 15 });
            var zip = await _curseForgeService.DownloadFileAsync(apiKey, downloadFile, downloads, progress, cancellationToken);
            if (!zip.Success || zip.Value is null)
            {
                return OperationResult<ModpackUpdateResult>.Fail(zip.Message);
            }

            progress?.Report(new OperationProgress { Operation = "Update", Detail = "Extracting modpack", Percent = 35 });
            await Task.Run(() => ZipFile.ExtractToDirectory(zip.Value, extracted), cancellationToken);

            // Some server packs are a zip holding just another zip (Prominence II): unpack the inner one.
            if (Directory.GetDirectories(extracted).Length == 0 && Directory.GetFiles(extracted) is [var inner] &&
                inner.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var innerFolder = Path.Combine(extracted, "inner");
                await Task.Run(() => ZipFile.ExtractToDirectory(inner, innerFolder), cancellationToken);
                File.Delete(inner);
            }

            var contentRoot = FindContentRoot(extracted);
            var manifest = await _curseForgeService.ReadManifestAsync(contentRoot, cancellationToken);
            var parsedManifest = manifest.Success && manifest.Value is not null ? manifest.Value : null;
            if (parsedManifest is not null && IsClientPack(contentRoot, parsedManifest))
            {
                await BuildServerFromManifestAsync(apiKey, parsedManifest, contentRoot, stagingServer, progress, cancellationToken);
            }
            else
            {
                CopyDirectory(contentRoot, stagingServer, cancellationToken);
            }

            EnsureEulaAccepted(stagingServer);
            ModLoaderInstallResult? loaderInstall = null;
            if (parsedManifest is not null && NeedsModLoaderInstall(stagingServer))
            {
                var install = await _modLoaderInstaller.InstallServerAsync(
                    profile,
                    parsedManifest.MinecraftVersion,
                    parsedManifest.ModLoaderId,
                    stagingServer,
                    progress,
                    cancellationToken);
                if (install.Success && install.Value is not null)
                {
                    loaderInstall = install.Value;
                }
                else
                {
                    _logger.LogWarning("Automatic modloader install failed for {ServerName}: {Message}", profile.ServerName, install.Message);
                    WriteInstallGuidance(parsedManifest, stagingServer, install.Message);
                }
            }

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

            var runtime = _serverProcessService.GetRuntimeState(profile);
            wasRunning = runtime.Status is ServerStatus.Online or ServerStatus.Starting;
            if (wasRunning)
            {
                if (!request.AllowStopRunningServer)
                {
                    return OperationResult<ModpackUpdateResult>.Fail("Server must be stopped before updating.");
                }

                progress?.Report(new OperationProgress { Operation = "Update", Detail = "Stopping server", Percent = 70 });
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

                stopped = true;
            }

            SetTransientState(profile, ServerStatus.Updating, "Updating");
            if (profile.CurseForge.BackupBeforeUpdate)
            {
                progress?.Report(new OperationProgress { Operation = "Update", Detail = "Creating pre-update backup", Percent = 72 });
                var backup = await _backupService.CreateBackupAsync(profile, "Pre-update", progress, cancellationToken);
                if (!backup.Success)
                {
                    return OperationResult<ModpackUpdateResult>.Fail($"Pre-update backup failed: {backup.Message}");
                }
            }

            rollbackFolder = CreateRollbackFolder(profile);
            appliedChanges = changes;
            progress?.Report(new OperationProgress { Operation = "Update", Detail = "Applying update", Percent = 75 });
            ApplyChanges(profile.ServerRootFolder, stagingServer, rollbackFolder, changes, profile, cancellationToken);
            WritePackFileList(profile.ServerRootFolder, stagingServer);
            ConfigureStartupScriptIfPresent(profile, stagingServer);
            if (loaderInstall?.ServerJar is not null)
            {
                ConfigureLoaderJar(profile, loaderInstall.ServerJar);
            }

            var installed = new InstalledModpackVersion
            {
                ProjectId = downloadFile.ProjectId,
                FileId = downloadFile.FileId,
                ClientFileId = selectedFile.FileId != downloadFile.FileId
                    ? selectedFile.FileId
                    : downloadFile.ParentProjectFileId,
                Name = check.Value.Modpack?.Name ?? parsedManifest?.Name ?? downloadFile.DisplayName,
                Version = parsedManifest?.Version ?? downloadFile.DisplayName,
                FileDate = downloadFile.FileDate,
                InstalledAt = DateTimeOffset.UtcNow,
                MinecraftVersion = parsedManifest?.MinecraftVersion ?? profile.CurseForge.MinecraftVersion,
                ModLoader = parsedManifest?.ModLoaderId ?? profile.CurseForge.ModLoader.ToString()
            };
            // Only what the update changed: the installed version and how the server is launched.
            var useScript = profile.UseStartupScript;
            var scriptPath = profile.StartupScriptPath;
            var jarPath = profile.ServerJarPath;
            await _profileRepository.UpdateAsync(profile, p =>
            {
                p.InstalledModpack = installed;
                p.UseStartupScript = useScript;
                p.StartupScriptPath = scriptPath;
                p.ServerJarPath = jarPath;
                // The new pack version may use another modloader version or other files: the next start runs the
                // pack's script once more and records its Java command again.
                p.RecordedLaunch = null;
            }, cancellationToken);

            // Mods added under Mods are not part of the pack: put them back (a Full update or a pack that
            // replaced the mods folder removes them) and warn about version mismatches.
            var extraModWarnings = _extraMods.RestoreInto(profile);
            foreach (var warning in extraModWarnings)
            {
                _logger.LogWarning("Extra mod after update of {ServerName}: {Warning}", profile.ServerName, warning);
            }

            if (request.RestartAfterUpdate || profile.CurseForge.RestartAfterUpdate || wasRunning)
            {
                progress?.Report(new OperationProgress { Operation = "Update", Detail = "Starting server", Percent = 95 });
                await _serverProcessService.StartAsync(profile, cancellationToken);
                restarted = true;
            }

            progress?.Report(new OperationProgress { Operation = "Update", Detail = "Complete", Percent = 100 });
            return OperationResult<ModpackUpdateResult>.Ok(new ModpackUpdateResult
            {
                InstalledVersion = installed,
                RollbackFolder = rollbackFolder,
                Changes = changes
            }, extraModWarnings.Count == 0 ? "Server updated." : $"Server updated. {string.Join(" ", extraModWarnings)}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Update failed for {ServerName}", profile.ServerName);
            if (!string.IsNullOrWhiteSpace(rollbackFolder))
            {
                if (!TryRestoreRollback(profile.ServerRootFolder, rollbackFolder, appliedChanges))
                {
                    var failure = new IncompleteModpackRollbackException("Rollback incomplete. Inspect the server files before starting.", ex);
                    return OperationResult<ModpackUpdateResult>.Fail(failure.Message, failure);
                }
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

            // The update stopped the server and then failed: bring it back on the files it had.
            if (stopped && !restarted)
            {
                _logger.LogInformation("Starting {ServerName} again after the failed update", profile.ServerName);
                await _serverProcessService.StartAsync(profile, CancellationToken.None);
            }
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

        // Files to remove. Mod jars carry their version in the name, so keeping files the new version dropped
        // leaves two copies of a mod and the server refuses to start.
        var previousPackFiles = ReadPackFileList(currentRoot);
        var full = profile.CurseForge.UpdateStrategy == UpdateStrategy.FullUpdate;
        foreach (var currentFile in Directory.EnumerateFiles(currentRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(currentRoot, currentFile);
            if (stagingRelative.Contains(relative) || IsProtected(relative, profile) || IsKeptOnFullUpdate(currentRoot, relative))
            {
                continue;
            }

            var normalized = relative.Replace('\\', '/');
            if (profile.ExtraMods.Any(mod => normalized.Equals($"mods/{mod.FileName}", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            var removable = full ||
                            // Safe: only what the previous version installed; files added by hand stay.
                            (previousPackFiles?.Contains(normalized) ?? false) ||
                            // No record yet (installed by an older version of the manager): stale mod jars only.
                            (previousPackFiles is null && normalized.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) &&
                             normalized.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && normalized.Count(c => c == '/') == 1);
            if (removable)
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

    /// <summary>Server-side data a full update must not delete even though the pack doesn't contain it.</summary>
    private static bool IsKeptOnFullUpdate(string serverRoot, string relative)
    {
        var normalized = relative.Replace('\\', '/');
        var keptFolders = Infrastructure.Backups.BackupService.WorldDirectories(serverRoot)
            .Concat(["logs", "crash-reports", "local", "journeymap", "backups"]);
        return keptFolders.Any(folder => normalized.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)) ||
               normalized.Equals(PackFileList, StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("eula.txt", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("user_jvm_args.txt", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("server.properties", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Records which files came from the pack, so the next update can tell them from files added by hand.</summary>
    private const string PackFileList = ".manager-pack-files.txt";

    private static HashSet<string>? ReadPackFileList(string serverRoot)
    {
        var path = Path.Combine(serverRoot, PackFileList);
        return File.Exists(path)
            ? File.ReadAllLines(path).Where(line => line.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
    }

    private static void WritePackFileList(string serverRoot, string stagingRoot) =>
        File.WriteAllLines(
            Path.Combine(serverRoot, PackFileList),
            Directory.EnumerateFiles(stagingRoot, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(stagingRoot, file).Replace('\\', '/'))
                .Order(StringComparer.OrdinalIgnoreCase));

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

    private static bool NeedsModLoaderInstall(string stagingServer)
        => FindStartupScript(stagingServer) is null &&
           !Directory.EnumerateFiles(stagingServer, "*.jar", SearchOption.TopDirectoryOnly).Any();

    private static void WriteInstallGuidance(CurseForgeManifest manifest, string stagingServer, string reason)
    {
        var guidance = Path.Combine(stagingServer, "SERVER_INSTALL_REQUIRED.txt");
        File.WriteAllText(guidance,
            "This CurseForge pack did not include a ready-to-run server, and the automatic modloader install failed.\n" +
            $"Reason: {reason}\n\n" +
            $"Minecraft: {manifest.MinecraftVersion}\n" +
            $"Modloader: {manifest.ModLoaderId}\n\n" +
            "Install the matching Forge, NeoForge, Fabric, or Quilt server loader into this server folder, then set the profile jar or startup script path.\n" +
            "The manager preserved world and admin files during this update.\n");
    }

    /// <summary>Points the profile at a freshly installed loader jar unless the user configured their own launch.</summary>
    private static void ConfigureLoaderJar(ServerProfile profile, string relativeJar)
    {
        if (!File.Exists(Path.Combine(profile.ServerRootFolder, relativeJar)))
        {
            return;
        }

        var scriptWorks = profile.UseStartupScript &&
                          !string.IsNullOrWhiteSpace(profile.StartupScriptPath) &&
                          File.Exists(ResolveProfilePath(profile.ServerRootFolder, profile.StartupScriptPath));
        if (scriptWorks)
        {
            return;
        }

        var configuredJar = string.IsNullOrWhiteSpace(profile.ServerJarPath)
            ? null
            : ResolveProfilePath(profile.ServerRootFolder, profile.ServerJarPath);
        var userJar = configuredJar is not null && File.Exists(configuredJar) && !IsLoaderJarName(Path.GetFileName(configuredJar));
        if (userJar)
        {
            return;
        }

        profile.UseStartupScript = false;
        profile.ServerJarPath = relativeJar;
    }

    private static bool IsLoaderJarName(string fileName)
        => fileName.StartsWith("forge-", StringComparison.OrdinalIgnoreCase) ||
           fileName.StartsWith("neoforge-", StringComparison.OrdinalIgnoreCase) ||
           fileName.Equals("fabric-server-launch.jar", StringComparison.OrdinalIgnoreCase) ||
           fileName.Equals("quilt-server-launch.jar", StringComparison.OrdinalIgnoreCase);

    private static void ConfigureStartupScriptIfPresent(ServerProfile profile, string stagingServer)
    {
        var script = FindStartupScript(stagingServer);
        if (script is null)
        {
            return;
        }

        var currentScriptExists = profile.UseStartupScript &&
                                  !string.IsNullOrWhiteSpace(profile.StartupScriptPath) &&
                                  File.Exists(ResolveProfilePath(profile.ServerRootFolder, profile.StartupScriptPath));
        if (currentScriptExists)
        {
            return;
        }

        // Respect a working jar launch and its JVM settings.
        var jarLaunchConfigured = !profile.UseStartupScript &&
                                  !string.IsNullOrWhiteSpace(profile.ServerJarPath) &&
                                  File.Exists(ResolveProfilePath(profile.ServerRootFolder, profile.ServerJarPath));
        if (jarLaunchConfigured)
        {
            return;
        }

        var relativeScript = Path.GetRelativePath(stagingServer, script);
        if (!File.Exists(Path.Combine(profile.ServerRootFolder, relativeScript)))
        {
            return;
        }

        profile.UseStartupScript = true;
        profile.StartupScriptPath = relativeScript;
    }

    private static string ResolveProfilePath(string root, string path)
        => Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(root, path));

    private static string FindContentRoot(string extracted)
    {
        var root = extracted;
        while (!Directory.EnumerateFiles(root).Any())
        {
            var directories = Directory.GetDirectories(root);
            if (directories.Length != 1)
            {
                break;
            }

            root = directories[0];
        }

        return root;
    }

    private static bool IsClientPack(string contentRoot, CurseForgeManifest manifest)
    {
        // A client export has manifest.json plus overrides/, but no mods folder of its own.
        return manifest.Files.Count > 0 &&
               !Directory.Exists(Path.Combine(contentRoot, "mods"));
    }

    private async Task BuildServerFromManifestAsync(
        string apiKey,
        CurseForgeManifest manifest,
        string contentRoot,
        string stagingServer,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(stagingServer);
        var modsFolder = Path.Combine(stagingServer, "mods");
        Directory.CreateDirectory(modsFolder);
        var skippedClientOnly = new List<string>();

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

            if (IsClientOnly(file.Value))
            {
                skippedClientOnly.Add(string.IsNullOrWhiteSpace(file.Value.FileName) ? file.Value.DisplayName : file.Value.FileName);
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

        var overrides = Path.Combine(contentRoot, manifest.OverridesFolder);
        if (Directory.Exists(overrides))
        {
            CopyDirectory(overrides, stagingServer, cancellationToken);
        }

        if (skippedClientOnly.Count > 0)
        {
            _logger.LogInformation(
                "Skipped {Count} client-only mods while building the server: {Mods}",
                skippedClientOnly.Count,
                string.Join(", ", skippedClientOnly));
            progress?.Report(new OperationProgress
            {
                Operation = "Update",
                Detail = $"Skipped {skippedClientOnly.Count} client-only mods: {string.Join(", ", skippedClientOnly)}",
                Percent = 60
            });
        }
    }

    /// <summary>
    /// CurseForge tags files with "Client" and/or "Server" environments. Only a file tagged
    /// Client without Server is treated as client-only; untagged files are kept.
    /// </summary>
    private static bool IsClientOnly(CurseForgeModpackFile file)
    {
        var client = file.GameVersions.Any(version => string.Equals(version, "Client", StringComparison.OrdinalIgnoreCase));
        var server = file.GameVersions.Any(version => string.Equals(version, "Server", StringComparison.OrdinalIgnoreCase));
        return client && !server;
    }

    private static void EnsureEulaAccepted(string stagingServer)
    {
        var eulaPath = Path.Combine(stagingServer, "eula.txt");
        File.WriteAllText(
            eulaPath,
            "# Accepted by MC-Modded-ServerManager\n" +
            "eula=true\n");
    }

    private static string? FindStartupScript(string root)
    {
        if (Infrastructure.Minecraft.LaunchAnalyzer.Analyze(root) is { Script: { } analyzed, Kind: not Infrastructure.Minecraft.LaunchKind.FtbInstaller })
        {
            return Path.Combine(root, analyzed);
        }

        var candidates = new[]
        {
            "startserver.bat",
            "start.bat",
            "run.bat",
            "startserver.cmd",
            "start.cmd",
            "startserver.sh",
            "start.sh",
            "run.sh"
        };

        foreach (var candidate in candidates)
        {
            var path = Path.Combine(root, candidate);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private const int RollbacksToKeep = 5;

    /// <summary>A new rollback folder in app data (not the server folder); keeps the newest few per profile.</summary>
    private string CreateRollbackFolder(ServerProfile profile)
    {
        var profileRollbacks = Path.Combine(_paths.Rollbacks, profile.Id.ToString("N"));
        var rollback = Path.Combine(profileRollbacks, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
        Directory.CreateDirectory(rollback);

        foreach (var old in Directory.GetDirectories(profileRollbacks).OrderByDescending(Path.GetFileName, StringComparer.Ordinal).Skip(RollbacksToKeep))
        {
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not delete old rollback {Folder}", old);
            }
        }

        return rollback;
    }

    private bool TryRestoreRollback(string currentRoot, string rollbackRoot, IReadOnlyList<FileChangePreview> changes)
    {
        if (!Directory.Exists(rollbackRoot))
        {
            return false;
        }

        var restored = true;
        // Files the update added are not in the rollback folder: remove them, or a new mod jar would sit next to
        // the restored old one and the server would refuse to start with the same mod twice.
        foreach (var added in changes.Where(change => change.ChangeKind == FileChangeKind.Added))
        {
            var target = Path.Combine(currentRoot, added.RelativePath);
            try
            {
                if (File.Exists(target))
                {
                    File.Delete(target);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                restored = false;
                _logger.LogWarning(ex, "Rollback could not remove {File}, which the failed update added", added.RelativePath);
            }
        }

        foreach (var file in Directory.EnumerateFiles(rollbackRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(rollbackRoot, file);
            var target = Path.Combine(currentRoot, relative);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep restoring the rest; the update result already reports the failure.
                restored = false;
                _logger.LogWarning(ex, "Rollback could not restore {File}", relative);
            }
        }
        return restored;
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
