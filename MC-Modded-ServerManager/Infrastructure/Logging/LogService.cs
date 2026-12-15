using MC_Modded_ServerManager.Infrastructure.Minecraft;
using System.Collections.Concurrent;
using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Infrastructure.Logging;

public sealed partial class LogService : ILogService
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
        entry.Kind = Classify(entry.Message, entry.Kind, entry.Source);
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

    /// <summary>
    /// Classifies by the level Minecraft writes ("[Server thread/WARN]", "[12:00:00] [main/ERROR] [mod/]:"), not by
    /// words anywhere in the line: chat, mod names ("Not Enough Crashes") and harmless stack traces must not
    /// count as crashes or errors.
    /// </summary>
    private static LogEntryKind Classify(string message, LogEntryKind fallback, string source)
    {
        if (fallback == LogEntryKind.Activity || source == "activity")
        {
            return message.StartsWith("Server crashed", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("crashed with", StringComparison.OrdinalIgnoreCase)
                ? LogEntryKind.Crash
                : LogEntryKind.Activity;
        }

        if (message.Contains("---- Minecraft Crash Report ----", StringComparison.Ordinal) ||
            message.Contains("This crash report has been saved to", StringComparison.Ordinal))
        {
            return LogEntryKind.Crash;
        }

        var level = LevelRegex().Match(message);
        if (level.Success)
        {
            switch (level.Groups["level"].Value)
            {
                case "FATAL":
                    return LogEntryKind.Crash;
                case "ERROR":
                    return LogEntryKind.Error;
                case "WARN":
                    return LogEntryKind.Warning;
            }
        }

        if (MinecraftOutputParser.TryParseJoin(message, out _))
        {
            return LogEntryKind.PlayerJoined;
        }

        if (MinecraftOutputParser.TryParseLeave(message, out _))
        {
            return LogEntryKind.PlayerLeft;
        }

        return fallback;
    }

    // "[Server thread/WARN]", "[main/ERROR]", log4j "[12:00:00] [Worker-1/INFO]"; the level is the last part
    // of the first bracket containing a slash.
    [System.Text.RegularExpressions.GeneratedRegex(@"\[[^\]/]*/(?<level>FATAL|ERROR|WARN|INFO|DEBUG|TRACE)\]")]
    private static partial System.Text.RegularExpressions.Regex LevelRegex();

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
