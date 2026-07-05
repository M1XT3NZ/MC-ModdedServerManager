using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface IModpackUpdateService
{
    Task<OperationResult<UpdateCheckResult>> CheckForUpdateAsync(ServerProfile profile, CancellationToken cancellationToken);
    Task<OperationResult<ModpackUpdateResult>> UpdateServerAsync(ServerProfile profile, ModpackUpdateRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);
}
