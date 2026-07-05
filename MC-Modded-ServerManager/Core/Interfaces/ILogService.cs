using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface ILogService
{
    event EventHandler<ServerLogEntry>? LogReceived;
    void Append(ServerLogEntry entry);
    IReadOnlyList<ServerLogEntry> GetRecent(Guid serverId, int count = 500);
    void Clear(Guid serverId);
}
