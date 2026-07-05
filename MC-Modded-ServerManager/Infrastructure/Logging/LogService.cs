using System.Collections.Concurrent;
using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Infrastructure.Logging;

public sealed class LogService : ILogService
{
    private const int MaxEntriesPerServer = 5000;
    private readonly ConcurrentDictionary<Guid, Queue<ServerLogEntry>> _entries = new();
    private readonly ILogger<LogService> _logger;

    public LogService(ILogger<LogService> logger)
    {
        _logger = logger;
    }

    public event EventHandler<ServerLogEntry>? LogReceived;

    public void Append(ServerLogEntry entry)
    {
        entry.Kind = Classify(entry.Message, entry.Kind);
        var queue = _entries.GetOrAdd(entry.ServerId, _ => new Queue<ServerLogEntry>());
        lock (queue)
        {
            queue.Enqueue(entry);
            while (queue.Count > MaxEntriesPerServer)
            {
                queue.Dequeue();
            }
        }

        LogToApplicationFile(entry);
        LogReceived?.Invoke(this, entry);
    }

    public IReadOnlyList<ServerLogEntry> GetRecent(Guid serverId, int count = 500)
    {
        if (!_entries.TryGetValue(serverId, out var queue))
        {
            return Array.Empty<ServerLogEntry>();
        }

        lock (queue)
        {
            return queue.TakeLast(count).ToList();
        }
    }

    public void Clear(Guid serverId)
    {
        _entries.TryRemove(serverId, out _);
    }

    private static LogEntryKind Classify(string message, LogEntryKind fallback)
    {
        if (message.Contains("crash", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("exception", StringComparison.OrdinalIgnoreCase))
        {
            return LogEntryKind.Crash;
        }

        if (message.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("[Server thread/ERROR]", StringComparison.OrdinalIgnoreCase))
        {
            return LogEntryKind.Error;
        }

        if (message.Contains("WARN", StringComparison.OrdinalIgnoreCase))
        {
            return LogEntryKind.Warning;
        }

        if (message.Contains("joined the game", StringComparison.OrdinalIgnoreCase))
        {
            return LogEntryKind.PlayerJoined;
        }

        if (message.Contains("left the game", StringComparison.OrdinalIgnoreCase))
        {
            return LogEntryKind.PlayerLeft;
        }

        return fallback;
    }

    private void LogToApplicationFile(ServerLogEntry entry)
    {
        var message = "[{ServerName}] [{Source}] {Message}";
        switch (entry.Kind)
        {
            case LogEntryKind.Error:
            case LogEntryKind.Crash:
                _logger.LogError(message, entry.ServerName, entry.Source, entry.Message);
                break;
            case LogEntryKind.Warning:
                _logger.LogWarning(message, entry.ServerName, entry.Source, entry.Message);
                break;
            default:
                _logger.LogInformation(message, entry.ServerName, entry.Source, entry.Message);
                break;
        }
    }
}
