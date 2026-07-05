using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface IRestartSchedulerService
{
    Task<DateTimeOffset?> GetNextRestartAsync(ServerProfile profile, CancellationToken cancellationToken);
    Task<OperationResult> RunRestartSequenceAsync(ServerProfile profile, string reason, CancellationToken cancellationToken);
}
