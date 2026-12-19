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
    private readonly ConcurrentDictionary<Guid, Run> _runs = new();
    private readonly ConcurrentDictionary<Guid, byte> _crashed = new();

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

    /// <summary>
    /// One run of a server, from its start to its stop or crash. "Online" in the manager means Java is running; the
    /// server is only ready for players once it printed "Done (...)!", which for a big modpack is minutes later.
    /// </summary>
    private sealed class Run(DateTimeOffset startedAt)
    {
        public DateTimeOffset StartedAt { get; } = startedAt;
        public DateTimeOffset? ReadyAt { get; set; }
        public bool Restart { get; init; }
        public bool AfterCrash { get; init; }
    }

    private void OnStateChanged(object? sender, ServerRuntimeState state)
    {
        var name = $"**{state.ServerName}**";
        var now = DateTimeOffset.UtcNow;
        var previous = _lastStatus.TryGetValue(state.ServerId, out var last) ? last : (ServerStatus?)null;
        if (previous == state.Status)
        {
            // The one piece of news while a server stays Online: it finished starting.
            if (state.Status == ServerStatus.Online && state.ReadyAt is { } readyAt &&
                _runs.TryGetValue(state.ServerId, out var starting) && starting.ReadyAt is null)
            {
                starting.ReadyAt = readyAt;
                Notify(NotificationKind.Status, ReadyMessage(name, starting, readyAt));
            }

            return;
        }

        _lastStatus[state.ServerId] = state.Status;
        if (state.Quiet)
        {
            return;
        }

        switch (state.Status)
        {
            case ServerStatus.Restarting:
                _restarting[state.ServerId] = 0;
                break;
            case ServerStatus.Online when previous is null:
                // A reconnect after the manager itself restarted: the server was running all along, not news.
                // If it is still loading, "is online" is posted once it is ready.
                _runs[state.ServerId] = new Run(state.StartedAt ?? now) { ReadyAt = state.ReadyAt };
                break;
            case ServerStatus.Online:
                // Java is running; "is online" is posted once the server is ready for players.
                _runs[state.ServerId] = new Run(state.StartedAt ?? now)
                {
                    Restart = _restarting.TryRemove(state.ServerId, out _),
                    AfterCrash = _crashed.TryRemove(state.ServerId, out _)
                };
                break;
            case ServerStatus.Offline when previous is ServerStatus.Online or ServerStatus.Stopping && !_restarting.ContainsKey(state.ServerId):
                _runs.TryRemove(state.ServerId, out var stopped);
                Notify(NotificationKind.Status, $"⚪ {name} stopped at {Time(now)}{RunLength(stopped, now)}.");
                break;
            case ServerStatus.Crashed:
                _restarting.TryRemove(state.ServerId, out _);
                _runs.TryRemove(state.ServerId, out var crashed);
                _crashed[state.ServerId] = 0;
                var reason = state.CrashReason ?? state.StatusMessage.Replace("Crashed with ", string.Empty);
                var followUp = string.IsNullOrWhiteSpace(state.CrashFollowUp) ? string.Empty : $" {state.CrashFollowUp}";
                Notify(NotificationKind.Crash, $"🔴 {name} crashed at {Time(now)}{RunLength(crashed, now)} ({reason}).{followUp}");
                break;
        }
    }

    private static string ReadyMessage(string name, Run run, DateTimeOffset readyAt)
    {
        var took = $"{Duration(readyAt - run.StartedAt)} to start";
        if (run.Restart)
        {
            return $"🔄 {name} restarted and is online again at {Time(readyAt)} ({took}).";
        }

        return run.AfterCrash
            ? $"🟢 {name} is back online after the crash at {Time(readyAt)} ({took})."
            : $"🟢 {name} is online at {Time(readyAt)} (started at {Time(run.StartedAt)}, {took}).";
    }

    /// <summary>", after 2 h 5 min online" or ", while it was still starting (3 min in)"; empty when the run is unknown.</summary>
    private static string RunLength(Run? run, DateTimeOffset end) => run switch
    {
        null => string.Empty,
        { ReadyAt: { } readyAt } => $", after {Duration(end - readyAt)} online",
        _ => $", while it was still starting ({Duration(end - run.StartedAt)} after it started at {Time(run.StartedAt)})"
    };

    /// <summary>A Discord timestamp: every reader sees it in their own time zone.</summary>
    private static string Time(DateTimeOffset time) => $"<t:{time.ToUnixTimeSeconds()}:T>";

    private static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        return span.TotalMinutes < 1 ? $"{(int)span.TotalSeconds} s"
            : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min {span.Seconds} s"
            : span.TotalDays < 1 ? $"{(int)span.TotalHours} h {span.Minutes} min"
            : $"{(int)span.TotalDays} d {span.Hours} h";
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
