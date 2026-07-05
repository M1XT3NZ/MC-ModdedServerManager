using System.Security.Cryptography;
using System.Text;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Application.Services;

public sealed class SettingsService : ISettingsService
{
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
            _context.Settings.Upsert(settings);
            return Task.FromResult(settings);
        }
    }

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _context.Settings.Upsert(settings);
        }

        return Task.CompletedTask;
    }

    public async Task<string?> GetCurseForgeApiKeyAsync(CancellationToken cancellationToken)
    {
        var settings = await GetAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(settings.ProtectedCurseForgeApiKey))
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

    public async Task SetCurseForgeApiKeyAsync(string apiKey, CancellationToken cancellationToken)
    {
        var settings = await GetAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            settings.ProtectedCurseForgeApiKey = string.Empty;
        }
        else
        {
            var bytes = Encoding.UTF8.GetBytes(apiKey.Trim());
            var protectedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            settings.ProtectedCurseForgeApiKey = Convert.ToBase64String(protectedBytes);
        }

        await SaveAsync(settings, cancellationToken);
    }

    private AppSettings CreateDefaultSettings() => new()
    {
        Id = DefaultSettingsId(),
        DefaultBackupDirectory = _paths.Backups,
        DefaultServerDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        DefaultJavaPath = "java"
    };

    private static Guid DefaultSettingsId() => Guid.Parse("06993b95-d85f-4fc6-9c9f-462b95cfd6db");
}
