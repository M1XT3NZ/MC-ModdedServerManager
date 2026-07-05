using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface IAdminMessageService
{
    Task<OperationResult> BroadcastAsync(ServerProfile profile, string message, CancellationToken cancellationToken);
    Task<OperationResult> SendRandomMessageAsync(ServerProfile profile, CancellationToken cancellationToken);
    string RenderMessage(ServerProfile profile, string template, DateTimeOffset? nextRestart);
}
