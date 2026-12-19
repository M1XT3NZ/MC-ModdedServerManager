using MC_Modded_ServerManager.Core.Enums;
using System.IO;
using System.IO.Compression;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Core.Options;
using MC_Modded_ServerManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Infrastructure.Backups;

public sealed class BackupService : IBackupService
{
    private readonly LiteDbContext _context;
    private readonly AppDataPaths _paths;
    private readonly INotificationService _notifications;
    private readonly IServerProcessService _processes;
    private readonly ILogService _logs;
    private readonly ILogger<BackupService> _logger;
    private readonly object _gate = new();

    public BackupService(
        LiteDbContext context,
        AppDataPaths paths,
        INotificationService notifications,
        IServerProcessService processes,
        ILogService logs,
        ILogger<BackupService> logger)
    {
        _context = context;
        _paths = paths;
        _notifications = notifications;
        _processes = processes;
        _logs = logs;
        _logger = logger;
    }

    public async Task<OperationResult<BackupEntry>> CreateBackupAsync(
        ServerProfile profile,
        string reason,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var state = _processes.GetRuntimeState(profile);
        if (state.Status == ServerStatus.Online && state.ReadyAt is null)
        {
            // While loading, the world is being written and the server ignores "save-off" until it is done.
            return OperationResult<BackupEntry>.Fail("The server is still starting. Make the backup once it is online, or stop it first.");
        }

        // A running server keeps writing region files; pause its saving so the backup is consistent.
        var paused = await PauseSavingAsync(profile, progress, cancellationToken);
        OperationResult<BackupEntry> result;
        try
        {
            result = await CreateBackupCoreAsync(profile, reason, progress, cancellationToken);
        }
        finally
        {
            if (paused)
            {
                await _processes.SendCommandAsync(profile, "save-on", CancellationToken.None);
            }
        }

        if (!result.Success)
        {
            _notifications.Notify(NotificationKind.Backup, $"⚠️ **{profile.ServerName}**: {reason} backup failed. {result.Message}");
        }
        else if (result.Value is not null && !string.IsNullOrWhiteSpace(profile.Backup.CopyToDirectory))
        {
            var copy = await CopyToSecondFolderAsync(profile, result.Value.FilePath, cancellationToken);
            if (!copy.Success)
            {
                _notifications.Notify(NotificationKind.Backup, $"⚠️ **{profile.ServerName}**: backup created, but {copy.Message}");
                return OperationResult<BackupEntry>.Ok(result.Value, $"Backup created, but {copy.Message}");
            }
        }

        return result;
    }

    /// <summary>
    /// On a running server: "save-off" then "save-all flush", waiting until the world is written. Returns true when
    /// saving was paused (and must be turned back on with "save-on").
    /// </summary>
    private async Task<bool> PauseSavingAsync(ServerProfile profile, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        if (_processes.GetRuntimeState(profile).Status != ServerStatus.Online)
        {
            return false;
        }

        progress?.Report(new OperationProgress { Operation = "Backup", Detail = "Saving the world", Percent = 0 });
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLog(object? sender, ServerLogEntry entry)
        {
            if (entry.ServerId == profile.Id && entry.Message.Contains("Saved the game", StringComparison.OrdinalIgnoreCase))
            {
                saved.TrySetResult();
            }
        }

        _logs.LogReceived += OnLog;
        try
        {
            var off = await _processes.SendCommandAsync(profile, "save-off", cancellationToken);
            if (!off.Success)
            {
                _logger.LogWarning("Could not pause saving on {ServerName} for a backup: {Message}", profile.ServerName, off.Message);
                return false;
            }

            var flush = await _processes.SendCommandAsync(profile, "save-all flush", cancellationToken);
            // RCON answers once the save is done; the console reports it in the log.
            if (!(flush.Success && flush.Message.Contains("Saved the game", StringComparison.OrdinalIgnoreCase)))
            {
                await Task.WhenAny(saved.Task, Task.Delay(TimeSpan.FromSeconds(60), cancellationToken));
            }

            return true;
        }
        finally
        {
            _logs.LogReceived -= OnLog;
        }
    }

    /// <summary>Copies a finished backup to the profile's second folder (another drive or a network share).</summary>
    private async Task<OperationResult> CopyToSecondFolderAsync(ServerProfile profile, string backupPath, CancellationToken cancellationToken)
    {
        var folder = ResolveCopyDirectory(profile);
        try
        {
            var size = new FileInfo(backupPath).Length;
            var space = DiskSpace.Require(folder, size + 256L * 1024 * 1024, "the backup copy");
            if (!space.Success)
            {
                return OperationResult.Fail($"copying it failed. {space.Message}");
            }

            Directory.CreateDirectory(folder);
            var destination = Path.Combine(folder, Path.GetFileName(backupPath));
            var partial = destination + ".partial";
            // Copy under a temporary name so an interrupted copy never looks like a complete backup.
            await using (var source = new FileStream(backupPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
            await using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                await source.CopyToAsync(target, cancellationToken);
            }

            File.Move(partial, destination, overwrite: true);
            PruneCopies(profile, folder);
            return OperationResult.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Copying backup of {ServerName} to {Folder} failed", profile.ServerName, folder);
            return OperationResult.Fail($"copying it to {folder} failed: {ex.Message}", ex);
        }
    }

    /// <summary>Applies the same keep-last / max-age rules to the second folder.</summary>
    private void PruneCopies(ServerProfile profile, string folder)
    {
        var prefix = MakeSafeFileName(profile.ServerName) + "_";
        var copies = new DirectoryInfo(folder).EnumerateFiles(prefix + "*.zip")
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ToList();
        var keepLast = Math.Max(1, profile.Backup.KeepLastBackups);
        var cutoff = profile.Backup.DeleteBackupsOlderThanDays > 0
            ? DateTime.UtcNow.AddDays(-profile.Backup.DeleteBackupsOlderThanDays)
            : DateTime.MinValue;
        foreach (var file in copies.Skip(keepLast).Concat(copies.Take(keepLast).Skip(1).Where(file => file.LastWriteTimeUtc < cutoff)))
        {
            TryDeleteFile(file.FullName);
        }
    }

    private string ResolveCopyDirectory(ServerProfile profile) => Path.Combine(
        Path.GetFullPath(Environment.ExpandEnvironmentVariables(profile.Backup.CopyToDirectory.Trim())),
        MakeSafeFileName(profile.ServerName));

    private async Task<OperationResult<BackupEntry>> CreateBackupCoreAsync(
        ServerProfile profile,
        string reason,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken,
        bool enforceRetention = true)
    {
        if (string.IsNullOrWhiteSpace(profile.ServerRootFolder) || !Directory.Exists(profile.ServerRootFolder))
        {
            return OperationResult<BackupEntry>.Fail("Server root folder does not exist.");
        }

        var backupDirectory = ResolveBackupDirectory(profile);
        Directory.CreateDirectory(backupDirectory);

        var safeServerName = MakeSafeFileName(profile.ServerName);
        var backupPath = Path.Combine(backupDirectory, $"{safeServerName}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.zip");

        try
        {
            var files = CollectBackupFiles(profile).ToList();
            if (files.Count == 0)
            {
                await CreateEmptyBackupArchiveAsync(backupPath, profile, reason, cancellationToken);
                var emptyEntry = new BackupEntry
                {
                    ServerId = profile.Id,
                    ServerName = profile.ServerName,
                    FilePath = backupPath,
                    SizeBytes = new FileInfo(backupPath).Length,
                    Reason = reason
                };

                lock (_gate)
                {
                    _context.Backups.Upsert(emptyEntry);
                }

                return OperationResult<BackupEntry>.Ok(emptyEntry, "Backup created with an empty-server marker.");
            }

            // The last backup's size is the best guess for this one; without one, assume the zip is
            // about three quarters of the raw files (worlds compress poorly).
            long lastSize;
            lock (_gate)
            {
                lastSize = _context.Backups.Find(entry => entry.ServerId == profile.Id)
                    .OrderByDescending(entry => entry.CreatedAt).FirstOrDefault()?.SizeBytes ?? 0;
            }

            var estimate = lastSize > 0 ? lastSize * 5 / 4 : files.Sum(file => new FileInfo(file).Length) * 3 / 4;
            var space = DiskSpace.Require(backupDirectory, estimate + 256L * 1024 * 1024, "a backup");
            if (!space.Success)
            {
                return OperationResult<BackupEntry>.Fail(space.Message);
            }

            progress?.Report(new OperationProgress { Operation = "Backup", Detail = "Creating zip archive", Percent = 0 });

            var skipped = new List<string>();
            await Task.Run(() =>
            {
                using var archive = ZipFile.Open(backupPath, ZipArchiveMode.Create);
                for (var i = 0; i < files.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var file = files[i];
                    var relative = Path.GetRelativePath(profile.ServerRootFolder, file).Replace('\\', '/');
                    try
                    {
                        // Shared read: the server may still have the file open.
                        using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        var zipEntry = archive.CreateEntry(relative, CompressionLevel.Optimal);
                        zipEntry.LastWriteTime = File.GetLastWriteTime(file);
                        using var target = zipEntry.Open();
                        source.CopyTo(target);
                    }
                    catch (IOException ex)
                    {
                        _logger.LogWarning(ex, "Backup of {ServerName} skipped {File}", profile.ServerName, relative);
                        skipped.Add(relative);
                    }

                    progress?.Report(new OperationProgress
                    {
                        Operation = "Backup",
                        Detail = relative,
                        Percent = ((i + 1d) / files.Count) * 100
                    });
                }
            }, cancellationToken);

            var entry = new BackupEntry
            {
                ServerId = profile.Id,
                ServerName = profile.ServerName,
                FilePath = backupPath,
                SizeBytes = new FileInfo(backupPath).Length,
                Reason = reason
            };

            lock (_gate)
            {
                _context.Backups.Upsert(entry);
            }

            if (enforceRetention)
            {
                await EnforceRetentionAsync(profile, cancellationToken);
            }

            return OperationResult<BackupEntry>.Ok(entry, skipped.Count == 0
                ? "Backup created."
                : $"Backup created, but {skipped.Count} file(s) could not be read and are missing: {string.Join(", ", skipped.Take(5))}{(skipped.Count > 5 ? ", ..." : string.Empty)}");
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(backupPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(backupPath);
            _logger.LogError(ex, "Backup failed for {ServerName}", profile.ServerName);
            return OperationResult<BackupEntry>.Fail($"Backup failed: {ex.Message}", ex);
        }
    }

    public Task<IReadOnlyList<BackupEntry>> GetBackupsAsync(Guid serverId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var backups = _context.Backups
                .Find(entry => entry.ServerId == serverId)
                .OrderByDescending(entry => entry.CreatedAt)
                .ToList();
            return Task.FromResult<IReadOnlyList<BackupEntry>>(backups);
        }
    }

    public async Task<OperationResult> RestoreBackupAsync(
        ServerProfile profile,
        BackupEntry backup,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(backup.FilePath))
        {
            return OperationResult.Fail("Backup file does not exist.");
        }

        if (string.IsNullOrWhiteSpace(profile.ServerRootFolder) || !Directory.Exists(profile.ServerRootFolder))
        {
            return OperationResult.Fail("Server root folder does not exist.");
        }

        if (_processes.GetRuntimeState(profile).Status is not (ServerStatus.Offline or ServerStatus.Crashed))
        {
            return OperationResult.Fail("Stop the server before restoring a backup.");
        }

        // Keep the current state first. Retention is skipped so it can't delete the backup being restored.
        var safety = await CreateBackupCoreAsync(profile, "Before restore", progress, cancellationToken, enforceRetention: false);
        if (!safety.Success)
        {
            return OperationResult.Fail($"Not restored: the backup of the current state failed ({safety.Message}).");
        }

        var staging = Path.Combine(_paths.Temp, "restore", profile.Id.ToString("N"), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);

        try
        {
            progress?.Report(new OperationProgress { Operation = "Restore", Detail = "Extracting backup", Percent = 10 });
            await Task.Run(() => ZipFile.ExtractToDirectory(backup.FilePath, staging), cancellationToken);

            var extractedFiles = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).ToList();
            foreach (var file in extractedFiles)
            {
                ValidateRelativePath(Path.GetRelativePath(staging, file));
            }

            // Replace each world in the backup as a whole: copying over it would keep region files created
            // after the backup and mix two points in time.
            foreach (var world in WorldDirectories(profile.ServerRootFolder))
            {
                var current = Path.Combine(profile.ServerRootFolder, world);
                if (Directory.Exists(Path.Combine(staging, world)) && Directory.Exists(current))
                {
                    progress?.Report(new OperationProgress { Operation = "Restore", Detail = $"Removing current {world}", Percent = 10 });
                    Directory.Delete(current, recursive: true);
                }
            }

            for (var i = 0; i < extractedFiles.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = extractedFiles[i];
                var relative = Path.GetRelativePath(staging, source);
                ValidateRelativePath(relative);
                var destination = Path.Combine(profile.ServerRootFolder, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination, overwrite: true);
                progress?.Report(new OperationProgress
                {
                    Operation = "Restore",
                    Detail = relative,
                    Percent = 10 + ((i + 1d) / Math.Max(1, extractedFiles.Count)) * 90
                });
            }

            return OperationResult.Ok($"Backup restored. The previous state was saved as {Path.GetFileName(safety.Value?.FilePath)}.");
        }
        catch (InvalidDataException ex)
        {
            return OperationResult.Fail("Backup zip is corrupted or invalid.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Restore failed for {ServerName}", profile.ServerName);
            return OperationResult.Fail($"Restore failed: {ex.Message}", ex);
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    public Task EnforceRetentionAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Never 0: the newest backup always stays, like in the second folder.
        var keepLast = Math.Max(1, profile.Backup.KeepLastBackups);
        var olderThanDays = Math.Max(0, profile.Backup.DeleteBackupsOlderThanDays);

        lock (_gate)
        {
            var backups = _context.Backups
                .Find(entry => entry.ServerId == profile.Id)
                .OrderByDescending(entry => entry.CreatedAt)
                .ToList();

            var toDelete = new HashSet<Guid>();
            foreach (var backup in backups.Skip(keepLast))
            {
                toDelete.Add(backup.Id);
            }

            if (olderThanDays > 0)
            {
                var cutoff = DateTimeOffset.UtcNow.AddDays(-olderThanDays);
                foreach (var backup in backups.Skip(1).Where(entry => entry.CreatedAt < cutoff))
                {
                    toDelete.Add(backup.Id);
                }
            }

            foreach (var id in toDelete)
            {
                var entry = backups.First(backup => backup.Id == id);
                TryDeleteFile(entry.FilePath);
                _context.Backups.Delete(id);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// The world folders: level-name from server.properties (default "world") plus the Bukkit-style
    /// _nether/_the_end folders. The server's own "backups" folder is left out (backup mods fill it with archives).
    /// </summary>
    public static IReadOnlyList<string> WorldDirectories(string serverRoot)
    {
        var levelName = "world";
        var properties = Path.Combine(serverRoot, "server.properties");
        if (File.Exists(properties))
        {
            var line = File.ReadLines(properties).FirstOrDefault(l => l.TrimStart().StartsWith("level-name=", StringComparison.OrdinalIgnoreCase));
            var value = line?[(line.IndexOf('=') + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(value) && value.IndexOfAny(Path.GetInvalidPathChars()) < 0 && !Path.IsPathRooted(value) && !value.Contains(".."))
            {
                levelName = value;
            }
        }

        return new[] { levelName, levelName + "_nether", levelName + "_the_end", "world", "world_nether", "world_the_end" }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private IEnumerable<string> CollectBackupFiles(ServerProfile profile)
    {
        foreach (var directoryName in WorldDirectories(profile.ServerRootFolder))
        {
            var directory = Path.Combine(profile.ServerRootFolder, directoryName);
            if (Directory.Exists(directory))
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                {
                    // session.lock is held by the running server and must not come back on restore.
                    if (!ShouldExclude(file, profile) &&
                        !Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                    {
                        yield return file;
                    }
                }
            }
        }

        foreach (var fileName in ProtectedServerPaths.AlwaysProtectedFiles)
        {
            var file = Path.Combine(profile.ServerRootFolder, fileName);
            if (File.Exists(file))
            {
                yield return file;
            }
        }

        if (profile.Backup.IncludeConfigFolder)
        {
            var config = Path.Combine(profile.ServerRootFolder, "config");
            if (Directory.Exists(config))
            {
                foreach (var file in Directory.EnumerateFiles(config, "*", SearchOption.AllDirectories))
                {
                    yield return file;
                }
            }
        }
    }

    private static async Task CreateEmptyBackupArchiveAsync(string backupPath, ServerProfile profile, string reason, CancellationToken cancellationToken)
    {
        await using var fileStream = File.Create(backupPath);
        using var archive = new ZipArchive(fileStream, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("BACKUP_EMPTY_SERVER.txt", CompressionLevel.Optimal);
        await using var entryStream = entry.Open();
        await using var writer = new StreamWriter(entryStream);
        await writer.WriteAsync(
            $"No configured backup files were found for '{profile.ServerName}'.\nReason: {reason}\nCreated: {DateTimeOffset.Now:O}\n".AsMemory(),
            cancellationToken);
    }

    private static bool ShouldExclude(string file, ServerProfile profile)
    {
        var relative = Path.GetRelativePath(profile.ServerRootFolder, file).Replace('\\', '/');
        if (profile.Backup.ExcludeLogs && relative.StartsWith("logs/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (profile.Backup.ExcludeCrashReports && relative.StartsWith("crash-reports/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (profile.Backup.ExcludeLibrariesAndCache &&
            (relative.StartsWith("libraries/", StringComparison.OrdinalIgnoreCase) ||
             relative.StartsWith("cache/", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private string ResolveBackupDirectory(ServerProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Backup.BackupDirectory))
        {
            return Path.Combine(_paths.Backups, MakeSafeFileName(profile.ServerName));
        }

        return Path.GetFullPath(Environment.ExpandEnvironmentVariables(profile.Backup.BackupDirectory));
    }

    private static void ValidateRelativePath(string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".."))
        {
            throw new InvalidDataException($"Unsafe zip entry path: {relative}");
        }
    }

    private static string MakeSafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Join('_', value.Split(invalid, StringSplitOptions.RemoveEmptyEntries)).Trim();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup.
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
