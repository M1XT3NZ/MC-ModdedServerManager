using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Storage;

namespace MC_Modded_ServerManager.Data.Repositories;

public sealed class ServerProfileRepository : IServerProfileRepository
{
    private readonly LiteDbContext _context;
    private readonly object _gate = new();

    public ServerProfileRepository(LiteDbContext context)
    {
        _context = context;
    }

    public Task<IReadOnlyList<ServerProfile>> GetAllAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<ServerProfile>>(
                _context.Profiles.FindAll().OrderBy(profile => profile.ServerName).ToList());
        }
    }

    public Task<ServerProfile?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ServerProfile? profile = _context.Profiles.FindById(id);
            return Task.FromResult<ServerProfile?>(profile);
        }
    }

    public Task SaveAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        profile.UpdatedAt = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            _context.Profiles.Upsert(profile);
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _context.Profiles.Delete(id);
        }

        return Task.CompletedTask;
    }
}
