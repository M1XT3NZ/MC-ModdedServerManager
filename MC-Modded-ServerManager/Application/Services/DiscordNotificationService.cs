using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Channels;
using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Minecraft;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Application.Services;

/// <summary>
/// Posts server events (started, stopped, crashed, players, updates, backup problems) to a Discord webhook.
/// Messages are sent one at a time in the background, so a slow or unreachable Discord never holds up the servers.
/// </summary>
public sealed class DiscordNotificationService : BackgroundService, INotificationService
{
    public const string HttpClientName = "Discord";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISettingsService _settingsService;
    private readonly ILogger<DiscordNotificationService> _logger;
    private readonly Channel<(NotificationKind Kind, string Message)> _queue = Channel.CreateBounded<(NotificationKind, string)>(
        new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly ConcurrentDictionary<Guid, ServerStatus> _lastStatus = new();
    private readonly ConcurrentDictionary<Guid, byte> _restarting = new();

    public DiscordNotificationService(
        IHttpClientFactory httpClientFactory,
        ISettingsService settingsService,
        IServerProcessService processService,
        ILogService logService,
        ILogger<DiscordNotificationService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _settingsService = settingsService;
        _logger = logger;
        processService.StateChanged += OnStateChanged;
        logService.LogReceived += OnLogReceived;
    }

    public void Notify(NotificationKind kind, string message) => _queue.Writer.TryWrite((kind, message));

    public async Task<OperationResult> SendTestAsync(string webhookUrl, CancellationToken cancellationToken)
    {
        if (!IsWebhookUrl(webhookUrl))
        {
            return OperationResult.Fail("That does not look like a Discord webhook URL (https://discord.com/api/webhooks/…).");
        }

        try
        {
            await PostAsync(webhookUrl.Trim(), "✅ Test message from the Minecraft server manager. Notifications are working.", cancellationToken);
            return OperationResult.Ok("Test message sent. Check your Discord channel.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return OperationResult.Fail($"Discord did not accept the message: {ex.Message}", ex);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var (kind, message) in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                var settings = await _settingsService.GetAsync(stoppingToken);
                if (!IsWebhookUrl(settings.DiscordWebhookUrl) || !IsEnabled(settings, kind))
                {
                    continue;
                }

                await PostAsync(settings.DiscordWebhookUrl.Trim(), message, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Discord notification failed");
            }
        }
    }

    private void OnStateChanged(object? sender, ServerRuntimeState state)
    {
        var previous = _lastStatus.TryGetValue(state.ServerId, out var last) ? last : (ServerStatus?)null;
        if (previous == state.Status)
        {
            return;
        }

        _lastStatus[state.ServerId] = state.Status;
        if (state.Quiet)
        {
            return;
        }

        var name = $"**{state.ServerName}**";
        switch (state.Status)
        {
            case ServerStatus.Restarting:
                _restarting[state.ServerId] = 0;
                break;
            // previous == null is a reconnect after the manager restarted, not a new start.
            case ServerStatus.Online when previous is not null:
                Notify(NotificationKind.Status, _restarting.TryRemove(state.ServerId, out _) ? $"🔄 {name} restarted." : $"🟢 {name} started.");
                break;
            case ServerStatus.Offline when previous is ServerStatus.Online or ServerStatus.Stopping && !_restarting.ContainsKey(state.ServerId):
                Notify(NotificationKind.Status, $"⚪ {name} stopped.");
                break;
            case ServerStatus.Crashed:
                _restarting.TryRemove(state.ServerId, out _);
                Notify(NotificationKind.Crash, $"🔴 {name} crashed ({state.StatusMessage.Replace("Crashed with ", string.Empty)}).");
                break;
        }
    }

    private void OnLogReceived(object? sender, ServerLogEntry entry)
    {
        if (entry.Kind is not (LogEntryKind.PlayerJoined or LogEntryKind.PlayerLeft))
        {
            return;
        }

        if (MinecraftOutputParser.TryParseJoin(entry.Message, out var joined))
        {
            Notify(NotificationKind.Players, $"➡️ {joined} joined **{entry.ServerName}**.");
        }
        else if (MinecraftOutputParser.TryParseLeave(entry.Message, out var left))
        {
            Notify(NotificationKind.Players, $"⬅️ {left} left **{entry.ServerName}**.");
        }
    }

    private async Task PostAsync(string webhookUrl, string message, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.PostAsJsonAsync(webhookUrl, new
        {
            username = "Minecraft Server Manager",
            content = message,
            allowed_mentions = new { parse = Array.Empty<string>() }
        }, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private static bool IsEnabled(AppSettings settings, NotificationKind kind) => kind switch
    {
        NotificationKind.Status => settings.DiscordNotifyStatus,
        NotificationKind.Crash => settings.DiscordNotifyCrashes,
        NotificationKind.Players => settings.DiscordNotifyPlayers,
        NotificationKind.Update => settings.DiscordNotifyUpdates,
        NotificationKind.Backup => settings.DiscordNotifyBackups,
        _ => false
    };

    private static bool IsWebhookUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.EndsWith("discord.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith("discordapp.com", StringComparison.OrdinalIgnoreCase)) &&
        uri.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.OrdinalIgnoreCase);
}
