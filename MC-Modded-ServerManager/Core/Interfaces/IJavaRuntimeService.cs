using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface IJavaRuntimeService
{
    Task<OperationResult<JavaRuntimeResolution>> ResolveAsync(ServerProfile profile, CancellationToken cancellationToken);
}
