using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Application.Services;

/// <summary>
/// Carries out the "Check on app startup" and "Check every X hours" update modes. A check only reports a new
/// version (activity feed and Discord); installing stays with "Update now" or a scheduled restart.
/// </summary>
public sealed class ModpackUpdateCheckService : BackgroundService
{
    private readonly IServerProfileRepository _profiles;
    private readonly IModpackUpdateService _updates;
    private readonly ILogService _logs;
    private readonly INotificationService _notifications;
    private readonly ILogger<ModpackUpdateCheckService> _logger;
    private readonly Dictionary<Guid, DateTimeOffset> _lastCheck = new();
    private readonly Dictionary<Guid, int> _reportedFile = new();

    public ModpackUpdateCheckService(
        IServerProfileRepository profiles,
        IModpackUpdateService updates,
        ILogService logs,
        INotificationService notifications,
        ILogger<ModpackUpdateCheckService> logger)
    {
        _profiles = profiles;
        _updates = updates;
        _logs = logs;
        _notifications = notifications;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the app finish starting (and reconnect servers) before the first round.
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var profile in await _profiles.GetAllAsync(stoppingToken))
                {
                    if (IsDue(profile))
                    {
                        await CheckAsync(profile, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Modpack update check loop failed");
            }

            await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
        }
    }

    private bool IsDue(ServerProfile profile)
    {
        if (!profile.CurseForge.Enabled || profile.InstalledModpack is null)
        {
            return false;
        }

        var checkedBefore = _lastCheck.TryGetValue(profile.Id, out var last);
        return profile.CurseForge.UpdateMode switch
        {
            ModpackUpdateMode.CheckOnAppStartup => !checkedBefore,
            ModpackUpdateMode.CheckEveryXHours => !checkedBefore ||
                                                 DateTimeOffset.UtcNow - last >= TimeSpan.FromHours(Math.Max(1, profile.CurseForge.CheckEveryHours)),
            _ => false
        };
    }

    private async Task CheckAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        _lastCheck[profile.Id] = DateTimeOffset.UtcNow;
        var result = await _updates.CheckForUpdateAsync(profile, cancellationToken);
        if (!result.Success)
        {
            _logger.LogInformation("Update check for {ServerName} failed: {Message}", profile.ServerName, result.Message);
            return;
        }

        if (result.Value is not { UpdateAvailable: true, LatestFile: { } latest })
        {
            return;
        }

        // Report each new version once, not on every check.
        if (_reportedFile.TryGetValue(profile.Id, out var reported) && reported == latest.FileId)
        {
            return;
        }

        _reportedFile[profile.Id] = latest.FileId;
        var message = $"Modpack update available: {latest.DisplayName}. Install it with Update now.";
        _logs.Append(new ServerLogEntry
        {
            ServerId = profile.Id,
            ServerName = profile.ServerName,
            Source = "activity",
            Kind = LogEntryKind.Activity,
            Message = message
        });
        _notifications.Notify(NotificationKind.Update, $"🆕 **{profile.ServerName}**: {message}");
    }
}
