using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Infrastructure.Scheduling;

public sealed class RestartSchedulerService : BackgroundService, IRestartSchedulerService
{
    private readonly IServerProfileRepository _profileRepository;
    private readonly IServerProcessService _serverProcessService;
    private readonly IBackupService _backupService;
    private readonly IModpackUpdateService _modpackUpdateService;
    private readonly IAdminMessageService _adminMessageService;
    private readonly ILogger<RestartSchedulerService> _logger;
    private readonly Dictionary<Guid, DateTimeOffset> _lastRestartRun = new();
    private readonly HashSet<string> _sentWarnings = new(StringComparer.OrdinalIgnoreCase);

    public RestartSchedulerService(
        IServerProfileRepository profileRepository,
        IServerProcessService serverProcessService,
        IBackupService backupService,
        IModpackUpdateService modpackUpdateService,
        IAdminMessageService adminMessageService,
        ILogger<RestartSchedulerService> logger)
    {
        _profileRepository = profileRepository;
        _serverProcessService = serverProcessService;
        _backupService = backupService;
        _modpackUpdateService = modpackUpdateService;
        _adminMessageService = adminMessageService;
        _logger = logger;
    }

    public Task<DateTimeOffset?> GetNextRestartAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!profile.RestartSchedule.Enabled)
        {
            return Task.FromResult<DateTimeOffset?>(null);
        }

        var now = DateTimeOffset.Now;
        var candidates = new List<DateTimeOffset>();

        foreach (var daily in profile.RestartSchedule.DailyRestartTimes)
        {
            if (!TimeSpan.TryParse(daily, out var time))
            {
                continue;
            }

            var candidate = new DateTimeOffset(now.Date + time, now.Offset);
            if (candidate <= now)
            {
                candidate = candidate.AddDays(1);
            }

            candidates.Add(candidate);
        }

        if (profile.RestartSchedule.RestartEveryXHoursEnabled)
        {
            var state = _serverProcessService.GetRuntimeState(profile);
            var anchor = state.StartedAt?.ToLocalTime() ?? now;
            var interval = TimeSpan.FromHours(Math.Max(1, profile.RestartSchedule.RestartEveryHours));
            var candidate = anchor;
            while (candidate <= now)
            {
                candidate = candidate.Add(interval);
            }

            candidates.Add(candidate);
        }

        return Task.FromResult<DateTimeOffset?>(candidates.Count == 0 ? null : candidates.Min());
    }

    public async Task<OperationResult> RunRestartSequenceAsync(ServerProfile profile, string reason, CancellationToken cancellationToken)
    {
        var state = _serverProcessService.GetRuntimeState(profile);
        if (profile.RestartSchedule.RestartOnlyIfOnline && state.Status != ServerStatus.Online)
        {
            return OperationResult.Ok("Restart skipped because the server is not online.");
        }

        _logger.LogInformation("Starting scheduled restart for {ServerName}: {Reason}", profile.ServerName, reason);
        await _serverProcessService.SendCommandAsync(profile, "save-all", cancellationToken);

        var stop = await _serverProcessService.StopAsync(profile, new ServerStopOptions
        {
            BroadcastWarning = false,
            SaveAll = false,
            ForceKillOnTimeout = profile.ForceKillOnStopTimeout,
            Timeout = TimeSpan.FromSeconds(profile.StopTimeoutSeconds)
        }, cancellationToken);
        if (!stop.Success)
        {
            return stop;
        }

        if (profile.RestartSchedule.BackupBeforeRestart)
        {
            var backup = await _backupService.CreateBackupAsync(profile, "Scheduled restart", null, cancellationToken);
            if (!backup.Success)
            {
                return OperationResult.Fail($"Restart backup failed: {backup.Message}");
            }
        }

        if (profile.RestartSchedule.CheckForUpdatesBeforeRestart && profile.CurseForge.Enabled)
        {
            var check = await _modpackUpdateService.CheckForUpdateAsync(profile, cancellationToken);
            if (check.Success && check.Value?.UpdateAvailable == true)
            {
                var update = await _modpackUpdateService.UpdateServerAsync(profile, new ModpackUpdateRequest
                {
                    RestartAfterUpdate = false,
                    AllowStopRunningServer = false,
                    SelectedFile = check.Value.LatestFile
                }, null, cancellationToken);

                if (!update.Success)
                {
                    return OperationResult.Fail($"Update before restart failed: {update.Message}");
                }
            }
        }

        var start = await _serverProcessService.StartAsync(profile, cancellationToken);
        if (start.Success)
        {
            _serverProcessService.GetRuntimeState(profile).LastRestartReason = reason;
        }

        return start;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var profiles = await _profileRepository.GetAllAsync(stoppingToken);
                foreach (var profile in profiles)
                {
                    await HandleProfileAsync(profile, stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Restart scheduler loop failed");
            }

            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }

    private async Task HandleProfileAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        if (!profile.RestartSchedule.Enabled)
        {
            return;
        }

        var next = await GetNextRestartAsync(profile, cancellationToken);
        if (next is null)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        foreach (var warning in profile.RestartSchedule.Warnings.OrderByDescending(warning => warning.SecondsBeforeRestart))
        {
            var warningAt = next.Value.AddSeconds(-warning.SecondsBeforeRestart);
            var key = $"{profile.Id:N}:{next.Value.UtcDateTime:O}:{warning.SecondsBeforeRestart}";
            if (now >= warningAt && now < next.Value && _sentWarnings.Add(key))
            {
                await _adminMessageService.BroadcastAsync(
                    profile,
                    warning.MessageTemplate.Replace("{time}", FormatDuration(TimeSpan.FromSeconds(warning.SecondsBeforeRestart)), StringComparison.OrdinalIgnoreCase),
                    cancellationToken);
            }
        }

        if (now >= next.Value && now - next.Value < TimeSpan.FromSeconds(60))
        {
            if (_lastRestartRun.TryGetValue(profile.Id, out var lastRun) && Math.Abs((lastRun - next.Value).TotalSeconds) < 60)
            {
                return;
            }

            _lastRestartRun[profile.Id] = next.Value;
            await RunRestartSequenceAsync(profile, "Scheduled restart", cancellationToken);
        }
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalMinutes >= 1)
        {
            return $"{Math.Round(duration.TotalMinutes)} minutes";
        }

        return $"{Math.Round(duration.TotalSeconds)} seconds";
    }
}
