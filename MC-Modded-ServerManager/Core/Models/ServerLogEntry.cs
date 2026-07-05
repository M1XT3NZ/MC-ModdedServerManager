using MC_Modded_ServerManager.Core.Enums;

namespace MC_Modded_ServerManager.Core.Models;

public sealed class ServerLogEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ServerId { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public LogEntryKind Kind { get; set; } = LogEntryKind.Info;
    public string Source { get; set; } = "console";
    public string Message { get; set; } = string.Empty;
}
