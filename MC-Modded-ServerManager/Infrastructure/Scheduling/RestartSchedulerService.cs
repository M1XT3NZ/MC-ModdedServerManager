using System.Collections.Concurrent;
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
    /// <summary>
    /// The restart each server is waiting for. <see cref="GetNextRestartAsync"/> always returns a future time
    /// (a time that has just passed rolls over to tomorrow), so the due restart is remembered here.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _plannedRestart = new();
    private readonly ConcurrentDictionary<string, byte> _sentWarnings = new(StringComparer.OrdinalIgnoreCase);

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
        return Task.FromResult(NextRestart(profile, _serverProcessService.GetRuntimeState(profile), DateTimeOffset.Now));
    }

    /// <summary>The next scheduled restart after <paramref name="now"/>, or null when none is scheduled.</summary>
    public static DateTimeOffset? NextRestart(ServerProfile profile, ServerRuntimeState state, DateTimeOffset now)
    {
        if (!profile.RestartSchedule.Enabled)
        {
            return null;
        }

        var candidates = new List<DateTimeOffset>();
        foreach (var daily in profile.RestartSchedule.DailyRestartTimes)
        {
            if (!ScheduleTime.TryParse(daily, out var time))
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
            // Counted from the last start by a person or the schedule; a restart after a crash keeps the times.
            var anchor = (state.StartedAt is null ? null : state.ScheduleAnchor ?? state.StartedAt)?.ToLocalTime() ?? now;
            var interval = TimeSpan.FromHours(Math.Max(1, profile.RestartSchedule.RestartEveryHours));
            var candidate = anchor;
            while (candidate <= now)
            {
                candidate = candidate.Add(interval);
            }

            candidates.Add(candidate);
        }

        return candidates.Count == 0 ? null : candidates.Min();
    }

    public async Task<OperationResult> RunRestartSequenceAsync(ServerProfile profile, string reason, CancellationToken cancellationToken)
    {
        var state = _serverProcessService.GetRuntimeState(profile);
        if (profile.RestartSchedule.RestartOnlyIfOnline && state.Status != ServerStatus.Online)
        {
            return OperationResult.Ok("Restart skipped because the server is not online.");
        }

        if (state.Status == ServerStatus.Online && state.ReadyAt is null)
        {
            // It is still loading (for example right after a restart after a crash): restarting it now only costs
            // another few minutes of loading.
            return OperationResult.Ok("Restart skipped because the server is still starting.");
        }

        _logger.LogInformation("Starting scheduled restart for {ServerName}: {Reason}", profile.ServerName, reason);
        await _serverProcessService.SendCommandAsync(profile, "save-all", cancellationToken);

        var stop = await _serverProcessService.StopAsync(profile, new ServerStopOptions
        {
            WaitForGracefulExit = true,
            BroadcastWarning = false,
            SaveAll = false,
            ForceKillOnTimeout = profile.ForceKillOnStopTimeout,
            Timeout = TimeSpan.FromSeconds(profile.StopTimeoutSeconds)
        }, cancellationToken);
        if (!stop.Success)
        {
            return stop;
        }

        async Task<OperationResult> RecoverAsync(string problem)
        {
            _logger.LogWarning("Scheduled restart of {ServerName}: {Problem}", profile.ServerName, problem);
            var recovery = await _serverProcessService.StartAsync(profile, cancellationToken);
            return recovery.Success
                ? OperationResult.Ok($"{problem}. Server started.")
                : OperationResult.Fail($"{problem}. Server start failed: {recovery.Message}");
        }

        if (profile.RestartSchedule.BackupBeforeRestart)
        {
            var backup = await _backupService.CreateBackupAsync(profile, "Scheduled restart", null, cancellationToken);
            if (!backup.Success)
            {
                return await RecoverAsync($"Restart backup failed: {backup.Message}");
            }
        }

        if ((profile.RestartSchedule.CheckForUpdatesBeforeRestart ||
             profile.CurseForge.UpdateMode == ModpackUpdateMode.CheckBeforeScheduledRestart) &&
            profile.CurseForge.Enabled)
        {
            OperationResult<UpdateCheckResult> check;
            try
            {
                check = await _modpackUpdateService.CheckForUpdateAsync(profile, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                return await RecoverAsync($"Update check failed: {ex.Message}");
            }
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
                    if (update.Exception is IncompleteModpackRollbackException) return OperationResult.Fail(update.Message);
                    return await RecoverAsync($"Update before restart failed: {update.Message}");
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
        var active = new Dictionary<Guid, Task>();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var profiles = await _profileRepository.GetAllAsync(stoppingToken);
                foreach (var profile in profiles)
                {
                    if (!active.ContainsKey(profile.Id)) active[profile.Id] = HandleProfileAsync(profile, stoppingToken);
                }

                foreach (var entry in active.Where(pair => pair.Value.IsCompleted).ToArray())
                {
                    active.Remove(entry.Key);
                    await entry.Value;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Restart scheduler loop failed");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
        await Task.WhenAll(active.Values);
    }

    private async Task HandleProfileAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        if (!profile.RestartSchedule.Enabled)
        {
            _plannedRestart.TryRemove(profile.Id, out _);
            return;
        }

        var now = DateTimeOffset.Now;
        if (_plannedRestart.TryGetValue(profile.Id, out var due) && now >= due)
        {
            _plannedRestart.TryRemove(profile.Id, out _);
            // A restart missed by more than a few minutes (PC asleep, manager closed) is skipped, not run late.
            if (now - due < TimeSpan.FromMinutes(5))
            {
                var result = await RunRestartSequenceAsync(profile, "Scheduled restart", cancellationToken);
                if (result.Success)
                {
                    // Count the next "every X hours" from when this restart was due, not from when the server came
                    // back after its stop and backup, so the times don't drift later with every restart.
                    _serverProcessService.GetRuntimeState(profile).ScheduleAnchor = due;
                    _logger.LogInformation("Scheduled restart of {ServerName}: {Message}", profile.ServerName, result.Message);
                }
                else
                {
                    _logger.LogWarning("Scheduled restart of {ServerName} failed: {Message}", profile.ServerName, result.Message);
                }
            }

            now = DateTimeOffset.Now;
        }

        var next = await GetNextRestartAsync(profile, cancellationToken);
        if (next is null)
        {
            _plannedRestart.TryRemove(profile.Id, out _);
            return;
        }

        // Re-planned on every pass, so schedule edits apply until the moment the restart is due.
        _plannedRestart[profile.Id] = next.Value;
        foreach (var warning in profile.RestartSchedule.Warnings.OrderByDescending(warning => warning.SecondsBeforeRestart))
        {
            var warningAt = next.Value.AddSeconds(-warning.SecondsBeforeRestart);
            var key = $"{profile.Id:N}:{next.Value.UtcDateTime:O}:{warning.SecondsBeforeRestart}";
            // Only warnings whose moment just arrived: starting the manager 10 minutes before a restart must not
            // send the 30, 15 and 10 minute warnings all at once.
            // Not while the server is still loading: nobody is on it yet, and the restart itself is skipped then.
            if (now >= warningAt && now - warningAt < TimeSpan.FromSeconds(90) && now < next.Value &&
                _serverProcessService.GetRuntimeState(profile).ReadyAt is not null && _sentWarnings.TryAdd(key, 0))
            {
                await _adminMessageService.BroadcastAsync(
                    profile,
                    warning.MessageTemplate.Replace("{time}", FormatDuration(TimeSpan.FromSeconds(warning.SecondsBeforeRestart)), StringComparison.OrdinalIgnoreCase),
                    cancellationToken);
            }
        }

    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalMinutes >= 1)
        {
            var minutes = Math.Round(duration.TotalMinutes);
            return minutes == 1 ? "1 minute" : $"{minutes} minutes";
        }

        var seconds = Math.Round(duration.TotalSeconds);
        return seconds == 1 ? "1 second" : $"{seconds} seconds";
    }
}
