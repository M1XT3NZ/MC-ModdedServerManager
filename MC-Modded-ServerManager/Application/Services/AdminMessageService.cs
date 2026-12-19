using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Application.Services;

public sealed class AdminMessageService : BackgroundService, IAdminMessageService
{
    private readonly IServerProfileRepository _profileRepository;
    private readonly IServerProcessService _serverProcessService;
    private readonly ILogger<AdminMessageService> _logger;
    private readonly Dictionary<Guid, DateTimeOffset> _nextRandomSend = new();

    public AdminMessageService(
        IServerProfileRepository profileRepository,
        IServerProcessService serverProcessService,
        ILogger<AdminMessageService> logger)
    {
        _profileRepository = profileRepository;
        _serverProcessService = serverProcessService;
        _logger = logger;
    }

    public async Task<OperationResult> BroadcastAsync(ServerProfile profile, string message, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return OperationResult.Fail("Broadcast message is empty.");
        }

        if (ContainsPlayerVariables(message))
        {
            // Best effort: keeps join/leave tracking accurate; on failure the last known counts are used.
            await _serverProcessService.RefreshPlayersAsync(profile, cancellationToken);
        }

        var nextRestart = Infrastructure.Scheduling.RestartSchedulerService.NextRestart(
            profile, _serverProcessService.GetRuntimeState(profile), DateTimeOffset.Now);
        var rendered = RenderMessage(profile, message, nextRestart);
        return await _serverProcessService.SendCommandAsync(profile, $"say {rendered}", cancellationToken);
    }

    public async Task<OperationResult> SendRandomMessageAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        if (!profile.AdminMessages.Enabled || !profile.AdminMessages.RandomMessagesEnabled)
        {
            return OperationResult.Fail("Random admin messages are disabled.");
        }

        if (IsQuietHour(profile.AdminMessages, DateTimeOffset.Now))
        {
            return OperationResult.Fail("Quiet hours are active.");
        }

        var cooldown = TimeSpan.FromMinutes(Math.Max(1, profile.AdminMessages.CooldownMinutes));
        var candidates = profile.AdminMessages.Templates
            .Where(template => template.Enabled)
            .Where(template => template.LastSentAt is null || DateTimeOffset.UtcNow - template.LastSentAt.Value > cooldown)
            .ToList();

        if (candidates.Count == 0)
        {
            return OperationResult.Fail("No admin message templates are available outside cooldown.");
        }

        var template = candidates[Random.Shared.Next(candidates.Count)];
        var result = await BroadcastAsync(profile, template.Message, cancellationToken);
        if (result.Success)
        {
            var sentAt = DateTimeOffset.UtcNow;
            var templateId = template.Id;
            await _profileRepository.UpdateAsync(profile, p =>
            {
                if (p.AdminMessages.Templates.FirstOrDefault(t => t.Id == templateId) is { } sent)
                {
                    sent.LastSentAt = sentAt;
                }
            }, cancellationToken, affectsDisplay: false);
        }

        return result;
    }

    public string RenderMessage(ServerProfile profile, string template, DateTimeOffset? nextRestart)
    {
        var installed = profile.InstalledModpack?.Version ?? "unknown";
        var state = _serverProcessService.GetRuntimeState(profile);
        return template
            .Replace("{serverName}", profile.ServerName, StringComparison.OrdinalIgnoreCase)
            .Replace("{onlinePlayers}", state.OnlinePlayers?.ToString() ?? "unknown", StringComparison.OrdinalIgnoreCase)
            .Replace("{maxPlayers}", state.MaxPlayers?.ToString() ?? "unknown", StringComparison.OrdinalIgnoreCase)
            .Replace("{time}", DateTime.Now.ToShortTimeString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{nextRestart}", FormatRestart(nextRestart), StringComparison.OrdinalIgnoreCase)
            .Replace("{modpackVersion}", installed, StringComparison.OrdinalIgnoreCase);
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
                    if (!profile.AdminMessages.Enabled || !profile.AdminMessages.RandomMessagesEnabled)
                    {
                        continue;
                    }

                    var state = _serverProcessService.GetRuntimeState(profile);
                    // Still loading: a "say" would wait in the console and come out with the others once it is ready.
                    if (state.Status != ServerStatus.Online || state.ReadyAt is null)
                    {
                        continue;
                    }

                    if (!_nextRandomSend.TryGetValue(profile.Id, out var nextSend))
                    {
                        _nextRandomSend[profile.Id] = CalculateNextSend(profile);
                        continue;
                    }

                    if (DateTimeOffset.UtcNow >= nextSend)
                    {
                        await SendRandomMessageAsync(profile, stoppingToken);
                        _nextRandomSend[profile.Id] = CalculateNextSend(profile);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Admin message background loop failed");
            }

            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }

    /// <summary>"04:00" today, "tomorrow 04:00", otherwise "Mon 16 Dec 04:00".</summary>
    private static string FormatRestart(DateTimeOffset? restart)
    {
        if (restart is not { } value)
        {
            return "not scheduled";
        }

        var local = value.LocalDateTime;
        var time = local.ToShortTimeString();
        return local.Date == DateTime.Today ? time
            : local.Date == DateTime.Today.AddDays(1) ? $"tomorrow {time}"
            : $"{local:ddd d MMM} {time}";
    }

    private static bool ContainsPlayerVariables(string template)
        => template.Contains("{onlinePlayers}", StringComparison.OrdinalIgnoreCase) ||
           template.Contains("{maxPlayers}", StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset CalculateNextSend(ServerProfile profile)
    {
        var min = Math.Max(1, profile.AdminMessages.RandomIntervalMinMinutes);
        var max = Math.Max(min, profile.AdminMessages.RandomIntervalMaxMinutes);
        return DateTimeOffset.UtcNow.AddMinutes(Random.Shared.Next(min, max + 1));
    }

    private static bool IsQuietHour(AdminMessageSettings settings, DateTimeOffset now)
    {
        if (!settings.QuietHoursEnabled ||
            !Infrastructure.Scheduling.ScheduleTime.TryParse(settings.QuietHoursStart, out var start) ||
            !Infrastructure.Scheduling.ScheduleTime.TryParse(settings.QuietHoursEnd, out var end))
        {
            return false;
        }

        var current = now.TimeOfDay;
        return start <= end
            ? current >= start && current < end
            : current >= start || current < end;
    }
}
