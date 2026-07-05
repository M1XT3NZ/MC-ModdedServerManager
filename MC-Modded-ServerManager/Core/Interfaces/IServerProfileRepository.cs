using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface IServerProfileRepository
{
    Task<IReadOnlyList<ServerProfile>> GetAllAsync(CancellationToken cancellationToken);
    Task<ServerProfile?> GetByIdAsync(Guid id, CancellationToken cancellationToken);
    Task SaveAsync(ServerProfile profile, CancellationToken cancellationToken);
    Task DeleteAsync(Guid id, CancellationToken cancellationToken);
}
