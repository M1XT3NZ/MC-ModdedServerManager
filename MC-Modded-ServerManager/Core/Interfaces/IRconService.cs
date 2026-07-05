using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface IRconService
{
    Task<OperationResult<string>> SendCommandAsync(ServerProfile profile, string command, CancellationToken cancellationToken);
}
