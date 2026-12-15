using System.IO;
using System.Security.Cryptography;
using System.Text;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Application.Services;

public sealed class SettingsService : ISettingsService
{
    private const int DefaultMaxConcurrentDownloads = 4;
    private const int MinConcurrentDownloads = 1;
    private const int MaxConcurrentDownloads = 20;

    private readonly LiteDbContext _context;
    private readonly AppDataPaths _paths;
    private readonly ILogger<SettingsService> _logger;
    private readonly object _gate = new();

    public SettingsService(LiteDbContext context, AppDataPaths paths, ILogger<SettingsService> logger)
    {
        _context = context;
        _paths = paths;
        _logger = logger;
    }

    public Task<AppSettings> GetAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var settings = _context.Settings.FindById(DefaultSettingsId()) ?? CreateDefaultSettings();
            Normalize(settings);
            settings.DefaultBackupDirectory = _paths.MigrateLegacyPath(settings.DefaultBackupDirectory);
            if (!settings.LegacyServerDirectoryMigrated)
            {
                // One-time move away from the old Documents default; later user choices are kept as entered.
                if (IsLegacyDefaultServerDirectory(settings.DefaultServerDirectory))
                {
                    settings.DefaultServerDirectory = _paths.Servers;
                }

                settings.LegacyServerDirectoryMigrated = true;
            }

            settings.DefaultServerDirectory = NormalizeDefaultServerDirectory(settings.DefaultServerDirectory);
            _context.Settings.Upsert(settings);
            return Task.FromResult(settings);
        }
    }

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken) =>
        SaveCoreAsync(settings, keepStoredApiKey: true, cancellationToken);

    /// <param name="keepStoredApiKey">
    /// The key is only changed through <see cref="SetCurseForgeApiKeyAsync"/>. Settings held by the UI were loaded
    /// before a key was saved, so a normal save must not write their (empty or old) key back.
    /// </param>
    private Task SaveCoreAsync(AppSettings settings, bool keepStoredApiKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (keepStoredApiKey && _context.Settings.FindById(DefaultSettingsId()) is { } stored)
            {
                settings.ProtectedCurseForgeApiKey = stored.ProtectedCurseForgeApiKey;
            }

            Normalize(settings);
            settings.DefaultBackupDirectory = _paths.MigrateLegacyPath(settings.DefaultBackupDirectory);
            settings.DefaultServerDirectory = NormalizeDefaultServerDirectory(settings.DefaultServerDirectory);
            _context.Settings.Upsert(settings);
        }

        return Task.CompletedTask;
    }

    public async Task<string?> GetCurseForgeApiKeyAsync(CancellationToken cancellationToken)
    {
        var settings = await GetAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(settings.ProtectedCurseForgeApiKey) || !OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var protectedBytes = Convert.FromBase64String(settings.ProtectedCurseForgeApiKey);
            var bytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to unprotect CurseForge API key");
            return null;
        }
    }

    public async Task<string> GetMissingApiKeyMessageAsync(CancellationToken cancellationToken)
    {
        var settings = await GetAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(settings.ProtectedCurseForgeApiKey)
            ? "No CurseForge API key is saved. Add it under App Settings."
            : "The saved CurseForge API key can't be read by this Windows account (keys are encrypted per user and PC). Enter it again under App Settings.";
    }

    public async Task SetCurseForgeApiKeyAsync(string apiKey, CancellationToken cancellationToken)
    {
        var settings = await GetAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            settings.ProtectedCurseForgeApiKey = string.Empty;
        }
        else
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("Storing the CurseForge API key requires Windows (DPAPI).");
            }

            var bytes = Encoding.UTF8.GetBytes(apiKey.Trim());
            var protectedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            settings.ProtectedCurseForgeApiKey = Convert.ToBase64String(protectedBytes);
        }

        await SaveCoreAsync(settings, keepStoredApiKey: false, cancellationToken);
    }

    private AppSettings CreateDefaultSettings() => new()
    {
        Id = DefaultSettingsId(),
        DefaultBackupDirectory = _paths.Backups,
        DefaultServerDirectory = _paths.Servers,
        LegacyServerDirectoryMigrated = true,
        DefaultJavaPath = "java",
        MaxConcurrentDownloads = DefaultMaxConcurrentDownloads
    };

    private static Guid DefaultSettingsId() => Guid.Parse("06993b95-d85f-4fc6-9c9f-462b95cfd6db");

    private string NormalizeDefaultServerDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return _paths.Servers;
        }

        try
        {
            return _paths.MigrateLegacyPath(path);
        }
        catch
        {
            return _paths.Servers;
        }
    }

    private static bool IsLegacyDefaultServerDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var legacyDirectories = new[]
        {
            documents,
            Path.Combine(documents, "MinecraftServers")
        };

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch
        {
            return false;
        }

        return legacyDirectories.Any(candidate =>
            string.Equals(fullPath, Path.GetFullPath(candidate), StringComparison.OrdinalIgnoreCase));
    }

    private static void Normalize(AppSettings settings)
    {
        if (settings.MaxConcurrentDownloads <= 0)
        {
            settings.MaxConcurrentDownloads = DefaultMaxConcurrentDownloads;
            return;
        }

        settings.MaxConcurrentDownloads = Math.Clamp(settings.MaxConcurrentDownloads, MinConcurrentDownloads, MaxConcurrentDownloads);
    }
}
